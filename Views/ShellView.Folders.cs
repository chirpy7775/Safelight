using Safelight.Core;
using Microsoft.Graphics.Canvas;
using Microsoft.UI.Xaml;
using static Safelight.Core.Loc;

namespace Safelight.Views;

/// <summary>The page with the folders: going through them, reading them, the preview at the side.</summary>
public sealed partial class ShellView
{
    readonly Stack<string> _back = new();
    string? _folder;
    bool _deep;                         // with the subfolders
    string? _listed, _from;             // the folder on the screen, and what is selected in the next one
    string? _select;                    // the same, until the page is open
    List<MediaItem> _files = [];
    bool _fresh;                        // the next list begins at the top, also when it comes only after an interruption
    bool _listing, _again;              // the folder is being read, and something in it has changed since then
    int _navigate;
    readonly Gate _dates = new();
    CancellationTokenSource _load = new(), _preview = new();
    FileSystemWatcher? _watch;
    readonly Delay _changed;            // the folder, on the disk
    long _firstChange;

    /// <summary>How the files are sorted. All subfolders together have their own order.</summary>
    Sorting Order
    {
        get => _deep ? (S.DeepSort, S.DeepSortDesc) : (S.FolderSort, S.FolderSortDesc);
        set
        {
            if (_deep)
                (S.DeepSort, S.DeepSortDesc) = value;
            else
                (S.FolderSort, S.FolderSortDesc) = value;
        }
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

    /// <param name="file">Select this one when the folder is open.</param>
    async void Navigate(string path, bool history, bool syncTree = true, string? file = null)
    {
        var ticket = ++_navigate;
        var ask = Task.Run(() => Directory.Exists(path) ? (true, Watcher(path)) : (false, null));
        if (await Task.WhenAny(ask, Task.Delay(300)) != ask && ticket == _navigate && !_closed)
        {
            // The drive is asleep or gone
            _load.Cancel();
            _listing = true;
            Waiting(path, 0);
        }
        var (there, watch) = await ask;
        if (ticket != _navigate || _closed)
        {
            watch?.Dispose();
            return;
        }
        // The last folder of the day before may be gone
        if (!there && _watch == null && _listed == null && !history)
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
                if (!_changed.Waiting)
                    _firstChange = Environment.TickCount64;
                else if (Environment.TickCount64 - _firstChange > 5000)
                    return;
                _changed.Start();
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

    public void Trashed(string trash) => Tree.Trashed(trash);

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

    /// <summary>What the list is to show. The buttons may change while the folder is being read.</summary>
    sealed record Request(string Folder, bool Deep, string Search, bool Lines, SortBy By, bool Desc);

    /// <param name="reset">From the top. Otherwise the list stays where it is.</param>
    /// <param name="cameFrom">Selected then.</param>
    async Task LoadFolder(bool reset, string? cameFrom = null)
    {
        if (_folder == null || _closed)
            return;
        if (reset)
            (_fresh, _from) = (true, cameFrom);
        if (_covered)
        {
            _again = true;   // when it can be seen again
            return;
        }
        _load.Cancel();
        var ct = (_load = new CancellationTokenSource()).Token;
        _listing = true;
        _again = false;
        DatesBusy.IsActive = false;
        var what = new Request(_folder, _deep, Search.Text.Trim(), S.FolderList, Order.by, Order.desc);
        try
        {
            var (files, unread) = await ReadFolder(what, ct);
            // The files do not wait for their dates, unless these come at once
            var dates = unread.Count == 0 ? Task.CompletedTask : Task.Run(() => FolderReader.ReadUnknown(unread, ct, _dates), ct);
            if (unread.Count > 0 && await Task.WhenAny(dates, Task.Delay(400, ct)) == dates && dates.IsCompletedSuccessfully)
                files = await Task.Run(() => Sorted(files, what));
            ct.ThrowIfCancellationRequested();
            ShowFolder(files, what);
            _listing = false;
            if (_again)
                _changed.Start();
            if (!dates.IsCompleted)
                await ShowDates(dates, unread, what, ct);
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (Exception e) { ShowFailure(e); }
    }

    /// <returns>Also the files whose dates have to be read for the right order.</returns>
    async Task<(List<MediaItem> files, List<MediaItem> unread)> ReadFolder(Request what, CancellationToken ct)
    {
        var before = _files;
        var found = 0;
        var reading = Task.Run(() =>
        {
            FileScan.Open(what.Folder);
            var search = what.Search.Length > 0;
            var files = new List<MediaItem>();
            if (!what.Deep && !search)
                files.AddRange(FileScan.Folders(what.Folder));
            files.AddRange(FileScan.Media(what.Folder, what.Deep || search, ct, n => found = n).Where(m => Match(m, what.Search)));
            MediaItem.Keep(files, before);
            List<MediaItem> unread = [];
            if (what.By == SortBy.Date || what.Lines)
            {
                var known = Cache.LoadMeta(what.Folder);
                unread = [.. files.Where(m => !m.IsFolder && !m.Read && !Cache.Fill(m, known) && !m.Offline)];
            }
            // Without the order by date nobody needs all of them. A list reads them for the lines in sight
            return (Sorted(files, what), what.By == SortBy.Date ? unread : []);
        }, ct);
        while (await Task.WhenAny(reading, Task.Delay(300, ct)) != reading)
        {
            ct.ThrowIfCancellationRequested();
            if (_fresh)
                Waiting(what.Folder, found);
        }
        var read = await reading;
        ct.ThrowIfCancellationRequested();
        return read;
    }

    /// <summary>The folders come first.</summary>
    static List<MediaItem> Sorted(List<MediaItem> all, Request what)
    {
        var files = all.Where(m => !m.IsFolder).ToList();
        FileScan.Sort(files, what.By, what.Desc);
        return [.. all.Where(m => m.IsFolder), .. files];
    }

    void ShowFolder(List<MediaItem> files, Request what)
    {
        var top = _fresh || _listed == null;
        _files = files;
        _listed = what.Folder;
        _fresh = false;
        FolderBusy.IsActive = FolderGrid.Waiting = false;
        FolderGrid.Dated = what.Deep && !what.Lines && MediaItem.IsDate(what.By);
        FolderGrid.ShowNames = !what.Deep;
        FolderGrid.ShowSort(what.By, what.Desc);
        FolderGrid.EmptyMessage = what.Search.Length > 0 ? Tr("Nothing found") : Tr("No photos or videos here");
        ShowFiles(top);
        if (top)
        {
            // Going up puts the cursor on the folder we came from, closing the viewer on the last file.
            if (_from != null)
                FolderGrid.Reveal(_from);
            _from = null;
            Preview.Visibility = S.FolderPreview ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>Those that pass the filter.</summary>
    /// <param name="top">From the top, nothing is selected. Otherwise the list stays where it is.</param>
    void ShowFiles(bool top)
    {
        List<MediaItem> shown = [.. _files.Where(Pass)];
        FolderGrid.SetItems(shown, top);
        FolderCount.Text = Count(shown);
        if (top)
            PreviewCanvas.SetImage(null, 0, 0);
        if (FolderGrid.Current == null)
            PreviewText.Text = Tr("Select a photo");
    }

    /// <summary>The files are there already, now their dates come and with them the right order.</summary>
    async Task ShowDates(Task dates, List<MediaItem> unread, Request what, CancellationToken ct)
    {
        DatesBusy.IsActive = true;
        while (await Task.WhenAny(dates, Task.Delay(500, ct)) != dates)
        {
            ct.ThrowIfCancellationRequested();
            FolderCount.Text = Tr("Reading the dates…") + $"  {unread.Count(m => m.Read):N0} / {unread.Count:N0}";
            if (what.Lines)
                FolderGrid.ShowDetails();
        }
        await dates;
        ct.ThrowIfCancellationRequested();
        DatesBusy.IsActive = false;
        if (what.Lines)
            FolderGrid.ShowDetails();
        List<MediaItem> before, sorted;
        do
        {
            before = _files;
            sorted = await Task.Run(() => Sorted(before, what));
            ct.ThrowIfCancellationRequested();
        }
        while (before != _files);   // renamed meanwhile
        _files = sorted;
        List<MediaItem> shown = [.. _files.Where(Pass)];
        FolderGrid.Reorder(shown);
        FolderCount.Text = Count(shown);
    }

    void ShowFailure(Exception e)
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

    /// <summary>Nothing of the folder before may stay on the screen, or it looks as if the click had not worked.</summary>
    void Waiting(string dir, int found)
    {
        if (_listed != null && Place.Same(_listed, dir))
        {
            FolderBusy.IsActive = true;   // the same folder, but in another way
            return;
        }
        FolderGrid.EmptyMessage = found > 0 ? Tr("Reading the folder… {0:N0}", found) : Tr("Reading the folder…");
        FolderGrid.Waiting = true;
        if (_listed != null || FolderGrid.Count > 0)
            Empty();
    }

    void Empty()
    {
        _preview.Cancel();
        PreviewCanvas.SetImage(null, 0, 0);
        PreviewText.Text = "";
        _listed = null;
        _files = [];
        FolderGrid.SetItems([], true);
        FolderCount.Text = "";
    }

    // ---- preview ----

    async Task ShowPreview(MediaItem? m)
    {
        _preview.Cancel();
        if (!S.FolderPreview || m == null)
            return;
        if (m.IsFolder)
        {
            PreviewCanvas.SetImage(null, 0, 0);
            PreviewText.Text = m.Name;
            return;
        }
        var ct = (_preview = new CancellationTokenSource()).Token;
        try
        {
            await Task.Delay(60, ct);
            if (!m.Read && !m.Offline)
                await Task.Run(() => MetaReader.Fill(m), ct);
            var picture = await PreviewOf(m, ct);
            ct.ThrowIfCancellationRequested();
            PreviewCanvas.SetImage(picture, (int?)picture?.SizeInPixels.Width ?? 0, (int?)picture?.SizeInPixels.Height ?? 0);
            PreviewText.Text = (m.Width > 0 ? $"{m.Width} × {m.Height}  ·  " : "") + ViewerView.SizeText(m.Size) + $"  ·  {m.Date:dd.MM.yyyy HH:mm}";
        }
        catch (OperationCanceledException) { }
        catch
        {
            PreviewCanvas.SetImage(null, 0, 0);
            PreviewText.Text = m.Name;
        }
    }

    /// <summary>For a video its thumbnail, if there is one.</summary>
    static async Task<CanvasBitmap?> PreviewOf(MediaItem m, CancellationToken ct)
    {
        if (!m.IsVideo)
        {
            var image = await Task.Run(() => ImageLoader.Load(m.Path, 900, ct), ct);
            (m.Width, m.Height) = (image.FullWidth, image.FullHeight);
            return ImageLoader.Upload(image);
        }
        if (await Task.Run(() => Cache.GetThumb(Cache.Key(m)), ct) is not { } thumb)
            return null;
        using var data = new MemoryStream(thumb.Data);
        return await CanvasBitmap.LoadAsync(CanvasDevice.GetSharedDevice(), data.AsRandomAccessStream());
    }
}
