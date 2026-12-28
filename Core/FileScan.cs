using System.IO.Enumeration;
using System.Runtime.InteropServices;

namespace Safelight.Core;

public static class FileScan
{
    const int RecallOnOpen = 0x40000, RecallOnData = 0x400000;
    public static bool IsOffline(FileAttributes a) => ((int)a & (RecallOnOpen | RecallOnData | (int)FileAttributes.Offline)) != 0;

    /// <summary>Hidden and system things are not shown, links are not followed. Cloud folders look like links but are not.</summary>
    public static bool Listed(FileAttributes a) => (a & (FileAttributes.Hidden | FileAttributes.System)) == 0 && Followed(a);
    static bool Followed(FileAttributes a) => (a & FileAttributes.Directory) == 0 || (a & FileAttributes.ReparsePoint) == 0 || IsOffline(a);

    static EnumerationOptions Opt(bool recurse) => new()
    {
        RecurseSubdirectories = recurse,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
        BufferSize = 65536
    };

    // Some programs leave times that do not exist. One such file must not spoil the whole folder
    static readonly DateTime NoTime = DateTime.UnixEpoch.ToLocalTime();
    static DateTime Written(ref FileSystemEntry f)
    {
        try
        {
            return f.LastWriteTimeUtc.LocalDateTime;
        }
        catch (ArgumentOutOfRangeException) { return NoTime; }
    }
    static DateTime Made(ref FileSystemEntry f)
    {
        try
        {
            return f.CreationTimeUtc.LocalDateTime;
        }
        catch (ArgumentOutOfRangeException) { return NoTime; }
    }
    public static DateTime Time(Func<DateTime> read)
    {
        try
        {
            return read();
        }
        catch (ArgumentOutOfRangeException) { return NoTime; }
    }

    /// <summary>Throws when the folder is gone or must not be read. All that follows here is only empty then.</summary>
    public static void Open(string folder)
    {
        using var e = Directory.EnumerateFileSystemEntries(folder).GetEnumerator();
        e.MoveNext();
    }

    /// <param name="found">How many there are so far.</param>
    public static List<MediaItem> Media(string folder, bool recurse, CancellationToken ct = default, Action<int>? found = null)
    {
        var res = new List<MediaItem>();
        if (!Directory.Exists(folder))
            return res;
        var e = new FileSystemEnumerable<MediaItem>(folder, (ref FileSystemEntry f) => new MediaItem
        {
            Path = f.ToFullPath(),
            Kind = Formats.IsVideo(f.FileName.ToString()) ? MediaKind.Video : MediaKind.Image,
            Size = f.Length,
            Modified = Written(ref f),
            Created = Made(ref f),
            Offline = IsOffline(f.Attributes)
        }, Opt(recurse))
        {
            ShouldIncludePredicate = (ref FileSystemEntry f) => !f.IsDirectory && Formats.IsMedia(f.FileName.ToString()),
            // Junctions would list the same photos twice or loop forever.
            ShouldRecursePredicate = (ref FileSystemEntry f) => Followed(f.Attributes)
        };
        foreach (var m in e)
        {
            ct.ThrowIfCancellationRequested();
            if (Formats.LooksLikeMedia(m.Path, m.Size))
            {
                res.Add(m);
                found?.Invoke(res.Count);
            }
        }
        return res;
    }

    public static List<MediaItem> Folders(string folder)
    {
        try
        {
            return new FileSystemEnumerable<MediaItem>(folder, (ref FileSystemEntry f) => new MediaItem { Path = f.ToFullPath(), Kind = MediaKind.Folder, Modified = Written(ref f), Created = Made(ref f) }, Opt(false))
            {
                ShouldIncludePredicate = (ref FileSystemEntry f) => f.IsDirectory
            }.OrderBy(d => d.Name, NaturalComparer.Instance).ToList();
        }
        catch { return []; }
    }

    public static bool HasSubfolders(string folder)
    {
        try
        {
            return new DirectoryInfo(folder).EnumerateDirectories("*", Opt(false)).Any();
        }
        catch { return false; }
    }

    /// <summary>Are there subfolders? And if not, are there photos or videos?</summary>
    public static (bool folders, bool files) Has(string folder)
    {
        var files = false;
        try
        {
            foreach (var isFolder in new FileSystemEnumerable<bool>(folder, (ref FileSystemEntry f) => f.IsDirectory, Opt(false))
            {
                ShouldIncludePredicate = (ref FileSystemEntry f) => f.IsDirectory || Formats.IsMedia(f.FileName.ToString())
            })
            {
                if (isFolder)
                    return (true, files);
                files = true;
            }
        }
        catch { }
        return (false, files);
    }

    public static void Sort(List<MediaItem> list, SortBy by, bool desc)
    {
        var n = NaturalComparer.Instance;
        // The dates may still be coming in on another thread, and an order that changes meanwhile is an error
        var dates = new Dictionary<MediaItem, DateTime>();
        if (by == SortBy.Date)
            foreach (var m in list)
                dates[m] = m.Date;
        Comparison<MediaItem> c = by switch
        {
            SortBy.Date => (a, b) => dates[a].CompareTo(dates[b]),
            SortBy.Size => (a, b) => a.Size.CompareTo(b.Size),
            SortBy.Type => (a, b) => string.Compare(Path.GetExtension(a.Path), Path.GetExtension(b.Path), StringComparison.OrdinalIgnoreCase),
            _ => (a, b) => 0
        };
        var sign = desc ? -1 : 1;
        list.Sort((a, b) =>
        {
            var r = c(a, b);
            if (r == 0)
                r = n.Compare(a.Name, b.Name);
            if (r == 0)
                r = string.CompareOrdinal(a.Path, b.Path);
            return r * sign;
        });
    }
}

/// <summary>The same name order as in Explorer (img2 before img10).</summary>
public sealed class NaturalComparer : IComparer<string>
{
    public static readonly NaturalComparer Instance = new();
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] static extern int StrCmpLogicalW(string a, string b);
    public int Compare(string? a, string? b) => StrCmpLogicalW(a ?? "", b ?? "");
}
