using System.Collections.Immutable;
using System.Reflection;
using System.Text;

// These stub types mirror, by qualified name and member shape, the engine members that Sanabi's
// engine-level patches hook or reflect on. They let the stealth harness exercise those hooks (which it otherwise
// could not, with no real engine present). They carry no behaviour of their own beyond simple engine-like
// semantics: they expose lists the harness fills and the getters/methods the hooks are applied to.

namespace Robust.Shared.Player
{
    /// <summary>Minimal stub of the engine's player-session interface for command-host signatures.</summary>
    public interface ICommonSession
    {
    }
}

namespace Robust.Client.Console
{
    /// <summary>Stub of the client console host for the RCE-tripwire behavioural probe (F1).</summary>
    public class ClientConsoleHost
    {
        public static string? LastRemoteCommand;
        public const string ThrowingCommandSuffix = "__throw__";

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public void RemoteExecuteCommand(Robust.Shared.Player.ICommonSession? session, string command)
        {
            if (command.EndsWith(ThrowingCommandSuffix, StringComparison.Ordinal))
                throw new InvalidOperationException("simulated throw from a Harmony-patched original body");

            LastRemoteCommand = command;
        }
    }
}

namespace Content.Shared.Administration
{
    public static class SharedBwoinkSystem
    {
        public sealed class BwoinkTextMessage
        {
        }
    }
}

namespace Content.Client.UserInterface.Systems.Bwoink
{
    /// <summary>Stub of AHelpUIController for the self-call canary behavioural probe (F2).</summary>
    public class AHelpUIController
    {
        private static readonly object KsIntegritySentinel = new();

        public static object CanarySentinel => KsIntegritySentinel;
        public static int CanaryTouches;
        public static int NormalCalls;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public void ReceivedBwoink(object? sender, Content.Shared.Administration.SharedBwoinkSystem.BwoinkTextMessage message)
        {
            if (ReferenceEquals(sender, KsIntegritySentinel))
            {
                CanaryTouches++;
                return;
            }

            NormalCalls++;
        }
    }
}

namespace Robust.Shared.Reflection
{
    /// <summary>
    ///     Stub of the engine's <c>ReflectionManager</c>, mirroring the real property/method shapes:
    ///         <see cref="Assemblies"/> returns the same private list object on every read,
    ///         <see cref="FindAllTypes"/> returns a boxed <see cref="ImmutableArray{T}"/>,
    ///         <see cref="GetAllChildren(Type,bool)"/> is an iterator, and attribute lookups are present.
    /// </summary>
    public sealed class ReflectionManager
    {
        private readonly List<Assembly> _assemblies = new();

        /// <summary>Backing list the harness populates with assemblies to enumerate.</summary>
        public List<Assembly> AssembliesList => _assemblies;

        /// <summary>Backing list the harness populates with types to enumerate.</summary>
        public List<Type> TypesList { get; } = [];

        // Matches ReflectionManager.Assemblies (IReadOnlyList<Assembly> getter) returning the same List<Assembly>.
        public IReadOnlyList<Assembly> Assemblies => _assemblies;

        // Matches ReflectionManager.FindAllTypes() (parameterless, IEnumerable<Type>) returning the boxed cache.
        public IEnumerable<Type> FindAllTypes()
        {
            var cache = ImmutableArray.CreateBuilder<Type>(TypesList.Count);
            cache.AddRange(TypesList);
            return cache.ToImmutable();
        }

        // Matches ReflectionManager.GetAllChildren(Type, bool): a lazy iterator over the inheritance cache.
        public IEnumerable<Type> GetAllChildren(Type baseType, bool inclusive = false)
        {
            if (inclusive)
                yield return baseType;

            foreach (var type in TypesList)
            {
                if (type == baseType || type.IsAbstract)
                    continue;

                if (baseType.IsAssignableFrom(type))
                    yield return type;
            }
        }

        public IEnumerable<Type> GetAllChildren<T>(bool inclusive = false)
            => GetAllChildren(typeof(T), inclusive);

        public IEnumerable<Type> FindTypesWithAttribute(Type attributeType)
        {
            foreach (var type in TypesList)
            {
                if (type.GetCustomAttributes(attributeType, inherit: true).Length > 0)
                    yield return type;
            }
        }

        public IEnumerable<Type> FindTypesWithAttribute<T>() where T : Attribute
            => FindTypesWithAttribute(typeof(T));

        public ImmutableHashSet<Type> FindTypesWithAttributeSet<T>()
        {
            var builder = ImmutableHashSet.CreateBuilder<Type>();
            foreach (var type in FindTypesWithAttribute(typeof(T)))
                builder.Add(type);

            return builder.ToImmutable();
        }
    }
}

namespace Robust.Shared.Utility
{
    /// <summary>
    ///     Minimal stub of the engine's <c>ResPath</c> used by the user-data harness tests.
    /// </summary>
    public readonly struct ResPath
    {
        public string CanonPath { get; }

        public ResPath(string path)
        {
            CanonPath = path;
        }

        public bool IsRooted => CanonPath.StartsWith('/');

        public ResPath Clean()
        {
            var parts = new List<string>();
            foreach (var segment in CanonPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment == ".")
                    continue;
                if (segment == "..")
                {
                    if (parts.Count > 0)
                        parts.RemoveAt(parts.Count - 1);
                    continue;
                }

                parts.Add(segment);
            }

            var builder = new StringBuilder("/");
            builder.Append(string.Join('/', parts));
            return new ResPath(builder.ToString());
        }

        public ResPath ToRootedPath()
            => IsRooted ? this : new ResPath("/" + CanonPath.TrimStart('/'));

        public ResPath Directory => new(CanonPath[..(CanonPath.LastIndexOf('/') + 1)]);

        public static ResPath operator /(ResPath left, string right)
            => new(left.CanonPath.TrimEnd('/') + "/" + right.TrimStart('/'));

        public override string ToString() => CanonPath;
    }
}

namespace Robust.Shared.ContentPack
{
    /// <summary>
    ///     Stub of the engine's on-disk <c>WritableDirProvider</c>: real BCL file operations under a root directory.
    ///         The harness runs Sanabi's <c>UserDataPatch</c> over it and compares the virtualised behaviour to it.
    /// </summary>
    public class WritableDirProvider
    {
        private readonly bool _hideRootDir;

        public string RootDir { get; }

        public WritableDirProvider(DirectoryInfo rootDir, bool hideRootDir)
        {
            RootDir = rootDir.FullName + Path.DirectorySeparatorChar;
            _hideRootDir = hideRootDir;
        }

        public string GetFullPath(Robust.Shared.Utility.ResPath path)
        {
            if (!path.IsRooted)
                throw new ArgumentException($"Path must be rooted. Path: {path}");

            var cleaned = path.Clean();
            var relative = cleaned.CanonPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
            var full = Path.GetFullPath(Path.Combine(RootDir, relative));
            if (!full.StartsWith(Path.GetFullPath(RootDir), StringComparison.Ordinal))
                throw new ArgumentException("Path escapes root.");

            return full;
        }

        public void CreateDir(Robust.Shared.Utility.ResPath path)
            => Directory.CreateDirectory(GetFullPath(path));

        public void Delete(Robust.Shared.Utility.ResPath path)
        {
            var fullPath = GetFullPath(path);
            if (Directory.Exists(fullPath))
                Directory.Delete(fullPath, recursive: true);
            else if (File.Exists(fullPath))
                File.Delete(fullPath);
        }

        public bool Exists(Robust.Shared.Utility.ResPath path)
        {
            var fullPath = GetFullPath(path);
            return Directory.Exists(fullPath) || File.Exists(fullPath);
        }

        public (IEnumerable<Robust.Shared.Utility.ResPath> files, IEnumerable<Robust.Shared.Utility.ResPath> directories) Find(string pattern, bool recursive = true)
        {
            if (pattern.Contains(".."))
                throw new InvalidOperationException($"Pattern may not contain '..'. Pattern: {pattern}.");

            var option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            var files = Directory.GetFiles(RootDir, pattern, option)
                .Select(file => new Robust.Shared.Utility.ResPath(file[RootDir.Length..].Replace('\\', '/')).ToRootedPath())
                .ToList();
            var directories = Directory.GetDirectories(RootDir, pattern, option)
                .Select(dir => new Robust.Shared.Utility.ResPath(dir[RootDir.Length..].Replace('\\', '/')).ToRootedPath())
                .ToList();
            return (files, directories);
        }

        public IEnumerable<string> DirectoryEntries(Robust.Shared.Utility.ResPath path)
        {
            var fullPath = GetFullPath(path);
            if (!Directory.Exists(fullPath))
                yield break;

            foreach (var entry in Directory.EnumerateFileSystemEntries(fullPath))
                yield return Path.GetRelativePath(fullPath, entry);
        }

        public bool IsDir(Robust.Shared.Utility.ResPath path)
            => Directory.Exists(GetFullPath(path));

        public Stream Open(Robust.Shared.Utility.ResPath path, FileMode fileMode, FileAccess access, FileShare share)
            => File.Open(GetFullPath(path), fileMode, access, share);

        public WritableDirProvider OpenSubdirectory(Robust.Shared.Utility.ResPath path)
        {
            if (!IsDir(path))
                throw new FileNotFoundException();

            return new WritableDirProvider(new DirectoryInfo(GetFullPath(path)), _hideRootDir);
        }

        public void Rename(Robust.Shared.Utility.ResPath oldPath, Robust.Shared.Utility.ResPath newPath)
            => File.Move(GetFullPath(oldPath), GetFullPath(newPath));
    }

    /// <summary>
    ///     Minimal stub of the engine's <c>ResourceManager</c>: enough for UserDataPatch's Initialize postfix.
    /// </summary>
    public class ResourceManager
    {
        public WritableDirProvider UserData { get; private set; } = default!;

        public virtual void Initialize(string? userData, bool hideRootDir)
        {
            UserData = userData is null
                ? new WritableDirProvider(new DirectoryInfo(Path.GetTempPath()), true)
                : new WritableDirProvider(Directory.CreateDirectory(userData), hideRootDir);
        }
    }
}
