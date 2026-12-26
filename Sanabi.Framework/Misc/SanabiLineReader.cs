using System.Text;

namespace Sanabi.Framework.Misc;

/// <summary>
///     Reads lines from something that may be out to fill up the memory, like a hacked game: what a line has beyond the
///         limit is thrown away.
/// </summary>
public sealed class SanabiLineReader(TextReader reader, int maxLength)
{
    private readonly char[] _buffer = new char[4096];
    private int _position;
    private int _length;

    /// <returns>The next line, or null at the end.</returns>
    public async ValueTask<string?> ReadLineAsync(CancellationToken cancel = default)
    {
        var line = new StringBuilder();
        var any = false;
        while (true)
        {
            if (_position == _length)
            {
                _position = 0;
                _length = await reader.ReadAsync(_buffer.AsMemory(), cancel);
                if (_length == 0)
                    return any ? Finish() : null;
            }

            any = true;
            var rest = _buffer.AsMemory(_position, _length - _position);
            var end = rest.Span.IndexOf('\n');
            var part = end < 0 ? rest : rest[..end];
            line.Append(part[..Math.Min(part.Length, maxLength - line.Length)]);
            _position += end < 0 ? part.Length : part.Length + 1;

            if (end >= 0)
                return Finish();
        }

        string Finish()
        {
            if (line.Length > 0 && line[^1] == '\r')
                line.Length--;

            return line.ToString();
        }
    }

    /// <returns>Everything up to the limit.</returns>
    public static async Task<string> ReadToEndAsync(TextReader reader, int maxLength, CancellationToken cancel = default)
    {
        var buffer = new char[4096];
        var text = new StringBuilder();
        while (text.Length < maxLength)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, maxLength - text.Length)), cancel);
            if (read == 0)
                break;

            text.Append(buffer, 0, read);
        }

        return text.ToString();
    }
}
