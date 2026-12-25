using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using NSec.Cryptography;
using Robust.LoaderApi;

namespace SS14.Loader;

internal class Program
{
    private readonly string[] _engineArgs;
    private readonly string _robustPath;
    private const string RobustAssemblyName = "Robust.Client";

    private readonly IFileApi _fileApi;

    // The fork is invoked purely by reflection, so this assembly keeps no compile-time reference to it — no
    // AssemblyRef betrays the fork. The fork's assembly/type names are NOT written as string literals either:
    // they are assembled from char data at runtime (see EntryAssemblyFileName/EntryTypeName), so a `strings` or
    // memory scan of this "vanilla" loader — the realistic threat, since a content sandbox escape runs arbitrary
    // code in this very process — finds nothing fork-shaped. Member names here are kept neutral for the same reason.
    // The assembled names' correctness is pinned by SanabiLoaderNameObfuscationTest (a typo would silently drop
    // every patch and run the game vanilla).
    private static readonly Lazy<Type> EntryType = new(() =>
    {
        // The fork assemblies are embedded in this loader as XOR-masked resources (pk0 = the fork, pk1 = its
        // Harmony dependency), not shipped as loose files or listed in deps.json — so an on-disk `ls`/deps scan,
        // a /proc/self/maps file-mapping, and a `strings` of the loader all find nothing fork-shaped.
        //
        // pk1 (the fork's patching dependency) is deliberately NOT loaded here. It's resolved lazily, by
        // ResolveDependencyOnDemand below, only at the moment something in the fork actually touches one of its
        // types — which only happens if patching ends up enabled (see SanabiLoaderEntry.InstallPatches, called
        // only from inside its patching-enabled branch, and marked NoInlining precisely so the JIT can't resolve
        // that reference on our behalf while patching is disabled). A patching-disabled run therefore never loads
        // it into the process at all. This isn't just tidiness: RobustToolbox 297.0.5+ added a static constructor
        // to Robust.Client.GameController that walks AppDomain.CurrentDomain.GetAssemblies() looking for an
        // assembly literally named "0Harmony" and deliberately corrupts its own stack if it finds one — crashing
        // the game with STATUS_STACK_BUFFER_OVERRUN and no usable managed stack trace. Never loading it when it
        // isn't needed is a stronger guarantee against that than hiding it after the fact (see the matching
        // comment in SanabiLoaderEntry).
        AssemblyLoadContext.Default.Resolving += ResolveDependencyOnDemand;
        var assembly = LoadPackedAssembly("pk0");
        return assembly.GetType(ForkNaming.EntryTypeName(), throwOnError: true)!;
    });

    private static Assembly? ResolveDependencyOnDemand(AssemblyLoadContext context, AssemblyName name)
        => name.Name == ForkNaming.DependencyAssemblyName() ? LoadPackedAssembly("pk1") : null;

    private static Assembly LoadPackedAssembly(string resourceName)
    {
        using var resource = typeof(Program).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Packed resource '{resourceName}' is missing from the loader.");

        var bytes = new byte[resource.Length];
        resource.ReadExactly(bytes);

        using var decoded = new MemoryStream(PackCrypto.Transform(bytes), writable: false);
        return AssemblyLoadContext.Default.LoadFromStream(decoded);
    }

    private static IDisposable InstallHooks(Assembly clientAssembly, Assembly sharedAssembly, string robustPath)
        => (IDisposable)EntryType.Value
            .GetMethod("InstallEngineHooks")!
            .Invoke(null, [clientAssembly, sharedAssembly, robustPath])!;

    private static void ReportCrashToLauncher(string? stage, Exception ex)
    {
        // Mirror the best-effort contract: never let crash reporting mask the original crash.
        try
        {
            EntryType.Value.GetMethod("ReportCrash")!.Invoke(null, [stage, ex]);
        }
        catch (Exception reportEx)
        {
            Console.WriteLine($"Failed to report crash to launcher: {reportEx}");
        }
    }

    private Program(string robustPath, string[] engineArgs)
    {
        _engineArgs = engineArgs;
        _robustPath = robustPath;
        var zipArchive = new ZipArchive(File.OpenRead(robustPath), ZipArchiveMode.Read);

        AssemblyLoadContext.Default.Resolving += LoadContextOnResolving;
        AssemblyLoadContext.Default.ResolvingUnmanagedDll += LoadContextOnResolvingUnmanaged;

        var prefix = "";
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            prefix = "Space Station 14.app/Contents/Resources/";
        }

        _fileApi = new ZipFileApi(zipArchive, prefix);
    }

    private IntPtr LoadContextOnResolvingUnmanaged(Assembly assembly, string unmanaged)
    {
        var ourDir = Path.GetDirectoryName(typeof(Program).Assembly.Location);
        var a = Path.Combine(ourDir!, unmanaged);
        if (NativeLibrary.TryLoad(a, out var handle))
            return handle;

        return IntPtr.Zero;
    }

    private bool Run()
    {
        if (!TryOpenAssembly(RobustAssemblyName, out var clientAssembly))
        {
            Console.WriteLine("Unable to locate Robust.Client.dll in engine build!");
            return false;
        }

        if (!TryOpenAssembly("Robust.Shared", out var sharedEngineAssembly))
        {
            Console.WriteLine("Unable to locate Robust.Shared.dll in engine build!");
            return false;
        }

        if (!TryGetLoader(clientAssembly, out var loader))
            return false;

        IDisposable hooksHandle;
        try
        {
            hooksHandle = InstallHooks(clientAssembly, sharedEngineAssembly, _robustPath);
        }
        catch (Exception ex)
        {
            ReportCrashToLauncher("engine hook installation", ex);
            throw;
        }

        // Console.WriteLine("lsasm dump:");
        // foreach (var asmLoadContext in AssemblyLoadContext.All)
        // {
        //     Console.WriteLine("{0}:", asmLoadContext.Name);
        //     foreach (var Asm in asmLoadContext.Assemblies)
        //     {
        //         Console.WriteLine("  {0}", Asm.GetName().Name);
        //     }
        // }

#if USE_SYSTEM_SQLITE
        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());
#else
        SQLitePCL.Batteries_V2.Init();
#endif

        var launcher = Environment.GetEnvironmentVariable("SS14_LAUNCHER_PATH");
        var redialApi = launcher != null ? new RedialApi(launcher) : null;
        var contentDb = Environment.GetEnvironmentVariable("SS14_LOADER_CONTENT_DB");
        var contentVersion = Environment.GetEnvironmentVariable("SS14_LOADER_CONTENT_VERSION");
        var overlayZip = Environment.GetEnvironmentVariable("SS14_LOADER_OVERLAY_ZIP");
        ContentDbFileApi? contentApi = null;
        ZipFileApi? overlayApi = null;
        IEnumerable<ApiMount>? extraMounts = null;
        if (!string.IsNullOrEmpty(contentDb) && !string.IsNullOrEmpty(contentVersion))
        {
            contentApi = new ContentDbFileApi(contentDb, long.Parse(contentVersion));
            extraMounts = new[] { new ApiMount(contentApi, "/") };
        }

        if (!string.IsNullOrEmpty(overlayZip))
        {
            var overlayArchive = new ZipArchive(
                File.OpenRead(overlayZip),
                ZipArchiveMode.Read);

            overlayApi = new ZipFileApi(overlayArchive, "");
            // Put this *before* the game's regular installation so it masks files.
            extraMounts = [new ApiMount(overlayApi, "/"), .. extraMounts ?? []];
        }

        var args = new MainArgs(_engineArgs, _fileApi, redialApi, extraMounts);

        try
        {
            loader.Main(args);
        }
        catch (Exception ex)
        {
            ReportCrashToLauncher("loader main", ex);
            throw;
        }
        finally
        {
            hooksHandle.Dispose();

            contentApi?.Dispose();
            overlayApi?.Dispose();
        }
        return true;
    }

    private static bool TryGetLoader(Assembly clientAssembly, [NotNullWhen(true)] out ILoaderEntryPoint? loader)
    {
        loader = null;
        // Find ILoaderEntryPoint with the LoaderEntryPointAttribute
        var attrib = clientAssembly.GetCustomAttribute<LoaderEntryPointAttribute>();
        if (attrib == null)
        {
            Console.WriteLine("No LoaderEntryPointAttribute found on Robust.Client assembly!");
            return false;
        }

        var type = attrib.LoaderEntryPointType;
        if (!type.IsAssignableTo(typeof(ILoaderEntryPoint)))
        {
            Console.WriteLine("Loader type '{0}' does not implement ILoaderEntryPoint!", type);
            return false;
        }

        loader = (ILoaderEntryPoint)Activator.CreateInstance(type)!;
        return true;
    }

    private Assembly? LoadContextOnResolving(AssemblyLoadContext arg1, AssemblyName arg2)
    {
        return TryOpenAssembly(arg2.Name!, out var assembly) ? assembly : null;
    }

    public bool TryOpenAssembly(string name, [NotNullWhen(true)] out Assembly? assembly)
    {
        if (!TryOpenAssemblyStream(name, out var asm, out var pdb))
        {
            assembly = null;
            return false;
        }

        assembly = AssemblyLoadContext.Default.LoadFromStream(asm, pdb);
        return true;
    }

    public bool TryOpenAssemblyStream(string name, [NotNullWhen(true)] out Stream? asm, out Stream? pdb)
    {
        asm = null;
        pdb = null;

        if (!_fileApi.TryOpen($"{name}.dll", out asm))
            return false;

        _fileApi.TryOpen($"{name}.pdb", out pdb);
        return true;
    }

    [STAThread]
    internal static int Main(string[] args)
    {
        if (args.Length < 3)
        {
            Console.WriteLine("Usage: SS14.Loader <robustPath> <signature> <public key> [engineArg [engineArg...]]");
            return 1;
        }

        var robustPath = args[0];
        var sig = Convert.FromHexString(args[1]);
        var keyPath = args[2];

        var pubKey = PublicKey.Import(
            SignatureAlgorithm.Ed25519,
            File.ReadAllBytes(keyPath),
            KeyBlobFormat.PkixPublicKeyText);

        var robustBytes = File.ReadAllBytes(robustPath);

        if (!SignatureAlgorithm.Ed25519.Verify(pubKey, robustBytes, sig))
        {
            // ONLY allow disabling signing on debug mode.
#if !RELEASE
            var disableVar = Environment.GetEnvironmentVariable("SS14_DISABLE_SIGNING");
            if (!string.IsNullOrEmpty(disableVar) && bool.Parse(disableVar))
            {
                Console.WriteLine("Failed to verify engine signature, ignoring because signing is disabled.");
            }
            else
#endif
            {
                Console.WriteLine("Failed to verify engine signature!");
                return 2;
            }
        }

        var program = new Program(robustPath, args[3..]);
        if (!program.Run())
        {
            return 3;
        }

        // Deliberately do NOT enumerate AssemblyLoadContext.All here: doing so printed Sanabi.Framework,
        //     0Harmony and the rest of the fork's assemblies into the captured game log/stderr. Anything that can
        //     read the game's output must not get a fork assembly list after the game exits.
        return 0;
    }
}
