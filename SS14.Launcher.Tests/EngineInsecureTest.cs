using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using SS14.Launcher.Models;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.EngineManager;

namespace SS14.Launcher.Tests;

/// <summary>
///     Engines the build manifest marks insecure must never be handed out for a launch, installed or not.
/// </summary>
[TestFixture]
public sealed class EngineInsecureTest
{
    // Secure entries have no platforms, so getting past the insecure check ends in NoEngineForPlatformException
    // before anything is downloaded or written to disk.
    private const string Manifest = """
        {
            "1.0.0": { "insecure": true, "platforms": {} },
            "1.0.1": { "insecure": true, "redirect": "1.0.2", "platforms": {} },
            "1.0.2": { "insecure": false, "platforms": {} },
            "2.0.0": { "insecure": false, "redirect": "1.0.0", "platforms": {} }
        }
        """;

    [TestCase("1.0.0", TestName = "Insecure engine is rejected")]
    [TestCase("2.0.0", TestName = "Redirect to an insecure engine is rejected")]
    public void RejectsInsecureEngine(string version)
    {
        var engineManager = CreateEngineManager(CreateDataManager());

        Assert.ThrowsAsync<InsecureEngineException>(() => engineManager.DownloadEngineIfNecessary(version));
    }

    [Test]
    public void RejectsInsecureEngineThatIsAlreadyInstalled()
    {
        var dataManager = CreateDataManager();
        dataManager.AddEngineInstallation(new InstalledEngineVersion("1.0.0", "signature"));
        var engineManager = CreateEngineManager(dataManager);

        Assert.ThrowsAsync<InsecureEngineException>(() => engineManager.DownloadEngineIfNecessary("1.0.0"));
    }

    [TestCase("1.0.2", TestName = "Secure engine is accepted")]
    [TestCase("1.0.1", TestName = "Insecure engine redirecting to a patched one is accepted")]
    public void AcceptsSecureEngine(string version)
    {
        var engineManager = CreateEngineManager(CreateDataManager());

        Assert.ThrowsAsync<NoEngineForPlatformException>(() => engineManager.DownloadEngineIfNecessary(version));
    }

    [Test]
    public void ModuleRedirectIsFollowed()
    {
        var manifest = new EngineModuleManifest(new Dictionary<string, EngineModuleData>
        {
            ["Module"] = new(new Dictionary<string, EngineModuleVersionData>
            {
                ["1.0.0"] = new([], Insecure: true, Redirect: "1.0.1"),
                ["1.0.1"] = new([]),
            }),
        });

        Assert.That(IEngineManager.ResolveEngineModuleVersion(manifest, "Module", "1.0.0"), Is.EqualTo("1.0.1"));
    }

    // Not Load(), that would open the user's real config database.
    private static DataManager CreateDataManager()
    {
        var dataManager = new DataManager();
        dataManager.InitializeCVars();
        return dataManager;
    }

    private static EngineManagerDynamic CreateEngineManager(DataManager dataManager)
    {
        return new EngineManagerDynamic(dataManager, new HttpClient(new ManifestHandler()));
    }

    private sealed class ManifestHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Manifest, Encoding.UTF8, "application/json"),
            });
        }
    }
}
