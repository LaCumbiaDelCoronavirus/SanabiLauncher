#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Sanabi.Framework.Data;
using SS14.Launcher.Models.Data;

namespace SS14.Launcher.Tests;

/// <summary>
///     The mimic exists so the fork's startup request pattern isn't missing a request the vanilla launcher always
///     makes. These pin down that it hits upstream's host when enabled and is fully suppressible when not.
/// </summary>
[TestFixture]
public sealed class SanabiUpstreamMimicryTest
{
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public readonly List<Uri> Requests = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([]),
            });
        }
    }

    private static DataManager MakeConfig(bool mimic)
    {
        var cfg = new DataManager();
        cfg.InitializeCVars();
        cfg.SetCVar(SanabiCVars.MimicUpstreamRequests, mimic);
        return cfg;
    }

    [Test]
    public void TargetsUpstreamsLauncherDataHost()
    {
        // The whole point is to look vanilla: the request must go to upstream's host, not the fork's.
        Assert.That(SanabiUpstreamMimicry.UpstreamStartupRequests, Is.Not.Empty);
        Assert.That(
            SanabiUpstreamMimicry.UpstreamStartupRequests.Select(urls => urls.Urls[0]),
            Has.All.Contains("launcher-data.cdn.spacestation14.com"));
    }

    [Test]
    public async Task FiresTheVanillaRequestWhenEnabled()
    {
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        var mimicry = new SanabiUpstreamMimicry(http, MakeConfig(mimic: true));

        Assert.That(mimicry.Enabled, Is.True);
        await mimicry.FireStartupRequestsAsync();

        Assert.That(
            handler.Requests.Select(u => u.ToString()),
            Is.EqualTo(new[] { "https://launcher-data.cdn.spacestation14.com/info.json" }),
            "The fallback host is only for when the main one doesn't answer.");
    }

    /// <summary>
    ///     Negative control: with the CVar off, the background entry point must make no requests at all — proving the
    ///         opt-out genuinely suppresses the traffic rather than the test host simply having no network.
    /// </summary>
    [Test]
    public async Task MakesNoRequestWhenDisabled()
    {
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        var mimicry = new SanabiUpstreamMimicry(http, MakeConfig(mimic: false));

        Assert.That(mimicry.Enabled, Is.False);

        mimicry.FireStartupRequestsInBackground();
        // Give any (erroneously) spawned background task a chance to hit the handler before we assert emptiness.
        await Task.Delay(100);

        Assert.That(handler.Requests, Is.Empty);
    }
}
