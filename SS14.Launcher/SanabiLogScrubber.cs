using System;
using System.Collections.Generic;
using System.Linq;

namespace SS14.Launcher;

/// <summary>
///     Privacy scrubbing for text that ends up in the persistent launcher log (and, via
///         <see cref="Models.SanabiCrash.SanabiCrashReportBuilder"/>, in crash reports) — i.e. the files a user is
///         most likely to hand to someone else for support. The live console sink is left untouched, so running the
///         launcher from a terminal still shows everything.
/// </summary>
/// <remarks>
///     Two independent concerns:
///     <list type="bullet">
///         <item>
///             <b>User paths (always collapsed).</b> The user's home directory is rewritten to <c>~</c> wherever it
///                 appears, which strips the OS username (the actual identity leak) while keeping the rest of every
///                 path intact. Paths <i>outside</i> the home directory (e.g. a read-only mount that is itself the
///                 problem) never match the home prefix, so they survive verbatim and stay debuggable.
///         </item>
///         <item>
///             <b>Network identity (opt-out).</b> Structured log properties that name <i>who</i> the user is or
///                 <i>which</i> servers they talk to (see <see cref="SensitivePropertyNames"/>) are replaced with
///                 <see cref="RedactionMarker"/>. This is gated by <c>SanabiCVars.RedactLauncherLogs</c> (on by
///                 default); turn it off to get full addresses back when a connection problem needs them.
///         </item>
///     </list>
///     Only scalar values of known-sensitive <i>property names</i> are redacted — never message templates,
///         exceptions or stack traces — so diagnostics for a mod/patch that makes the game fall over stay fully
///         intact.
/// </remarks>
public static class SanabiLogScrubber
{
    public const string RedactionMarker = "[redacted]";

    /// <summary>
    ///     Serilog property names whose scalar values identify the user or the servers they connect to. Matched
    ///         case-insensitively against the names used in log message templates across the launcher.
    /// </summary>
    public static readonly IReadOnlySet<string> SensitivePropertyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Address",     // server / connect addresses
        "EndPoint",    // resolved DNS endpoints
        "Local",       // local relay endpoint
        "Proxy",       // proxy display string (its host)
        "Host",        // hostnames being resolved
        "HubAddress",  // which hub the user queries
        "Server",      // server names/addresses
        "Uri",         // server URIs
        "Fingerprint", // the launcher fingerprint (identity)
        "login",       // "Username/UserId"
    };

    // Computed once: distinct home prefixes, longest first so a nested prefix wins.
    private static readonly string[] HomePrefixes = BuildHomePrefixes();

    private static string[] BuildHomePrefixes()
    {
        var prefixes = new List<string>();

        void Add(string? path)
        {
            if (!string.IsNullOrEmpty(path))
                prefixes.Add(path.TrimEnd('/', '\\'));
        }

        Add(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        Add(Environment.GetEnvironmentVariable("HOME"));
        Add(Environment.GetEnvironmentVariable("USERPROFILE"));

        return prefixes
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(p => p.Length)
            .ToArray();
    }

    /// <summary>
    ///     Rewrites the user's home directory to <c>~</c> everywhere it appears, including the opposite path
    ///         separator (a Windows home sometimes gets logged with forward slashes). Nothing else is touched.
    /// </summary>
    public static string CollapseUserPaths(string text)
    {
        foreach (var home in HomePrefixes)
        {
            text = text.Replace(home, "~", StringComparison.OrdinalIgnoreCase);

            var flipped = home.Contains('\\') ? home.Replace('\\', '/') : home.Replace('/', '\\');
            if (!string.Equals(flipped, home, StringComparison.Ordinal))
                text = text.Replace(flipped, "~", StringComparison.OrdinalIgnoreCase);
        }

        return text;
    }
}
