using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.VisualTree;
using NUnit.Framework;
using SS14.Launcher.Tests;
using SS14.Launcher.Utility;
using SS14.Launcher.Views.MainWindowTabs;
using static SS14.Launcher.UiTests.SanabiUiTestApp;

namespace SS14.Launcher.UiTests;

[TestFixture]
public sealed class SanabiFontFallbackCacheTest
{
    [Test]
    public void AsksTheSystemOncePerCharacter()
    {
        var system = new FakeFontManager();
        var cache = new SanabiFontFallbackCache(system);

        for (var i = 0; i < 3; i++)
        {
            Assert.That(Match(cache, '★', FontWeight.Normal), Is.EqualTo("Normal"));
            Assert.That(Match(cache, '★', FontWeight.Bold), Is.EqualTo("Bold"), "Mixed up with another weight");
            Assert.That(Match(cache, FakeFontManager.Unknown, FontWeight.Normal), Is.Null);
        }

        Assert.That(system.Asked, Is.EqualTo(new[] { '★', '★', FakeFontManager.Unknown }));
    }

    [AvaloniaTest]
    public async Task ShowingTheListFindsNoFonts()
    {
        var names = new[] { "🚀 Station", "Станция ★", "星海空间站", "宇宙ステーション", "우주 정거장", "محطة الفضاء", "꧁ ☠ ꧂" };
        var handler = new SanabiRecordingHttpHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/api/servers", StringComparison.Ordinal)
                ? SanabiRecordingHttpHandler.Json("[" + string.Join(",", names.Select((name, i) =>
                    $$$"""{"address":"ss14://{{{i}}}.invalid","statusData":{"name":"{{{name}}}","players":1,"tags":[]}}""")) + "]")
                : Answer(request));

        // The list is there before its tab is opened, but nothing has drawn the names yet.
        var (window, viewModel) = Start(handler);
        await WaitFor(() => viewModel.ServersTab.SearchedServers.Count == names.Length);
        var lookups = SanabiFontFallbackCache.Instance!.SystemLookups;
        Assert.That(lookups, Is.Not.Zero, "Nothing was prepared, or our own font has all of these characters");

        await OpenServersTab(viewModel);
        window.UpdateLayout();
        var shown = window.GetVisualDescendants().OfType<ServerEntryView>()
            .SelectMany(row => row.GetVisualDescendants().OfType<TextBlock>()).Select(text => text.Text).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(names, Is.SubsetOf(shown));
            Assert.That(SanabiFontFallbackCache.Instance.SystemLookups, Is.EqualTo(lookups));
        });
        window.Close();
    }

    private static string? Match(SanabiFontFallbackCache cache, char character, FontWeight weight)
        => cache.TryMatchCharacter(character, FontStyle.Normal, weight, FontStretch.Normal, culture: null, out var typeface)
            ? typeface.FontFamily.Name
            : null;

    private sealed class FakeFontManager : IFontManagerImpl
    {
        public const char Unknown = '\uE000';

        public List<char> Asked { get; } = [];

        public bool TryMatchCharacter(int codepoint, FontStyle fontStyle, FontWeight fontWeight, FontStretch fontStretch,
            CultureInfo? culture, out Typeface typeface)
        {
            Asked.Add((char)codepoint);
            typeface = new Typeface(fontWeight.ToString());
            return codepoint != Unknown;
        }

        public string GetDefaultFontFamilyName() => throw new NotSupportedException();

        public string[] GetInstalledFontFamilyNames(bool checkForUpdates = false) => throw new NotSupportedException();

        public bool TryCreateGlyphTypeface(string familyName, FontStyle style, FontWeight weight, FontStretch stretch,
            [NotNullWhen(true)] out IGlyphTypeface? glyphTypeface) => throw new NotSupportedException();

        public bool TryCreateGlyphTypeface(Stream stream, FontSimulations fontSimulations,
            [NotNullWhen(true)] out IGlyphTypeface? glyphTypeface) => throw new NotSupportedException();
    }
}
