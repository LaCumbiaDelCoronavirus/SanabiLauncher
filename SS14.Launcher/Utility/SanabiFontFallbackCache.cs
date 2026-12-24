using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;
using Avalonia.Threading;
using Serilog;

namespace SS14.Launcher.Utility;

/// <summary>
///     Remembers which installed font has a character that ours don't, such as an emoji. Avalonia asks the system again
///         every time it lays a text out, which takes milliseconds per character and froze the server list.
/// </summary>
/// <remarks>
///     Replaces Avalonia's own font manager, which <see cref="IFontManagerImpl"/> officially isn't meant for: check this
///         when updating Avalonia. A font installed while the launcher is running is only used after a restart.
/// </remarks>
public sealed class SanabiFontFallbackCache : IFontManagerImpl
{
    /// <summary>
    ///     Null until <see cref="Install"/>, as in tests without a UI.
    /// </summary>
    public static SanabiFontFallbackCache? Instance { get; private set; }

    private readonly IFontManagerImpl _system;
    private readonly ConcurrentDictionary<Request, Typeface?> _matches = new();

    /// <summary>
    ///     How many characters the system was asked for.
    /// </summary>
    internal int SystemLookups => _matches.Count;

    internal SanabiFontFallbackCache(IFontManagerImpl system)
    {
        _system = system;
    }

    /// <summary>
    ///     To be called once the platform is set up, before any text is laid out.
    /// </summary>
    public static void Install()
    {
        Instance = new SanabiFontFallbackCache(AvaloniaLocator.Current.GetRequiredService<IFontManagerImpl>());
        AvaloniaLocator.CurrentMutable.Bind<IFontManagerImpl>().ToConstant(Instance);
    }

    /// <summary>
    ///     Finds the fonts for these texts on another thread, so that showing them doesn't have to. Call it on the UI thread.
    /// </summary>
    public async Task PrepareAsync(IEnumerable<string?> texts)
    {
        // ASCII never needs another font.
        var pending = texts.Where(text => text != null && text.Any(c => c > 127)).Distinct().ToList();
        if (pending.Count == 0)
            return;

        // Avalonia registers its services when they are first used, and that isn't thread-safe. So let the window open
        // first, and use everything needed below once on this thread.
        await Dispatcher.UIThread.InvokeAsync(() => LayOut(["A"]), DispatcherPriority.Background);

        // The culture decides between fonts, and flows into the task.
        await Task.Run(() => LayOut(pending));
    }

    private static void LayOut(IEnumerable<string?> texts)
    {
        try
        {
            var typeface = new Typeface(FontManager.Current.DefaultFontFamily);
            foreach (var text in texts)
                new TextLayout(text, typeface, fontSize: 12, foreground: null).Dispose();
        }
        catch (Exception e)
        {
            Log.Warning(e, "Failed to prepare fonts, showing the text will take longer");
        }
    }

    public bool TryMatchCharacter(int codepoint, FontStyle fontStyle, FontWeight fontWeight, FontStretch fontStretch,
        CultureInfo? culture, out Typeface typeface)
    {
        culture ??= CultureInfo.CurrentUICulture;
        var request = new Request(codepoint, fontStyle, fontWeight, fontStretch, culture.Name);
        if (!_matches.TryGetValue(request, out var match))
        {
            match = _system.TryMatchCharacter(codepoint, fontStyle, fontWeight, fontStretch, culture, out var found) ? found : null;
            _matches.TryAdd(request, match);
        }

        typeface = match.GetValueOrDefault();
        return match.HasValue;
    }

    public string GetDefaultFontFamilyName() => _system.GetDefaultFontFamilyName();

    public string[] GetInstalledFontFamilyNames(bool checkForUpdates = false)
        => _system.GetInstalledFontFamilyNames(checkForUpdates);

    public bool TryCreateGlyphTypeface(string familyName, FontStyle style, FontWeight weight, FontStretch stretch,
        [NotNullWhen(true)] out IGlyphTypeface? glyphTypeface)
        => _system.TryCreateGlyphTypeface(familyName, style, weight, stretch, out glyphTypeface);

    public bool TryCreateGlyphTypeface(Stream stream, FontSimulations fontSimulations,
        [NotNullWhen(true)] out IGlyphTypeface? glyphTypeface)
        => _system.TryCreateGlyphTypeface(stream, fontSimulations, out glyphTypeface);

    private readonly record struct Request(int Codepoint, FontStyle Style, FontWeight Weight, FontStretch Stretch, string Culture);
}
