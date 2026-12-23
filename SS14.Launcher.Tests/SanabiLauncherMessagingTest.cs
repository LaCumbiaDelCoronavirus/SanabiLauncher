#nullable enable
using System;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using NUnit.Framework;

namespace SS14.Launcher.Tests;

/// <summary>
///     The single-instance pipe against clients that misbehave. Every test uses its own pipe name: an installed
///         launcher may be listening on the real one.
/// </summary>
[TestFixture]
[Parallelizable(ParallelScope.All)]
public sealed class SanabiLauncherMessagingTest
{
    [Test]
    public async Task SecondInstanceHandsItsCommandsOver()
    {
        using var deadline = Deadline();
        var cancel = deadline.Token;
        using var server = new Server();

        var sent = new LauncherMessaging(server.BaseName).SendCommandsOrClaim(["first", "", "second"]);

        Assert.That(sent, Is.True);
        Assert.That(await server.Next(cancel), Is.EqualTo("first"));
        Assert.That(await server.Next(cancel), Is.Empty);
        Assert.That(await server.Next(cancel), Is.EqualTo("second"));
    }

    [Test]
    public async Task ConnectionsDoNotShareBufferedInput()
    {
        using var deadline = Deadline();
        var cancel = deadline.Token;
        using var server = new Server();

        await server.Send("one\r\ntwo", cancel);
        await server.Send("three\n", cancel);

        Assert.That(await server.Next(cancel), Is.EqualTo("one"));
        Assert.That(await server.Next(cancel), Is.EqualTo("two"));
        Assert.That(await server.Next(cancel), Is.EqualTo("three"));
    }

    [Test]
    public async Task ServerSurvivesAFailingCommand()
    {
        using var deadline = Deadline();
        var cancel = deadline.Token;
        using var server = new Server();

        await server.Send("throw\nskipped\n", cancel);
        await server.Send("after\n", cancel);

        Assert.That(await server.Next(cancel), Is.EqualTo("after"));
    }

    [Test]
    public async Task OverlongLineDropsOnlyThatConnection()
    {
        using var deadline = Deadline();
        var cancel = deadline.Token;
        using var server = new Server();
        var longest = new string('a', SanabiPipeCommandReader.MaxLineLength);

        await server.Send(longest + "\n", cancel);
        await server.Send(longest + "a\n", cancel);
        await server.Send("after\n", cancel);

        Assert.That(await server.Next(cancel), Is.EqualTo(longest));
        Assert.That(await server.Next(cancel), Is.EqualTo("after"));
    }

    [Test]
    public async Task StopsWhileAClientSaysNothing()
    {
        using var deadline = Deadline();
        var cancel = deadline.Token;
        using var server = new Server();
        await using var client = await server.Connect(cancel);
        await client.WriteAsync("hello\n"u8.ToArray(), cancel);
        await server.Next(cancel);

        var stopwatch = Stopwatch.StartNew();
        server.Messaging.StopAndWait();

        Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(1.5)));
    }

    [Test]
    public async Task StopGivesUpOnAStuckCommand()
    {
        using var deadline = Deadline();
        var cancel = deadline.Token;
        using var server = new Server();
        await server.Send("hang\n", cancel);
        await server.Next(cancel);

        var stop = Task.Run(server.Messaging.StopAndWait, cancel);

        await stop.WaitAsync(TimeSpan.FromSeconds(8), cancel);
    }

    private static CancellationTokenSource Deadline() => new(TimeSpan.FromSeconds(20));

    private sealed class Server : IDisposable
    {
        private readonly Channel<string> _lines = Channel.CreateUnbounded<string>();
        private readonly TaskCompletionSource _stuckCommand = new();

        public string BaseName { get; } = "sanabi-test-" + Guid.NewGuid().ToString("N")[..12];
        public LauncherMessaging Messaging { get; }

        public Server()
        {
            Messaging = new LauncherMessaging(BaseName);
            Assert.That(Messaging.SendCommandsOrClaim([], sendAnyway: false), Is.False);
            Messaging.StartServerTask(Receive);
        }

        private ValueTask Receive(string line)
        {
            if (line == "throw")
                throw new InvalidOperationException("Command failed");

            _lines.Writer.TryWrite(line);

            return line == "hang" ? new ValueTask(_stuckCommand.Task) : ValueTask.CompletedTask;
        }

        public ValueTask<string> Next(CancellationToken cancel) => _lines.Reader.ReadAsync(cancel);

        public async Task<NamedPipeClientStream> Connect(CancellationToken cancel)
        {
            var client = new NamedPipeClientStream(".", Messaging.PipeName, PipeDirection.InOut,
                PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            await client.ConnectAsync(cancel);

            return client;
        }

        public async Task Send(string text, CancellationToken cancel)
        {
            await using var client = await Connect(cancel);
            try
            {
                await client.WriteAsync(Encoding.UTF8.GetBytes(text), cancel);
            }
            catch (System.IO.IOException)
            {
                // The server hung up on us.
            }
        }

        public void Dispose()
        {
            // So that a broken StopAndWait fails the test instead of hanging it.
            _stuckCommand.TrySetResult();
            Messaging.StopAndWait();
        }
    }
}
