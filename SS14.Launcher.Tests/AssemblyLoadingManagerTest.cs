#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using Sanabi.Framework.Game.Managers;

namespace SS14.Launcher.Tests;

[TestFixture]
public sealed class AssemblyLoadingManagerTest
{
    private static readonly BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;

    [Test]
    public void LoadedModulesOverlay_AddsModsReturnsFreshArraysAndResolvesNames()
    {
        var modAssembly = typeof(AssemblyLoadingManagerTest).Assembly;
        AssemblyLoadingManager.RegisterLoadedModAssembly(modAssembly);

        try
        {
            var loadedModulesPostfix = typeof(AssemblyLoadingManager).GetMethod("LoadedModulesPostfix", PrivateStatic)!;

            object[] firstArgs = [Array.Empty<Assembly>()];
            loadedModulesPostfix.Invoke(null, firstArgs);
            var first = (Assembly[])firstArgs[0]!;

            object[] secondArgs = [Array.Empty<Assembly>()];
            loadedModulesPostfix.Invoke(null, secondArgs);
            var second = (Assembly[])secondArgs[0]!;

            Assert.Multiple(() =>
            {
                Assert.That(first, Does.Contain(modAssembly));
                Assert.That(second, Does.Contain(modAssembly));
                Assert.That(first, Is.Not.SameAs(second), "callers must get fresh arrays, not shared state");
            });

            var getAssemblyPrefix = typeof(AssemblyLoadingManager).GetMethod("GetAssemblyPrefix", PrivateStatic)!;
            object?[] prefixArgs = [null, modAssembly.GetName().Name];
            var runOriginal = (bool)getAssemblyPrefix.Invoke(null, prefixArgs)!;

            Assert.Multiple(() =>
            {
                Assert.That(runOriginal, Is.False);
                Assert.That(prefixArgs[0], Is.SameAs(modAssembly));
            });
        }
        finally
        {
            RemoveRegisteredMod(modAssembly);
        }
    }

    private static void RemoveRegisteredMod(Assembly assembly)
    {
        var listField = typeof(AssemblyLoadingManager).GetField("_loadedModAssemblies", PrivateStatic)!;
        var lockField = typeof(AssemblyLoadingManager).GetField("_loadedModAssembliesLock", PrivateStatic)!;
        var list = (List<Assembly>)listField.GetValue(null)!;
        var lockObject = lockField.GetValue(null)!;
        lock (lockObject)
            list.RemoveAll(item => item == assembly);

        AssemblyHidingManager.UnexemptAssemblyFromHiding(assembly);
    }
}
