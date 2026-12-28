using Safelight.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace Safelight.Views;

/// <summary>The files that the viewer goes through, and the sidebar where they are chosen.</summary>
public sealed partial class ViewerView
{
    Sorting? _order;                        // null: not the files of one folder
    Dictionary<string, Sorting>? _sorts;    // of the folders, when the files are listed as in the tree
    bool _reading;
    CancellationTokenSource? _scan;         // of the folder that was asked for last
    readonly HashSet<string> _deleted = new(StringComparer.OrdinalIgnoreCase);   // while the files are being read

    SidePane? _pane;
    ISide? _side;
    bool _sideReady;

    /// <summary>Chosen in the sidebar, if anything was, or the one that is open with its subfolders.</summary>
    public string? Folder { get; private set; }
    /// <summary>The files of the folder and of all its subfolders.</summary>
    public bool Deep { get; private set; }
    /// <summary>The folder to go to from here.</summary>
    public string? Back => Here ?? Path.GetDirectoryName(_start);
    /// <summary>The folder of the current file, or the one without files.</summary>
    string? Here => Current is { } m ? FolderOf(m) : Folder;
    bool Side => _side != null && SideHost.Visibility == Visibility.Visible;

    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    static string FolderOf(MediaItem m) => Path.GetDirectoryName(m.Path)!;
    static int IndexOf(List<MediaItem> list, MediaItem m) => list.FindIndex(x => Same(x.Path, m.Path));

    /// <summary>Other files to go through. The one that is open stays, if it is the one to show.</summary>
    void SetList(List<MediaItem> list, int index)
    {
        var open = Current;
        _list = list;
        if (open != null && Same(open.Path, list[index].Path))
        {
            list[index] = open;
            _index = index;
        }
        else
            _ = ShowAsync(index, 1);
        ListChanged();
    }

    /// <summary>The first picture is not slowed down by its neighbours and the sidebar.</summary>
    Task FirstShown(MediaItem m) => Task.WhenAny(Canvas.Drawn, Task.Delay(m.IsVideo ? 100 : 700));

    async Task LoadFolder(MediaItem m)
    {
        _reading = true;
        await FirstShown(m);
        if (_closed || Folder != null)
            return;
        var (list, order) = await Task.Run(() => FolderReader.Read(FolderOf(m)));
        if (_closed || Folder != null)
            return;   // another folder has been chosen in the sidebar meanwhile
        _reading = false;
        _order = order;
        m = Current ?? m;
        var i = IndexOf(list, m);
        if (i < 0)
            list.Insert(i = 0, m);
        SetList(list, i);
        if (Side)
            ShowPlace();
        Prepare(1);
    }

    /// <summary>A folder chosen in the sidebar. Its first file opens, unless the current one is in this folder too.</summary>
    /// <param name="reading">The files, when the sidebar is reading them already.</param>
    async Task OpenFolder(string dir, Task<SortedFiles>? reading = null)
    {
        StopReading();
        var ct = (_scan = new()).Token;
        Folder = dir;
        _reading = true;
        _deleted.Clear();
        _side?.Include(Deep ? dir : null);
        var deep = Deep;
        var asInTree = _side?.AsInTree == true;
        List<MediaItem> list = [], unread = [];
        Sorting? order = null;
        Dictionary<string, Sorting>? sorts = null;
        var read = Read();
        // Very many subfolders, or the drive is asleep or gone. The picture from another folder does not stay
        if (await Task.WhenAny(read, Task.Delay(400)) != read && !ct.IsCancellationRequested && !_closed)
        {
            Busy(true);
            if (Current is not { } old || !Belongs(old))
                ShowNothing(dir, true);
        }
        await read;
        if (ct.IsCancellationRequested || _closed)
            return;
        Busy(false);
        _reading = false;
        (_order, _sorts) = (order, sorts);
        list.RemoveAll(m => _deleted.Contains(m.Path));
        var i = Current is { } open ? IndexOf(list, open) : -1;
        if (i < 0 && Current is { } hidden && Belongs(hidden) && File.Exists(hidden.Path))
            list.Insert(i = 0, hidden);   // in a hidden folder
        if (list.Count == 0)
        {
            ShowNothing(dir, false);
            return;
        }
        SetList(list, Math.Max(i, 0));
        if (i >= 0)
            Prepare(1);
        if (Side)
            ShowPlace();
        if (unread.Count > 0)
            _ = ReadDates(unread, ct);

        bool Belongs(MediaItem m) => Place.Same(FolderOf(m), dir) || deep && Place.Inside(m.Path, dir);

        async Task Read()
        {
            if (deep)
                (list, sorts, unread) = await Task.Run(() => FolderReader.ReadDeep(dir, asInTree, ct));
            else
            {
                (list, order) = await (reading ?? Task.Run(() => FolderReader.Read(dir)));
                list = [.. list];   // the sidebar has the same one
            }
        }
    }

    /// <summary>The files are shown already. When their dates are known, some of them get another place.</summary>
    async Task ReadDates(List<MediaItem> unread, CancellationToken ct)
    {
        Busy(true);
        try
        {
            await Task.Run(() => FolderReader.ReadUnknown(unread, ct), ct);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception e) { Paths.LogError("dates", e); }
        if (ct.IsCancellationRequested || _closed)
            return;
        Busy(false);
        var list = FolderReader.Order(_list, _sorts);
        if (Current is { } open && !list.SequenceEqual(_list))
            SetList(list, list.IndexOf(open));
    }

    /// <summary>What was asked for before is not wanted any more.</summary>
    void StopReading()
    {
        _scan?.Cancel();
        _reading = false;
        Busy(false);
    }

    void Busy(bool on)
    {
        if (_pane != null)
            _pane.Busy = on;
    }

    /// <summary>With the subfolders or without them: the file that is open stays.</summary>
    void Include(bool deep)
    {
        if (deep == Deep || Here is not { } dir)
            return;
        Deep = deep;
        _ = OpenFolder(dir);
    }

    /// <summary>The folder of the current file has been read again.</summary>
    void Refreshed(TreeFolder folder)
    {
        if (_order == null || _reading || Current is not { } open || !Place.Same(FolderOf(open), folder.Path))
            return;
        List<MediaItem> list = [.. folder.Files.Select(x => x.Item)];
        var i = IndexOf(list, open);
        if (i < 0)
            return;   // the file that is open is gone: it stays until the user goes on
        list[i] = open;
        if (list.SequenceEqual(_list))
            return;
        _order = folder.Sort;
        SetList(list, i);
    }

    // ---- sidebar ----

    public void DriveChanged(string path, bool there) => _side?.DriveChanged(path, there);

    /// <summary>The first picture does not wait for the sidebar, but it keeps the place for it.</summary>
    async Task StartSide(MediaItem m)
    {
        await FirstShown(m);
        if (_closed)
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
            MakeSide();
        FillSide();
        if (!_reading)
            ShowPlace();
    }

    void MakeSide()
    {
        _pane = new SidePane { Deep = Deep };
        _pane.DeepAsked += Include;
        _pane.Stretched += by =>
        {
            Settings.Current.SideWidth = Math.Clamp(SideHost.ActualWidth + by, 200, 600);
            FitSide();
        };
        _side = _pane.Inside;
        _side.Include(Deep ? Folder : null);
        _side.FolderPicked += (dir, files) => _ = OpenFolder(dir, files);
        _side.Opened += Open;
        _side.Refreshed += Refreshed;
        _side.MenuAsked += (m, folder, at, place) =>
        {
            Open(m, folder);
            MoreMenu.ShowAt(at, new FlyoutShowOptions { Position = place });
        };
        SideHost.Children.Add(_pane);
    }

    /// <summary>Something has to be left for the picture.</summary>
    void FitSide()
    {
        var room = ActualWidth == 0 ? 600 : ActualWidth - (InfoBtn.IsChecked == true ? 328 : 0) - 240;
        SideHost.Width = Math.Clamp(Settings.Current.SideWidth, 200, Math.Clamp(room, 200, 600));
    }

    void FillSide()
    {
        if (!Side)
            return;
        _side!.SetFiles(_order != null && !_reading ? Here : null, _list, _order ?? default);
        _side.Point(_index, Current);
    }

    /// <summary>The folders follow a little later: a list from the gallery can go to another one with every file.</summary>
    void PointSide()
    {
        if (!Side)
            return;
        _side!.Point(_index, Current);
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
        if (Deep)
            OpenDeep(m, folder);
        else if (folder == null)
            OpenFromList(m);
        else
        {
            StopReading();   // a folder that is still being read is not wanted any more
            Folder = folder.Path;
            // The sidebar may have read the folder later than the viewer
            if (_order != null && _list.Select(x => x.Path).SequenceEqual(folder.Files.Select(x => x.Item.Path), StringComparer.OrdinalIgnoreCase))
            {
                GoTo(IndexOf(_list, m));
                return;
            }
            _order = folder.Sort;
            SetFiles(folder, m);
        }
    }

    void OpenFromList(MediaItem m)
    {
        if (_reading && Folder != null)
        {
            StopReading();
            if (Current is { } open)
            {
                Folder = FolderOf(open);
                ShowPlace();
            }
        }
        GoTo(IndexOf(_list, m));
    }

    /// <summary>The same with the subfolders. A file from elsewhere opens at once, and then its folder is the one that is shown.</summary>
    void OpenDeep(MediaItem m, TreeFolder? folder)
    {
        var inside = Folder != null && Place.Inside(m.Path, Folder);
        var i = IndexOf(_list, m);
        if (i >= 0)
        {
            GoTo(i);
            if (inside)
                return;
        }
        else
        {
            _order = null;
            _sorts = null;
            SetFiles(folder, m);
        }
        if (!inside || !_reading)
            _ = OpenFolder(inside ? Folder! : FolderOf(m));   // or a file that has come since then
        FillSide();
    }

    /// <summary>The files as they are in the tree, and this one is shown.</summary>
    void SetFiles(TreeFolder? folder, MediaItem m)
    {
        List<MediaItem> list = folder == null ? [] : [.. folder.Files.Select(x => x.Item)];
        var i = IndexOf(list, m);
        if (i < 0)
            (list, i) = ([m], 0);
        SetList(list, i);
    }
}
