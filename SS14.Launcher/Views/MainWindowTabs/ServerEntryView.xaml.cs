using System;
using Avalonia;
using Avalonia.Controls;
using Microsoft.Toolkit.Mvvm.ComponentModel;

namespace SS14.Launcher.Views.MainWindowTabs;

public partial class ServerEntryView : UserControl
{
    private ObservableRecipient? _activeViewModel;
    private bool _isAttached;
    private bool _isInUse = true;

    /// <summary>
    ///     False while this waits to be reused for another server, see <see cref="SanabiServerRows"/>.
    /// </summary>
    public bool IsInUse
    {
        get => _isInUse;
        set
        {
            _isInUse = value;
            UpdateActiveViewModel();
        }
    }

    public ServerEntryView()
    {
        InitializeComponent();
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
        var shown = _isAttached && _isInUse ? DataContext as ObservableRecipient : null;
        if (ReferenceEquals(shown, _activeViewModel))
            return;

        if (_activeViewModel != null)
            _activeViewModel.IsActive = false;

        _activeViewModel = shown;

        if (shown != null)
            shown.IsActive = true;
    }
}
