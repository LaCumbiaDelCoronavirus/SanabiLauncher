using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Threading;
using SS14.Launcher.Models;
using SS14.Launcher.ViewModels.MainWindowTabs;

namespace SS14.Launcher.Views.MainWindowTabs;

/// <summary>
///     Uses each <see cref="ServerEntryView"/> directly as the item container, so that it is reused for another server
///         when it scrolls out of view. The usual container only survives itself, and builds a new view every time.
/// </summary>
public sealed class SanabiServerRows : ItemsControl
{
    /// <summary>
    ///     How many views are built at once if <see cref="IsVirtualized"/>, so that the window keeps responding. A slow computer needs several milliseconds for each.
    /// </summary>
    internal const int RowsPerStep = 5;

    public static readonly StyledProperty<IReadOnlyCollection<ServerEntryViewModel>?> ServersProperty =
        AvaloniaProperty.Register<SanabiServerRows, IReadOnlyCollection<ServerEntryViewModel>?>(nameof(Servers));

    public static readonly StyledProperty<bool> IsVirtualizedProperty =
        AvaloniaProperty.Register<SanabiServerRows, bool>(nameof(IsVirtualized));

    private static readonly FuncTemplate<Panel?> VirtualizingPanel = new(() => new VirtualizingStackPanel());

    /// <summary>
    ///     To be set instead of <see cref="ItemsControl.ItemsSource"/>.
    /// </summary>
    public IReadOnlyCollection<ServerEntryViewModel>? Servers
    {
        get => GetValue(ServersProperty);
        set => SetValue(ServersProperty, value);
    }

    /// <inheritdoc cref="ServerList.IsVirtualized"/>
    public bool IsVirtualized
    {
        get => GetValue(IsVirtualizedProperty);
        set => SetValue(IsVirtualizedProperty, value);
    }

    /// <summary>
    ///     The first of <see cref="Servers"/>, and all of them once the screen is full. Only used if <see cref="IsVirtualized"/>.
    /// </summary>
    private readonly SanabiResetCollection<ServerEntryViewModel> _shown = new();

    private INotifyCollectionChanged? _watched;
    private int _builtRows;
    private bool _isAttached;
    private bool _isStepPending;

    protected override Type StyleKeyOverride => typeof(ItemsControl);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == IsVirtualizedProperty)
        {
            if (IsVirtualized)
                ItemsPanel = VirtualizingPanel;
            else
                ClearValue(ItemsPanelProperty);
        }

        if (change.Property == ServersProperty || change.Property == IsVirtualizedProperty)
            UpdateSource();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        _isAttached = true;
        UpdateSource();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);

        // The servers outlive this view, so they mustn't keep it alive.
        _isAttached = false;
        UpdateSource();
    }

    private void UpdateSource()
    {
        if (_watched != null)
            _watched.CollectionChanged -= OnServersChanged;

        _watched = null;
        if (!IsVirtualized)
        {
            ItemsSource = Servers;
            return;
        }

        if (!_isAttached)
            return;

        ItemsSource = _shown;
        _watched = Servers as INotifyCollectionChanged;
        if (_watched != null)
            _watched.CollectionChanged += OnServersChanged;

        ShowServers();
    }

    private void OnServersChanged(object? sender, NotifyCollectionChangedEventArgs e) => ShowServers();

    private void ShowServers()
    {
        // Existing rows are quick to reuse. Showing fewer would also make the list jump when it is refreshed.
        var servers = Servers ?? [];
        _shown.ReplaceAll(IsScreenFull() ? servers : servers.Take(Math.Max(_builtRows, RowsPerStep)));
        ScheduleStep();
    }

    private void ScheduleStep()
    {
        if (_isStepPending || _shown.Count == (Servers?.Count ?? 0))
            return;

        // After any input.
        _isStepPending = true;
        Dispatcher.UIThread.Post(ShowMore, DispatcherPriority.Background);
    }

    private void ShowMore()
    {
        _isStepPending = false;
        if (!_isAttached || !IsVirtualized || Servers == null)
            return;

        // Builds the rows added in the last step, if a frame hasn't yet.
        UpdateLayout();
        var rest = Servers.Skip(_shown.Count);
        _shown.AddRange(IsScreenFull() ? rest : rest.Take(RowsPerStep));
        ScheduleStep();
    }

    /// <returns>Whether there are servers that need no row as they are out of view.</returns>
    private bool IsScreenFull() => _shown.Count > _builtRows;

    protected override bool NeedsContainerOverride(object? item, int index, out object? recycleKey)
    {
        recycleKey = typeof(ServerEntryView);
        return true;
    }

    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey)
    {
        _builtRows++;
        return new ServerEntryView();
    }

    // Neither calls the base method: it would replace the content of the view by the item.
    protected override void PrepareContainerForItemOverride(Control container, object? item, int index)
    {
        container.DataContext = item;
        ((ServerEntryView)container).IsInUse = true;
    }

    // Keeps the server until the next one replaces it. Clearing it would update everything in the row twice.
    protected override void ClearContainerForItemOverride(Control container)
        => ((ServerEntryView)container).IsInUse = false;
}
