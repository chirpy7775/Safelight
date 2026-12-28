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

/// <summary>The sidebar as one tree: the folders and in them their photos and videos, or only the folders. Only the lines on the screen exist, so a folder can have thousands of files.</summary>
public sealed partial class SideTree : UserControl, ISide
{
    /// <summary>The names are what matters here: the pictures stay small also with Ctrl and the wheel.</summary>
    const double FolderHeight = 32, Least = 28, Most = 64;
    static Settings S => Settings.Current;

    readonly FileTree _tree;
    readonly bool _onlyFolders;
    readonly TreeLayout _layout = new();
    readonly Dictionary<int, TreeCell> _live = [];
    readonly Wheel _wheel;
    IReadOnlyList<object> _rows = [];
    double _step = 16;
    int _deepest;

    public event Action<string, Task<(List<MediaItem>, (SortBy, bool))>?>? FolderPicked;
    public event Action<MediaItem, TreeFolder?>? Opened;
    public event Action<MediaItem, TreeFolder?, FrameworkElement, Point>? MenuAsked;
    public event Action<TreeFolder>? Refreshed;

    public SideTree(bool onlyFolders)
    {
        InitializeComponent();
        _tree = new(Place.All(), _onlyFolders = onlyFolders);
        _wheel = new(() => Scroll.VerticalOffset, () => Scroll.ScrollableHeight, JumpTo);
        _layout.File = S.SideRow = Math.Clamp(S.SideRow, Least, Most);
        Rep.Layout = _layout;
        Rep.ItemTemplate = new Factory(this);
        Rep.ElementPrepared += (_, e) =>
        {
            if (e.Element is TreeCell c)
            {
                c.Index = e.Index;
                _live[e.Index] = c;
            }
        };
        Rep.ElementClearing += (_, e) =>
        {
            if (e.Element is TreeCell c && _live.TryGetValue(c.Index, out var l) && l == c)
                _live.Remove(c.Index);
        };
        Root.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(OnWheel), true);
        // Not a tap of the line itself: the lines can be made anew between the press and the release
        Root.AddHandler(PointerPressedEvent, new PointerEventHandler((_, e) => _down = e.GetCurrentPoint(Root).Properties.IsLeftButtonPressed ? Cell(e)?.Row : null), true);
        Root.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnReleased), true);
        Root.AddHandler(PointerCanceledEvent, new PointerEventHandler((_, _) => _down = null), true);
        _tree.Changed += Update;
        _tree.Refreshed += f => Refreshed?.Invoke(f);
        SizeChanged += (_, e) =>
        {
            var seen = InSight(e.PreviousSize.Height);
            Indent();
            if (seen)
                DispatcherQueue.TryEnqueue(ToMiddle);   // the marked line stays in sight
        };
        Update(false);   // the places may have answered already
    }

    // ---- the viewer ----

    public void SetFiles(string? folder, List<MediaItem> files, (SortBy, bool) sort) => _tree.SetFiles(folder, files, sort);
    void ISide.Point(int i, MediaItem? m) => _tree.Point(m?.Path);
    public void ShowPlace(string folder, MediaItem? m) => _ = _tree.Show(folder, m?.Path);
    public void Include(string? folder) => _ = _tree.Include(folder);
    public bool AsInTree => !_onlyFolders;
    public void Changed(MediaItem m)
    {
        _tree.Touch(m);
        foreach (var (i, c) in _live)
            if (i < _rows.Count)
                c.Bind(_rows[i], i == _tree.Marked, _step, Opens(_rows[i]), IsWhole(_rows[i]));
    }
    public void Gone(string path) => _tree.Gone(path);
    public void Renamed(IReadOnlyDictionary<string, MediaItem> now) => _tree.Renamed(now);
    public void DriveChanged(string path, bool there) => _ = _tree.DriveChanged(Place.Drive(new(path)), there);
    public void Close()
    {
        _tree.Close();
        foreach (var c in _live.Values)
            c.Unbind();
    }

    // ---- lines ----

    void JumpTo(double y) => Scroll.ScrollTo(0, Math.Max(0, y), new ScrollingScrollOptions(ScrollingAnimationMode.Disabled));

    void Update(bool point)
    {
        if (_rows != _tree.Rows)
        {
            // The line at the top stays where it is, or the folder it was in
            var y = Scroll.VerticalOffset;
            var i = _layout.IndexAt(y);
            var top = i >= 0 && i < _rows.Count ? _rows[i] : null;
            var over = y - _layout.Top(i);
            _rows = _tree.Rows;
            _deepest = _rows.Count == 0 ? 0 : _rows.Max(o => Depth(o));
            _live.Clear();
            _layout.Set(_rows);
            Rep.ItemsSource = _rows;
            Indent();
            if (top != null && y > 0)
            {
                var n = IndexOf(top);
                for (var f = (top as TreeFile)?.In ?? (top as TreeFolder)?.Parent; n < 0 && f != null; f = f.Parent)
                    (n, over) = (IndexOf(f), 0);
                if (n >= 0)
                {
                    Scroll.UpdateLayout();
                    if (Math.Abs(_layout.Top(n) + over - y) > 0.5)
                        JumpTo(_layout.Top(n) + over);
                }
            }
        }
        foreach (var (k, c) in _live)
        {
            if (k < _rows.Count)
                c.State(Opens(_rows[k]), IsWhole(_rows[k]));
            c.Mark(k == _tree.Marked);
        }
        if (point)
            DispatcherQueue.TryEnqueue(ToMiddle);
    }

    bool Opens(object row) => row is TreeFolder f && _tree.Opens(f);
    /// <summary>The folder that is shown with its subfolders has a sign when the mark is on a file inside.</summary>
    bool IsWhole(object row) => !_onlyFolders && row is TreeFolder f && _tree.Whole is { } w && Place.Same(f.Path, w);

    int IndexOf(object row)
    {
        for (var i = 0; i < _rows.Count; i++)
            if (_rows[i] == row || row is TreeFile a && _rows[i] is TreeFile b && a.In == b.In && string.Equals(a.Item.Path, b.Item.Path, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }

    static int Depth(object row) => row is TreeFolder f ? f.Depth : ((TreeFile)row).In.Depth + 1;

    /// <summary>Deep folders must not push the names out: there is room for one like 20250920_193800.jpg.</summary>
    void Indent()
    {
        var step = Math.Clamp((ActualWidth - 202) / Math.Max(1, _deepest), 3, 16);
        if (Math.Abs(step - _step) < 0.5)
            return;
        _step = step;
        foreach (var c in _live.Values)
            c.Indent(step);
    }

    bool InSight(double height) => _tree.Marked is >= 0 and var i && _layout.Top(i) >= Scroll.VerticalOffset - 1 && _layout.Top(i + 1) <= Scroll.VerticalOffset + height + 1;

    /// <summary>The marked line comes into the middle when it is out of sight.</summary>
    void ToMiddle()
    {
        if (_tree.Marked is var i && i < 0)
            return;
        Scroll.UpdateLayout();
        if (Scroll.ViewportHeight <= 0 || InSight(Scroll.ViewportHeight))
            return;
        JumpTo((_layout.Top(i) + _layout.Top(i + 1) - Scroll.ViewportHeight) / 2);
    }

    void OnWheel(object s, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(Root);
        if (!InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down))
        {
            if (!e.Handled)
                e.Handled = _wheel.Turn(p, Scroll.ViewportHeight, FolderHeight);
            return;
        }
        e.Handled = true;
        if (p.Properties.MouseWheelDelta == 0)
            return;
        // One line stays where it is, the current file if it can be seen. The list tells its new place with a delay, and a fast wheel does not wait for it
        var now = Environment.TickCount64;
        if (now - _sized > 500)
        {
            _held = InSight(Scroll.ViewportHeight) ? _tree.Marked : _layout.IndexAt(Scroll.VerticalOffset);
            _heldAt = _layout.Top(_held) - Scroll.VerticalOffset;
        }
        _sized = now;
        _layout.File = S.SideRow = Math.Clamp(S.SideRow * (p.Properties.MouseWheelDelta > 0 ? 1.15 : 1 / 1.15), Least, Most);
        _layout.Set(_rows);
        DispatcherQueue.TryEnqueue(() =>
        {
            Scroll.UpdateLayout();
            JumpTo(_layout.Top(_held) - Math.Min(_heldAt, Math.Max(0, Scroll.ViewportHeight - S.SideRow)));
        });
    }

    long _sized;
    int _held;
    double _heldAt;

    object? _down, _last;
    long _when;

    static TreeCell? Cell(PointerRoutedEventArgs e)
    {
        for (var x = e.OriginalSource as DependencyObject; x != null; x = VisualTreeHelper.GetParent(x))
            if (x is TreeCell c)
                return c;
        return null;
    }

    void OnReleased(object s, PointerRoutedEventArgs e)
    {
        var down = _down;
        _down = null;
        if (down == null || Cell(e) is not { Row: { } row } c || !row.Equals(down))
            return;
        // Who clicks a name twice, as in Explorer, wants to open the folder and not to close it at once
        var now = Environment.TickCount64;
        var twice = row.Equals(_last) && now - _when < GetDoubleClickTime();
        (_last, _when) = (row, now);
        if (row is TreeFile t)
        {
            if (!twice)
            {
                _tree.Choose(t);
                Opened?.Invoke(t.Item, t.In);
            }
        }
        else if (row is TreeFolder f)
        {
            if (_tree.Opens(f) && c.OnArrow(e.GetCurrentPoint(c).Position.X))
            {
                _last = null;
                _ = _tree.Toggle(f);
            }
            else if (!twice && _tree.Choose(f) is { } files)
                FolderPicked?.Invoke(f.Path, files);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetDoubleClickTime();

    sealed partial class Factory(SideTree v) : IElementFactory
    {
        readonly Stack<TreeCell> _pool = new();
        public UIElement GetElement(ElementFactoryGetArgs a)
        {
            if (!_pool.TryPop(out var c))
            {
                c = new();
                c.RightTapped += (s, e) =>
                {
                    if (((TreeCell)s).Row is TreeFile t)
                    {
                        e.Handled = true;
                        v._tree.Choose(t);
                        v.MenuAsked?.Invoke(t.Item, t.In, (TreeCell)s, e.GetPosition((TreeCell)s));
                    }
                };
                c.DragStarting += (s, e) =>
                {
                    v._down = null;
                    MediaGrid.Carry(e, ((TreeCell)s).Row is TreeFile t ? [t.Item.Path] : []);
                };
            }
            c.Bind(a.Data, v._tree.Marked is >= 0 and var i && i < v._rows.Count && v._rows[i] == a.Data, v._step, v.Opens(a.Data), v.IsWhole(a.Data));
            return c;
        }
        public void RecycleElement(ElementFactoryRecycleArgs a)
        {
            if (a.Element is TreeCell c)
            {
                c.Unbind();
                _pool.Push(c);
            }
        }
    }
}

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

/// <summary>One line of the tree, a folder or a file. Used again for others while scrolling.</summary>
sealed partial class TreeCell : UserControl
{
    const double Arrow = 24;
    readonly Grid _root = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    readonly ColumnDefinition _pad = new(), _lead = new() { Width = GridLength.Auto };
    readonly Border _back = new() { CornerRadius = new(4), Margin = new(0, 1, 0, 1), Style = App.Look("LineHover"), Opacity = 0, IsHitTestVisible = false };
    readonly Border _pill = new() { CornerRadius = new(1.5), Width = 3, Height = 16, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Style = App.Look("LineSelected"), IsHitTestVisible = false };
    readonly FontIcon _arrow = new() { FontSize = 10, Width = Arrow, Opacity = 0.7 }, _icon = new() { FontSize = 16, VerticalAlignment = VerticalAlignment.Center };
    readonly Border _box = new() { CornerRadius = new(4), VerticalAlignment = VerticalAlignment.Center, Style = App.Look("Tile") };
    readonly Image _img = new() { Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    readonly FontIcon _play = new() { Glyph = "\uF5B0", FontSize = 11, IsHitTestVisible = false, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) };
    readonly TextBlock _name = new() { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new(8, 0, 6, 1) };
    readonly FontIcon _heart = new() { Glyph = "\uEB52", FontSize = 11, Margin = new(0, 0, 8, 0), Visibility = Visibility.Collapsed };
    readonly FontIcon _whole = new() { Glyph = "\uE81E", FontSize = 13, Opacity = 0.7, Margin = new(0, 0, 8, 0), Visibility = Visibility.Collapsed };
    CancellationTokenSource? _cts;
    double _step;
    bool _over, _marked;

    public object? Row
    {
        get; private set;
    }
    public int Index
    {
        get; set;
    }

    public TreeCell()
    {
        IsTabStop = false;
        foreach (var c in new ColumnDefinition[] { _pad, new() { Width = GridLength.Auto }, _lead, new() { Width = new(1, GridUnitType.Star) }, new() { Width = GridLength.Auto } })
            _root.ColumnDefinitions.Add(c);
        _box.Child = _img;
        foreach (var (e, column) in new (FrameworkElement, int)[] { (_back, 0), (_pill, 0), (_arrow, 1), (_box, 2), (_icon, 2), (_play, 2), (_name, 3), (_heart, 4), (_whole, 4) })
        {
            Grid.SetColumn(e, column);
            _root.Children.Add(e);
        }
        Grid.SetColumnSpan(_back, 5);
        Grid.SetColumnSpan(_pill, 5);
        Content = _root;
        SizeChanged += (_, e) =>
        {
            if (Row is TreeFile t)
            {
                Fit(e.NewSize.Height);
                if (Sharp > _size)
                    _ = Load(t.Item);
            }
        };
        _name.IsTextTrimmedChanged += (_, _) => Tip();
        PointerEntered += (_, _) =>
        {
            _over = true;
            Visual();
        };
        PointerExited += (_, _) =>
        {
            _over = false;
            Visual();
        };
        PointerCanceled += (_, _) =>
        {
            _over = false;
            Visual();
        };
        PointerCaptureLost += (_, _) =>
        {
            _over = false;
            Visual();
        };
    }

    void Fit(double height) => _box.Width = _box.Height = Math.Max(16, height - 6);
    void Tip() => ToolTipService.SetToolTip(this, _name.IsTextTrimmed ? _name.Text : null);
    void Visual()
    {
        _back.Opacity = _marked ? 1 : _over ? 0.7 : 0;
        _pill.Visibility = _marked ? Visibility.Visible : Visibility.Collapsed;
    }

    public bool OnArrow(double x) => x > _pad.Width.Value - 4 && x < _pad.Width.Value + Arrow + 2;
    /// <param name="opens">There is something inside.</param>
    /// <param name="whole">Shown with its subfolders.</param>
    public void State(bool opens, bool whole)
    {
        _whole.Visibility = whole ? Visibility.Visible : Visibility.Collapsed;
        if (Row is TreeFolder f)
        {
            _arrow.Glyph = f.IsOpen ? "\uE70D" : "\uE76C";
            _arrow.Opacity = opens ? 0.7 : 0;
        }
    }
    public void Mark(bool on)
    {
        _marked = on;
        Visual();
    }
    /// <summary>A file begins under the arrow of its folder's subfolders.</summary>
    public void Indent(double step)
    {
        _step = step;
        _pad.Width = new(Row is TreeFile t ? (t.In.Depth + 1) * step + 6 : ((Row as TreeFolder)?.Depth ?? 0) * step);
    }

    public void Bind(object row, bool marked, double step, bool opens, bool whole)
    {
        if (Row != row)
            Unbind();
        Row = row;
        Indent(step);
        Mark(marked);
        State(opens, whole);
        if (row is TreeFolder f)
        {
            CanDrag = false;
            _arrow.Visibility = Visibility.Visible;
            _icon.Glyph = f.Glyph;
            _icon.Opacity = 1;
            _icon.Visibility = Visibility.Visible;
            _box.Visibility = _play.Visibility = _heart.Visibility = Visibility.Collapsed;
            Name(f.Name);
            return;
        }
        var m = ((TreeFile)row).Item;
        CanDrag = true;
        _arrow.Visibility = Visibility.Collapsed;
        _box.Visibility = Visibility.Visible;
        Fit(ActualHeight > 0 ? ActualHeight : Settings.Current.SideRow);
        _play.Visibility = m.IsVideo ? Visibility.Visible : Visibility.Collapsed;
        _heart.Visibility = Settings.Current.Favorites.Contains(m.Path) ? Visibility.Visible : Visibility.Collapsed;
        Name(m.Name);
        _size = Sharp;
        if (ThumbService.Peek(m, _size) is { } img)
            Show(img);
        else
        {
            _icon.Glyph = m.IsVideo ? "\uE714" : "\uEB9F";
            _icon.Opacity = 0.4;
            _icon.Visibility = m.IsVideo ? Visibility.Collapsed : Visibility.Visible;
            _ = Load(m);
        }
    }

    new void Name(string s)
    {
        _name.Text = s;
        AutomationProperties.SetName(this, s);
        Tip();
    }
    void Show(ImageSource img)
    {
        _img.Source = img;
        _icon.Visibility = Visibility.Collapsed;
    }

    ThumbSize _size;
    ThumbSize Sharp => ThumbService.For(_box.Width * (XamlRoot?.RasterizationScale ?? 1));

    async Task Load(MediaItem m)
    {
        _cts?.Cancel();
        _size = Sharp;
        var cts = _cts = new CancellationTokenSource();
        try
        {
            var img = await ThumbService.GetAsync(m, cts.Token, _size);
            if (cts.IsCancellationRequested)
                return;
            if (img != null)
                Show(img);
            else if (!m.IsVideo)
                _icon.Glyph = "\uE7BA";
        }
        catch (Exception e) { Paths.LogError("tree", e); }
    }

    public void Unbind()
    {
        _cts?.Cancel();
        _cts = null;
        _img.Source = null;
        Row = null;
        _over = false;
    }
}
