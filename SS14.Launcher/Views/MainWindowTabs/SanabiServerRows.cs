using System;
using Avalonia.Controls;

namespace SS14.Launcher.Views.MainWindowTabs;

/// <summary>
///     Uses each <see cref="ServerEntryView"/> directly as the item container, so that it is reused for another server
///         when it scrolls out of view. The usual container only survives itself, and builds a new view every time.
/// </summary>
public sealed class SanabiServerRows : ItemsControl
{
    protected override Type StyleKeyOverride => typeof(ItemsControl);

    protected override bool NeedsContainerOverride(object? item, int index, out object? recycleKey)
    {
        recycleKey = typeof(ServerEntryView);
        return true;
    }

    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey)
        => new ServerEntryView();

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
