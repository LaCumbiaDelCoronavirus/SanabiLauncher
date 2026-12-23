using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.LogicalTree;
using Microsoft.Toolkit.Mvvm.ComponentModel;

namespace SS14.Launcher.Views.MainWindowTabs;

public partial class ServerEntryView : UserControl
{
    private ObservableRecipient? _activeViewModel;
    private bool _isAttached;

    public ServerEntryView()
    {
        InitializeComponent();

        Links.LayoutUpdated += ApplyStyle;
    }

    // Sets the style for the link buttons correctly so that they look correct
    private void ApplyStyle(object? _1, EventArgs _2)
    {
        for (var i = 0; i < Links.ItemCount; i++)
        {
            if (Links.ContainerFromIndex(i) is not ContentPresenter { Child: ServerInfoLinkControl control } presenter)
                continue;

            presenter.ApplyTemplate();

            if (Links.ItemCount == 1)
                return;

            var style = i switch
            {
                0 => "OpenRight",
                _ when i == Links.ItemCount - 1 => "OpenLeft",
                _ => "OpenBoth",
            };

            control.GetLogicalChildren().OfType<Button>().FirstOrDefault()?.Classes.Add(style);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        _isAttached = true;
        UpdateActiveViewModel();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);

        _isAttached = false;
        UpdateActiveViewModel();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        UpdateActiveViewModel();
    }

    /// <summary>
    ///     Only the view model on screen is active. The one activated is remembered, as the data context may already
    ///         be another by the time it has to be deactivated.
    /// </summary>
    private void UpdateActiveViewModel()
    {
        var shown = _isAttached ? DataContext as ObservableRecipient : null;
        if (ReferenceEquals(shown, _activeViewModel))
            return;

        if (_activeViewModel != null)
            _activeViewModel.IsActive = false;

        _activeViewModel = shown;

        if (shown != null)
            shown.IsActive = true;
    }
}
