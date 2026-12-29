using Safelight.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using static Safelight.Core.Loc;

namespace Safelight.Views;

/// <summary>The files as tiles or lines, in the gallery, in the folders and in the sidebar. Its other parts: Tiles, Selection, Input.</summary>
public sealed partial class MediaGrid : UserControl
{
    readonly MediaLayout _layout = new();
    List<object> _items = [];
    readonly HashSet<string> _selected = new(StringComparer.OrdinalIgnoreCase);
    int _current = -1, _anchor = -1;
    double _tile = 168;

    public bool ShowNames { get; set; }
    public bool Mosaic { get; set; }
    public bool Dated { get; set; }

    /// <summary>In the sidebar of the viewer: a click only opens the file, and all keys belong to the viewer.</summary>
    public bool Slim
    {
        get => _slim;
        set
        {
            _slim = value;
            Scroll.Padding = value ? new(8, 0, 12, 8) : new(20, 0, 12, 24);
        }
    }

    bool _slim;

    /// <summary>Lines with the date, the type and the size instead of tiles.</summary>
    public bool Lines
    {
        get => _lines;
        set
        {
            if (value == _lines)
                return;
            var keep = Current is { } c && _live.ContainsKey(_current) ? c : TopItem();
            _lines = value;
            Heads.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            Rebuild();
            if (keep == null)
                return;
            // The new rows are measured first
            DispatcherQueue.TryEnqueue(() =>
            {
                Scroll.UpdateLayout();
                if (_items.IndexOf(keep) is var i and >= 0)
                    JumpTo(_layout.OffsetOf(i) - 60);
            });
        }
    }

    bool _lines;

    public event Action<MediaItem>? Opened;
    public event Action? SelectionChanged;
    public event Action<MediaItem?>? CurrentChanged;
    public event Action<double>? TileChanged;
    /// <summary>The right button in the sidebar.</summary>
    public event Action<MediaItem, FrameworkElement, Windows.Foundation.Point>? MenuAsked;
    /// <summary>Delete, copy, rename and the like, handled by the page.</summary>
    public event Action<string>? Action;
    public event Action<IReadOnlyList<string>, bool>? FilesDropped;
    /// <summary>A click on the title of a column.</summary>
    public event Action<SortBy>? SortAsked;

    readonly Wheel _wheel;
    readonly Clicks _clicks = new(three: false);
    readonly Dictionary<SortBy, (TextBlock text, FontIcon arrow)> _heading = [];
    SortBy _by = SortBy.Date;

    public MediaGrid()
    {
        InitializeComponent();
        _wheel = new(() => Top, () => Scroll.ScrollableHeight, JumpTo);
        BuildHeads();
        // A little later: the second click is still being worked on
        _clicks.Two += () =>
        {
            if (_clicks.Target is MediaItem m && !Keys.Ctrl && !Keys.Shift)
                DispatcherQueue.TryEnqueue(() => Opened?.Invoke(m));
        };
        Area.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width == _layout.Width)
                return;
            _layout.Width = e.NewSize.Width;
            Area.Height = _layout.Height;
            _version++;
            Fill();
            Ask();
        };
        Scroll.ViewChanged += (_, _) => Ask();
        Scroll.ScrollCompleted += (_, e) =>
        {
            if (e.CorrelationId == _jump)
            {
                _aim = null;
                Ask();
            }
        };
        Loaded += (_, _) => Ask();
        Root.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(OnWheel), true);
        Root.PreviewKeyDown += OnKey;
        AcceptFiles();
        // The tiles keep theirs
        Root.Tapped += (_, _) =>
        {
            if (!_slim)
            {
                FocusGrid();
                if (!Keys.Ctrl)
                    ClearSelection();
            }
        };
        Dates.DetailLabelRequested += (_, e) =>
        {
            WatchLabel();
            var i = _layout.IndexAt(e.ScrollOffset);
            if (i >= 0 && i < _items.Count)
                e.Content = Month(_items[i] is DateHeader h ? h.Date : ((MediaItem)_items[i]).DateFor(_by));
        };
        Scroll.Loaded += (_, _) => AttachDates();
        SizeChanged += (_, _) =>
        {
            Ask();
            DispatcherQueue.TryEnqueue(() =>
            {
                Labels();
                if (_slim)
                    ToMiddle();
            });
        };
    }

    void BuildHeads()
    {
        foreach (var (by, text, column) in new[] { (SortBy.Name, Tr("Name"), 2), (SortBy.Date, Tr("Date"), 3), (SortBy.Type, Tr("Type"), 4), (SortBy.Size, Tr("Size"), 5) })
        {
            var title = _heading[by] = (new() { Text = text, Style = App.Look("Label") }, new() { FontSize = 8, Visibility = Visibility.Collapsed });
            var inside = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            inside.Children.Add(title.text);
            inside.Children.Add(title.arrow);
            var right = by == SortBy.Size;
            var b = new Button
            {
                Content = inside,
                Style = App.Look("IconButton"),
                Width = double.NaN,
                Height = 28,
                Padding = new(4, 0, 4, 0),
                IsTabStop = false,
                Margin = right ? new(0, 0, 8, 0) : new(by == SortBy.Name ? 0 : -4, 0, 0, 0),
                HorizontalAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Left
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, text);
            b.Click += (_, _) =>
            {
                SortAsked?.Invoke(by);
                FocusGrid();
            };
            Grid.SetColumn(b, column);
            Heads.Children.Add(b);
        }
        MediaCell.SetColumns(Heads, 1000);
        Heads.SizeChanged += (_, e) => MediaCell.SetColumns(Heads, e.NewSize.Width);
    }

    /// <summary>The list is sorted by this: the arrow is at that column, and the column with the date shows the one that matters.</summary>
    public void ShowSort(SortBy by, bool desc)
    {
        _by = by;
        _heading[SortBy.Date].text.Text = by == SortBy.Created ? Tr("Date created") : by == SortBy.Modified ? Tr("Date modified") : Tr("Date");
        foreach (var (k, (_, arrow)) in _heading)
        {
            arrow.Visibility = k == by || k == SortBy.Date && MediaItem.IsDate(by) ? Visibility.Visible : Visibility.Collapsed;
            arrow.Glyph = desc ? "\uE70D" : "\uE70E";
        }
        ShowDetails();
    }

    /// <summary>One line of small text, and two lines of larger text for the folders: their names are all that tells them apart.</summary>
    (double files, double folders) Caption => ShowNames ? (28, 46) : (0, 0);

    MediaItem? TopItem()
    {
        var top = _layout.IndexAt(Top);
        return top >= 0 && top < _items.Count ? _items[top] as MediaItem ?? (top + 1 < _items.Count ? _items[top + 1] as MediaItem : null) : null;
    }

    static string Month(DateTime d)
    {
        var s = d.ToString("MMMM yyyy", Culture);
        return char.ToUpper(s[0], Culture) + s[1..];
    }

    // ---- data ----

    public double Tile
    {
        get => _tile;
        set
        {
            value = Math.Clamp(value, 72, 420);
            if (Math.Abs(value - _tile) < 0.5)
                return;
            _tile = value;
            Relayout();
        }
    }

    IReadOnlyList<MediaItem> _source = [];
    bool _byMonth;
    public IEnumerable<MediaItem> Media => _items.OfType<MediaItem>().Where(m => !m.IsFolder);
    public int Count => _source.Count;
    public string EmptyMessage { set => EmptyText.Text = value; }

    /// <summary>Nothing is there yet, but it is being looked for.</summary>
    public bool Waiting
    {
        set
        {
            EmptyRing.IsActive = value;
            if (value)
                ShowEmpty();
            EmptyRing.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            EmptyIcon.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    /// <summary>The same files in another order. What the user is looking at stays in sight.</summary>
    public void Reorder(IReadOnlyList<MediaItem> source)
    {
        var chosen = Current is { } c && InSight ? c : null;
        var keep = chosen ?? (Scroll.VerticalOffset > 60 ? TopItem() : null);
        SetItems(source, false);
        if (keep == null || _items.IndexOf(keep) is not (>= 0 and var i))
            return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (chosen != null)
                ToMiddle();
            else
            {
                Scroll.UpdateLayout();
                JumpTo(_layout.OffsetOf(i));
            }
        });
    }

    public void SetItems(IReadOnlyList<MediaItem> source, bool resetScroll)
    {
        var cur = Current?.Path;
        var was = _current;
        _source = source;
        var items = Group();
        if (!resetScroll && items.SequenceEqual(_items))
        {
            if (Mosaic)
                Fit();   // the sizes may have become known
            ShowEmpty();
            SelectionChanged?.Invoke();
            return;
        }
        Show(items);
        if (resetScroll)
        {
            _selected.Clear();
            _current = _anchor = -1;
            JumpTo(0);
        }
        else
        {
            var there = source.Select(m => m.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _selected.IntersectWith(there);
            _current = cur == null ? -1 : _items.FindIndex(o => o is MediaItem m && string.Equals(m.Path, cur, StringComparison.OrdinalIgnoreCase));
            // The current photo is gone (deleted): the arrow keys go on from its neighbour, not from the start.
            if (cur != null && _current < 0)
                for (_current = Math.Min(was, _items.Count - 1); _current > 0 && _items[_current] is not MediaItem;)
                    _current--;
            if (_current >= 0 && _items[_current] is not MediaItem)
                _current = -1;
            _anchor = _current;
        }
        SelectionChanged?.Invoke();
    }

    /// <summary>The files are called differently now. The list is read again after that, but the selection has to find them.</summary>
    /// <param name="now">The files under their new names, by the old paths.</param>
    public void Renamed(IReadOnlyDictionary<string, MediaItem> now)
    {
        if (!_source.Any(m => now.ContainsKey(m.Path)))
            return;
        var sel = _selected.Select(p => now.GetValueOrDefault(p)?.Path ?? p).ToList();
        _selected.Clear();
        _selected.UnionWith(sel);
        _source = [.. _source.Select(m => now.GetValueOrDefault(m.Path, m))];
        Show([.. _items.Select(o => o is MediaItem m ? now.GetValueOrDefault(m.Path, m) : o)]);
    }

    void Rebuild() => Show(Group());
    void ShowEmpty() => Empty.Visibility = _items.Count == 0 && !_slim ? Visibility.Visible : Visibility.Collapsed;

    List<object> Group()
    {
        // Small tiles are grouped by months, as in phone galleries.
        _byMonth = _tile < 120;
        var list = new List<object>(_source.Count + 256);
        if (Dated)
        {
            DateTime last = default;
            foreach (var m in _source)
            {
                var d = m.DateFor(_by).Date;
                if (_byMonth)
                    d = new(d.Year, d.Month, 1);
                if (d != last)
                {
                    list.Add(new DateHeader(d, _byMonth));
                    last = d;
                }
                list.Add(m);
            }
        }
        else
            list.AddRange(_source);
        return list;
    }

    void Show(List<object> list)
    {
        _items = list;
        Loosen();
        Fit();
        ShowEmpty();
        Dates.Visibility = Dated && _items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (Dates.Visibility == Visibility.Collapsed)
            HideLabel();
        AttachDates();
        DispatcherQueue.TryEnqueue(Labels);
    }

    static string Day(DateTime d)
    {
        var now = DateTime.Today;
        if (d == now)
            return Tr("Today");
        if (d == now.AddDays(-1))
            return Tr("Yesterday");
        var s = d.ToString(d.Year == now.Year ? "dddd, d MMMM" : "d MMMM yyyy", Culture);
        return char.ToUpper(s[0], Culture) + s[1..];
    }

    public void Relayout()
    {
        // Keep the photo at the top of the screen in place when the tile size changes.
        // The list tells its new place with a delay, and a fast wheel does not wait for it.
        var now = Environment.TickCount64;
        if (now - _sized > 500)
            (_keep, _open) = (Scroll.VerticalOffset > 60 ? TopItem() : null, _slim && InSight);
        _sized = now;
        var (keep, open) = (_keep, _open);
        if (Dated && _byMonth != _tile < 120)
            Rebuild();
        else
            Fit();
        if (open)
            DispatcherQueue.TryEnqueue(ToMiddle);   // the file that is open is more important
        else if (keep != null)
        {
            var i = _items.IndexOf(keep);
            if (i >= 0)
                DispatcherQueue.TryEnqueue(() =>
                {
                    Scroll.UpdateLayout();
                    JumpTo(_layout.OffsetOf(i));
                });
        }
        foreach (var c in _live.Values)
            c.Sharpen(Pixels);
        DispatcherQueue.TryEnqueue(Labels);
    }

    long _sized;
    MediaItem? _keep;
    bool _open;

    double Pixels => (Lines ? MediaLayout.LineHeight : _tile) * (XamlRoot?.RasterizationScale ?? 1);

    Microsoft.UI.Xaml.Controls.Primitives.IScrollController? _plainBar;

    /// <summary>The date scale replaces the scroll bar when the grid is grouped by dates.</summary>
    void AttachDates()
    {
        if (Scroll.ScrollPresenter is not { } p)
            return;
        _plainBar ??= p.VerticalScrollController;
        var want = Dated ? Dates.ScrollController : _plainBar;
        if (p.VerticalScrollController != want)
            p.VerticalScrollController = want;
        Scroll.VerticalScrollBarVisibility = Dated ? ScrollingScrollBarVisibility.Hidden : ScrollingScrollBarVisibility.Auto;
        Labels();
    }

    void Labels()
    {
        if (!Dated)
            return;
        Dates.Labels.Clear();
        var year = 0;
        double last = -1e9;
        var step = _layout.Height / Math.Max(1, ActualHeight) * 28; // no overlapping labels
        for (var i = 0; i < _items.Count; i++)
        {
            if (_items[i] is not DateHeader h || h.Date.Year == year)
                continue;
            year = h.Date.Year;
            var y = _layout.OffsetOf(i);
            if (y - last < step)
                continue;
            last = y;
            Dates.Labels.Add(new AnnotatedScrollBarLabel(year.ToString(), y));
        }
    }

    ToolTip? _label;
    bool _atDates;

    /// <summary>The month next to the date scale is a tooltip, above everything in the window, and the scale leaves it there when the mouse is let go somewhere else.</summary>
    void WatchLabel()
    {
        if (_label != null || FolderTree.Inner<Border>(Dates, "PART_ToolTipRail") is not { } rail || ToolTipService.GetToolTip(rail) is not ToolTip label)
            return;
        _label = label;
        _atDates = true;   // it is asked for by the mouse
        label.Opened += (_, _) => { if (!_atDates) HideLabel(); };
        PointerEventHandler over = (_, _) => _atDates = true, away = (_, e) =>
        {
            var p = e.GetCurrentPoint(Dates).Position;
            if (p.X < 0 || p.Y < 0 || p.X >= Dates.ActualWidth || p.Y >= Dates.ActualHeight)
                HideLabel();
        };
        foreach (var e in new[] { PointerEnteredEvent, PointerMovedEvent })
            Dates.AddHandler(e, over, true);
        foreach (var e in new[] { PointerReleasedEvent, PointerCaptureLostEvent, PointerExitedEvent })
            Dates.AddHandler(e, away, true);
    }

    void HideLabel()
    {
        _atDates = false;
        if (_label != null)
            _label.IsOpen = false;
    }

    // ---- selection ----

    public void Repaint()
    {
        foreach (var (i, c) in _live)
            if (c.Item is { } m)
                c.Bind(m, _selected.Contains(m.Path), i == _current, Pixels, _by);
        Ask();
        SelectionChanged?.Invoke();
    }

    /// <summary>The dates of the photos have been read.</summary>
    public void ShowDetails()
    {
        foreach (var c in _live.Values)
            c.Details(_by);
    }

    // ---- input ----

    /// <summary>The viewer covers the list: no pictures are made for it until <see cref="Repaint"/>.</summary>
    public void Pause()
    {
        HideLabel();
        foreach (var c in _live.Values)
            c.Cancel();
    }

    /// <summary>The window is closing.</summary>
    public void Stop()
    {
        _stopped = true;
        Quiet();
        Pause();
    }

    public void FocusGrid() => Scroll.Focus(FocusState.Programmatic);
}
