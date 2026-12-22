namespace Safelight.Core;

/// <summary>Rotates a JPEG by changing its orientation tag: the picture itself is not recompressed.</summary>
public static class JpegRotate
{
    // index = current orientation, value = the same turned 90 degrees clockwise
    static readonly int[] Cw = [6, 6, 7, 8, 5, 2, 3, 4, 1];

    static readonly object Lock = new();

    /// <summary>One at a time: two quick turns must add up, not overwrite each other.</summary>
    public static bool Rotate(string path, bool clockwise) { lock (Lock) return Turn(path, clockwise); }

    static bool Turn(string path, bool clockwise)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".jpe" or ".jfif")) return false;
        try
        {
            var fi = new FileInfo(path);
            if (fi.IsReadOnly) return false;
            DateTime written = fi.LastWriteTimeUtc, created = fi.CreationTimeUtc;
            var b = File.ReadAllBytes(path);
            if (b.Length < 4 || b[0] != 0xFF || b[1] != 0xD8) return false;
            int at = -1, insert = 2; bool le = false, exif = false;
            for (var i = 2; i + 4 < b.Length && b[i] == 0xFF && b[i + 1] is not (0xDA or 0xD9);)
            {
                int len = b[i + 2] << 8 | b[i + 3], p = i + 4;
                if (b[i + 1] == 0xE0 && i == 2) insert = i + 2 + len;
                if (b[i + 1] == 0xE1 && len > 16 && b.AsSpan(p, 6).SequenceEqual("Exif\0\0"u8))
                {
                    exif = true;
                    var t = p + 6; var end = Math.Min(b.Length, i + 2 + len);
                    le = b[t] == 'I';
                    int U16(int o) => le ? b[o] | b[o + 1] << 8 : b[o] << 8 | b[o + 1];
                    int U32(int o) => le ? U16(o) | U16(o + 2) << 16 : U16(o) << 16 | U16(o + 2);
                    var ifd = t + U32(t + 4);
                    if (ifd < t || ifd + 2 > end) return false;
                    for (int n = U16(ifd), e = ifd + 2; n > 0 && e + 12 <= end; n--, e += 12)
                        if (U16(e) == 0x112) { at = e + 8; break; }
                    break;
                }
                i += 2 + len;
            }
            if (exif && at < 0) return false; // no room for the tag without rebuilding the block
            var cur = at < 0 ? 1 : le ? b[at] : b[at + 1];
            if (cur is < 1 or > 8) cur = 1;
            var next = clockwise ? Cw[cur] : Cw[Cw[Cw[cur]]];
            if (at >= 0)
            {
                using var f = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
                f.Position = le ? at : at + 1;
                f.WriteByte((byte)next);
            }
            else
            {
                byte[] seg = [0xFF, 0xE1, 0, 34, .. "Exif\0\0"u8, (byte)'M', (byte)'M', 0, 42, 0, 0, 0, 8, 0, 1, 1, 0x12, 0, 3, 0, 0, 0, 1, 0, (byte)next, 0, 0, 0, 0, 0, 0];
                var tmp = path + ".safelight-tmp";
                try
                {
                    using (var f = File.Create(tmp)) { f.Write(b, 0, insert); f.Write(seg); f.Write(b, insert, b.Length - insert); }
                    File.Replace(tmp, path, null);
                }
                finally { if (File.Exists(tmp)) File.Delete(tmp); }
            }
            // Keep dates: the photo must not jump in the gallery. One tick marks the file as changed for the cache.
            File.SetCreationTimeUtc(path, created);
            File.SetLastWriteTimeUtc(path, written.AddMilliseconds(1));
            return true;
        }
        catch (Exception e) { Paths.LogError("rotate", e); return false; }
    }
}
