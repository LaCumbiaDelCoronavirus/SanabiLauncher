using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.Sqlite;
using Sanabi.Framework.Data;
using Sanabi.Framework.Proxy;
using Serilog;
using SS14.Launcher.Models.Data;

namespace SS14.Launcher.Models.SanabiSandbox;

/// <summary>
///     Runs the game so that code breaking out of the engine's own content sandbox still can't get at the user's files,
///         other programs or network. Linux only, using bubblewrap, which is also what Flatpak is built on.
///
///     Nothing is visible to the game unless it's listed in <see cref="AddMounts"/>, and nothing is reachable unless
///         <see cref="SanabiSandboxRoutes"/> allows it. If any part can't be set up, the launch fails.
///
///     What the game can still get at: the login token of the account that is playing, its own settings and replays, the
///         downloaded content of all servers (which says where the user has played), the graphics driver, and the hardware ID
///         if it isn't off or spoofed. While it runs, it can also block writes to the content database. It can play sound but not record any, see <see cref="SanabiSandboxAudio"/>, and has to ask
///         to open links and switch servers, see <see cref="SanabiSandboxRequests"/>.
/// </summary>
internal sealed class SanabiGameSandbox : IDisposable
{
    /// <summary>
    ///     Where the game reaches TCP. Any number will do, as nothing else uses the sandbox's loopback interface.
    /// </summary>
    private const int SocksPort = 1080;

    private const string GameWaylandDisplay = "wayland-0";
    private const int HardwareIdLength = 32;
    private const string LibraryPathName = "LD_LIBRARY_PATH";

    private static readonly string[] EnvironmentNames =
    [
        "HOME", "LANG", "LANGUAGE", "TZ", "XMODIFIERS", "HARMONY_DEBUG",
        "XDG_RUNTIME_DIR", "XDG_DATA_HOME", "XDG_CURRENT_DESKTOP", "DRI_PRIME", "GBM_BACKEND",
    ];

    private static readonly string[] EnvironmentPrefixes =
    [
        "LC_", "ROBUST_", "SS14_", "DOTNET_",
        "__GL_", "__GLX_", "__EGL_", "__NV_", "__VK_", "VK_", "MESA_", "LIBGL_", "RADV_", "SDL_",
    ];

    // Settings of the system that programs, fonts, certificates and graphics drivers need. Not all of /etc: it says a lot
    // about the computer, and may hold passwords (of network shares, for example) that the user can read.
    private static readonly string[] SystemPaths =
    [
        "/etc/ld.so.cache", "/etc/ld.so.conf", "/etc/ld.so.conf.d", "/etc/alternatives",
        "/etc/fonts", "/var/cache/fontconfig", "/etc/localtime", "/etc/os-release", "/etc/dotnet",
        "/etc/ssl", "/etc/pki", "/etc/ca-certificates",
        "/etc/glvnd", "/etc/egl", "/etc/vulkan", "/etc/drirc",
        "/nix/store", "/run/opengl-driver",
        "/sys/dev/char", "/sys/class/drm", "/sys/bus/pci", "/sys/devices/system/cpu", "/sys/devices/system/node",
        "/sys/module/nvidia", "/sys/module/nvidia_drm", "/sys/module/nvidia_modeset",
    ];

    private readonly string _directory;
    private SanabiWaylandContext? _wayland;
    private SanabiNestedDisplay? _nestedDisplay;
    private SanabiSandboxNetwork? _network;
    private SqliteConnection? _content;
    private string? _soundServer;
    private int? _registeredProcess;

    /// <summary>
    ///     What to use as the game's proxy: the way out of the sandbox for TCP.
    /// </summary>
    public static SanabiProxyEndpoint GameProxy => new()
    {
        Protocol = SanabiProxyProtocol.Socks5,
        Host = "127.0.0.1",
        Port = SocksPort,
    };

    /// <summary>
    ///     What the game asks the launcher to do.
    /// </summary>
    public SanabiSandboxRequests Requests { get; private set; } = null!;

    private SanabiGameSandbox(string directory)
    {
        _directory = directory;
    }

    /// <summary>
    ///     Changes <paramref name="startInfo"/>, which is ready to start the loader, to start it in a new sandbox instead.
    ///         Dispose the result once the game is gone.
    /// </summary>
    /// <param name="pipeNames">The named pipes the game may connect to.</param>
    /// <param name="udpPort">The port on 127.0.0.1 that the game expects its server on.</param>
    /// <param name="serverHost">The host that the user connected to, if any.</param>
    /// <param name="withMods">Whether the game loads the user's mods.</param>
    /// <param name="withHardwareId">Whether the game may know the real hardware ID.</param>
    /// <param name="compositorSocket">Defaults to the one of this session, or a new one on X11.</param>
    /// <exception cref="SanabiSandboxException">The sandbox can't be set up. Don't start the game then.</exception>
    public static async Task<SanabiGameSandbox> EnterAsync(
        ProcessStartInfo startInfo,
        SanabiSandboxRoutes routes,
        IEnumerable<string> pipeNames,
        int? udpPort,
        string? serverHost,
        bool withMods,
        bool withHardwareId,
        string? compositorSocket = null,
        CancellationToken cancel = default)
    {
        if (!OperatingSystem.IsLinux())
            throw new SanabiSandboxException("The game can only be sandboxed on Linux.");

        var bubblewrap = await SanabiSandboxCheck.FindBubblewrapAsync(cancel: cancel);
        var filter = SanabiSandboxSeccomp.Build(RuntimeInformation.ProcessArchitecture);
        compositorSocket ??= SanabiWaylandContext.FindCompositorSocket();
        var cage = compositorSocket == null ? SanabiSandboxCheck.FindCage() : null;

        var runtimeDirectory = SanabiSandboxCheck.GetRuntimeDirectory();
        var directory = SanabiSandboxCheck.CreateDirectory(runtimeDirectory);
        var sandbox = new SanabiGameSandbox(directory);

        try
        {
            if (cage != null)
                sandbox._nestedDisplay = await SanabiNestedDisplay.StartAsync(cage, directory, cancel);
            else
                sandbox._wayland = SanabiWaylandContext.Create(compositorSocket!, directory);

            sandbox._network = await SanabiSandboxNetwork.StartAsync(directory, routes, cancel);
            sandbox._soundServer = SanabiSandboxAudio.FindServerSocket();
            sandbox.Requests = new SanabiSandboxRequests(directory, Path.Combine(GetGameDataDirectory(), "data"), serverHost);
            sandbox.OpenContent(startInfo.Environment["SS14_LOADER_CONTENT_DB"]);

            var plan = new SanabiSandboxPlan
            {
                Bubblewrap = bubblewrap,
                Options = sandbox.BuildOptions(startInfo, pipeNames, runtimeDirectory, withMods, withHardwareId),
                Command = [startInfo.FileName, .. startInfo.ArgumentList],
                Environment = sandbox.BuildEnvironment(startInfo),
                UdpPort = udpPort,
                SocksPort = SocksPort,
                SoundServer = sandbox._soundServer,
            };

            await File.WriteAllBytesAsync(Path.Combine(directory, SanabiSandboxHost.SeccompFileName), filter, cancel);
            await File.WriteAllBytesAsync(
                Path.Combine(directory, SanabiSandboxHost.PlanFileName),
                JsonSerializer.SerializeToUtf8Bytes(plan, SanabiSandboxJsonContext.Default.SanabiSandboxPlan),
                cancel);

            StartHostInstead(startInfo, directory);
            return sandbox;
        }
        catch (Exception e)
        {
            sandbox.Dispose();

            if (e is SanabiSandboxException or OperationCanceledException)
                throw;

            throw new SanabiSandboxException("Couldn't set up the sandbox.", e);
        }
    }

    /// <summary>
    ///     Notes in the content database that a client uses this version, so it isn't cleaned up. The game normally does
    ///         that itself, but can only read the database here.
    /// </summary>
    public void RegisterClient(Process process, long version)
    {
        try
        {
            // The same as what ContentManager compares with.
            var module = process.MainModule?.FileName ?? "";
            _content!.Execute(
                "INSERT OR REPLACE INTO RunningClient (ProcessId, MainModule, UsedVersion) VALUES (@ProcessId, @Module, @Version)",
                new { ProcessId = process.Id, Module = module, Version = version });
            _registeredProcess = process.Id;
        }
        catch (Exception e)
        {
            // The game keeps reading the state it started with either way.
            Log.Warning(e, "Couldn't register the sandboxed client");
        }
    }

    private void OpenContent(string? path)
    {
        if (string.IsNullOrEmpty(path))
            throw new SanabiSandboxException("There's no content to start.");

        // SQLite needs two more files to read the database, which it deletes when the last connection closes. The game
        // can't create them, so this connection keeps them around.
        SanabiDapperSetup.Ensure();
        _content = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ConnectionString);
        _content.Open();
        _content.ExecuteScalar<long>("SELECT COUNT(*) FROM sqlite_master");
    }

    private List<string> BuildOptions(
        ProcessStartInfo startInfo,
        IEnumerable<string> pipeNames,
        string runtimeDirectory,
        bool withMods,
        bool withHardwareId)
    {
        List<string> arguments =
        [
            // SanabiSandboxCheck tries these.
            .. SanabiSandboxCheck.IsolationOptions,
            "--unshare-cgroup-try",
            "--hostname", "localhost",
            "--new-session",
            "--die-with-parent",
        ];

        AddMounts(arguments, startInfo, pipeNames, runtimeDirectory, withMods, withHardwareId);
        return arguments;
    }

    private void AddMounts(
        List<string> arguments,
        ProcessStartInfo startInfo,
        IEnumerable<string> pipeNames,
        string runtimeDirectory,
        bool withMods,
        bool withHardwareId)
    {
        ReadOnly("/usr");
        foreach (var path in new[] { "/bin", "/sbin", "/lib", "/lib64" })
        {
            // Usually links into /usr.
            if (new FileInfo(path).LinkTarget is { } target)
                arguments.AddRange(["--symlink", target, path]);
            else
                ReadOnly(path, optional: true);
        }

        foreach (var path in SystemPaths)
            ReadOnly(path, optional: true);

        arguments.AddRange(["--proc", "/proc", "--dev", "/dev"]);
        AddGraphics(arguments);

        // Empty and in memory. Everything below is put on top of them.
        Empty("/tmp");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home) || home == "/")
            throw new SanabiSandboxException("The home folder is unknown.");

        Empty(home);
        Empty(runtimeDirectory);

        // The game itself.
        ReadOnly(Path.GetDirectoryName(startInfo.FileName)!);
        ReadOnly(SanabiSandboxHost.GetRuntimeRoot());
        ReadOnly(startInfo.ArgumentList[0]); // The engine.
        ReadOnly(startInfo.ArgumentList[2]); // The key it's signed with.

        // TODO: Give the game a database with only the version it runs. This one has the content of every server the user
        // played on, which tells a server where else they go. Copying it all would make each launch slower, so measure that.
        var content = startInfo.Environment["SS14_LOADER_CONTENT_DB"]!;
        ReadOnly(content);
        ReadOnly(content + "-wal");
        ReadOnly(content + "-shm");

        foreach (var (name, value) in startInfo.Environment)
        {
            if (value != null && (name == "SS14_LOADER_OVERLAY_ZIP" || name.StartsWith("ROBUST_MODULE_", StringComparison.Ordinal)))
                ReadOnly(value);
        }

        // TODO: Keep the folder of servers that use another name than "Space Station 14" too, see GetGameDataDirectory. The
        // settings made on those are lost when the game exits. The name must not lead out of the folder they're all in.

        // The user's settings and replays. These are data to the engine, it runs nothing from there.
        var gameData = GetGameDataDirectory();
        var userData = Path.Combine(gameData, "data");
        Directory.CreateDirectory(userData);
        arguments.AddRange(["--bind", userData, userData]);
        if (withHardwareId)
            ReadOnly(EnsureHardwareId(gameData));

        if (withMods)
        {
            ReadOnly(LauncherPaths.SanabiModsPath);
            arguments.AddRange(["--bind", LauncherPaths.SanabiModDataPath, LauncherPaths.SanabiModDataPath]);

            // Not the real folder: code is loaded from it, so the game could leave something for a launch without sandbox.
            arguments.AddRange(["--dir", LauncherPaths.SanabiExtractedModZipsPath]);
        }

        // TODO: Discord's status doesn't work in the sandbox, as its socket (discord-ipc-0) isn't there. Don't just mount it:
        // it takes other commands too. It needs a filter that only lets the status through, like the one for sound.

        // Only these pipes, not the launcher's own one, which takes commands. TMPDIR isn't passed on, hence /tmp.
        foreach (var name in pipeNames)
        {
            var fileName = "CoreFxPipe_" + name;
            arguments.AddRange(["--ro-bind", Path.Combine(Path.GetTempPath(), fileName), Path.Combine("/tmp", fileName)]);
        }

        arguments.AddRange(["--ro-bind", _nestedDisplay?.SocketPath ?? _wayland!.SocketPath, Path.Combine(runtimeDirectory, GameWaylandDisplay)]);
        if (_soundServer != null)
        {
            var soundDirectory = Path.Combine(runtimeDirectory, "pulse");
            arguments.AddRange(["--perms", "0700", "--dir", soundDirectory]);
            arguments.AddRange(["--ro-bind", Path.Combine(_directory, SanabiSandboxAudio.SocketName), Path.Combine(soundDirectory, "native")]);
        }

        arguments.AddRange(Requests.GetMountArguments());
        return;

        void ReadOnly(string path, bool optional = false)
            => arguments.AddRange([optional ? "--ro-bind-try" : "--ro-bind", path, path]);

        void Empty(string path)
            => arguments.AddRange(["--perms", "0700", "--tmpfs", path]);
    }

    private static void AddGraphics(List<string> arguments)
    {
        // Only for drawing. The other files there are for controlling the monitors: they tell their serial numbers, and could
        // be used to look at the screen while the desktop isn't using it.
        if (Directory.Exists("/dev/dri"))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries("/dev/dri", "renderD*"))
                arguments.AddRange(["--dev-bind-try", path, path]);
        }

        foreach (var path in Directory.EnumerateFileSystemEntries("/dev", "nvidia*"))
            arguments.AddRange(["--dev-bind-try", path, path]);

        // Drivers look their device up in here. Only the graphics cards: the rest has serial numbers and MAC addresses.
        if (!Directory.Exists("/sys/class/drm"))
            return;

        var devices = Directory.EnumerateFileSystemEntries("/sys/class/drm")
            .Where(path => !Path.GetFileName(path).Contains('-')) // Those are the monitor connections of a card.
            .Select(path => Path.Combine(path, "device"))
            .Where(Directory.Exists)
            .Select(ResolveLinks)
            .Where(path => path.StartsWith("/sys/devices/", StringComparison.Ordinal))
            .Distinct();

        foreach (var device in devices)
        {
            arguments.AddRange(["--ro-bind-try", device, device]);

            // What the monitors say about themselves, including their serial numbers. This makes the files unreadable.
            foreach (var card in EnumerateFolders(Path.Combine(device, "drm"), "card*"))
            {
                foreach (var connection in EnumerateFolders(card, Path.GetFileName(card) + "-*"))
                    arguments.AddRange(["--ro-bind-try", "/dev/null", Path.Combine(connection, "edid")]);
            }
        }

        return;

        static string[] EnumerateFolders(string path, string pattern)
            => Directory.Exists(path) ? Directory.GetDirectories(path, pattern) : [];
    }

    /// <summary>
    ///     The path without any links in it. .NET only resolves the last part of a path.
    /// </summary>
    internal static string ResolveLinks(string path)
    {
        var resolved = "/";
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var next = Path.Combine(resolved, part);
            resolved = new DirectoryInfo(next).ResolveLinkTarget(returnFinalTarget: true) is { } target
                ? ResolveLinks(target.FullName)
                : next;
        }

        return resolved;
    }

    /// <summary>
    ///     The same as the engine's <c>UserDataDir.GetRootUserDataDir</c>, with the name that nearly all servers leave as
    ///         it is. One that changes it gets a folder that is gone after the game exits.
    /// </summary>
    private static string GetGameDataDirectory()
        => Path.Combine(
            Environment.GetEnvironmentVariable("XDG_DATA_HOME") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share"),
            "Space Station 14");

    /// <summary>
    ///     The engine creates this file when a server first asks for it. It couldn't keep it here and so would send
    ///         another ID every time, which looks like someone trying to avoid a ban.
    /// </summary>
    private static string EnsureHardwareId(string gameData)
    {
        var path = Path.Combine(gameData, ".hwid");
        if (!File.Exists(path))
            File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(HardwareIdLength));

        return path;
    }

    private Dictionary<string, string> BuildEnvironment(ProcessStartInfo startInfo)
    {
        // Not everything the launcher has: people keep access tokens in theirs.
        var environment = startInfo.Environment
            .Where(pair => pair.Value != null &&
                           (EnvironmentNames.Contains(pair.Key) ||
                            EnvironmentPrefixes.Any(prefix => pair.Key.StartsWith(prefix, StringComparison.Ordinal))))
            .ToDictionary(pair => pair.Key, pair => pair.Value!);

        if (GetNixLibraryPath() is { } libraryPath)
            environment[LibraryPathName] = libraryPath;

        environment["PATH"] = $"{SanabiSandboxRequests.MountedProgramDirectory}:/usr/bin:/bin";
        environment["SS14_LAUNCHER_PATH"] = SanabiSandboxRequests.MountedLauncherPath;
        environment["WAYLAND_DISPLAY"] = GameWaylandDisplay;
        environment["XDG_SESSION_TYPE"] = "wayland";

        // "null" is a silent device. The engine crashes if there's none at all.
        environment["ALSOFT_DRIVERS"] = _soundServer != null ? "pulse,null" : "null";

        // It would be on the desktop, which doesn't exist here.
        if (environment.ContainsKey("HARMONY_DEBUG"))
            environment["HARMONY_LOG_FILE"] = "/tmp/harmony.log.txt";

        return environment;
    }

    private static void StartHostInstead(ProcessStartInfo startInfo, string directory)
    {
        startInfo.FileName = Path.Combine(SanabiSandboxHost.GetRuntimeRoot(), "dotnet");
        startInfo.WorkingDirectory = "/";
        startInfo.ArgumentList.Clear();
        startInfo.ArgumentList.Add(typeof(SanabiSandboxHost).Assembly.Location);
        startInfo.ArgumentList.Add(SanabiSandboxHost.Argument);
        startInfo.ArgumentList.Add(directory);

        // Otherwise the game could read what is typed into the terminal that the launcher was started from.
        startInfo.RedirectStandardInput = true;

        // The game's is in the plan.
        startInfo.Environment.Clear();
        startInfo.Environment["PATH"] = "/usr/bin:/bin";
        startInfo.Environment["HOME"] = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (GetNixLibraryPath() is { } libraryPath)
            startInfo.Environment[LibraryPathName] = libraryPath;
    }

    /// <summary>
    ///     NixOS has no folder for all libraries, so programs are started with a list of them. Only those: other folders
    ///         aren't there in the sandbox.
    /// </summary>
    private static string? GetNixLibraryPath()
    {
        var folders = (Environment.GetEnvironmentVariable(LibraryPathName) ?? "")
            .Split(':')
            .Where(folder => folder.StartsWith("/nix/store/", StringComparison.Ordinal));

        return string.Join(':', folders) is { Length: > 0 } path ? path : null;
    }

    public void Dispose()
    {
        // Ends the game too, should it still be running.
        _network?.Dispose();
        Requests?.Dispose();
        _wayland?.Dispose();
        _nestedDisplay?.Dispose();

        try
        {
            if (_registeredProcess is { } processId)
                _content!.Execute("DELETE FROM RunningClient WHERE ProcessId = @ProcessId", new { ProcessId = processId });
        }
        catch (SqliteException e)
        {
            Log.Warning(e, "Couldn't unregister the sandboxed client");
        }

        _content?.Dispose();

        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warning(e, "Couldn't delete the sandbox's directory");
        }
    }
}
