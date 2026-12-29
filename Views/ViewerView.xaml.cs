using Safelight.Core;
using Microsoft.Graphics.Canvas;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics.DirectX;
using static Safelight.Core.Loc;

namespace Safelight.Views;

/// <summary>Shows one file and goes through the others. Its other parts: Folder, Input, Info, Commands.</summary>
public sealed partial class ViewerView : UserControl
{
    readonly MainWindow _win;
    readonly string? _start;   // the file it was opened with from Explorer
    readonly PictureStore _pictures;
    List<MediaItem> _list = [];
    int _index = -1;
    CancellationTokenSource _open = new();   // cancelled when another file is opened
    CancellationTokenSource? _animation;
    VideoView? _video;
    readonly DispatcherTimer _slides = new() { Interval = TimeSpan.FromSeconds(4) };
    readonly Delay _idle, _toast, _follow;
    bool _full, _closed;

    /// <summary>To the page it was opened from.</summary>
    public event Action? BackRequested;
    /// <summary>To the folder of the file.</summary>
    public event Action? Left;
    public event Action<IReadOnlyList<string>>? Deleted;

    public MediaItem? Current => _index >= 0 && _index < _list.Count ? _list[_index] : null;
    /// <summary>Opened from Explorer, not from the gallery.</summary>
    public bool Standalone => _start != null;
    public UIElement TitleBar => Top;
    bool Playing => VideoHost.Visibility == Visibility.Visible;

    public ViewerView(MainWindow win, string? file)
    {
        _idle = new(2000, () => { if (_full) Bars(false, false); });
        _toast = new(2000, () => Toast.Opacity = 0);
        _follow = new(200, () => { if (Side && !_reading) ShowPlace(); });
        InitializeComponent();
        _win = win;
        _start = file;
        _pictures = new(() => Current, () => Canvas.Image);
        // A video is shown to its end, one that can't be played is skipped.
        _slides.Tick += (_, _) => { if (Current?.IsVideo != true || _video?.Failed == true) Go(1, true); };

        GalleryIcon.Glyph = Standalone ? "\uE8B9" : "\uE72B";
        ToolTipService.SetToolTip(GalleryBtn, Standalone ? Tr("All photos") : Tr("Back (Esc)"));
        StripBtn.IsChecked = Settings.Current.ShowFilmstrip;
        InfoBtn.IsChecked = Settings.Current.ShowInfo;
        InfoVisible();
        SideBtn.IsChecked = Settings.Current.ShowSidebar;
        SideVisible();
        Strip.Picked += m => GoTo(_list.IndexOf(m));
        Strip.HideAsked += () => ShowStrip(false);
        MoreMenu.Opening += (_, _) =>
        {
            StripItemMenu.IsChecked = StripBtn.IsChecked == true;
            SideItemMenu.IsChecked = SideBtn.IsChecked == true;
        };
        Canvas.DeviceLost += () =>
        {
            _pictures.Forget();
            if (_index >= 0)
                DispatcherQueue.TryEnqueue(() => _ = ShowAsync(_index, 1));
        };
        Root.SizeChanged += (_, _) =>
        {
            NameText.MaxWidth = Math.Max(60, (ActualWidth - 260) / 2 - 114);
            FitSide();
        };
        Tools.SizeChanged += (_, _) => _win.Passthrough(GalleryBtn, SideBtn, Tools);
        Loaded += (_, _) =>
        {
            Focus(FocusState.Programmatic);
            _win.Passthrough(GalleryBtn, SideBtn, Tools);
        };
        ListenToInput();
        _ = MatchMonitor();
    }

    async Task MatchMonitor()
    {
        await Canvas.Drawn;
        if (!_closed)
            Canvas.Colours = _win.Colours;
    }

    public void Close()
    {
        _closed = true;
        Leave();
        _idle.Stop();
        _slides.Stop();
        _toast.Stop();
        _follow.Stop();
        _scan?.Cancel();
        _side?.Close();
        _video?.Close();
        Strip.Close();
        Canvas.SetImage(null, 0, 0);
        Canvas.Colours = null;
        _pictures.Close();
    }

    // ---- what is shown ----

    /// <summary>Opened from Explorer: the other files of the folder follow.</summary>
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

    /// <param name="order">When the list is a whole folder: how it is sorted.</param>
    /// <param name="whole">The files come from this folder and all its subfolders.</param>
    public void OpenList(List<MediaItem> list, int index, Sorting? order, string? whole)
    {
        _list = list;
        _order = order;
        Folder = whole;
        Deep = whole != null;
        _ = ShowAsync(index, 1);
        ListChanged();
        _ = StartSide(list[index]);
    }

    public void Go(int step, bool wrap = false)
    {
        if (_list.Count == 0)
            return;
        var n = _index + step;
        if (n < 0 || n >= _list.Count)
        {
            if (!wrap)
                return;
            n = (n + _list.Count) % _list.Count;
        }
        if (n != _index)
            _ = ShowAsync(n, step);
    }

    void GoTo(int index)
    {
        if (index >= 0 && index != _index)
            _ = ShowAsync(index, Math.Sign(index - _index));
    }

    /// <summary>The same file may be open, but there are other files around it.</summary>
    void ListChanged()
    {
        Strip.Show(_list, _index);
        StripVisible();
        FillSide();
        UpdateArrows();
        Status();
    }

    void StripVisible()
    {
        Strip.Visibility = StripBtn.IsChecked == true && _list.Count > 1 && !_full ? Visibility.Visible : Visibility.Collapsed;
        Strip.CenterSoon();
    }

    /// <summary>Whatever goes on for the last file stops.</summary>
    /// <returns>To stop the same for the next one.</returns>
    CancellationToken Leave()
    {
        _open.Cancel();
        _open = new();
        StopAnimation();
        return _open.Token;
    }

    /// <param name="step">Where the user goes: the pictures there are made ready first.</param>
    async Task ShowAsync(int index, int step)
    {
        var ct = Leave();
        _index = index;
        _pictures.KeepOnly(_list.Take(Math.Max(0, index - 2)..(index + 3)));
        var m = _list[index];
        ErrorPanel.Visibility = Visibility.Collapsed;
        Ring.IsActive = false;
        NameText.Text = _win.Title = m.Name;
        ShowFavorite(Settings.Current.Favorites.Contains(m.Path));
        EnableCommands(true);
        UpdateArrows();
        Status();
        _ = BeginInfo(m, ct);
        Strip.Point(_list, index);
        PointSide();
        if (_slides.IsEnabled)
            _slides.Start();   // counts from the beginning

        var player = m.IsVideo || Animator.MayNeedPlayer(m.Path) && await Task.Run(() => Animator.NeedsPlayer(m.Path));
        if (ct.IsCancellationRequested)
            return;
        ZoomTools.Visibility = player ? Visibility.Collapsed : Visibility.Visible;
        RotLBtn.IsEnabled = RotRBtn.IsEnabled = WallItem.IsEnabled = PrintItem.IsEnabled = !player;
        if (player)
            ShowVideo(m, ct);
        else
            await ShowPicture(m, step, ct);
    }

    void ShowVideo(MediaItem m, CancellationToken ct)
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
        _ = FillInfo(m, ct);
        _ = RingFor(_video.Shown, ct);
    }

    void HideVideo()
    {
        if (Playing)
            _video?.Stop();
        VideoHost.Visibility = Visibility.Collapsed;
        Canvas.Visibility = Visibility.Visible;
    }

    async Task ShowPicture(MediaItem m, int step, CancellationToken ct)
    {
        HideVideo();
        try
        {
            var full = _pictures.Get(m, true);
            var thumbnail = await ShowThumbnail(m, full, ct);
            if (ct.IsCancellationRequested)
                return;
            _ = RingFor(full, ct);
            var picture = await full;
            if (ct.IsCancellationRequested)
                return;
            Canvas.SetImage(picture.Bitmap, picture.Width, picture.Height, thumbnail);
            (m.Width, m.Height) = (picture.Width, picture.Height);
            Status();
            _ = FillInfo(m, ct);
            _ = Animate(m, ct);
            Prepare(step);
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (!ct.IsCancellationRequested)
                ShowError(m, e);
        }
    }

    /// <summary>The thumbnail appears instantly and is replaced by the full picture.</summary>
    /// <returns>Whether it is on the screen.</returns>
    async Task<bool> ShowThumbnail(MediaItem m, Task<Picture> full, CancellationToken ct)
    {
        if (full.IsCompleted)
            return false;
        var saved = Task.Run(() => Cache.GetThumb(Cache.Key(m)));
        if (await Task.WhenAny(full, saved) != saved || await saved is not { } thumb || ct.IsCancellationRequested || full.IsCompleted)
            return false;
        using var data = new MemoryStream(thumb.Data);
        var bitmap = await CanvasBitmap.LoadAsync(CanvasDevice.GetSharedDevice(), data.AsRandomAccessStream());
        if (ct.IsCancellationRequested || full.IsCompleted)
            return false;
        Canvas.SetImage(bitmap, thumb.Width, thumb.Height);
        return true;
    }

    /// <summary>What takes longer, as from a slow disk, is to be seen.</summary>
    async Task RingFor(Task work, CancellationToken ct)
    {
        if (await Task.WhenAny(work, Task.Delay(350)) == work || ct.IsCancellationRequested)
            return;
        Ring.IsActive = true;
        await Task.WhenAny(work);
        if (!ct.IsCancellationRequested)
            Ring.IsActive = false;
    }

    /// <summary>The next pictures. A large one that is still being opened does it afterwards.</summary>
    void Prepare(int step)
    {
        if (Current is not { } m || _pictures.Decoding(m))
            return;
        // Two ahead, one back
        var near = new[] { step, -step, 2 * step }.Select(d => _index + d).Where(n => n >= 0 && n < _list.Count).Select(n => _list[n]);
        _pictures.Prepare(near.Where(x => !x.IsVideo && !x.Offline));
    }

    void ShowError(MediaItem m, Exception e)
    {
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

    /// <summary>There is no file to show.</summary>
    /// <param name="wait">It is not known yet.</param>
    void ShowNothing(string dir, bool wait)
    {
        Leave();
        _list = [];
        _index = -1;
        _pictures.KeepOnly([]);
        HideVideo();
        Canvas.SetImage(null, 0, 0);
        Folder = dir;
        NameText.Text = _win.Title = Path.GetFileName(dir.TrimEnd('\\')) is { Length: > 0 } n ? n : dir;
        ShowFavorite(false);
        ErrorIcon.Glyph = "\uE8B9";
        ErrorText.Text = Tr("No photos or videos here");
        ErrorPanel.Visibility = wait ? Visibility.Collapsed : Visibility.Visible;
        Ring.IsActive = wait;
        ZoomTools.Visibility = Visibility.Visible;
        InfoList.Children.Clear();
        _told = null;
        EnableCommands(false);
        ListChanged();
        if (Deep && !wait && Side)
            ShowPlace();
    }

    void EnableCommands(bool on)
    {
        foreach (var b in new Control[] { RotLBtn, RotRBtn, DeleteBtn, CopyBtn, MoreBtn, FavBtn })
            b.IsEnabled = on;
    }

    void ShowFavorite(bool on) => FavIcon.Glyph = on ? "\uEB52" : "\uEB51";

    // ---- animated pictures ----

    void StopAnimation()
    {
        _animation?.Cancel();
        _animation = null;
    }

    async Task Animate(MediaItem m, CancellationToken ct)
    {
        var a = await Task.Run(() => Animator.TryOpen(m.Path, ct));
        if (a == null)
            return;
        if (ct.IsCancellationRequested)
        {
            a.Dispose();
            return;
        }
        var cts = _animation = new CancellationTokenSource();
        try
        {
            var first = true;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var due = 0.0;
            while (!cts.IsCancellationRequested)
            {
                var (px, delay) = await Task.Run(a.Next);
                var wait = due - clock.Elapsed.TotalMilliseconds;
                if (wait > 1)
                    await Task.Delay((int)wait, cts.Token);
                else
                    due = clock.Elapsed.TotalMilliseconds;
                if (cts.IsCancellationRequested)
                    break;
                // A separate bitmap: the cached first frame must stay intact.
                if (first)
                {
                    var bitmap = CanvasBitmap.CreateFromBytes(CanvasDevice.GetSharedDevice(), px, a.Width, a.Height, DirectXPixelFormat.B8G8R8A8UIntNormalized);
                    Canvas.SetImage(bitmap, a.Width, a.Height, true);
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

    // ---- full screen ----

    public void SetFull(bool on)
    {
        _full = on;
        FullIcon.Glyph = on ? "\uE73F" : "\uE740";
        Grid.SetRow(Stage, on ? 0 : 1);
        Grid.SetRowSpan(Stage, on ? 4 : 1);
        Grid.SetColumn(Stage, on ? 0 : 1);
        Grid.SetColumnSpan(Stage, on ? 3 : 1);
        Root.Background = new SolidColorBrush(on ? Colors.Black : Colors.Transparent);
        RequestedTheme = on ? ElementTheme.Dark : ElementTheme.Default;
        Brush? bar = on ? new SolidColorBrush(Windows.UI.Color.FromArgb(225, 32, 32, 32)) : null;
        Top.Background = bar;
        Bottom.Background = bar ?? new SolidColorBrush(Colors.Transparent);
        StripVisible();
        SideVisible();
        InfoVisible();
        _video?.LiftBar(on);
        if (on)
            Bars(false, false);
        else
        {
            _idle.Stop();
            _slides.Stop();
            Bars(true, true);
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
        _idle.Start();
    }
}
