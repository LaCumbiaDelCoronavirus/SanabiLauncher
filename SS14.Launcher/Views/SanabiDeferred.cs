using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Metadata;

namespace SS14.Launcher.Views;

/// <summary>
///     Builds its content the first time it is shown, for parts of the UI that usually never are.
///         Hiding it again keeps the content.
/// </summary>
public sealed class SanabiDeferred : Decorator
{
    public static readonly StyledProperty<bool> ShowProperty =
        AvaloniaProperty.Register<SanabiDeferred, bool>(nameof(Show));

    public SanabiDeferred()
    {
        IsVisible = false;
    }

    /// <summary>
    ///     Use this rather than <see cref="Visual.IsVisible"/>.
    /// </summary>
    public bool Show
    {
        get => GetValue(ShowProperty);
        set => SetValue(ShowProperty, value);
    }

    [Content]
    public IDataTemplate? Template { get; set; }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property != ShowProperty)
            return;

        if (Show)
            Child ??= Template?.Build(null);

        IsVisible = Show;
    }
}
