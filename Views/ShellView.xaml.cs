using Safelight.Core;
using Microsoft.Graphics.Canvas;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;
using static Safelight.Core.Loc;

namespace Safelight.Views;

public sealed partial class FolderNode(string path, string name, string glyph, int order = 0)
{
    public int Order { get; } = order;
    /// <summary>The subfolders are being read.</summary>
    public Task? Filling;
    public string Path { get; } = path;
    public string Name { get; } = name;
    public string Glyph { get; } = glyph;
    public override string ToString() => Name;
}

public sealed partial class ShellView : UserControl
{
    readonly MainWindow _win;
    readonly Library _lib = new();
    string _page = "";
    string? _folder;
    bool _deep;
    int _filter;
    readonly Stack<string> _back = new();
    readonly DispatcherTimer _searchDelay = new() { Interval = TimeSpan.FromMilliseconds(200) }, _watchDelay = new() { Interval = TimeSpan.FromMilliseconds(700) };
    FileSystemWatcher? _watch;
    CancellationTokenSource _load = new(), _prev = new();
    bool _tileBusy;

    public UIElement TitleBar => Top;
    Settings S => Settings.Current;
    MediaGrid ActiveGrid => _page == "Folders" ? FolderGrid : Gallery;

    public ShellView(MainWindow win, string? folder, bool openFolder, string? page = null)
    {
        InitializeComponent();
        _win = win;
        _folder = folder ?? S.LastFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        Gallery.Tile = S.GalleryTile; Gallery.Mosaic = S.Mosaic; FolderGrid.Tile = S.FolderTile;
        PreviewBtn.IsChecked = S.FolderPreview; MosaicBtn.IsChecked = S.Mosaic;
        ListBtn.IsChecked = FolderGrid.Lines = S.FolderList;
        TreeCol.Width = new(S.TreeWidth);
        foreach (var g in new[] { Gallery, FolderGrid })
        {
            g.Opened += m => Open(g, m);
            g.SelectionChanged += SelectionBar;
            g.Action += a => _ = Do(a);
            g.TileChanged += SaveTile;
        }
        FolderGrid.CurrentChanged += m => _ = ShowPreview(m);
        // As in Explorer: the same title again turns the order round, dates and sizes begin with the largest
        FolderGrid.SortAsked += by => { S.FolderSortDesc = S.FolderSort == by ? !S.FolderSortDesc : by is SortBy.Date or SortBy.Size; S.FolderSort = by; _ = LoadFolder(true); };
        Tree.LayoutUpdated += WheelInTree;
        FolderGrid.FilesDropped += async (files, move) =>
        {
            if (_folder == null) return;
            if (files.All(f => string.Equals(Path.GetDirectoryName(f), _folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))) return; // dropped where it was
            await Transfer(files, _folder, move);
        };
        TileSlider.ValueChanged += (_, e) => { if (_tileBusy) return; ActiveGrid.Tile = e.NewValue; SaveTile(e.NewValue); };
        Splitter.ManipulationDelta += (_, e) => TreeCol.Width = new(S.TreeWidth = Math.Clamp(TreeCol.ActualWidth + e.Delta.Translation.X, 160, 640));
        Splitter.PointerEntered += (_, _) => ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        Splitter.PointerExited += (_, _) => ProtectedCursor = null;
        _searchDelay.Tick += (_, _) => { _searchDelay.Stop(); if (_page == "Folders") _ = LoadFolder(false); else FillGallery(false); };
        _watchDelay.Tick += (_, _) => { _watchDelay.Stop(); if (_page == "Folders") _ = LoadFolder(false); };
        _lib.Changed += () => DispatcherQueue.TryEnqueue(() => { if (_page is "Gallery" or "Favorites") FillGallery(false); });
        Loaded += (_, _) => { _win.Passthrough(Search); ActiveGrid.FocusGrid(); };
        _ = MatchMonitor();
        Search.SizeChanged += (_, _) => { if (IsLoaded) _win.Passthrough(Search); };
        PreviewKeyDown += (_, e) =>
        {
            var alt = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down);
            var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
            if (alt && e.Key == VirtualKey.Left) { Back(); e.Handled = true; }
            else if (alt && e.Key == VirtualKey.Up) { Up(); e.Handled = true; }
            else if (ctrl && e.Key == VirtualKey.F) { Search.Focus(FocusState.Keyboard); e.Handled = true; }
            // Also when the folder has just been picked in the tree and the focus is still there.
            else if (ctrl && e.Key == VirtualKey.V && _page == "Folders" && FocusManager.GetFocusedElement(XamlRoot) is not TextBox) { _ = Do("paste"); e.Handled = true; }
        };
        BuildRoots();
        _lib.Open(S.EffectiveSources);
        Go(page ?? (openFolder ? "Folders" : S.StartPage is "Folders" or "Favorites" ? S.StartPage : "Gallery"));
    }

    void Go(string page) => Nav.SelectedItem = Nav.MenuItems.Concat(Nav.FooterMenuItems).OfType<NavigationViewItem>().First(i => (string)i.Tag == page);

    void Nav_SelectionChanged(NavigationView s, NavigationViewSelectionChangedEventArgs e)
    {
        if ((e.SelectedItem as NavigationViewItem)?.Tag is not string page || page == _page) return;
        _page = page;
        var folders = page == "Folders"; var settings = page == "Settings";
        if (!settings) S.StartPage = page;
        Browser.Visibility = settings ? Visibility.Collapsed : Visibility.Visible;
        SettingsHost.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
        Search.Visibility = settings ? Visibility.Collapsed : Visibility.Visible;
        Gallery.Visibility = folders ? Visibility.Collapsed : Visibility.Visible;
        FolderHost.Visibility = PathPanel.Visibility = folders ? Visibility.Visible : Visibility.Collapsed;
        TitlePanel.Visibility = folders ? Visibility.Collapsed : Visibility.Visible;
        DeepBtn.Visibility = SortBtn.Visibility = NewFolderBtn.Visibility = PreviewBtn.Visibility = folders ? Visibility.Visible : Visibility.Collapsed;
        ListBtn.Visibility = DeepBtn.Visibility;
        MosaicBtn.Visibility = folders ? Visibility.Collapsed : Visibility.Visible;
        TileSlider.IsEnabled = !folders || !S.FolderList;
        if (settings) { BuildSettings(); return; }
        _tileBusy = true; TileSlider.Value = ActiveGrid.Tile; _tileBusy = false;
        if (folders) Navigate(_folder!, false);
        else { TitleText.Text = page == "Gallery" ? Tr("Gallery") : Tr("Favorites"); FillGallery(true); }
        SelectionBar();
        // Arrow keys should move over the photos right away, not over the menu.
        FocusPhotos();
    }

    void FocusPhotos() => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { if (_page != "Settings") ActiveGrid.FocusGrid(); });
    void Nav_ItemInvoked(NavigationView s, NavigationViewItemInvokedEventArgs e) => FocusPhotos();

    // ---- gallery ----

    static bool Match(MediaItem m, string q) => q.Length == 0 || m.Path.Contains(q, StringComparison.CurrentCultureIgnoreCase);
    bool Pass(MediaItem m) => m.IsFolder || _filter == 0 || m.IsVideo == (_filter == 2);

    // Favourites from outside the gallery folders
    List<MediaItem> _outside = [];
    HashSet<string> _asked = [];

    /// <summary>They may be on a drive that is not connected, and that takes long to find out.</summary>
    async Task FindOutside(HashSet<string> paths)
    {
        _asked = paths;
        var found = await Task.Run(() =>
        {
            var l = new System.Collections.Concurrent.ConcurrentBag<MediaItem>();
            var known = Cache.LoadMeta();
            Parallel.ForEach(paths, new ParallelOptions { MaxDegreeOfParallelism = 8 }, p =>
            {
                if (MediaItem.FromFile(p) is not { } m) return;
                if (!Cache.Fill(m, known) && !m.Offline) { MetaReader.Fill(m); Cache.PutMeta([m]); }
                l.Add(m);
            });
            return l.ToList();
        });
        if (_asked != paths) return;
        MediaItem.Keep(found, _outside);
        _outside = found;
        if (_page == "Favorites") FillGallery(false);
    }

    void FillGallery(bool reset)
    {
        var q = Search.Text.Trim();
        var all = _lib.Items;
        IEnumerable<MediaItem> src = all;
        if (_page == "Favorites")
        {
            var inside = all.Where(m => S.Favorites.Contains(m.Path)).ToList();
            var have = inside.Select(m => m.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var outside = S.Favorites.Where(p => !have.Contains(p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (reset || !outside.SetEquals(_asked)) _ = FindOutside(outside);
            src = inside.Concat(_outside.Where(m => outside.Contains(m.Path))).OrderByDescending(m => m.Date);
        }
        var list = src.Where(m => Pass(m) && Match(m, q)).ToList();
        Gallery.EmptyMessage = q.Length > 0 ? Tr("Nothing found") : _page == "Favorites" ? Tr("Click the heart below a photo and it will appear here")
            : _lib.Loading ? Tr("Collecting photos and videos…") : Tr("No photos or videos in the selected folders. You can add folders in Settings.");
        Gallery.SetItems(list, reset);
        Busy.IsActive = _lib.Loading;
        CountText.Text = list.Count == 0 ? "" : Count(list);
    }

    static string Count(IReadOnlyCollection<MediaItem> l)
    {
        int v = l.Count(m => m.IsVideo), p = l.Count(m => m.Kind == MediaKind.Image);
        return string.Join(", ", new[] { p > 0 ? Tr(p == 1 ? "{0:N0} photo" : "{0:N0} photos", p) : null, v > 0 ? Tr(v == 1 ? "{0:N0} video" : "{0:N0} videos", v) : null }.Where(x => x != null));
    }

    // ---- folders ----

    void BuildRoots()
    {
        var order = 0;
        // Each one appears when its drive has answered: a sleeping drive must not hold the others or the window
        async void Add(string path, Func<string> name, string glyph)
        {
            var place = order++;
            if (path.Length == 0) return;
            var (there, title, more) = await Task.Run(() => Directory.Exists(path) ? (true, name(), FileScan.HasSubfolders(path)) : (false, "", false));
            if (!there || _closed) return;
            var at = Tree.RootNodes.Count(n => ((FolderNode)n.Content).Order < place);
            Tree.RootNodes.Insert(at, new TreeViewNode { Content = new FolderNode(path, title, glyph, place), HasUnrealizedChildren = more });
            if (_page == "Folders" && _folder != null && Inside(_folder, path)) SelectInTree(_folder);
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Add(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), () => Tr("Pictures"), "\uE8B9");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), () => Tr("Videos"), "\uE714");
        Add(Path.Combine(home, "Downloads"), () => Tr("Downloads"), "\uE896");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), () => Tr("Desktop"), "\uE8FC");
        foreach (var d in DriveInfo.GetDrives())
        {
            Add(d.RootDirectory.FullName, () =>
            {
                var label = ""; try { label = d.VolumeLabel; } catch { }
                return $"{(label.Length > 0 ? label : Tr("Drive"))} ({d.Name.TrimEnd('\\')})";
            }, "\uEDA2");
        }
    }

    static Task Realize(TreeViewNode n)
    {
        if (!n.HasUnrealizedChildren) return Task.CompletedTask;
        var f = (FolderNode)n.Content;
        return f.Filling ??= Fill();
        async Task Fill()
        {
            var inside = await Task.Run(() => FileScan.Folders(f.Path).AsParallel().AsOrdered().WithDegreeOfParallelism(4).Select(x => (x.Path, x.Name, More: FileScan.HasSubfolders(x.Path))).ToList());
            foreach (var x in inside) n.Children.Add(new TreeViewNode { Content = new FolderNode(x.Path, x.Name, "\uE8B7"), HasUnrealizedChildren = x.More });
            n.HasUnrealizedChildren = false;
        }
    }

    static string Norm(string p) => p.TrimEnd('\\') + "\\";
    static bool Inside(string path, string folder) => Norm(path).StartsWith(Norm(folder), StringComparison.OrdinalIgnoreCase);

    void Tree_Expanding(TreeView s, TreeViewExpandingEventArgs e) => _ = Realize(e.Node);
    void Tree_ItemInvoked(TreeView s, TreeViewItemInvokedEventArgs e) { if (e.InvokedItem is TreeViewNode { Content: FolderNode f }) Navigate(f.Path, true, false); }

    int _select;

    async void SelectInTree(string path)
    {
        var ticket = ++_select;
        var p = Norm(path);
        var node = Tree.RootNodes.Where(n => Inside(path, ((FolderNode)n.Content).Path)).MaxBy(n => ((FolderNode)n.Content).Path.Length);
        while (node != null && Norm(((FolderNode)node.Content).Path).Length < p.Length)
        {
            await Realize(node);
            if (ticket != _select || _closed) return;
            node.IsExpanded = true;
            var next = node.Children.FirstOrDefault(n => Inside(path, ((FolderNode)n.Content).Path));
            if (next == null) break;
            node = next;
        }
        if (node == null) return;
        Tree.SelectedNode = node;
        _ = ScrollTree(node);
    }

    /// <summary>The list inside the tree appears and fills with a delay.</summary>
    async Task ScrollTree(TreeViewNode node)
    {
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(60);
            if (Tree.SelectedNode != node) return;
            if (Inner<ListViewBase>(Tree) is not { ActualHeight: > 0 } l || !l.Items.Contains(node)) continue;
            l.UpdateLayout();
            l.ScrollIntoView(node, ScrollIntoViewAlignment.Leading);
            return;
        }
    }

    /// <summary>The list inside the tree is there only after the first layout.</summary>
    void WheelInTree(object? s, object e)
    {
        if (Inner<ListViewBase>(Tree) is not { ItemsPanelRoot: { } rows } l || Inner<ScrollViewer>(l) is not { } v) return;
        Tree.LayoutUpdated -= WheelInTree;
        var wheel = new Wheel(() => v.VerticalOffset, () => v.ScrollableHeight, y => v.ChangeView(null, y, null, true));
        rows.PointerWheelChanged += (_, a) => a.Handled = wheel.Turn(a.GetCurrentPoint(rows), v.ViewportHeight, 32);
        // The very first click of the wheel does not come here when the mouse has not moved yet. Without inertia it is not smooth either; only a finger needs that
        v.IsScrollInertiaEnabled = false;
        PointerEventHandler who = (_, a) => v.IsScrollInertiaEnabled = a.Pointer.PointerDeviceType == PointerDeviceType.Touch;
        v.AddHandler(PointerEnteredEvent, who, true); v.AddHandler(PointerPressedEvent, who, true);
    }

    static T? Inner<T>(DependencyObject o) where T : class
    {
        for (int i = 0, n = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(o); i < n; i++)
        {
            var c = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(o, i);
            if ((c as T ?? Inner<T>(c)) is { } l) return l;
        }
        return null;
    }

    int _navigate;
    bool _closed;

    async void Navigate(string path, bool history, bool syncTree = true)
    {
        var ticket = ++_navigate;
        var ask = Task.Run(() => Directory.Exists(path) ? (true, Watcher(path)) : (false, null));
        if (await Task.WhenAny(ask, Task.Delay(400)) != ask && ticket == _navigate && !_closed) FolderBusy.IsActive = true;   // the drive is asleep or gone
        var (there, watch) = await ask;
        if (ticket != _navigate || _closed) { watch?.Dispose(); return; }
        FolderBusy.IsActive = false;
        if (!there)
        {
            path = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            watch = Watcher(path);
        }
        var from = _folder;
        if (history && _folder != null && _folder != path) _back.Push(_folder);
        BackBtn.IsEnabled = _back.Count > 0;
        _folder = S.LastFolder = path;
        var crumbs = new List<string>();
        for (var d = new DirectoryInfo(path); d != null; d = d.Parent) crumbs.Insert(0, d.Name.TrimEnd('\\'));
        Crumbs.ItemsSource = crumbs;
        if (syncTree) SelectInTree(path); else _select++;
        _watch?.Dispose(); _watch = watch;
        _ = LoadFolder(true, from);
    }

    FileSystemWatcher? Watcher(string path)
    {
        try
        {
            var w = new FileSystemWatcher(path) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite };
            // Waits for a pause, but shows a long copying as it goes
            void Bump() => DispatcherQueue.TryEnqueue(() => { if (!_watchDelay.IsEnabled) _bumped = Environment.TickCount64; else if (Environment.TickCount64 - _bumped > 5000) return; _watchDelay.Start(); });
            w.Created += (_, _) => Bump(); w.Deleted += (_, _) => Bump(); w.Renamed += (_, _) => Bump(); w.Changed += (_, _) => Bump();
            w.EnableRaisingEvents = true;
            return w;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }
    long _bumped;
    List<MediaItem> _files = [];

    async Task LoadFolder(bool reset, string? cameFrom = null)
    {
        if (_folder is not { } dir) return;
        _load.Cancel();
        var ct = (_load = new CancellationTokenSource()).Token;
        var (deep, q, before, lines, by) = (_deep, Search.Text.Trim(), _files, S.FolderList, S.FolderSort);
        List<MediaItem> unread = [];
        try
        {
            var list = await Task.Run(() =>
            {
                var r = new List<MediaItem>();
                if (!deep && q.Length == 0) r.AddRange(FileScan.Folders(dir));
                var media = FileScan.Media(dir, deep || q.Length > 0, ct).Where(m => q.Length == 0 || Match(m, q)).ToList();
                r.AddRange(media);
                MediaItem.Keep(r, before);
                media = [.. r.Where(m => !m.IsFolder)]; r.RemoveAll(m => !m.IsFolder);
                if (deep || lines || by == SortBy.Date)
                {
                    var known = Cache.LoadMeta(dir);
                    unread = media.Where(m => !m.Read && !Cache.Fill(m, known) && !m.Offline).ToList();
                    // The list can be shown before the dates in it are known, unless it is sorted by them
                    if (deep && !lines || by == SortBy.Date) { ReadDates(unread, ct); unread = []; }
                }
                if (deep && !lines) media = [.. media.OrderByDescending(m => m.Date)]; else FileScan.Sort(media, by, S.FolderSortDesc);
                r.AddRange(media);
                return r;
            }, ct);
            if (ct.IsCancellationRequested) return;
            _files = list;
            FolderGrid.Dated = deep && !lines; FolderGrid.ShowNames = !deep;
            FolderGrid.ShowSort(by, S.FolderSortDesc);
            FolderGrid.EmptyMessage = q.Length > 0 ? Tr("Nothing found") : Tr("No photos or videos here");
            FolderGrid.SetItems([.. list.Where(Pass)], reset);
            if (reset)
            {
                PreviewCanvas.SetImage(null, 0, 0);
                PreviewText.Text = list.Any(m => !m.IsFolder) ? Count(list) : Tr("Select a photo");
                // Going up puts the cursor on the folder we came from.
                if (cameFrom != null && string.Equals(Path.GetDirectoryName(cameFrom), dir, StringComparison.OrdinalIgnoreCase)) FolderGrid.Reveal(cameFrom);
                Preview.Visibility = S.FolderPreview ? Visibility.Visible : Visibility.Collapsed;
            }
            else if (FolderGrid.Current == null) PreviewText.Text = list.Any(m => !m.IsFolder) ? Count(list) : Tr("Select a photo");
            foreach (var part in unread.Chunk(100))
            {
                await Task.Run(() => ReadDates(part, ct), ct);
                if (ct.IsCancellationRequested) return;
                FolderGrid.ShowDetails();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Paths.LogError("folder", e); }
    }

    static void ReadDates(IReadOnlyCollection<MediaItem> items, CancellationToken ct)
    {
        Parallel.ForEach(items, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, MetaReader.Fill);
        Cache.PutMeta(items);
    }

    async Task ShowPreview(MediaItem? m)
    {
        _prev.Cancel();
        if (!S.FolderPreview || m == null) return;
        if (m.IsFolder) { PreviewCanvas.SetImage(null, 0, 0); PreviewText.Text = m.Name; return; }
        var ct = (_prev = new CancellationTokenSource()).Token;
        try
        {
            await Task.Delay(60, ct);
            var thumb = m.IsVideo ? await Task.Run(() => Cache.GetThumb(Cache.Key(m)), ct) : null;
            var d = m.IsVideo ? null : await Task.Run(() => ImageLoader.Load(m.Path, 900, ct), ct);
            if (ct.IsCancellationRequested) return;
            var dev = CanvasDevice.GetSharedDevice();
            if (d != null) { PreviewCanvas.SetImage(CanvasBitmap.CreateFromBytes(dev, d.Pixels, d.Width, d.Height, Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized), d.Width, d.Height); m.Width = d.FullWidth; m.Height = d.FullHeight; }
            else if (thumb != null) { using var ms = new MemoryStream(thumb.Data); var b = await CanvasBitmap.LoadAsync(dev, ms.AsRandomAccessStream()); if (ct.IsCancellationRequested) return; PreviewCanvas.SetImage(b, (int)b.SizeInPixels.Width, (int)b.SizeInPixels.Height); }
            else PreviewCanvas.SetImage(null, 0, 0);
            PreviewText.Text = (m.Width > 0 ? $"{m.Width} × {m.Height}  ·  " : "") + ViewerView.SizeText(m.Size) + $"  ·  {m.Modified:dd.MM.yyyy HH:mm}";
        }
        catch (OperationCanceledException) { }
        catch { PreviewCanvas.SetImage(null, 0, 0); PreviewText.Text = m.Name; }
    }

    void Back() { if (_page == "Folders" && _back.Count > 0) Navigate(_back.Pop(), false); }
    void Up() { if (_page == "Folders" && _folder != null && Path.GetDirectoryName(_folder) is { } p) Navigate(p, true); }

    // ---- opening ----

    void Open(MediaGrid g, MediaItem m)
    {
        if (m.IsFolder) { Navigate(m.Path, true); return; }
        // With several items selected, only they are shown.
        var list = g.SelectedCount > 1 ? g.Selected.Where(x => !x.IsFolder).ToList() : g.Media.ToList();
        var i = list.IndexOf(m);
        if (i < 0) { list = [.. g.Media]; i = list.IndexOf(m); }
        if (i >= 0) _win.OpenViewer(list, i);
    }

    public void Returned(string? last)
    {
        Loaded1(() =>
        {
            _win.Passthrough(Search);
            if (_page is "Gallery" or "Favorites") FillGallery(false);
            ActiveGrid.Repaint();
            if (last != null) ActiveGrid.Reveal(last);
        });
        void Loaded1(Action a) => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => a());
    }

    public void OnFilesGone(IReadOnlyList<string> p)
    {
        foreach (var x in p) S.Favorites.Remove(x);
        _lib.Remove(p);
        if (_page == "Folders") _ = LoadFolder(false); else if (_page != "Settings") FillGallery(false);
    }

    // ---- commands ----

    void SelectionBar()
    {
        var n = ActiveGrid.SelectedCount; var on = n > (_page == "Folders" ? 1 : 0);
        SelTools.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        ViewTools.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        SelText.Text = Tr("Selected: {0}", n);
    }

    void Say(string s, InfoBarSeverity k = InfoBarSeverity.Informational)
    {
        Note.Severity = k; Note.Message = s; Note.IsOpen = true;
        DispatcherQueue.CreateTimer().Apply(t => { t.Interval = TimeSpan.FromSeconds(4); t.IsRepeating = false; t.Tick += (_, _) => { if (Note.Message == s) Note.IsOpen = false; }; t.Start(); });
    }

    async Task Do(string a)
    {
        try
        {
            var g = ActiveGrid;
            var t = g.Targets;
            var paths = t.Select(m => m.Path).ToList();
            switch (a)
            {
                case "clear": g.ClearSelection(); return;
                case "refresh": if (_page == "Folders") await LoadFolder(false); else { ThumbService.Reset(); _lib.Rescan(); } return;
                case "up": Up(); return;
                case "paste":
                    if (_page != "Folders" || _folder is not { } here) return;
                    var (files, move) = await Shell.Clipped();
                    if (files.Count > 0) await Transfer(files, here, move);
                    return;
            }
            if (t.Count == 0) return;
            switch (a)
            {
                case "openwith": Shell.OpenWith(paths[0]); break;
                case "reveal": Shell.Reveal(paths[0]); break;
                case "properties": Shell.Properties(_win.Hwnd, paths[0]); break;
                case "copy" or "cut":
                    Say(Tr(a == "cut" ? "Cut: {0}" : "Copied: {0}", await Shell.CopyToClipboard(paths, a == "cut"))); break;
                case "favorite":
                    var media = t.Where(m => !m.IsFolder).ToList();
                    var add = media.Any(m => !S.Favorites.Contains(m.Path));
                    foreach (var m in media) if (add) S.Favorites.Add(m.Path); else S.Favorites.Remove(m.Path);
                    S.Save();
                    if (_page == "Favorites") FillGallery(false); else g.Repaint();
                    break;
                case "delete":
                    if (S.ConfirmDelete && !await _win.Confirm(paths.Count == 1 ? Tr("Delete “{0}”?", t[0].Name) : Tr("Delete selected items ({0})?", paths.Count), Tr("The files will be moved to the Recycle Bin."), Tr("Delete"))) return;
                    await _win.DeleteFiles(paths);
                    OnFilesGone([.. paths.Where(p => !File.Exists(p) && !Directory.Exists(p))]);
                    g.FocusGrid();
                    break;
                case "rename":
                    var old = t[0];
                    if (await _win.Ask(Tr("Rename"), old.Name, Tr("Rename")) is not { Length: > 0 } name || name == old.Name) return;
                    if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) { Say(Tr("The name contains characters that are not allowed"), InfoBarSeverity.Error); return; }
                    var to = Path.Combine(Path.GetDirectoryName(old.Path)!, name);
                    if (!string.Equals(to, old.Path, StringComparison.OrdinalIgnoreCase) && (File.Exists(to) || Directory.Exists(to))) { Say(Tr("A file with this name already exists"), InfoBarSeverity.Error); return; }
                    if (old.IsFolder) Directory.Move(old.Path, to); else File.Move(old.Path, to);
                    if (S.MoveFavorites(old.Path, to)) S.Save();
                    if (_page == "Folders") { await LoadFolder(false); g.Reveal(to); } else _lib.Rescan();
                    break;
                case "copyto" or "moveto":
                    if (await _win.PickFolder() is not { } dir) return;
                    if (await Transfer(paths, dir, a == "moveto")) Say(Tr("Done"));
                    break;
            }
        }
        catch (Exception e) { Paths.LogError(a, e); Say(e.Message, InfoBarSeverity.Error); }
    }

    static bool Exists(string p) => File.Exists(p) || Directory.Exists(p);

    /// <summary>Copies or moves files into a folder. Windows shows the progress and asks about files that are there already.</summary>
    async Task<bool> Transfer(IReadOnlyList<string> files, string dir, bool move)
    {
        var ok = move ? await Shell.MoveTo(_win.Hwnd, files, dir) : await Shell.CopyTo(_win.Hwnd, files, dir);
        if (move)
        {
            var gone = await Task.Run(() => files.Where(p => !Exists(p)).ToList());
            var hearts = false;
            foreach (var p in gone) if (Path.Combine(dir, Path.GetFileName(p.TrimEnd('\\'))) is var to && Exists(to)) hearts |= S.MoveFavorites(p, to);
            if (hearts) S.Save();
            OnFilesGone(gone);
        }
        else if (_page == "Folders") await LoadFolder(false);
        if (!ok) Say(Tr(move ? "Not everything has been moved" : "Not everything has been copied"), InfoBarSeverity.Warning);
        return ok;
    }

    void SaveTile(double v)
    {
        if (_page == "Folders") S.FolderTile = v; else S.GalleryTile = v;
        _tileBusy = true; TileSlider.Value = v; _tileBusy = false;
    }

    void Cmd_Click(object s, RoutedEventArgs e) => _ = Do((string)((FrameworkElement)s).Tag);
    void Back_Click(object s, RoutedEventArgs e) => Back();
    void Up_Click(object s, RoutedEventArgs e) => Up();
    void Search_TextChanged(AutoSuggestBox s, AutoSuggestBoxTextChangedEventArgs e) { _searchDelay.Stop(); _searchDelay.Start(); }
    void Deep_Click(object s, RoutedEventArgs e) { _deep = DeepBtn.IsChecked == true; _ = LoadFolder(true); }
    void Mosaic_Click(object s, RoutedEventArgs e) { S.Mosaic = Gallery.Mosaic = MosaicBtn.IsChecked == true; Gallery.Relayout(); }
    void List_Click(object s, RoutedEventArgs e)
    {
        S.FolderList = ListBtn.IsChecked == true;
        TileSlider.IsEnabled = !S.FolderList;
        FolderGrid.Dated = _deep && !S.FolderList;
        FolderGrid.Lines = S.FolderList;
        _ = LoadFolder(false);
        FolderGrid.FocusGrid();
    }
    void Preview_Click(object s, RoutedEventArgs e) { S.FolderPreview = PreviewBtn.IsChecked == true; Preview.Visibility = S.FolderPreview ? Visibility.Visible : Visibility.Collapsed; _ = ShowPreview(FolderGrid.Current); }

    void Filter_Click(object s, RoutedEventArgs e)
    {
        var i = (MenuFlyoutItem)s;
        _filter = int.Parse((string)i.Tag); FilterBtn.Content = i.Text;
        if (_page == "Folders") _ = LoadFolder(true); else FillGallery(true);
    }

    void Crumbs_ItemClicked(BreadcrumbBar s, BreadcrumbBarItemClickedEventArgs e)
    {
        var d = new DirectoryInfo(_folder!);
        for (var n = ((List<string>)Crumbs.ItemsSource).Count - 1 - e.Index; n > 0 && d.Parent != null; n--) d = d.Parent;
        Navigate(d.FullName, true);
    }

    void Sort_Click(object s, RoutedEventArgs e)
    {
        var f = new MenuFlyout();
        foreach (var (by, text) in new[] { (SortBy.Name, Tr("Name")), (SortBy.Date, Tr("Date taken")), (SortBy.Size, Tr("Size")), (SortBy.Type, Tr("Type")) })
        {
            var i = new RadioMenuFlyoutItem { Text = text, GroupName = "by", IsChecked = S.FolderSort == by };
            i.Click += (_, _) => { S.FolderSort = by; _ = LoadFolder(true); };
            f.Items.Add(i);
        }
        f.Items.Add(new MenuFlyoutSeparator());
        foreach (var (desc, text) in new[] { (false, Tr("Ascending")), (true, Tr("Descending")) })
        {
            var i = new RadioMenuFlyoutItem { Text = text, GroupName = "dir", IsChecked = S.FolderSortDesc == desc };
            i.Click += (_, _) => { S.FolderSortDesc = desc; _ = LoadFolder(true); };
            f.Items.Add(i);
        }
        f.ShowAt(SortBtn);
    }

    async void NewFolder_Click(object s, RoutedEventArgs e)
    {
        try
        {
            if (_folder == null || await _win.Ask(Tr("New folder"), Tr("New folder"), Tr("Create")) is not { Length: > 0 } n) return;
            var p = Path.Combine(_folder, n);
            Directory.CreateDirectory(p);
            await LoadFolder(false); FolderGrid.Reveal(p);
        }
        catch (Exception x) { Say(x.Message, InfoBarSeverity.Error); }
    }

    // ---- settings ----

    void BuildSettings()
    {
        var l = SettingsList.Children; l.Clear();
        void Head(string t) => l.Add(new TextBlock { Text = t, Style = App.Look("BodyStrongTextBlockStyle"), Margin = new(0, 20, 0, 6) });
        TextBlock? Card(string title, string? note, FrameworkElement? c)
        {
            var g = new Grid { ColumnSpacing = 16 };
            g.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); g.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var t = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            t.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap });
            var small = note == null ? null : new TextBlock { Text = note, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.7 };
            if (small != null) t.Children.Add(small);
            g.Children.Add(t);
            if (c != null) { c.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(c, 1); g.Children.Add(c); }
            l.Add(new Border { Child = g, Style = App.Look("Card") });
            return small;
        }
        async void NoteIfGone(string p, TextBlock note)
        {
            note.Visibility = Visibility.Collapsed;
            if (!await Task.Run(() => Directory.Exists(p))) note.Visibility = Visibility.Visible;
        }
        void Switch(string title, string? note, bool v, Action<bool> set)
        {
            var t = new ToggleSwitch { IsOn = v, OnContent = "", OffContent = "", MinWidth = 0 };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(t, title);
            t.Toggled += (_, _) => { set(t.IsOn); S.Save(); };
            Card(title, note, t);
        }
        Button Btn(string text, Action a) { var b = new Button { Content = text }; b.Click += (_, _) => a(); return b; }

        l.Add(new TextBlock { Text = Tr("Settings"), Style = App.Look("TitleTextBlockStyle") });

        Head(Tr("Gallery folders"));
        foreach (var p in S.EffectiveSources)
            NoteIfGone(p, Card(p, Tr("The folder is not available"), Btn(Tr("Remove"), () => { S.Sources = [.. S.EffectiveSources.Where(x => x != p)]; Sources(); }))!);
        Card(Tr("Add a folder"), Tr("Photos and videos from it and all its subfolders will appear in the gallery"), Btn(Tr("Choose…"), async () =>
        {
            if (await _win.PickFolder() is { } d && !S.EffectiveSources.Contains(d, StringComparer.OrdinalIgnoreCase)) { S.Sources = [.. S.EffectiveSources, d]; Sources(); }
        }));
        void Sources() { S.Save(); _lib.Open(S.EffectiveSources); BuildSettings(); }

        Head(Tr("Viewing"));
        var lang = new ComboBox { ItemsSource = new[] { "English", "Русский" }, SelectedIndex = S.Language == "ru" ? 1 : 0 };
        lang.SelectionChanged += (_, _) =>
        {
            S.Language = lang.SelectedIndex == 1 ? "ru" : "en"; S.Save();
            Loc.Set(S.Language);
            DispatcherQueue.TryEnqueue(_win.ReloadShell);
        };
        Card(Tr("Language"), null, lang);
        var theme = new ComboBox { ItemsSource = new[] { Tr("Same as Windows"), Tr("Light"), Tr("Dark") }, SelectedIndex = S.Theme == "Light" ? 1 : S.Theme == "Dark" ? 2 : 0 };
        theme.SelectionChanged += (_, _) => { S.Theme = theme.SelectedIndex switch { 1 => "Light", 2 => "Dark", _ => "System" }; S.Save(); _win.ApplyTheme(); };
        Card(Tr("Theme"), null, theme);
        var wheel = new ComboBox { ItemsSource = new[] { Tr("Next / previous"), Tr("Zoom") }, SelectedIndex = S.WheelFlips ? 0 : 1 };
        wheel.SelectionChanged += (_, _) => { S.WheelFlips = wheel.SelectedIndex == 0; S.Save(); };
        Card(Tr("Mouse wheel"), Tr("Over the picture. Hold Ctrl for the other action. Over the bar below it the wheel always goes to the next or previous file. While you hold the left button on a picture, it changes the zoom"), wheel);
        Switch(Tr("Show filmstrip"), Tr("Thumbnails of the other files at the bottom of the viewer. Press F to toggle"), S.ShowFilmstrip, v => S.ShowFilmstrip = v);
        Switch(Tr("Play videos automatically"), null, S.AutoplayVideo, v => S.AutoplayVideo = v);
        Switch(Tr("Ask before deleting"), Tr("Files go to the Recycle Bin. Where there is none, Safelight always asks first"), S.ConfirmDelete, v => S.ConfirmDelete = v);

        Head("Windows");
        var reg = Shell.Registered;
        var bs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        bs.Children.Add(Btn(reg ? Tr("Choose formats…") : Tr("Turn on…"), () => { Shell.Register(); Shell.OpenUri("ms-settings:defaultapps?registeredAppUser=Safelight"); BuildSettings(); }));
        if (Shell.RegisteredExe != null) bs.Children.Add(Btn(Tr("Remove"), () => { Shell.Unregister(); BuildSettings(); }));
        Card(Tr("Open photos and videos in Safelight by default"), Tr("Adds Safelight to the Windows app list (registry entries of the current user) and opens Windows Settings, where you confirm the choice. “Remove” deletes these entries."), bs);
        if (Thumbnails.Available)
            Switch(Tr("Picture previews in Explorer"), Tr("Files that open in Safelight by default show the picture itself instead of the app icon, also in the table view. Windows makes the thumbnails, Safelight adds the formats it does not know. Only the registry entries of Safelight are used; turning it off deletes them."), Thumbnails.Enabled, Thumbnails.Set);

        Head(Tr("Storage"));
        Card(Tr("Thumbnail cache"), $"{ViewerView.SizeText(Cache.Bytes)}  ·  {Paths.Data}", Btn(Tr("Clear"), async () => { await Task.Run(Cache.Clear); ThumbService.Reset(); BuildSettings(); _lib.Rescan(); }));
        Card($"Safelight {typeof(App).Assembly.GetName().Version?.ToString(3)}", Tr("Portable: settings and cache are kept in the Data folder next to the app"), Btn(Tr("Open folder"), () => Shell.OpenFolder(Paths.App)));
    }

    async Task MatchMonitor()
    {
        await PreviewCanvas.Drawn;
        if (!_closed) PreviewCanvas.Colours = _win.Colours;
    }

    public void Close() { _closed = true; PreviewCanvas.Colours = null; _load.Cancel(); _prev.Cancel(); Gallery.Stop(); FolderGrid.Stop(); _watch?.Dispose(); _lib.Dispose(); }
}

static class Ext { public static void Apply<T>(this T t, Action<T> a) => a(t); }
