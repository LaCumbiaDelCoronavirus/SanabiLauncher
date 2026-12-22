using System.Collections.Generic;
using System.IO;
using Serilog.Events;
using Serilog.Formatting;

namespace SS14.Launcher;

/// <summary>
///     Wraps the launcher's persistent file sink so that what lands on disk is privacy-scrubbed, while the live
///         console sink keeps rendering everything. Delegates the actual rendering to <paramref name="inner"/>
///         (the normal output-template formatter), then runs the result through <see cref="SanabiLogScrubber"/>.
/// </summary>
/// <remarks>
///     User-path collapsing always runs. Sensitive-property redaction runs only when
///         <paramref name="redactSensitiveValues"/> is set (driven by <c>SanabiCVars.RedactLauncherLogs</c>), and
///         never rewrites message text, exceptions or stack traces — only the scalar values of
///         <see cref="SanabiLogScrubber.SensitivePropertyNames"/>. A mod or patch blowing up still logs its full
///         exception and output.
/// </remarks>
public sealed class SanabiLogFileFormatter : ITextFormatter
{
    private readonly ITextFormatter _inner;
    private readonly bool _redactSensitiveValues;

    public SanabiLogFileFormatter(ITextFormatter inner, bool redactSensitiveValues)
    {
        _inner = inner;
        _redactSensitiveValues = redactSensitiveValues;
    }

    public void Format(LogEvent logEvent, TextWriter output)
    {
        var effective = _redactSensitiveValues ? RedactSensitiveProperties(logEvent) : logEvent;

        // Render through the inner formatter, then collapse user paths on the finished text so paths baked into
        // messages, exceptions and stack traces are caught too — not just structured properties.
        var buffer = new StringWriter();
        _inner.Format(effective, buffer);
        output.Write(SanabiLogScrubber.CollapseUserPaths(buffer.ToString()));
    }

    private static LogEvent RedactSensitiveProperties(LogEvent logEvent)
    {
        var sensitive = SanabiLogScrubber.SensitivePropertyNames;

        var hasSensitive = false;
        foreach (var name in logEvent.Properties.Keys)
        {
            if (sensitive.Contains(name))
            {
                hasSensitive = true;
                break;
            }
        }

        // Common case: nothing to redact, so don't allocate a new event.
        if (!hasSensitive)
            return logEvent;

        var properties = new List<LogEventProperty>(logEvent.Properties.Count);
        foreach (var (name, value) in logEvent.Properties)
        {
            // Only mask scalar values of sensitive names: a structured object keeps its shape, and non-sensitive
            // names (e.g. a {Path}, already home-collapsed above) stay untouched for debugging.
            properties.Add(sensitive.Contains(name) && value is ScalarValue
                ? new LogEventProperty(name, new ScalarValue(SanabiLogScrubber.RedactionMarker))
                : new LogEventProperty(name, value));
        }

        return new LogEvent(
            logEvent.Timestamp,
            logEvent.Level,
            logEvent.Exception,
            logEvent.MessageTemplate,
            properties);
    }
}
