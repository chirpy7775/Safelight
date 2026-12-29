using System.Buffers.Binary;
using System.Globalization;
using MetadataExtractor;
using MetadataExtractor.Formats.Avi;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.QuickTime;
using MDirectory = MetadataExtractor.Directory;
using static Safelight.Core.Loc;

namespace Safelight.Core;

public static class MetaReader
{
    public static IReadOnlyList<MDirectory> Read(string path)
    {
        try
        {
            if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                using var png = WithoutPixels(path);
                return ImageMetadataReader.ReadMetadata(png);
            }
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // The videos of old cameras do not begin like a video and would not be recognised
            return path.EndsWith(".mov", StringComparison.OrdinalIgnoreCase) ? QuickTimeMetadataReader.ReadMetadata(file) : ImageMetadataReader.ReadMetadata(file);
        }
        catch { return []; }
    }

    /// <summary>A PNG would be read whole, pixels included. This leaves the pixels out.</summary>
    static MemoryStream WithoutPixels(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
        var rest = new MemoryStream();
        var head = new byte[8];
        file.ReadExactly(head);   // the signature
        rest.Write(head);
        // Each part: length, type, data, checksum
        while (file.ReadAtLeast(head, 8, throwOnEndOfStream: false) == 8)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(head);
            if (length < 0 || file.Position + length > file.Length)
                break;
            if (head.AsSpan(4).SequenceEqual("IDAT"u8))
            {
                file.Seek(length + 4L, SeekOrigin.Current);
                continue;
            }
            var part = new byte[length + 4];
            file.ReadExactly(part);
            rest.Write(head);
            rest.Write(part);
        }
        rest.Position = 0;
        return rest;
    }

    static IReadOnlyList<MDirectory> Read(byte[] file)
    {
        try
        {
            return ImageMetadataReader.ReadMetadata(new MemoryStream(file, false));
        }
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
        try
        {
            Fill(m, Read(m.Path));
        }
        finally { m.Read = true; }   // at the end: others may be waiting for it
    }

    static void Fill(MediaItem m, IReadOnlyList<MDirectory> dirs)
    {
        m.Taken = DateOf(dirs);
        var (w, h) = SizeOf(dirs);
        if (w == 0 && !m.IsVideo)
        {
            try
            {
                ImageLoader.NeedMagick();
                var i = new ImageMagick.MagickImageInfo(m.Path);
                (w, h) = ((int)i.Width, (int)i.Height);
            }
            catch { }
        }
        if (w > 0 && h > 0)
        {
            m.Width = w;
            m.Height = h;
        }
    }

    /// <summary>The date the file itself gives: when it was shot, by the clock of the camera.</summary>
    static DateTime? DateOf(IReadOnlyList<MDirectory> dirs)
    {
        foreach (var tag in new[] { ExifDirectoryBase.TagDateTimeOriginal, ExifDirectoryBase.TagDateTimeDigitized })
            foreach (var d in dirs.OfType<ExifSubIfdDirectory>())
                if (d.TryGetDateTime(tag, out var t) && Sane(t))
                    return t;
        foreach (var d in dirs.OfType<QuickTimeMetadataHeaderDirectory>())
            foreach (var t in d.Tags)
                // Not from the description: there the day and the month have the order that is set in Windows
                if (t.Name.Contains("Creation Date") && d.GetObject(t.Type) is DateTimeOffset o && Sane(o.LocalDateTime))
                    return o.Offset == TimeSpan.Zero ? o.LocalDateTime : o.DateTime;
        foreach (var d in dirs.OfType<QuickTimeMovieHeaderDirectory>())
            if (d.TryGetDateTime(QuickTimeMovieHeaderDirectory.TagCreated, out var t) && Sane(t))
                return DateTime.SpecifyKind(t, DateTimeKind.Utc).ToLocalTime();   // videos have the time in Greenwich inside
        foreach (var d in dirs.OfType<AviDirectory>())
            if (DateTime.TryParseExact(d.GetString(AviDirectory.TagDateTimeOriginal), "ddd MMM d HH:mm:ss yyyy", CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var t) && Sane(t))
                return t;
        return null;
    }

    static bool Sane(DateTime t) => MediaItem.Known(t) && t < DateTime.Now.AddDays(2);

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
