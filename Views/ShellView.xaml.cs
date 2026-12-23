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

public sealed partial class FolderNode(string path, string name, string glyph)
{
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
        TreeCol.Width = new(S.TreeWidth);
        foreach (var g in new[] { Gallery, FolderGrid })
        {
            g.Opened += m => Open(g, m);
            g.SelectionChanged += SelectionBar;
            g.Action += a => _ = Do(a);
            g.TileChanged += SaveTile;
        }
        FolderGrid.CurrentChanged += m => _ = ShowPreview(m);
        FolderGrid.FilesDropped += async (files, move) =>
        {
            if (_folder == null) return;
            if (files.All(f => string.Equals(Path.GetDirectoryName(f), _folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))) return; // dropped where it was
            if (move) await Shell.MoveTo(_win.Hwnd, files, _folder);
            else await Shell.CopyTo(_win.Hwnd, files, _folder);
            await LoadFolder(false);
        };
        TileSlider.ValueChanged += (_, e) => { if (_tileBusy) return; ActiveGrid.Tile = e.NewValue; SaveTile(e.NewValue); };
        Splitter.ManipulationDelta += (_, e) => TreeCol.Width = new(S.TreeWidth = Math.Clamp(TreeCol.ActualWidth + e.Delta.Translation.X, 160, 640));
        Splitter.PointerEntered += (_, _) => ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        Splitter.PointerExited += (_, _) => ProtectedCursor = null;
        _searchDelay.Tick += (_, _) => { _searchDelay.Stop(); if (_page == "Folders") _ = LoadFolder(false); else FillGallery(false); };
        _watchDelay.Tick += (_, _) => { _watchDelay.Stop(); if (_page == "Folders") _ = LoadFolder(false); };
        _lib.Changed += () => DispatcherQueue.TryEnqueue(() => { if (_page is "Gallery" or "Favorites") FillGallery(false); });
        Loaded += (_, _) => { _win.Passthrough(Search); ActiveGrid.FocusGrid(); };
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
        MosaicBtn.Visibility = folders ? Visibility.Collapsed : Visibility.Visible;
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

    void FillGallery(bool reset)
    {
        var q = Search.Text.Trim();
        var all = _lib.Items;
        IEnumerable<MediaItem> src = all;
        if (_page == "Favorites")
        {
            // Favourites may also be outside the gallery folders.
            var inside = all.Where(m => S.Favorites.Contains(m.Path)).ToList();
            var have = inside.Select(m => m.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            src = inside.Concat(S.Favorites.Where(p => !have.Contains(p)).Select(MediaItem.FromFile).OfType<MediaItem>()).OrderByDescending(m => m.Date);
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
        void Add(string path, string name, string glyph)
        {
            if (path.Length > 0 && Directory.Exists(path)) Tree.RootNodes.Add(new TreeViewNode { Content = new FolderNode(path, name, glyph), HasUnrealizedChildren = FileScan.HasSubfolders(path) });
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Add(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), Tr("Pictures"), "\uE8B9");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), Tr("Videos"), "\uE714");
        Add(Path.Combine(home, "Downloads"), Tr("Downloads"), "\uE896");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Tr("Desktop"), "\uE8FC");
        foreach (var d in DriveInfo.GetDrives())
        {
            if (!d.IsReady) continue;
            var label = ""; try { label = d.VolumeLabel; } catch { }
            Add(d.RootDirectory.FullName, $"{(label.Length > 0 ? label : Tr("Drive"))} ({d.Name.TrimEnd('\\')})", "\uEDA2");
        }
    }

    static void Realize(TreeViewNode n)
    {
        if (!n.HasUnrealizedChildren) return;
        foreach (var f in FileScan.Folders(((FolderNode)n.Content).Path))
            n.Children.Add(new TreeViewNode { Content = new FolderNode(f.Path, f.Name, "\uE8B7"), HasUnrealizedChildren = FileScan.HasSubfolders(f.Path) });
        n.HasUnrealizedChildren = false;
    }

    void Tree_Expanding(TreeView s, TreeViewExpandingEventArgs e) => Realize(e.Node);
    void Tree_ItemInvoked(TreeView s, TreeViewItemInvokedEventArgs e) { if (e.InvokedItem is TreeViewNode { Content: FolderNode f }) Navigate(f.Path, true, false); }

    void SelectInTree(string path)
    {
        static string Norm(string p) => p.TrimEnd('\\') + "\\";
        var p = Norm(path);
        var node = Tree.RootNodes.Where(n => p.StartsWith(Norm(((FolderNode)n.Content).Path), StringComparison.OrdinalIgnoreCase)).MaxBy(n => ((FolderNode)n.Content).Path.Length);
        while (node != null && Norm(((FolderNode)node.Content).Path).Length < p.Length)
        {
            Realize(node);
            node.IsExpanded = true;
            var next = node.Children.FirstOrDefault(n => p.StartsWith(Norm(((FolderNode)n.Content).Path), StringComparison.OrdinalIgnoreCase));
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
            if (TreeList(Tree) is not { ActualHeight: > 0 } l || !l.Items.Contains(node)) continue;
            l.UpdateLayout();
            l.ScrollIntoView(node, ScrollIntoViewAlignment.Leading);
            return;
        }
    }

    static ListViewBase? TreeList(DependencyObject o)
    {
        for (int i = 0, n = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(o); i < n; i++)
        {
            var c = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(o, i);
            if ((c as ListViewBase ?? TreeList(c)) is { } l) return l;
        }
        return null;
    }

    void Navigate(string path, bool history, bool syncTree = true)
    {
        if (!Directory.Exists(path)) path = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        var from = _folder;
        if (history && _folder != null && _folder != path) _back.Push(_folder);
        BackBtn.IsEnabled = _back.Count > 0;
        _folder = S.LastFolder = path;
        var crumbs = new List<string>();
        for (var d = new DirectoryInfo(path); d != null; d = d.Parent) crumbs.Insert(0, d.Name.TrimEnd('\\'));
        Crumbs.ItemsSource = crumbs;
        if (syncTree) SelectInTree(path);
        _watch?.Dispose(); _watch = null;
        try
        {
            _watch = new FileSystemWatcher(path) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite };
            void Bump() => DispatcherQueue.TryEnqueue(() => { _watchDelay.Stop(); _watchDelay.Start(); });
            _watch.Created += (_, _) => Bump(); _watch.Deleted += (_, _) => Bump(); _watch.Renamed += (_, _) => Bump(); _watch.Changed += (_, _) => Bump();
            _watch.EnableRaisingEvents = true;
        }
        catch { }
        _ = LoadFolder(true, from);
    }

    async Task LoadFolder(bool reset, string? cameFrom = null)
    {
        if (_folder is not { } dir) return;
        _load.Cancel();
        var ct = (_load = new CancellationTokenSource()).Token;
        var (deep, q) = (_deep, Search.Text.Trim());
        try
        {
            var list = await Task.Run(() =>
            {
                var r = new List<MediaItem>();
                if (!deep && q.Length == 0) r.AddRange(FileScan.Folders(dir));
                var media = FileScan.Media(dir, deep || q.Length > 0, ct).Where(m => q.Length == 0 || Match(m, q)).ToList();
                if (deep || S.FolderSort == SortBy.Date)
                {
                    var known = Cache.LoadMeta();
                    var fresh = new List<MediaItem>();
                    foreach (var m in media)
                        if (known.TryGetValue(m.Path, out var k) && k.size == m.Size && k.mtime == m.Modified.ToUniversalTime().Ticks) { m.Taken = k.taken is { } t ? new DateTime(t) : null; m.Width = k.w; m.Height = k.h; m.Duration = k.dur; }
                        else if (!m.Offline) fresh.Add(m);
                    Parallel.ForEach(fresh, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, MetaReader.Fill);
                    Cache.PutMeta(fresh);
                }
                if (deep) media = [.. media.OrderByDescending(m => m.Date)]; else FileScan.Sort(media, S.FolderSort, S.FolderSortDesc);
                r.AddRange(media);
                return r;
            }, ct);
            if (ct.IsCancellationRequested) return;
            FolderGrid.Dated = deep; FolderGrid.ShowNames = !deep;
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
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Paths.LogError("folder", e); }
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
        _lib.Items.RemoveAll(m => p.Contains(m.Path, StringComparer.OrdinalIgnoreCase));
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
                case "paste": if (_page == "Folders" && _folder != null && await Shell.Paste(_win.Hwnd, _folder)) await LoadFolder(false); return;
            }
            if (t.Count == 0) return;
            switch (a)
            {
                case "openwith": Shell.OpenWith(paths[0]); break;
                case "reveal": Shell.Reveal(paths[0]); break;
                case "properties": Shell.Verb(paths[0], "properties"); break;
                case "copy" or "cut":
                    await Shell.CopyToClipboard(paths, a == "cut");
                    Say(Tr(a == "cut" ? "Cut: {0}" : "Copied: {0}", paths.Count)); break;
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
                    if (S.Favorites.Remove(old.Path)) S.Favorites.Add(to);
                    if (_page == "Folders") { await LoadFolder(false); g.Reveal(to); } else _lib.Rescan();
                    break;
                case "copyto" or "moveto":
                    if (await _win.PickFolder() is not { } dir) return;
                    if (a == "copyto") await Shell.CopyTo(_win.Hwnd, paths, dir); else
                    {
                        await Shell.MoveTo(_win.Hwnd, paths, dir);
                        foreach (var p in paths.Where(p => S.Favorites.Contains(p) && !File.Exists(p) && File.Exists(Path.Combine(dir, Path.GetFileName(p))))) S.Favorites.Add(Path.Combine(dir, Path.GetFileName(p)));
                        OnFilesGone([.. paths.Where(p => !File.Exists(p) && !Directory.Exists(p))]);
                    }
                    Say(Tr("Done")); break;
            }
        }
        catch (Exception e) { Paths.LogError(a, e); Say(e.Message, InfoBarSeverity.Error); }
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
        void Head(string t) => l.Add(new TextBlock { Text = t, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"], Margin = new(0, 20, 0, 6) });
        void Card(string title, string? note, FrameworkElement? c)
        {
            var g = new Grid { ColumnSpacing = 16 };
            g.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); g.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var t = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            t.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap });
            if (note != null) t.Children.Add(new TextBlock { Text = note, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.7 });
            g.Children.Add(t);
            if (c != null) { c.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(c, 1); g.Children.Add(c); }
            l.Add(new Border { Child = g, Padding = new(16, 12, 16, 12), MinHeight = 60, CornerRadius = new(6), BorderThickness = new(1),
                Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"], BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"] });
        }
        void Switch(string title, string? note, bool v, Action<bool> set)
        {
            var t = new ToggleSwitch { IsOn = v, OnContent = "", OffContent = "", MinWidth = 0 };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(t, title);
            t.Toggled += (_, _) => { set(t.IsOn); S.Save(); };
            Card(title, note, t);
        }
        Button Btn(string text, Action a) { var b = new Button { Content = text }; b.Click += (_, _) => a(); return b; }

        l.Add(new TextBlock { Text = Tr("Settings"), Style = (Style)Application.Current.Resources["TitleTextBlockStyle"] });

        Head(Tr("Gallery folders"));
        foreach (var p in S.EffectiveSources)
            Card(p, Directory.Exists(p) ? null : Tr("The folder is not available"), Btn(Tr("Remove"), () => { S.Sources = [.. S.EffectiveSources.Where(x => x != p)]; Sources(); }));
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
        var wheel = new ComboBox { ItemsSource = new[] { Tr("Zoom"), Tr("Next / previous") }, SelectedIndex = S.WheelZooms ? 0 : 1 };
        wheel.SelectionChanged += (_, _) => { S.WheelZooms = wheel.SelectedIndex == 0; S.Save(); };
        Card(Tr("Mouse wheel"), Tr("Hold Ctrl for the other action"), wheel);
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
        Card("Safelight 1.0", Tr("Portable: settings and cache are kept in the Data folder next to the app"), Btn(Tr("Open folder"), () => Shell.OpenFolder(Paths.App)));
    }

    public void Close() { _load.Cancel(); _prev.Cancel(); Gallery.Stop(); FolderGrid.Stop(); _watch?.Dispose(); _lib.Dispose(); }
}

static class Ext { public static void Apply<T>(this T t, Action<T> a) => a(t); }
