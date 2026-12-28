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

    /// <param name="file">Selected in the folder when it is shown.</param>
    /// <param name="deep">With the subfolders.</param>
    public ShellView(MainWindow win, string? folder, bool openFolder, string? page = null, string? file = null, bool deep = false)
    {
        InitializeComponent();
        _win = win;
        _select = file;
        DeepBtn.IsChecked = _deep = deep;
        _folder = folder ?? S.LastFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        Gallery.Tile = S.GalleryTile;
        Gallery.Mosaic = S.Mosaic;
        FolderGrid.Tile = S.FolderTile;
        PreviewBtn.IsChecked = S.FolderPreview;
        MosaicBtn.IsChecked = S.Mosaic;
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
        FolderGrid.SortAsked += by =>
        {
            S.FolderSortDesc = S.FolderSort == by ? !S.FolderSortDesc : by is SortBy.Date or SortBy.Size;
            S.FolderSort = by;
            _ = LoadFolder(true);
        };
        Tree.Picked += p => Navigate(p, true, false);
        FolderGrid.FilesDropped += async (files, move) =>
        {
            if (_folder == null)
                return;
            if (files.All(f => string.Equals(Path.GetDirectoryName(f), _folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
                return; // dropped where it was
            await Transfer(files, _folder, move);
        };
        TileSlider.ValueChanged += (_, e) =>
        {
            if (_tileBusy)
                return;
            ActiveGrid.Tile = e.NewValue;
            SaveTile(e.NewValue);
        };
        Splitter.ManipulationDelta += (_, e) => TreeCol.Width = new(S.TreeWidth = Math.Clamp(TreeCol.ActualWidth + e.Delta.Translation.X, 160, 640));
        Splitter.PointerEntered += (_, _) => ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        Splitter.PointerExited += (_, _) => ProtectedCursor = null;
        _searchDelay.Tick += (_, _) =>
        {
            _searchDelay.Stop();
            if (_page == "Folders")
                _ = LoadFolder(false);
            else
                FillGallery(false);
        };
        // A folder in which something is always being written must be read to the end all the same
        _watchDelay.Tick += (_, _) =>
        {
            _watchDelay.Stop();
            if (_page != "Folders")
                return;
            if (_listing)
                _again = true;
            else
                _ = LoadFolder(false);
        };
        _lib.Changed += () => DispatcherQueue.TryEnqueue(() => { if (_page is "Gallery" or "Favorites") FillGallery(false); });
        Loaded += (_, _) =>
        {
            _win.Passthrough(Search);
            ActiveGrid.FocusGrid();
        };
        _ = MatchMonitor();
        Search.SizeChanged += (_, _) => { if (IsLoaded) _win.Passthrough(Search); };
        PreviewKeyDown += (_, e) =>
        {
            var alt = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down);
            var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
            if (alt && e.Key == VirtualKey.Left)
            {
                Back();
                e.Handled = true;
            }
            else if (alt && e.Key == VirtualKey.Up)
            {
                Up();
                e.Handled = true;
            }
            else if (ctrl && e.Key == VirtualKey.F)
            {
                Search.Focus(FocusState.Keyboard);
                e.Handled = true;
            }
            // Also when the folder has just been picked in the tree and the focus is still there.
            else if (ctrl && e.Key == VirtualKey.V && _page == "Folders" && FocusManager.GetFocusedElement(XamlRoot) is not TextBox)
            {
                _ = Do("paste");
                e.Handled = true;
            }
            else if (e.Key == VirtualKey.F2 && _page != "Settings" && InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down))
            {
                _ = Do("batch");
                e.Handled = true;
            }
        };
        _lib.Open(S.EffectiveSources);
        Go(page ?? (openFolder ? "Folders" : S.StartPage is "Folders" or "Favorites" ? S.StartPage : "Gallery"));
    }

    void Go(string page) => Nav.SelectedItem = Nav.MenuItems.Concat(Nav.FooterMenuItems).OfType<NavigationViewItem>().First(i => (string)i.Tag == page);

    void Nav_SelectionChanged(NavigationView s, NavigationViewSelectionChangedEventArgs e)
    {
        if ((e.SelectedItem as NavigationViewItem)?.Tag is not string page || page == _page)
            return;
        _page = page;
        var folders = page == "Folders";
        var settings = page == "Settings";
        if (!settings)
            S.StartPage = page;
        Browser.Visibility = settings ? Visibility.Collapsed : Visibility.Visible;
        SettingsHost.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
        Search.Visibility = settings ? Visibility.Collapsed : Visibility.Visible;
        Gallery.Visibility = folders ? Visibility.Collapsed : Visibility.Visible;
        FolderHost.Visibility = PathPanel.Visibility = folders ? Visibility.Visible : Visibility.Collapsed;
        TitlePanel.Visibility = folders ? Visibility.Collapsed : Visibility.Visible;
        DeepBtn.Visibility = SortBtn.Visibility = NewFolderBtn.Visibility = BatchBtn.Visibility = PreviewBtn.Visibility = folders ? Visibility.Visible : Visibility.Collapsed;
        ListBtn.Visibility = DeepBtn.Visibility;
        MosaicBtn.Visibility = folders ? Visibility.Collapsed : Visibility.Visible;
        TileSlider.IsEnabled = !folders || !S.FolderList;
        if (settings)
        {
            BuildSettings();
            return;
        }
        _tileBusy = true;
        TileSlider.Value = ActiveGrid.Tile;
        _tileBusy = false;
        if (folders)
        {
            Navigate(_folder!, false, true, _select);
            _select = null;
        }
        else
        {
            TitleText.Text = page == "Gallery" ? Tr("Gallery") : Tr("Favorites");
            FillGallery(true);
        }
        SelectionBar();
        // Arrow keys should move over the photos right away, not over the menu.
        FocusPhotos();
    }

    void FocusPhotos() => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
    {
        if (_page != "Settings")
            ActiveGrid.FocusGrid();
    });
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
                if (MediaItem.FromFile(p) is not { } m)
                    return;
                if (!Cache.Fill(m, known) && !m.Offline)
                {
                    MetaReader.Fill(m);
                    Cache.PutMeta([m]);
                }
                l.Add(m);
            });
            return l.ToList();
        });
        if (_asked != paths)
            return;
        MediaItem.Keep(found, _outside);
        _outside = found;
        if (_page == "Favorites")
            FillGallery(false);
    }

    void FillGallery(bool reset)
    {
        if (_closed)
            return;
        var q = Search.Text.Trim();
        var all = _lib.Items;
        IEnumerable<MediaItem> src = all;
        if (_page == "Favorites")
        {
            var inside = all.Where(m => S.Favorites.Contains(m.Path)).ToList();
            var have = inside.Select(m => m.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var outside = S.Favorites.Where(p => !have.Contains(p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (reset || !outside.SetEquals(_asked))
                _ = FindOutside(outside);
            src = inside.Concat(_outside.Where(m => outside.Contains(m.Path))).OrderByDescending(m => m.Date);
        }
        var list = src.Where(m => Pass(m) && Match(m, q)).ToList();
        Gallery.EmptyMessage = q.Length > 0 ? Tr("Nothing found") : _page == "Favorites" ? Tr("Click the heart below a photo and it will appear here")
            : _lib.Loading ? Tr("Collecting photos and videos…") : Tr("No photos or videos in the selected folders. You can add folders in Settings.");
        Gallery.SetItems(list, reset);
        Busy.IsActive = _lib.Loading;
        CountText.Text = list.Count == 0 ? "" : Count(list);
    }

    internal static string Count(IReadOnlyCollection<MediaItem> l)
    {
        int v = l.Count(m => m.IsVideo), p = l.Count(m => m.Kind == MediaKind.Image);
        return string.Join(", ", new[] { p > 0 ? Tr(p == 1 ? "{0:N0} photo" : "{0:N0} photos", p) : null, v > 0 ? Tr(v == 1 ? "{0:N0} video" : "{0:N0} videos", v) : null }.Where(x => x != null));
    }

    // ---- folders ----

    int _navigate;
    bool _closed;
    string? _select;

    /// <param name="file">Select this one when the folder is open.</param>
    async void Navigate(string path, bool history, bool syncTree = true, string? file = null)
    {
        var ticket = ++_navigate;
        var ask = Task.Run(() => Directory.Exists(path) ? (true, Watcher(path)) : (false, null));
        if (await Task.WhenAny(ask, Task.Delay(300)) != ask && ticket == _navigate && !_closed)
        {
            _load.Cancel();
            _listing = true;
            Waiting(path, 0);
        }   // the drive is asleep or gone
        var (there, watch) = await ask;
        if (ticket != _navigate || _closed)
        {
            watch?.Dispose();
            return;
        }
        if (!there && _watch == null && _listed == null && !history)   // the last folder of the day before
        {
            path = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            watch = Watcher(path);
        }
        var from = _folder;
        if (history && _folder != null && _folder != path)
            _back.Push(_folder);
        BackBtn.IsEnabled = _back.Count > 0;
        _folder = S.LastFolder = path;
        var crumbs = new List<string>();
        for (var d = new DirectoryInfo(path); d != null; d = d.Parent)
            crumbs.Insert(0, d.Name.TrimEnd('\\'));
        Crumbs.ItemsSource = crumbs;
        if (syncTree)
            Tree.Show(path);
        _watch?.Dispose();
        _watch = watch;
        _ = LoadFolder(true, file ?? from);
    }

    FileSystemWatcher? Watcher(string path)
    {
        try
        {
            var w = new FileSystemWatcher(path) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite };
            // Waits for a pause, but shows a long copying as it goes
            void Bump() => DispatcherQueue.TryEnqueue(() =>
            {
                if (!_watchDelay.IsEnabled)
                    _bumped = Environment.TickCount64;
                else if (Environment.TickCount64 - _bumped > 5000)
                    return;
                _watchDelay.Start();
            });
            w.Created += (_, _) => Bump();
            w.Deleted += (_, _) => Bump();
            w.Renamed += (_, _) => Bump();
            w.Changed += (_, _) => Bump();
            w.EnableRaisingEvents = true;
            return w;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }
    long _bumped;
    List<MediaItem> _files = [];

    bool _listing, _again;   // the folder is being read, and something in it has changed since then
    bool _fresh;             // the next list begins at the top, also when it comes only after an interruption
    string? _from, _listed;  // the folder on the screen

    /// <summary>Nothing of the folder before may stay on the screen, or it looks as if the click had not worked.</summary>
    void Waiting(string dir, int found)
    {
        if (_listed != null && Place.Same(_listed, dir))
        {
            FolderBusy.IsActive = true;
            return;
        }   // the same folder, but in another way
        FolderGrid.EmptyMessage = found > 0 ? Tr("Reading the folder… {0:N0}", found) : Tr("Reading the folder…");
        FolderGrid.Waiting = true;
        if (_listed != null || FolderGrid.Count > 0)
            Empty();
    }

    void Empty()
    {
        _prev.Cancel();
        PreviewCanvas.SetImage(null, 0, 0);
        PreviewText.Text = "";
        _listed = null;
        _files = [];
        FolderGrid.SetItems([], true);
        FolderCount.Text = "";
    }

    /// <param name="reset">From the top. Otherwise the list stays where it is.</param>
    /// <param name="cameFrom">Selected then.</param>
    async Task LoadFolder(bool reset, string? cameFrom = null)
    {
        if (_folder is not { } dir || _closed)
            return;
        _load.Cancel();
        var ct = (_load = new CancellationTokenSource()).Token;
        if (reset)
            (_fresh, _from) = (true, cameFrom);
        _listing = true;
        _again = false;
        DatesBusy.IsActive = false;
        var (deep, q, before, lines, by) = (_deep, Search.Text.Trim(), _files, S.FolderList, S.FolderSort);
        var byDate = deep && !lines || by == SortBy.Date;
        var found = 0;
        try
        {
            var listing = Task.Run(() =>
            {
                FileScan.Open(dir);
                var r = new List<MediaItem>();
                if (!deep && q.Length == 0)
                    r.AddRange(FileScan.Folders(dir));
                r.AddRange(FileScan.Media(dir, deep || q.Length > 0, ct, n => found = n).Where(m => q.Length == 0 || Match(m, q)));
                MediaItem.Keep(r, before);
                List<MediaItem> unread = [];
                if (deep || lines || byDate)
                {
                    var known = Cache.LoadMeta(dir);
                    unread = r.Where(m => !m.IsFolder && !m.Read && !Cache.Fill(m, known) && !m.Offline).ToList();
                }
                return (Sorted(r), unread);
            }, ct);
            while (await Task.WhenAny(listing, Task.Delay(300, ct)) != listing)
            {
                if (ct.IsCancellationRequested)
                    return;
                if (_fresh)
                    Waiting(dir, found);
            }
            var (list, unread) = await listing;
            if (ct.IsCancellationRequested)
                return;
            // The files do not wait for their dates, unless these come at once
            var dates = unread.Count == 0 ? Task.CompletedTask : Task.Run(() => Library.ReadDates(unread, ct, background: true), ct);
            if (byDate && unread.Count > 0 && await Task.WhenAny(dates, Task.Delay(400, ct)) == dates && dates.IsCompletedSuccessfully)
                list = await Task.Run(() => Sorted(list));
            if (ct.IsCancellationRequested)
                return;
            Show(list);
            _listing = false;
            if (_again)
                _watchDelay.Start();
            if (dates.IsCompleted)
                return;
            DatesBusy.IsActive = true;
            while (await Task.WhenAny(dates, Task.Delay(500, ct)) != dates)
            {
                if (ct.IsCancellationRequested)
                    return;
                if (lines)
                    FolderGrid.ShowDetails();
            }
            await dates;
            if (ct.IsCancellationRequested)
                return;
            DatesBusy.IsActive = false;
            if (lines)
                FolderGrid.ShowDetails();
            if (!byDate)
                return;
            while (true)
            {
                var was = _files;
                var sorted = await Task.Run(() => Sorted(was));
                if (ct.IsCancellationRequested)
                    return;
                if (was != _files)
                    continue;   // renamed meanwhile
                _files = sorted;
                FolderGrid.Reorder([.. _files.Where(Pass)]);
                return;
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (Exception e)
        {
            if (e is not (UnauthorizedAccessException or DirectoryNotFoundException or DriveNotFoundException))
                Paths.LogError("folder", e);
            DatesBusy.IsActive = false;
            if (!_listing)
                return;   // the files are there
            (_listing, _fresh) = (false, false);
            FolderBusy.IsActive = FolderGrid.Waiting = false;
            FolderGrid.EmptyMessage = e switch
            {
                UnauthorizedAccessException => Tr("Windows does not allow this folder to be opened"),
                DirectoryNotFoundException or DriveNotFoundException => Tr("The folder is not available"),
                _ => Tr("The folder could not be read: {0}", e.Message)
            };
            Empty();
        }

        List<MediaItem> Sorted(List<MediaItem> all)
        {
            var media = all.Where(m => !m.IsFolder).ToList();
            if (deep)
                media = Library.Together(media);
            else
                FileScan.Sort(media, by, S.FolderSortDesc);
            return [.. all.Where(m => m.IsFolder), .. media];
        }

        void Show(List<MediaItem> list)
        {
            var top = _fresh || _listed == null;
            _files = list;
            _listed = dir;
            _fresh = false;
            FolderBusy.IsActive = FolderGrid.Waiting = false;
            FolderGrid.Dated = deep && !lines;
            FolderGrid.ShowNames = !deep;
            FolderGrid.ShowSort(by, S.FolderSortDesc);
            FolderGrid.EmptyMessage = q.Length > 0 ? Tr("Nothing found") : Tr("No photos or videos here");
            List<MediaItem> seen = [.. list.Where(Pass)];
            FolderGrid.SetItems(seen, top);
            FolderCount.Text = Count(seen);
            if (top)
            {
                PreviewCanvas.SetImage(null, 0, 0);
                PreviewText.Text = Tr("Select a photo");
                // Going up puts the cursor on the folder we came from, closing the viewer on the last file.
                if (_from != null)
                    FolderGrid.Reveal(_from);
                _from = null;
                Preview.Visibility = S.FolderPreview ? Visibility.Visible : Visibility.Collapsed;
            }
            else if (FolderGrid.Current == null)
                PreviewText.Text = Tr("Select a photo");
        }
    }

    /// <summary>A drive has been connected or removed.</summary>
    public async void DriveChanged(string path, bool there)
    {
        await Tree.DriveChanged(path, there);
        if (_closed)
            return;
        if (S.EffectiveSources.Any(s => Place.Inside(s, path)))
            _lib.Rescan();
        if (_page == "Folders" && _folder != null && Place.Inside(_folder, path))
            Navigate(_folder, false);
    }

    async Task ShowPreview(MediaItem? m)
    {
        _prev.Cancel();
        if (!S.FolderPreview || m == null)
            return;
        if (m.IsFolder)
        {
            PreviewCanvas.SetImage(null, 0, 0);
            PreviewText.Text = m.Name;
            return;
        }
        var ct = (_prev = new CancellationTokenSource()).Token;
        try
        {
            await Task.Delay(60, ct);
            if (!m.Read && !m.Offline)
                await Task.Run(() => MetaReader.Fill(m), ct);
            var thumb = m.IsVideo ? await Task.Run(() => Cache.GetThumb(Cache.Key(m)), ct) : null;
            var d = m.IsVideo ? null : await Task.Run(() => ImageLoader.Load(m.Path, 900, ct), ct);
            if (ct.IsCancellationRequested)
                return;
            var dev = CanvasDevice.GetSharedDevice();
            if (d != null)
            {
                PreviewCanvas.SetImage(CanvasBitmap.CreateFromBytes(dev, d.Pixels, d.Width, d.Height, Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized), d.Width, d.Height);
                m.Width = d.FullWidth;
                m.Height = d.FullHeight;
            }
            else if (thumb != null)
            {
                using var ms = new MemoryStream(thumb.Data);
                var b = await CanvasBitmap.LoadAsync(dev, ms.AsRandomAccessStream());
                if (ct.IsCancellationRequested)
                    return;
                PreviewCanvas.SetImage(b, (int)b.SizeInPixels.Width, (int)b.SizeInPixels.Height);
            }
            else
                PreviewCanvas.SetImage(null, 0, 0);
            PreviewText.Text = (m.Width > 0 ? $"{m.Width} × {m.Height}  ·  " : "") + ViewerView.SizeText(m.Size) + $"  ·  {m.Date:dd.MM.yyyy HH:mm}";
        }
        catch (OperationCanceledException) { }
        catch { PreviewCanvas.SetImage(null, 0, 0); PreviewText.Text = m.Name; }
    }

    void Back()
    {
        if (_page == "Folders" && _back.Count > 0)
            Navigate(_back.Pop(), false);
    }
    void Up()
    {
        if (_page == "Folders" && _folder != null && Path.GetDirectoryName(_folder) is { } p)
            Navigate(p, true);
    }

    // ---- opening ----

    void Open(MediaGrid g, MediaItem m)
    {
        if (m.IsFolder)
        {
            Navigate(m.Path, true);
            return;
        }
        // With several items selected, only they are shown.
        var list = g.SelectedCount > 1 ? g.Selected.Where(x => !x.IsFolder).ToList() : g.Media.ToList();
        var i = list.IndexOf(m);
        if (i < 0)
        {
            list = [.. g.Media];
            i = list.IndexOf(m);
        }
        var whole = g == FolderGrid && g.SelectedCount <= 1 && !_deep && _filter == 0 && Search.Text.Trim().Length == 0;
        if (i >= 0)
            _win.OpenViewer(list, i, whole ? (S.FolderSort, S.FolderSortDesc) : null, g == FolderGrid && _deep ? _folder : null);
    }

    /// <summary>The viewer opens: nothing more is read for the page behind it.</summary>
    public void Pause()
    {
        BackgroundReading.Paused = true;
        Gallery.Pause();
        FolderGrid.Pause();
    }

    /// <param name="last">The file that was open.</param>
    /// <param name="folder">The folder chosen in the sidebar of the viewer.</param>
    /// <param name="deep">With its subfolders.</param>
    /// <param name="toFolder">Go there also from the gallery.</param>
    public void Returned(string? last, string? folder, bool deep, bool toFolder)
    {
        BackgroundReading.Paused = false;
        Loaded1(() =>
        {
            _win.Passthrough(Search);
            if (folder != null && (_page == "Folders" ? deep != _deep || !Place.Same(folder, _folder!) : toFolder))
            {
                DeepBtn.IsChecked = _deep = deep;
                if (_page == "Folders")
                {
                    Navigate(folder, true, true, last);
                    FolderGrid.FocusGrid();
                }
                else
                {
                    (_folder, _select) = (folder, last);
                    Go("Folders");
                }
                return;
            }
            if (_page is "Gallery" or "Favorites")
                FillGallery(false);
            ActiveGrid.Repaint();
            if (last != null)
                ActiveGrid.Reveal(last);
        });
        void Loaded1(Action a) => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => a());
    }

    public void OnFilesGone(IReadOnlyList<string> p)
    {
        foreach (var x in p)
            S.Favorites.Remove(x);
        _lib.Remove(p);
        if (_page == "Folders")
            _ = LoadFolder(false);
        else if (_page != "Settings")
            FillGallery(false);
    }

    /// <summary>By the batch rename, here or in the viewer.</summary>
    /// <param name="now">The files under their new names, by the old paths.</param>
    public void OnRenamed(IReadOnlyDictionary<string, MediaItem> now)
    {
        List<MediaItem> New(IEnumerable<MediaItem> l) => [.. l.Select(m => now.GetValueOrDefault(m.Path, m))];
        _lib.Renamed(now);
        _files = New(_files);
        _outside = New(_outside);
        Gallery.Renamed(now);
        FolderGrid.Renamed(now);
        if (_page == "Folders")
            _ = LoadFolder(false);
        else if (_page != "Settings")
            FillGallery(false);
    }

    async Task BatchRename(MediaGrid g)
    {
        var chosen = g.Targets.Where(m => !m.IsFolder).ToList();
        var scopes = new List<(string, IReadOnlyList<MediaItem>)>();
        if (g.SelectedCount > 1 && chosen.Count > 0)
            scopes.Add((Tr("Selected ({0:N0})", chosen.Count), chosen));
        if (g == FolderGrid && g.Media.ToList() is { Count: > 0 } all)
            scopes.Add((Tr("All files shown ({0:N0})", all.Count), all));
        if (g.SelectedCount <= 1 && chosen.Count == 1)
            scopes.Add((Tr("Only “{0}”", chosen[0].Name), chosen));
        if (scopes.Count == 0)
        {
            Say(g == FolderGrid ? Tr("No photos or videos here") : Tr("Select photos or videos first"));
            return;
        }
        await _win.BatchRename(scopes);
        g.FocusGrid();
    }

    // ---- commands ----

    void SelectionBar()
    {
        var n = ActiveGrid.SelectedCount;
        var on = n > 1;
        SelTools.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        ViewTools.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        SelText.Text = Tr("Selected: {0}", n);
    }

    void Say(string s, InfoBarSeverity k = InfoBarSeverity.Informational)
    {
        Note.Severity = k;
        Note.Message = s;
        Note.IsOpen = true;
        DispatcherQueue.CreateTimer().Apply(t =>
        {
            t.Interval = TimeSpan.FromSeconds(4);
            t.IsRepeating = false;
            t.Tick += (_, _) =>
            {
                if (Note.Message == s)
                    Note.IsOpen = false;
            };
            t.Start();
        });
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
                case "clear":
                    g.ClearSelection();
                    return;
                case "refresh":
                    if (_page == "Folders")
                    {
                        _ = Tree.CheckDrives();
                        if (_listed != null)
                            await LoadFolder(false);
                        else if (_folder != null)
                            Navigate(_folder, false);
                    }
                    else
                    {
                        ThumbService.Reset();
                        _lib.Rescan();
                    }
                    return;
                case "up":
                    Up();
                    return;
                case "batch":
                    await BatchRename(g);
                    return;
                case "paste":
                    if (_page != "Folders" || _folder is not { } here)
                        return;
                    var (files, move) = await Shell.Clipped();
                    if (files.Count > 0)
                        await Transfer(files, here, move);
                    return;
            }
            if (t.Count == 0)
                return;
            switch (a)
            {
                case "openwith":
                    Shell.OpenWith(paths[0]);
                    break;
                case "reveal":
                    Shell.Reveal(paths[0]);
                    break;
                case "properties":
                    Shell.Properties(_win.Hwnd, paths[0]);
                    break;
                case "copy" or "cut":
                    Say(Tr(a == "cut" ? "Cut: {0}" : "Copied: {0}", await Shell.CopyToClipboard(paths, a == "cut")));
                    break;
                case "favorite":
                    var media = t.Where(m => !m.IsFolder).ToList();
                    var add = media.Any(m => !S.Favorites.Contains(m.Path));
                    foreach (var m in media)
                        if (add)
                            S.Favorites.Add(m.Path);
                        else
                            S.Favorites.Remove(m.Path);
                    S.Save();
                    if (_page == "Favorites")
                        FillGallery(false);
                    else
                        g.Repaint();
                    break;
                case "delete":
                    if (S.ConfirmDelete && !await _win.Confirm(paths.Count == 1 ? Tr("Delete “{0}”?", t[0].Name) : Tr("Delete selected items ({0})?", paths.Count), Tr("The files will be moved to the Recycle Bin."), Tr("Delete")))
                        return;
                    await _win.DeleteFiles(paths);
                    OnFilesGone([.. paths.Where(p => !File.Exists(p) && !Directory.Exists(p))]);
                    g.FocusGrid();
                    break;
                case "rename":
                    var old = t[0];
                    if (await _win.Ask(Tr("Rename"), old.Name, Tr("Rename")) is not { Length: > 0 } name || name == old.Name)
                        return;
                    if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    {
                        Say(Tr("The name contains characters that are not allowed"), InfoBarSeverity.Error);
                        return;
                    }
                    var to = Path.Combine(Path.GetDirectoryName(old.Path)!, name);
                    if (!string.Equals(to, old.Path, StringComparison.OrdinalIgnoreCase) && (File.Exists(to) || Directory.Exists(to)))
                    {
                        Say(Tr("A file with this name already exists"), InfoBarSeverity.Error);
                        return;
                    }
                    if (old.IsFolder)
                        Directory.Move(old.Path, to);
                    else
                        File.Move(old.Path, to);
                    if (S.MoveFavorites(old.Path, to))
                        S.Save();
                    if (_page == "Folders")
                    {
                        await LoadFolder(false);
                        g.Reveal(to);
                    }
                    else
                        _lib.Rescan();
                    break;
                case "copyto" or "moveto":
                    if (await _win.PickFolder() is not { } dir)
                        return;
                    if (await Transfer(paths, dir, a == "moveto"))
                        Say(Tr("Done"));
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
            foreach (var p in gone)
                if (Path.Combine(dir, Path.GetFileName(p.TrimEnd('\\'))) is var to && Exists(to))
                    hearts |= S.MoveFavorites(p, to);
            if (hearts)
                S.Save();
            OnFilesGone(gone);
        }
        else if (_page == "Folders")
            await LoadFolder(false);
        if (!ok)
            Say(Tr(move ? "Not everything has been moved" : "Not everything has been copied"), InfoBarSeverity.Warning);
        return ok;
    }

    void SaveTile(double v)
    {
        if (_page == "Folders")
            S.FolderTile = v;
        else
            S.GalleryTile = v;
        _tileBusy = true;
        TileSlider.Value = v;
        _tileBusy = false;
    }

    void Cmd_Click(object s, RoutedEventArgs e) => _ = Do((string)((FrameworkElement)s).Tag);
    void Back_Click(object s, RoutedEventArgs e) => Back();
    void Up_Click(object s, RoutedEventArgs e) => Up();
    void Search_TextChanged(AutoSuggestBox s, AutoSuggestBoxTextChangedEventArgs e)
    {
        _searchDelay.Stop();
        _searchDelay.Start();
    }
    void Deep_Click(object s, RoutedEventArgs e)
    {
        _deep = DeepBtn.IsChecked == true;
        _ = LoadFolder(true);
    }
    void Mosaic_Click(object s, RoutedEventArgs e)
    {
        S.Mosaic = Gallery.Mosaic = MosaicBtn.IsChecked == true;
        Gallery.Relayout();
    }
    void List_Click(object s, RoutedEventArgs e)
    {
        S.FolderList = ListBtn.IsChecked == true;
        TileSlider.IsEnabled = !S.FolderList;
        FolderGrid.Dated = _deep && !S.FolderList;
        FolderGrid.Lines = S.FolderList;
        _ = LoadFolder(false);
        FolderGrid.FocusGrid();
    }
    void Preview_Click(object s, RoutedEventArgs e)
    {
        S.FolderPreview = PreviewBtn.IsChecked == true;
        Preview.Visibility = S.FolderPreview ? Visibility.Visible : Visibility.Collapsed;
        _ = ShowPreview(FolderGrid.Current);
    }

    void Filter_Click(object s, RoutedEventArgs e)
    {
        var i = (MenuFlyoutItem)s;
        _filter = int.Parse((string)i.Tag);
        FilterBtn.Content = i.Text;
        if (_page == "Folders")
            _ = LoadFolder(true);
        else
            FillGallery(true);
    }

    void Crumbs_ItemClicked(BreadcrumbBar s, BreadcrumbBarItemClickedEventArgs e)
    {
        var d = new DirectoryInfo(_folder!);
        for (var n = ((List<string>)Crumbs.ItemsSource).Count - 1 - e.Index; n > 0 && d.Parent != null; n--)
            d = d.Parent;
        Navigate(d.FullName, true);
    }

    void Sort_Click(object s, RoutedEventArgs e)
    {
        var f = new MenuFlyout();
        foreach (var (by, text) in new[] { (SortBy.Name, Tr("Name")), (SortBy.Date, Tr("Date taken")), (SortBy.Size, Tr("Size")), (SortBy.Type, Tr("Type")) })
        {
            var i = new RadioMenuFlyoutItem { Text = text, GroupName = "by", IsChecked = S.FolderSort == by };
            i.Click += (_, _) =>
            {
                S.FolderSort = by;
                _ = LoadFolder(true);
            };
            f.Items.Add(i);
        }
        f.Items.Add(new MenuFlyoutSeparator());
        foreach (var (desc, text) in new[] { (false, Tr("Ascending")), (true, Tr("Descending")) })
        {
            var i = new RadioMenuFlyoutItem { Text = text, GroupName = "dir", IsChecked = S.FolderSortDesc == desc };
            i.Click += (_, _) =>
            {
                S.FolderSortDesc = desc;
                _ = LoadFolder(true);
            };
            f.Items.Add(i);
        }
        f.ShowAt(SortBtn);
    }

    async void NewFolder_Click(object s, RoutedEventArgs e)
    {
        try
        {
            if (_folder == null || await _win.Ask(Tr("New folder"), Tr("New folder"), Tr("Create")) is not { Length: > 0 } n)
                return;
            var p = Path.Combine(_folder, n);
            Directory.CreateDirectory(p);
            await LoadFolder(false);
            FolderGrid.Reveal(p);
        }
        catch (Exception x) { Say(x.Message, InfoBarSeverity.Error); }
    }

    // ---- settings ----

    void BuildSettings()
    {
        var l = SettingsList.Children;
        l.Clear();
        void Head(string t) => l.Add(new TextBlock { Text = t, Style = App.Look("BodyStrongTextBlockStyle"), Margin = new(0, 20, 0, 6) });
        TextBlock? Card(string title, string? note, FrameworkElement? c)
        {
            var g = new Grid { ColumnSpacing = 16 };
            g.ColumnDefinitions.Add(new()
            {
                Width = new(1, GridUnitType.Star)
            });
            g.ColumnDefinitions.Add(new()
            {
                Width = GridLength.Auto
            });
            var t = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            t.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap });
            var small = note == null ? null : new TextBlock { Text = note, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.7 };
            if (small != null)
                t.Children.Add(small);
            g.Children.Add(t);
            if (c != null)
            {
                c.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(c, 1);
                g.Children.Add(c);
            }
            if (c is ComboBox or ToggleSwitch)
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(c, title);
            l.Add(new Border { Child = g, Style = App.Look("Card") });
            return small;
        }
        async void NoteIfGone(string p, TextBlock note)
        {
            note.Visibility = Visibility.Collapsed;
            if (!await Task.Run(() => Directory.Exists(p)))
                note.Visibility = Visibility.Visible;
        }
        void Switch(string title, string? note, bool v, Action<bool> set)
        {
            var t = new ToggleSwitch { IsOn = v, OnContent = "", OffContent = "", MinWidth = 0 };
            t.Toggled += (_, _) =>
            {
                set(t.IsOn);
                S.Save();
            };
            Card(title, note, t);
        }
        // While its list is open, a box without a width of its own gets small, and the list opens beside its place
        ComboBox Choice(int selected, params string[] items)
        {
            var widest = items.Max(x =>
            {
                var b = new TextBlock { Text = x };
                b.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
                return b.DesiredSize.Width;
            });
            return new()
            {
                ItemsSource = items,
                SelectedIndex = selected,
                MinWidth = Math.Ceiling(widest) + 52
            };   // the arrow and the edges
        }
        Button Btn(string text, Action a)
        {
            var b = new Button { Content = text };
            b.Click += (_, _) => a();
            return b;
        }

        l.Add(new TextBlock { Text = Tr("Settings"), Style = App.Look("TitleTextBlockStyle") });

        Head(Tr("Gallery folders"));
        foreach (var p in S.EffectiveSources)
            NoteIfGone(p, Card(p, Tr("The folder is not available"), Btn(Tr("Remove"), () =>
            {
                S.Sources = [.. S.EffectiveSources.Where(x => x != p)];
                Sources();
            }))!);
        Card(Tr("Add a folder"), Tr("Photos and videos from it and all its subfolders will appear in the gallery"), Btn(Tr("Choose…"), async () =>
        {
            if (await _win.PickFolder() is { } d && !S.EffectiveSources.Contains(d, StringComparer.OrdinalIgnoreCase))
            {
                S.Sources = [.. S.EffectiveSources, d];
                Sources();
            }
        }));
        void Sources()
        {
            S.Save();
            _lib.Open(S.EffectiveSources);
            BuildSettings();
        }

        Head(Tr("Viewing"));
        var lang = Choice(S.Language == "ru" ? 1 : 0, "English", "Русский");
        lang.SelectionChanged += (_, _) =>
        {
            S.Language = lang.SelectedIndex == 1 ? "ru" : "en";
            S.Save();
            Loc.Set(S.Language);
            DispatcherQueue.TryEnqueue(_win.ReloadShell);
        };
        Card(Tr("Language"), null, lang);
        var theme = Choice(S.Theme == "Light" ? 1 : S.Theme == "Dark" ? 2 : 0, Tr("Same as Windows"), Tr("Light"), Tr("Dark"));
        theme.SelectionChanged += (_, _) =>
        {
            S.Theme = theme.SelectedIndex switch
            {
                1 => "Light",
                2 => "Dark",
                _ => "System"
            };
            S.Save();
            _win.ApplyTheme();
        };
        Card(Tr("Theme"), null, theme);
        var wheel = Choice(S.WheelFlips ? 0 : 1, Tr("Next / previous"), Tr("Zoom"));
        wheel.SelectionChanged += (_, _) =>
        {
            S.WheelFlips = wheel.SelectedIndex == 0;
            S.Save();
        };
        Card(Tr("Mouse wheel"), Tr("Over the picture. Hold Ctrl for the other action. Over the bar below it the wheel always goes to the next or previous file. While you hold the left button on a picture, it goes to the next or previous file and the zoom stays. With Shift it changes the zoom"), wheel);
        Switch(Tr("Show filmstrip"), Tr("Thumbnails of the other files at the bottom of the viewer. Press F to toggle"), S.ShowFilmstrip, v => S.ShowFilmstrip = v);
        var side = Choice((int)S.SideShows, Tr("Only folders"), Tr("Files inside the folders"), Tr("Folders above, files below"));
        side.SelectionChanged += (_, _) =>
        {
            S.SideShows = (SideShows)side.SelectedIndex;
            S.Save();
        };
        Card(Tr("Sidebar of the viewer"), Tr("To the left of the picture. Click a folder to look through it. Press B to show or hide the sidebar"), side);
        Switch(Tr("Play videos automatically"), null, S.AutoplayVideo, v => S.AutoplayVideo = v);
        Switch(Tr("Decode videos on the graphics card"), Tr("Faster and saves power. If Safelight crashes during a video, it switches this off itself at the next start"), S.VideoOnCard, v => S.VideoOnCard = v);
        Switch(Tr("Ask before deleting"), Tr("Files go to the Recycle Bin. Where there is none, Safelight always asks first"), S.ConfirmDelete, v => S.ConfirmDelete = v);

        Head("Windows");
        var reg = Shell.Registered;
        var bs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        bs.Children.Add(Btn(reg ? Tr("Choose formats…") : Tr("Turn on…"), () =>
        {
            Shell.Register();
            Shell.OpenUri("ms-settings:defaultapps?registeredAppUser=Safelight");
            BuildSettings();
        }));
        if (Shell.RegisteredExe != null)
            bs.Children.Add(Btn(Tr("Remove"), () =>
            {
                Shell.Unregister();
                BuildSettings();
            }));
        Card(Tr("Open photos and videos in Safelight by default"), Tr("Adds Safelight to the Windows app list (registry entries of the current user) and opens Windows Settings, where you confirm the choice. “Remove” deletes these entries."), bs);
        if (Thumbnails.Available)
            Switch(Tr("Picture previews in Explorer"), Tr("Files that open in Safelight by default show the picture itself instead of the app icon, also in the table view. Windows makes the thumbnails, Safelight adds the formats it does not know. Only the registry entries of Safelight are used; turning it off deletes them."), Thumbnails.Enabled, Thumbnails.Set);

        Head(Tr("Storage"));
        Card(Tr("Thumbnail cache"), $"{ViewerView.SizeText(Cache.Bytes)}  ·  {Paths.Data}", Btn(Tr("Clear"), async () =>
        {
            await Task.Run(Cache.Clear);
            ThumbService.Reset();
            BuildSettings();
            _lib.Rescan();
        }));
        Card($"Safelight {typeof(App).Assembly.GetName().Version?.ToString(3)}", Tr("Portable: settings and cache are kept in the Data folder next to the app"), Btn(Tr("Open folder"), () => Shell.OpenFolder(Paths.App)));
    }

    async Task MatchMonitor()
    {
        await PreviewCanvas.Drawn;
        if (!_closed)
            PreviewCanvas.Colours = _win.Colours;
    }

    /// <summary>The window is closing: nothing may touch it any more.</summary>
    public void Close()
    {
        _closed = true;
        _searchDelay.Stop();
        _watchDelay.Stop();
        _load.Cancel();
        _prev.Cancel();
        _watch?.Dispose();
        _lib.Dispose();
        Gallery.Stop();
        FolderGrid.Stop();
        Tree.Close();
        PreviewCanvas.Colours = null;
    }
}

static class Ext
{
    public static void Apply<T>(this T t, Action<T> a) => a(t);
}
