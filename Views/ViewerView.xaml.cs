using Safelight.Core;
using Microsoft.Graphics.Canvas;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;
using static Safelight.Core.Loc;

namespace Safelight.Views;

public sealed partial class ViewerView : UserControl
{
    sealed record Ready(CanvasBitmap Bmp, int W, int H, long Bytes);

    readonly MainWindow _win;
    List<MediaItem> _list = [];
    int _i = -1, _show;
    CancellationTokenSource _cts = new();
    readonly LinkedList<(string key, Ready r)> _ready = [];
    readonly Dictionary<string, Work> _work = [];
    static readonly SemaphoreSlim Decoders = new(3);   // for the neighbours; the picture that is waited for goes past the queue

    sealed class Work
    {
        public Task<Ready> Task = null!;
        public readonly CancellationTokenSource Stop = new();
        public readonly TaskCompletionSource Hurry = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    VideoView? _video;
    CancellationTokenSource? _anim;
    readonly DispatcherTimer _idle = new() { Interval = TimeSpan.FromSeconds(2) }, _slides = new() { Interval = TimeSpan.FromSeconds(4) }, _toast = new() { Interval = TimeSpan.FromSeconds(2) };
    bool _slider, _full;
    Windows.Foundation.Point _at; // hiding the bars also raises "moved" without any movement
    readonly string? _solo;

    public event Action? BackRequested;
    /// <summary>To the folder of the file.</summary>
    public event Action? Left;
    public event Action<IReadOnlyList<string>>? Deleted;
    public MediaItem? Current => _i >= 0 && _i < _list.Count ? _list[_i] : null;
    /// <summary>Opened from Explorer, not from the gallery.</summary>
    public bool Standalone => _solo != null;

    public ViewerView(MainWindow win, string? file)
    {
        InitializeComponent();
        _win = win;
        _solo = file;
        GalleryIcon.Glyph = file != null ? "\uE8B9" : "\uE72B";
        ToolTipService.SetToolTip(GalleryBtn, file != null ? Tr("All photos") : Tr("Back (Esc)"));
        Strip.ItemTemplate = new StripFactory(this);
        Canvas.ZoomChanged += OnZoom;
        Canvas.Swiped += d => Go(d);
        Canvas.DoubleClicked += () => Left?.Invoke();
        Canvas.TripleClicked += () => _win.ToggleFullScreen();
        Canvas.DeviceLost += () =>
        {
            _ready.Clear();
            if (_i >= 0)
                DispatcherQueue.TryEnqueue(() => _ = ShowAsync(_i, 1));
        };
        ZoomSlider.ValueChanged += (_, e) => { if (!_slider) Canvas.ZoomTo(Math.Pow(2, e.NewValue)); };
        Stage.PointerWheelChanged += OnWheel;
        Bottom.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);   // without it the wheel passes through the empty places
        Bottom.PointerWheelChanged += (_, e) =>
        {
            Flip(e.GetCurrentPoint(Bottom).Properties.MouseWheelDelta);
            e.Handled = true;
        };
        Stage.PointerMoved += (_, e) => OnMove(e);
        Root.PointerMoved += (_, e) =>
        {
            var q = e.GetCurrentPoint(Root).Position;
            if (_full && !Canvas.Held && (Math.Abs(q.X - _at.X) + Math.Abs(q.Y - _at.Y) > 2))
                WakeBars(q.Y);
            _at = q;
        };
        Stage.PointerExited += (_, _) => { PrevBtn.Opacity = NextBtn.Opacity = 0; };
        Root.SizeChanged += (_, _) =>
        {
            NameText.MaxWidth = Math.Max(60, (ActualWidth - 260) / 2 - 114);
            FitSide();
            CenterStrip(false);
        };
        StripScroll.SizeChanged += (_, _) => DispatcherQueue.TryEnqueue(() => CenterStrip(false));   // the info pane takes a part of the width
        Strip.SizeChanged += (_, _) => DispatcherQueue.TryEnqueue(() => CenterStrip(false));         // the pictures of the folder come after the first one
        PreviewKeyDown += OnKey;
        PointerPressed += (_, e) =>
        {
            var p = e.GetCurrentPoint(this).Properties;
            if (p.IsXButton1Pressed)
            {
                Go(-1);
                e.Handled = true;
            }
            else if (p.IsXButton2Pressed)
            {
                Go(1);
                e.Handled = true;
            }
        };
        // A click on the picture or a closed menu leaves nothing focused, and then no key reaches the viewer.
        AddHandler(PointerReleasedEvent, new PointerEventHandler((_, _) => KeepFocus()), true);
        LostFocus += (_, _) => KeepFocus();
        MoreMenu.Closed += (_, _) => KeepFocus();
        MoreMenu.Opening += (_, _) =>
        {
            StripItemMenu.IsChecked = StripBtn.IsChecked == true;
            SideItemMenu.IsChecked = SideBtn.IsChecked == true;
        };
        Stage.RightTapped += (_, e) =>
        {
            MoreMenu.ShowAt(Stage, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = e.GetPosition(Stage) });
            e.Handled = true;
        };
        _idle.Tick += (_, _) =>
        {
            _idle.Stop();
            if (_full)
                Bars(false, false);
        };
        // A video is shown to its end, one that can't be played is skipped.
        _slides.Tick += (_, _) => { if (Current?.IsVideo != true || _video?.Failed == true) Go(1, true); };
        _toast.Tick += (_, _) =>
        {
            _toast.Stop();
            Toast.Opacity = 0;
        };
        _follow.Tick += (_, _) =>
        {
            _follow.Stop();
            if (Side && !_reading)
                ShowPlace();
        };
        StripBtn.IsChecked = Settings.Current.ShowFilmstrip;
        InfoBtn.IsChecked = Settings.Current.ShowInfo;
        SideBtn.IsChecked = Settings.Current.ShowSidebar;
        SideVisible();
        Loaded += (_, _) =>
        {
            Focus(FocusState.Programmatic);
            _win.Passthrough(GalleryBtn, SideBtn, Tools);
        };
        Tools.SizeChanged += (_, _) => _win.Passthrough(GalleryBtn, SideBtn, Tools);
        _ = MatchMonitor();
    }

    async Task MatchMonitor()
    {
        await Canvas.Drawn;
        if (!_gone)
            Canvas.Colours = _win.Colours;
    }

    public UIElement TitleBar => Top;

    void KeepFocus() => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
    {
        if (!IsLoaded || XamlRoot == null || VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot).Any(p => p.Child is not ToolTip))
            return;
        for (var e = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject; e != null; e = VisualTreeHelper.GetParent(e))
            if (e == this)
                return;
        Focus(FocusState.Programmatic);
    });

    // ---- what is shown ----

    public void OpenFile(string path)
    {
        var m = MediaItem.FromFile(path);
        if (m == null)
        {
            NameText.Text = Path.GetFileName(path);
            ErrorText.Text = Tr("File not found");
            ErrorPanel.Visibility = Visibility.Visible;
            return;
        }
        _list = [m];
        _ = ShowAsync(0, 1);
        _ = LoadFolder(m);
        _ = StartSide(m);
    }

    async Task LoadFolder(MediaItem m)
    {
        _reading = true;
        // The neighbours do not slow down the first picture
        await Task.WhenAny(Canvas.Drawn, Task.Delay(m.IsVideo ? 100 : 700));
        if (_gone || _folder != null)
            return;
        var dir = Path.GetDirectoryName(m.Path)!;
        var (list, order) = await Task.Run(() => Library.Folder(dir));
        if (_gone || _folder != null)
            return;   // another folder has been chosen in the sidebar meanwhile
        _reading = false;
        _order = order;
        var cur = Current ?? m;
        var i = list.FindIndex(x => Same(x.Path, cur.Path));
        if (i < 0)
        {
            list.Insert(0, cur);
            i = 0;
        }
        else
            list[i] = cur;
        _list = list;
        _i = i;
        FillStrip();
        if (Side)
            ShowPlace();
        if (!_work.ContainsKey(Key(cur)))
            Preload(1);   // a large picture that is still being opened does it afterwards
    }

    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <param name="order">When the list is a whole folder: how it is sorted.</param>
    /// <param name="whole">The files come from this folder and all its subfolders.</param>
    public void OpenList(List<MediaItem> list, int index, (SortBy, bool)? order, string? whole)
    {
        _list = list;
        _order = order;
        _folder = whole;
        _deep = whole != null;
        _ = ShowAsync(index, 1);
        FillStrip();
        _ = StartSide(list[index]);
    }

    /// <summary>A folder chosen in the sidebar. Its first file opens, unless the current one is in this folder too.</summary>
    /// <param name="reading">The files, when the sidebar is reading them already.</param>
    async Task OpenFolder(string dir, Task<(List<MediaItem>, (SortBy, bool))>? reading)
    {
        var ticket = Ask();
        _folder = dir;
        _reading = true;
        _deleted.Clear();
        _side?.Include(_deep ? dir : null);
        Task<(List<MediaItem> files, Dictionary<string, (SortBy, bool)>? sorts, List<MediaItem> unread)>? whole = null;
        var ct = CancellationToken.None;
        if (_deep)
        {
            var asInTree = _side?.AsInTree == true;
            ct = (_scan = new()).Token;
            whole = Task.Run(() => Library.Deep(dir, asInTree, ct));
        }
        else
            reading ??= Task.Run(() => Library.Folder(dir));
        Task ask = whole ?? (Task)reading!;
        // Very many subfolders, or the drive is asleep or gone. The picture from another folder does not stay
        if (await Task.WhenAny(ask, Task.Delay(400)) != ask && ticket == _asked && !_gone)
        {
            if (_pane != null)
                _pane.Busy = true;
            if (Current is not { } old || !Belongs(old))
                ShowNothing(dir, true);
        }
        await ask;
        if (ticket != _asked || _gone)
            return;
        if (_pane != null)
            _pane.Busy = false;
        _reading = false;
        List<MediaItem> list, unread = [];
        if (whole != null)
        {
            (list, _sorts, unread) = whole.Result;
            _order = null;
        }
        else
        {
            (list, _order) = reading!.Result;
            _sorts = null;
            list = [.. list];
        }
        list.RemoveAll(m => _deleted.Contains(m.Path));
        var cur = Current;
        var i = cur == null ? -1 : list.FindIndex(x => Same(x.Path, cur.Path));
        if (i >= 0)
            list[i] = cur!;
        else if (cur != null && Belongs(cur) && File.Exists(cur.Path))
            list.Insert(i = 0, cur);   // in a hidden folder
        if (list.Count == 0)
        {
            ShowNothing(dir, false);
            return;
        }
        _list = list;
        if (i >= 0)
        {
            _i = i;
            MarkStrip();
            if (!_work.ContainsKey(Key(cur!)))
                Preload(1);
        }
        else
            _ = ShowAsync(0, 1);
        FillStrip();
        if (Side)
            ShowPlace();
        if (unread.Count > 0)
            _ = Dates(unread, ct);

        bool Belongs(MediaItem m) => Place.Same(Path.GetDirectoryName(m.Path)!, dir) || whole != null && Place.Inside(m.Path, dir);
    }

    /// <summary>The files are shown already. When their dates are known, some of them get another place.</summary>
    async Task Dates(List<MediaItem> unread, CancellationToken ct)
    {
        if (_pane != null)
            _pane.Busy = true;
        try
        {
            await Task.Run(() => Library.ReadDates(unread, ct), ct);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception e) { Paths.LogError("dates", e); }
        if (ct.IsCancellationRequested || _gone)
            return;
        if (_pane != null)
            _pane.Busy = false;
        var list = Library.Order(_list, _sorts);
        if (Current is not { } cur || list.SequenceEqual(_list))
            return;
        _list = list;
        _i = list.IndexOf(cur);
        FillStrip();
    }

    /// <summary>What was asked for before is not wanted any more.</summary>
    int Ask()
    {
        _scan?.Cancel();
        _scan = null;
        if (_pane != null)
            _pane.Busy = false;
        return ++_asked;
    }

    /// <summary>With the subfolders or without them: the file that is open stays.</summary>
    void Include(bool deep)
    {
        if (deep == _deep || Here is not { } dir)
            return;
        _deep = deep;
        _ = OpenFolder(dir, null);
    }

    /// <summary>The folder of the current file has been read again.</summary>
    void Fresh(TreeFolder f)
    {
        if (_order == null || _reading || Current is not { } c || !Place.Same(Path.GetDirectoryName(c.Path)!, f.Path))
            return;
        List<MediaItem> list = [.. f.Files.Select(x => x.Item)];
        var i = list.FindIndex(x => Same(x.Path, c.Path));
        if (i < 0)
            return;   // the file that is open is gone: it stays until the user goes on
        list[i] = c;
        if (list.SequenceEqual(_list))
            return;
        _list = list;
        _order = f.Sort;
        _i = i;
        FillStrip();
    }

    /// <summary>There is no file to show.</summary>
    void ShowNothing(string dir, bool wait)
    {
        _show++;
        _cts.Cancel();
        _cts = new();
        _anim?.Cancel();
        _anim = null;
        _list = [];
        _i = -1;
        DropWork();
        if (VideoHost.Visibility == Visibility.Visible)
        {
            _video?.Stop();
            VideoHost.Visibility = Visibility.Collapsed;
        }
        Canvas.Visibility = Visibility.Visible;
        Canvas.SetImage(null, 0, 0);
        _folder = dir;
        NameText.Text = _win.Title = Path.GetFileName(dir.TrimEnd('\\')) is { Length: > 0 } n ? n : dir;
        FavIcon.Glyph = "\uEB51";
        ErrorIcon.Glyph = "\uE8B9";
        ErrorText.Text = Tr("No photos or videos here");
        ErrorPanel.Visibility = wait ? Visibility.Collapsed : Visibility.Visible;
        Ring.IsActive = wait;
        ZoomTools.Visibility = Visibility.Visible;
        InfoList.Children.Clear();
        Usable(false);
        FillStrip();
        if (_deep && !wait && Side)
            ShowPlace();
    }

    void Usable(bool on)
    {
        foreach (var b in new Control[] { RotLBtn, RotRBtn, DeleteBtn, CopyBtn, MoreBtn, FavBtn })
            b.IsEnabled = on;
    }

    public void Go(int d, bool wrap = false)
    {
        if (_list.Count == 0)
            return;
        var n = _i + d;
        if (n < 0 || n >= _list.Count)
        {
            if (!wrap)
                return;
            n = (n + _list.Count) % _list.Count;
        }
        if (n != _i)
            _ = ShowAsync(n, d);
    }

    async Task ShowAsync(int i, int dir)
    {
        var ticket = ++_show;
        _cts.Cancel();
        var ct = (_cts = new CancellationTokenSource()).Token;
        _anim?.Cancel();
        _anim = null;
        _i = i;
        DropWork();
        var m = _list[i];
        ErrorPanel.Visibility = Visibility.Collapsed;
        Ring.IsActive = false;
        NameText.Text = m.Name;
        _win.Title = m.Name;
        FavIcon.Glyph = Settings.Current.Favorites.Contains(m.Path) ? "\uEB52" : "\uEB51";
        Usable(true);
        UpdateArrows();
        Status();
        CenterStrip(true);
        MarkStrip();
        PointSide();
        if (_slides.IsEnabled)
        {
            _slides.Stop();
            _slides.Start();
        }

        var player = m.IsVideo || Animator.MayNeedPlayer(m.Path) && await Task.Run(() => Animator.NeedsPlayer(m.Path));
        if (ticket != _show)
            return;
        ZoomTools.Visibility = player ? Visibility.Collapsed : Visibility.Visible;
        RotLBtn.IsEnabled = RotRBtn.IsEnabled = !player;
        WallItem.IsEnabled = PrintItem.IsEnabled = !player;
        if (player)
        {
            Canvas.SetImage(null, 0, 0);
            Canvas.Visibility = Visibility.Collapsed;
            if (_video == null)
            {
                _video = new VideoView();
                _video.FullScreenRequested += () => _win.ToggleFullScreen();
                _video.DoubleClicked += () => Left?.Invoke();
                _video.Ended += () => { if (_slides.IsEnabled) Go(1, true); };
                VideoHost.Children.Add(_video);
            }
            VideoHost.Visibility = Visibility.Visible;
            VideoHost.UpdateLayout();
            _video.LiftBar(_full);
            _video.Play(m.Path, !m.IsVideo, _slides.IsEnabled);
            _ = Info(m, ct);
            // From a slow disk it takes a while, and that is to be seen
            if (await Task.WhenAny(_video.Shown, Task.Delay(350)) is var first && ticket == _show && first != _video.Shown)
            {
                Ring.IsActive = true;
                await _video.Shown;
                if (ticket == _show)
                    Ring.IsActive = false;
            }
            return;
        }
        if (VideoHost.Visibility == Visibility.Visible)
        {
            _video?.Stop();
            VideoHost.Visibility = Visibility.Collapsed;
        }
        Canvas.Visibility = Visibility.Visible;

        try
        {
            if (Find(m) is { } hit)
            {
                Canvas.SetImage(hit.Bmp, hit.W, hit.H);
                m.Width = hit.W;
                m.Height = hit.H;
            }
            else
            {
                // The thumbnail appears instantly and is replaced by the full picture.
                var full = Decode(m, true);
                Thumb? t = null;
                if (!full.IsCompleted)
                {
                    var saved = Task.Run(() => Cache.GetThumb(Cache.Key(m)));
                    if (await Task.WhenAny(full, saved) == saved)
                        t = await saved;
                }
                if (ticket != _show)
                    return;
                if (t != null && !full.IsCompleted)
                {
                    using var ms = new MemoryStream(t.Data);
                    var small = await CanvasBitmap.LoadAsync(CanvasDevice.GetSharedDevice(), ms.AsRandomAccessStream());
                    if (ticket != _show)
                        return;
                    if (!full.IsCompleted)
                        Canvas.SetImage(small, t.Width, t.Height);
                    else
                        t = null;
                }
                else
                    t = null;
                _ = Task.Delay(350, ct).ContinueWith(_ =>
                {
                    if (ticket == _show && !full.IsCompleted)
                        Ring.IsActive = true;
                }, ct, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.FromCurrentSynchronizationContext());
                var r = await full;
                if (ticket != _show)
                    return;
                Ring.IsActive = false;
                Canvas.SetImage(r.Bmp, r.W, r.H, t != null);
                m.Width = r.W;
                m.Height = r.H;
            }
            Status();
            _ = Info(m, ct);
            _ = Animate(m, ticket, ct);
            Preload(dir);
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (ticket != _show)
                return;
            Ring.IsActive = false;
            Canvas.SetImage(null, 0, 0);
            if (!File.Exists(m.Path))
                ErrorText.Text = Tr("The file has been deleted or moved");
            else
            {
                ErrorText.Text = Tr("Can’t open this file. It may be damaged, or the format is not supported.");
                Paths.LogError(m.Path, e);
            }
            ErrorIcon.Glyph = "\uE7BA";
            ErrorPanel.Visibility = Visibility.Visible;
        }
    }

    static string Key(MediaItem m) => $"{m.Path}|{m.Modified.Ticks}";

    Ready? Find(MediaItem m)
    {
        for (var n = _ready.First; n != null; n = n.Next)
            if (n.Value.key == Key(m))
            {
                _ready.Remove(n);
                _ready.AddFirst(n);
                return n.Value.r;
            }
        return null;
    }

    /// <summary>A picture that is being decoded already, as a neighbour of the last one, is not started again.</summary>
    Task<Ready> Decode(MediaItem m, bool now = false)
    {
        if (Find(m) is { } hit)
            return Task.FromResult(hit);
        var key = Key(m);
        if (!_work.TryGetValue(key, out var w))
        {
            w = new Work();
            if (now)
                w.Hurry.SetResult();
            w.Task = Decode(m, key, w);
            if (!w.Task.IsCompleted)
                _work[key] = w;
        }
        else if (now)
            w.Hurry.TrySetResult();
        return w.Task;
    }

    async Task<Ready> Decode(MediaItem m, string key, Work work)
    {
        var ct = work.Stop.Token;
        try
        {
            Ready r;
            if (Interlocked.Exchange(ref Program.Prefetch, null) is { } p && string.Equals(Program.PrefetchPath, m.Path, StringComparison.OrdinalIgnoreCase))
            {
                var (b, d) = await p;
                r = new Ready(b, d.FullWidth, d.FullHeight, (long)d.Width * d.Height * 4);
            }
            else
                r = await Task.Run(async () =>
                {
                    var place = Decoders.WaitAsync(ct);
                    var queued = await Task.WhenAny(place, work.Hurry.Task) == place;
                    if (queued)
                        await place;
                    else
                        _ = place.ContinueWith(_ => Decoders.Release(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
                    try
                    {
                        var d = ImageLoader.Load(m.Path, 0, ct);
                        ct.ThrowIfCancellationRequested();
                        return new Ready(ImageLoader.Upload(d), d.FullWidth, d.FullHeight, (long)d.Width * d.Height * 4);
                    }
                    finally { if (queued) Decoders.Release(); }
                }, ct);
            if (_gone)
            {
                r.Bmp.Dispose();
                throw new OperationCanceledException();
            }
            _ready.AddFirst((key, r));
            // The current picture and two neighbours on each side, within 300 MB of video memory.
            long sum = 0;
            var k = 0;
            for (var n = _ready.First; n != null;)
            {
                var next = n.Next;
                sum += n.Value.r.Bytes;
                if (++k > 2 && (sum > 300_000_000 || k > 5))
                {
                    _ready.Remove(n);
                    // Without this the driver keeps the memory of closed pictures, up to gigabytes of it
                    if (n.Value.r.Bmp != Canvas.Image && (Current is not { } c || n.Value.key != Key(c)))
                    {
                        n.Value.r.Bmp.Dispose();
                        if (++_closed % 4 == 0)
                            _ = Task.Run(Trim);
                    }
                }
                n = next;
            }
            return r;
        }
        finally
        {
            if (_work.TryGetValue(key, out var w) && w == work)
                _work.Remove(key);
            if (_work.Count == 0)
                _ = Tidy();
        }
    }

    int _closed;
    static void Trim()
    {
        try
        {
            CanvasDevice.GetSharedDevice().Trim();
        }
        catch { }
    }

    /// <summary>When everything around is ready and nobody is flipping, the memory used for decoding goes back to Windows.</summary>
    async Task Tidy()
    {
        var ticket = _show;
        await Task.Delay(1500);
        if (ticket == _show && _work.Count == 0)
            await Task.Run(() =>
            {
                GC.Collect(2, GCCollectionMode.Aggressive, true, true);
                Trim();
            });
    }

    void Preload(int dir)
    {
        // Two ahead, one back. Of huge pictures only the nearest ones, and of those over 75 megapixels only the next one.
        var near = new[] { dir, -dir, 2 * dir }.Select(d => _i + d).Where(n => n >= 0 && n < _list.Count && !_list[n].IsVideo && !_list[n].Offline).Select(n => _list[n]);
        if (Current is { } c && _ready.FirstOrDefault(x => x.key == Key(c)).r is { Bytes: > 80_000_000 } r)
            near = near.Take(r.Bytes > 300_000_000 ? 1 : 2);
        foreach (var m in near)
            if (Find(m) == null)
                _ = Decode(m).ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
    }

    /// <summary>Stops decoding what is no longer next to the current picture.</summary>
    void DropWork()
    {
        var keep = Enumerable.Range(_i - 2, 5).Where(n => n >= 0 && n < _list.Count).Select(n => Key(_list[n])).ToHashSet();
        foreach (var (key, w) in _work.ToList())
            if (!keep.Contains(key))
            {
                _work.Remove(key);
                w.Stop.Cancel();
            }
    }

    async Task Animate(MediaItem m, int ticket, CancellationToken ct)
    {
        var a = await Task.Run(() => Animator.TryOpen(m.Path, ct));
        if (a == null)
            return;
        if (ticket != _show)
        {
            a.Dispose();
            return;
        }
        var cts = _anim = new CancellationTokenSource();
        try
        {
            var first = true;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var due = 0.0;
            while (!cts.IsCancellationRequested && ticket == _show)
            {
                var (px, delay) = await Task.Run(a.Next);
                var wait = due - clock.Elapsed.TotalMilliseconds;
                if (wait > 1)
                    await Task.Delay((int)wait, cts.Token);
                else
                    due = clock.Elapsed.TotalMilliseconds;
                if (ticket != _show)
                    break;
                // A separate bitmap: the cached first frame must stay intact.
                if (first)
                {
                    Canvas.SetImage(CanvasBitmap.CreateFromBytes(CanvasDevice.GetSharedDevice(), px, a.Width, a.Height, Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized), a.Width, a.Height, true);
                    first = false;
                }
                else
                    Canvas.SetPixels(px);
                due += delay.TotalMilliseconds;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Paths.LogError("animation", e); }
        finally { a.Dispose(); }
    }

    void Status()
    {
        if (Current is not { } m)
        {
            StatusText.Text = "";
            return;
        }
        var s = new List<string>();
        if (m.Width > 0)
            s.Add($"{m.Width} × {m.Height}");
        s.Add(SizeText(m.Size));
        if (_list.Count > 1)
            s.Add(Tr("{0} of {1}", _i + 1, _list.Count));
        StatusText.Text = string.Join("   |   ", s);
    }

    public static string SizeText(long b) => b < 1024 ? $"{b} {Tr("B")}" : b < 1 << 20 ? $"{b / 1024.0:0} {Tr("KB")}" : b < 1L << 30 ? $"{b / 1048576.0:0.0} {Tr("MB")}" : $"{b / 1073741824.0:0.00} {Tr("GB")}";

    async Task Info(MediaItem m, CancellationToken ct)
    {
        InfoPane.Visibility = InfoBtn.IsChecked == true && !_full ? Visibility.Visible : Visibility.Collapsed;
        if (InfoPane.Visibility == Visibility.Collapsed)
            return;
        var more = await Task.Run(() =>
        {
            if (!m.Read && !m.Offline)
                MetaReader.Fill(m);
            return MetaReader.Details(m.Path);
        });
        if (ct.IsCancellationRequested || Current != m)
            return;
        Show();
        if (!m.IsVideo || _video is not { } video)
            return;
        // The rest is known when the video plays
        await video.Shown;
        await Task.Delay(400);
        if (ct.IsCancellationRequested || Current != m || video.Path != m.Path)
            return;
        var inside = await video.Details();
        if (ct.IsCancellationRequested || Current != m || inside.Count == 0)
            return;
        more.InsertRange(0, inside);
        Show();

        void Add(string label, string value, Action? click = null)
        {
            var p = new StackPanel { Spacing = 2 };
            p.Children.Add(new TextBlock { Text = label, Style = App.Look("Label") });
            if (click == null)
                p.Children.Add(new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            else
            {
                var b = new HyperlinkButton { Content = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap }, Padding = new(0) };
                b.Click += (_, _) => click();
                p.Children.Add(b);
            }
            InfoList.Children.Add(p);
        }
        void Show()
        {
            InfoList.Children.Clear();
            Add(Tr("File name"), m.Name);
            static string When(DateTime d) => d.ToString("d MMMM yyyy, HH:mm", Culture);
            if (m.Taken is { } taken)
                Add(Tr("Date taken"), When(taken));
            if (MetaReader.DateFromName(m.Name) is { } named && (m.Taken == null || When(named) != When(m.Taken.Value)))
                Add(Tr("Date in the file name"), named.TimeOfDay == TimeSpan.Zero ? named.ToString("d MMMM yyyy", Culture) : When(named));
            if (m.Taken == null || When(m.Modified) != When(m.Taken.Value))
                Add(Tr("Date modified"), When(m.Modified));
            if (m.Width > 0)
                Add(Tr("Size"), $"{m.Width} × {m.Height}  ·  {(double)m.Width * m.Height / 1e6:0.0} {Tr("MP")}  ·  {SizeText(m.Size)}");
            else
                Add(Tr("Size"), SizeText(m.Size));
            foreach (var (l, v) in more)
                Add(l, v, l == Tr("Location") ? () => Shell.OpenUri("https://www.openstreetmap.org/?mlat=" + v.Replace(", ", "&mlon=") + "#map=15/" + v.Replace(", ", "/")) : null);
            Add(Tr("Folder"), Path.GetDirectoryName(m.Path)!, () => Shell.Reveal(m.Path));
            Status();
        }
    }

    // ---- filmstrip ----

    const double StripItem = 60;

    void FillStrip()
    {
        Strip.ItemsSource = _list;
        StripVisible();
        FillSide();
        UpdateArrows();
        Status();
        DispatcherQueue.TryEnqueue(() => CenterStrip(false));
    }

    void StripVisible() => StripRow.Visibility = StripBtn.IsChecked == true && _list.Count > 1 && !_full ? Visibility.Visible : Visibility.Collapsed;

    void CenterStrip(bool animate)
    {
        if (StripRow.Visibility == Visibility.Collapsed || _i < 0)
            return;
        var pad = Math.Max(0, StripScroll.ActualWidth / 2 - StripItem / 2);
        if (Strip.Margin.Left != pad)
        {
            Strip.Margin = new(pad, 0, pad, 0);
            StripScroll.UpdateLayout();
        }
        StripScroll.ChangeView(_i * (StripItem + 4), null, null, !animate);
    }

    readonly HashSet<StripCell> _cells = [];   // that are in use. To ask the list for each file takes a second with tens of thousands of them

    void MarkStrip()
    {
        foreach (var c in _cells)
            c.Mark(c.Item == Current);
    }

    sealed partial class StripCell : UserControl
    {
        readonly Border _b = new() { CornerRadius = new(6), Width = StripItem, Height = StripItem };
        readonly Image _img = new() { Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        readonly FontIcon _play = new() { Glyph = "\uF5B0", FontSize = 14, IsHitTestVisible = false, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) };
        readonly Border _frame = new() { CornerRadius = new(6), IsHitTestVisible = false, BorderThickness = new(2) };
        CancellationTokenSource? _cts;
        public MediaItem? Item;
        public StripCell()
        {
            IsTabStop = false;
            _b.Child = _img;
            _b.Style = App.Look("Tile");
            var g = new Grid();
            g.Children.Add(_b);
            g.Children.Add(_play);
            g.Children.Add(_frame);
            Content = g;
        }
        public void Mark(bool on)
        {
            _frame.Style = on ? App.Look("SelectedFrame") : null;
            _b.Opacity = on ? 1 : 0.75;
        }
        public async void Bind(MediaItem m, bool on)
        {
            Item = m;
            Mark(on);
            _play.Visibility = m.IsVideo ? Visibility.Visible : Visibility.Collapsed;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, m.Name);
            var cts = _cts = new CancellationTokenSource();
            try
            {
                var i = await ThumbService.GetAsync(m, cts.Token, ThumbService.For(StripItem * (XamlRoot?.RasterizationScale ?? 1)));
                if (Item == m && !cts.IsCancellationRequested)
                    _img.Source = i;
            }
            catch (Exception e) { Paths.LogError("strip", e); }
        }
        public void Unbind()
        {
            _cts?.Cancel();
            _img.Source = null;
            Item = null;
        }
    }

    sealed partial class StripFactory(ViewerView v) : IElementFactory
    {
        readonly Stack<StripCell> _pool = new();
        public UIElement GetElement(ElementFactoryGetArgs a)
        {
            StripCell c;
            if (_pool.Count > 0)
                c = _pool.Pop();
            else
            {
                c = new();
                c.Tapped += (s, e) =>
                {
                    var i = v._list.IndexOf(((StripCell)s).Item!);
                    if (i >= 0 && i != v._i)
                        _ = v.ShowAsync(i, Math.Sign(i - v._i));
                };
            }
            c.Bind((MediaItem)a.Data, v.Current == a.Data);
            v._cells.Add(c);
            return c;
        }
        public void RecycleElement(ElementFactoryRecycleArgs a)
        {
            if (a.Element is StripCell c)
            {
                c.Unbind();
                v._cells.Remove(c);
                _pool.Push(c);
            }
        }
    }

    // ---- sidebar ----

    SidePane? _pane;
    ISide? _side;
    readonly DispatcherTimer _follow = new() { Interval = TimeSpan.FromMilliseconds(200) };
    bool _sideReady, _reading;
    int _asked;
    string? _folder;
    (SortBy by, bool desc)? _order;   // null: not the files of one folder
    bool _deep;                       // the files of the folder and of all its subfolders
    Dictionary<string, (SortBy by, bool desc)>? _sorts;   // of these folders, when the files are listed as in the tree
    CancellationTokenSource? _scan;
    readonly HashSet<string> _deleted = new(StringComparer.OrdinalIgnoreCase);   // while the files are being read

    /// <summary>Chosen in the sidebar, if anything was, or the one that is open with its subfolders.</summary>
    public string? Folder => _folder;
    public bool Deep => _deep;
    /// <summary>The folder to go to from here.</summary>
    public string? Back => Here ?? Path.GetDirectoryName(_solo);
    public void DriveChanged(string path, bool there) => _side?.DriveChanged(path, there);
    bool Side => _side != null && SideHost.Visibility == Visibility.Visible;

    /// <summary>The first picture does not wait for the sidebar, but it keeps the place for it.</summary>
    async Task StartSide(MediaItem m)
    {
        await Task.WhenAny(Canvas.Drawn, Task.Delay(m.IsVideo ? 100 : 700));
        if (_gone)
            return;
        _sideReady = true;
        SideVisible();
    }

    void SideVisible()
    {
        var on = SideBtn.IsChecked == true && !_full;
        SideHost.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (!on)
            return;
        FitSide();
        if (!_sideReady)
            return;
        if (_side == null)
        {
            var pane = _pane = new SidePane { Deep = _deep };
            _side = pane.Inside;
            _side.Include(_deep ? _folder : null);
            pane.DeepAsked += Include;
            _side.FolderPicked += (p, files) => _ = OpenFolder(p, files);
            _side.Opened += Open;
            _side.Refreshed += Fresh;
            _side.MenuAsked += (m, f, e, p) =>
            {
                Open(m, f);
                MoreMenu.ShowAt(e, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = p });
            };
            pane.Stretched += by =>
            {
                Settings.Current.SideWidth = Math.Clamp(SideHost.ActualWidth + by, 200, 600);
                FitSide();
            };
            SideHost.Children.Add(pane);
        }
        FillSide();
        if (!_reading)
            ShowPlace();
    }

    /// <summary>Something has to be left for the picture.</summary>
    void FitSide()
    {
        var room = ActualWidth == 0 ? 600 : ActualWidth - (InfoBtn.IsChecked == true ? 328 : 0) - 240;
        SideHost.Width = Math.Clamp(Settings.Current.SideWidth, 200, Math.Clamp(room, 200, 600));
    }

    /// <summary>The folder of the current file, or the one without files.</summary>
    string? Here => Current is { } m ? Path.GetDirectoryName(m.Path) : _folder;

    void FillSide()
    {
        if (!Side)
            return;
        _side!.SetFiles(_order != null && !_reading ? Here : null, _list, _order ?? default);
        _side.Point(_i, Current);
    }
    /// <summary>The folders follow a little later: a list from the gallery can go to another one with every file.</summary>
    void PointSide()
    {
        if (!Side)
            return;
        _side!.Point(_i, Current);
        _follow.Stop();
        _follow.Start();
    }
    void ShowPlace()
    {
        if (Here is { } dir)
            _side!.ShowPlace(dir, Current);
    }

    /// <summary>A click in the sidebar.</summary>
    /// <param name="folder">The files are flipped through as they are in this folder. Null: the list stays the same.</param>
    void Open(MediaItem m, TreeFolder? folder)
    {
        if (_deep)
        {
            OpenDeep(m, folder);
            return;
        }
        var waited = _reading && _folder != null;
        if (waited || folder != null)
        {
            Ask();
            _reading = false;
        }   // a folder that is still being read is not wanted any more
        if (folder == null)
        {
            if (waited && Current is { } c)
            {
                _folder = Path.GetDirectoryName(c.Path);
                ShowPlace();
            }
            Go(_list.FindIndex(x => Same(x.Path, m.Path)));
            return;
        }
        _folder = folder.Path;
        // The sidebar may have read the folder later than the viewer
        if (_order != null && _list.Count == folder.Files.Count && _list.Zip(folder.Files).All(x => Same(x.First.Path, x.Second.Item.Path)))
        {
            Go(_list.FindIndex(x => Same(x.Path, m.Path)));
            return;
        }
        List<MediaItem> list = [.. folder.Files.Select(x => x.Item)];
        var i = list.FindIndex(x => Same(x.Path, m.Path));
        if (i < 0)
        {
            list = [m];
            i = 0;
        }
        var cur = Current;
        _list = list;
        _order = folder.Sort;
        if (cur != null && Same(cur.Path, m.Path))
        {
            list[i] = cur;
            _i = i;
            MarkStrip();
        }
        else
            _ = ShowAsync(i, 1);
        FillStrip();

        void Go(int n)
        {
            if (n >= 0 && n != _i)
                _ = ShowAsync(n, Math.Sign(n - _i));
        }
    }

    /// <summary>The same with the subfolders. A file from elsewhere opens at once, and then its folder is the one that is shown.</summary>
    void OpenDeep(MediaItem m, TreeFolder? folder)
    {
        var inside = _folder != null && Place.Inside(m.Path, _folder);
        var n = _list.FindIndex(x => Same(x.Path, m.Path));
        var known = n >= 0;
        if (known)
        {
            if (n != _i)
                _ = ShowAsync(n, Math.Sign(n - _i));
        }
        else
        {
            _list = folder == null ? [m] : [.. folder.Files.Select(x => x.Item)];
            _order = null;
            _sorts = null;
            n = _list.FindIndex(x => Same(x.Path, m.Path));
            if (n < 0)
            {
                _list = [m];
                n = 0;
            }
            _ = ShowAsync(n, 1);
        }
        if (known && inside)
            return;
        if (!inside || !_reading)
            _ = OpenFolder(inside ? _folder! : Path.GetDirectoryName(m.Path)!, null);   // or a file that has come since then
        FillStrip();
    }

    // ---- input ----

    static bool Down(VirtualKey k) => InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(CoreVirtualKeyStates.Down);

    void OnWheel(object s, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(Canvas);
        var d = p.Properties.MouseWheelDelta;
        e.Handled = true;
        if (d == 0)
            return;
        var video = VideoHost.Visibility == Visibility.Visible;
        // Through the magnifier the same place of the next picture is seen
        if (Canvas.Held)
        {
            if (Down(VirtualKey.Shift))
                Canvas.MagnifyBy(Math.Pow(1.25, d / 120.0));
            else
                Flip(d);
        }
        else if (Settings.Current.WheelFlips != Down(VirtualKey.Control))
            Flip(d);
        else if (video)
            _video?.VolumeBy(d > 0 ? 5 : -5);
        else
            Canvas.ZoomBy(Math.Pow(1.25, d / 120.0), p.Position);
    }

    int _turned;

    /// <summary>A file for a click of the wheel. A touchpad sends many small parts of a click.</summary>
    void Flip(int delta)
    {
        if (Math.Sign(delta) != Math.Sign(_turned))
            _turned = 0;
        for (_turned += delta; Math.Abs(_turned) >= 120; _turned -= 120 * Math.Sign(_turned))
            Go(_turned > 0 ? -1 : 1);
    }

    void OnMove(PointerRoutedEventArgs e)
    {
        if (Canvas.Held)
        {
            PrevBtn.Opacity = NextBtn.Opacity = 0;
            return;
        }
        var x = e.GetCurrentPoint(Stage).Position.X;
        var w = Stage.ActualWidth;
        var zone = Math.Min(180, w / 3);
        PrevBtn.Opacity = x < zone && PrevBtn.IsEnabled ? 1 : 0;
        NextBtn.Opacity = x > w - zone && NextBtn.IsEnabled ? 1 : 0;
    }

    void UpdateArrows()
    {
        PrevBtn.IsEnabled = _i > 0;
        NextBtn.IsEnabled = _i < _list.Count - 1;
        if (!PrevBtn.IsEnabled)
            PrevBtn.Opacity = 0;
        if (!NextBtn.IsEnabled)
            NextBtn.Opacity = 0;
    }

    void OnKey(object s, KeyRoutedEventArgs e)
    {
        bool ctrl = Down(VirtualKey.Control), shift = Down(VirtualKey.Shift), video = VideoHost.Visibility == Visibility.Visible;
        if (Down(VirtualKey.Menu) && e.Key != VirtualKey.Enter)
            return;
        e.Handled = true;
        switch (e.Key)
        {
            case VirtualKey.Left when ctrl && video:
                _video?.SeekBy(-5);
                break;
            case VirtualKey.Right when ctrl && video:
                _video?.SeekBy(5);
                break;
            case VirtualKey.Left or VirtualKey.PageUp:
                Go(-1);
                break;
            case VirtualKey.Right or VirtualKey.PageDown:
                Go(1);
                break;
            case VirtualKey.Up when video:
                _video?.VolumeBy(5);
                break;
            case VirtualKey.Down when video:
                _video?.VolumeBy(-5);
                break;
            case VirtualKey.Up:
                Canvas.ZoomBy(1.25);
                break;
            case VirtualKey.Down:
                Canvas.ZoomBy(0.8);
                break;
            case VirtualKey.Home:
                if (_list.Count > 0)
                    Go(-_i);
                break;
            case VirtualKey.End:
                if (_list.Count > 0)
                    Go(_list.Count - 1 - _i);
                break;
            case VirtualKey.Space:
                if (video)
                    _video?.TogglePlay();
                else
                    Go(1);
                break;
            case VirtualKey.M when video:
                _video?.ToggleMute();
                break;
            case VirtualKey.Escape:
                if (_full)
                    _win.ToggleFullScreen();
                else
                    BackRequested?.Invoke();
                break;
            case VirtualKey.F11:
                _win.ToggleFullScreen();
                break;
            case VirtualKey.Enter:
                _win.ToggleFullScreen();
                break;
            case VirtualKey.F5:
                SlideShow();
                break;
            case VirtualKey.Delete:
                _ = Delete();
                break;
            case VirtualKey.C when ctrl:
                Copy_Click(this, null!);
                break;
            case VirtualKey.P when ctrl:
                Command("print");
                break;
            case VirtualKey.R when ctrl:
                Rotate(!shift);
                break;
            case VirtualKey.Number0 or VirtualKey.NumberPad0 when ctrl:
                Canvas.Fit();
                break;
            case VirtualKey.Number1 or VirtualKey.NumberPad1 when ctrl:
                Canvas.ZoomTo(1);
                break;
            case VirtualKey.Add or (VirtualKey)187:
                Canvas.ZoomBy(1.25);
                break;
            case VirtualKey.Subtract or (VirtualKey)189:
                Canvas.ZoomBy(0.8);
                break;
            case VirtualKey.F when !ctrl:
                StripBtn.IsChecked = StripBtn.IsChecked != true;
                Strip_Click(this, null!);
                break;
            case VirtualKey.B when !ctrl:
                SideBtn.IsChecked = SideBtn.IsChecked != true;
                Side_Click(this, null!);
                break;
            case VirtualKey.F2 when shift:
                _ = Rename();
                break;
            case VirtualKey.I:
                InfoBtn.IsChecked = InfoBtn.IsChecked != true;
                Info_Click(this, null!);
                break;
            default:
                e.Handled = false;
                break;
        }
    }

    // ---- commands ----

    void OnZoom()
    {
        ZoomText.Text = $"{Canvas.Zoom * 100:0}%";
        _slider = true;
        ZoomSlider.Value = Math.Log2(Math.Max(0.01, Canvas.Zoom));
        _slider = false;
    }

    void Rotate(bool cw)
    {
        if (Current is not { } m || !Canvas.HasImage || !RotRBtn.IsEnabled)
            return;
        Canvas.Rotate(cw);
        var path = m.Path;
        Task.Run(() => JpegRotate.Rotate(path, cw)).ContinueWith(t =>
        {
            if (t.Result != Turned.Saved)
            {
                Say(t.Result switch
                {
                    Turned.Format => Tr("Rotated on screen only: this format can’t be saved without quality loss"),
                    Turned.ReadOnly => Tr("Rotated on screen only: the file is read-only"),
                    Turned.NoPlace => Tr("Rotated on screen only: the rotation tag can’t be written into this file"),
                    _ => Tr("Rotated on screen only: the file could not be written")
                });
                return;
            }
            if (MediaItem.FromFile(path) is not { } f)
                return;
            m.Size = f.Size;
            m.Modified = f.Modified;
            (m.Width, m.Height) = (m.Height, m.Width);
            if (Current == m)
                Status();
            var i = _list.IndexOf(m);
            if (i >= 0 && Strip.TryGetElement(i) is StripCell c)
                c.Bind(m, i == _i);
            _side?.Changed(m);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    async Task Delete()
    {
        if (Current is not { } m)
            return;
        if (Settings.Current.ConfirmDelete && !await _win.Confirm(Tr("Delete this file?"), Tr("“{0}” will be moved to the Recycle Bin.", m.Name), Tr("Delete")))
        {
            Focus(FocusState.Programmatic);
            return;
        }
        var playing = VideoHost.Visibility == Visibility.Visible;
        if (playing)
        {
            _video?.Stop();
            await Task.Delay(150);
        }
        try
        {
            await _win.DeleteFiles([m.Path]);
        }
        catch (Exception e) { Paths.LogError("delete", e); }
        Focus(FocusState.Programmatic);
        // The folder may have been read again meanwhile, so look for the path, not for the object.
        var i = _list.FindIndex(x => string.Equals(x.Path, m.Path, StringComparison.OrdinalIgnoreCase));
        if (File.Exists(m.Path))
        {
            Say(Tr("The file was not deleted"));
            if (playing && Current == m)
                await ShowAsync(_i, 1);
            return;
        }
        if (i < 0)
            return;
        _list = [.. _list];
        _list.RemoveAt(i);
        _deleted.Add(m.Path);
        Deleted?.Invoke([m.Path]);
        _side?.Gone(m.Path);
        if (_list.Count == 0)
        {
            if (Side && (_order != null || _deep))
                ShowNothing(_deep ? _folder! : Path.GetDirectoryName(m.Path)!, false);
            else
                BackRequested?.Invoke();
            return;
        }
        FillStrip();
        await ShowAsync(Math.Min(i, _list.Count - 1), 1);
    }

    /// <summary>The batch rename for the folder of this file.</summary>
    async Task Rename()
    {
        if (Current is not { } m)
            return;
        _slides.Stop();
        var dir = Path.GetDirectoryName(m.Path)!;
        var all = _list;
        if (_order == null || _list.Any(x => !string.Equals(Path.GetDirectoryName(x.Path), dir, StringComparison.OrdinalIgnoreCase)))
        {
            all = (await Task.Run(() => Library.Folder(dir))).files;
            MediaItem.Keep(all, _list);
            if (_gone || Current != m)
                return;
        }
        var again = false;
        List<(string, IReadOnlyList<MediaItem>)> scopes = all.Count > 1 ? [(Tr("All files in the folder ({0:N0})", all.Count), all), (Tr("Only this file"), [m])] : [(m.Name, [m])];
        if (_deep && _list.Count > all.Count)
            scopes.Insert(1, (Tr("With all subfolders ({0:N0})", _list.Count), _list));
        await _win.BatchRename(scopes, async () =>
        {
            // What is open cannot be renamed
            var playing = VideoHost.Visibility == Visibility.Visible;
            again |= playing || _anim != null;
            if (playing)
                _video?.Stop();
            _anim?.Cancel();
            _anim = null;
            await Task.WhenAny(Task.WhenAll(_work.Values.Select(w => w.Task)), Task.Delay(3000));
            if (again)
                await Task.Delay(150);
        });
        if (_gone)
            return;
        Focus(FocusState.Programmatic);
        if (again && Current != null)
            await ShowAsync(_i, 1);
    }

    /// <param name="now">The files under their new names, by the old paths.</param>
    public void OnRenamed(IReadOnlyDictionary<string, MediaItem> now)
    {
        var cur = Current is { } c ? now.GetValueOrDefault(c.Path, c) : null;
        _list = [.. _list.Select(m => now.GetValueOrDefault(m.Path, m))];
        if (_order is { by: SortBy.Name or SortBy.Type } o)
            FileScan.Sort(_list, o.by, o.desc);
        else if (_deep)
            _list = Library.Order(_list, _sorts);
        _side?.Renamed(now);
        if (cur == null)
            return;
        _i = _list.IndexOf(cur);
        NameText.Text = _win.Title = cur.Name;
        FillStrip();
        _ = Info(cur, _cts.Token);
        if (_deep && _reading)
            _ = OpenFolder(_folder!, null);   // the old names have been read already
    }

    public void Say(string s)
    {
        ToastText.Text = s;
        Toast.Opacity = 1;
        _toast.Stop();
        _toast.Start();
    }

    void SlideShow()
    {
        if (_slides.IsEnabled)
        {
            _slides.Stop();
            if (_full)
                _win.ToggleFullScreen();
            return;
        }
        if (_list.Count == 0)
            return;
        if (!_full)
            _win.ToggleFullScreen();
        _slides.Start();
        if (Current?.IsVideo == true)
            _video?.PlayOnce();
    }

    async void Command(string c)
    {
        if (Current is not { } m)
            return;
        switch (c)
        {
            case "openwith":
                Shell.OpenWith(m.Path);
                break;
            case "reveal":
                Shell.Reveal(m.Path);
                break;
            case "path":
                var d = new Windows.ApplicationModel.DataTransfer.DataPackage();
                d.SetText(m.Path);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(d);
                Say(Tr("Path copied"));
                break;
            case "slideshow":
                SlideShow();
                break;
            case "batch":
                await Rename();
                break;
            case "print":
                if (!Shell.Verb(m.Path, "print"))
                    Say(Tr("Windows can’t print this format"));
                break;
            case "properties":
                Shell.Properties(_win.Hwnd, m.Path);
                break;
            case "wallpaper":
                // Windows accepts only common formats, so others are saved as JPEG in our folder.
                var ext = Path.GetExtension(m.Path).ToLowerInvariant();
                var p = m.Path;
                if (ext is not (".jpg" or ".jpeg" or ".png" or ".bmp"))
                {
                    p = Path.Combine(Paths.Data, "wallpaper.jpg");
                    await Task.Run(() =>
                    {
                        var i = ImageLoader.Load(m.Path);
                        File.WriteAllBytes(p, ImageLoader.Encode(i.Pixels, i.Width, i.Height));
                    });
                }
                Say(Shell.SetWallpaper(p) ? Tr("Desktop background changed") : Tr("Windows did not change the desktop background"));
                break;
        }
    }

    void Menu_Click(object s, RoutedEventArgs e) => Command((string)((FrameworkElement)s).Tag);
    void ZoomMenu_Click(object s, RoutedEventArgs e)
    {
        var z = double.Parse((string)((FrameworkElement)s).Tag, System.Globalization.CultureInfo.InvariantCulture);
        if (z == 0)
            Canvas.Fit();
        else
            Canvas.ZoomTo(z);
    }
    void Prev_Click(object s, RoutedEventArgs e) => Go(-1);
    void Next_Click(object s, RoutedEventArgs e) => Go(1);
    void RotateL_Click(object s, RoutedEventArgs e) => Rotate(false);
    void RotateR_Click(object s, RoutedEventArgs e) => Rotate(true);
    void Delete_Click(object s, RoutedEventArgs e) => _ = Delete();
    void Fit_Click(object s, RoutedEventArgs e) => Canvas.Fit();
    void ZoomIn_Click(object s, RoutedEventArgs e) => Canvas.ZoomBy(1.25);
    void ZoomOut_Click(object s, RoutedEventArgs e) => Canvas.ZoomBy(0.8);
    void Full_Click(object s, RoutedEventArgs e) => _win.ToggleFullScreen();
    void HideStrip_Click(object s, RoutedEventArgs e)
    {
        StripBtn.IsChecked = false;
        Strip_Click(s, e);
    }
    void StripMenu_Click(object s, RoutedEventArgs e)
    {
        StripBtn.IsChecked = StripItemMenu.IsChecked;
        Strip_Click(s, e);
    }
    void Strip_Click(object s, RoutedEventArgs e)
    {
        Settings.Current.ShowFilmstrip = StripBtn.IsChecked == true;
        StripVisible();
        DispatcherQueue.TryEnqueue(() => CenterStrip(false));
    }
    void SideMenu_Click(object s, RoutedEventArgs e)
    {
        SideBtn.IsChecked = SideItemMenu.IsChecked;
        Side_Click(s, e);
    }
    void Side_Click(object s, RoutedEventArgs e)
    {
        Settings.Current.ShowSidebar = SideBtn.IsChecked == true;
        SideVisible();
    }
    void Info_Click(object s, RoutedEventArgs e)
    {
        Settings.Current.ShowInfo = InfoBtn.IsChecked == true;
        if (Current is { } m)
            _ = Info(m, _cts.Token);
        FitSide();
    }
    void InfoClose_Click(object s, RoutedEventArgs e)
    {
        InfoBtn.IsChecked = false;
        Info_Click(s, e);
    }
    void Gallery_Click(object s, RoutedEventArgs e)
    {
        if (Standalone)
            _win.ShowShell();
        else
            BackRequested?.Invoke();
    }
    async void Copy_Click(object s, RoutedEventArgs e)
    {
        if (Current is { } m)
        {
            try
            {
                await Shell.CopyToClipboard([m.Path]);
                Say(Tr("Copied"));
            }
            catch { Say(Tr("The clipboard is in use by another app")); }
        }
    }
    void Fav_Click(object s, RoutedEventArgs e)
    {
        if (Current is not { } m)
            return;
        var f = Settings.Current.Favorites;
        if (!f.Remove(m.Path))
            f.Add(m.Path);
        FavIcon.Glyph = f.Contains(m.Path) ? "\uEB52" : "\uEB51";
        Settings.Current.Save();
        _side?.Changed(m);
    }

    // ---- full screen ----

    public void SetFull(bool on)
    {
        _full = on;
        FullIcon.Glyph = on ? "\uE73F" : "\uE740";
        Grid.SetRow(Stage, on ? 0 : 1);
        Grid.SetRowSpan(Stage, on ? 4 : 1);
        Grid.SetColumn(Stage, on ? 0 : 1);
        Grid.SetColumnSpan(Stage, on ? 3 : 1);
        Root.Background = new SolidColorBrush(on ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.Transparent);
        RequestedTheme = on ? ElementTheme.Dark : ElementTheme.Default;
        Brush? bar = on ? new SolidColorBrush(Windows.UI.Color.FromArgb(225, 32, 32, 32)) : null;
        Top.Background = bar;
        Bottom.Background = bar ?? new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        StripVisible();
        SideVisible();
        if (Current is { } m)
            _ = Info(m, _cts.Token);
        _video?.LiftBar(on);
        if (on)
            Bars(false, false);
        else
        {
            _idle.Stop();
            _slides.Stop();
            Bars(true, true);
            DispatcherQueue.TryEnqueue(() => CenterStrip(false));
        }
        Focus(FocusState.Programmatic);
    }

    void Bars(bool top, bool bottom)
    {
        Top.Visibility = top ? Visibility.Visible : Visibility.Collapsed;
        Bottom.Visibility = bottom ? Visibility.Visible : Visibility.Collapsed;
        if (!top && !bottom)
            PrevBtn.Opacity = NextBtn.Opacity = 0;
    }

    /// <summary>In full screen nothing covers the picture until the pointer comes to the top or bottom edge.</summary>
    void WakeBars(double y)
    {
        bool top = y < 60, bottom = y > ActualHeight - 80;
        Bars(top, bottom);
        _idle.Stop();
        _idle.Start();
    }

    bool _gone;

    public void Close()
    {
        _gone = true;
        _show++;
        _cts.Cancel();
        _anim?.Cancel();
        _idle.Stop();
        _slides.Stop();
        _toast.Stop();
        _follow.Stop();
        _scan?.Cancel();
        _side?.Close();
        foreach (var w in _work.Values.ToList())
            w.Stop.Cancel();
        foreach (var c in _cells)
            c.Unbind();
        _work.Clear();
        _video?.Close();
        Strip.ItemsSource = null;
        Canvas.SetImage(null, 0, 0);
        Canvas.Colours = null;
        foreach (var (_, r) in _ready)
            r.Bmp.Dispose();
        _ready.Clear();
    }
}
