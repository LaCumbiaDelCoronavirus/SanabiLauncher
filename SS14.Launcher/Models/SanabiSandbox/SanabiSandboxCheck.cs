using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace SS14.Launcher.Models.SanabiSandbox;

/// <summary>
///     Finds out whether the game can be sandboxed on this system, for the settings and before each launch.
/// </summary>
internal static class SanabiSandboxCheck
{
    // --disable-userns was added in it.
    private static readonly Version MinimumBubblewrapVersion = new(0, 8, 0);

    /// <summary>
    ///     What cuts the game off from the rest of the system, apart from which files it gets. Systems may refuse these.
    /// </summary>
    public static readonly string[] IsolationOptions =
    [
        "--unshare-user", "--unshare-net", "--unshare-ipc", "--unshare-pid", "--unshare-uts",
        "--disable-userns",
        "--cap-drop", "ALL",
    ];

    private const string AppArmorRestrictionPath = "/proc/sys/kernel/apparmor_restrict_unprivileged_userns";

    // Ubuntu 24.04 has AppArmor rules that let bubblewrap create sandboxes, but doesn't use them. Later ones do.
    private const string AppArmorRulesPath = "/etc/apparmor.d/bwrap-userns-restrict";
    private const string AllowInAppArmorCommand =
        "sudo apt install apparmor-profiles && " +
        "sudo ln -s /usr/share/apparmor/extra-profiles/bwrap-userns-restrict /etc/apparmor.d/ && " +
        "sudo systemctl reload apparmor";

    // By the ID in /etc/os-release, or what ID_LIKE says it's based on. Null for what it doesn't have.
    private static readonly Dictionary<string, (string Command, string Bubblewrap, string? Cage)> InstallCommands = new()
    {
        ["debian"] = ("sudo apt install", "bubblewrap", "cage"),
        ["ubuntu"] = ("sudo apt install", "bubblewrap", "cage"),
        ["fedora"] = ("sudo dnf install", "bubblewrap", "cage"),
        ["rhel"] = ("sudo dnf install", "bubblewrap", null),
        ["arch"] = ("sudo pacman -S", "bubblewrap", "cage"),
        ["suse"] = ("sudo zypper install", "bubblewrap", "cage"),
        ["opensuse"] = ("sudo zypper install", "bubblewrap", "cage"),
        ["void"] = ("sudo xbps-install -S", "bubblewrap", "cage"),
        ["gentoo"] = ("sudo emerge --ask", "sys-apps/bubblewrap", null),
    };

    // Based on one of the above, but packages can't be installed like that.
    // TODO: Say how to do it on these too. The settings only name the package, which doesn't help much there.
    private static readonly string[] ImmutableSystems = ["steamos", "nixos"];

    /// <summary>
    ///     Tries everything that doesn't depend on a server. Null means that the game can be sandboxed.
    /// </summary>
    public static async Task<SanabiSandboxException?> FindProblemAsync(CancellationToken cancel = default)
    {
        string? directory = null;
        try
        {
            await FindBubblewrapAsync(cancel: cancel);
            SanabiSandboxSeccomp.Build(RuntimeInformation.ProcessArchitecture);

            var runtimeDirectory = GetRuntimeDirectory();

            if (SanabiWaylandContext.FindCompositorSocket() is not { } compositorSocket)
            {
                // Not started, as that would open a window.
                FindCage();
                return null;
            }

            directory = CreateDirectory(runtimeDirectory);
            SanabiWaylandContext.Create(compositorSocket, directory).Dispose();
            return null;
        }
        catch (SanabiSandboxException e)
        {
            return e;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new SanabiSandboxException(e.Message, e);
        }
        finally
        {
            if (directory != null)
                Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    ///     The path of a bubblewrap that works.
    /// </summary>
    /// <param name="directories">Where to look, by default where programs normally are.</param>
    /// <exception cref="SanabiSandboxException">There is none.</exception>
    public static async Task<string> FindBubblewrapAsync(IEnumerable<string>? directories = null, CancellationToken cancel = default)
    {
        if (FindProgram("bwrap", directories) is not { } path)
        {
            throw new SanabiSandboxException("The sandbox needs bubblewrap. Install the \"bubblewrap\" package of your distribution.")
            {
                Problem = SanabiSandboxProblem.BubblewrapMissing,
            };
        }

        // "bubblewrap 0.13.1"
        var (_, output) = await RunAsync(path, ["--version"], cancel);
        if (!Version.TryParse(output.Trim().Split(' ')[^1], out var version) || version < MinimumBubblewrapVersion)
        {
            throw new SanabiSandboxException($"The sandbox needs bubblewrap {MinimumBubblewrapVersion} or newer, but found \"{output.Trim()}\".")
            {
                Problem = SanabiSandboxProblem.BubblewrapOutdated,
            };
        }

        var (exitCode, error) = await RunAsync(
            path,
            [.. IsolationOptions, "--ro-bind", "/", "/", "--proc", "/proc", "--dev", "/dev", "--", "true"],
            cancel);
        if (exitCode != 0)
        {
            throw new SanabiSandboxException($"This system doesn't let bubblewrap create sandboxes: {error.Trim()}")
            {
                Problem = IsRestrictedByAppArmor() ? SanabiSandboxProblem.BlockedByAppArmor : SanabiSandboxProblem.Blocked,
            };
        }

        return path;
    }

    /// <summary>
    ///     The path of cage, which the game needs on X11, see <see cref="SanabiNestedDisplay"/>.
    /// </summary>
    /// <param name="directories">Where to look, by default where programs normally are.</param>
    /// <exception cref="SanabiSandboxException">It isn't installed, or this isn't X11 either.</exception>
    public static string FindCage(IEnumerable<string>? directories = null)
    {
        if (!SanabiNestedDisplay.IsX11Available)
            throw new SanabiSandboxException("The sandbox needs a Wayland or X11 session.");

        return FindProgram(SanabiNestedDisplay.ProgramName, directories) ??
               throw new SanabiSandboxException("On X11, the sandbox needs cage. Install the \"cage\" package of your distribution.")
               {
                   Problem = SanabiSandboxProblem.CageMissing,
               };
    }

    private static string? FindProgram(string name, IEnumerable<string>? directories)
    {
        directories ??= (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Append("/usr/bin");

        return directories.Select(directory => Path.Combine(directory, name)).FirstOrDefault(File.Exists);
    }

    /// <summary>
    ///     A command that fixes the problem, or null if there's none or it's unknown.
    /// </summary>
    public static string? FindFixCommand(SanabiSandboxProblem problem)
    {
        const string osReleasePath = "/etc/os-release";
        try
        {
            // Fedora Silverblue and the like.
            if (File.Exists("/run/ostree-booted"))
                return null;

            // It's something else then.
            if (problem == SanabiSandboxProblem.BlockedByAppArmor && Path.Exists(AppArmorRulesPath))
                return null;

            return FindFixCommand(problem, File.ReadAllText(osReleasePath));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string? FindFixCommand(SanabiSandboxProblem problem, string osRelease)
    {
        var names = Read("ID").Concat(Read("ID_LIKE")).ToArray();
        if (names.Any(ImmutableSystems.Contains) || names.FirstOrDefault(InstallCommands.ContainsKey) is not { } system)
            return null;

        if (problem == SanabiSandboxProblem.BlockedByAppArmor)
            return names.Contains("ubuntu") ? AllowInAppArmorCommand : null;

        var (command, bubblewrap, cage) = InstallCommands[system];
        var package = problem switch
        {
            SanabiSandboxProblem.BubblewrapMissing => bubblewrap,
            SanabiSandboxProblem.CageMissing => cage,
            _ => null,
        };
        return package != null ? $"{command} {package}" : null;

        IEnumerable<string> Read(string key)
            => osRelease.Split('\n')
                .Where(line => line.StartsWith(key + "=", StringComparison.Ordinal))
                .Take(1)
                .SelectMany(line => line[(key.Length + 1)..].Trim().Trim('"', '\'').Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>
    ///     Only exists in memory, which is where a file with a login token belongs.
    /// </summary>
    public static string GetRuntimeDirectory()
    {
        var path = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        return !string.IsNullOrEmpty(path) && Directory.Exists(path)
            ? path
            : throw new SanabiSandboxException("The sandbox needs XDG_RUNTIME_DIR to be set.");
    }

    /// <summary>
    ///     A new one that only the user can open.
    /// </summary>
    public static string CreateDirectory(string parent)
    {
        var path = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private static bool IsRestrictedByAppArmor()
    {
        try
        {
            return File.ReadAllText(AppArmorRestrictionPath).Trim() == "1";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(string path, string[] arguments, CancellationToken cancel)
    {
        using var process = Process.Start(new ProcessStartInfo(path, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var output = process.StandardOutput.ReadToEndAsync(cancel);
        var error = process.StandardError.ReadToEndAsync(cancel);
        await process.WaitForExitAsync(cancel);
        return (process.ExitCode, await output + await error);
    }
}
