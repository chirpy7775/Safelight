using System.Diagnostics;
using Safelight.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Safelight.Views;

/// <summary>The tiles that are in sight, and some around them. The stock list makes and measures whole tiles before it shows the next frame,
/// and with small tiles in a large window that took longer than the frame. Here scrolling never waits: once per frame grey tiles are put
/// to their places, then as many of them get their files as there is time for, and the pictures come last.</summary>
public sealed partial class MediaGrid
{
    /// <summary>Of a frame, in milliseconds. The rest is for the system, which has to draw it all.</summary>
    const double Budget = 6;

    readonly Dictionary<int, MediaCell> _live = [];
    readonly Dictionary<int, TextBlock> _heads = [];
    readonly Dictionary<MediaItem, MediaCell> _spare = [];   // of the list that was here before
    readonly List<MediaCell> _free = [];
    readonly Stack<TextBlock> _freeHeads = new();
    readonly HashSet<MediaCell> _late = [];
    (bool lines, bool names) _shape;
    int _version, _jump;
    double? _aim;        // the list goes there, but it is not there yet
    double _top;         // of the last frame
    bool _down = true, _asked, _stopped, _sleeping, _reading;
    readonly HashSet<MediaItem> _unreadable = [];   // they are not tried again

    /// <summary>What is at the top of the window, or will be in a moment.</summary>
    double Top => _aim ?? Scroll.VerticalOffset;

    void JumpTo(double y)
    {
        y = Math.Clamp(y, 0, Math.Max(0, _layout.Height + Scroll.Padding.Bottom - Scroll.ViewportHeight));
        _jump = Scroll.ScrollTo(0, y, new ScrollingScrollOptions(ScrollingAnimationMode.Disabled));
        _aim = _jump < 0 ? null : y;
        Ask();
    }

    /// <summary>There is something to do before the next frame.</summary>
    void Ask()
    {
        if (_asked || _stopped)
            return;
        _asked = true;
        CompositionTarget.Rendering += Frame;
    }

    void Quiet()
    {
        if (!_asked)
            return;
        _asked = false;
        CompositionTarget.Rendering -= Frame;
    }

    void Frame(object? s, object e)
    {
        if (!InWindow)
        {
            Quiet();
            if (IsLoaded && !_sleeping)
            {
                _sleeping = true;
                LayoutUpdated += Wake;
            }
            return;
        }
        if (Fill())
            Quiet();
    }

    /// <summary>Another page or the viewer covers the list. It goes on when it is seen again.</summary>
    void Wake(object? s, object e)
    {
        if (IsLoaded && !InWindow)
            return;
        LayoutUpdated -= Wake;
        _sleeping = false;
        if (IsLoaded)
            Ask();
    }

    bool InWindow
    {
        get
        {
            if (!IsLoaded)
                return false;
            for (DependencyObject? o = this; o != null; o = VisualTreeHelper.GetParent(o))
                if (o is UIElement { Visibility: Visibility.Collapsed })
                    return false;
            return true;
        }
    }

    /// <summary>All places have changed. The tiles in sight move to the new ones, the others are given back.</summary>
    void Fit()
    {
        var shape = (Lines, !Lines && ShowNames);
        if (shape != _shape)
        {
            foreach (var c in _live.Values.Concat(_spare.Values))
                c.Cancel();
            _live.Clear();
            _spare.Clear();
            _free.Clear();
            _late.Clear();
            _heads.Clear();
            _freeHeads.Clear();
            Area.Children.Clear();
            _shape = shape;
        }
        _layout.Set(_items, _tile, Caption, Mosaic, Lines);
        Area.Height = _layout.Height;
        _version++;
        Ask();
    }

    /// <summary>The list has been replaced: the tiles are found again by their files.</summary>
    void Loosen()
    {
        foreach (var c in _live.Values)
            if (c.Item == null || !_spare.TryAdd(c.Item, c))
                _free.Add(c);
        _live.Clear();
        foreach (var i in _heads.Keys)
            FreeHead(i);
    }

    void FreeHead(int i)
    {
        if (_heads.Remove(i, out var t))
        {
            Canvas.SetTop(t, -5000);
            t.Text = "";
            _freeHeads.Push(t);
        }
    }

    /// <summary>Works for one frame.</summary>
    /// <returns>Everything is done.</returns>
    bool Fill()
    {
        double h = Scroll.ViewportHeight, top = Top, now = Scroll.VerticalOffset;
        if (h <= 0 || _layout.Width <= 0)
            return true;
        var start = Stopwatch.GetTimestamp();
        bool Spent(double ms = Budget) => Stopwatch.GetElapsedTime(start).TotalMilliseconds > ms;

        var moved = Math.Abs(top - _top);
        if (moved > 0.5)
            _down = top > _top;
        _top = top;
        var (first, last) = _layout.Range(top, top + h);
        var (seen, seenTo) = _layout.Range(now, now + h);
        var (keep, keepTo) = _layout.Range(top - h, top + 2 * h);
        bool InSight(int i) => i >= first && i <= last || i >= seen && i <= seenTo;

        foreach (var (i, c) in _live)
            if (!InSight(i) && (i < keep || i > keepTo || c.Version != _version))
            {
                _live.Remove(i);
                _free.Add(c);
            }
        foreach (var i in _heads.Keys)
            if (!InSight(i) && (i < keep || i > keepTo))
                FreeHead(i);

        // Grey tiles, or the right ones when they are at hand
        var done = true;
        for (var i = first; i <= last; i++)
            if (!Put(i, Spent()))
            {
                done = false;
                break;
            }
        if (seen != first && _aim != null)
            foreach (var (i, c) in _live)
                if (c.Version != _version)
                    Put(i, false);
        foreach (var c in _spare.Values)
            _free.Add(c);
        _spare.Clear();

        // Their files
        var size = Pixels;
        for (var i = first; i <= last && done; i++)
            if (!Give(i, size, Spent()))
                done = false;

        // What comes next in this direction, then a little of what was before
        if (done)
        {
            var (from, to) = _layout.Range(top - h * (_down ? 0.25 : 0.75), top + h * (_down ? 1.75 : 1.25));
            for (int i = last + 1, j = first - 1; done && (i <= to || j >= from);)
            {
                var k = i <= to && (_down || j < from) ? i++ : j--;
                done = Put(k, Spent()) && Give(k, size, Spent());
            }
        }
        foreach (var c in _free)
            c.Rest();

        // The pictures. While whole pages fly by, only those that are in the memory. The first ones are asked for last: they are made first
        var calm = moved < h / 2;
        var pictures = true;
        for (var i = last; i >= first; i--)
        {
            if (Spent(Budget * 1.5))
            {
                pictures = false;
                break;
            }
            if (_live.TryGetValue(i, out var c) && !c.Picture(false, calm))
                pictures = false;
        }
        if (done && pictures)
        {
            // What comes next in this direction, the nearest first. What was left behind is not needed any more
            if (_down)
                for (var i = last + 1; i <= keepTo; i++)
                    Ahead(i);
            else
                for (var i = first - 1; i >= keep; i--)
                    Ahead(i);
            foreach (var (i, c) in _live)
                if (c.Loading && !InSight(i) && i < first == _down)
                    c.Cancel();
            void Ahead(int i)
            {
                if (!InSight(i) && _live.TryGetValue(i, out var c))
                    c.Picture(true, true);
            }
        }

        // The mouse, and the boxes for selecting
        if (done && moved < 0.5)
        {
            foreach (var c in _late)
            {
                if (Spent())
                {
                    done = false;
                    break;
                }
                _late.Remove(c);
                if (c.Item != null)
                    c.Visual();
            }
            foreach (var c in _live.Values)
                if (c.Late)
                {
                    if (Spent())
                    {
                        done = false;
                        break;
                    }
                    c.Visual();
                }
        }
        else if (_late.Count > 0)
            done = false;
        if (done && pictures && Lines && _by is not (SortBy.Created or SortBy.Modified))
            ReadDates(first, last);
        return done && pictures;
    }

    /// <summary>A line shows the date of the photo. It is read only for those in sight.</summary>
    async void ReadDates(int first, int last)
    {
        if (_reading)
            return;
        var unread = new List<MediaItem>();
        for (var i = first; i <= last && i < _items.Count; i++)
            if (_items[i] is MediaItem { IsFolder: false, Read: false, Offline: false } m && _unreadable.Add(m))
                unread.Add(m);
        if (unread.Count == 0)
            return;
        _reading = true;
        await Task.Run(() => FolderReader.ReadUnknown(unread));
        _reading = false;
        _unreadable.ExceptWith(unread.Where(m => m.Read));
        ShowDetails();
        Ask();   // the list may have moved meanwhile
    }

    /// <summary>A tile for an item is at its place.</summary>
    /// <param name="spent">There is no time to make a new one.</param>
    bool Put(int i, bool spent)
    {
        if (_items[i] is DateHeader d)
        {
            var place = _layout.RectOf(i);
            if (!_heads.TryGetValue(i, out var t))
            {
                if (!_freeHeads.TryPop(out t))
                {
                    t = new()
                    {
                        FontSize = 16,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        Padding = new(2, 17, 0, 0),
                        IsHitTestVisible = false
                    };
                    Area.Children.Add(t);
                }
                _heads[i] = t;
                t.Text = d.Month ? Month(d.Date) : Day(d.Date);
            }
            Canvas.SetTop(t, place.Y);
            return true;
        }
        if (_live.TryGetValue(i, out var c))
        {
            if (c.Version == _version)
                return true;
        }
        else
        {
            if (_spare.Remove((MediaItem)_items[i], out c))
            {
            }
            else if (_free.Count > 0)
            {
                c = _free[^1];
                _free.RemoveAt(_free.Count - 1);
                c.Clear();
            }
            else if (spent)
                return false;
            else
                Area.Children.Add((c = Make()).Root);
            c.Index = i;
            _live[i] = c;
        }
        c.Place(_layout.RectOf(i), _layout.CaptionOf(i));
        c.Version = _version;
        return true;
    }

    /// <summary>The tile shows its file.</summary>
    bool Give(int i, double pixels, bool spent)
    {
        if (!_live.TryGetValue(i, out var c) || _items[i] is not MediaItem m || c.Item == m)
            return true;
        if (spent)
            return false;
        c.Bind(m, _selected.Contains(m.Path), i == _current, pixels, _by);
        return true;
    }

    MediaCell Make()
    {
        var c = new MediaCell(_shape.lines, _shape.names, _slim);
        var e = c.Root;
        e.Tapped += (_, a) =>
        {
            OnTapped(c);
            a.Handled = true;
        };
        e.PointerPressed += (_, a) =>
        {
            if (!_slim && a.GetCurrentPoint(Root) is { Properties.IsLeftButtonPressed: true } p)
                _clicks.Down(p, c.Item);
        };
        e.PointerReleased += (_, a) => _clicks.Up(a.GetCurrentPoint(Root));
        e.RightTapped += (_, a) => OnRightTapped(c, a);
        e.DragStarting += (_, a) => OnDragStarting(c, a);
        e.PointerEntered += (_, _) => Over(c, true);
        e.PointerExited += (_, _) => Over(c, false);
        e.PointerCanceled += (_, _) => Over(c, false);
        e.PointerCaptureLost += (_, _) => Over(c, false);
        c.Checked += (_, on) =>
        {
            if (c.Item is not { } m)
                return;
            if (on)
                _selected.Add(m.Path);
            else
                _selected.Remove(m.Path);
            _anchor = c.Index;
            SetCurrent(c.Index, false);
            Marks();
        };
        return c;
    }

    /// <summary>While the list moves under the mouse, the tiles there do not light up one after another.</summary>
    void Over(MediaCell c, bool on)
    {
        c.Over = on;
        if (_asked)
            _late.Add(c);
        else
            c.Visual();
    }
}
