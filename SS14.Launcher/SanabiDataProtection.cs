using System;
using System.IO;
using Serilog;

namespace SS14.Launcher;

/// <summary>
///     Locks down the launcher's on-disk data so another local user can't read what it keeps at rest — the config
///         DB in particular, which holds auth tokens, the launcher fingerprint, the per-account HWID seed and proxy
///         credentials. By default <see cref="Helpers.EnsureDirectoryExists"/> leaves the data directory at the
///         process umask (world-readable on a typical Linux box), so without this anyone with a login on the same
///         machine could read those secrets straight off disk.
/// </summary>
/// <remarks>
///     Unix only. Setting the data directories to owner-only (<c>0700</c>) is the real lever: a directory others
///         can't traverse makes every file inside unreachable regardless of the file's own mode. The DB files are
///         additionally set to <c>0600</c> as defense in depth and to fix databases that an older launcher already
///         wrote world-readable. On Windows this is a no-op: the data lives under the user's profile, whose ACLs
///         already keep other standard users out. Everything here is best-effort — a failure is logged and
///         swallowed, never allowed to block startup.
/// </remarks>
public static class SanabiDataProtection
{
    private const UnixFileMode OwnerOnlyDirectory =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute; // 0700

    private const UnixFileMode OwnerOnlyFile =
        UnixFileMode.UserRead | UnixFileMode.UserWrite; // 0600

    /// <summary>
    ///     Restrict the launcher's data directories and sensitive files to the current user. Call once at startup,
    ///         after the directories exist and the config DB has been opened at least once.
    /// </summary>
    public static void Harden()
    {
        if (OperatingSystem.IsWindows())
            return;

        // Directories first: 0700 alone already blocks other users from reaching anything inside.
        RestrictDirectory(LauncherPaths.DirUserData);
        RestrictDirectory(LauncherPaths.DirLocalData);
        RestrictDirectory(LauncherPaths.DirLogs);
        RestrictDirectory(LauncherPaths.SanabiDirPath);

        // Then the files that actually hold secrets, in case they predate this or live outside the dirs above.
        RestrictFile(Path.Combine(LauncherPaths.DirUserData, "settings.db"));
        RestrictFile(LauncherPaths.PathContentDb);
    }

    /// <summary>Set a directory to owner-only (0700) on Unix, if it exists. Best-effort.</summary>
    public static void RestrictDirectory(string path)
    {
        if (OperatingSystem.IsWindows() || !Directory.Exists(path))
            return;

        TrySetMode(path, OwnerOnlyDirectory);
    }

    /// <summary>Set a file to owner-only (0600) on Unix, if it exists. Best-effort.</summary>
    public static void RestrictFile(string path)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(path))
            return;

        TrySetMode(path, OwnerOnlyFile);
    }

    private static void TrySetMode(string path, UnixFileMode mode)
    {
        try
        {
            File.SetUnixFileMode(path, mode);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Log.Warning(e, "Could not restrict permissions on {Path}", path);
        }
    }
}
