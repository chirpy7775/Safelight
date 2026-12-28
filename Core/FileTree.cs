using static Safelight.Core.Loc;

namespace Safelight.Core;

/// <summary>Where the folder trees begin.</summary>
public sealed record Place(string Path, Func<string> Name, string Glyph)
{
    /// <summary>Drives come after all others and by their letters.</summary>
    public int Order
    {
        get; private init;
    }

    /// <summary>Pictures, videos, downloads, the desktop and the drives.</summary>
    public static List<Place> All()
    {
        static string Special(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        List<Place> l =
        [
            new(Special(Environment.SpecialFolder.MyPictures), () => Tr("Pictures"), "\uE8B9"),
            new(Special(Environment.SpecialFolder.MyVideos), () => Tr("Videos"), "\uE714"),
            new(System.IO.Path.Combine(Special(Environment.SpecialFolder.UserProfile), "Downloads"), () => Tr("Downloads"), "\uE896"),
            new(Special(Environment.SpecialFolder.DesktopDirectory), () => Tr("Desktop"), "\uE8FC")
        ];
        foreach (var d in DriveInfo.GetDrives())
            l.Add(Drive(d));
        l.RemoveAll(p => p.Path.Length == 0);
        return l;
    }

    public static Place Drive(DriveInfo d) => new(d.RootDirectory.FullName, () =>
    {
        var label = "";
        try
        {
            label = d.VolumeLabel;
        }
        catch { }
        return $"{(label.Length > 0 ? label : Tr("Drive"))} ({d.Name.TrimEnd('\\')})";
    }, "\uEDA2")
    {
        Order = 100 + d.Name[0]
    };

    /// <summary>Does it answer? A drive that has just been connected may need a moment.</summary>
    public bool There(bool late)
    {
        for (var i = late ? 10 : 1; ; Thread.Sleep(300))
            if (Directory.Exists(Path))
                return true;
            else if (--i == 0)
                return false;
    }

    static string Norm(string p) => p.TrimEnd('\\') + "\\";
    public static bool Same(string a, string b) => Norm(a).Equals(Norm(b), StringComparison.OrdinalIgnoreCase);
    /// <summary>In the folder, or the folder itself.</summary>
    public static bool Inside(string path, string folder) => Norm(path).StartsWith(Norm(folder), StringComparison.OrdinalIgnoreCase);
}

/// <summary>A folder in the sidebar of the viewer. What is inside is read when it is opened.</summary>
public sealed class TreeFolder(string path, string name, string glyph, TreeFolder? parent, int order = 0)
{
    public string Path { get; } = path;
    public string Name { get; } = name;
    public string Glyph { get; } = glyph;
    public TreeFolder? Parent { get; } = parent;
    public int Depth { get; } = parent == null ? 0 : parent.Depth + 1;
    /// <summary>What is inside. When there are subfolders, the files are not looked for before it is opened.</summary>
    internal (bool folders, bool files) Has;
    public bool IsOpen
    {
        get; internal set;
    }
    public IReadOnlyList<TreeFolder> Folders { get; internal set; } = [];
    public IReadOnlyList<TreeFile> Files { get; internal set; } = [];
    public (SortBy by, bool desc) Sort
    {
        get; internal set;
    }

    /// <summary>The place among the roots.</summary>
    internal int Order { get; } = order;
    /// <summary>Opened only because the current file is in it: closes again when the viewer goes on to another folder.</summary>
    internal bool Passing;
    internal bool Known;
    internal int Asked;
}

public sealed record TreeFile(MediaItem Item, TreeFolder In);

/// <summary>The folders and in them the files, or only the folders, as one list of lines. All of it is used on one thread, only the disk is read on others.</summary>
public sealed class FileTree
{
    sealed record Inside(bool There, List<(string Path, string Name, (bool, bool) Has)> Folders, List<MediaItem> Files, (SortBy by, bool desc) Sort);

    readonly List<TreeFolder> _roots = [];
    readonly HashSet<string> _waiting;   // places that have not answered yet
    TreeFolder? _at;
    string? _dir, _file;
    readonly bool _onlyFolders;
    bool _chosen, _closed;
    int _ask;
    (string dir, List<MediaItem> files, (SortBy, bool) sort)? _given;

    /// <summary>What is to be seen: <see cref="TreeFolder"/> and <see cref="TreeFile"/>. Another list when there are other lines.</summary>
    public IReadOnlyList<object> Rows { get; private set; } = [];
    /// <summary>The line of the current file, or of the folder that hides it.</summary>
    public int Marked { get; private set; } = -1;
    /// <summary>The files of this folder and of all its subfolders are flipped through in the viewer. Null: those of one folder.</summary>
    public string? Whole
    {
        get; private set;
    }
    /// <summary>There is something to be seen inside.</summary>
    public bool Opens(TreeFolder f) => f.Has.folders || f.Has.files && !_onlyFolders;
    /// <summary>All places have answered.</summary>
    public Task Ready
    {
        get;
    }

    /// <summary>True: the current file is another one now, bring it into sight.</summary>
    public event Action<bool>? Changed;
    /// <summary>A folder that was opened again has been read again.</summary>
    public event Action<TreeFolder>? Refreshed;

    public FileTree(IReadOnlyList<Place> places, bool onlyFolders = false)
    {
        _onlyFolders = onlyFolders;
        _waiting = places.Select(p => p.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Ready = Task.WhenAll(places.Select((p, i) => Ask(p, Math.Max(i, p.Order))).ToList());
    }

    public void Close()
    {
        _closed = true;
        _ask++;
    }

    /// <summary>Each place appears when its drive has answered: a sleeping drive must not hold the others or the window.</summary>
    async Task Ask(Place p, int order, bool late = false)
    {
        var (there, name, has) = await Task.Run(() => p.There(late) ? (true, p.Name(), FileScan.Has(p.Path)) : (false, "", default));
        _waiting.Remove(p.Path);
        if (_closed || _roots.Any(r => Place.Same(r.Path, p.Path)))
            return;
        if (there)
            _roots.Insert(_roots.Count(r => r.Order < order), new TreeFolder(p.Path, name, p.Glyph, null, order) { Has = has });
        // The nearest place is the best one, but the choice of the user is not to be changed
        if (_dir != null && !_chosen && Place.Inside(_dir, p.Path))
        {
            _at = null;
            await Show(_dir, _file);
        }
        else if (there)
            Rebuild(false);
    }

    /// <summary>A drive has been connected or removed.</summary>
    public Task DriveChanged(Place p, bool there)
    {
        // Also the old one with the same letter: it can be another disk now
        if (_roots.Find(r => Place.Same(r.Path, p.Path)) is { } old)
        {
            _roots.Remove(old);
            if (_at != null && Root(_at) == old)
            {
                _ask++;
                (_at, _chosen) = (null, false);
            }
            Rebuild(false);
        }
        if (!there)
            return Task.CompletedTask;
        _waiting.Add(p.Path);
        return Ask(p, p.Order, true);
    }

    static Inside Look(string dir, (List<MediaItem> files, (SortBy, bool) sort)? given = null)
    {
        var there = Directory.Exists(dir);
        List<(string, string, (bool, bool))> folders = [];
        try
        {
            folders = [.. FileScan.Folders(dir).AsParallel().AsOrdered().WithDegreeOfParallelism(4).Select(x => (x.Path, x.Name, FileScan.Has(x.Path)))];
        }
        catch (Exception e) { Paths.LogError(dir, e); }
        var (files, sort) = given ?? Library.Folder(dir);
        return new(there, folders, files, sort);
    }

    async Task Fill(TreeFolder f, Task<Inside> look)
    {
        var n = ++f.Asked;
        var c = await look;
        if (n != f.Asked || _closed)
            return;   // it is being read anew already
        var needed = _dir != null && Place.Inside(_dir, f.Path);
        if (!c.There && f.Parent is { } p && !needed)
        {
            p.Folders = [.. p.Folders.Where(x => x != f)];
            return;
        }
        var old = f.Folders.ToDictionary(x => x.Name, StringComparer.Ordinal);
        var now = new List<TreeFolder>(c.Folders.Count);
        foreach (var (path, name, has) in c.Folders)
        {
            if (!old.Remove(name, out var x))
                x = new(path, name, "\uE8B7", f);
            x.Has = has;
            now.Add(x);
        }
        // A hidden folder is not listed, but when the current file is in it, it has to be there
        if (needed)
            foreach (var x in old.Values.Where(x => Place.Inside(_dir!, x.Path)))
                Put(now, x);
        f.Folders = now;
        f.Known = true;
        Take(f, c.Files, c.Sort);
    }

    static void Put(List<TreeFolder> l, TreeFolder f) => l.Insert(l.Count(x => NaturalComparer.Instance.Compare(x.Name, f.Name) < 0), f);

    /// <returns>There is a difference.</returns>
    static bool Take(TreeFolder f, List<MediaItem> files, (SortBy, bool) sort)
    {
        f.Sort = sort;
        List<MediaItem> now = [.. files];
        MediaItem.Keep(now, f.Files.Select(x => x.Item));
        f.Has = (f.Folders.Count > 0, now.Count > 0);
        if (now.SequenceEqual(f.Files.Select(x => x.Item)))
            return false;
        f.Files = [.. now.Select(m => new TreeFile(m, f))];
        return true;
    }

    IEnumerable<TreeFolder> All()
    {
        var next = new Stack<TreeFolder>(_roots);
        while (next.TryPop(out var f))
        {
            yield return f;
            foreach (var x in f.Folders)
                next.Push(x);
        }
    }

    /// <summary>The same folder can be there twice: Pictures are also on the drive C.</summary>
    List<TreeFolder> Of(string dir) => [.. All().Where(f => Place.Same(f.Path, dir))];

    static bool Eq(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    void Rebuild(bool point)
    {
        if (_closed)
            return;
        var rows = new List<object>();
        void Add(TreeFolder f)
        {
            rows.Add(f);
            if (!f.IsOpen)
                return;
            foreach (var x in f.Folders)
                Add(x);
            if (!_onlyFolders)
                rows.AddRange(f.Files);
        }
        foreach (var r in _roots)
            Add(r);
        if (!rows.SequenceEqual(Rows))
            Rows = rows;   // the same lines stay on the screen
        Mark();
        Changed?.Invoke(point);
    }

    void Mark()
    {
        Marked = -1;
        if (_at == null)
            return;
        var f = _at;
        for (var p = f.Parent; p != null; p = p.Parent)
            if (!p.IsOpen)
                f = p;
        var row = -1;
        for (var i = 0; i < Rows.Count && row < 0; i++)
            if (Rows[i] == f)
                row = i;
        Marked = row;
        if (row < 0 || f != _at || !f.IsOpen || _file == null || _onlyFolders)
            return;
        // The files are behind all that is in the subfolders
        for (var i = row + 1; i < Rows.Count; i++)
            if (Rows[i] is TreeFile t && t.In == f && Eq(t.Item.Path, _file))
            {
                Marked = i;
                return;
            }
    }

    /// <summary>What the user has opened stays open.</summary>
    static void Settle(TreeFolder f)
    {
        for (var p = f; p != null; p = p.Parent)
            p.Passing = false;
    }

    // ---- the viewer ----

    /// <summary>The viewer has read this folder, or the files come from different ones: null.</summary>
    public void SetFiles(string? dir, List<MediaItem> files, (SortBy, bool) sort)
    {
        _given = dir == null ? null : (dir, files, sort);
        if (dir == null)
            return;
        var other = false;
        foreach (var f in Of(dir))
            if (f.Known)
                other |= Take(f, files, sort);
        if (other)
            Rebuild(false);
    }

    /// <summary>With a folder: where only folders are shown, the mark stays on it. Otherwise it is where the current file is.</summary>
    public async Task Include(string? folder)
    {
        Whole = folder;
        Changed?.Invoke(false);
        if (folder != null && _onlyFolders)
            await Show(folder, _file);
    }

    /// <summary>Another file of the same folder. For a different folder nothing happens until <see cref="Show"/>.</summary>
    public void Point(string? file)
    {
        if (_onlyFolders)
        {
            _file = file;
            return;
        }
        if (_at == null || Eq(file, _file) || file != null && !Place.Same(_at.Path, Path.GetDirectoryName(file)!))
            return;
        _file = file;
        Mark();
        Changed?.Invoke(true);
    }

    /// <summary>Opens the way to the folder and marks the file in it.</summary>
    public async Task Show(string dir, string? file)
    {
        if (_onlyFolders && Whole != null)
            dir = Whole;
        _dir = dir;
        _file = file;
        if (_at != null && Place.Same(_at.Path, dir))   // the user may have closed it, and then it stays so
        {
            if (_onlyFolders)
                return;
            Mark();
            Changed?.Invoke(true);
            if (_at.Known && file != null && !_at.Files.Any(x => Eq(x.Item.Path, file)))
            {
                await Fill(_at, Task.Run(() => Look(dir)));
                Rebuild(true);
            }
            return;
        }
        var ticket = ++_ask;
        // The user goes on where he is. Otherwise the nearest of the places: pictures are also on the drive C
        var stay = _at != null && _chosen && Place.Inside(dir, Root(_at).Path);
        var root = stay ? Root(_at!) : _roots.Where(x => Place.Inside(dir, x.Path)).MaxBy(x => x.Path.Length);
        if (root == null)
        {
            if (_waiting.Any(p => Place.Inside(dir, p)))
                return;   // comes back when the place has answered
            // A network folder without a letter, or a drive that has just been plugged in
            var top = Path.GetPathRoot(dir) is { Length: > 0 } x ? x : dir;
            _roots.Add(root = new(top, top.TrimEnd('\\'), "\uEDA2", null, int.MaxValue)
            {
                Has = (true, false)
            });
        }
        // All folders on the way are read at the same time
        var looks = new Dictionary<string, Task<Inside>>(StringComparer.OrdinalIgnoreCase);
        for (var d = dir; ; d = Path.GetDirectoryName(d)!)
        {
            var (p, given) = (d, _given is { } g && Place.Same(g.dir, d) ? (g.files, g.sort) : ((List<MediaItem>, (SortBy, bool))?)null);
            looks[Key(d)] = Task.Run(() => Look(p, given));
            if (Place.Same(d, root.Path) || Path.GetDirectoryName(d) == null)
                break;
        }
        static string Key(string d) => d.TrimEnd('\\');
        List<TreeFolder> way = [root];
        for (var f = root; ; way.Add(f))
        {
            var last = Place.Same(f.Path, dir);
            var fill = !f.Known || last ? Fill(f, looks[Key(f.Path)]) : Task.CompletedTask;
            await fill;
            if (ticket != _ask || _closed)
                return;
            if (last)
                break;
            f = f.Folders.FirstOrDefault(x => Place.Inside(dir, x.Path)) ?? Missing(f, dir);
        }
        foreach (var f in All().Where(f => f.Passing && !way.Contains(f)).ToList())
            f.IsOpen = f.Passing = false;
        foreach (var f in way)
            if (!f.IsOpen && !(_onlyFolders && f == way[^1]))
                f.IsOpen = f.Passing = true;
        _at = way[^1];
        _chosen = stay;
        Rebuild(true);
    }

    static TreeFolder Root(TreeFolder f)
    {
        while (f.Parent != null)
            f = f.Parent;
        return f;
    }

    static TreeFolder Missing(TreeFolder f, string dir)
    {
        var start = f.Path.TrimEnd('\\').Length + 1;
        var end = dir.IndexOf('\\', start);
        var path = end < 0 ? dir : dir[..end];
        var x = new TreeFolder(path, path[start..], "\uE8B7", f) { Has = (true, false) };
        List<TreeFolder> l = [.. f.Folders];
        Put(l, x);
        f.Folders = l;
        return x;
    }

    /// <summary>The file has been deleted.</summary>
    public void Gone(string path)
    {
        var other = false;
        foreach (var f in Of(Path.GetDirectoryName(path)!))
        {
            if (!f.Files.Any(x => Eq(x.Item.Path, path)))
                continue;
            f.Files = [.. f.Files.Where(x => !Eq(x.Item.Path, path))];
            f.Has = (f.Folders.Count > 0, f.Files.Count > 0);
            other = true;
        }
        if (other)
            Rebuild(false);
    }

    /// <param name="now">The files under their new names, by the old paths.</param>
    public void Renamed(IReadOnlyDictionary<string, MediaItem> now)
    {
        if (_file != null && now.TryGetValue(_file, out var m))
            _file = m.Path;
        var other = false;
        foreach (var f in All().ToList())
        {
            if (!f.Files.Any(x => now.ContainsKey(x.Item.Path)))
                continue;
            List<MediaItem> l = [.. f.Files.Select(x => now.GetValueOrDefault(x.Item.Path, x.Item))];
            if (f.Sort.by is SortBy.Name or SortBy.Type)
                FileScan.Sort(l, f.Sort.by, f.Sort.desc);
            f.Files = [.. l.Select(x => new TreeFile(x, f))];
            other = true;
        }
        if (other)
            Rebuild(true);
    }

    /// <summary>The picture has been turned: the thumbnail is another one.</summary>
    public void Touch(MediaItem m)
    {
        foreach (var f in Of(Path.GetDirectoryName(m.Path)!))
            foreach (var x in f.Files)
                if (x.Item != m && Eq(x.Item.Path, m.Path))
                    (x.Item.Size, x.Item.Modified, x.Item.Width, x.Item.Height) = (m.Size, m.Modified, m.Width, m.Height);
    }

    // ---- the user ----

    /// <summary>A click on the arrow: what is open in the viewer stays there.</summary>
    public async Task Toggle(TreeFolder f)
    {
        f.IsOpen = !f.IsOpen;
        f.Passing = false;
        if (f.IsOpen)
            Settle(f);
        Rebuild(false);
        if (!f.IsOpen)
            return;
        await Fill(f, Task.Run(() => Look(f.Path)));
        Rebuild(false);
        if (!_closed)
            Refreshed?.Invoke(f);
    }

    /// <summary>A click on the name: this folder is to be shown in the viewer.</summary>
    /// <returns>Its files, or null when the folder was open in the viewer already and is only folded or unfolded.</returns>
    public Task<(List<MediaItem> files, (SortBy by, bool desc) sort)>? Choose(TreeFolder f)
    {
        if ((Whole != null && !_onlyFolders ? Place.Same(f.Path, Whole) : _at == f) && (_file != null || f.IsOpen))
        {
            _ = Toggle(f);
            return null;
        }
        _ask++;
        _at = f;
        _dir = f.Path;
        _file = null;
        _chosen = true;
        f.IsOpen = true;
        Settle(f);
        Rebuild(false);
        var look = Task.Run(() => Look(f.Path));
        return Files();
        async Task<(List<MediaItem>, (SortBy, bool))> Files()
        {
            await Fill(f, look);
            Rebuild(false);
            var c = await look;
            return (c.Files, c.Sort);
        }
    }

    /// <summary>A click on a file.</summary>
    public void Choose(TreeFile t)
    {
        _ask++;
        _at = t.In;
        _dir = t.In.Path;
        _file = t.Item.Path;
        _chosen = true;
        Settle(t.In);
        Mark();
        Changed?.Invoke(false);
    }
}
