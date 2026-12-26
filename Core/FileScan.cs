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
        RecurseSubdirectories = recurse, IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.Hidden | FileAttributes.System, BufferSize = 65536
    };

    public static List<MediaItem> Media(string folder, bool recurse, CancellationToken ct = default)
    {
        var res = new List<MediaItem>();
        if (!Directory.Exists(folder)) return res;
        var e = new FileSystemEnumerable<MediaItem>(folder, (ref FileSystemEntry f) => new MediaItem
        {
            Path = f.ToFullPath(),
            Kind = Formats.IsVideo(f.FileName.ToString()) ? MediaKind.Video : MediaKind.Image,
            Size = f.Length, Modified = f.LastWriteTimeUtc.LocalDateTime, Created = f.CreationTimeUtc.LocalDateTime,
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
            if (Formats.LooksLikeMedia(m.Path, m.Size)) res.Add(m);
        }
        return res;
    }

    public static List<MediaItem> Folders(string folder)
    {
        try
        {
            return new DirectoryInfo(folder).EnumerateDirectories("*", Opt(false))
                .Select(d => new MediaItem { Path = d.FullName, Kind = MediaKind.Folder, Modified = d.LastWriteTime, Created = d.CreationTime })
                .OrderBy(d => d.Name, NaturalComparer.Instance).ToList();
        }
        catch { return []; }
    }

    public static bool HasSubfolders(string folder)
    {
        try { return new DirectoryInfo(folder).EnumerateDirectories("*", Opt(false)).Any(); } catch { return false; }
    }

    /// <summary>Are there subfolders? And if not, are there photos or videos?</summary>
    public static (bool folders, bool files) Has(string folder)
    {
        var files = false;
        try
        {
            foreach (var isFolder in new FileSystemEnumerable<bool>(folder, (ref FileSystemEntry f) => f.IsDirectory, Opt(false))
                { ShouldIncludePredicate = (ref FileSystemEntry f) => f.IsDirectory || Formats.IsMedia(f.FileName.ToString()) })
            {
                if (isFolder) return (true, files);
                files = true;
            }
        }
        catch { }
        return (false, files);
    }

    public static void Sort(List<MediaItem> list, SortBy by, bool desc)
    {
        var n = NaturalComparer.Instance;
        Comparison<MediaItem> c = by switch
        {
            SortBy.Date => (a, b) => a.Date.CompareTo(b.Date),
            SortBy.Size => (a, b) => a.Size.CompareTo(b.Size),
            SortBy.Type => (a, b) => string.Compare(Path.GetExtension(a.Path), Path.GetExtension(b.Path), StringComparison.OrdinalIgnoreCase),
            _ => (a, b) => 0
        };
        var sign = desc ? -1 : 1;
        list.Sort((a, b) =>
        {
            var r = c(a, b);
            if (r == 0) r = n.Compare(a.Name, b.Name);
            if (r == 0) r = string.CompareOrdinal(a.Path, b.Path);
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
