namespace Safelight.Core;

public sealed class MediaItem
{
    public string Path { get; set; } = "";
    public MediaKind Kind { get; set; }
    public long Size { get; set; }
    public DateTime Modified { get; set; }
    public DateTime Created { get; set; }
    /// <summary>When it was shot, as the file itself says.</summary>
    public DateTime? Taken { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public double Duration { get; set; }
    /// <summary>A cloud placeholder: reading it would trigger a download.</summary>
    public bool Offline { get; set; }
    /// <summary>The date and the size of the picture have been looked up already.</summary>
    public bool Read { get; set; }

    public string Name => System.IO.Path.GetFileName(Path) is { Length: > 0 } n ? n : Path;
    /// <summary>What files are sorted by. Without a date inside it is the earlier one of the two dates of the file: a copy is created later than it was changed.</summary>
    public DateTime Date => Taken ?? (!IsFolder && Known(Created) && (Created < Modified || !Known(Modified)) ? Created : Modified);
    /// <summary>The date that a list in this order goes by, or shows.</summary>
    public DateTime DateFor(SortBy by) => by == SortBy.Created ? Created : by == SortBy.Modified ? Modified : Date;
    public static bool IsDate(SortBy by) => by is SortBy.Date or SortBy.Created or SortBy.Modified;
    /// <summary>Not every disk keeps every date.</summary>
    public static bool Known(DateTime t) => t.Year >= 1980;
    public bool IsVideo => Kind == MediaKind.Video;
    public bool IsFolder => Kind == MediaKind.Folder;
    public double Aspect => Width > 0 && Height > 0 ? Math.Clamp((double)Width / Height, 0.4, 3.2) : 1.0;

    /// <summary>For the cache, from the three values it was made of. All of it changes at once: several threads ask.</summary>
    internal sealed record CacheKey(string Path, long Size, DateTime Modified, long Value);
    internal CacheKey? Key;

    /// <summary>The file has not changed since. Folders only have a name here.</summary>
    public bool Same(MediaItem o) =>
        Kind == o.Kind && string.Equals(Path, o.Path, StringComparison.Ordinal) && (IsFolder || Size == o.Size && Modified == o.Modified && Offline == o.Offline);

    /// <summary>Puts the objects that are on the screen already in place of the same new ones: the grid then keeps its tiles.</summary>
    public static void Keep(List<MediaItem> fresh, IEnumerable<MediaItem> old)
    {
        var have = new Dictionary<string, MediaItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in old)
            have[m.Path] = m;
        for (var i = 0; i < fresh.Count; i++)
            if (have.TryGetValue(fresh[i].Path, out var m) && m.Same(fresh[i]))
                fresh[i] = m;
    }

    /// <summary>The same file under a new name.</summary>
    public MediaItem At(string path)
    {
        var m = (MediaItem)MemberwiseClone();
        m.Path = path;
        return m;
    }

    public static MediaItem? FromFile(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists)
                return null;
            return new MediaItem
            {
                Path = fi.FullName,
                Kind = Formats.IsVideo(path) ? MediaKind.Video : MediaKind.Image,
                Size = fi.Length,
                Modified = FileScan.Time(() => fi.LastWriteTime),
                Created = FileScan.Time(() => fi.CreationTime),
                Offline = FileScan.IsOffline(fi.Attributes)
            };
        }
        catch { return null; }
    }
}

/// <summary>Above the files of a day, or of a whole month.</summary>
public sealed record DateHeader(DateTime Date, bool Month);
