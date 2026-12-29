using System.Text.Json;
using System.Text.Json.Serialization;

namespace Safelight.Core;

/// <summary>Date is that of the shot, see <see cref="MediaItem.Date"/>.</summary>
public enum SortBy
{
    Name, Date, Size, Type, Created, Modified
}

/// <summary>What the sidebar of the viewer shows: only the folders, also the files inside of them, or the files below all folders.</summary>
public enum SideShows
{
    OnlyFolders, FilesInside, FilesBelow
}

public sealed class Settings
{
    public string Language { get; set; } = "en";
    public string Theme { get; set; } = "System";
    /// <summary>The wheel over the picture goes to the next file, with Ctrl it zooms. False: the other way round.</summary>
    public bool WheelFlips { get; set; } = true;
    public bool ShowFilmstrip { get; set; } = true;
    public bool ShowInfo { get; set; }
    public bool AutoplayVideo { get; set; } = true;
    public bool LoopVideo { get; set; }
    /// <summary>The graphics card decodes the videos. Goes off by itself after a crash, see VideoCrash.</summary>
    public bool VideoOnCard { get; set; } = true;
    public bool ConfirmDelete { get; set; } = true;
    /// <summary>Deleted files go to a folder on the same drive instead of the Recycle Bin, see <see cref="Trash"/>.</summary>
    public bool OwnTrash { get; set; }
    public bool Mosaic { get; set; }
    public double Volume { get; set; } = 80;
    public bool Muted { get; set; }
    public double GalleryTile { get; set; } = 168;
    public double FolderTile { get; set; } = 168;
    public SortBy FolderSort { get; set; } = SortBy.Name;
    public bool FolderSortDesc { get; set; }
    /// <summary>The same for the files of all subfolders together: the newest first, unless it is chosen otherwise.</summary>
    public SortBy DeepSort { get; set; } = SortBy.Date;
    public bool DeepSortDesc { get; set; } = true;
    /// <summary>Lines with the date and the size instead of tiles.</summary>
    public bool FolderList { get; set; }
    public bool FolderPreview { get; set; } = true;
    public double TreeWidth { get; set; } = 280;
    /// <summary>The sidebar of the viewer: is it open, its width, the part of the height that the folders have, and the size of the tiles.</summary>
    public bool ShowSidebar { get; set; }
    public double SideWidth { get; set; } = 280;
    public double SideFolders { get; set; } = 0.4;
    public double SideTile { get; set; } = 110;
    public SideShows SideShows { get; set; }
    /// <summary>The height of a file in the tree.</summary>
    public double SideRow { get; set; } = 36;
    public string RenameTemplate { get; set; } = BatchRename.ByDate;
    public NewExtension RenameExtension { get; set; }
    public string? LastFolder { get; set; }
    public string StartPage { get; set; } = "Gallery";
    public List<string>? Sources { get; set; }
    public HashSet<string> Favorites { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int[]? Window { get; set; }
    public bool Maximized { get; set; }

    [JsonIgnore] public static Settings Current { get; } = Load(Paths.Settings);
    [JsonIgnore] public IReadOnlyList<string> EffectiveSources => Sources ?? DefaultSources;

    static readonly List<string> DefaultSources = new[]
        { Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), Environment.GetFolderPath(Environment.SpecialFolder.MyVideos) }
        .Where(p => p.Length > 0).ToList();

    static readonly SettingsJson Writer = new(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    string _file = "";
    bool _unread;

    static string Beside(string file, string mark) => Path.ChangeExtension(file, mark + ".json");

    /// <summary>The favourites live here too, so a file that cannot be read is never simply replaced by an empty one:
    /// the copy of the previous version is used, and the unreadable file is set aside before the next save.</summary>
    public static Settings Load(string file)
    {
        var there = File.Exists(file);
        var s = there ? Read(file) : null;
        var unread = there && s == null;
        if (s == null && File.Exists(Beside(file, "backup")))
            s = Read(Beside(file, "backup"));
        s ??= new Settings();
        s._file = file;
        s._unread = unread;
        return s;
    }

    static Settings? Read(string file)
    {
        for (var attempt = 0; ; attempt++)
            try
            {
                var s = JsonSerializer.Deserialize(File.ReadAllText(file), SettingsJson.Default.Settings) ?? throw new JsonException("The file is empty.");
                s.Favorites = new(s.Favorites ?? [], StringComparer.OrdinalIgnoreCase);
                return s;
            }
            catch (IOException) when (attempt < 40) { Thread.Sleep(50); }   // an antivirus or a backup program is reading it
            catch (Exception e)
            {
                Paths.LogError("settings", e);
                return null;
            }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var tmp = _file + ".tmp";
            using (var f = File.Create(tmp))
            {
                JsonSerializer.Serialize(f, this, Writer.Settings);
                f.Flush(true);   // otherwise a power cut can leave a file full of zeros
            }
            var kept = !File.Exists(_file);
            for (var attempt = 0; ; attempt++)
                try
                {
                    if (!kept && _unread)
                        File.Move(_file, Beside(_file, "broken"), true);
                    else if (!kept)
                        File.Copy(_file, Beside(_file, "backup"), true);
                    kept = true;
                    // Who is reading the file does not let it be replaced, but mostly lets it be written. If that goes wrong, there is the copy
                    if (attempt < 10)
                        File.Move(tmp, _file, true);
                    else
                    {
                        File.WriteAllBytes(_file, File.ReadAllBytes(tmp));
                        File.Delete(tmp);
                    }
                    break;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 15) { Thread.Sleep(50); }
            _unread = false;
        }
        catch (Exception e) { Paths.LogError("settings", e); }
    }

    /// <summary>A file or a folder has a new place: the hearts go along with it, also those of the files inside a folder.</summary>
    public bool MoveFavorites(string from, string to)
    {
        var inside = from.TrimEnd('\\') + "\\";
        var moved = Favorites.Where(p => string.Equals(p, from, StringComparison.OrdinalIgnoreCase) || p.StartsWith(inside, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var p in moved)
        {
            Favorites.Remove(p);
            Favorites.Add(to.TrimEnd('\\') + p[(inside.Length - 1)..]);
        }
        return moved.Count > 0;
    }

    /// <summary>Many files at once. They may take over each other's names, so not one after another.</summary>
    public bool MoveFavorites(IReadOnlyDictionary<string, string> to)
    {
        var moved = Favorites.Where(to.ContainsKey).ToList();
        foreach (var p in moved)
            Favorites.Remove(p);
        foreach (var p in moved)
            Favorites.Add(to[p]);
        return moved.Count > 0;
    }
}

/// <summary>Generated at build time: reading the settings does not slow down the start.</summary>
[JsonSerializable(typeof(Settings))]
sealed partial class SettingsJson : JsonSerializerContext;
