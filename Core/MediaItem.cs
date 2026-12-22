namespace Safelight.Core;

public sealed class MediaItem
{
    public string Path { get; set; } = "";
    public MediaKind Kind { get; set; }
    public long Size { get; set; }
    public DateTime Modified { get; set; }
    public DateTime Created { get; set; }
    public DateTime? Taken { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public double Duration { get; set; }
    /// <summary>A cloud placeholder: reading it would trigger a download.</summary>
    public bool Offline { get; set; }

    public string Name => System.IO.Path.GetFileName(Path) is { Length: > 0 } n ? n : Path;
    public DateTime Date => Taken ?? Modified;
    public bool IsVideo => Kind == MediaKind.Video;
    public bool IsFolder => Kind == MediaKind.Folder;
    public double Aspect => Width > 0 && Height > 0 ? Math.Clamp((double)Width / Height, 0.4, 3.2) : 1.0;

    public static MediaItem? FromFile(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return null;
            return new MediaItem
            {
                Path = fi.FullName, Kind = Formats.IsVideo(path) ? MediaKind.Video : MediaKind.Image,
                Size = fi.Length, Modified = fi.LastWriteTime, Created = fi.CreationTime,
                Offline = FileScan.IsOffline(fi.Attributes)
            };
        }
        catch { return null; }
    }
}

public sealed record DateHeader(string Text, DateTime Date);
