using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;

namespace SS14.Launcher.Models;

/// <summary>
///     A collection whose whole content can be replaced with a single <see cref="NotifyCollectionChangedAction.Reset"/>,
///         instead of one notification per item.
/// </summary>
public sealed class SanabiResetCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        Items.Clear();

        foreach (var item in items)
        {
            Items.Add(item);
        }

        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    public void AddRange(IEnumerable<T> items)
    {
        var added = items.ToList();
        if (added.Count == 0)
            return;

        var index = Count;
        foreach (var item in added)
        {
            Items.Add(item);
        }

        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, added, index));
    }
}
