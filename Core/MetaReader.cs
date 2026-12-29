using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using MetadataExtractor;
using MetadataExtractor.Formats.Avi;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.QuickTime;
using MetadataExtractor.Formats.Tiff;
using MDirectory = MetadataExtractor.Directory;
using static Safelight.Core.Loc;

namespace Safelight.Core;

public static class MetaReader
{
    /// <summary>Reads no more of the file than it has to. Throws when the file is not there or cannot be opened: that says nothing about what is in it.</summary>
    public static IReadOnlyList<MDirectory> Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
        try
        {
            var begin = Encoding.Latin1.GetString(Start(file, 12));
            file.Position = 0;
            bool Is(string s) => begin.StartsWith(s, StringComparison.Ordinal);
            if (Is("\u0089PNG"))
                return ImageMetadataReader.ReadMetadata(WithoutPixels(file, true));
            if (Is("RIFF") && begin.EndsWith("WEBP", StringComparison.Ordinal))
                return ImageMetadataReader.ReadMetadata(WithoutPixels(file, false));
            if (Is("GIF"))   // there is no date in it, and the size is at the beginning
                return ImageMetadataReader.ReadMetadata(new MemoryStream(Start(file, 1000)));
            if (Is("II*\0") || Is("MM\0*"))
                return TiffMetadataReader.ReadMetadata(path);
            var buffered = new BufferedStream(file);
            // The videos of old cameras do not begin like a video and would not be recognised
            return path.EndsWith(".mov", StringComparison.OrdinalIgnoreCase) ? QuickTimeMetadataReader.ReadMetadata(buffered) : ImageMetadataReader.ReadMetadata(buffered);
        }
        catch when (File.Exists(path)) { return []; }   // damaged, or not what it is called
    }

    static byte[] Start(FileStream file, int length)
    {
        var start = new byte[Math.Min(length, file.Length)];
        file.ReadExactly(start);
        return start;
    }

    /// <summary>A PNG or a WebP would be read whole, pixels included. This leaves the pixels out.</summary>
    /// <param name="file">Without a buffer: the pixels can be in thousands of small parts, and it would be filled with each of them.</param>
    static MemoryStream WithoutPixels(FileStream file, bool png)
    {
        var rest = new MemoryStream();
        rest.Write(Start(file, png ? 8 : 12));   // the signature
        var head = new byte[8];
        // Each part of a PNG: length, type, data, checksum. Of a WebP: type, length, data, and a zero if the length is odd
        while (file.ReadAtLeast(head, 8, throwOnEndOfStream: false) == 8)
        {
            var type = head.AsSpan(png ? 4 : 0, 4);
            var length = png ? BinaryPrimitives.ReadUInt32BigEndian(head) + 4L : (BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4)) + 1L) & ~1L;
            var next = file.Position + length;
            if (next > file.Length)
                break;
            if (!type.SequenceEqual("IDAT"u8) && !type.SequenceEqual("ANMF"u8) && !type.SequenceEqual("ALPH"u8))
            {
                // The size of a simple WebP is where its pixels begin
                if (type.StartsWith("VP8"u8) && length > 32)
                    BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(4), (uint)(length = 32));
                rest.Write(head);
                rest.Write(Start(file, (int)length));
            }
            file.Position = next;
        }
        if (!png)
        {
            rest.Position = 4;
            rest.Write(BitConverter.GetBytes((int)rest.Length - 8));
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

    /// <summary>Fills in the shooting date and the dimensions. Throws when the file cannot be opened: then nothing is known yet.</summary>
    public static void Fill(MediaItem m)
    {
        var dirs = Read(m.Path);
        m.Taken = DateOf(dirs);
        if (SizeOf(dirs) is ( > 0, > 0) size)
            (m.Width, m.Height) = size;
        m.Read = true;   // at the end: others may be waiting for it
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
        // What a camera has noted about a JPEG may be wrong after an editor. Only a TIFF has nothing else
        var (w, h) = Largest(dirs.Where(d => d is not (ExifDirectoryBase or QuickTimeMovieHeaderDirectory)));
        if (w == 0)
            (w, h) = Largest(dirs.OfType<ExifDirectoryBase>());
        var o = 1;
        foreach (var d in dirs.OfType<ExifIfd0Directory>())
            if (d.TryGetInt32(ExifDirectoryBase.TagOrientation, out var v))
                o = v;
        // HEIC/AVIF report the size before their own rotation box; the thumbnail corrects it later.
        return o is >= 5 and <= 8 ? (h, w) : (w, h);
    }

    static (int w, int h) Largest(IEnumerable<MDirectory> dirs)
    {
        int w = 0, h = 0;
        foreach (var d in dirs)
        {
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
        return (w, h);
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
