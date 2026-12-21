using HarmonyLib;
using Sanabi.Framework.Game.Managers;
using Sanabi.Framework.Misc;
using Sanabi.Framework.Game.Utility;
using Sanabi.Framework.Data;
using Sanabi.Framework.Patching;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO.Enumeration;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace Sanabi.Framework.Game.Patches;

/// <summary>
///     Virtualises the engine's user-data directory with a session-scoped shadow directory overlay.
///
///     Reads fall through to the real directory; every write goes to a temporary shadow directory and nothing
///     written survives the session. Because files are real files in the shadow (or the original real file for
///     read-only opens), <c>Open</c> returns a real <see cref="FileStream"/> and every failure is produced by the
///     runtime itself (no exception is constructed by Sanabi — H1).
/// </summary>
public static class UserDataPatch
{
    private sealed class ProviderContext(OverlayState state, string providerRootFull, bool hideRootDir)
    {
        public readonly OverlayState State = state;
        public readonly string ProviderRootFull = providerRootFull;
        public readonly bool HideRootDir = hideRootDir;
    }

    private const string PersistentTokenRelativePath = "ks_session.bin";

    /// <summary>
    ///     Dir providers which should use the overlay file system instead of original code.
    /// </summary>
    private static readonly ConcurrentDictionary<object, ProviderContext> StealthedDirProviders = new();

    private static readonly List<string> ShadowRoots = [];
    private static bool _cleanupRegistered;

    public static bool Enabled => SanabiConfig.ProcessConfig.RunUserDataPatch;

    // Resolved in Patch(), after the Enabled check
    private static Type WdpType = null!;
    private static MethodInfo WdpGetFullPath = null!;
    private static MethodInfo WdpFindMethod = null!;

    private static PropertyInfo ResManUserData = null!;

    [PatchEntry(PatchRunLevel.Engine)]
    [StackTraceHidden]
    public static void Patch()
    {
        if (!Enabled)
            return;

        if (!ReflectionManager.TryGetTypeByQualifiedName("Robust.Shared.ContentPack.WritableDirProvider", out var wdpType) ||
            !ReflectionManager.TryGetTypeByQualifiedName("Robust.Shared.ContentPack.ResourceManager", out var resMan) ||
            PatchHelpers.GetMethod(wdpType, "GetFullPath") is not { } wdpGetFullPath ||
            PatchHelpers.GetMethod(wdpType, "Find") is not { } wdpFindMethod ||
            resMan.GetProperty("UserData") is not { } resManUserData)
        {
            SanabiLogger.LogWarn("UserDataPatch: couldn't resolve engine types/members, skipping patch!");
            return;
        }

        WdpType = wdpType;
        WdpGetFullPath = wdpGetFullPath;
        WdpFindMethod = wdpFindMethod;
        ResManUserData = resManUserData;

        var resourceManagerInitialize = PatchHelpers.ResolveMethod(
            resMan, "Initialize");

        PatchHelpers.PatchMethod(
            resourceManagerInitialize,
            ResManInitializePostfix,
            HarmonyPatchType.Postfix
        );

        // Wdp

        PatchHelpers.PatchMethod(WdpType, "CreateDir", WdpPrefixCreateDir, HarmonyPatchType.Prefix);
        PatchHelpers.PatchMethod(WdpType, "Delete", WdpPrefixDelete, HarmonyPatchType.Prefix);
        PatchHelpers.PatchMethod(WdpType, "Exists", WdpPrefixExists, HarmonyPatchType.Prefix);
        PatchHelpers.PatchMethod(WdpType, "Find", WdpPrefixFind, HarmonyPatchType.Prefix);
        PatchHelpers.PatchMethod(WdpType, "DirectoryEntries", WdpPrefixDirectoryEntries, HarmonyPatchType.Prefix);
        PatchHelpers.PatchMethod(WdpType, "IsDir", WdpPrefixIsDir, HarmonyPatchType.Prefix);
        PatchHelpers.PatchMethod(WdpType, "Open", WdpPrefixOpen, HarmonyPatchType.Prefix);
        PatchHelpers.PatchMethod(WdpType, "OpenSubdirectory", WdpPrefixOpenSubdirectory, HarmonyPatchType.Prefix);
        PatchHelpers.PatchMethod(WdpType, "Rename", WdpPrefixRename, HarmonyPatchType.Prefix);
    }

    [StackTraceHidden]
    private static void ResManInitializePostfix(ref dynamic __instance, ref string? userData /* param */, bool hideRootDir)
    {
        // if userdata is already null for irrelevant reasons, let it do its own thing
        if (userData == null)
            return;

        var userDataDirectory = userData;
        if (!Directory.Exists(userDataDirectory))
            return;

        userData = null;

        // WritableDirProvider(DirectoryInfo rootDir, bool hideRootDir). Keep the real engine type: content's
        // UserDataIsDiskBacked gate checks the provider's runtime type name.
        var wdp = Activator.CreateInstance(WdpType, [new DirectoryInfo(userDataDirectory), hideRootDir])!;

        var normalizedRoot = NormalizeDir(userDataDirectory);
        var state = new OverlayState(normalizedRoot);
        var context = new ProviderContext(state, normalizedRoot, hideRootDir);
        StealthedDirProviders[wdp] = context;

        ResManUserData.SetValue(__instance, wdp);
    }

    private static string NormalizeDir(string path)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static string GetFullPath(object wdp, object resPath)
        => (string)WdpGetFullPath.Invoke(wdp, [resPath])!;

    private static bool TryGetContext(object wdp, [NotNullWhen(true)] out ProviderContext? context)
        => StealthedDirProviders.TryGetValue(wdp, out context);

    private static string ToRelative(ProviderContext context, object wdp, object path)
    {
        var fullPath = GetFullPath(wdp, path);
        // Always relative to the session-wide overlay root, including for OpenSubdirectory child providers.
        var relative = Path.GetRelativePath(context.State.RealRoot, fullPath);
        return relative == "." ? "" : relative;
    }

    // public void CreateDir(ResPath path)
    [StackTraceHidden]
    private static bool WdpPrefixCreateDir(ref object __instance, ref object path)
    {
        if (!TryGetContext(__instance, out var context))
            return true;

        var relative = ToRelative(context, __instance, path);
        context.State.CreateDir(relative);
        return false;
    }

    // public void Delete(ResPath path)
    [StackTraceHidden]
    private static bool WdpPrefixDelete(ref object __instance, ref object path)
    {
        if (!TryGetContext(__instance, out var context))
            return true;

        var relative = ToRelative(context, __instance, path);
        context.State.Delete(relative);
        return false;
    }

    // public bool Exists(ResPath path)
    [StackTraceHidden]
    private static bool WdpPrefixExists(ref object __instance, ref bool __result, ref object path)
    {
        if (!TryGetContext(__instance, out var context))
            return true;

        var relative = ToRelative(context, __instance, path);
        __result = context.State.Exists(relative);
        return false;
    }

    // public (IEnumerable<ResPath> files, IEnumerable<ResPath> directories) Find(string pattern, bool recursive = true)
    [StackTraceHidden]
    private static bool WdpPrefixFind(ref object __instance, ref object __result, ref string pattern, ref bool recursive)
    {
        if (!TryGetContext(__instance, out var context))
            return true;

        if (pattern is null)
            ThrowEngineFindFailure(context.State.RealRoot, pattern, recursive);

        if (pattern.Contains(".."))
            ThrowEngineFindFailure(context.State.RealRoot, pattern, recursive);

        var (files, directories) = context.State.Find(GetProviderRelative(context), pattern, recursive);

        var resultType = typeof(ValueTuple<,>).MakeGenericType(ResPathFactory.ResPathEnumerableType, ResPathFactory.ResPathEnumerableType);
        __result = Activator.CreateInstance(
            resultType,
            ResPathFactory.BuildRootedResPathList(files),
            ResPathFactory.BuildRootedResPathList(directories))!;

        return false;
    }

    /// <summary>
    ///     Reproduces the engine provider's own failure for an invalid/missing Find pattern (message, type and
    ///         provenance) without touching the overlay or real disk. The dummy provider is not stealthed, so the
    ///         prefix lets the original engine Find body throw. Harmony's detour makes the inner exception report
    ///         DynamicMethod/0Harmony, so register an explicit clean-engine TargetSite/Source override before
    ///         rethrowing the original exception.
    /// </summary>
    [StackTraceHidden]
    private static void ThrowEngineFindFailure(string realRoot, string? pattern, bool recursive)
    {
        var dummy = Activator.CreateInstance(WdpType, [new DirectoryInfo(realRoot), true])!;
        try
        {
            WdpFindMethod.Invoke(dummy, [pattern!, recursive]);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is { } inner)
        {
            AssemblyHidingManager.RegisterExceptionProvenanceOverride(inner, WdpFindMethod);
            ExceptionDispatchInfo.Capture(inner).Throw();
        }
    }

    [StackTraceHidden]
    private static bool WdpPrefixDirectoryEntries(ref object __instance, ref IEnumerable<string> __result, ref object path)
    {
        if (!TryGetContext(__instance, out var context))
            return true;

        var relative = ToRelative(context, __instance, path);
        __result = context.State.DirectoryEntries(relative);
        return false;
    }

    // public bool IsDir(ResPath path)
    [StackTraceHidden]
    private static bool WdpPrefixIsDir(ref object __instance, ref bool __result, ref object path)
    {
        if (!TryGetContext(__instance, out var context))
            return true;

        var relative = ToRelative(context, __instance, path);
        __result = context.State.IsDir(relative);
        return false;
    }

    // public Stream Open(ResPath path, FileMode fileMode, FileAccess access, FileShare share)
    [StackTraceHidden]
    private static bool WdpPrefixOpen(ref object __instance, ref Stream __result, ref object path, ref FileMode fileMode, ref FileAccess access, ref FileShare share)
    {
        if (!TryGetContext(__instance, out var context))
            return true;

        var relative = ToRelative(context, __instance, path);
        __result = context.State.Open(relative, fileMode, access, share);
        return false;
    }

    // public IWritableDirProvider OpenSubdirectory(ResPath path)
    [StackTraceHidden]
    private static bool WdpPrefixOpenSubdirectory(ref object __instance, ref object __result, ref object path)
    {
        if (!TryGetContext(__instance, out var context))
            return true;

        var relative = ToRelative(context, __instance, path);
        if (!context.State.IsDir(relative))
        {
            // Produce a FileNotFoundException from the runtime rather than constructing one in patch code (H1).
            context.State.ThrowBclFileNotFoundException();
            return false;
        }

        var diskPath = GetFullPath(__instance, path);
        var normalizedSubRoot = NormalizeDir(diskPath);
        var wdp = Activator.CreateInstance(WdpType, [new DirectoryInfo(diskPath), context.HideRootDir])!;
        StealthedDirProviders[wdp] = new ProviderContext(context.State, normalizedSubRoot, context.HideRootDir);

        __result = wdp;
        return false;
    }

    [StackTraceHidden]
    private static bool WdpPrefixRename(ref object __instance, ref object oldPath, ref object newPath)
    {
        if (!TryGetContext(__instance, out var context))
            return true;

        context.State.Rename(ToRelative(context, __instance, oldPath), ToRelative(context, __instance, newPath));
        return false;
    }

    private static string GetProviderRelative(ProviderContext context)
    {
        var relative = Path.GetRelativePath(context.State.RealRoot, context.ProviderRootFull);
        return relative == "." ? "" : relative;
    }

    /// <summary>
    ///     One session's overlay: reads fall through to the real user-data root, all mutations live in a unique
    ///         temporary shadow directory, and tombstones mask real entries deleted during the session.
    /// </summary>
    private sealed class OverlayState
    {
        public readonly string RealRoot;
        public readonly string ShadowRoot;
        private readonly HashSet<string> _tombstones = new(StringComparer.Ordinal);
        private readonly object _gate = new();

        private const string ShadowRootPrefix = ".udata_";
        private const string MissingFilePrefix = "missing_";

        private static bool IsPersistentPath(string relative)
            => string.Equals(relative, PersistentTokenRelativePath, StringComparison.Ordinal);

        public OverlayState(string realRoot)
        {
            RealRoot = NormalizeDir(realRoot);
            ShadowRoot = Path.Combine(Path.GetTempPath(), ShadowRootPrefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(ShadowRoot);
            RegisterShadowRoot(ShadowRoot);
        }

        private static void RegisterShadowRoot(string shadowRoot)
        {
            lock (ShadowRoots)
            {
                ShadowRoots.Add(shadowRoot);
                if (_cleanupRegistered)
                    return;

                _cleanupRegistered = true;

                // Best-effort cleanup of stale shadow roots left behind by an unclean exit. Only old directories
                // are touched so a concurrently running game process's session is never removed.
                try
                {
                    foreach (var stale in Directory.EnumerateDirectories(Path.GetTempPath(), ShadowRootPrefix + "*"))
                    {
                        try
                        {
                            if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(stale) > TimeSpan.FromHours(24))
                                Directory.Delete(stale, recursive: true);
                        }
                        catch
                        {
                            // Another process may own it or it may have vanished.
                        }
                    }
                }
                catch
                {
                    // Temp directory inspection is best-effort only.
                }

                AppDomain.CurrentDomain.ProcessExit += (_, _) =>
                {
                    List<string> roots;
                    lock (ShadowRoots)
                    {
                        roots = [.. ShadowRoots];
                        ShadowRoots.Clear();
                    }

                    foreach (var root in roots)
                    {
                        try
                        {
                            if (Directory.Exists(root))
                                Directory.Delete(root, recursive: true);
                        }
                        catch
                        {
                            // Best-effort cleanup of a temp directory on exit.
                        }
                    }
                };
            }
        }

        private string RealPath(string relative)
            => relative.Length == 0 ? RealRoot : Path.Combine(RealRoot, relative);

        private string ShadowPath(string relative)
            => relative.Length == 0 ? ShadowRoot : Path.Combine(ShadowRoot, relative);

        private bool IsTombstonedLocked(string relative)
        {
            if (relative.Length == 0)
                return false;

            var current = relative;
            while (current.Length > 0)
            {
                if (_tombstones.Contains(current))
                    return true;

                current = Path.GetDirectoryName(current) ?? "";
            }

            return false;
        }

        private void ClearTombstoneChainLocked(string relative)
        {
            if (relative.Length == 0)
                return;

            var current = relative;
            while (current.Length > 0)
            {
                _tombstones.Remove(current);
                current = Path.GetDirectoryName(current) ?? "";
            }
        }

        private void AddTombstoneTreeLocked(string relative)
        {
            _tombstones.Add(relative);

            var realFull = RealPath(relative);
            if (Directory.Exists(realFull))
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(realFull, "*", SearchOption.AllDirectories))
                    _tombstones.Add(Path.GetRelativePath(RealRoot, entry));
            }

            var shadowFull = ShadowPath(relative);
            if (Directory.Exists(shadowFull))
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(shadowFull, "*", SearchOption.AllDirectories))
                    _tombstones.Add(Path.GetRelativePath(ShadowRoot, entry));
            }
        }

        private bool ShadowExistsLocked(string relative)
        {
            var shadowFull = ShadowPath(relative);
            return File.Exists(shadowFull) || Directory.Exists(shadowFull);
        }

        private bool RealExistsLocked(string relative)
        {
            if (IsTombstonedLocked(relative))
                return false;

            var realFull = RealPath(relative);
            return File.Exists(realFull) || Directory.Exists(realFull);
        }

        public bool Exists(string relative)
        {
            lock (_gate)
            {
                if (IsPersistentPath(relative))
                {
                    var persistentReal = RealPath(relative);
                    return File.Exists(persistentReal) || Directory.Exists(persistentReal);
                }

                return ShadowExistsLocked(relative) || RealExistsLocked(relative);
            }
        }

        public bool IsDir(string relative)
        {
            lock (_gate)
            {
                if (relative.Length == 0)
                    return true;

                if (IsPersistentPath(relative))
                    return Directory.Exists(RealPath(relative));

                if (IsTombstonedLocked(relative))
                    return false;

                var shadowFull = ShadowPath(relative);
                if (Directory.Exists(shadowFull))
                    return true;
                if (File.Exists(shadowFull))
                    return false;

                return Directory.Exists(RealPath(relative));
            }
        }

        public void CreateDir(string relative)
        {
            lock (_gate)
            {
                if (IsPersistentPath(relative))
                {
                    Directory.CreateDirectory(RealPath(relative));
                    return;
                }

                // Mirror Directory.CreateDirectory failing when a file already occupies the path.
                if (!IsTombstonedLocked(relative) &&
                    File.Exists(RealPath(relative)) &&
                    !Directory.Exists(ShadowPath(relative)))
                {
                    Directory.CreateDirectory(RealPath(relative));
                }

                Directory.CreateDirectory(ShadowPath(relative));
                ClearTombstoneChainLocked(relative);
            }
        }

        public void Delete(string relative)
        {
            lock (_gate)
            {
                if (IsPersistentPath(relative))
                {
                    var persistentReal = RealPath(relative);
                    if (Directory.Exists(persistentReal))
                        Directory.Delete(persistentReal, recursive: true);
                    else if (File.Exists(persistentReal))
                        File.Delete(persistentReal);
                    return;
                }

                if (!ShadowExistsLocked(relative) && !RealExistsLocked(relative))
                    return;

                AddTombstoneTreeLocked(relative);

                var shadowFull = ShadowPath(relative);
                try
                {
                    if (Directory.Exists(shadowFull))
                        Directory.Delete(shadowFull, recursive: true);
                    else if (File.Exists(shadowFull))
                        File.Delete(shadowFull);
                }
                catch
                {
                    // If cleanup fails, the tombstone still hides the path virtually.
                }
            }
        }

        private bool IsVirtualDirectoryLocked(string relative)
        {
            if (IsTombstonedLocked(relative))
                return false;

            var shadowFull = ShadowPath(relative);
            if (Directory.Exists(shadowFull))
                return true;
            if (File.Exists(shadowFull))
                return false;

            return Directory.Exists(RealPath(relative));
        }

        private bool EnsureShadowParentLocked(string relative)
        {
            var parent = Path.GetDirectoryName(relative) ?? "";
            if (parent.Length == 0)
            {
                Directory.CreateDirectory(ShadowRoot);
                return true;
            }

            if (!IsVirtualDirectoryLocked(parent))
                return false;

            Directory.CreateDirectory(ShadowPath(parent));
            return true;
        }

        private void CopyRealToShadowLocked(string relative)
        {
            var realFull = RealPath(relative);
            var shadowFull = ShadowPath(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(shadowFull)!);
            File.Copy(realFull, shadowFull, overwrite: true);
        }

        /// <summary>
        ///     Opens a shadow-side file for a create/append mode. Tombstones are cleared only AFTER File.Open
        ///         succeeds, so a failed create never resurrects a deleted path.
        /// </summary>
        private Stream OpenShadowCreateLocked(string relative, string shadowFull, FileMode fileMode, FileAccess access, FileShare share)
        {
            var parentOk = EnsureShadowParentLocked(relative);
            if (!parentOk)
                return File.Open(shadowFull, fileMode, access, share);

            var stream = File.Open(shadowFull, fileMode, access, share);
            ClearTombstoneChainLocked(relative);
            return stream;
        }

        /// <summary>
        ///     If the real file is read-only and the caller wants write access, let the runtime throw its own
        ///         UnauthorizedAccessException rather than silently succeeding against a shadow copy.
        /// </summary>
        private static void ThrowIfReadOnlyRealFile(string realFull, FileAccess access, FileShare share)
        {
            if (!access.HasFlag(FileAccess.Write))
                return;

            try
            {
                if ((File.GetAttributes(realFull) & FileAttributes.ReadOnly) == 0)
                    return;
            }
            catch
            {
                return;
            }

            // This is expected to throw UnauthorizedAccessException from the runtime. Open (not Create) is used
            // so even an unusual platform where the attributes lied cannot truncate/mutate the real file.
            using var probe = File.Open(realFull, FileMode.Open, FileAccess.Write, share);
        }

        public Stream Open(string relative, FileMode fileMode, FileAccess access, FileShare share)
        {
            lock (_gate)
            {
                var shadowFull = ShadowPath(relative);
                var realFull = RealPath(relative);

                // The server-issued persistence token is deliberately disk-backed across sessions (F3).
                if (IsPersistentPath(relative))
                    return File.Open(realFull, fileMode, access, share);

                var shadowIsDir = Directory.Exists(shadowFull);
                var realIsDir = !IsTombstonedLocked(relative) && Directory.Exists(realFull);

                if (shadowIsDir || realIsDir)
                    return File.Open(shadowIsDir ? shadowFull : realFull, fileMode, access, share);

                var shadowFile = File.Exists(shadowFull);
                var realFile = !IsTombstonedLocked(relative) && File.Exists(realFull);

                if (shadowFile)
                    return File.Open(shadowFull, fileMode, access, share);

                if (realFile)
                {
                    switch (fileMode)
                    {
                        case FileMode.Open:
                            if (access == FileAccess.Read)
                                return File.Open(realFull, fileMode, access, share);

                            ThrowIfReadOnlyRealFile(realFull, access, share);
                            CopyRealToShadowLocked(relative);
                            return File.Open(shadowFull, fileMode, access, share);

                        case FileMode.Truncate:
                            ThrowIfReadOnlyRealFile(realFull, access, share);
                            CopyRealToShadowLocked(relative);
                            return File.Open(shadowFull, fileMode, access, share);

                        case FileMode.CreateNew:
                            // Existing real file: let the runtime produce the IOException without touching it.
                            return File.Open(realFull, fileMode, access, share);

                        case FileMode.Create:
                            ThrowIfReadOnlyRealFile(realFull, access, share);
                            return OpenShadowCreateLocked(relative, shadowFull, fileMode, access, share);

                        case FileMode.OpenOrCreate:
                            if (access == FileAccess.Read)
                                return File.Open(realFull, fileMode, access, share);

                            ThrowIfReadOnlyRealFile(realFull, access, share);
                            CopyRealToShadowLocked(relative);
                            return File.Open(shadowFull, fileMode, access, share);

                        case FileMode.Append:
                            ThrowIfReadOnlyRealFile(realFull, access, share);
                            CopyRealToShadowLocked(relative);
                            return File.Open(shadowFull, fileMode, access, share);

                        default:
                            ThrowIfReadOnlyRealFile(realFull, access, share);
                            CopyRealToShadowLocked(relative);
                            return File.Open(shadowFull, fileMode, access, share);
                    }
                }

                switch (fileMode)
                {
                    case FileMode.Open:
                    case FileMode.Truncate:
                        EnsureShadowParentLocked(relative);
                        return File.Open(shadowFull, fileMode, access, share);

                    case FileMode.CreateNew:
                    case FileMode.Create:
                    case FileMode.OpenOrCreate:
                    case FileMode.Append:
                        return OpenShadowCreateLocked(relative, shadowFull, fileMode, access, share);

                    default:
                        EnsureShadowParentLocked(relative);
                        return File.Open(shadowFull, fileMode, access, share);
                }
            }
        }

        /// <summary>
        ///     Calls File.Open on a guaranteed-missing path under the existing shadow root so the runtime throws
        ///         its own <see cref="FileNotFoundException"/> (trusted provenance, H1).
        /// </summary>
        [StackTraceHidden]
        public void ThrowBclFileNotFoundException()
        {
            var missing = Path.Combine(ShadowRoot, MissingFilePrefix + Guid.NewGuid().ToString("N"));
            File.Open(missing, FileMode.Open, FileAccess.Read, FileShare.Read);
        }

        public List<string> DirectoryEntries(string relative)
        {
            lock (_gate)
            {
                var result = new List<string>();
                if (!IsVirtualDirectoryLocked(relative))
                    return result;

                var children = GetVirtualChildrenLocked(relative);
                foreach (var (name, _) in children)
                    result.Add(name);

                return result;
            }
        }

        private List<(string Name, bool IsDir)> GetVirtualChildrenLocked(string relative)
        {
            var entries = new Dictionary<string, bool>(StringComparer.Ordinal);

            if (!IsTombstonedLocked(relative))
            {
                var realFull = RealPath(relative);
                if (Directory.Exists(realFull))
                {
                    foreach (var entry in Directory.EnumerateFileSystemEntries(realFull))
                    {
                        var name = Path.GetFileName(entry);
                        var childRelative = relative.Length == 0 ? name : Path.Combine(relative, name);
                        if (!IsTombstonedLocked(childRelative))
                            entries[name] = Directory.Exists(entry);
                    }
                }
            }

            var shadowFull = ShadowPath(relative);
            if (Directory.Exists(shadowFull))
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(shadowFull))
                {
                    var name = Path.GetFileName(entry);
                    var childRelative = relative.Length == 0 ? name : Path.Combine(relative, name);
                    if (!IsTombstonedLocked(childRelative))
                        entries[name] = Directory.Exists(entry);
                }
            }

            var result = new List<(string, bool)>(entries.Count);
            foreach (var (name, isDir) in entries)
                result.Add((name, isDir));

            return result;
        }

        public (List<string> files, List<string> directories) Find(string providerRelative, string pattern, bool recursive)
        {
            lock (_gate)
            {
                var files = new List<string>();
                var directories = new List<string>();
                FindRecursiveLocked(providerRelative, "", pattern, recursive, files, directories);
                return (files, directories);
            }
        }

        private void FindRecursiveLocked(string relative, string displayPath, string pattern, bool recursive, List<string> files, List<string> directories)
        {
            if (!IsVirtualDirectoryLocked(relative))
                return;

            foreach (var (name, isDir) in GetVirtualChildrenLocked(relative))
            {
                var entryPath = displayPath + "/" + name;
                if (FileSystemName.MatchesSimpleExpression(pattern, name))
                {
                    if (isDir)
                        directories.Add(entryPath);
                    else
                        files.Add(entryPath);
                }

                if (recursive && isDir)
                {
                    var childRelative = relative.Length == 0 ? name : Path.Combine(relative, name);
                    FindRecursiveLocked(childRelative, entryPath, pattern, recursive, files, directories);
                }
            }
        }

        public void Rename(string oldRelative, string newRelative)
        {
            lock (_gate)
            {
                if (IsPersistentPath(oldRelative) || IsPersistentPath(newRelative))
                {
                    RenamePersistentLocked(oldRelative, newRelative);
                    return;
                }

                if (!ShadowExistsLocked(oldRelative) && !RealExistsLocked(oldRelative))
                {
                    ThrowBclFileNotFoundException();
                    return;
                }

                if (ShadowExistsLocked(newRelative) || RealExistsLocked(newRelative))
                {
                    // Let the runtime produce the "destination exists" IOException without mutating anything.
                    var destShadow = ShadowPath(newRelative);
                    var destReal = RealPath(newRelative);
                    var existing = File.Exists(destShadow) || Directory.Exists(destShadow) ? destShadow : destReal;
                    using var _ = File.Open(existing, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                }

                var oldShadow = ShadowPath(oldRelative);
                var oldReal = RealPath(oldRelative);
                var newShadow = ShadowPath(newRelative);
                var parentWasVirtualDir = EnsureShadowParentLocked(newRelative);

                if (File.Exists(oldShadow))
                {
                    if (parentWasVirtualDir)
                        Directory.CreateDirectory(Path.GetDirectoryName(newShadow)!);
                    File.Move(oldShadow, newShadow);
                    _tombstones.Add(oldRelative);
                    ClearTombstoneChainLocked(newRelative);
                    return;
                }

                if (!IsTombstonedLocked(oldRelative) && File.Exists(oldReal))
                {
                    if (parentWasVirtualDir)
                        Directory.CreateDirectory(Path.GetDirectoryName(newShadow)!);
                    File.Copy(oldReal, newShadow, overwrite: false);
                    _tombstones.Add(oldRelative);
                    ClearTombstoneChainLocked(newRelative);
                    return;
                }

                // Directories are not used through Rename by the probes; let the runtime report the mismatch.
                ThrowBclFileNotFoundException();
            }
        }

        /// <summary>
        ///     Handles Rename when either side is the disk-backed persistence token path, keeping virtual and real
        ///         views consistent (no real leftovers, no shadow-only ghost at the persistent path).
        /// </summary>
        private void RenamePersistentLocked(string oldRelative, string newRelative)
        {
            var oldPersistent = IsPersistentPath(oldRelative);
            var newPersistent = IsPersistentPath(newRelative);
            var oldShadow = ShadowPath(oldRelative);
            var oldReal = RealPath(oldRelative);
            var newShadow = ShadowPath(newRelative);
            var newReal = RealPath(newRelative);

            var oldShadowFile = !oldPersistent && File.Exists(oldShadow);
            var oldShadowDir = !oldPersistent && Directory.Exists(oldShadow);
            var oldRealFile = oldPersistent ? File.Exists(oldReal) : (!IsTombstonedLocked(oldRelative) && File.Exists(oldReal));
            var oldRealDir = oldPersistent ? Directory.Exists(oldReal) : (!IsTombstonedLocked(oldRelative) && Directory.Exists(oldReal));

            if (!oldShadowFile && !oldShadowDir && !oldRealFile && !oldRealDir)
            {
                ThrowBclFileNotFoundException();
                return;
            }

            var newExists = newPersistent
                ? File.Exists(newReal) || Directory.Exists(newReal)
                : ShadowExistsLocked(newRelative) || RealExistsLocked(newRelative);
            if (newExists)
            {
                var existing = newPersistent
                    ? newReal
                    : (File.Exists(newShadow) || Directory.Exists(newShadow) ? newShadow : newReal);
                using var _ = File.Open(existing, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }

            if (newPersistent)
            {
                // Destination is real disk (the persistence token path). Copy data there, never delete the real
                // source if it was an ordinary (non-persistent) virtualised real file: tombstone hides it instead.
                if (oldPersistent)
                {
                    if (oldRealDir)
                        Directory.Move(oldReal, newReal);
                    else
                        File.Move(oldReal, newReal);
                    return;
                }

                if (oldShadowFile)
                {
                    File.Copy(oldShadow, newReal, overwrite: false);
                    File.Delete(oldShadow);
                }
                else if (oldRealFile)
                {
                    File.Copy(oldReal, newReal, overwrite: false);
                }
                else
                {
                    ThrowBclFileNotFoundException();
                    return;
                }

                _tombstones.Add(oldRelative);
                return;
            }

            // Destination is shadow-only; source might be the real persistent token.
            var parentWasVirtualDir = EnsureShadowParentLocked(newRelative);
            if (parentWasVirtualDir)
                Directory.CreateDirectory(Path.GetDirectoryName(newShadow)!);

            if (oldPersistent)
            {
                if (oldRealDir)
                {
                    Directory.Move(oldReal, newShadow);
                }
                else if (oldRealFile)
                {
                    File.Copy(oldReal, newShadow, overwrite: false);
                    File.Delete(oldReal);
                }
                else
                {
                    ThrowBclFileNotFoundException();
                    return;
                }
            }
            else if (oldShadowFile)
            {
                File.Move(oldShadow, newShadow);
                _tombstones.Add(oldRelative);
            }
            else if (oldShadowDir)
            {
                Directory.Move(oldShadow, newShadow);
                _tombstones.Add(oldRelative);
            }
            else if (oldRealFile)
            {
                File.Copy(oldReal, newShadow, overwrite: false);
                _tombstones.Add(oldRelative);
            }
            else
            {
                ThrowBclFileNotFoundException();
                return;
            }

            ClearTombstoneChainLocked(newRelative);
        }
    }
}
