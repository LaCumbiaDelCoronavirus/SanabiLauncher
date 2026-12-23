#nullable enable
using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SS14.Launcher;

/// <summary>
///     Reads the newline-terminated commands one client of <see cref="LauncherMessaging"/> sends.
///         Unlike <see cref="TextReader.ReadLineAsync()"/> it limits how much a peer can make us buffer.
/// </summary>
internal static class SanabiPipeCommandReader
{
    public const int MaxLineLength = 64 * 1024;

    /// <summary>
    ///     Passes each line to <paramref name="onLine"/> until the client closes its end.
    ///         Lines end like they do for <see cref="TextReader.ReadLine"/>.
    /// </summary>
    /// <exception cref="InvalidDataException">A line was longer than <see cref="MaxLineLength"/>.</exception>
    public static async Task ReadLinesAsync(Stream stream, Func<string, ValueTask> onLine, CancellationToken cancel)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        var buffer = new char[4096];
        var line = new StringBuilder();
        var previous = '\0';
        int read;

        // WaitAsync as well, because not every pipe read can be cancelled.
        while ((read = await reader.ReadAsync(buffer, cancel).AsTask().WaitAsync(cancel).ConfigureAwait(false)) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                var character = buffer[i];
                var secondOfPair = character == '\n' && previous == '\r';
                previous = character;

                if (secondOfPair)
                    continue;

                if (character is '\r' or '\n')
                {
                    await onLine(line.ToString()).ConfigureAwait(false);
                    line.Clear();
                    continue;
                }

                if (line.Length == MaxLineLength)
                    throw new InvalidDataException("Command line is too long.");

                line.Append(character);
            }
        }

        if (line.Length > 0)
            await onLine(line.ToString()).ConfigureAwait(false);
    }
}
