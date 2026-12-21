using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using HarmonyLib;
using Sanabi.Framework.Misc;
using Sanabi.Framework.Patching;

namespace Sanabi.Framework.Game.Managers;

/// <summary>
///     Manages hiding assemblies from the 999999 different
///         places that list every assembly.
/// </summary>
public static class AssemblyHidingManager
{
    /// <summary>
    ///     Assembly names hidden from view.
    ///         Bool is whether to match exact name (true) or any string that contains the name (false).
    ///         Concurrent because hooks may read this from any thread while the game hides/unhides assemblies.
    /// </summary>
    private static readonly ConcurrentDictionary<string, bool> _hiddenAssemblies = new();

    /// <summary>
    ///     Callsites that will be treated as if theyre in a hidden assembly.
    /// </summary>
    public static readonly HashSet<MethodInfo> OverridenCallsites = [];

    /// <summary>
    ///     Callsites that will be treated as if theyre in a hidden assembly,
    ///         ONLY if they are never called outside of hidden assemblies/engine.
    /// </summary>
    public static readonly HashSet<MethodInfo> EngineOverridenCallsites = [];

    /*
    See: https://github.com/space-wizards/RobustToolbox/blob/9e8f7092ea32a2653776292703d20320f3f34cf5/Robust.Shared/ContentPack/Sandbox.yml#L15

    ```
    # EVERYTHING in these namespaces is allowed.
    # Note that, due to a historical bug in the sandbox, any namespace _prefixed_ with one of these
    # is also allowed. (For instance, RobustBats.X, or ContentFarm.Y)
    WhitelistedNamespaces:
    - Robust
    - Content
    - OpenDreamShared
    ```
    */
    private static readonly string[] _contentNamespaces = ["Robust", "Content", "OpenDreamShared"];
    private static readonly string[] _engineNamespaces = ["Robust.Client", "Robust.Shared", "System.Private.CoreLib"];

    /// <summary>
    ///     Dynamic assembly names (Harmony's emitted assemblies) that are always hidden by exact match,
    ///         regardless of what is registered in <see cref="_hiddenAssemblies"/>.
    ///         Matched by name rather than by probing for dynamic assemblies, since the sandbox's probe changes between builds.
    /// </summary>
    private static readonly string[] _dynamicHiddenNames =
    [
        "Anonymously Hosted DynamicMethods Assembly",
        "HarmonySharedState",
    ];

    /// <summary>
    ///     Type name the sandbox uses for dynamically loaded assemblies; these are never reported to callers.
    /// </summary>
    private const string HiddenLoadContextName = "Assembly.Load(byte[], ...)";

    /// <summary>
    ///     Cache of sanitized stack trace strings, so repeated reads don't re-split and re-allocate.
    /// </summary>
    private static readonly ConcurrentDictionary<string, string> _stackTraceCache = new();
    private const int MaxStackTraceCacheSize = 512;

    /// <summary>
    ///     Incremented whenever a hidden assembly is added or removed, so identity caches can invalidate.
    /// </summary>
    private static long _hiddenVersion;

    /// <summary>
    ///     Cache of the filtered view of an engine-owned assembly list (keyed by the original list object),
    ///         so repeated reads of the same list return the same filtered <see cref="List{Assembly}"/>.
    /// </summary>
    private sealed class FilteredAssemblyListEntry
    {
        public int Count;
        public long Version;
        public List<Assembly>? Filtered;
    }

    private static readonly ConditionalWeakTable<object, FilteredAssemblyListEntry> _filteredAssemblyLists = new();
    private static readonly object _filteredAssemblyListLock = new();

    /// <summary>
    ///     Cache of hidden type full names (stack-trace format), rebuilt lazily after the hidden set changes.
    /// </summary>
    private static HashSet<string>? _hiddenTypeNames;
    private static bool _hiddenTypeNamesBuilt;
    private static readonly object _hiddenTypeNamesLock = new();
    private static long _hiddenTypeNamesVersion = -1;

    private static Type? _immutableArrayStaticType;
    private static MethodInfo? _immutableArrayCreateRangeMethod;

    /// <summary>
    ///     Maximum number of stack frames inspected by the caller check. Hidden callers are always near the top
    ///     of the patched call; bounding the walk keeps hooked getters constant-time regardless of stack depth.
    /// </summary>
    private const int MaxCallsiteFrames = 16;

    /// <summary>
    ///     Fully qualified names of the Robust engine members that also enumerate assemblies/types,
    ///         patched the same way as the runtime detection vectors.
    /// </summary>
    private const string ReflectionManagerTypeName = "Robust.Shared.Reflection.ReflectionManager";
    private const string BaseModLoaderTypeName = "Robust.Shared.ContentPack.BaseModLoader";

    /// <summary>
    ///     Reentrancy guard for <see cref="LieTypeAssembly"/>. Reading Type.Assembly inside the hook
    ///         would otherwise recurse through the same patched getter.
    /// </summary>
    [ThreadStatic] private static bool _inLyingTypeAssembly;

    /// <summary>
    ///     Surrogate assembly returned in place of a hidden type's real assembly. Cached because
    ///         resolving it walks every loaded assembly.
    /// </summary>
    private static Assembly? _cachedSurrogateAssembly;

    /// <summary>
    ///     When set on the current thread, call-site checks pretend the caller is external, so that
    ///         even hidden code sees the filtered (engine) view. Used via <see cref="ForceEngineView"/>.
    /// </summary>
    [ThreadStatic] private static bool _forceEngineView;

    private static readonly Lock _patchLock = new();
    private static bool _detectionVectorsPatched;

    public static void HideBasicAssemblies()
    {
        HideAssembly("Harmony", exact: false);
        HideAssembly("Sanabi", exact: false);

        HideAssembly("MonoMod", exact: false);

        HideAssembly("SS14.Common", exact: true);
        HideAssembly("System.Reflection.Emit", exact: true);
    }

    /// <summary>
    ///     Hides the assemblies whose <see cref="Assembly.Name"/>
    ///         matches the given string. Calling again with the same identifier updates its match mode.
    /// </summary>
    /// <param name="exact">If true, then only hides assemblies whose name is exactly this id. Otherwise, hides those whose name contains this id.</param>
    /// <exception cref="ArgumentException">The identifier is empty. An empty non-exact identifier would match, and hide, every assembly.</exception>
    public static void HideAssembly(string identifier, bool exact = false)
    {
        if (string.IsNullOrWhiteSpace(identifier))
            throw new ArgumentException("Assembly identifier must not be empty.", nameof(identifier));

        _hiddenAssemblies[identifier] = exact;
        InvalidateHiddenCaches();
    }

    /// <summary>
    ///     Unhides the given assembly by ID.
    /// </summary>
    public static void UnhideAssembly(string identifier)
    {
        if (string.IsNullOrEmpty(identifier))
            return;

        _hiddenAssemblies.TryRemove(identifier, out _);
        InvalidateHiddenCaches();
    }

    private static void InvalidateHiddenCaches()
    {
        Interlocked.Increment(ref _hiddenVersion);
        _stackTraceCache.Clear();
        lock (_hiddenTypeNamesLock)
        {
            _hiddenTypeNames = null;
            _hiddenTypeNamesBuilt = false;
        }

        // Filtered-list cache entries validate against _hiddenVersion and are replaced lazily.
    }

    /// <summary>
    ///     Hides an assembly.
    /// </summary>
    public static void HideAssembly(Assembly assembly, bool exact = false)
    {
        HideAssembly(GetAssemblyName(assembly), exact: exact);
    }

    public static void PatchDetectionVectors()
    {
        lock (_patchLock)
        {
            // Harmony would apply each postfix twice if this were called again, so only patch once.
            if (_detectionVectorsPatched)
                return;

            var patchMethod = PatchHelpers.GetMethod(DetectionVectorPatcher);

            MethodInfo?[] methods = [
                typeof(AppDomain).GetMethod(nameof(AppDomain.GetAssemblies)), // Assembly[]
                typeof(AssemblyLoadContext).GetProperty("Assemblies")?.GetGetMethod(), // IEnumerable<Assembly>
                typeof(AssemblyLoadContext).GetProperty("All")?.GetGetMethod(), // IEnumerable<AssemblyLoadContext>
                typeof(Assembly).GetMethod(nameof(Assembly.GetTypes)), // Type[]
                typeof(Assembly).GetMethod(nameof(Assembly.GetType), [typeof(string)]), //Type
                Assembly.GetExecutingAssembly().GetType().GetMethod(nameof(Assembly.GetReferencedAssemblies)) // AssemblyName[]
            ];

            foreach (var method in methods)
            {
                // A missing target means the runtime differs from what we expect. Skip it rather than failing startup.
                if (method is null)
                {
                    SanabiLogger.LogWarn("Detection vector method not found on this runtime; skipping.");
                    continue;
                }

                PatchHelpers.PatchMethod(method, patchMethod, HarmonyPatchType.Postfix);
            }

            // These Assembly members are virtual, and the implementation that actually runs is the override on
            // the concrete RuntimeAssembly, not the base declaration. Patching typeof(Assembly) leaves the real
            // getter unhooked and leaking (the stealth harness proved this for DefinedTypes/Location/GetType).
            // So patch the concrete override directly.
            PatchRuntimeAssemblyMember(runtime => runtime.GetProperty("DefinedTypes")?.GetGetMethod(), patchMethod, "RuntimeAssembly.DefinedTypes"); // IEnumerable<TypeInfo>
            PatchRuntimeAssemblyMember(runtime => runtime.GetProperty(nameof(Assembly.Location))?.GetGetMethod(), PatchHelpers.GetMethod(LieLocation), "RuntimeAssembly.Location");

            // Type (case-sens options, throwonerror options; the other GetType overloads route through this).
            PatchRuntimeAssemblyMember(
                runtime => runtime.GetMethod(nameof(Assembly.GetType), [typeof(string), typeof(bool), typeof(bool)]),
                PatchHelpers.GetMethod(GetTypeCaseSensitiveThrowOnErrorPatch),
                "RuntimeAssembly.GetType(string, bool, bool)");

            // Closes Environment.StackTrace and Exception.StackTrace leaks.
            PatchStackTraceGetter(typeof(Environment), nameof(LieStackTrace));
            PatchStackTraceGetter(typeof(Exception), nameof(LieExceptionStackTrace));

            // Closes the Type.Assembly (GetType().Assembly) leak.
            PatchTypeAssemblyGetter();

            // Closes direct static Type.GetType(string[, ...]) lookups for hidden types.
            PatchTypeGetType();

            // Closes the engine's own enumerators: ReflectionManager and the mod loader each list
            // every assembly/type independently of the runtime vectors above.
            PatchEngineEnumerators();

            _detectionVectorsPatched = true;
        }
    }

    /// <summary>The concrete assembly type real instances actually are (System.Reflection.RuntimeAssembly).</summary>
    private static readonly Type _runtimeAssemblyType = typeof(object).Assembly.GetType();

    /// <summary>
    ///     Patches the concrete override of a virtual <see cref="Assembly"/> member on
    ///         <see cref="_runtimeAssemblyType"/> — the implementation that actually runs for real instances.
    /// </summary>
    private static void PatchRuntimeAssemblyMember(Func<Type, MethodInfo?> resolve, MethodInfo patchMethod, string description)
    {
        if (resolve(_runtimeAssemblyType) is not { IsAbstract: false } target)
        {
            SanabiLogger.LogWarn($"{description} not found on this runtime; skipping.");
            return;
        }

        PatchHelpers.TryPatchMethod(target, patchMethod, HarmonyPatchType.Postfix);
    }

    private static void PatchStackTraceGetter(Type owner, string postfixName)
    {
        var target = owner.GetProperty("StackTrace")?.GetGetMethod();
        if (target is null)
        {
            SanabiLogger.LogWarn($"{owner.Name}.StackTrace getter not found on this runtime; skipping.");
            return;
        }

        var postfix = typeof(AssemblyHidingManager).GetMethod(postfixName, BindingFlags.NonPublic | BindingFlags.Static);
        PatchHelpers.TryPatchMethod(target, postfix, HarmonyPatchType.Postfix);
    }

    private static void PatchTypeAssemblyGetter()
    {
        // The getter on Type is abstract; the concrete one lives on the runtime type (RuntimeType),
        // which is what every real Type instance actually is. Patch whichever concrete getters we find.
        var targets = new List<MethodInfo>();

        var baseGetter = typeof(Type).GetProperty(nameof(Type.Assembly))?.GetGetMethod();
        if (baseGetter is { IsAbstract: false })
            targets.Add(baseGetter);

        var runtimeType = typeof(object).GetType();
        var runtimeGetter = runtimeType.GetProperty(nameof(Type.Assembly), BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)?.GetGetMethod()
            ?? runtimeType.GetProperty(nameof(Type.Assembly))?.GetGetMethod();
        if (runtimeGetter is { IsAbstract: false } && !targets.Contains(runtimeGetter))
            targets.Add(runtimeGetter);

        if (targets.Count == 0)
        {
            SanabiLogger.LogWarn("No concrete Type.Assembly getter found on this runtime; skipping.");
            return;
        }

        var postfix = PatchHelpers.GetMethod(LieTypeAssembly);
        foreach (var target in targets)
            PatchHelpers.TryPatchMethod(target, postfix, HarmonyPatchType.Postfix);
    }

    private static void PatchTypeGetType()
    {
        var oneArg = typeof(Type).GetMethod(nameof(Type.GetType), [typeof(string)]);
        var twoArg = typeof(Type).GetMethod(nameof(Type.GetType), [typeof(string), typeof(bool)]);
        var threeArg = typeof(Type).GetMethod(nameof(Type.GetType), [typeof(string), typeof(bool), typeof(bool)]);

        PatchHelpers.TryPatchMethod(oneArg, PatchHelpers.GetMethod(TypeGetTypeOneArgPostfix), HarmonyPatchType.Postfix);
        PatchHelpers.TryPatchMethod(twoArg, PatchHelpers.GetMethod(TypeGetTypeTwoArgPostfix), HarmonyPatchType.Postfix);
        PatchHelpers.TryPatchMethod(threeArg, PatchHelpers.GetMethod(TypeGetTypeThreeArgPostfix), HarmonyPatchType.Postfix);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [StackTraceHidden]
    private static void TypeGetTypeOneArgPostfix(ref Type? __result, string typeName)
        => HideDirectLookupResult(ref __result, throwOnError: false);

    [MethodImpl(MethodImplOptions.NoInlining)]
    [StackTraceHidden]
    private static void TypeGetTypeTwoArgPostfix(ref Type? __result, string typeName, bool throwOnError)
        => HideDirectLookupResult(ref __result, throwOnError);

    [MethodImpl(MethodImplOptions.NoInlining)]
    [StackTraceHidden]
    private static void TypeGetTypeThreeArgPostfix(ref Type? __result, string typeName, bool throwOnError, bool ignoreCase)
        => HideDirectLookupResult(ref __result, throwOnError);

    [MethodImpl(MethodImplOptions.NoInlining)]
    [StackTraceHidden]
    private static void HideDirectLookupResult(ref Type? __result, bool throwOnError)
    {
        if (__result is null || !ShouldHideType(__result))
            return;

        // Frames: IsCallsiteThroughHiddenAssembly, HideDirectLookupResult, TypeGetType*Postfix, caller.
        if (IsCallsiteThroughHiddenAssembly(3))
            return;

        if (throwOnError)
        {
            // Let the runtime itself throw, so the exception's Source/TargetSite are trusted runtime provenance.
            ThrowTypeLoadExceptionFromRuntime();
            return;
        }

        __result = null;
    }

    /// <summary>
    ///     Asks the runtime for a type that cannot exist, letting CoreLib throw its own
    ///         <see cref="TypeLoadException"/> (H1: provenance stays with the trusted runtime, not Sanabi).
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    [StackTraceHidden]
    private static void ThrowTypeLoadExceptionFromRuntime()
    {
        typeof(object).Assembly.GetType("Sanabi.Framework.__DeliberatelyMissingType__", throwOnError: true, ignoreCase: false);
    }

    /// <summary>
    ///     Postfix on Type.Assembly. Returns a plausible surrogate assembly for hidden types instead of their real one.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    [StackTraceHidden]
    private static void LieTypeAssembly(ref Assembly __result, Type __instance)
    {
        // Fast path: almost every read is of a non-hidden type. Checking the real result assembly is cheap and
        // avoids any stack walk (D1: trusted/content types must not pay hook overhead that scales with depth).
        if (_inLyingTypeAssembly || __result is null || !ShouldHideAssembly(GetAssemblyName(__result)))
            return;

        // Hidden types are rare. Set the reentrancy guard before any stack walk: reading frame
        // declaringType.Assembly re-enters this getter, and the guard makes those nested reads return the real
        // assembly so the walk terminates.
        _inLyingTypeAssembly = true;
        try
        {
            if (IsCallsiteThroughHiddenAssembly(2)) // ignore callsites of IsCallsiteThroughHiddenAssembly and this
                return;

            // The runtime and reflection internals legitimately read this; don't lie to them or we break loading.
            if (!_forceEngineView && IsInternalReflectionCaller())
                return;

            __result = GetSurrogateAssembly();
        }
        finally
        {
            _inLyingTypeAssembly = false;
        }
    }

    /// <returns>A non-dynamic engine assembly that looks unremarkable, falling back to CoreLib.</returns>
    private static Assembly GetSurrogateAssembly()
    {
        if (_cachedSurrogateAssembly is { IsDynamic: false })
            return _cachedSurrogateAssembly;

        _cachedSurrogateAssembly = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(assembly => GetAssemblyName(assembly) == "Robust.Client" && !assembly.IsDynamic);

        return _cachedSurrogateAssembly ?? typeof(object).Assembly;
    }

    /// <returns>Whether the stack above this hook is the runtime's own reflection/patching machinery.</returns>
    [StackTraceHidden]
    private static bool IsInternalReflectionCaller()
    {
        // Engine-view scope wants the filtered result regardless of who is asking.
        if (_forceEngineView)
            return false;

        for (var index = 2; index < 12; index++)
        {
            var frame = new StackFrame(index, false);
            var method = frame.GetMethod();
            if (method is null)
                break;

            if (method.DeclaringType is not { } declaringType)
                continue;

            var assemblyName = GetAssemblyName(declaringType.Assembly);
            if (assemblyName.Contains("Harmony", StringComparison.Ordinal) ||
                assemblyName.Contains("MonoMod", StringComparison.Ordinal) ||
                assemblyName.Contains("Mono.Cecil", StringComparison.Ordinal))
                return true;

            if (declaringType.FullName is { } fullName &&
                (fullName.StartsWith("System.Reflection.", StringComparison.Ordinal) ||
                 fullName.StartsWith("System.RuntimeMethodHandle", StringComparison.Ordinal) ||
                 fullName.StartsWith("System.RuntimeType", StringComparison.Ordinal)))
                return true;
        }

        return false;
    }

    /// <summary>
    ///     Patches the engine members that enumerate assemblies/types on their own:
    ///         ReflectionManager.Assemblies, ReflectionManager.FindAllTypes and BaseModLoader.LoadedModules.
    ///         All three return assembly/type sequences handled by <see cref="DetectionVectorPatcher"/>.
    /// </summary>
    private static void PatchEngineEnumerators()
    {
        var patchMethod = PatchHelpers.GetMethod(DetectionVectorPatcher);

        if (ReflectionManager.TryGetTypeByQualifiedName(ReflectionManagerTypeName, out var reflectionManager))
        {
            PatchEngineMember(reflectionManager.GetProperty("Assemblies")?.GetGetMethod(), "ReflectionManager.Assemblies", patchMethod);
            PatchEngineMember(
                reflectionManager.GetMethod("FindAllTypes", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null),
                "ReflectionManager.FindAllTypes",
                patchMethod);

            // Iterator-returning APIs must be materialised: their result is a lazy iterator, so inspecting it
            // consumes it. Keeping these consistent with FindAllTypes closes the B1 cross-view disagreement.
            PatchEngineMember(
                reflectionManager.GetMethod("GetAllChildren", BindingFlags.Public | BindingFlags.Instance, null, [typeof(Type), typeof(bool)], null),
                "ReflectionManager.GetAllChildren",
                PatchHelpers.GetMethod(MaterializingTypeEnumerablePostfix));

            PatchEngineMember(
                reflectionManager.GetMethod("FindTypesWithAttribute", BindingFlags.Public | BindingFlags.Instance, null, [typeof(Type)], null),
                "ReflectionManager.FindTypesWithAttribute",
                patchMethod);
        }
        else
        {
            SanabiLogger.LogWarn($"{ReflectionManagerTypeName} not found; skipping its detection vectors.");
        }

        // NOTE: BaseModLoader.LoadedModules is not scrubbed here: external mods are no longer hidden and
        // AssemblyLoadingManager patches that getter to include them as first-class loaded modules (B2/B3).
    }

    /// <summary>
    ///     Postfix for iterator-returning type enumerators (GetAllChildren). Always materialises the cascade into a
    ///         filtered list for external callers, because consuming the iterator to inspect it would leave it empty.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    [StackTraceHidden]
    private static void MaterializingTypeEnumerablePostfix(ref object __result)
    {
        if (__result is not IEnumerable<Type> original)
            return;

        if (IsCallsiteThroughHiddenAssembly(2))
            return;

        var filtered = new List<Type>();
        foreach (var type in original)
        {
            if (!ShouldHideType(type))
                filtered.Add(type);
        }

        __result = filtered;
    }

    private static void PatchEngineMember(MethodInfo? target, string description, MethodInfo patchMethod)
    {
        if (target is null)
        {
            SanabiLogger.LogWarn($"{description} not found on this engine build; skipping.");
            return;
        }

        PatchHelpers.TryPatchMethod(target, patchMethod, HarmonyPatchType.Postfix);
    }

    /// <summary>
    ///     Postfix on Assembly.Location. Returns a plausible path for hidden assemblies instead of their real one.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    [StackTraceHidden]
    private static void LieLocation(ref string __result, Assembly __instance)
    {
        if (!ShouldHideAssembly(GetAssemblyName(__instance)))
            return;

        if (IsCallsiteThroughHiddenAssembly(2)) // ignore callsites of IsCallsiteThroughHiddenAssembly and this
            return;

        // CoreLib's location is guaranteed to exist and looks like any other runtime assembly.
        __result = typeof(object).Assembly.Location;
    }

    /// <summary>
    ///     Postfix on Environment.StackTrace. Drops lines that mention hidden assemblies.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    [StackTraceHidden]
    private static void LieStackTrace(ref string __result)
    {
        if (string.IsNullOrEmpty(__result) || !StackTraceContainsHiddenFrame(__result))
            return;

        if (IsCallsiteThroughHiddenAssembly(2)) // ignore callsites of IsCallsiteThroughHiddenAssembly and this
            return;

        __result = FilterStackTrace(__result);
    }

    /// <summary>
    ///     Postfix on Exception.StackTrace. Drops lines that mention hidden assemblies.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    [StackTraceHidden]
    private static void LieExceptionStackTrace(ref string __result)
    {
        if (string.IsNullOrEmpty(__result) || !StackTraceContainsHiddenFrame(__result))
            return;

        if (IsCallsiteThroughHiddenAssembly(2)) // ignore callsites of IsCallsiteThroughHiddenAssembly and this
            return;

        __result = FilterStackTrace(__result);
    }

    /// <summary>
    ///     Removes every line of the stack trace that mentions a hidden assembly.
    ///         Results are cached so that repeated reads of the same trace stay cheap.
    /// </summary>
    [StackTraceHidden]
    private static string FilterStackTrace(string original)
    {
        if (string.IsNullOrEmpty(original))
            return original;

        if (_stackTraceCache.TryGetValue(original, out var cached))
            return cached;

        var sb = new StringBuilder(original.Length);
        var hadAny = false;
        var removedAny = false;
        foreach (var line in original.Split('\n'))
        {
            if (StackLineMentionsHidden(line))
            {
                removedAny = true;
                continue;
            }

            if (hadAny)
                sb.Append('\n');

            sb.Append(line);
            hadAny = true;
        }

        if (!removedAny)
            return original;

        var result = sb.ToString();
        if (_stackTraceCache.Count < MaxStackTraceCacheSize)
            _stackTraceCache.TryAdd(original, result);

        return result;
    }

    [StackTraceHidden]
    private static bool StackTraceContainsHiddenFrame(string trace)
    {
        foreach (var line in trace.Split('\n'))
        {
            if (StackLineMentionsHidden(line))
                return true;
        }

        return false;
    }

    /// <summary>
    ///     Extracts the declaring type name from a stack frame line in the same way the engine's stack printer
    ///         formats it (nested types use '.', constructors and generic method arguments come off).
    /// </summary>
    [StackTraceHidden]
    private static string? ExtractStackDeclaringTypeName(string trimmedLine)
    {
        if (!trimmedLine.StartsWith("at ", StringComparison.Ordinal))
            return null;

        var frame = trimmedLine[3..];
        var openingBracket = frame.IndexOf('(');
        var qualifiedMethod = openingBracket >= 0 ? frame[..openingBracket] : frame;

        var genericArguments = qualifiedMethod.IndexOf('[');
        if (genericArguments >= 0)
            qualifiedMethod = qualifiedMethod[..genericArguments];

        var lastDot = qualifiedMethod.LastIndexOf('.');
        if (lastDot <= 0)
            return null;

        return qualifiedMethod[..lastDot].TrimEnd('.').Replace('+', '.');
    }

    [StackTraceHidden]
    private static HashSet<string> BuildHiddenTypeNames()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);

        // Hidden code (Sanabi) is the caller here, so GetTypes() returns unfiltered real type lists.
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            try
            {
                if (!ShouldHideAssembly(GetAssemblyName(assembly)))
                    continue;

                foreach (var type in assembly.GetTypes())
                {
                    if (type.FullName is { } fullName)
                        names.Add(fullName.Replace('+', '.'));
                }
            }
            catch
            {
                // Dynamic/unreadable assembly: its frames get filtered by the fallback name check below.
            }
        }

        return names;
    }

    [StackTraceHidden]
    private static bool IsHiddenTypeName(string typeName)
    {
        var version = Volatile.Read(ref _hiddenVersion);
        if (!_hiddenTypeNamesBuilt || _hiddenTypeNamesVersion != version)
        {
            lock (_hiddenTypeNamesLock)
            {
                if (!_hiddenTypeNamesBuilt || _hiddenTypeNamesVersion != version)
                {
                    _hiddenTypeNames = BuildHiddenTypeNames();
                    _hiddenTypeNamesBuilt = true;
                    _hiddenTypeNamesVersion = version;
                }
            }
        }

        var built = _hiddenTypeNames;
        if (built is not null && built.Contains(typeName))
            return true;

        foreach (var dynamicHiddenName in _dynamicHiddenNames)
        {
            if (string.Equals(typeName, dynamicHiddenName, StringComparison.OrdinalIgnoreCase) ||
                typeName.StartsWith(dynamicHiddenName + ".", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [StackTraceHidden]
    private static void GetTypeCaseSensitiveThrowOnErrorPatch(ref Type? __result, ref string name, ref bool throwOnError, ref bool ignoreCase)
    {
        if (__result is null ||
            !ShouldHideType(__result) ||
            IsCallsiteThroughHiddenAssembly(2)) // ignore callsites of IsCallsiteThroughHiddenAssembly and this
            return;

        // Mimic the real failure for a type that does not exist, thrown by the runtime for trusted provenance.
        if (throwOnError)
        {
            ThrowTypeLoadExceptionFromRuntime();
            return;
        }

        __result = null;
    }

    /// <returns>Whether the given assembly name matches any currently hidden entry.</returns>
    [StackTraceHidden]
    public static bool ShouldHideAssembly(string ourAssemblyName)
    {
        if (string.IsNullOrEmpty(ourAssemblyName))
            return false;

        foreach (var (hiddenAssemblyName, exact) in _hiddenAssemblies)
        {
            if (exact)
            {
                if (ourAssemblyName == hiddenAssemblyName)
                    return true;
            }
            else
            {
                if (ourAssemblyName.Contains(hiddenAssemblyName, StringComparison.Ordinal))
                    return true;
            }
        }

        foreach (var dynamicHiddenName in _dynamicHiddenNames)
        {
            if (string.Equals(ourAssemblyName, dynamicHiddenName, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <returns>Whether the given line of a stack trace is a frame from a currently hidden type.</returns>
    [StackTraceHidden]
    private static bool StackLineMentionsHidden(string line)
    {
        var trimmed = line.TrimStart();
        if (!trimmed.StartsWith("at ", StringComparison.Ordinal))
        {
            // Non-frame markers (e.g. "--- End of stack trace ... ---") are preserved.
            return false;
        }

        if (ExtractStackDeclaringTypeName(trimmed) is not { } typeName)
        {
            // Frames without a declaring type (native or lambda_method) carry no hidden type name; only drop
            // them if they explicitly print a dynamic hidden assembly name.
            foreach (var dynamicHiddenName in _dynamicHiddenNames)
            {
                if (trimmed.Contains(dynamicHiddenName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        return IsHiddenTypeName(typeName);
    }

    [StackTraceHidden]
    private static string GetAssemblyName(Assembly assembly) => assembly.GetName().Name ?? "";

    [StackTraceHidden]
    private static AssemblyName[] HideHiddenAssemblyNames(AssemblyName[] names)
    {
        if (!names.Any(name => ShouldHideAssembly(name.Name ?? "")))
            return names;

        var filtered = names.Where(name => !ShouldHideAssembly(name.Name ?? "")).ToList();
        return BuildTypedArray(names, filtered);
    }

    [StackTraceHidden]
    private static Type[] HideHiddenTypes(Type[] unhiddenTypes)
    {
        if (!unhiddenTypes.Any(ShouldHideType))
            return unhiddenTypes;

        var filtered = unhiddenTypes.Where(type => !ShouldHideType(type)).ToList();
        return BuildTypedArray(unhiddenTypes, filtered);
    }

    /// <summary>
    ///     Copies <paramref name="items"/> into a new array with the same concrete element type as
    ///         <paramref name="template"/> (e.g. preserving RuntimeType[] vs plain Type[]).
    /// </summary>
    [StackTraceHidden]
    private static TArray[] BuildTypedArray<TArray>(TArray[] template, List<TArray> items)
    {
        var elementType = template.GetType().GetElementType() ?? typeof(TArray);
        var result = Array.CreateInstance(elementType, items.Count);
        for (var index = 0; index < items.Count; index++)
            result.SetValue(items[index], index);

        return (TArray[])result;
    }

    [StackTraceHidden]
    private static List<Assembly>? GetFilteredAssemblyList(List<Assembly> original, bool alreadyHasHidden)
    {
        var version = Volatile.Read(ref _hiddenVersion);
        lock (_filteredAssemblyListLock)
        {
            if (_filteredAssemblyLists.TryGetValue(original, out var entry) &&
                entry.Version == version &&
                entry.Count == original.Count &&
                entry.Filtered is { } cached)
                return cached;

            if (!alreadyHasHidden)
                return null;

            var filtered = new List<Assembly>(original.Count);
            foreach (var assembly in original)
            {
                if (!ShouldHideAssembly(GetAssemblyName(assembly)))
                    filtered.Add(assembly);
            }

            _filteredAssemblyLists.Remove(original);
            _filteredAssemblyLists.Add(original, new FilteredAssemblyListEntry
            {
                Count = original.Count,
                Version = version,
                Filtered = filtered,
            });
            return filtered;
        }
    }

    [StackTraceHidden]
    private static bool IsImmutableArrayOfType(object value, out Type? elementType)
    {
        elementType = null;
        var valueType = value.GetType();
        if (!valueType.IsGenericType)
            return false;

        var genericDefinition = valueType.GetGenericTypeDefinition();
        if (genericDefinition.FullName != "System.Collections.Immutable.ImmutableArray`1")
            return false;

        elementType = valueType.GetGenericArguments()[0];
        return true;
    }

    [StackTraceHidden]
    private static object? TryBuildImmutableArrayOfTypes(List<Type> filtered)
    {
        try
        {
            if (_immutableArrayStaticType is null)
            {
                var immutableAssembly = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(assembly => GetAssemblyName(assembly) == "System.Collections.Immutable");
                if (immutableAssembly is null)
                    return null;

                _immutableArrayStaticType = immutableAssembly.GetType("System.Collections.Immutable.ImmutableArray");
                _immutableArrayCreateRangeMethod = _immutableArrayStaticType?
                    .GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .FirstOrDefault(method => method.Name == "CreateRange" &&
                                              method.IsGenericMethodDefinition &&
                                              method.GetGenericArguments().Length == 1 &&
                                              method.GetParameters().Length == 1);
            }

            if (_immutableArrayCreateRangeMethod is null)
                return null;

            var closed = _immutableArrayCreateRangeMethod.MakeGenericMethod(typeof(Type));
            return closed.Invoke(null, [filtered]);
        }
        catch
        {
            return null;
        }
    }

    [StackTraceHidden]
    private static bool ShouldHideType(Type type) => ShouldHideAssembly(GetAssemblyName(type.Assembly));

    /// <summary>
    ///     Whether an assembly belongs to the engine (or is part of the runtime itself).
    /// </summary>
    [StackTraceHidden]
    private static bool IsEngineAssembly(string assemblyName)
    {
        foreach (var engineNamespace in _engineNamespaces)
        {
            if (assemblyName == engineNamespace ||
                assemblyName.StartsWith(engineNamespace + ".", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [StackTraceHidden]
    private static void DetectionVectorPatcher(ref object __result)
    {
        if (__result is null)
            return;

        // Inspect the result first. If it contains nothing hidden, return the ORIGINAL object untouched: same
        // identity and concrete runtime type (A1/A2/A3), and no stack walk at all on the common path (D1).
        switch (__result)
        {
            case Assembly[] originalAssemblies:
            {
                if (!originalAssemblies.Any(assembly => ShouldHideAssembly(GetAssemblyName(assembly))))
                    return;

                if (IsCallsiteThroughHiddenAssembly(2))
                    return;

                var filtered = originalAssemblies.Where(assembly => !ShouldHideAssembly(GetAssemblyName(assembly))).ToList();
                __result = BuildTypedArray(originalAssemblies, filtered);
                return;
            }
            case IEnumerable<Assembly> assemblyEnumerable:
            {
                var hasHidden = false;
                foreach (var assembly in assemblyEnumerable)
                {
                    if (ShouldHideAssembly(GetAssemblyName(assembly)))
                    {
                        hasHidden = true;
                        break;
                    }
                }

                if (!hasHidden)
                    return;

                if (IsCallsiteThroughHiddenAssembly(2))
                    return;

                // The engine's Assemblies property returns its own List<Assembly> field. Preserve both its
                // concrete type and (for repeated reads) its identity with a cached filtered list.
                if (assemblyEnumerable is List<Assembly> assemblyList)
                {
                    __result = GetFilteredAssemblyList(assemblyList, alreadyHasHidden: true)!;
                    return;
                }

                var filtered = assemblyEnumerable.Where(assembly => !ShouldHideAssembly(GetAssemblyName(assembly))).ToList();
                __result = filtered;
                return;
            }
            case IEnumerable<AssemblyLoadContext> assemblyLoadContextEnumerable:
            {
                var hasHidden = false;
                foreach (var context in assemblyLoadContextEnumerable)
                {
                    if (context.Name == HiddenLoadContextName)
                    {
                        hasHidden = true;
                        break;
                    }
                }

                if (!hasHidden)
                    return;

                if (IsCallsiteThroughHiddenAssembly(2))
                    return;

                __result = assemblyLoadContextEnumerable.Where(context => context.Name != HiddenLoadContextName).ToArray();
                return;
            }
            case Type[] types:
            {
                if (!types.Any(ShouldHideType))
                    return;

                if (IsCallsiteThroughHiddenAssembly(2))
                    return;

                __result = HideHiddenTypes(types);
                return;
            }
            case Type type:
            {
                if (!ShouldHideType(type))
                    return;

                if (IsCallsiteThroughHiddenAssembly(2))
                    return;

                __result = null!;
                return;
            }
            case IEnumerable<TypeInfo> assemblyTypeInfos:
            {
                if (!assemblyTypeInfos.Any(typeInfo => ShouldHideType(typeInfo)))
                    return;

                if (IsCallsiteThroughHiddenAssembly(2))
                    return;

                __result = assemblyTypeInfos.Where(typeInfo => !ShouldHideType(typeInfo)).ToArray();
                return;
            }
            // Must stay below IEnumerable<TypeInfo>: covariance makes a TypeInfo sequence match this too.
            case IEnumerable<Type> typeEnumerable:
            {
                var hasHidden = false;
                foreach (var type in typeEnumerable)
                {
                    if (ShouldHideType(type))
                    {
                        hasHidden = true;
                        break;
                    }
                }

                if (!hasHidden)
                    return;

                if (IsCallsiteThroughHiddenAssembly(2))
                    return;

                var filtered = typeEnumerable.Where(type => !ShouldHideType(type)).ToList();

                // FindAllTypes returns a boxed ImmutableArray<Type>; preserve that concrete runtime type (A2).
                if (IsImmutableArrayOfType(typeEnumerable, out _) &&
                    TryBuildImmutableArrayOfTypes(filtered) is { } immutableResult)
                {
                    __result = immutableResult;
                    return;
                }

                __result = filtered;
                return;
            }
            case AssemblyName[] assemblyNames:
            {
                if (!assemblyNames.Any(name => ShouldHideAssembly(name.Name ?? "")))
                    return;

                if (IsCallsiteThroughHiddenAssembly(2))
                    return;

                __result = HideHiddenAssemblyNames(assemblyNames);
                return;
            }
            default:
                // Throwing here would surface inside arbitrary game code. Leave the result alone instead.
                SanabiLogger.LogWarn($"Unexpected detection vector result type {__result.GetType()}; returning it unfiltered.");
                return;
        }
    }

    /// <returns>Whether any call-site of this stack is in a currently hidden assembly, except for the first <paramref name="ignoredFirst"/> frames.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)] // Keeps the frame count that ignoredFirst relies on stable.
    [StackTraceHidden]
    public static bool IsCallsiteThroughHiddenAssembly(int ignoredFirst = 2)
    {
        // Engine-view scope pretends every caller is external, so hidden code also sees the filtered result.
        if (_forceEngineView)
            return false;

        var onlyInEngine = false;
        var wasOutsideEngine = false;

        // Bounded walk: every hooked call pays for this, so do not scan an arbitrarily deep stack (D1).
        for (var index = ignoredFirst; index < ignoredFirst + MaxCallsiteFrames; index++)
        {
            var frame = new StackFrame(index, false);
            var methodInfo = frame.GetMethod();
            if (methodInfo is null)
                break;

            if (methodInfo.DeclaringType is not { } declaringType)
                continue;

            if (OverridenCallsites.Contains(methodInfo))
                return true;

            if (EngineOverridenCallsites.Contains(methodInfo))
                onlyInEngine = true;

            var assemblyName = GetAssemblyName(declaringType.Assembly);
            if (onlyInEngine && !IsEngineAssembly(assemblyName))
                wasOutsideEngine = true;

            if (ShouldHideAssembly(assemblyName))
                return true;
        }

        if (onlyInEngine)
            return !wasOutsideEngine;

        return false;
    }

    /// <returns>Whether any call-site of this stack is in the given assembly.</returns>
    public static bool IsCallsiteThroughAssembly(string assemblyName, bool exact = false)
    {
        if (string.IsNullOrEmpty(assemblyName))
            return false;

        var stackTrace = new StackTrace();
        var frames = stackTrace.GetFrames();

        foreach (var frame in frames)
        {
            if (frame.GetMethod() is not { } methodInfo ||
                methodInfo.DeclaringType is not { } declaringType)
                continue;

            var otherAssemblyName = GetAssemblyName(declaringType.Assembly);
            if (exact && otherAssemblyName == assemblyName)
                return true;
            else if (!exact && otherAssemblyName.Contains(assemblyName, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>
    ///     Runs a block as if the caller were external engine code: every call-site check inside it
    ///         returns the filtered view, even from hidden assemblies. Dispose to restore the previous state.
    /// </summary>
    /// <example>
    ///     <code>
    ///     using (AssemblyHidingManager.ForceEngineView())
    ///     {
    ///         // Assembly.GetTypes() etc. here see exactly what the engine would see.
    ///     }
    ///     </code>
    /// </example>
    public static IDisposable ForceEngineView() => new EngineViewScope();

    /// <returns>Whether an engine-view scope is currently active on this thread.</returns>
    public static bool IsEngineViewForced() => _forceEngineView;

    private sealed class EngineViewScope : IDisposable
    {
        private readonly bool _previous;

        public EngineViewScope()
        {
            _previous = _forceEngineView;
            _forceEngineView = true;
        }

        public void Dispose() => _forceEngineView = _previous;
    }

    /// <returns>Whether the stack-trace of this method's call-site was ever in any Robust/Content/OpenDreamShared namespace.</returns>
    public static bool IsCallsiteFromGame()
    {
        var stackTrace = new StackTrace();
        var frames = stackTrace.GetFrames();

        foreach (var frame in frames)
        {
            var method = frame.GetMethod();
            if (method?.DeclaringType?.Namespace is not { Length: > 0 } methodNamespace)
                continue;

            foreach (var badNamespace in _contentNamespaces)
            {
                if (methodNamespace.StartsWith(badNamespace, StringComparison.Ordinal))
                    return true;
            }
        }

        return false;
    }
}
