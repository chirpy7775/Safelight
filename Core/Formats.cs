using System.Collections.Frozen;

namespace Safelight.Core;

public enum MediaKind
{
    Image, Video, Folder
}

public static class Formats
{
    // Decoded by WIC, which ships with every Windows.
    static readonly FrozenSet<string> Wic = Set(".jpg .jpeg .jpe .jfif .png .bmp .dib .gif .tif .tiff .ico .jxr .wdp .hdp");

    static readonly FrozenSet<string> Raw = Set(
        ".dng .cr2 .cr3 .crw .nef .nrw .arw .srf .sr2 .raf .orf .rw2 .pef .srw .rwl .3fr .iiq .kdc .dcr .erf .mrw .x3f .mos .raw");

    // Decoded by the bundled ImageMagick.
    static readonly FrozenSet<string> Magick = Set(
        ".webp .heic .heif .hif .avif .avifs .jxl .jp2 .j2k .jpf .jpx .psd .psb .tga .exr .hdr .qoi .svg .svgz .dds .pcx .ppm .pgm .pbm .pnm .pfm .xcf .apng");

    // Played by the bundled mpv/FFmpeg.
    static readonly FrozenSet<string> Video = Set(
        ".mp4 .m4v .mov .mkv .webm .avi .wmv .flv .f4v .mpg .mpeg .m2v .m2ts .mts .ts .3gp .3g2 .ogv .vob .mxf .asf .divx .ivf .obu .y4m .rmvb");

    static FrozenSet<string> Set(string s) => s.Split(' ').ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static bool IsVideo(string path) => Video.Contains(Path.GetExtension(path));
    public static bool IsWic(string path) => Wic.Contains(Path.GetExtension(path));
    public static bool IsRaw(string path) => Raw.Contains(Path.GetExtension(path));

    public static bool IsImage(string path)
    {
        var e = Path.GetExtension(path);
        return Wic.Contains(e) || Magick.Contains(e) || Raw.Contains(e);
    }

    public static bool IsMedia(string path) => IsImage(path) || IsVideo(path);

    public static IEnumerable<string> ImageExtensions => Wic.Concat(Magick).Concat(Raw).Order();
    public static IEnumerable<string> VideoExtensions => Video.Where(e => e != ".ts").Order();

    /// <summary>".ts" is also TypeScript: a transport stream starts with the 0x47 sync byte.</summary>
    public static bool LooksLikeMedia(string path, long size)
    {
        if (size == 0)
            return false;
        if (!path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
            return true;
        try
        {
            using var f = File.OpenRead(path);
            return f.ReadByte() == 0x47;
        }
        catch { return false; }
    }
}
