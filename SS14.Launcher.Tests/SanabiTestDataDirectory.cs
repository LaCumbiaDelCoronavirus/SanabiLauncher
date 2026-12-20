#nullable enable
using System;
using System.IO;
using System.Runtime.CompilerServices;
using NUnit.Framework;

namespace SS14.Launcher.Tests;

/// <summary>
///     Points <see cref="LauncherPaths"/> at a temporary directory, so that no test can touch the data of a launcher
///         installed on this machine.
/// </summary>
[SetUpFixture]
public sealed class SanabiTestDataDirectory
{
    public static string Path { get; private set; } = "";

    // LauncherPaths reads the variable once, so this must come before any test code.
    [ModuleInitializer]
    internal static void Initialize()
    {
        Path = Directory.CreateTempSubdirectory("sanabi-launcher-tests").FullName;
        Environment.SetEnvironmentVariable("SS14_LAUNCHER_APPDATA_NAME", Path);
    }

    [OneTimeTearDown]
    public void Delete() => Directory.Delete(Path, recursive: true);
}
