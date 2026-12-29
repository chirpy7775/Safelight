using Safelight.Core;
using Windows.Foundation;

namespace Safelight.Views;

/// <summary>Where the tiles are: rows of them with full-width date headers. All positions are computed up front,
/// so the scroll bar is exact and any point of a huge gallery opens at once.</summary>
public sealed class MediaLayout
{
    public const double Gap = 4, HeaderHeight = 48, LineHeight = 36;

    struct Row
    {
        public double Y, H, Caption; public int First, Count;
    }

    IReadOnlyList<object> _items = [];
    readonly List<Row> _rows = [];
    double[] _x = [], _w = [];
    int[] _rowOf = [];
    double _width;

    public double Height { get; private set; }

    public double Width
    {
        get => _width; set
        {
            if (value != _width)
                Build(value);
        }
    }

    public double Tile { get; private set; } = 168;
    /// <summary>The height of the names below the tiles, and of those in a row with a folder: they are larger.</summary>
    public (double Files, double Folders) Caption { get; private set; }
    public bool Mosaic { get; private set; }
    /// <summary>One item in a row, as in the details view of Explorer.</summary>
    public bool Lines { get; private set; }

    public void Set(IReadOnlyList<object> items, double tile, (double Files, double Folders) caption, bool mosaic, bool lines)
    {
        _items = items;
        Tile = tile;
        Caption = caption;
        Mosaic = mosaic;
        Lines = lines;
        Build(_width);
    }

    void Build(double width)
    {
        _width = width;
        _rows.Clear();
        Height = 0;
        if (width <= 0)
            return;
        var n = _items.Count;
        if (_x.Length < n)
        {
            _x = new double[n];
            _w = new double[n];
            _rowOf = new int[n];
        }
        double y = 0;
        var cols = Math.Max(1, (int)((width + Gap) / (Tile + Gap)));
        var cell = Math.Max(16, (width - (cols - 1) * Gap) / cols);
        for (var i = 0; i < n;)
        {
            if (_items[i] is DateHeader)
            {
                _x[i] = 0;
                _w[i] = width;
                _rowOf[i] = _rows.Count;
                _rows.Add(new Row { Y = y, H = HeaderHeight, First = i, Count = 1 });
                y += HeaderHeight;
                i++;
                continue;
            }
            if (Lines)
            {
                _x[i] = 0;
                _w[i] = width;
                _rowOf[i] = _rows.Count;
                _rows.Add(new Row { Y = y, H = LineHeight, First = i, Count = 1 });
                y += LineHeight;
                i++;
                continue;
            }
            int first = i;
            double h;
            if (!Mosaic)
            {
                for (var c = 0; c < cols && i < n && _items[i] is MediaItem; c++, i++)
                {
                    _x[i] = c * (cell + Gap);
                    _w[i] = cell;
                }
                h = cell;
            }
            else
            {
                double sum = 0;
                h = Tile;
                while (i < n && _items[i] is MediaItem m)
                {
                    sum += m.Aspect;
                    i++;
                    if (sum * Tile + (i - first - 1) * Gap >= width)
                    {
                        h = (width - (i - first - 1) * Gap) / sum;
                        break;
                    }
                }
                double x = 0;
                for (var k = first; k < i; k++)
                {
                    _x[k] = x;
                    _w[k] = ((MediaItem)_items[k]).Aspect * h;
                    x += _w[k] + Gap;
                }
            }
            // The folders come first in a list, so the first one tells
            var caption = _items[first] is MediaItem { IsFolder: true } ? Caption.Folders : Caption.Files;
            h += caption;
            for (var k = first; k < i; k++)
                _rowOf[k] = _rows.Count;
            _rows.Add(new Row { Y = y, H = h, Caption = caption, First = first, Count = i - first });
            y += h + Gap;
        }
        Height = y;
    }

    int RowAt(double y)
    {
        int lo = 0, hi = _rows.Count - 1;
        while (lo < hi)
        {
            var m = (lo + hi + 1) / 2;
            if (_rows[m].Y <= y)
                lo = m;
            else
                hi = m - 1;
        }
        return Math.Max(0, lo);
    }

    /// <summary>What is between two heights. Nothing: the last one is before the first one.</summary>
    public (int First, int Last) Range(double top, double bottom)
    {
        if (_rows.Count == 0)
            return (0, -1);
        var last = _rows[RowAt(bottom)];
        return (_rows[RowAt(top)].First, last.First + last.Count - 1);
    }

    public Rect RectOf(int i) => i < 0 || i >= _items.Count || _rows.Count == 0 ? default : new(_x[i], _rows[_rowOf[i]].Y, _w[i], _rows[_rowOf[i]].H);

    /// <summary>How much of the height of a tile its name takes.</summary>
    public double CaptionOf(int i) => _rows[_rowOf[i]].Caption;

    /// <summary>The item reached from another one with an arrow key.</summary>
    public int Move(int i, int dx, int dy)
    {
        if (_items.Count == 0 || _rows.Count == 0)
            return -1;
        if (i < 0)
            return Next(-1, 1);
        if (dx != 0)
            return Next(i, dx) is var k and >= 0 ? k : i;
        var mid = _x[i] + _w[i] / 2;
        for (int r = _rowOf[i] + Math.Sign(dy), left = Math.Abs(dy); r >= 0 && r < _rows.Count; r += Math.Sign(dy))
        {
            var row = _rows[r];
            if (_items[row.First] is DateHeader)
                continue;
            var best = Enumerable.Range(row.First, row.Count).MinBy(k => Math.Abs(_x[k] + _w[k] / 2 - mid));
            i = best;
            if (--left == 0)
                break;
        }
        return i;
    }

    int Next(int i, int d)
    {
        for (i += d; i >= 0 && i < _items.Count; i += d)
            if (_items[i] is MediaItem)
                return i;
        return -1;
    }

    public int IndexAt(double y) => _rows.Count == 0 ? -1 : _rows[RowAt(y)].First;
    public double OffsetOf(int i) => _rows.Count == 0 || i < 0 || i >= _items.Count ? 0 : _rows[_rowOf[i]].Y;
}
