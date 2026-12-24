using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using NUnit.Framework;
using SS14.Launcher.Tests;
using SS14.Launcher.Views;
using static SS14.Launcher.UiTests.SanabiUiTestApp;

namespace SS14.Launcher.UiTests;

[TestFixture]
public sealed class SanabiBackgroundImageTest
{
    private static string Screens => Path.Combine(LauncherPaths.SanabiDirPath, "screens");

    [TearDown]
    public void TearDown() => Directory.Delete(Screens, recursive: true);

    [AvaloniaTest]
    public async Task AFileThatIsNoImageIsSkippedAndAHugeOneIsShrunk()
    {
        Directory.CreateDirectory(Screens);
        await File.WriteAllTextAsync(Path.Combine(Screens, "notes.txt"), "no image");
        using (var huge = new RenderTargetBitmap(new PixelSize(6000, 4000)))
            huge.Save(Path.Combine(Screens, "huge.png"));

        var (window, _) = Start(new SanabiRecordingHttpHandler(request => Answer(request)),
            fancyBackground: false); // It replaces the images.
        var transition = window.GetVisualDescendants().OfType<MainWindowContent>().Single()
            .FindControl<TransitioningContentControl>("ImageTransition")!;
        await WaitFor(() => transition.Content is Image);

        var screen = window.Screens.Primary!.Bounds.Size;
        var shown = ((Bitmap)((Image)transition.Content!).Source!).PixelSize;
        window.Close();
        Assert.Multiple(() =>
        {
            Assert.That(shown.Width, Is.GreaterThanOrEqualTo(screen.Width).And.LessThan(6000));
            Assert.That(shown.Height, Is.GreaterThanOrEqualTo(screen.Height));
            Assert.That(transition.Content, Is.Null, "Kept in memory after closing");
        });
    }
}
