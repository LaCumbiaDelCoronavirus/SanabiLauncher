#nullable enable
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Sanabi.Framework.Misc;

namespace SS14.Launcher.Tests;

public sealed class SanabiLineReaderTest
{
    [Test]
    public async Task ReadsLinesUpToTheLimit()
    {
        var reader = new SanabiLineReader(new StringReader($"one\r\n\n{new string('x', 10_000)}\nlast"), maxLength: 20);
        var lines = new List<string>();
        while (await reader.ReadLineAsync() is { } line)
            lines.Add(line);

        Assert.That(lines, Is.EqualTo(new[] { "one", "", new string('x', 20), "last" }));
    }

    [Test]
    public async Task ReadsTextUpToTheLimit()
    {
        Assert.That(await SanabiLineReader.ReadToEndAsync(new StringReader("report"), maxLength: 10_000), Is.EqualTo("report"));
        Assert.That(await SanabiLineReader.ReadToEndAsync(new EndlessReader(), maxLength: 10_000), Has.Length.EqualTo(10_000));
    }

    private sealed class EndlessReader : TextReader
    {
        public override ValueTask<int> ReadAsync(System.Memory<char> buffer, CancellationToken cancel = default)
        {
            buffer.Span.Fill('x');
            return ValueTask.FromResult(buffer.Length);
        }
    }
}
