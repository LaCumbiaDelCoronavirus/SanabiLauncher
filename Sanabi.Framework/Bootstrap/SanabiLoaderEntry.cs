using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Sanabi.Framework.Data;
using Sanabi.Framework.Game.Managers;
using Sanabi.Framework.Game.Patches;
using Sanabi.Framework.Patching;
using Sanabi.Framework.Proxy;

namespace Sanabi.Framework.Bootstrap;

/// <summary>
///     The single reflection entry point SS14.Loader uses to drive Sanabi. The loader invokes this by name so
///         that SS14.Loader.dll carries NO compile-time reference to Sanabi.Framework — and therefore no
///         <c>AssemblyRef</c> that would betray the fork to anything inspecting the loader assembly. Every
///         parameter and return type here is BCL only, so the reflection call site needs no Sanabi types.
/// </summary>
public static class SanabiLoaderEntry
{
    /// <summary>
    ///     Installs Sanabi's engine-stage hooks. Call once, after the engine assemblies are loaded and before
    ///         the engine's own entry point runs. The returned handle tears down the subscriptions on dispose.
    /// </summary>
    /// <param name="clientAssembly">The loaded <c>Robust.Client</c> assembly.</param>
    /// <param name="sharedAssembly">The loaded <c>Robust.Shared</c> assembly.</param>
    /// <param name="robustClientExecutable">Path to the engine executable (stored for later use).</param>
    public static IDisposable InstallEngineHooks(Assembly clientAssembly, Assembly sharedAssembly, string robustClientExecutable)
    {
        // The loader only catches what escapes the engine's entry point on the main thread. The engine runs its
        // game loop (and so content loading, content-level patch entries, and most patched engine code) on its own
        // thread, and an exception there kills the process without ever reaching the loader. Catch it here.
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;

        LazySanabiConfig.RobustClientExecutable = robustClientExecutable;

        AssemblyManager.Assemblies["Robust.Client"] = clientAssembly;
        AssemblyManager.Assemblies["Robust.Shared"] = sharedAssembly;

        // Wait until properly connected: receive the per-process config from the launcher over the pipe.
        SanabiConfig.ProcessConfig = IpcManager.RunObjectPipeClient(IpcManager.ConfigPipeName, SanabiJsonContext.Default.SanabiConfig);

        ConnectLifeline(SanabiConfig.ProcessConfig.LifelinePipeName);

        // Independent of the patch run level: a proxy must apply even with patching off.
        SanabiGameProxy.Apply(SanabiConfig.ProcessConfig);

        if (SanabiConfig.ProcessConfig.WaitForDebugger)
        {
            Console.WriteLine("Waiting for debugger to attach...");
            while (!Debugger.IsAttached)
                Thread.Sleep(100);

            Console.WriteLine("Debugger attached!");
        }

        var handle = new EngineHookHandle();

        if (SanabiConfig.ProcessConfig.PatchRunLevel.HasFlag(PatchRunLevel.Engine) &&
            AssemblyManager.TryGetAssembly("Robust.Client", out _))
        {
            InstallPatches(handle);
        }

        return handle;
    }

    // Not inlined on purpose. SS14.Loader resolves 0Harmony's packed resource lazily, on the first reference to a
    //     HarmonyLib type (see ResolveDependencyOnDemand in SS14.Loader/Program.cs) — so a patching-disabled run is
    //     meant to never load it at all. But a reference the JIT can see is enough to trigger that resolve, even if
    //     the code is never executed: under full (non-tiered) JIT, the compiler may inline this method's small
    //     callees (HarmonyManager.Initialise, PatchHelpers.PatchPrefixFalse) directly into InstallEngineHooks and
    //     resolve their HarmonyLib references while compiling it — which would load 0Harmony even when this whole
    //     branch is skipped. Tiered compilation (the .NET default) starts every method unoptimized and never does
    //     this, but a launch with DOTNET_TieredCompilation=0 (or similar) would. NoInlining keeps this method's own
    //     compilation — and therefore the load it can trigger — tied to actually calling it.
    //
    // From the instant 0Harmony IS loaded, hide it and patch the detection vectors before anything else runs — no
    //     other patch, reflection call or engine touch may happen in between.
    //
    // Why that ordering matters: RobustToolbox 297.0.5+ added a static constructor to Robust.Client.GameController
    //     (Robust.Client/GameController/GameController.Standalone.cs) that walks
    //     AppDomain.CurrentDomain.GetAssemblies() looking for an assembly literally named "0Harmony" and, if it
    //     finds one, deliberately corrupts its own stack with an infinite unsafe write — crashing the whole process
    //     with STATUS_STACK_BUFFER_OVERRUN / AccessViolationException and no usable managed stack trace.
    //     GameController itself isn't touched until later (loader.Main() back in SS14.Loader runs well after this
    //     method returns), so as long as init-then-hide happens atomically here, its static constructor never gets
    //     a chance to observe 0Harmony unfiltered.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InstallPatches(EngineHookHandle handle)
    {
        HarmonyManager.Initialise();
        AssemblyHidingManager.HideBasicAssemblies();
        AssemblyHidingManager.PatchDetectionVectors();

        var modloader = ReflectionManager.GetTypeByQualifiedName("Robust.Shared.ContentPack.ModLoader", except: true);
        PatchHelpers.PatchPrefixFalse(modloader.GetMethod("SetUseLoadContext")!);

        PatchEntryAttributeManager.ProcessRunLevel(PatchRunLevel.Engine);
        AssemblyManager.OnAssembliesFulfilled += handle.ContentRunLevelAct;

        // Idk why this is after everything and it really shouldnt be but shit breaks if its not after everything. HEEELP
        AssemblyManager.QueryAssemblies();
        AssemblyManager.Subscribe();
    }

    /// <summary>
    ///     Best-effort delivery of an unhandled game exception to the launcher, if it is open and listening.
    ///         Never throws; a failure here must not mask the original crash.
    /// </summary>
    public static void ReportCrash(string? stage, Exception ex)
    {
        // The launcher listens for exactly one report. A crash the loader reports is rethrown and then also hits
        // OnUnhandledException; a second send would just wait out the pipe connect timeout before the process dies.
        if (Interlocked.Exchange(ref _crashReported, 1) != 0)
            return;

        try
        {
            var report = $"Crash at {DateTime.Now:yyyy-MM-dd HH:mm:ss}{(stage is { } ? $" during stage '{stage}'" : "")}\n\n{ex}";
            Console.WriteLine(report);

            // The crash pipe name is per-launch random, delivered in the config. If the config never arrived (a
            //     crash before/at the config read), there's no name to report on — best-effort, so just skip.
            var crashPipeName = SanabiConfig.ProcessConfig.CrashPipeName;
            if (!string.IsNullOrEmpty(crashPipeName))
                IpcManager.RunStringPipeClient(crashPipeName, report);
        }
        catch (Exception reportEx)
        {
            Console.WriteLine($"Failed to report crash to launcher: {reportEx}");
        }
    }

    private static int _crashReported;

    // Held for the whole process lifetime: the OS closing this is how the launcher learns the game died.
    private static Stream? _lifeline;

    /// <summary>
    ///     Best-effort, like crash reporting: a launcher that can't be reached must not stop the game.
    /// </summary>
    private static void ConnectLifeline(string? pipeName)
    {
        if (string.IsNullOrEmpty(pipeName))
            return;

        try
        {
            _lifeline = IpcManager.RunLifelinePipeClient(pipeName);
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to connect lifeline to launcher: {ex}");
        }
    }

    private static void OnProcessExit(object? sender, EventArgs args)
    {
        try
        {
            if (_lifeline is { } lifeline)
                IpcManager.WriteLifelineExit(lifeline, Environment.ExitCode);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to tell launcher about exit: {ex}");
        }
    }

    private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs args)
    {
        if (args.ExceptionObject is Exception ex)
            ReportCrash($"unhandled exception on thread '{Thread.CurrentThread.Name ?? Environment.CurrentManagedThreadId.ToString()}'", ex);
    }

    private sealed class EngineHookHandle : IDisposable
    {
        public void ContentRunLevelAct()
        {
            if (!SanabiConfig.ProcessConfig.PatchRunLevel.HasFlag(PatchRunLevel.Content))
                return;

            PatchEntryAttributeManager.ProcessRunLevel(PatchRunLevel.Content);
        }

        public void Dispose()
        {
            AssemblyManager.Unsubscribe();
            AssemblyManager.OnAssembliesFulfilled -= ContentRunLevelAct;
        }
    }
}
