#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using SS14.Launcher.Models;
using SS14.Launcher.Models.Data;
using SS14.Launcher.Models.EngineManager;

namespace SS14.Launcher.Tests;

/// <summary>
///     Starts the real loader with an engine that isn't one, so it exits by itself, and reads its environment.
/// </summary>
[TestFixture]
[Platform("Linux")] // Needs /proc.
[NonParallelizable] // Uses settings.db and changes the environment.
public sealed class SanabiClientEnvironmentTest
{
    private const string EngineVersion = "1.0.0";

    [Test]
    public async Task InputMethodIsOffAsInVanilla()
    {
        LauncherPaths.CreateDirs();
        SqliteConnection.ClearAllPools();
        File.Delete(Path.Combine(LauncherPaths.DirUserData, "settings.db"));
        var cfg = new DataManager();
        cfg.Load();
        cfg.AddEngineInstallation(new InstalledEngineVersion(EngineVersion, "00"));

        var engines = (EngineManagerDynamic)RuntimeHelpers.GetUninitializedObject(typeof(EngineManagerDynamic));
        SetField(engines, "_cfg", cfg);
        var enginePath = engines.GetEnginePath(EngineVersion);
        Directory.CreateDirectory(Path.GetDirectoryName(enginePath)!);
        await File.WriteAllTextAsync(enginePath, "not an engine");

        var before = Environment.GetEnvironmentVariable("XMODIFIERS");
        try
        {
            Environment.SetEnvironmentVariable("XMODIFIERS", "@im=fcitx");
            var environment = await LaunchAndReadEnvironmentAsync(cfg, engines);
            Assert.That(environment.Where(line => line.StartsWith("XMODIFIERS=")), Is.EqualTo(new[] { "XMODIFIERS=@im=none" }));
        }
        finally
        {
            Environment.SetEnvironmentVariable("XMODIFIERS", before);
            File.Delete(enginePath);
            cfg.Close();
        }
    }

    private static async Task<string[]> LaunchAndReadEnvironmentAsync(DataManager cfg, IEngineManager engines)
    {
        var connector = (Connector)RuntimeHelpers.GetUninitializedObject(typeof(Connector));
        SetField(connector, "_cfg", cfg);
        SetField(connector, "_engineManager", engines);
        var sessionType = typeof(Connector).GetNestedType("ClientSession", BindingFlags.NonPublic)!;
        var launch = typeof(Connector).GetMethod("LaunchClient", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var info = new ContentLaunchInfo(0, [("Robust", EngineVersion)]);

        // The loader could already be gone when its environment is read.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            using var session = (IDisposable)Activator.CreateInstance(sessionType)!;
            using var process = await (Task<Process?>)launch.Invoke(connector,
                [info, Array.Empty<string>(), new System.Collections.Generic.List<(string, string)>(), null, session, false, null])!;
            var environment = ReadEnvironment(process!.Id);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            if (environment.Length > 0)
                return environment;
        }

        throw new AssertionException("The environment could not be read.");
    }

    private static string[] ReadEnvironment(int processId)
    {
        try
        {
            return File.ReadAllText($"/proc/{processId}/environ").Split('\0', StringSplitOptions.RemoveEmptyEntries);
        }
        catch (IOException)
        {
            return [];
        }
    }

    private static void SetField(object target, string name, object value)
        => target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(target, value);
}
