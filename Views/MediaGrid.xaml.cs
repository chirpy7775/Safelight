using System.Globalization;
using Safelight.Core;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI.Core;
using static Safelight.Core.Loc;

namespace Safelight.Views;

/// <summary>The thumbnail grid shared by the gallery and the folder view.</summary>
public sealed partial class MediaGrid : UserControl
{
    static CultureInfo Lang => Culture;
    readonly MediaLayout _layout = new();
    List<object> _items = [];
    readonly HashSet<string> _sel = new(StringComparer.OrdinalIgnoreCase);
    int _cur = -1, _anchor = -1;
    double _tile = 168;

    public bool ShowNames
    {
        get; set;
    }
    public bool Mosaic
    {
        get; set;
    }
    public bool Dated
    {
        get; set;
    }
    /// <summary>In the sidebar of the viewer: a click only opens the file, and all keys belong to the viewer.</summary>
    public bool Slim
    {
        get => _slim; set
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
            var keep = Current is { } c && _live.ContainsKey(_cur) ? c : TopItem();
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
    readonly Dictionary<SortBy, FontIcon> _arrows = [];

    public MediaGrid()
    {
        InitializeComponent();
        _wheel = new(() => Top, () => Scroll.ScrollableHeight, JumpTo);
        BuildHeads();
        // A little later: the second click is still being worked on
        _clicks.Two += () =>
        {
            if (_clicks.Target is MediaItem m && !Ctrl && !Shift)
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
        // The tiles keep theirs
        Root.Tapped += (_, _) =>
        {
            if (!_slim)
            {
                FocusGrid();
                if (!Ctrl)
                    ClearSelection();
            }
        };
        Root.DragOver += (_, e) =>
        {
            if (FilesDropped == null || !e.DataView.Contains(StandardDataFormats.StorageItems))
                return;
            e.AcceptedOperation = Shift ? DataPackageOperation.Move : DataPackageOperation.Copy;
        };
        Root.Drop += async (_, e) =>
        {
            if (FilesDropped == null || !e.DataView.Contains(StandardDataFormats.StorageItems))
                return;
            var move = Shift;
            var files = (await e.DataView.GetStorageItemsAsync()).Select(i => i.Path).Where(p => p.Length > 0).ToList();
            if (files.Count > 0)
                FilesDropped(files, move);
        };
        Dates.DetailLabelRequested += (_, e) =>
        {
            var i = _layout.IndexAt(e.ScrollOffset);
            if (i >= 0 && i < _items.Count)
                e.Content = Month(_items[i] is DateHeader h ? h.Date : ((MediaItem)_items[i]).Date);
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
            var arrow = _arrows[by] = new FontIcon { FontSize = 8, Visibility = Visibility.Collapsed };
            var inside = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            inside.Children.Add(new TextBlock { Text = text, Style = App.Look("Label") });
            inside.Children.Add(arrow);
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

    /// <summary>The arrow at the column the list is sorted by.</summary>
    public void ShowSort(SortBy by, bool desc)
    {
        foreach (var (k, a) in _arrows)
        {
            a.Visibility = k == by ? Visibility.Visible : Visibility.Collapsed;
            a.Glyph = desc ? "\uE70D" : "\uE70E";
        }
    }

    double Caption => ShowNames ? 28 : 0;

    MediaItem? TopItem()
    {
        var top = _layout.IndexAt(Top);
        return top >= 0 && top < _items.Count ? _items[top] as MediaItem ?? (top + 1 < _items.Count ? _items[top + 1] as MediaItem : null) : null;
    }

    static bool Down(VirtualKey k) => InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(CoreVirtualKeyStates.Down);
    static bool Ctrl => Down(VirtualKey.Control);
    static bool Shift => Down(VirtualKey.Shift);
    static string Month(DateTime d)
    {
        var s = d.ToString("MMMM yyyy", Lang);
        return char.ToUpper(s[0], Lang) + s[1..];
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
    public string EmptyMessage
    {
        set
        {
            EmptyText.Text = value;
        }
    }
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
        var was = _cur;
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
            _sel.Clear();
            _cur = _anchor = -1;
            JumpTo(0);
        }
        else
        {
            var there = source.Select(m => m.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _sel.IntersectWith(there);
            _cur = cur == null ? -1 : _items.FindIndex(o => o is MediaItem m && string.Equals(m.Path, cur, StringComparison.OrdinalIgnoreCase));
            // The current photo is gone (deleted): the arrow keys go on from its neighbour, not from the start.
            if (cur != null && _cur < 0)
                for (_cur = Math.Min(was, _items.Count - 1); _cur > 0 && _items[_cur] is not MediaItem;)
                    _cur--;
            if (_cur >= 0 && _items[_cur] is not MediaItem)
                _cur = -1;
            _anchor = _cur;
        }
        SelectionChanged?.Invoke();
    }

    /// <summary>The files are called differently now. The list is read again after that, but the selection has to find them.</summary>
    /// <param name="now">The files under their new names, by the old paths.</param>
    public void Renamed(IReadOnlyDictionary<string, MediaItem> now)
    {
        if (!_source.Any(m => now.ContainsKey(m.Path)))
            return;
        var sel = _sel.Select(p => now.GetValueOrDefault(p)?.Path ?? p).ToList();
        _sel.Clear();
        _sel.UnionWith(sel);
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
                var d = _byMonth ? new DateTime(m.Date.Year, m.Date.Month, 1) : m.Date.Date;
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
        var s = d.ToString(d.Year == now.Year ? "dddd, d MMMM" : "d MMMM yyyy", Lang);
        return char.ToUpper(s[0], Lang) + s[1..];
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

    // ---- selection ----

    public MediaItem? Current => _cur >= 0 && _cur < _items.Count ? _items[_cur] as MediaItem : null;
    public List<MediaItem> Selected => _items.OfType<MediaItem>().Where(m => _sel.Contains(m.Path)).ToList();
    /// <summary>What a command applies to: the selection, or the current tile.</summary>
    public List<MediaItem> Targets => _sel.Count > 0 ? Selected : Current is { } c ? [c] : [];
    public int SelectedCount => _sel.Count;

    public void ClearSelection()
    {
        if (_sel.Count == 0)
            return;
        _sel.Clear();
        Repaint();
    }
    public void SelectAll()
    {
        foreach (var m in _items.OfType<MediaItem>())
            _sel.Add(m.Path);
        Repaint();
    }

    public void Repaint()
    {
        foreach (var (i, c) in _live)
            if (c.Item is { } m)
                c.Bind(m, _sel.Contains(m.Path), i == _cur, Pixels);
        Ask();
        SelectionChanged?.Invoke();
    }

    /// <summary>The dates of the photos have been read.</summary>
    public void ShowDetails()
    {
        foreach (var c in _live.Values)
            c.Details();
    }

    void Marks()
    {
        foreach (var (i, c) in _live)
            if (c.Item is { } m)
                c.Mark(_sel.Contains(m.Path), i == _cur);
        Ask();
        SelectionChanged?.Invoke();
    }

    void SetCurrent(int i, bool scroll)
    {
        if (i < 0 || i >= _items.Count)
            return;
        _cur = i;
        if (scroll)
        {
            var r = _layout.RectOf(i);
            double top = Top, h = Scroll.ViewportHeight;
            if (r.Y < top + 8)
                JumpTo(r.Y - (i <= 1 ? MediaLayout.HeaderHeight : 8));
            else if (r.Bottom + 8 > top + h)
                JumpTo(r.Bottom + 8 - h);
        }
        CurrentChanged?.Invoke(Current);
    }

    /// <summary>After returning from the viewer: show the photo that was open last.</summary>
    public void Reveal(string path)
    {
        var i = _items.FindIndex(o => o is MediaItem m && string.Equals(m.Path, path, StringComparison.OrdinalIgnoreCase));
        if (i < 0)
            return;
        SetCurrent(i, true);
        _sel.Clear();
        _sel.Add(path);
        _anchor = i;
        Marks();
        FocusGrid();
    }

    /// <summary>Marks the file that is open in the viewer.</summary>
    public void Point(int i)
    {
        _cur = i;
        _sel.Clear();
        if (Current is { } m)
            _sel.Add(m.Path);
        Marks();
        DispatcherQueue.TryEnqueue(ToMiddle);   // the new rows are measured first
    }

    /// <summary>The marked file comes into the middle when it is out of sight.</summary>
    void ToMiddle()
    {
        if (Current == null)
            return;
        Scroll.UpdateLayout();
        if (Scroll.ViewportHeight <= 0 || InSight)
            return;
        var r = _layout.RectOf(_cur);
        JumpTo(r.Y + r.Height / 2 - Scroll.ViewportHeight / 2);
    }

    bool InSight => Current != null && _layout.RectOf(_cur) is var r && r.Y >= Top && r.Bottom <= Top + Scroll.ViewportHeight;

    void Range(int a, int b)
    {
        for (int i = Math.Min(a, b), e = Math.Max(a, b); i <= e; i++)
            if (i >= 0 && i < _items.Count && _items[i] is MediaItem m)
                _sel.Add(m.Path);
    }

    void OnTapped(MediaCell c)
    {
        if (c.Item is not { } m)
            return;
        if (_slim)
        {
            Opened?.Invoke(m);
            return;
        }
        FocusGrid();
        if (Shift)
        {
            if (!Ctrl)
                _sel.Clear();
            Range(_anchor < 0 ? c.Index : _anchor, c.Index);
            SetCurrent(c.Index, false);
            Marks();
            return;
        }
        _anchor = c.Index;
        if (Ctrl)
        {
            if (!_sel.Remove(m.Path))
                _sel.Add(m.Path);
            SetCurrent(c.Index, false);
            Marks();
            return;
        }
        SetCurrent(c.Index, false);
        _sel.Clear();
        _sel.Add(m.Path);
        Marks();
    }

    void OnRightTapped(MediaCell c, RightTappedRoutedEventArgs e)
    {
        if (c.Item is not { } m)
            return;
        if (_slim)
        {
            e.Handled = true;
            MenuAsked?.Invoke(m, c.Root, e.GetPosition(c.Root));
            return;
        }
        FocusGrid();
        if (!_sel.Contains(m.Path))
        {
            _sel.Clear();
            _sel.Add(m.Path);
        }
        SetCurrent(c.Index, false);
        Marks();
        Menu(m).ShowAt(c.Root, e.GetPosition(c.Root));
        e.Handled = true;
    }

    MenuFlyout Menu(MediaItem m)
    {
        var f = new MenuFlyout();
        void Add(string text, string glyph, string action, string? key = null)
        {
            var i = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph }, KeyboardAcceleratorTextOverride = key ?? "" };
            i.Click += (_, _) =>
            {
                if (action == "open")
                    Opened?.Invoke(m);
                else
                    Action?.Invoke(action);
            };
            f.Items.Add(i);
        }
        Add(Tr("Open"), "\uE8E5", "open", "Enter");
        if (!m.IsFolder)
        {
            Add(Tr("Open with…"), "\uE7AC", "openwith");
            Add(Settings.Current.Favorites.Contains(m.Path) ? Tr("Remove from favorites") : Tr("Add to favorites"), "\uEB51", "favorite");
        }
        f.Items.Add(new MenuFlyoutSeparator());
        Add(Tr("Copy"), "\uE8C8", "copy", "Ctrl+C");
        Add(Tr("Cut"), "\uE8C6", "cut", "Ctrl+X");
        Add(Tr("Copy to folder…"), "\uF413", "copyto");
        Add(Tr("Move to folder…"), "\uE8DE", "moveto");
        Add(Tr("Rename"), "\uE8AC", "rename", "F2");
        Add(Tr("Batch rename…"), "\uE8AC", "batch", "Shift+F2");
        Add(Tr("Delete"), "\uE74D", "delete", "Del");
        f.Items.Add(new MenuFlyoutSeparator());
        Add(Tr("Show in File Explorer"), "\uE8B7", "reveal");
        Add(Tr("Properties"), "\uE946", "properties");
        return f;
    }

    // ---- input ----

    /// <summary>The viewer covers the list: no pictures are made for it until <see cref="Repaint"/>.</summary>
    public void Pause()
    {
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

    void OnWheel(object s, PointerRoutedEventArgs e)
    {
        if (!Ctrl)
        {
            if (!e.Handled)
                e.Handled = _wheel.Turn(e.GetCurrentPoint(Root), Scroll.ViewportHeight, Lines ? MediaLayout.LineHeight : 48);
            return;
        }
        e.Handled = true;
        if (Lines)
            return;
        Tile *= e.GetCurrentPoint(Root).Properties.MouseWheelDelta > 0 ? 1.15 : 1 / 1.15;
        TileChanged?.Invoke(_tile);
    }

    void OnKey(object s, KeyRoutedEventArgs e)
    {
        if (_slim)
            return;
        int dx = 0, dy = 0;
        var page = Math.Max(1, (int)(Scroll.ViewportHeight / (Lines ? MediaLayout.LineHeight : _tile + 4)) - 1);
        switch (e.Key)
        {
            case VirtualKey.Left:
                dx = -1;
                break;
            case VirtualKey.Right:
                dx = 1;
                break;
            case VirtualKey.Up:
                dy = -1;
                break;
            case VirtualKey.Down:
                dy = 1;
                break;
            case VirtualKey.PageUp:
                dy = -page;
                break;
            case VirtualKey.PageDown:
                dy = page;
                break;
            case VirtualKey.Home or VirtualKey.End:
                Go(e.Key == VirtualKey.Home ? _layout.Move(-1, 0, 1) : _items.Count - 1);
                e.Handled = true;
                return;
            case VirtualKey.Enter:
                if (Current is { } c)
                {
                    e.Handled = true;
                    Opened?.Invoke(c);
                }
                return;
            case VirtualKey.Space:
                if (Current is { } c2)
                {
                    if (!_sel.Remove(c2.Path))
                        _sel.Add(c2.Path);
                    Marks();
                    e.Handled = true;
                }
                return;
            case VirtualKey.Escape:
                if (_sel.Count > 0)
                {
                    ClearSelection();
                    e.Handled = true;
                }
                return;
            case VirtualKey.A when Ctrl:
                SelectAll();
                e.Handled = true;
                return;
            case VirtualKey.C when Ctrl:
                Action?.Invoke("copy");
                e.Handled = true;
                return;
            case VirtualKey.X when Ctrl:
                Action?.Invoke("cut");
                e.Handled = true;
                return;
            case VirtualKey.V when Ctrl:
                Action?.Invoke("paste");
                e.Handled = true;
                return;
            case VirtualKey.Delete:
                Action?.Invoke("delete");
                e.Handled = true;
                return;
            case VirtualKey.F2:
                Action?.Invoke("rename");
                e.Handled = true;
                return;
            case VirtualKey.F5:
                Action?.Invoke("refresh");
                e.Handled = true;
                return;
            case VirtualKey.Back:
                Action?.Invoke("up");
                e.Handled = true;
                return;
            default:
                return;
        }
        if (Down(VirtualKey.Menu))
            return;
        e.Handled = true;
        Go(_layout.Move(_cur, dx, dy));
    }

    void Go(int i)
    {
        if (i < 0 || i >= _items.Count)
            return;
        SetCurrent(i, true);
        if (Shift)
        {
            if (_anchor < 0)
                _anchor = i;
            _sel.Clear();
            Range(_anchor, i);
        }
        else
        {
            _sel.Clear();
            _sel.Add(Current!.Path);
            _anchor = i;
        }
        Marks();
    }

    void OnDragStarting(MediaCell c, DragStartingEventArgs e) =>
        Carry(e, c.Item is not { } m ? [] : _sel.Contains(m.Path) ? [.. Selected.Select(x => x.Path)] : [m.Path]);

    /// <summary>Files are dragged out of the window.</summary>
    internal static async void Carry(DragStartingEventArgs e, List<string> paths)
    {
        if (paths.Count == 0)
        {
            e.Cancel = true;
            return;
        }
        var d = e.GetDeferral();
        try
        {
            var items = await Shell.Items(paths);
            if (items.Count == 0)
            {
                e.Cancel = true;
                return;
            }
            e.Data.SetStorageItems(items);
            e.Data.RequestedOperation = DataPackageOperation.Copy | DataPackageOperation.Move;
        }
        catch (Exception x) { Paths.LogError("drag", x); e.Cancel = true; }
        finally { d.Complete(); }
    }
}
