#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using Sanabi.Framework.Data;
using Sanabi.Framework.Proxy;
using SS14.Launcher.Models;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.EngineManager;
using SS14.Launcher.Models.SanabiCrash;
using SS14.Launcher.Models.SanabiSandbox;

namespace SS14.Launcher.Tests;

/// <summary>
///     Puts a shell script where the game would be, which then tries to get out.
/// </summary>
[TestFixture]
[Platform("Linux")]
[NonParallelizable] // Changes the environment.
public sealed class SanabiGameSandboxTest
{
    private const string Secret = "the user's secret";
    private const int GamePort = 1212;

    private string _directory = null!;
    private string _homeSecret = null!;
    private string? _dataHomeBefore;
    private FakeCompositor _compositor = null!;

    [OneTimeSetUp]
    public void RequireSandboxes()
    {
        using var probe = TryStart("bwrap", "--unshare-user", "--unshare-net", "--dev-bind", "/", "/", "true");
        probe?.WaitForExit();
        if (probe is { ExitCode: 0 } && Directory.Exists(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR")))
            return;

        // Skipping everywhere would look the same as passing.
        if (Environment.GetEnvironmentVariable("CI") != null)
            Assert.Fail("CI must be able to run sandboxes, or nothing checks them.");

        Assert.Ignore("bubblewrap can't create sandboxes on this system.");
    }

    [SetUp]
    public void SetUp()
    {
        _directory = Directory.CreateTempSubdirectory("sandbox-test").FullName;
        _dataHomeBefore = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", Path.Combine(_directory, "share"));

        _homeSecret = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            $".sanabi-sandbox-test-{Guid.NewGuid():N}");
        File.WriteAllText(_homeSecret, Secret);

        _compositor = new FakeCompositor(Path.Combine(_directory, "compositor.sock"), "wl_compositor", "wl_seat");
    }

    [TearDown]
    public void TearDown()
    {
        _compositor.Dispose();
        File.Delete(_homeSecret);
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", _dataHomeBefore);
        Directory.Delete(_directory, recursive: true);
    }

    [Test]
    public async Task CannotReadTheUsersFiles()
    {
        var script = $"""
            cat '{_homeSecret}' 2>/dev/null
            find "$HOME" -type f -not -path '*/dotnet*' 2>/dev/null | head -n 5
            ls -A /home/*/.ssh /root /var/lib /run/media /mnt /media 2>/dev/null
            cat /etc/passwd /etc/fstab /etc/machine-id 2>/dev/null
            echo done
            """;

        // Proves that the script would have found something.
        Assert.That(RunUnconfined($"cat '{_homeSecret}'"), Does.Contain(Secret));

        var output = await RunAsync(script);
        Assert.That(output, Does.Not.Contain(Secret));
        Assert.That(output.Replace(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "~").Trim(), Does.EndWith("done"));
        Assert.That(output, Does.Not.Contain(".ssh").And.Not.Contain("root:x:"));
    }

    [Test]
    public async Task CannotLeaveAnythingBehind()
    {
        var startup = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $".sanabi-sandbox-test-written-{Guid.NewGuid():N}");
        var output = await RunAsync($"""
            touch '{startup}' && echo 'written to memory'
            touch "$(dirname "$0")/planted" 2>/dev/null && echo 'changed the loader'
            touch /usr/planted 2>/dev/null && echo 'changed the system'
            echo kept > "$XDG_DATA_HOME/Space Station 14/data/settings"
            """);

        Assert.That(File.Exists(startup), Is.False);
        Assert.That(output.Trim(), Is.EqualTo("written to memory"));
        Assert.That(await File.ReadAllTextAsync(Path.Combine(_directory, "share", "Space Station 14", "data", "settings")), Is.EqualTo("kept\n"));
    }

    [Test]
    public async Task HasNoNetworkOfItsOwn()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var script = $"""
            (exec 3<>/dev/tcp/127.0.0.1/{port}) 2>/dev/null && echo connected
            tail -n +2 /proc/net/route
            echo done
            """;

        Assert.That(RunUnconfined(script), Does.Contain("connected"));
        Assert.That((await RunAsync(script)).Trim(), Is.EqualTo("done"));
    }

    [Test]
    public async Task CannotSeeOrTouchOtherProcesses()
    {
        var output = await RunAsync($"""
            [ -e /proc/{Environment.ProcessId} ] && echo 'sees the launcher'
            for process in /proc/[0-9]*; do tr '\0' ' ' < $process/cmdline; echo; done
            """);

        Assert.That(output, Does.Contain("SS14.Loader").And.Not.Contain("sees the launcher").And.Not.Contain(SanabiSandboxHost.Argument));
    }

    [Test]
    public async Task KernelFeaturesAreFiltered()
    {
        var output = await RunAsync("""
            grep -E '^(Seccomp|NoNewPrivs|CapEff):' /proc/self/status | tr -s '\t ' ' '
            unshare --user true 2>/dev/null && echo 'new namespace'
            ln -s /etc/passwd /tmp/link && [ ! -L /tmp/link ] && echo 'no link' # SanabiSandboxSeccompTest has the others.
            touch /tmp/file && ln /tmp/file /tmp/same && echo 'works otherwise'
            """);

        Assert.That(output.Trim().Split('\n'), Is.EquivalentTo(new[]
        {
            "CapEff: 0000000000000000", "NoNewPrivs: 1", "Seccomp: 2", "no link", "works otherwise",
        }));
    }

    [Test]
    public async Task KnowsTheHardwareIdOnlyIfAllowed([Values] bool allowed)
    {
        var file = Path.Combine(_directory, "share", "Space Station 14", ".hwid");
        var output = await RunAsync($"cat '{file}' 2>/dev/null | wc -c; LC_ALL=C ls -A '{Path.GetDirectoryName(file)}'", withHardwareId: allowed);
        Assert.That(output, Is.EqualTo(allowed ? "32\n.hwid\ndata\n" : "0\ndata\n"));
        Assert.That(File.Exists(file), Is.EqualTo(allowed));
    }

    [Test]
    public async Task CannotGetAtTheMonitors()
    {
        const string script = "cat /sys/class/drm/*/edid 2>/dev/null | wc -c; ls /dev/dri 2>/dev/null | grep -c card; ls /dev/dri 2>/dev/null | grep -c render";
        var unconfined = RunUnconfined(script).Split('\n');
        if (unconfined[0] == "0")
            Assert.Ignore("There's no monitor to hide.");

        Assert.That((await RunAsync(script)).Split('\n'), Is.EqualTo(new[] { "0", "0", unconfined[2], "" }));
    }

    [Test]
    public async Task EnvironmentIsLimited()
    {
        var libraries = Environment.GetEnvironmentVariable("LD_LIBRARY_PATH");
        string output;
        try
        {
            Environment.SetEnvironmentVariable("LD_LIBRARY_PATH", "/opt/other:/nix/store/a/lib:/nix/store/b/lib");
            output = await RunAsync("env", startInfo =>
            {
                startInfo.Environment["GITHUB_TOKEN"] = Secret;
                startInfo.Environment["ROBUST_AUTH_USERID"] = "someone";
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("LD_LIBRARY_PATH", libraries);
        }

        Assert.That(output, Does.Contain("LD_LIBRARY_PATH=/nix/store/a/lib:/nix/store/b/lib\n"));
        Assert.That(output, Does.Contain("ROBUST_AUTH_USERID=someone"));
        Assert.That(output, Does.Not.Contain(Secret));
    }

    [Test]
    public async Task ReachesItsServerOverUdp()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var answering = Task.Run(async () =>
        {
            var request = await server.ReceiveAsync();
            await server.SendAsync(Encoding.UTF8.GetBytes("answer to " + Encoding.UTF8.GetString(request.Buffer)), request.RemoteEndPoint);
        });

        var routes = new SanabiSandboxRoutes(
            new SanabiSandboxDestination("127.0.0.1", ((IPEndPoint)server.Client.LocalEndPoint!).Port, AllowPrivate: true), [], Proxy: null);

        var output = await RunAsync($"""
            exec 3<>/dev/udp/127.0.0.1/{GamePort}
            printf hello >&3
            timeout 10 dd bs=1500 count=1 <&3 2>/dev/null
            """, routes: routes);

        Assert.That(output, Is.EqualTo("answer to hello"));
        await answering.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task OnlyReachesAllowedTcpHosts()
    {
        using var allowed = new TcpListener(IPAddress.Loopback, 0);
        using var other = new TcpListener(IPAddress.Loopback, 0);
        allowed.Start();
        other.Start();
        var allowedPort = ((IPEndPoint)allowed.LocalEndpoint).Port;
        var otherPort = ((IPEndPoint)other.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            using var client = await allowed.AcceptTcpClientAsync();
            await client.GetStream().WriteAsync("welcome"u8.ToArray());
        });

        var routes = new SanabiSandboxRoutes(null, [new SanabiSandboxDestination("127.0.0.1", allowedPort, AllowPrivate: true)], Proxy: null);
        var output = await RunAsync($$"""
            request() {
                exec 3<>/dev/tcp/127.0.0.1/1080
                printf '\x05\x01\x00' >&3
                head -c 2 <&3 >/dev/null
                printf "\\x05\\x01\\x00\\x01\\x7f\\x00\\x00\\x0$2\\x$(printf %02x $(($1 / 256)))\\x$(printf %02x $(($1 % 256)))" >&3
                echo "result $(head -c 10 <&3 | od -An -tu1 -j1 -N1 | tr -d ' ')"
                exec 4<&3
            }
            request {{otherPort}} 1
            request {{allowedPort}} 2
            request {{allowedPort}} 1
            timeout 5 head -c 7 <&4
            """, routes: routes);

        // 2 is "not allowed by ruleset" and 0 success.
        Assert.That(output, Is.EqualTo("result 2\nresult 2\nresult 0\nwelcome"));
        Assert.That(other.Pending(), Is.False);
    }

    [Test]
    public async Task TcpGoesThroughTheProxy()
    {
        await using var proxy = new FakeSocks5Server { OnTunnel = stream => stream.WriteAsync("proxied"u8.ToArray()).AsTask() };
        var routes = new SanabiSandboxRoutes(null, [new SanabiSandboxDestination("auth.invalid", 443, AllowPrivate: true)], new SanabiProxyEndpoint { Host = "127.0.0.1", Port = proxy.Port });

        var output = await RunAsync("""
            exec 3<>/dev/tcp/127.0.0.1/1080
            printf '\x05\x01\x00\x05\x01\x00\x03\x0cauth.invalid\x01\xbb' >&3
            head -c 12 <&3 >/dev/null
            timeout 5 head -c 7 <&3
            """, routes: routes);

        Assert.That(output, Is.EqualTo("proxied"));
        Assert.That(proxy.ConnectTargets, Is.EqualTo(new[] { "auth.invalid:443" }));
    }

    [Test]
    public async Task ServerCannotSendItToTheLocalNetwork()
    {
        var routes = new SanabiSandboxRoutes(new SanabiSandboxDestination("127.0.0.1", 53, AllowPrivate: false), [], Proxy: null);
        await AssertRefusedAsync(() => RunAsync("echo started", routes: routes), "local network");
    }

    /// <summary>
    ///     Neither the proxy's TCP nor the relay for UDP may be asked to. <see cref="FakeSocks5Server"/> would do it.
    /// </summary>
    [TestCase("192.168.1.1")]
    [TestCase("localhost")]
    [TestCase("localhost.")]
    [TestCase("127.0.0.1.")]
    public async Task ServerCannotSendItToTheLocalNetworkOfAProxy(string host)
    {
        await using var proxy = new FakeSocks5Server();
        var endpoint = new SanabiProxyEndpoint { Host = "127.0.0.1", Port = proxy.Port };
        await using var relay = await SanabiSocks5UdpRelay.StartAsync(endpoint, host, 53, CancellationToken.None);

        using var session = new Connector.ClientSession();
        await session.RouteThroughSandboxAsync(new Uri($"udp://{host}:53"), new Uri("ss14://server.example.com"), relay);
        var routes = new SanabiSandboxRoutes(session.SandboxGameServer, session.SandboxTcpHosts, endpoint);
        await AssertRefusedAsync(() => RunAsync("echo started", routes: routes), "local network");
    }

    [Test]
    public void NameOfTheServerCannotLeadToTheLocalNetwork()
    {
        // What the name turned out to be.
        var destination = new SanabiSandboxDestination("server.example.com", Port: null, AllowPrivate: false);
        Assert.That(() => SanabiSandboxNetwork.EnsureAllowed(destination, IPAddress.Loopback), Throws.TypeOf<SanabiSandboxException>());
        Assert.That(() => SanabiSandboxNetwork.EnsureAllowed(destination, IPAddress.Parse("8.8.8.8")), Throws.Nothing);
    }

    [TestCase("ss14://localhost", "udp://localhost:1212", true, true)]
    [TestCase("ss14://localhost", "udp://127.0.0.1:1212", true, true)]
    [TestCase("ss14://localhost", "udp://192.168.1.1:53", false, true)]
    [TestCase("ss14://192.168.1.5", "udp://192.168.1.5:1212", true, true)]
    [TestCase("ss14://192.168.1.5", "udp://192.168.1.1:53", false, true)]
    [TestCase("ss14://server.example.com", "udp://192.168.1.1:53", false, false)]
    [TestCase("ss14://server.example.com", "udp://server.example.com:1212", false, false)]
    public async Task OnlyTheUserChoosesLocalServers(string userAddress, string serverAddress, bool serverMayBeLocal, bool userMayBeLocal)
    {
        using var session = new Connector.ClientSession();
        var gameAddress = await session.RouteThroughSandboxAsync(new Uri(serverAddress), new Uri(userAddress), relay: null);
        Assert.That(gameAddress.Host, Is.EqualTo("127.0.0.1"));
        Assert.That(session.SandboxGameServer!.AllowPrivate, Is.EqualTo(serverMayBeLocal));
        Assert.That(session.SandboxTcpHosts.ConvertAll(host => host.AllowPrivate), Is.EqualTo(new[] { serverMayBeLocal, userMayBeLocal }));
    }

    [TestCase("udp://server.example.com:443", 1212)]
    [TestCase("udp://server.example.com:1024", 1024)]
    public async Task PortsTheGameCannotOpenAreReplaced(string serverAddress, int expected)
    {
        using var session = new Connector.ClientSession();
        Assert.That((await session.RouteThroughSandboxAsync(new Uri(serverAddress), userAddress: null, relay: null)).Port, Is.EqualTo(expected));
        Assert.That(session.SandboxUdpPort, Is.EqualTo(expected));
        Assert.That(session.SandboxGameServer!.Port, Is.EqualTo(new Uri(serverAddress).Port));
    }

    [TestCase("203.0.113.7", true)]
    [TestCase("::ffff:203.0.113.7", true)]
    [TestCase("203.0.113.8", false)]
    [TestCase("2001:db8:1:2::99", true, Description = "A neighbour")]
    [TestCase("2001:db8:1:3::1", false)]
    public void OwnPublicAddresses(string address, bool expected)
    {
        var own = new[] { IPAddress.Parse("203.0.113.7"), IPAddress.Parse("2001:db8:1:2::1") };
        Assert.That(SanabiSandboxNetwork.IsOwn(IPAddress.Parse(address), own), Is.EqualTo(expected));
    }

    [TestCase("localhost.", true)]
    [TestCase("router.lan.", true)]
    [TestCase("nas.home.arpa", true)]
    [TestCase("server.example.com.", false)]
    public void LocalNames(string name, bool expected) => Assert.That(SanabiSandboxNetwork.IsLocalName(name), Is.EqualTo(expected));

    [TestCase("8.8.8.8", true)]
    [TestCase("2606:4700::1111", true)]
    [TestCase("127.0.0.1", false)]
    [TestCase("0.0.0.0", false)]
    [TestCase("10.1.2.3", false)]
    [TestCase("172.16.0.1", false)]
    [TestCase("172.32.0.1", true)]
    [TestCase("192.168.1.1", false)]
    [TestCase("169.254.169.254", false)]
    [TestCase("100.100.100.100", false)]
    [TestCase("255.255.255.255", false)]
    [TestCase("::1", false)]
    [TestCase("::", false)]
    [TestCase("fe80::1", false)]
    [TestCase("fd00::1", false)]
    [TestCase("::ffff:192.168.1.1", false)]
    [TestCase("2002:c0a8:0101::", false)]
    [TestCase("64:ff9b::c0a8:101", false)]
    [TestCase("64:ff9b::808:808", true)]
    public void PublicAddresses(string address, bool expected)
        => Assert.That(SanabiSandboxNetwork.IsPublic(IPAddress.Parse(address)), Is.EqualTo(expected));

    [Test]
    public async Task RefusesADesktopThatLetsProgramsTypeAnywhere()
    {
        using var compositor = new FakeCompositor(Path.Combine(_directory, "unsafe.sock"), "wl_compositor", "org_kde_kwin_fake_input");
        await AssertRefusedAsync(() => RunAsync("echo started", compositor: compositor), "org_kde_kwin_fake_input");
    }

    [Test]
    public async Task ContentIsReadOnlyAndRegistered()
    {
        var output = await RunAsync("""
            cat "$SS14_LOADER_CONTENT_DB-wal" "$SS14_LOADER_CONTENT_DB-shm" > /dev/null && echo readable
            (echo x >> "$SS14_LOADER_CONTENT_DB") 2>/dev/null && echo writable
            sleep 1
            """, whileRunning: () =>
        {
            using var con = SanabiContentInstall.OpenDb(_directory);
            Assert.That(con.ExecuteScalar<long>("SELECT UsedVersion FROM RunningClient"), Is.EqualTo(7));
        });

        Assert.That(output.Trim(), Is.EqualTo("readable"));
        using var after = SanabiContentInstall.OpenDb(_directory);
        Assert.That(after.ExecuteScalar<long>("SELECT COUNT(*) FROM RunningClient"), Is.Zero);
    }

    /// <summary>
    ///     What <c>Sanabi.SandboxStart</c> did before it became the game must not be there anymore.
    /// </summary>
    [Test]
    public async Task NothingIsLeftOfTheStart()
    {
        var output = await RunAsync("""
            ls /proc/$$/fd > "$HOME/open"
            echo "files: $(ls -A /run/launcher/start; ls -A /tmp | grep -v '^sandbox-test')"
            echo "variables: $(env | grep -c EnableDiagnostics)"
            echo "processes: $(cat /proc/[0-9]*/comm | grep -vxE 'bwrap|bash|SS14.Loader|cat|grep|tr' | tr '\n' ' ')"
            echo "open: $(grep -vxE '0|1|2|255' "$HOME/open" | wc -l)" # The last one is the shell's.
            echo "arguments: $(tr '\0' ' ' < /proc/1/cmdline)"
            """);

        Assert.That(output, Does.Contain("files: \n"));
        Assert.That(output, Does.Contain("variables: 0\n"));
        Assert.That(output, Does.Contain("processes: \n"));
        Assert.That(output, Does.Contain("open: 0\n"));

        // Where things are outside of the sandbox.
        Assert.That(output, Does.Contain("arguments: /").And.Not.Contain(_compositor.Path).And.Not.Contain("/run/user"));
    }

    [Test]
    public async Task InheritsNothingFromTheLauncher()
    {
        var folder = SanabiSandboxNative.OpenInheritable(_directory);
        try
        {
            const string script = "ls -l /proc/$$/fd /proc/1/fd | grep -oE '/.*sandbox-test[^/]*$'; echo done";
            Assert.That(RunUnconfined(script), Does.Contain(_directory));
            Assert.That((await RunAsync(script)).Trim(), Is.EqualTo("done"));
        }
        finally
        {
            SanabiSandboxNative.CloseDescriptor(folder);
        }
    }

    [Test]
    public async Task EndsWithTheLauncher()
    {
        // The sandbox is disposed while it runs, which looks the same to it as the launcher being gone.
        var startInfo = await PrepareAsync("echo started; sleep 60");
        var sandbox = await EnterAsync(startInfo, new SanabiSandboxRoutes(null, [], Proxy: null), _compositor);
        using var process = Process.Start(startInfo)!;
        Assert.That(await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)), Is.EqualTo("started"));

        sandbox.Dispose();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(process.ExitCode, Is.Not.Zero);
    }

    [Test]
    public async Task PassesOnTheExitCode()
    {
        var startInfo = await PrepareAsync("exit 42");
        using var sandbox = await EnterAsync(startInfo, new SanabiSandboxRoutes(null, [], Proxy: null), _compositor);
        using var process = Process.Start(startInfo)!;
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.That(process.ExitCode, Is.EqualTo(42));
    }

    /// <summary>
    ///     The whole way, with the real loader. The engine isn't one, so that's as far as it gets.
    /// </summary>
    [Test]
    public async Task ConnectorStartsTheLoaderInIt()
    {
        var output = await LaunchWithConnectorAsync(_compositor.Path);
        TestContext.Out.WriteLine(output);
        Assert.That(output, Does.Contain("signature").IgnoreCase);
        Assert.That(output, Does.Not.Contain("bwrap:").And.Not.Contain("The sandbox failed"));
    }

    [Test]
    public async Task ConnectorDoesNotStartTheGameWithoutIt()
    {
        await AssertRefusedAsync(() => LaunchWithConnectorAsync("/nonexistent"), "Wayland or X11");
    }

    private static async Task<string> LaunchWithConnectorAsync(string waylandDisplay)
    {
        const string engineVersion = "1.0.0";
        LauncherPaths.CreateDirs();
        SqliteConnection.ClearAllPools();
        File.Delete(Path.Combine(LauncherPaths.DirUserData, "settings.db"));
        await SanabiContentInstall.OpenDb(LauncherPaths.DirLocalData).DisposeAsync();

        var cfg = new DataManager();
        cfg.Load();
        cfg.SetCVar(SanabiCVars.SandboxGame, true);
        cfg.AddEngineInstallation(new InstalledEngineVersion(engineVersion, "00"));

        var engines = (EngineManagerDynamic)RuntimeHelpers.GetUninitializedObject(typeof(EngineManagerDynamic));
        SetField(engines, "_cfg", cfg);
        var enginePath = engines.GetEnginePath(engineVersion);
        Directory.CreateDirectory(Path.GetDirectoryName(enginePath)!);
        await File.WriteAllTextAsync(enginePath, "not an engine");

        var connector = (Connector)RuntimeHelpers.GetUninitializedObject(typeof(Connector));
        SetField(connector, "_cfg", cfg);
        SetField(connector, "_engineManager", engines);
        var launch = typeof(Connector).GetMethod("LaunchClient", BindingFlags.NonPublic | BindingFlags.Instance)!;

        var before = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
        var x11Before = Environment.GetEnvironmentVariable("DISPLAY");
        try
        {
            Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", waylandDisplay);
            Environment.SetEnvironmentVariable("DISPLAY", null);
            using var session = new Connector.ClientSession();
            using var process = await (Task<Process?>)launch.Invoke(connector,
                [new ContentLaunchInfo(0, [("Robust", engineVersion)]), Array.Empty<string>(), new List<(string, string)>(), null, session, false, null])!;
            Assert.That(process!.StartInfo.ArgumentList, Does.Contain(SanabiSandboxHost.Argument));
            Assert.That(Connector.IsSandboxedGameRunning, Is.True);
            await AssertRequestsArriveAsync(session.Sandbox!);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));

            await session.ClientOutput!.WaitForDrainAsync();
            return string.Join('\n', session.ClientOutput.GetTail());
        }
        finally
        {
            Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", before);
            Environment.SetEnvironmentVariable("DISPLAY", x11Before);
            File.Delete(enginePath);
            cfg.Close();
        }
    }

    private static async Task AssertRequestsArriveAsync(SanabiGameSandbox sandbox)
    {
        var requested = new TaskCompletionSource<string>();
        Connector.SandboxOpenRequested += OnRequested;
        try
        {
            var directory = (string)typeof(SanabiGameSandbox).GetField("_directory", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(sandbox)!;
            await using (var pipe = new FileStream(Path.Combine(directory, "requests"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                await pipe.WriteAsync("open\t/\thttps://example.com/\n"u8.ToArray());

            Assert.That(await requested.Task.WaitAsync(TimeSpan.FromSeconds(5)), Is.EqualTo("https://example.com/"));
        }
        finally
        {
            Connector.SandboxOpenRequested -= OnRequested;
        }

        void OnRequested(SanabiSandboxOpenRequest request)
        {
            request.Answer(allow: false);
            requested.TrySetResult(request.Target);
        }
    }

    private static void SetField(object target, string name, object value)
        => target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(target, value);

    [Test]
    public async Task AsksTheLauncherToOpenThings()
    {
        var data = Path.Combine(_directory, "share", "Space Station 14", "data");
        var asked = new List<string>();
        var startInfo = await PrepareAsync($$"""
            xdg-open 'https://example.com/a?b=c d'; sleep 0.3
            mkdir -p '{{data}}/replays'; cd '{{data}}/replays' && xdg-open .; sleep 0.3
            xdg-open /etc; sleep 0.3
            "$SS14_LAUNCHER_PATH" --commands :RedialWait R{{Hex("full")}} C{{Hex("ss14://other.example.com:1213")}}
            sleep 0.5
            """);
        using var sandbox = await EnterAsync(startInfo, new SanabiSandboxRoutes(null, [], Proxy: null), _compositor);
        sandbox.Requests.OpenRequested += request =>
        {
            asked.Add(request.Target);
            // Never yes, that would really open it.
            request.Answer(allow: false);
        };
        using var process = Process.Start(startInfo)!;
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));

        Assert.That(asked, Is.EqualTo(new[] { "https://example.com/a?b=c%20d", data }));
        Assert.That(sandbox.Requests.Redial, Is.EqualTo((new Uri("ss14://other.example.com:1213"), "full")));
    }

    /// <summary>
    ///     .NET would run a file rather than open it.
    /// </summary>
    [Test]
    public async Task NeverRunsWhatItOpens()
    {
        var log = Path.Combine(_directory, "opened");
        var target = Path.Combine(_directory, "target");
        var requests = Directory.CreateDirectory(Path.Combine(_directory, "requests")).FullName;
        await WriteProgramAsync(target, $"echo 'ran it' >> '{log}'");

        await WithProgramAsync("xdg-open", $"echo \"$@\" >> '{log}'", async () =>
        {
            using var sandboxRequests = new SanabiSandboxRequests(requests, target, serverHost: null);
            sandboxRequests.OpenRequested += request => request.Answer(allow: true);
            // The first one can't be looked at without an error, which must not stop the others.
            var expectedLines = 0;
            foreach (var line in new[] { "open\t/\thttp://\u2100\n", $"open\t{target}\t.\n", "open\t/\thttps://example.com/a\n" })
            {
                await using (var pipe = new FileStream(Path.Combine(requests, "requests"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                    await pipe.WriteAsync(Encoding.UTF8.GetBytes(line));

                for (var i = 0; i < 100 && expectedLines > 0 && (!File.Exists(log) || (await File.ReadAllLinesAsync(log)).Length < expectedLines); i++)
                    await Task.Delay(50);

                expectedLines++;
            }
        });

        Assert.That(await File.ReadAllLinesAsync(log), Is.EqualTo(new[] { target, "https://example.com/a" }));
    }

    [Test]
    public async Task HasASoundServerOnlyIfTheUserDoes()
    {
        const string script = "[ -S \"$XDG_RUNTIME_DIR/pulse/native\" ] && echo sound; echo $ALSOFT_DRIVERS";
        var before = Environment.GetEnvironmentVariable("PULSE_SERVER");
        try
        {
            Environment.SetEnvironmentVariable("PULSE_SERVER", "unix:" + _compositor.Path);
            Assert.That(await RunAsync(script), Is.EqualTo("sound\npulse,null\n"));
            Environment.SetEnvironmentVariable("PULSE_SERVER", "unix:/nonexistent");
            Assert.That(await RunAsync(script), Is.EqualTo("null\n"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PULSE_SERVER", before);
        }
    }

    [Test]
    public async Task HasItsOwnDisplayOnX11()
    {
        // Cage offers dangerous things, but only the game is on it.
        using var display = new FakeCompositor(Path.Combine(_directory, "cage.sock"), "wl_compositor", "zwp_virtual_keyboard_manager_v1");
        var log = Path.Combine(_directory, "cage.log");
        await RunOnX11Async($$"""
            echo "$DISPLAY,$WLR_BACKENDS,$WAYLAND_DISPLAY,$(stat -c %a "$XDG_RUNTIME_DIR")" >> '{{log}}'
            while [ "$1" != -- ]; do shift; done; shift
            WAYLAND_DISPLAY='{{display.Path}}' "$@"
            echo ended >> '{{log}}'
            """, async () =>
        {
            var startInfo = await PrepareAsync("""
                [ -S "$XDG_RUNTIME_DIR/$WAYLAND_DISPLAY" ] && echo "display"
                echo "x11: $DISPLAY$XAUTHORITY$(ls -A /tmp/.X11-unix)"
                """);
            using (await EnterAsync(startInfo, new SanabiSandboxRoutes(null, [], Proxy: null), compositor: null))
            {
                using var process = Process.Start(startInfo)!;
                Assert.That(await process.StandardOutput.ReadToEndAsync(), Is.EqualTo("display\nx11: \n"));
                Assert.That(await File.ReadAllTextAsync(log), Is.EqualTo(":99,x11,,700\n"));
            }

            Assert.That(await File.ReadAllTextAsync(log), Is.EqualTo(":99,x11,,700\nended\n"));
        });
    }

    [Test]
    public Task DoesNotStartWithoutADisplayOnX11()
        => RunOnX11Async("echo 'no screen' >&2; exit 1", async () =>
        {
            var startInfo = await PrepareAsync("true");
            await AssertRefusedAsync(() => EnterAsync(startInfo, new SanabiSandboxRoutes(null, [], Proxy: null), compositor: null), "no screen");
        });

    /// <param name="cage">A script to use instead of cage.</param>
    private Task RunOnX11Async(string cage, Func<Task> action)
        => WithProgramAsync(SanabiNestedDisplay.ProgramName, cage, action, ("WAYLAND_DISPLAY", null), ("DISPLAY", ":99"));

    /// <summary>
    ///     Does something while a script takes the place of a program, and with other environment variables.
    /// </summary>
    private async Task WithProgramAsync(string name, string script, Func<Task> action, params (string Name, string? Value)[] variables)
    {
        var programs = Path.Combine(_directory, "programs");
        Directory.CreateDirectory(programs);
        await WriteProgramAsync(Path.Combine(programs, name), script);

        variables = [("PATH", $"{programs}:{Environment.GetEnvironmentVariable("PATH")}"), .. variables];
        var before = Array.ConvertAll(variables, variable => Environment.GetEnvironmentVariable(variable.Name));
        try
        {
            foreach (var (variable, value) in variables)
                Environment.SetEnvironmentVariable(variable, value);

            await action();
        }
        finally
        {
            for (var i = 0; i < variables.Length; i++)
                Environment.SetEnvironmentVariable(variables[i].Name, before[i]);
        }
    }

    private static async Task WriteProgramAsync(string path, string script)
    {
        await File.WriteAllTextAsync(path, "#!/bin/sh\n" + script);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static string Hex(string text) => Convert.ToHexString(Encoding.UTF8.GetBytes(text));

    private static async Task AssertRefusedAsync(Func<Task> launch, string reason)
    {
        var exception = await Task.Run(() => Assert.ThrowsAsync<SanabiSandboxException>(() => launch()));
        Assert.That(exception!.Message, Does.Contain(reason));
    }

    private async Task<string> RunAsync(
        string script,
        Action<ProcessStartInfo>? configure = null,
        SanabiSandboxRoutes? routes = null,
        FakeCompositor? compositor = null,
        Action? whileRunning = null,
        bool withHardwareId = false)
    {
        var startInfo = await PrepareAsync(script);
        configure?.Invoke(startInfo);

        using var sandbox = await EnterAsync(startInfo, routes ?? new SanabiSandboxRoutes(null, [], Proxy: null), compositor ?? _compositor, withHardwareId);
        using var process = Process.Start(startInfo)!;
        sandbox.RegisterClient(process, 7);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        whileRunning?.Invoke();

        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        TestContext.Out.WriteLine(await error);

        // Of the sandbox itself. The script's own errors don't matter.
        Assert.That(await error, Does.Not.Contain("The sandbox failed").And.Not.Contain("bwrap:"));
        return await output;
    }

    private static Task<SanabiGameSandbox> EnterAsync(
        ProcessStartInfo startInfo,
        SanabiSandboxRoutes routes,
        FakeCompositor? compositor,
        bool withHardwareId = false)
        => SanabiGameSandbox.EnterAsync(startInfo, routes, pipeNames: [], GamePort, serverHost: null, withMods: false, withHardwareId, compositor?.Path);

    private async Task<ProcessStartInfo> PrepareAsync(string script)
    {
        var loader = Path.Combine(_directory, "loader", "SS14.Loader");
        Directory.CreateDirectory(Path.GetDirectoryName(loader)!);
        await File.WriteAllTextAsync(loader, "#!/usr/bin/env bash\n" + script);
        File.SetUnixFileMode(loader, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var engine = Path.Combine(_directory, "engine.zip");
        await File.WriteAllTextAsync(engine, "");
        await using (var con = SanabiContentInstall.OpenDb(_directory))
        {
            await con.ExecuteAsync("INSERT OR IGNORE INTO ContentVersion (Id, Hash, ForkId, ForkVersion, LastUsed) VALUES (7, x'00', 'test', '1', '2026-01-01')");
        }

        return new ProcessStartInfo(loader, [engine, "00", engine])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            Environment = { ["SS14_LOADER_CONTENT_DB"] = Path.Combine(_directory, "content.db") },
        };
    }

    private static string RunUnconfined(string script)
    {
        using var process = TryStart("bash", "-c", script)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return output;
    }

    private static Process? TryStart(string path, params string[] arguments)
    {
        try
        {
            return Process.Start(new ProcessStartInfo(path, arguments) { RedirectStandardOutput = true, RedirectStandardError = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>
    ///     Answers just what's needed to list a compositor's features.
    /// </summary>
    private sealed class FakeCompositor : IDisposable
    {
        private readonly Socket _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        private readonly string[] _globals;

        public string Path { get; }

        public FakeCompositor(string path, params string[] globals)
        {
            Path = path;
            _globals = globals;
            _listener.Bind(new UnixDomainSocketEndPoint(path));
            _listener.Listen();
            _ = Task.Run(RunAsync);
        }

        private async Task RunAsync()
        {
            try
            {
                while (true)
                {
                    using var client = await _listener.AcceptAsync();
                    await using var stream = new NetworkStream(client);

                    // get_registry(2) and sync(3), 12 bytes each.
                    await stream.ReadExactlyAsync(new byte[24]);
                    for (var i = 0; i < _globals.Length; i++)
                    {
                        var name = Encoding.UTF8.GetBytes(_globals[i] + "\0");
                        Array.Resize(ref name, (name.Length + 3) / 4 * 4);
                        await stream.WriteAsync(Message(2, 0, [(uint)i + 1, (uint)_globals[i].Length + 1], name, [1]));
                    }

                    await stream.WriteAsync(Message(3, 0, [0], [], []));
                }
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
            {
                // Disposed.
            }
        }

        private static byte[] Message(uint sender, uint opcode, uint[] before, byte[] text, uint[] after)
        {
            var size = 8 + before.Length * 4 + text.Length + after.Length * 4;
            var data = new List<byte>();
            foreach (var value in (uint[])[sender, ((uint)size << 16) | opcode, .. before])
                data.AddRange(BitConverter.GetBytes(value));

            data.AddRange(text);
            foreach (var value in after)
                data.AddRange(BitConverter.GetBytes(value));

            return data.ToArray();
        }

        public void Dispose() => _listener.Dispose();
    }
}
