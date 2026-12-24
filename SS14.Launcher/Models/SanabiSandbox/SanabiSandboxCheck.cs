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

    private const string AppArmorRestrictionPath = "/proc/sys/kernel/apparmor_restrict_unprivileged_userns";

    // By the ID in /etc/os-release, or what ID_LIKE says it's based on.
    private static readonly Dictionary<string, string> InstallCommands = new()
    {
        ["debian"] = "sudo apt install bubblewrap",
        ["ubuntu"] = "sudo apt install bubblewrap",
        ["fedora"] = "sudo dnf install bubblewrap",
        ["rhel"] = "sudo dnf install bubblewrap",
        ["arch"] = "sudo pacman -S bubblewrap",
        ["suse"] = "sudo zypper install bubblewrap",
        ["opensuse"] = "sudo zypper install bubblewrap",
        ["void"] = "sudo xbps-install -S bubblewrap",
        ["gentoo"] = "sudo emerge --ask sys-apps/bubblewrap",
    };

    // Based on one of the above, but packages can't be installed like that.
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

            var compositorSocket = SanabiWaylandContext.FindCompositorSocket();
            directory = CreateDirectory(GetRuntimeDirectory());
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
        directories ??= (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Append("/usr/bin");

        var path = directories.Select(directory => Path.Combine(directory, "bwrap")).FirstOrDefault(File.Exists);
        if (path == null)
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

        // One in another, like for the game. AppArmor's usual rules for bubblewrap only allow the outer one.
        var (exitCode, error) = await RunAsync(
            path,
            [
                "--unshare-user", "--unshare-net", "--dev-bind", "/", "/", "--", path,
                "--unshare-user", "--unshare-ipc", "--unshare-pid", "--unshare-uts", "--disable-userns", "--cap-drop", "ALL",
                "--ro-bind", "/", "/", "--proc", "/proc", "--dev", "/dev", "--", "true",
            ],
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
    ///     How to install bubblewrap here, or null if that's unknown or not possible with a command.
    /// </summary>
    public static string? FindInstallCommand()
    {
        const string osReleasePath = "/etc/os-release";
        try
        {
            // Fedora Silverblue and the like.
            return File.Exists("/run/ostree-booted") ? null : FindInstallCommand(File.ReadAllText(osReleasePath));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string? FindInstallCommand(string osRelease)
    {
        var names = Read("ID").Concat(Read("ID_LIKE")).ToArray();
        return names.Any(ImmutableSystems.Contains)
            ? null
            : names.Select(name => InstallCommands.GetValueOrDefault(name)).FirstOrDefault(command => command != null);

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
