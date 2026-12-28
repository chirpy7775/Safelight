namespace Safelight.Core;

/// <summary>What became of a turn.</summary>
public enum Turned
{
    Saved, Format, ReadOnly, NoPlace, Failed
}

/// <summary>Rotates a JPEG by changing its orientation tag: the picture itself is not recompressed.</summary>
public static class JpegRotate
{
    // index = current orientation, value = the same turned 90 degrees clockwise
    static readonly int[] Cw = [6, 6, 7, 8, 5, 2, 3, 4, 1];

    static readonly object Lock = new();

    /// <summary>One at a time: two quick turns must add up, not overwrite each other.</summary>
    public static Turned Rotate(string path, bool clockwise)
    {
        lock (Lock)
            return Turn(path, clockwise);
    }

    static Turned Turn(string path, bool clockwise)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".jpe" or ".jfif"))
            return Turned.Format;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists)
                return Turned.Failed;   // a missing file counts as read-only
            if (fi.IsReadOnly)
                return Turned.ReadOnly;
            DateTime written = fi.LastWriteTimeUtc, created = fi.CreationTimeUtc;
            var b = File.ReadAllBytes(path);
            if (b.Length < 4 || b[0] != 0xFF || b[1] != 0xD8)
                return Turned.Format;
            // from, to: the EXIF block, or the place for a new one
            int at = -1, tiff = -1, from = 2, to = 2;
            bool le = false, pages = false;
            for (var i = 2; i + 4 < b.Length && b[i] == 0xFF && b[i + 1] is not (0xDA or 0xD9);)
            {
                int len = b[i + 2] << 8 | b[i + 3], p = i + 4, end = i + 2 + len;
                if (end > b.Length)
                    return Turned.NoPlace;
                if (b[i + 1] == 0xE0 && i == 2)
                    from = to = end;
                if (b[i + 1] == 0xE2 && len > 6 && b.AsSpan(p, 4).SequenceEqual("MPF\0"u8))
                    pages = true;
                if (b[i + 1] == 0xE1 && len > 16 && b.AsSpan(p, 6).SequenceEqual("Exif\0\0"u8))
                {
                    (tiff, from, to) = (p + 6, i, end);
                    le = b[tiff] == 'I';
                    int U16(int o) => le ? b[o] | b[o + 1] << 8 : b[o] << 8 | b[o + 1];
                    int U32(int o) => le ? U16(o) | U16(o + 2) << 16 : U16(o) << 16 | U16(o + 2);
                    var ifd = tiff + U32(tiff + 4);
                    if (ifd < tiff || ifd + 2 > end)
                        return Turned.NoPlace;
                    for (int n = U16(ifd), e = ifd + 2; n > 0 && e + 12 <= end; n--, e += 12)
                        if (U16(e) == 0x112)
                        {
                            at = e + 8;
                            break;
                        }
                    break;
                }
                i = end;
            }
            var cur = at < 0 ? 1 : le ? b[at] : b[at + 1];
            if (cur is < 1 or > 8)
                cur = 1;
            var next = clockwise ? Cw[cur] : Cw[Cw[Cw[cur]]];
            if (at >= 0)
            {
                using var f = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
                f.Position = le ? at : at + 1;
                f.WriteByte((byte)next);
            }
            else
            {
                // A table of further pictures in front of the block counts the bytes up to them, so the block must not grow then
                byte[]? exif = tiff < 0
                    ? [(byte)'M', (byte)'M', 0, 42, 0, 0, 0, 8, 0, 1, 1, 0x12, 0, 3, 0, 0, 0, 1, 0, (byte)next, 0, 0, 0, 0, 0, 0]
                    : pages ? null : AddTag(b[tiff..to], le, next);
                if (exif == null)
                    return Turned.NoPlace;
                var size = exif.Length + 8;
                byte[] head = [0xFF, 0xE1, (byte)(size >> 8), (byte)size, .. "Exif\0\0"u8];
                var tmp = path + ".safelight-tmp";
                try
                {
                    using (var f = File.Create(tmp))
                    {
                        f.Write(b, 0, from);
                        f.Write(head);
                        f.Write(exif);
                        f.Write(b, to, b.Length - to);
                    }
                    File.Replace(tmp, path, null);
                }
                finally { if (File.Exists(tmp)) File.Delete(tmp); }
            }
            // Keep dates: the photo must not jump in the gallery. One tick marks the file as changed for the cache.
            File.SetCreationTimeUtc(path, created);
            File.SetLastWriteTimeUtc(path, written.AddMilliseconds(1));
            return Turned.Saved;
        }
        catch (Exception e)
        {
            Paths.LogError("rotate", e);
            return Turned.Failed;
        }
    }

    /// <summary>
    /// Adds the orientation to EXIF data without it. There is no gap for it in the list of tags, so a longer copy of the list goes to the end
    /// and the header points there. All the rest stays in its place, because the tags find their values by the distance from the header.
    /// Null: the data is damaged, or it would be longer than a JPEG allows.
    /// </summary>
    static byte[]? AddTag(byte[] tiff, bool le, int value)
    {
        int U16(int o) => le ? tiff[o] | tiff[o + 1] << 8 : tiff[o] << 8 | tiff[o + 1];
        int U32(int o) => le ? U16(o) | U16(o + 2) << 16 : U16(o) << 16 | U16(o + 2);
        byte[] B16(int v) => le ? [(byte)v, (byte)(v >> 8)] : [(byte)(v >> 8), (byte)v];
        byte[] B32(int v) => le ? [.. B16(v), .. B16(v >> 16)] : [.. B16(v >> 16), .. B16(v)];
        int ifd = U32(4), n = U16(ifd), first = ifd + 2, last = first + n * 12;
        if (U16(2) != 42 || last + 4 > tiff.Length)
            return null;
        var place = first;                                    // the tags are in ascending order
        while (place < last && U16(place) < 0x112)
            place += 12;
        var copy = tiff.Length + tiff.Length % 2;             // and a list begins at an even place
        // Many readers take the list of the preview only if it follows the main one, so a copy of it comes along
        int preview = U32(last), size = preview > 0 && preview < tiff.Length - 1 ? U16(preview) * 12 + 6 : 0;
        if (preview + size > tiff.Length)
            size = 0;
        var after = size > 0 ? copy + 2 + (n + 1) * 12 + 4 : preview;
        byte[] r = [.. tiff, .. new byte[copy - tiff.Length], .. B16(n + 1), .. tiff[first..place],
            .. B16(0x112), .. B16(3), .. B32(1), .. B16(value), 0, 0, .. tiff[place..last], .. B32(after), .. tiff.AsSpan(size > 0 ? preview : 0, size)];
        B32(copy).CopyTo(r, 4);
        return r.Length + 8 <= 0xFFFF ? r : null;
    }
}
