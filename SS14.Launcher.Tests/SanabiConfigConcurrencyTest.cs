#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Sanabi.Framework.Data;
using SS14.Launcher.Models.Data;

namespace SS14.Launcher.Tests;

[TestFixture]
public sealed class SanabiConfigConcurrencyTest
{
    /// <summary>
    ///     What download threads do while the UI thread loads the settings of more accounts.
    /// </summary>
    [Test]
    public async Task SettingsCanBeReadWhileAccountsAreAdded()
    {
        for (var round = 0; round < 5; round++)
        {
            var cfg = new DataManager();
            cfg.InitializeCVars();
            using var done = new CancellationTokenSource();
            var readers = Enumerable.Range(0, 3).Select(_ => Task.Factory.StartNew(() =>
            {
                while (!done.IsCancellationRequested)
                    Assert.That(cfg.GetCVar(SanabiCVars.PassFingerprint), Is.True);
            }, TaskCreationOptions.LongRunning)).ToArray();

            // Overwriting only skips reading saved values from disk.
            cfg.AssignAccountCVars(Enumerable.Range(0, 20_000).Select(_ => Guid.NewGuid()).ToArray(),
                typeof(SanabiAccountCVars), overwrite: true);

            await done.CancelAsync();
            await Task.WhenAll(readers);
        }
    }
}
