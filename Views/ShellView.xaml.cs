using Safelight.Core;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;
using static Safelight.Core.Loc;

namespace Safelight.Views;

/// <summary>The main page: the menu at the side and what it opens. Its other parts: Gallery, Folders, Commands.</summary>
public sealed partial class ShellView : UserControl
{
    readonly MainWindow _win;
    readonly Library _lib = new();
    readonly Delay _search, _note;
    string _page = "";
    int _filter;             // 1: only photos, 2: only videos
    bool _movingSlider, _closed;
    bool _covered;           // by the viewer

    public UIElement TitleBar => Top;
    static Settings S => Settings.Current;
    MediaGrid ActiveGrid => _page == "Folders" ? FolderGrid : Gallery;

    /// <param name="file">Selected in the folder when it is shown.</param>
    /// <param name="deep">With the subfolders.</param>
    public ShellView(MainWindow win, string? folder, bool openFolder, string? page = null, string? file = null, bool deep = false)
    {
        _search = new(200, () => Refill(false));
        _note = new(4000, () => Note.IsOpen = false);
        // A folder in which something is always being written must be read to the end all the same
        _changed = new(700, () =>
        {
            if (_listing)
                _again = true;
            else if (_page == "Folders")
                _ = LoadFolder(false);
        });
        InitializeComponent();
        _win = win;
        _folder = folder ?? S.LastFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        _select = file;
        DeepBtn.IsChecked = _deep = deep;
        Gallery.Tile = S.GalleryTile;
        Gallery.Mosaic = S.Mosaic;
        FolderGrid.Tile = S.FolderTile;
        PreviewBtn.IsChecked = S.FolderPreview;
        MosaicBtn.IsChecked = S.Mosaic;
        ListBtn.IsChecked = FolderGrid.Lines = S.FolderList;
        TreeCol.Width = new(S.TreeWidth);
        ListenToGrids();
        Tree.Picked += path => Navigate(path, true, false);
        _lib.Changed += () => DispatcherQueue.TryEnqueue(() => { if (_page is "Gallery" or "Favorites") FillGallery(false); });
        TileSlider.ValueChanged += (_, e) =>
        {
            if (_movingSlider)
                return;
            ActiveGrid.Tile = e.NewValue;
            SaveTile(e.NewValue);
        };
        Splitter.ManipulationDelta += (_, e) => TreeCol.Width = new(S.TreeWidth = Math.Clamp(TreeCol.ActualWidth + e.Delta.Translation.X, 160, 640));
        Splitter.PointerEntered += (_, _) => ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        Splitter.PointerExited += (_, _) => ProtectedCursor = null;
        Search.SizeChanged += (_, _) => { if (IsLoaded) _win.Passthrough(Search); };
        Loaded += (_, _) =>
        {
            _win.Passthrough(Search);
            ActiveGrid.FocusGrid();
        };
        PreviewKeyDown += OnKey;
        _ = MatchMonitor();
        Go(page ?? (openFolder ? "Folders" : S.StartPage is "Folders" or "Favorites" ? S.StartPage : "Gallery"));
    }

    void ListenToGrids()
    {
        foreach (var grid in new[] { Gallery, FolderGrid })
        {
            grid.Opened += m => Open(grid, m);
            grid.SelectionChanged += SelectionBar;
            grid.Action += command => _ = Do(command);
            grid.TileChanged += SaveTile;
        }
        FolderGrid.CurrentChanged += m => _ = ShowPreview(m);
        // As in Explorer: the same title again turns the order round, dates and sizes begin with the largest
        FolderGrid.SortAsked += by =>
        {
            var (now, desc) = Order;
            if (by == SortBy.Date && MediaItem.IsDate(now))
                by = now;   // one column for all three dates
            Order = (by, by == now ? !desc : by is SortBy.Date or SortBy.Size);
            _ = LoadFolder(true);
        };
        FolderGrid.FilesDropped += async (files, move) =>
        {
            if (_folder != null && files.Any(f => !Place.Same(Path.GetDirectoryName(f) ?? f, _folder)))   // not dropped where they were
                await Transfer(files, _folder, move);
        };
    }

    void OnKey(object s, KeyRoutedEventArgs e)
    {
        e.Handled = true;
        if (e.Key == VirtualKey.Left && Keys.Alt)
            Back();
        else if (e.Key == VirtualKey.Up && Keys.Alt)
            Up();
        else if (e.Key == VirtualKey.F && Keys.Ctrl)
            Search.Focus(FocusState.Keyboard);
        // Also when the folder has just been picked in the tree and the focus is still there.
        else if (e.Key == VirtualKey.V && Keys.Ctrl && _page == "Folders" && FocusManager.GetFocusedElement(XamlRoot) is not TextBox)
            _ = Do("paste");
        else if (e.Key == VirtualKey.F2 && Keys.Shift && _page != "Settings")
            _ = Do("batch");
        else
            e.Handled = false;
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
        _search.Stop();
        _note.Stop();
        _changed.Stop();
        _load.Cancel();
        _preview.Cancel();
        _watch?.Dispose();
        _lib.Dispose();
        Gallery.Stop();
        FolderGrid.Stop();
        Tree.Close();
        PreviewCanvas.Colours = null;
    }

    // ---- pages ----

    void Go(string page) => Nav.SelectedItem = Nav.MenuItems.Concat(Nav.FooterMenuItems).OfType<NavigationViewItem>().First(i => (string)i.Tag == page);

    void Nav_SelectionChanged(NavigationView s, NavigationViewSelectionChangedEventArgs e)
    {
        if ((e.SelectedItem as NavigationViewItem)?.Tag is not string page || page == _page)
            return;
        _page = page;
        Read(page);
        var folders = page == "Folders";
        var settings = page == "Settings";
        if (!settings)
            S.StartPage = page;
        Show(Browser, !settings);
        Show(Search, !settings);
        Show(SettingsHost, settings);
        foreach (var c in new FrameworkElement[] { FolderHost, PathPanel, DeepBtn, ListBtn, SortBtn, NewFolderBtn, BatchBtn, PreviewBtn })
            Show(c, folders);
        foreach (var c in new FrameworkElement[] { Gallery, TitlePanel, MosaicBtn })
            Show(c, !folders);
        TileSlider.IsEnabled = !folders || !S.FolderList;
        if (settings)
        {
            SettingsHost.Content ??= new SettingsPage(_win, _lib);
            ((SettingsPage)SettingsHost.Content).Fill();
            return;
        }
        MoveSlider(ActiveGrid.Tile);
        if (folders)
        {
            Navigate(_folder!, false, true, _select);
            _select = null;
        }
        else
        {
            // The favourites do without it
            if (page == "Gallery" && !_lib.Opened)
                _lib.Open(S.EffectiveSources);
            TitleText.Text = page == "Gallery" ? Tr("Gallery") : Tr("Favorites");
            FillGallery(true);
        }
        SelectionBar();
        // Arrow keys should move over the photos right away, not over the menu.
        FocusPhotos();
    }

    /// <summary>Files are read only for the page that is on the screen.</summary>
    /// <param name="page">Null: the viewer covers it.</param>
    void Read(string? page)
    {
        _covered = page == null;
        _lib.Reading.Open = page == "Gallery";
        _dates.Open = page == "Folders";
        if (page is not ("Gallery" or "Favorites"))
            Gallery.Pause();
        if (page != "Folders")
            FolderGrid.Pause();
        // The page with the folders begins anew when it is opened again. Behind the viewer it stays as it is, and only a list that was not ready is read afterwards
        if (page == "Folders" || _covered && !_listing)
            return;
        _load.Cancel();
        _again = _covered;
    }

    void FocusPhotos() => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
    {
        if (_page != "Settings")
            ActiveGrid.FocusGrid();
    });

    void Nav_ItemInvoked(NavigationView s, NavigationViewItemInvokedEventArgs e) => FocusPhotos();

    static void Show(UIElement e, bool on) => e.Visibility = on ? Visibility.Visible : Visibility.Collapsed;

    // ---- the viewer ----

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
    public void Pause() => Read(null);

    /// <param name="last">The file that was open.</param>
    /// <param name="folder">The folder chosen in the sidebar of the viewer.</param>
    /// <param name="deep">With its subfolders.</param>
    /// <param name="toFolder">Go there also from the gallery.</param>
    public void Returned(string? last, string? folder, bool deep, bool toFolder)
    {
        Read(_page);
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _win.Passthrough(Search);
            var onFolders = _page == "Folders";
            if (folder != null && (onFolders ? deep != _deep || !Place.Same(folder, _folder!) : toFolder))
            {
                DeepBtn.IsChecked = _deep = deep;
                if (onFolders)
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
            if (!onFolders || _again)
                Refill(false);
            ActiveGrid.Repaint();
            if (last != null)
                ActiveGrid.Reveal(last);
        });
    }

    /// <param name="reset">From the top.</param>
    void Refill(bool reset)
    {
        if (_page == "Folders")
            _ = LoadFolder(reset);
        else if (_page != "Settings")
            FillGallery(reset);
    }

    public void OnFilesGone(IReadOnlyList<string> paths)
    {
        S.Favorites.ExceptWith(paths);
        _lib.Remove(paths);
        if (_page != "Folders")
        {
            Refill(false);
            return;
        }
        var gone = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _files = [.. _files.Where(m => !gone.Contains(m.Path))];
        _again |= _listing;   // it may have been found before
        ShowFiles(false);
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
        Refill(false);
    }
}
