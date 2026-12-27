using Safelight.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Safelight.Views;

/// <summary>Rows of tiles with full-width date headers. All positions are computed up front,
/// so the scroll bar is exact and any point of a huge gallery opens at once.</summary>
public sealed partial class MediaLayout : VirtualizingLayout
{
    public const double Gap = 4, HeaderHeight = 48, LineHeight = 36;
    struct Row { public double Y, H; public int First, Count; }

    IReadOnlyList<object> _items = [];
    readonly List<Row> _rows = [];
    double[] _x = [], _w = [];
    int[] _rowOf = [];
    double _width = -1, _height;
    /// <summary>The elements in use by their numbers. The list has to be asked only for new ones: for each question it goes through all elements,
    /// and with small tiles in a large window that took longer than everything else together.</summary>
    readonly Dictionary<int, UIElement> _shown = [];

    public double Tile { get; private set; } = 168;
    public double Caption { get; private set; }
    public bool Mosaic { get; private set; }
    /// <summary>One item in a row, as in the details view of Explorer.</summary>
    public bool Lines { get; private set; }

    public void Set(IReadOnlyList<object> items, double tile, double caption, bool mosaic, bool lines)
    {
        _items = items; Tile = tile; Caption = caption; Mosaic = mosaic; Lines = lines;
        if (_width > 0) Build(_width);
        InvalidateMeasure();
    }

    void Build(double width)
    {
        _width = width;
        _rows.Clear();
        var n = _items.Count;
        if (_x.Length < n) { _x = new double[n]; _w = new double[n]; _rowOf = new int[n]; }
        double y = 0;
        var cols = Math.Max(1, (int)((width + Gap) / (Tile + Gap)));
        var cell = Math.Max(16, (width - (cols - 1) * Gap) / cols);
        for (var i = 0; i < n;)
        {
            if (_items[i] is DateHeader)
            {
                _x[i] = 0; _w[i] = width; _rowOf[i] = _rows.Count;
                _rows.Add(new Row { Y = y, H = HeaderHeight, First = i, Count = 1 });
                y += HeaderHeight; i++;
                continue;
            }
            if (Lines)
            {
                _x[i] = 0; _w[i] = width; _rowOf[i] = _rows.Count;
                _rows.Add(new Row { Y = y, H = LineHeight, First = i, Count = 1 });
                y += LineHeight; i++;
                continue;
            }
            int first = i; double h;
            if (!Mosaic)
            {
                for (var c = 0; c < cols && i < n && _items[i] is MediaItem; c++, i++) { _x[i] = c * (cell + Gap); _w[i] = cell; }
                h = cell + Caption;
            }
            else
            {
                double sum = 0; h = Tile;
                while (i < n && _items[i] is MediaItem m)
                {
                    sum += m.Aspect; i++;
                    if (sum * Tile + (i - first - 1) * Gap >= width) { h = (width - (i - first - 1) * Gap) / sum; break; }
                }
                double x = 0;
                for (var k = first; k < i; k++) { _x[k] = x; _w[k] = ((MediaItem)_items[k]).Aspect * h; x += _w[k] + Gap; }
                h += Caption;
            }
            for (var k = first; k < i; k++) _rowOf[k] = _rows.Count;
            _rows.Add(new Row { Y = y, H = h, First = first, Count = i - first });
            y += h + Gap;
        }
        _height = y;
    }

    /// <summary>The base class keeps the old elements when the list is replaced, so give them back here.</summary>
    protected override void OnItemsChangedCore(VirtualizingLayoutContext c, object source, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        Free(c, 0, -1);
        base.OnItemsChangedCore(c, source, e);
    }

    /// <summary>Gives back all elements outside of a range.</summary>
    void Free(VirtualizingLayoutContext c, int from, int to)
    {
        foreach (var (i, e) in _shown)
        {
            if (i >= from && i <= to) continue;
            _shown.Remove(i);
            try { c.RecycleElement(e); } catch (ArgumentException) { }
        }
    }

    int RowAt(double y)
    {
        int lo = 0, hi = _rows.Count - 1;
        while (lo < hi) { var m = (lo + hi + 1) / 2; if (_rows[m].Y <= y) lo = m; else hi = m - 1; }
        return Math.Max(0, lo);
    }

    protected override Size MeasureOverride(VirtualizingLayoutContext c, Size available)
    {
        var width = double.IsFinite(available.Width) ? available.Width : 800;
        if (width != _width) Build(width);
        if (_rows.Count == 0 || c.ItemCount != _items.Count) { Free(c, 0, -1); return new Size(width, _height); }
        var rr = c.RealizationRect;
        int r0 = RowAt(rr.Y), r1 = RowAt(rr.Y + rr.Height);
        int from = _rows[r0].First, to = _rows[r1].First + _rows[r1].Count - 1;
        Free(c, from, to);
        for (var i = from; i <= to; i++)
        {
            if (!_shown.TryGetValue(i, out var e)) _shown[i] = e = c.GetOrCreateElementAt(i, ElementRealizationOptions.SuppressAutoRecycle);
            e.Measure(new Size(_w[i], _rows[_rowOf[i]].H));
        }
        return new Size(width, _height);
    }

    protected override Size ArrangeOverride(VirtualizingLayoutContext c, Size final)
    {
        foreach (var (i, e) in _shown) e.Arrange(RectOf(i));
        return final;
    }

    public Rect RectOf(int i) => i < 0 || i >= _items.Count || _rows.Count == 0 ? default : new(_x[i], _rows[_rowOf[i]].Y, _w[i], _rows[_rowOf[i]].H);

    /// <summary>The item reached from another one with an arrow key.</summary>
    public int Move(int i, int dx, int dy)
    {
        if (_items.Count == 0 || _rows.Count == 0) return -1;
        if (i < 0) return Next(-1, 1);
        if (dx != 0) return Next(i, dx) is var k and >= 0 ? k : i;
        var mid = _x[i] + _w[i] / 2;
        for (int r = _rowOf[i] + Math.Sign(dy), left = Math.Abs(dy); r >= 0 && r < _rows.Count; r += Math.Sign(dy))
        {
            var row = _rows[r];
            if (_items[row.First] is DateHeader) continue;
            var best = Enumerable.Range(row.First, row.Count).MinBy(k => Math.Abs(_x[k] + _w[k] / 2 - mid));
            i = best;
            if (--left == 0) break;
        }
        return i;
    }

    int Next(int i, int d)
    {
        for (i += d; i >= 0 && i < _items.Count; i += d) if (_items[i] is MediaItem) return i;
        return -1;
    }

    public int IndexAt(double y) => _rows.Count == 0 ? -1 : _rows[RowAt(y)].First;
    public double OffsetOf(int i) => _rows.Count == 0 ? 0 : _rows[_rowOf[i]].Y;
}
