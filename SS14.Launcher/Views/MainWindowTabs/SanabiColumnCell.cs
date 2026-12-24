using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace SS14.Launcher.Views.MainWindowTabs;

/// <summary>
///     A cell that is as wide as the widest one with the same <see cref="Column"/> in its <see cref="ServerList"/>
///         has ever been. Unlike with a shared size group, columns don't shrink while rows scroll out of view.
/// </summary>
public sealed class SanabiColumnCell : Border
{
    private SanabiColumnWidth? _width;

    public string Column { get; set; } = "";

    protected override Type StyleKeyOverride => typeof(Border);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        _width = this.FindAncestorOfType<ServerList>()?.EnsureColumnWidth(Column);
        _width?.Cells.Add(this);
        InvalidateMeasure();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);

        _width?.Cells.Remove(this);
        _width = null;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var size = base.MeasureOverride(availableSize);
        if (_width == null)
            return size;

        if (size.Width > _width.Widest)
        {
            _width.Widest = size.Width;
            foreach (var cell in _width.Cells)
            {
                if (cell != this)
                    cell.InvalidateMeasure();
            }
        }

        return size.WithWidth(_width.Widest);
    }
}

public sealed class SanabiColumnWidth
{
    public double Widest { get; set; }
    public HashSet<SanabiColumnCell> Cells { get; } = [];
}
