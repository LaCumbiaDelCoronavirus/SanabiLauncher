#nullable enable
using System;
using System.Threading.Tasks;
using NUnit.Framework;
using SS14.Launcher.Utility;

namespace SS14.Launcher.Tests;

[TestFixture]
public sealed class SanabiBoundedWaitTest
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(4.5);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Test]
    public async Task SlowWorkCarriesOnBehindTheLimit()
    {
        var answer = new TaskCompletionSource();
        var limit = new TaskCompletionSource();
        var finished = new TaskCompletionSource();
        TimeSpan? askedFor = null;

        var wait = SanabiBoundedWait.RunAsync(async () =>
        {
            await answer.Task;
            finished.SetResult();
        }, Limit, delay: time =>
        {
            askedFor = time;
            return limit.Task;
        });
        Assert.That(wait.IsCompleted, Is.False);

        limit.SetResult();
        await wait.WaitAsync(Timeout);
        Assert.That(askedFor, Is.EqualTo(Limit));
        Assert.That(finished.Task.IsCompleted, Is.False);

        answer.SetResult();
        await finished.Task.WaitAsync(Timeout);
    }

    [Test]
    public async Task FinishedWorkEndsTheWait([Values] bool fails)
    {
        var wait = SanabiBoundedWait.RunAsync(
            () => fails ? Task.FromException(new InvalidOperationException()) : Task.CompletedTask,
            Limit,
            delay: _ => new TaskCompletionSource().Task);

        await wait.WaitAsync(Timeout);
    }
}
