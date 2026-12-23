#nullable enable
using System.Globalization;
using NUnit.Framework;
using SS14.Launcher.Localization;
using SS14.Launcher.Models.Data;
using SS14.Launcher.ViewModels.MainWindowTabs;

namespace SS14.Launcher.Tests;

[TestFixture]
public sealed class SanabiUiFeedbackTest
{
    [Test]
    public void AnAddressThatIsAlreadyAFavoriteIsRefused()
    {
        var cfg = new DataManager(); // Never loaded, so nothing is read from or written to disk.
        const string address = "ss14://favorite.example";

        Assert.Multiple(() =>
        {
            Assert.That(HomePageViewModel.TryAddFavorite(cfg, "First", address), Is.True);
            Assert.That(HomePageViewModel.TryAddFavorite(cfg, "Second", address), Is.False);
        });
        Assert.That(cfg.FavoriteServers.Lookup(address).Value.Name, Is.EqualTo("First"));
    }

    [TestCase(null, "de")]
    [TestCase("", "de")]
    [TestCase("ru", "ru")]
    [TestCase("not a language!", "de")]
    public void StartupUsesTheSavedLanguageIfItIsValid(string? savedLanguage, string expected)
    {
        var culture = LocalizationManager.GetStartupCulture(savedLanguage, new CultureInfo("de"));

        Assert.That(culture.Name, Is.EqualTo(expected));
    }
}
