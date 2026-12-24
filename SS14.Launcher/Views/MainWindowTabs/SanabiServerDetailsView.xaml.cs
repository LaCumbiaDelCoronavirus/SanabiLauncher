using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.LogicalTree;

namespace SS14.Launcher.Views.MainWindowTabs;

/// <summary>
///     The part of a <see cref="ServerEntryView"/> that is only there once it has been expanded.
/// </summary>
public partial class SanabiServerDetailsView : UserControl
{
    private static readonly string[] LinkStyles = ["OpenRight", "OpenLeft", "OpenBoth"];

    private bool _linksChanged = true;

    public SanabiServerDetailsView()
    {
        InitializeComponent();

        Links.PropertyChanged += OnLinksPropertyChanged;
        // The buttons only exist after layout.
        Links.LayoutUpdated += OnLinksLayoutUpdated;
    }

    private void OnLinksPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == ItemsControl.ItemsSourceProperty || e.Property == ItemsControl.ItemCountProperty)
            _linksChanged = true;
    }

    private void OnLinksLayoutUpdated(object? sender, EventArgs e)
    {
        if (_linksChanged)
            _linksChanged = !TryStyleLinks();
    }

    /// <summary>
    ///     Makes the link buttons look like one connected row.
    /// </summary>
    /// <returns>False if not all of the buttons exist yet.</returns>
    private bool TryStyleLinks()
    {
        for (var i = 0; i < Links.ItemCount; i++)
        {
            if (Links.ContainerFromIndex(i) is not ContentPresenter presenter)
                return false;

            presenter.ApplyTemplate();

            if (presenter.Child is not ServerInfoLinkControl control ||
                control.GetLogicalChildren().OfType<Button>().FirstOrDefault() is not { } button)
                return false;

            var style = i switch
            {
                _ when Links.ItemCount == 1 => null,
                0 => "OpenRight",
                _ when i == Links.ItemCount - 1 => "OpenLeft",
                _ => "OpenBoth",
            };

            foreach (var linkStyle in LinkStyles)
                button.Classes.Set(linkStyle, linkStyle == style);
        }

        return true;
    }
}
