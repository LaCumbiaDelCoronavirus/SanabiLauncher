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

    [TestCase("")]
    [TestCase("\n")]
    [TestCase("a\rb\r\nc\n\rd\r\r\n\r")]
    [TestCase("\r\n\r\na")]
    public async Task SplitsLinesLikeOthers(string text)
    {
        var expected = new List<string>();
        var other = new StringReader(text);
        while (other.ReadLine() is { } line)
            expected.Add(line);

        // One letter at a time, so that every line end is split over two reads.
        foreach (var stream in new TextReader[] { new StringReader(text), new SlowReader(text) })
        {
            var reader = new SanabiLineReader(stream, maxLength: 20);
            var lines = new List<string>();
            while (await reader.ReadLineAsync() is { } line)
                lines.Add(line);

            Assert.That(lines, Is.EqualTo(expected));
        }
    }

    [Test]
    public async Task ReadsTextUpToTheLimit()
    {
        Assert.That(await SanabiLineReader.ReadToEndAsync(new StringReader("report"), maxLength: 10_000), Is.EqualTo("report"));
        Assert.That(await SanabiLineReader.ReadToEndAsync(new EndlessReader(), maxLength: 10_000), Has.Length.EqualTo(10_000));
    }

    private sealed class SlowReader(string text) : TextReader
    {
        private int _position;

        public override ValueTask<int> ReadAsync(System.Memory<char> buffer, CancellationToken cancel = default)
        {
            if (_position == text.Length)
                return ValueTask.FromResult(0);

            buffer.Span[0] = text[_position++];
            return ValueTask.FromResult(1);
        }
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
