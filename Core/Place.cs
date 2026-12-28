using static Safelight.Core.Loc;

namespace Safelight.Core;

/// <summary>Where the folder trees begin.</summary>
public sealed record Place(string Path, Func<string> Name, string Glyph)
{
    /// <summary>Drives come after all others and by their letters.</summary>
    public int Order { get; private init; }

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
