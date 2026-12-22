#nullable enable
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using Sanabi.Framework.Misc.Net;

namespace SS14.Launcher.Tests;

/// <summary>
///     <see cref="NetHelpers.TryParseHostToIp"/> must return an IP literal directly, without ever reaching DNS: a
///         launcher-side DNS lookup for a target is a detection vector, and the proxy gate relies on literals being
///         resolved locally and hostnames being left to the proxy.
/// </summary>
[TestFixture]
public sealed class SanabiNetHelpersTest
{
    [Test]
    public async Task Ipv4LiteralIsReturnedVerbatim()
    {
        // TEST-NET-3: a syntactically valid literal that is meaningless as a DNS name, so a correct implementation
        // returns it from the parse fast-path rather than attempting (and failing) a lookup.
        var ip = await NetHelpers.TryParseHostToIp("192.0.2.123");

        Assert.That(ip, Is.EqualTo(IPAddress.Parse("192.0.2.123")));
    }

    [Test]
    public void ClearCacheIsCallable()
    {
        Assert.DoesNotThrow(NetHelpers.ClearCache);
    }
}
