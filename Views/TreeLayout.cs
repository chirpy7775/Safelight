using System.Collections.Specialized;
using Safelight.Core;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace Safelight.Views;

/// <summary>Lines of two heights, folders and files. All places are computed at once, so the scroll bar is exact.</summary>
sealed partial class TreeLayout : VirtualizingLayout
{
    const double Folder = 32;
    double[] _top = [0];
    int _count;
    /// <summary>The lines in use by their numbers. The list has to be asked only for new ones: for each question it goes through all of them.</summary>
    readonly Dictionary<int, UIElement> _shown = [];

    public double File { get; set; } = 36;

    public void Set(IReadOnlyList<object> rows)
    {
        _count = rows.Count;
        var top = new double[_count + 1];
        for (var i = 0; i < _count; i++)
            top[i + 1] = top[i] + (rows[i] is TreeFolder ? Folder : File);
        _top = top;
        InvalidateMeasure();
    }

    public double Top(int i) => _top[Math.Clamp(i, 0, _count)];

    public int IndexAt(double y)
    {
        if (_count == 0)
            return -1;
        var i = Array.BinarySearch(_top, y);
        return Math.Clamp(i < 0 ? ~i - 1 : i, 0, _count - 1);
    }

    /// <summary>The base class keeps the old elements when the list is replaced, so give them back here.</summary>
    protected override void OnItemsChangedCore(VirtualizingLayoutContext c, object source, NotifyCollectionChangedEventArgs e)
    {
        Free(c, 0, -1);
        base.OnItemsChangedCore(c, source, e);
    }

    /// <summary>Gives back all lines outside of a range.</summary>
    void Free(VirtualizingLayoutContext c, int from, int to)
    {
        foreach (var (i, e) in _shown)
        {
            if (i >= from && i <= to)
                continue;
            _shown.Remove(i);
            try
            {
                c.RecycleElement(e);
            }
            catch (ArgumentException) { }
        }
    }

    protected override Size MeasureOverride(VirtualizingLayoutContext c, Size available)
    {
        var width = double.IsFinite(available.Width) ? available.Width : 280;
        if (_count == 0 || c.ItemCount != _count)
        {
            Free(c, 0, -1);
            return new(width, _top[_count]);
        }
        var r = c.RealizationRect;
        int from = IndexAt(r.Y), to = IndexAt(r.Y + r.Height);
        Free(c, from, to);
        for (var i = from; i <= to; i++)
        {
            if (!_shown.TryGetValue(i, out var e))
                _shown[i] = e = c.GetOrCreateElementAt(i, ElementRealizationOptions.SuppressAutoRecycle);
            e.Measure(new(width, _top[i + 1] - _top[i]));
        }
        return new(width, _top[_count]);
    }

    protected override Size ArrangeOverride(VirtualizingLayoutContext c, Size final)
    {
        foreach (var (i, e) in _shown)
            if (i < _count)
                e.Arrange(new(0, _top[i], final.Width, _top[i + 1] - _top[i]));
        return final;
    }
}
