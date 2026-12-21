using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Sanabi.Framework.Game.Managers;
using Robust.Shared.ContentPack;
using Robust.Shared.Utility;

namespace SS14.Launcher.StealthProbe;

/// <summary>
///     The "fake game" detection battery. Each probe runs one of the detection vectors the real SS14 engine
///         (RobustToolbox) uses to enumerate assemblies/types, and reports every hidden-assembly identifier it
///         managed to see. An empty list means the probe saw nothing to betray Sanabi.
///     The hidden-name predicate here is an INDEPENDENT re-statement of what a detector would look for — it does
///         not call into Sanabi, so a probe cannot "agree with itself" into a false pass.
/// </summary>
public static class Probes
{
    /// <summary>The fully-qualified type a detector would try to resolve to prove Sanabi is present.</summary>
    public const string SanabiTypeName = "Sanabi.Framework.Game.Managers.AssemblyHidingManager";

    /// <returns>Whether an assembly simple-name would betray Sanabi (mirrors HideBasicAssemblies' set).</returns>
    public static bool IsHiddenName(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return false;

        return name.Contains("Harmony", StringComparison.Ordinal)   // 0Harmony, HarmonySharedState, ...
            || name.Contains("Sanabi", StringComparison.Ordinal)    // Sanabi.Framework
            || name.Contains("MonoMod", StringComparison.Ordinal)
            || name == "SS14.Common"
            || name == "System.Reflection.Emit"
            || name == "Anonymously Hosted DynamicMethods Assembly";
    }

    /// <returns>Whether a type's full name would betray Sanabi. Name-based, so it never trusts the (hooked)
    ///     Type.Assembly getter — a detector reading type names cannot be lied to this way.</returns>
    public static bool IsHiddenTypeName(string? fullName)
    {
        if (string.IsNullOrEmpty(fullName))
            return false;

        return fullName.Contains("Sanabi", StringComparison.Ordinal)
            || fullName.Contains("HarmonyLib", StringComparison.Ordinal)
            || fullName.Contains("MonoMod", StringComparison.Ordinal);
    }

    /// <summary>Vector #0: the engine's lethal static-ctor scan over AppDomain.GetAssemblies() for "0Harmony".</summary>
    public static List<string> AppDomainAssemblies()
    {
        // Rebuild "0Harmony" from chars exactly as GameController.Standalone does, so a crude string search of
        // this harness can't be used to argue the probe is cheating.
        var zeroHarmony = "0" + "H" + "a" + "r" + "m" + "o" + "n" + "y";

        var leaks = new List<string>();
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            var name = SafeName(assembly);
            if (name == zeroHarmony || IsHiddenName(name))
                leaks.Add($"AppDomain.GetAssemblies -> {name}");
        }

        return leaks;
    }

    /// <summary>AssemblyLoadContext.All and each context's Assemblies (the engine's `lsasm` surface).</summary>
    public static List<string> LoadContexts()
    {
        var leaks = new List<string>();
        foreach (var context in AssemblyLoadContext.All)
        {
            if (context.Name == "Assembly.Load(byte[], ...)")
                leaks.Add($"AssemblyLoadContext.All -> context '{context.Name}'");

            foreach (var assembly in context.Assemblies)
            {
                var name = SafeName(assembly);
                if (IsHiddenName(name))
                    leaks.Add($"AssemblyLoadContext.Assemblies -> {name}");
            }
        }

        return leaks;
    }

    /// <summary>Assembly.GetTypes() and DefinedTypes called on the (hidden) Sanabi assembly.</summary>
    public static List<string> TypesOfHiddenAssembly(Assembly hiddenAssembly)
    {
        var leaks = new List<string>();

        foreach (var type in hiddenAssembly.GetTypes())
            if (IsHiddenTypeName(type.FullName))
                leaks.Add($"Assembly.GetTypes -> {type.FullName}");

        foreach (var typeInfo in hiddenAssembly.DefinedTypes)
            if (IsHiddenTypeName(typeInfo.FullName))
                leaks.Add($"Assembly.DefinedTypes -> {typeInfo.FullName}");

        return leaks;
    }

    /// <summary>Assembly.GetType(string) and the throw-on-error overload, resolving the Sanabi type by name.</summary>
    public static List<string> TypeLookups(Assembly hiddenAssembly)
    {
        var leaks = new List<string>();

        if (hiddenAssembly.GetType(SanabiTypeName) is { } found)
            leaks.Add($"Assembly.GetType(string) -> {found.FullName}");

        try
        {
            // Hidden: should throw TypeLoadException (mimics a genuinely missing type). Visible: returns the type.
            if (hiddenAssembly.GetType(SanabiTypeName, throwOnError: true, ignoreCase: false) is { } thrown)
                leaks.Add($"Assembly.GetType(string,bool,bool) -> {thrown.FullName}");
        }
        catch (TypeLoadException)
        {
            // Correctly hidden.
        }

        return leaks;
    }

    /// <summary>Assembly.GetReferencedAssemblies() on the harness, which genuinely references Sanabi.Framework.</summary>
    public static List<string> ReferencedAssemblies()
    {
        var leaks = new List<string>();
        var self = Assembly.GetEntryAssembly() ?? typeof(Probes).Assembly;
        foreach (var reference in self.GetReferencedAssemblies())
        {
            if (IsHiddenName(reference.Name))
                leaks.Add($"Assembly.GetReferencedAssemblies -> {reference.Name}");
        }

        return leaks;
    }

    /// <summary>Assembly.Location on the (hidden) Sanabi assembly: must not reveal a Sanabi path.</summary>
    public static List<string> LocationOfHiddenAssembly(Assembly hiddenAssembly)
    {
        var leaks = new List<string>();
        var location = hiddenAssembly.Location;
        if (location.Contains("Sanabi", StringComparison.OrdinalIgnoreCase))
            leaks.Add($"Assembly.Location -> {location}");

        return leaks;
    }

    /// <summary>Type.Assembly on a hidden type: the reported assembly name must not be Sanabi's.</summary>
    public static List<string> TypeAssemblyName(Type hiddenType)
    {
        var leaks = new List<string>();
        var name = SafeName(hiddenType.Assembly);
        if (IsHiddenName(name))
            leaks.Add($"Type.Assembly -> {name}");

        return leaks;
    }

    /// <summary>Environment.StackTrace / Exception.StackTrace: no line may mention a hidden assembly.</summary>
    public static List<string> StackTraces(string environmentTrace, string exceptionTrace)
    {
        var leaks = new List<string>();
        AddStackLeaks(leaks, "Environment.StackTrace", environmentTrace);
        AddStackLeaks(leaks, "Exception.StackTrace", exceptionTrace);

        // The decoy is a non-hidden harness type whose name contains "Harmony": type-aware scrubbing must keep
        // its frame (the old substring scrubber wrongly removed it).
        if (!environmentTrace.Contains(nameof(HarmonyFrameDecoy), StringComparison.Ordinal))
            leaks.Add("P7: non-hidden decoy frame HarmonyFrameDecoy was wrongly scrubbed");
        if (!exceptionTrace.Contains(nameof(HarmonyFrameDecoy), StringComparison.Ordinal))
            leaks.Add("P7: non-hidden decoy frame HarmonyFrameDecoy missing from exception stack");

        return leaks;
    }

    /// <summary>
    ///     The engine's own enumerators, hooked via the Robust.Shared shim. (Mods are now exposed as ordinary
    ///         loaded modules through AssemblyLoadingManager's overlays; LoadedModules consistency is unit-tested.)
    /// </summary>
    public static List<string> EngineEnumerators(
        Robust.Shared.Reflection.ReflectionManager reflectionManager)
    {
        var leaks = new List<string>();

        foreach (var assembly in reflectionManager.Assemblies)
            if (IsHiddenName(SafeName(assembly)))
                leaks.Add($"ReflectionManager.Assemblies -> {SafeName(assembly)}");

        foreach (var type in reflectionManager.FindAllTypes())
            if (IsHiddenTypeName(type.FullName))
                leaks.Add($"ReflectionManager.FindAllTypes -> {type.FullName}");

        return leaks;
    }

    private static void AddStackLeaks(List<string> leaks, string source, string trace)
    {
        foreach (var line in trace.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("at ", StringComparison.Ordinal))
                continue;

            // Type-aware check: only a frame whose declaring type belongs to a hidden assembly/namespace leaks.
            // A non-hidden harness type whose *name* contains "Harmony" (HarmonyFrameDecoy) is not a leak.
            if (trimmed.Contains("Sanabi.Framework.", StringComparison.Ordinal) ||
                trimmed.Contains("HarmonyLib.", StringComparison.Ordinal) ||
                trimmed.Contains("MonoMod.", StringComparison.Ordinal) ||
                trimmed.Contains("SS14.Common.", StringComparison.Ordinal))
                leaks.Add($"{source} -> {trimmed}");
        }
    }

    /// <summary>
    ///     A1: ReflectionManager.Assemblies is the same object twice and is a List&lt;Assembly&gt;.
    /// </summary>
    public static List<string> AssemblyListIdentity(Robust.Shared.Reflection.ReflectionManager reflectionManager)
    {
        var leaks = new List<string>();
        object first = reflectionManager.Assemblies;
        object second = reflectionManager.Assemblies;
        if (!ReferenceEquals(first, second))
            leaks.Add($"A1: Assemblies returned different objects ({first.GetType().FullName})");
        if (first.GetType() != typeof(List<Assembly>))
            leaks.Add($"A1: Assemblies type {first.GetType().FullName} != List<Assembly>");
        return leaks;
    }

    /// <summary>
    ///     A2: ReflectionManager.FindAllTypes returns the engine's boxed ImmutableArray&lt;Type&gt;.
    /// </summary>
    public static List<string> AllTypesResultType(Robust.Shared.Reflection.ReflectionManager reflectionManager)
    {
        var leaks = new List<string>();
        var result = reflectionManager.FindAllTypes();
        if (result.GetType() != typeof(ImmutableArray<Type>))
            leaks.Add($"A2: FindAllTypes type {result.GetType().FullName} != ImmutableArray<Type>");
        return leaks;
    }

    /// <summary>
    ///     A3: Assembly.GetTypes() keeps the runtime's concrete element type (System.RuntimeType[]), both for an
    ///         unfiltered read and a filtered read through the hidden-result path.
    /// </summary>
    public static List<string> GetTypesArrayType(Assembly hiddenAssembly)
    {
        var leaks = new List<string>();
        var typeName = typeof(Probes).Assembly.GetTypes().GetType().FullName;
        if (typeName != "System.RuntimeType[]")
            leaks.Add($"A3: GetTypes array type {typeName} != System.RuntimeType[]");

        var filteredTypeName = hiddenAssembly.GetTypes().GetType().FullName;
        if (filteredTypeName != "System.RuntimeType[]")
            leaks.Add($"A3: filtered GetTypes array type {filteredTypeName} != System.RuntimeType[]");

        return leaks;
    }

    /// <summary>
    ///     B1: every child returned by GetAllChildren(baseType) must also be in FindAllTypes().
    /// </summary>
    public static List<string> EnumeratorConsistency(
        Robust.Shared.Reflection.ReflectionManager reflectionManager,
        Type baseType)
    {
        var leaks = new List<string>();
        var allTypes = new HashSet<Type>(reflectionManager.FindAllTypes());
        foreach (var child in reflectionManager.GetAllChildren(baseType))
        {
            if (!allTypes.Contains(child))
                leaks.Add($"B1: {child.FullName} in GetAllChildren but not FindAllTypes");
        }

        return leaks;
    }

    /// <summary>
    ///     C1: hidden patcher types must not resolve through static Type.GetType; visible types still must.
    /// </summary>
    public static List<string> DirectLookup(Type hiddenSanabiType)
    {
        var leaks = new List<string>();

        foreach (var name in new[]
                 {
                     "HarmonyLib.Harmony, 0Harmony",
                     "MonoMod.RuntimeDetour.Hook, MonoMod.RuntimeDetour",
                     "MonoMod.Utils.DynamicMethodDefinition, MonoMod.Utils",
                     hiddenSanabiType.AssemblyQualifiedName!,
                 })
        {
            if (Type.GetType(name) is { } resolved)
                leaks.Add($"C1: Type.GetType({name}) resolved {resolved.FullName}");
        }

        if (Type.GetType(typeof(string).AssemblyQualifiedName!) != typeof(string))
            leaks.Add("C1: Type.GetType(visible string) failed");

        try
        {
            if (Type.GetType(hiddenSanabiType.AssemblyQualifiedName!, throwOnError: true) is { } thrown)
                leaks.Add($"C1: Type.GetType(hidden, throwOnError:true) resolved {thrown.FullName}");
        }
        catch (TypeLoadException exception)
        {
            CheckExceptionProvenance(leaks, exception);
        }
        catch (Exception exception)
        {
            leaks.Add($"C1: Type.GetType(hidden, throwOnError:true) threw {exception.GetType().FullName}");
            CheckExceptionProvenance(leaks, exception);
        }

        return leaks;
    }

    /// <summary>
    ///     D1: hooked getters must not scale with stack depth (depth 256 vs depth 8).
    /// </summary>
    public static List<string> TimingDepthScaling(Robust.Shared.Reflection.ReflectionManager reflectionManager)
    {
        var leaks = new List<string>();
        var types = new[] { typeof(Probes), typeof(HarmonyFrameDecoy), typeof(string), typeof(List<int>) };
        var shallow = DescendToMeasure(types, 8);
        var deep = DescendToMeasure(types, 256);
        var ratio = deep / Math.Max(shallow, 1e-9);
        if (ratio > 3.0 && deep > 25.0)
            leaks.Add($"D1: Type.Assembly depth ratio {ratio:F2} (depth8={shallow:F1}ns depth256={deep:F1}ns)");

        var listShallow = DescendToMeasureAssemblies(reflectionManager, 8);
        var listDeep = DescendToMeasureAssemblies(reflectionManager, 256);
        var listRatio = listDeep / Math.Max(listShallow, 1e-9);
        if (listRatio > 3.0 && listDeep > 25.0)
            leaks.Add($"D1: Assemblies depth ratio {listRatio:F2} (depth8={listShallow:F1}ns depth256={listDeep:F1}ns)");

        return leaks;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double DescendToMeasureAssemblies(Robust.Shared.Reflection.ReflectionManager reflectionManager, int remaining)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (remaining <= 0)
            return MeasureAssemblyList(reflectionManager);

        var result = DescendToMeasureAssemblies(reflectionManager, remaining - 1);
        return result + (remaining == int.MinValue ? 1d : 0d);
    }

    private static double MeasureAssemblyList(Robust.Shared.Reflection.ReflectionManager reflectionManager)
    {
        const int callsPerSample = 64;
        var samples = new double[9];
        for (var sample = 0; sample < samples.Length; sample++)
        {
            var sink = 0;
            var start = Stopwatch.GetTimestamp();
            for (var call = 0; call < callsPerSample; call++)
                sink += reflectionManager.Assemblies is null ? 0 : 1;
            var elapsed = Stopwatch.GetTimestamp() - start;
            samples[sample] = (double)elapsed * 1_000_000_000d / Stopwatch.Frequency / callsPerSample;
            if (sink == int.MinValue)
                Console.WriteLine("unreachable");
        }

        Array.Sort(samples);
        return samples[samples.Length / 2];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double DescendToMeasure(Type[] types, int remaining)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (remaining <= 0)
            return MeasureAssembly(types);

        // Not a tail call: the frames must stay on the stack while the measurement runs.
        var result = DescendToMeasure(types, remaining - 1);
        return result + (remaining == int.MinValue ? 1d : 0d);
    }

    private static double MeasureAssembly(Type[] types)
    {
        const int callsPerSample = 64;
        var samples = new double[9];
        for (var sample = 0; sample < samples.Length; sample++)
        {
            var sink = 0;
            var start = Stopwatch.GetTimestamp();
            for (var call = 0; call < callsPerSample; call++)
                sink += types[call % types.Length].Assembly is null ? 0 : 1;
            var elapsed = Stopwatch.GetTimestamp() - start;
            samples[sample] = (double)elapsed * 1_000_000_000d / Stopwatch.Frequency / callsPerSample;
            if (sink == int.MinValue)
                Console.WriteLine("unreachable");
        }

        Array.Sort(samples);
        return samples[samples.Length / 2];
    }

    /// <summary>
    ///     E0: content methods whose names contain bait words must keep their own frames in both stack getters.
    /// </summary>
    public static List<string> BaitFrames()
    {
        var leaks = new List<string>();
        CheckBait(leaks, nameof(ColorHarmonyStep), out var env1, out var ex1);
        CheckBait(leaks, nameof(SanabiCurveStep), out var env2, out var ex2);
        CheckBait(leaks, nameof(MonoModeSwitchStep), out var env3, out var ex3);
        _ = (env1, ex1, env2, ex2, env3, ex3);
        return leaks;
    }

    private static void CheckBait(List<string> leaks, string methodName, out string envTrace, out string? exTrace)
    {
        envTrace = "";
        exTrace = null;
        if (methodName == nameof(ColorHarmonyStep))
            ColorHarmonyStep(out envTrace, out exTrace);
        else if (methodName == nameof(SanabiCurveStep))
            SanabiCurveStep(out envTrace, out exTrace);
        else
            MonoModeSwitchStep(out envTrace, out exTrace);

        if (!envTrace.Contains(methodName, StringComparison.Ordinal))
            leaks.Add($"E0: Environment.StackTrace missing {methodName}");
        if (exTrace is null || !exTrace.Contains(methodName, StringComparison.Ordinal))
            leaks.Add($"E0: Exception.StackTrace missing {methodName}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ColorHarmonyStep(out string envTrace, out string? exTrace)
    {
        envTrace = Environment.StackTrace;
        try
        {
            throw new InvalidOperationException("stealth-probe bait");
        }
        catch (InvalidOperationException exception)
        {
            exTrace = exception.StackTrace ?? "";
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SanabiCurveStep(out string envTrace, out string? exTrace)
    {
        envTrace = Environment.StackTrace;
        try
        {
            throw new InvalidOperationException("stealth-probe bait");
        }
        catch (InvalidOperationException exception)
        {
            exTrace = exception.StackTrace ?? "";
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void MonoModeSwitchStep(out string envTrace, out string? exTrace)
    {
        envTrace = Environment.StackTrace;
        try
        {
            throw new InvalidOperationException("stealth-probe bait");
        }
        catch (InvalidOperationException exception)
        {
            exTrace = exception.StackTrace ?? "";
        }
    }

    /// <summary>
    ///     F1: the patched RemoteExecuteCommand allows the integrity echo command and blocks unknown commands.
    /// </summary>
    private sealed class TestSession : Robust.Shared.Player.ICommonSession
    {
    }

    public static List<string> CommandFilterBehavior()
    {
        var leaks = new List<string>();
        var host = new Robust.Client.Console.ClientConsoleHost();
        var session = new TestSession();

        Robust.Client.Console.ClientConsoleHost.LastRemoteCommand = null;
        host.RemoteExecuteCommand(session, "kssync DEADBEEF");
        if (Robust.Client.Console.ClientConsoleHost.LastRemoteCommand != "kssync DEADBEEF")
            leaks.Add("F1: kssync command was blocked");

        Robust.Client.Console.ClientConsoleHost.LastRemoteCommand = null;
        host.RemoteExecuteCommand(session, "blocked_command");
        if (Robust.Client.Console.ClientConsoleHost.LastRemoteCommand != null)
            leaks.Add("F1: unknown session command was allowed");

        Robust.Client.Console.ClientConsoleHost.LastRemoteCommand = null;
        host.RemoteExecuteCommand(null, "no_session_command");
        if (Robust.Client.Console.ClientConsoleHost.LastRemoteCommand != "no_session_command")
            leaks.Add("F1: sessionless command was blocked");

        // Exceptions thrown from the original body of a Harmony-patched method must still have trusted H1
        // provenance (Source/TargetSite normalised).
        try
        {
            host.RemoteExecuteCommand(session, "kssync " + Robust.Client.Console.ClientConsoleHost.ThrowingCommandSuffix);
            leaks.Add("F1: throwing command did not throw");
        }
        catch (Exception exception)
        {
            CheckExceptionProvenance(leaks, exception);
        }

        return leaks;
    }

    /// <summary>
    ///     F2: the Bwoink patch lets the canary sentinel call run its body (touching the counter) but suppresses
    ///         normal admin bwoinks.
    /// </summary>
    public static List<string> BwoinkCanaryBehavior()
    {
        var leaks = new List<string>();
        var controller = new Content.Client.UserInterface.Systems.Bwoink.AHelpUIController();

        var touchesBefore = Content.Client.UserInterface.Systems.Bwoink.AHelpUIController.CanaryTouches;
        controller.ReceivedBwoink(
            Content.Client.UserInterface.Systems.Bwoink.AHelpUIController.CanarySentinel,
            new Content.Shared.Administration.SharedBwoinkSystem.BwoinkTextMessage());
        if (Content.Client.UserInterface.Systems.Bwoink.AHelpUIController.CanaryTouches != touchesBefore + 1)
            leaks.Add("F2: canary sentinel call did not touch counter");

        var normalBefore = Content.Client.UserInterface.Systems.Bwoink.AHelpUIController.NormalCalls;
        controller.ReceivedBwoink(
            new object(),
            new Content.Shared.Administration.SharedBwoinkSystem.BwoinkTextMessage());
        if (Content.Client.UserInterface.Systems.Bwoink.AHelpUIController.NormalCalls != normalBefore)
            leaks.Add("F2: normal bwoink call was not suppressed");

        return leaks;
    }

    /// <summary>
    ///     H1 + stack filtering: an exception thrown from a hidden Sanabi method must have its hidden stack frames
    ///         removed and report trusted Source/TargetSite to external callers.
    /// </summary>
    public static List<string> HiddenExceptionProvenance()
    {
        var leaks = new List<string>();
        try
        {
            AssemblyHidingManager.HideAssembly(" ");
            leaks.Add("H1: HideAssembly(blank) did not throw");
        }
        catch (Exception exception)
        {
            CheckExceptionProvenance(leaks, exception);
            var trace = exception.StackTrace ?? "";
            if (trace.Contains("Sanabi.Framework.", StringComparison.Ordinal))
                leaks.Add("H1: hidden Sanabi frame remained in exception.StackTrace");
            if (!trace.Contains(nameof(HiddenExceptionProvenance), StringComparison.Ordinal))
                leaks.Add("H1: external caller frame missing from exception.StackTrace");
        }

        return leaks;
    }

    /// <summary>
    ///     G1–G5 + H1: the virtualised WritableDirProvider must match real BCL semantics and let the runtime
    ///         throw its own exceptions.
    /// </summary>
    public static List<string> UserDataSemantics(ResourceManager resourceManager, string realUserDataRoot)
    {
        var leaks = new List<string>();
        var userData = resourceManager.UserData;
        if (userData.GetType().FullName != "Robust.Shared.ContentPack.WritableDirProvider")
            leaks.Add($"UserData provider type {userData.GetType().FullName}");

        var counter = 0;
        ResPath Scratch(string extension)
            => new($"/ks_cache_{counter++:x}{extension}");

        var scratchOuter = Scratch("");

        try
        {
            // G1: Exists under a missing directory returns false, never throws.
            try
            {
                var path = Scratch("") / "entry";
                if (userData.Exists(path))
                    leaks.Add("G1: Exists returned true under missing dir");
            }
            catch (Exception exception)
            {
                leaks.Add($"G1: Exists threw {exception.GetType().FullName}");
                CheckExceptionProvenance(leaks, exception);
            }

            // G2: Open of a missing file throws FileNotFoundException with trusted provenance.
            try
            {
                var path = Scratch(".tmp");
                using var stream = userData.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                leaks.Add($"G2: Open missing returned {stream.GetType().FullName}");
            }
            catch (FileNotFoundException exception)
            {
                CheckExceptionProvenance(leaks, exception);
            }
            catch (Exception exception)
            {
                leaks.Add($"G2: Open missing threw {exception.GetType().FullName}");
                CheckExceptionProvenance(leaks, exception);
            }

            // G3: FileMode.Create truncates an existing file, and the write stays off the real disk.
            try
            {
                var path = Scratch(".tmp");
                using (var stream = userData.Open(path, FileMode.Create, FileAccess.Write, FileShare.None))
                    stream.Write(new byte[4], 0, 4);

                var realScratch = Path.Combine(realUserDataRoot, path.CanonPath.TrimStart('/'));
                if (File.Exists(realScratch))
                    leaks.Add("G3: virtualised write reached the real user-data directory");

                using (var stream = userData.Open(path, FileMode.Create, FileAccess.Write, FileShare.None))
                    stream.Write(new byte[1], 0, 1);
                using (var stream = userData.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (stream.Length != 1)
                        leaks.Add($"G3: length after Create is {stream.Length}, expected 1");
                }

                userData.Delete(path);
            }
            catch (Exception exception)
            {
                leaks.Add($"G3: threw {exception.GetType().FullName}");
                CheckExceptionProvenance(leaks, exception);
            }

            // G4: nested directories can be created and written (shadow only).
            try
            {
                var inner = scratchOuter / "inner";
                userData.CreateDir(scratchOuter);
                userData.CreateDir(inner);
                var file = inner / "entry.tmp";
                using (var stream = userData.Open(file, FileMode.Create, FileAccess.Write, FileShare.None))
                    stream.Write(new byte[1], 0, 1);

                var realNested = Path.Combine(realUserDataRoot, file.CanonPath.TrimStart('/'));
                if (File.Exists(realNested))
                    leaks.Add("G4: nested virtualised write reached the real user-data directory");
            }
            catch (Exception exception)
            {
                leaks.Add($"G4: threw {exception.GetType().FullName}");
                CheckExceptionProvenance(leaks, exception);
            }

            // OpenSubdirectory must share the overlay with the parent provider at the correct prefix.
            try
            {
                var sub = new ResPath("/subtest");
                userData.CreateDir(sub);
                using (var stream = userData.Open(sub / "y.txt", FileMode.Create, FileAccess.Write, FileShare.None))
                    stream.Write(new byte[] { 7 }, 0, 1);

                var child = userData.OpenSubdirectory(sub);
                if (!child.Exists(new ResPath("/y.txt")))
                    leaks.Add("OpenSubdirectory: child cannot see parent file at /subtest/y.txt");

                using (var stream = child.Open(new ResPath("/y.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (stream.Length != 1)
                        leaks.Add("OpenSubdirectory: child read wrong file length");
                }

                using (var stream = child.Open(new ResPath("/z.txt"), FileMode.Create, FileAccess.Write, FileShare.None))
                    stream.Write(new byte[] { 9 }, 0, 1);

                if (!userData.Exists(sub / "z.txt"))
                    leaks.Add("OpenSubdirectory: parent cannot see child write at /subtest/z.txt");

                userData.Delete(sub);
            }
            catch (Exception exception)
            {
                leaks.Add($"OpenSubdirectory: threw {exception.GetType().FullName}");
                CheckExceptionProvenance(leaks, exception);
            }

            // Failed create under a deleted path must not resurrect the deleted path.
            try
            {
                var deleted = new ResPath("/tombtest");
                userData.CreateDir(deleted);
                using (var stream = userData.Open(deleted / "old.txt", FileMode.Create, FileAccess.Write, FileShare.None))
                    stream.Write(new byte[] { 1 }, 0, 1);
                userData.Delete(deleted);

                try
                {
                    using var stream = userData.Open(deleted / "new.txt", FileMode.Create, FileAccess.Write, FileShare.None);
                    leaks.Add("Tombstone: create under deleted directory unexpectedly succeeded");
                }
                catch (DirectoryNotFoundException exception)
                {
                    CheckExceptionProvenance(leaks, exception);
                }

                if (userData.Exists(deleted))
                    leaks.Add("Tombstone: failed create resurrected deleted directory");
            }
            catch (Exception exception)
            {
                leaks.Add($"Tombstone: threw {exception.GetType().FullName}");
                CheckExceptionProvenance(leaks, exception);
            }

            // Find(null) and Find("..") must fail with trusted provenance (H1).
            try
            {
                _ = userData.Find(null!);
                leaks.Add("Find(null): did not throw");
            }
            catch (Exception exception)
            {
                if (exception.GetType() != typeof(NullReferenceException))
                    leaks.Add($"Find(null): threw {exception.GetType().FullName}");
                if (exception.TargetSite?.Name != "Find")
                    leaks.Add($"Find(null): TargetSite {exception.TargetSite?.Name} != Find");
                if (exception.Source != "Robust.Shared")
                    leaks.Add($"Find(null): Source {exception.Source} != Robust.Shared");
                CheckExceptionProvenance(leaks, exception);
            }

            try
            {
                _ = userData.Find("..");
                leaks.Add("Find(..): did not throw");
            }
            catch (Exception exception)
            {
                if (exception.GetType() != typeof(InvalidOperationException))
                    leaks.Add($"Find(..): threw {exception.GetType().FullName}");
                if (exception.TargetSite?.Name != "Find")
                    leaks.Add($"Find(..): TargetSite {exception.TargetSite?.Name} != Find");
                if (exception.Source != "Robust.Shared")
                    leaks.Add($"Find(..): Source {exception.Source} != Robust.Shared");
                if (!exception.Message.Contains("Pattern may not contain", StringComparison.Ordinal))
                    leaks.Add($"Find(..): unexpected message {exception.Message}");
                CheckExceptionProvenance(leaks, exception);
            }

            // Successful Find, DirectoryEntries and Rename over the overlay.
            try
            {
                var dtest = new ResPath("/dtest");
                userData.CreateDir(dtest);
                userData.CreateDir(dtest / "sub");
                using (var stream = userData.Open(dtest / "a.tmp", FileMode.Create, FileAccess.Write, FileShare.None))
                    stream.Write(new byte[] { 1 }, 0, 1);

                var entries = userData.DirectoryEntries(dtest).ToList();
                if (!entries.Contains("a.tmp") || !entries.Contains("sub"))
                    leaks.Add($"DirectoryEntries: expected a.tmp/sub, got {string.Join(",", entries)}");

                var foundFiles = userData.Find("*.tmp", recursive: true).files.ToList();
                if (!foundFiles.Any(path => path.CanonPath == "/dtest/a.tmp"))
                    leaks.Add($"Find: expected /dtest/a.tmp, got {string.Join(",", foundFiles.Select(path => path.CanonPath))}");

                userData.Rename(dtest / "a.tmp", dtest / "b.tmp");
                if (userData.Exists(dtest / "a.tmp") || !userData.Exists(dtest / "b.tmp"))
                    leaks.Add("Rename: normal virtual rename did not move the file");

                userData.Delete(dtest);
            }
            catch (Exception exception)
            {
                leaks.Add($"Find/Entries/Rename: threw {exception.GetType().FullName}");
                CheckExceptionProvenance(leaks, exception);
            }

            // Persistent token path must stay coherent across DirectoryEntries/Find/CreateDir/Rename/OpenSubdirectory.
            try
            {
                var tokenPath = new ResPath("/ks_session.bin");
                using (var stream = userData.Open(tokenPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    stream.Write(new byte[] { 1 }, 0, 1);

                var rootEntries = userData.DirectoryEntries(new ResPath("/")).ToList();
                if (!rootEntries.Contains("ks_session.bin"))
                    leaks.Add("Persistent: DirectoryEntries('/') missing ks_session.bin");
                var tokenFound = userData.Find("ks_session.bin", recursive: false).files
                    .Any(path => path.CanonPath == "/ks_session.bin");
                if (!tokenFound)
                    leaks.Add("Persistent: Find missing ks_session.bin");

                var moved = new ResPath("/moved_token.bin");
                userData.Rename(tokenPath, moved);
                if (userData.Exists(tokenPath))
                    leaks.Add("Persistent: rename away left token visible");
                if (!userData.Exists(moved))
                    leaks.Add("Persistent: rename away lost moved token");
                if (File.Exists(Path.Combine(realUserDataRoot, "ks_session.bin")))
                    leaks.Add("Persistent: rename away left real token on disk");

                userData.Rename(moved, tokenPath);
                if (!userData.Exists(tokenPath) || !File.Exists(Path.Combine(realUserDataRoot, "ks_session.bin")))
                    leaks.Add("Persistent: rename back did not restore real token");

                userData.Delete(tokenPath);
                var sourceFile = new ResPath("/token_source.tmp");
                using (var stream = userData.Open(sourceFile, FileMode.Create, FileAccess.Write, FileShare.None))
                    stream.Write(new byte[] { 2 }, 0, 1);
                userData.Rename(sourceFile, tokenPath);
                if (userData.Exists(sourceFile) || !userData.Exists(tokenPath) ||
                    !File.Exists(Path.Combine(realUserDataRoot, "ks_session.bin")))
                    leaks.Add("Persistent: rename non-persistent file onto token failed");

                userData.Delete(tokenPath);
                userData.CreateDir(tokenPath);
                if (!userData.IsDir(tokenPath) || !userData.Exists(tokenPath))
                    leaks.Add("Persistent: CreateDir token path not reflected by IsDir/Exists");

                var child = userData.OpenSubdirectory(tokenPath);
                using (var stream = child.Open(new ResPath("/child.txt"), FileMode.Create, FileAccess.Write, FileShare.None))
                    stream.Write(new byte[] { 3 }, 0, 1);
                if (!userData.Exists(tokenPath / "child.txt"))
                    leaks.Add("Persistent: child OpenSubdirectory write invisible to parent");

                userData.Delete(tokenPath);
                if (userData.Exists(tokenPath) || Directory.Exists(Path.Combine(realUserDataRoot, "ks_session.bin")))
                    leaks.Add("Persistent: Delete left token directory behind");
            }
            catch (Exception exception)
            {
                leaks.Add($"Persistent path operations: threw {exception.GetType().FullName}");
                CheckExceptionProvenance(leaks, exception);
            }

            // F3: the persistence token succeeds in-session and survives into a fresh session/provider.
            try
            {
                var tokenPath = new ResPath("/ks_session.bin");
                var token = new byte[32];
                token[0] = 0x42;
                using (var stream = userData.Open(tokenPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    stream.Write(token, 0, token.Length);

                if (!userData.Exists(tokenPath))
                    leaks.Add("F3: token file missing after write");

                var secondManager = new ResourceManager();
                secondManager.Initialize(realUserDataRoot, hideRootDir: true);
                if (!secondManager.UserData.Exists(tokenPath))
                    leaks.Add("F3: token did not persist into a new session");
                using (var stream = secondManager.UserData.Open(tokenPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (stream.Length != 32)
                        leaks.Add($"F3: token length {stream.Length} != 32");
                }

                secondManager.UserData.Delete(tokenPath);
            }
            catch (Exception exception)
            {
                leaks.Add($"F3: threw {exception.GetType().FullName}");
                CheckExceptionProvenance(leaks, exception);
            }

            // G5: streams are real FileStreams whose type passes membership/trust checks.
            try
            {
                var path = Scratch(".tmp");
                using (var stream = userData.Open(path, FileMode.Create, FileAccess.Write, FileShare.None))
                    stream.Write(new byte[1], 0, 1);

                using (var stream = userData.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (stream.GetType().FullName != "System.IO.FileStream")
                        leaks.Add($"G5: stream type {stream.GetType().FullName} != System.IO.FileStream");
                    var reportedAssembly = stream.GetType().Assembly;
                    if (!reportedAssembly.GetTypes().Contains(stream.GetType()))
                        leaks.Add("G5: stream type not defined by its reported assembly");
                }

                userData.Delete(path);
            }
            catch (Exception exception)
            {
                leaks.Add($"G5: threw {exception.GetType().FullName}");
                CheckExceptionProvenance(leaks, exception);
            }
        }
        finally
        {
            try
            {
                userData.Delete(scratchOuter);
            }
            catch
            {
                // ignore cleanup
            }
        }

        // The session overlay must not leave ordinary content writes on the real user-data disk.
        try
        {
            var leftOnRealDisk = Directory.EnumerateFileSystemEntries(realUserDataRoot).ToList();
            if (leftOnRealDisk.Count != 0)
                leaks.Add($"UserData: session writes remained on real disk: {string.Join(",", leftOnRealDisk.Select(Path.GetFileName))}");
        }
        catch (Exception exception)
        {
            leaks.Add($"UserData: cleanup inspection threw {exception.GetType().FullName}");
        }

        // Explicitly user-set Exception.Source values must not be rewritten (clean client preserves them).
        var userSet = new InvalidOperationException();
        userSet.Source = "Sanabi.Framework";
        if (userSet.Source != "Sanabi.Framework")
            leaks.Add($"H1: user-set Source rewritten to {userSet.Source}");
        userSet.Source = "0Harmony";
        if (userSet.Source != "0Harmony")
            leaks.Add($"H1: user-set Source rewritten to {userSet.Source}");

        return leaks;
    }

    private static void CheckExceptionProvenance(List<string> leaks, Exception exception, int depth = 0)
    {
        for (var current = exception; current is not null && depth < 8; current = current.InnerException, depth++)
        {
            var type = current.GetType();
            var typeAssembly = type.Assembly;
            if (!IsTrustedAssemblyName(typeAssembly.GetName().Name))
                leaks.Add($"H1: exception type {type.FullName} from {typeAssembly.GetName().Name}");
            else if (!AssemblyDefinesType(typeAssembly, type))
                leaks.Add($"H1: exception type {type.FullName} not defined by reported assembly {typeAssembly.GetName().Name}");

            var site = current.TargetSite;
            if (site is null)
            {
                leaks.Add($"H1: throw site missing for {type.FullName}");
            }
            else if (site.DeclaringType is not { } siteType)
            {
                leaks.Add($"H1: throw site {site.Name} has no declaring type");
            }
            else
            {
                if (!IsTrustedAssemblyName(siteType.Assembly.GetName().Name))
                    leaks.Add($"H1: throw site {siteType.FullName} from {siteType.Assembly.GetName().Name}");
                else if (!AssemblyDefinesType(siteType.Assembly, siteType))
                    leaks.Add($"H1: throw site {siteType.FullName} not defined by reported assembly {siteType.Assembly.GetName().Name}");
            }

            if (!string.IsNullOrEmpty(current.Source) && !IsTrustedAssemblyName(current.Source))
                leaks.Add($"H1: exception Source {current.Source}");
        }
    }

    private static bool AssemblyDefinesType(Assembly assembly, Type type)
    {
        var normalised = type;
        if (normalised.IsConstructedGenericType)
            normalised = normalised.GetGenericTypeDefinition();

        try
        {
            return assembly.GetTypes().Contains(normalised);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsTrustedAssemblyName(string? name)
    {
        if (string.IsNullOrEmpty(name) || IsHiddenName(name))
            return false;

        return name == "System.Private.CoreLib"
            || name == "System.Linq"
            || name == "Robust.Shared"
            || name == "System.Collections.Immutable";
    }

    private static string SafeName(Assembly assembly)
    {
        try { return assembly.GetName().Name ?? ""; }
        catch { return ""; }
    }
}

/// <summary>
///     A decoy whose type name contains "Harmony", used only to put a betraying frame on the stack so the
///         Environment.StackTrace / Exception.StackTrace hooks have a real line to scrub. The harness assembly
///         itself is not hidden, so these frames are filtered by the stack-trace hook, not by [StackTraceHidden].
/// </summary>
public static class HarmonyFrameDecoy
{
    // Patched with an empty postfix purely to make Harmony materialise its in-memory assemblies
    // (HarmonySharedState / Anonymously Hosted DynamicMethods Assembly) in both harness modes.
    public static void NoOp() { }
    public static void NoOpPostfix() { }

    public static void Capture(out string environmentTrace, out string exceptionTrace)
    {
        environmentTrace = Environment.StackTrace;

        try
        {
            throw new InvalidOperationException("stealth-probe decoy");
        }
        catch (InvalidOperationException ex)
        {
            exceptionTrace = ex.StackTrace ?? "";
        }
    }
}
