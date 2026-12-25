#nullable enable
using NUnit.Framework;
using SS14.Loader;

namespace SS14.Launcher.Tests;

/// <summary>
///     Correctness guard for the loader's runtime-assembled fork names.
/// </summary>
/// <remarks>
///     SS14.Loader resolves the fork by decoding <c>"Sanabi.Framework.dll"</c> and
///     <c>"Sanabi.Framework.Bootstrap.SanabiLoaderEntry"</c> from XOR-encoded bytes at runtime (instead of plaintext
///     literals), so a <c>strings</c>/memory scan of the "vanilla" loader finds no fork marker
///     (<see cref="SanabiPackagedFootprintTest"/> asserts that absence). That obfuscation sits on the <b>critical
///     bootstrap path</b>: one wrong byte would make the loader fail to resolve the fork and silently run the game
///     completely vanilla — every patch dropped, no error. <c>SS14.Loader/ForkNaming.cs</c> is compiled into this
///     test project (linked), so this asserts the exact code the loader runs decodes to the right names.
/// </remarks>
[TestFixture]
public sealed class SanabiLoaderNameObfuscationTest
{
    [Test]
    public void AssembledForkNamesDecodeExactly()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ForkNaming.AssemblyFileName(), Is.EqualTo("Sanabi.Framework.dll"));
            Assert.That(ForkNaming.EntryTypeName(), Is.EqualTo("Sanabi.Framework.Bootstrap.SanabiLoaderEntry"));
            // A wrong byte here would silently stop the loader scrubbing HARMONY_DEBUG on redial (a Harmony tell).
            Assert.That(ForkNaming.RedialScrubEnvName(), Is.EqualTo("HARMONY_DEBUG"));
            // A wrong byte here would make the on-demand dependency resolver never match, so 0Harmony would never
            // resolve and every patch-enabled run would throw FileNotFoundException instead of starting.
            Assert.That(ForkNaming.DependencyAssemblyName(), Is.EqualTo("0Harmony"));
        });
    }
}
