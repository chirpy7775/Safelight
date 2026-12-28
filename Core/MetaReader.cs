using System.Globalization;
using System.Text.RegularExpressions;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.QuickTime;
using MDirectory = MetadataExtractor.Directory;
using static Safelight.Core.Loc;

namespace Safelight.Core;

public static partial class MetaReader
{
    // IMG_20230514_123456, PXL_20230514_..., Screenshot_2023-05-14-12-34-56, photo_2023-05-14_12-34-56
    [GeneratedRegex(@"(?<!\d)(20[0-3]\d|19[89]\d)[-_.]?(0[1-9]|1[0-2])[-_.]?(0[1-9]|[12]\d|3[01])(?:[-_. T]{0,3}([01]\d|2[0-3])[-_.:]?([0-5]\d)[-_.:]?([0-5]\d))?(?!\d{4})")]
    private static partial Regex NameDate();

    public static IReadOnlyList<MDirectory> Read(string path)
    {
        try
        { return ImageMetadataReader.ReadMetadata(path); }
        catch { return []; }
    }

    static IReadOnlyList<MDirectory> Read(byte[] file)
    {
        try
        { return ImageMetadataReader.ReadMetadata(new MemoryStream(file, false)); }
        catch { return []; }
    }

    public static int Orientation(string path, byte[]? file = null)
    {
        foreach (var d in (file != null ? Read(file) : Read(path)).OfType<ExifIfd0Directory>())
            if (d.TryGetInt32(ExifDirectoryBase.TagOrientation, out var o))
                return o;
        return 1;
    }

    /// <summary>Fills in the shooting date and the dimensions.</summary>
    public static void Fill(MediaItem m)
    {
        var dirs = Read(m.Path);
        m.Read = true;
        m.Taken = DateOf(dirs, m.Name) ?? DateFromName(m.Name);
        var (w, h) = SizeOf(dirs);
        if (w == 0 && !m.IsVideo)
        {
            try
            { ImageLoader.NeedMagick(); var i = new ImageMagick.MagickImageInfo(m.Path); (w, h) = ((int)i.Width, (int)i.Height); }
            catch { }
        }
        if (w > 0 && h > 0)
        { m.Width = w; m.Height = h; }
    }

    static DateTime? DateOf(IReadOnlyList<MDirectory> dirs, string name)
    {
        foreach (var tag in new[] { ExifDirectoryBase.TagDateTimeOriginal, ExifDirectoryBase.TagDateTimeDigitized })
            foreach (var d in dirs.OfType<ExifSubIfdDirectory>())
                if (d.TryGetDateTime(tag, out var t) && Sane(t))
                    return t;
        foreach (var d in dirs.OfType<QuickTimeMetadataHeaderDirectory>())
            foreach (var t in d.Tags)
                if (t.Name.Contains("Creation Date") && DateTimeOffset.TryParse(t.Description, CultureInfo.InvariantCulture, out var o) && Sane(o.LocalDateTime))
                    return o.Offset == TimeSpan.Zero ? OfVideo(o.UtcDateTime, default, name) : o.DateTime;   // as on the clock of the phone, like in photos
        foreach (var d in dirs.OfType<QuickTimeMovieHeaderDirectory>())
            if (d.TryGetDateTime(QuickTimeMovieHeaderDirectory.TagCreated, out var t) && Sane(t))
                return OfVideo(t, d.GetObject(QuickTimeMovieHeaderDirectory.TagDuration) is TimeSpan span ? span : default, name);
        return null;
    }

    /// <summary>Videos have the time in Greenwich inside, without the place, but many phones write the time on their own clock into the name. And after a conversion
    /// the date inside may be that of the conversion. So of two dates far from each other the earlier one is right.</summary>
    /// <param name="inside">The start or the end of the recording: both are usual.</param>
    internal static DateTime OfVideo(DateTime inside, TimeSpan length, string name)
    {
        var here = DateTime.SpecifyKind(inside, DateTimeKind.Utc).ToLocalTime();
        if (DateFromName(name) is not { } n)
            return here;
        if (n.TimeOfDay == TimeSpan.Zero)
            return n < here.Date.AddDays(-1) ? n : here;
        TimeSpan zones = TimeSpan.FromHours(14.5), near = TimeSpan.FromMinutes(5);
        if (n > inside + zones)
            return here;
        // The Pixel names its files by the time in Greenwich too
        return n > inside - length - near && n < inside + near ? here : n;
    }

    static bool Sane(DateTime t) => t.Year >= 1980 && t < DateTime.Now.AddDays(2);

    public static DateTime? DateFromName(string name)
    {
        var m = NameDate().Match(name);
        if (!m.Success)
            return null;
        int G(int i) => m.Groups[i].Success ? int.Parse(m.Groups[i].Value) : 0;
        try
        { var t = new DateTime(G(1), G(2), G(3), G(4), G(5), G(6)); return Sane(t) ? t : null; }
        catch { return null; }
    }

    static (int, int) SizeOf(IReadOnlyList<MDirectory> dirs)
    {
        int w = 0, h = 0, o = 1;
        foreach (var d in dirs)
        {
            if (d is ExifIfd0Directory && d.TryGetInt32(ExifDirectoryBase.TagOrientation, out var v))
                o = v;
            if (d is ExifDirectoryBase or QuickTimeMovieHeaderDirectory)
                continue;
            int dw = 0, dh = 0;
            foreach (var t in d.Tags)
            {
                if (t.Name is "Image Width" or "Width")
                    d.TryGetInt32(t.Type, out dw);
                else if (t.Name is "Image Height" or "Height")
                    d.TryGetInt32(t.Type, out dh);
            }
            if ((long)dw * dh > (long)w * h)
                (w, h) = (dw, dh);
        }
        // HEIC/AVIF report the size before their own rotation box; the thumbnail corrects it later.
        return o is >= 5 and <= 8 ? (h, w) : (w, h);
    }

    /// <summary>Label/value pairs for the info pane.</summary>
    public static List<(string, string)> Details(string path)
    {
        var r = new List<(string, string)>();
        var dirs = Read(path);
        var ifd0 = dirs.OfType<ExifIfd0Directory>().FirstOrDefault();
        var sub = dirs.OfType<ExifSubIfdDirectory>().Where(d => d.TagCount > 3).FirstOrDefault();
        var make = ifd0?.GetDescription(ExifDirectoryBase.TagMake)?.Trim();
        var model = ifd0?.GetDescription(ExifDirectoryBase.TagModel)?.Trim();
        if (model != null)
            r.Add((Tr("Camera"), make != null && !model.StartsWith(make, StringComparison.OrdinalIgnoreCase) ? $"{make} {model}" : model));
        if (sub != null)
        {
            var lens = sub.GetDescription(ExifDirectoryBase.TagLensModel);
            if (!string.IsNullOrWhiteSpace(lens))
                r.Add((Tr("Lens"), lens));
            var shot = new List<string>();
            if (sub.TryGetRational(ExifDirectoryBase.TagFNumber, out var f))
                shot.Add($"ƒ/{f.ToDouble():0.#}");
            if (sub.TryGetRational(ExifDirectoryBase.TagExposureTime, out var e) && e.ToDouble() > 0)
                shot.Add(e.ToDouble() < 0.4 ? $"1/{1 / e.ToDouble():0} {Tr("s")}" : $"{e.ToDouble():0.#} {Tr("s")}");
            if (sub.TryGetRational(ExifDirectoryBase.TagFocalLength, out var fl))
                shot.Add($"{fl.ToDouble():0.#} {Tr("mm")}");
            if (sub.TryGetInt32(ExifDirectoryBase.TagIsoEquivalent, out var iso))
                shot.Add($"ISO {iso}");
            if (shot.Count > 0)
                r.Add((Tr("Exposure"), string.Join("  ·  ", shot)));
        }
        var gps = dirs.OfType<GpsDirectory>().FirstOrDefault();
        if (gps != null && gps.TryGetGeoLocation(out var g) && !g.IsZero)
            r.Add((Tr("Location"), string.Create(CultureInfo.InvariantCulture, $"{g.Latitude:0.00000}, {g.Longitude:0.00000}")));
        return r;
    }
}
