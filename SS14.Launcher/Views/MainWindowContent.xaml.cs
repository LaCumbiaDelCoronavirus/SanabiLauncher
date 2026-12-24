using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using System;
using System.IO;
using System.Threading.Tasks;
using Serilog;

namespace SS14.Launcher.Views;

public sealed partial class MainWindowContent : UserControl
{
    private static readonly string ScreensPath = Path.Combine(LauncherPaths.SanabiDirPath, "screens");

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(45) };
    private string[]? _files;
    private int _currentIndex;
    private bool _attached;
    private bool _loading;

    // The previous one is still fading out while the current one is shown.
    private Bitmap? _current;
    private Bitmap? _previous;

    public MainWindowContent()
    {
        InitializeComponent();

        _timer.Tick += (_, _) => ShowNextImage();
        ImageTransitionGrid.PropertyChanged += (_, args) =>
        {
            if (args.Property == IsVisibleProperty && _current == null)
                ShowNextImage();
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        _attached = true;
        ShowNextImage();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);

        _attached = false;
        _timer.Stop();
        ImageTransition.PageTransition = null;
        ImageTransition.Content = null;
        _current = _previous = null; // Not disposed, the renderer may still be drawing them.
    }

    /// <summary>
    ///     Only keeps the images on screen in memory, and never holds up the UI by decoding one.
    /// </summary>
    private async void ShowNextImage()
    {
        if (!_attached || _loading || !ImageTransitionGrid.IsVisible)
            return;

        _loading = true;
        try
        {
            var screenSize = TopLevel.GetTopLevel(this)?.Screens?.Primary?.Bounds.Size ?? new PixelSize(1920, 1080);
            var bitmap = await Task.Run(() => LoadNextImage(screenSize));
            if (bitmap == null)
                return;

            if (!_attached)
            {
                bitmap.Dispose();
                return;
            }

            _previous?.Dispose();
            _previous = _current;
            _current = bitmap;

            // Don't fade in the first one.
            if (_previous != null)
                ImageTransition.PageTransition ??= new CrossFade(TimeSpan.FromSeconds(5));

            ImageTransition.Content = new Image { Source = bitmap, Stretch = Stretch.UniformToFill };

            if (_files!.Length > 1)
                _timer.Start();
        }
        catch (Exception e)
        {
            // Async void, an exception here would take down the whole launcher.
            Log.Error(e, "Failed to show a background image");
        }
        finally
        {
            _loading = false;
        }
    }

    /// <returns>Null if there is no image that can be read.</returns>
    private Bitmap? LoadNextImage(PixelSize screenSize)
    {
        if (_files == null)
        {
            _files = Directory.Exists(ScreensPath) ? Directory.GetFiles(ScreensPath, "*") : [];
            _currentIndex = Random.Shared.Next(Math.Max(1, _files.Length));
        }

        for (var tries = 0; tries < _files.Length; tries++)
        {
            var file = _files[_currentIndex];
            _currentIndex = (_currentIndex + 1) % _files.Length;

            try
            {
                using var stream = File.OpenRead(file);
                return ShrinkToCover(new Bitmap(stream), screenSize);
            }
            catch (Exception e)
            {
                Log.Warning(e, "Skipping background image {File}", file);
            }
        }

        return null;
    }

    /// <summary>
    ///     Shrinks an image that has more pixels than the screen can show.
    /// </summary>
    internal static Bitmap ShrinkToCover(Bitmap bitmap, PixelSize screenSize)
    {
        var size = bitmap.PixelSize;
        var scale = Math.Max((double)screenSize.Width / size.Width, (double)screenSize.Height / size.Height);
        if (scale >= 1)
            return bitmap;

        using (bitmap)
        {
            return bitmap.CreateScaledBitmap(
                new PixelSize((int)Math.Ceiling(size.Width * scale), (int)Math.Ceiling(size.Height * scale)),
                BitmapInterpolationMode.HighQuality);
        }
    }
}
