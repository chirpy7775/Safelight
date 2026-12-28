using System.Runtime.InteropServices.WindowsRuntime;
using ImageMagick;
using ImageMagick.Formats;
using Microsoft.Graphics.Canvas;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Safelight.Core;

/// <summary>Premultiplied BGRA pixels, upright, in sRGB.</summary>
public sealed record DecodedImage(byte[] Pixels, int Width, int Height, int FullWidth, int FullHeight);

public static class ImageLoader
{
    public const int MaxTexture = 16384; // Direct3D 11 limit

    /// <summary>Has to be called before ImageMagick is used. It is large, and for most pictures it is not even loaded.</summary>
    public static void NeedMagick() => _ = MagickReady.Value;
    static readonly Lazy<bool> MagickReady = new(() =>
    {
        try
        {
            Paths.Ensure();
            MagickNET.SetTempDirectory(Paths.Temp);
            return true;
        }
        catch { return false; }
    });

    /// <param name="box">Fit inside this square; 0 means full size.</param>
    /// <param name="cover">For a tile: the smaller side need not be larger than this.</param>
    /// <param name="room">Told how many bytes the decoding will take before it starts, and may wait. Not for JPEG and WebP: they decode small at once.</param>
    /// <param name="file">The file itself when there is no path to it: then only its name matters.</param>
    public static DecodedImage Load(string path, int box = 0, CancellationToken ct = default, int cover = 0, Action<long>? room = null, byte[]? file = null)
    {
        ct.ThrowIfCancellationRequested();
        if (Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".jpe" or ".jfif" or ".webp")
            room = null;
        double Fit(int w, int h)
        {
            room?.Invoke((long)w * h * 4);
            room = null;
            var k = Math.Min(1.0, (double)(box > 0 ? box : MaxTexture) / Math.Max(w, h));
            return cover > 0 ? Math.Min(k, (double)cover / Math.Min(w, h)) : k;
        }
        if (LoadFast(path, file, Fit, ct) is { } fast)
            return fast;
        if (room != null)
            try
            {
                NeedMagick();
                var i = new MagickImageInfo(path);
                room((long)i.Width * i.Height * 8);
            }   // its own copy and ours
            catch (MagickException) { }
        room = null;
        var d = LoadAny(path, file, box, ct);
        var k = Fit(d.Width, d.Height);
        if (cover == 0 || k > 0.9)
            return d;
        int w = Math.Max(1, (int)Math.Round(d.Width * k)), h = Math.Max(1, (int)Math.Round(d.Height * k));
        return d with
        {
            Pixels = Pixels.Resize(d.Pixels, d.Width, d.Height, w, h),
            Width = w,
            Height = h
        };
    }

    static DecodedImage? LoadFast(string path, byte[]? data, Func<int, int, double> fit, CancellationToken ct)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var webp = ext == ".webp";
        if (!webp && (!Formats.IsWic(path) || ext == ".ico"))
            return null;
        byte[]? file = null;
        try
        {
            if (data != null)
                return webp ? Webp.Load(data, fit, ct) : Wic.Load(data, fit, ct);
            int length;
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan))
            {
                if (f.Length is 0 or > 256 << 20)
                    return null;
                length = (int)f.Length;
                file = System.Buffers.ArrayPool<byte>.Shared.Rent(length);
                f.ReadExactly(file, 0, length);
            }
            ct.ThrowIfCancellationRequested();
            return webp ? Webp.Load(file.AsSpan(0, length), fit, ct) : Wic.Load(file.AsSpan(0, length), fit, ct);
        }
        catch (Exception e) when (e is not (OperationCanceledException or FileNotFoundException or DirectoryNotFoundException)) { return null; }
        finally { if (file != null) System.Buffers.ArrayPool<byte>.Shared.Return(file); }
    }

    static DecodedImage LoadAny(string path, byte[]? file, int box, CancellationToken ct)
    {
        if (Formats.IsRaw(path))
            return LoadRaw(path, file, box, ct);
        var wicFirst = Formats.IsWic(path);
        try
        {
            return wicFirst ? LoadWic(path, file, box, ct) : LoadMagick(path, file, box, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (FileNotFoundException) { throw; }
        catch
        {
            // Wrong extension or a rare variant: the other decoder usually copes.
            ct.ThrowIfCancellationRequested();
            return wicFirst ? LoadMagick(path, file, box, ct) : LoadWic(path, file, box, ct);
        }
    }

    /// <summary>To video memory. The pixels themselves are not needed after that.</summary>
    public static CanvasBitmap Upload(DecodedImage i, CanvasDevice? device = null)
    {
        var b = CanvasBitmap.CreateFromBytes(device ?? CanvasDevice.GetSharedDevice(), i.Pixels, i.Width, i.Height, Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized);
        Pixels.Done(i.Pixels);
        return b;
    }

    public static T Wait<T>(Windows.Foundation.IAsyncOperation<T> op) => op.AsTask().GetAwaiter().GetResult();

    static DecodedImage LoadWic(string path, byte[]? file, int box, CancellationToken ct)
    {
        using var s = file != null ? new MemoryStream(file, false).AsRandomAccessStream() : Open(path);
        return DecodeWic(s, box, ct);
    }

    /// <summary>WIC keeps its own reference to a file until garbage collection, and other apps could not save or delete
    /// the picture meanwhile. So it gets a copy in memory, and only huge files are read from the disk.</summary>
    public static IRandomAccessStream Open(string path)
    {
        var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan);
        if (f.Length > 256 << 20)
            return f.AsRandomAccessStream();
        using (f)
        {
            var b = new byte[f.Length];
            f.ReadExactly(b);
            return new MemoryStream(b, false).AsRandomAccessStream();
        }
    }

    static DecodedImage DecodeWic(IRandomAccessStream s, int box, CancellationToken ct)
    {
        var dec = Wait(BitmapDecoder.CreateAsync(s));
        BitmapFrame? frame = null;
        if (dec.DecoderInformation?.CodecId == BitmapDecoder.IcoDecoderId)
        {
            // Icons hold several sizes, show the largest one.
            for (uint i = 0; i < dec.FrameCount; i++)
            {
                var f = Wait(dec.GetFrameAsync(i));
                if (frame == null || f.PixelWidth > frame.PixelWidth)
                    frame = f;
            }
        }
        frame ??= Wait(dec.GetFrameAsync(0));
        int w = (int)frame.PixelWidth, h = (int)frame.PixelHeight;
        var swap = frame.OrientedPixelWidth != frame.PixelWidth;
        var limit = box > 0 ? box : MaxTexture;
        var k = Math.Min(1.0, (double)limit / Math.Max(w, h));
        var t = new BitmapTransform();
        int sw = w, sh = h;
        if (k < 1)
        {
            sw = Math.Max(1, (int)Math.Round(w * k));
            sh = Math.Max(1, (int)Math.Round(h * k));
            t.ScaledWidth = (uint)sw;
            t.ScaledHeight = (uint)sh;
            t.InterpolationMode = BitmapInterpolationMode.Fant;
        }
        ct.ThrowIfCancellationRequested();
        var data = Wait(frame.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, t,
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb)).DetachPixelData();
        return swap ? new(data, sh, sw, h, w) : new(data, sw, sh, w, h);
    }

    static MagickReadSettings From(string path, byte[]? file, MagickReadSettings s)
    {
        // Some formats have no signature to tell them by
        if (file != null && MagickFormatInfo.Create(path) is { } f)
            s.Format = f.Format;
        return s;
    }

    static DecodedImage LoadMagick(string path, byte[]? file, int box, CancellationToken ct)
    {
        NeedMagick();
        var settings = From(path, file, new()
        {
            FrameIndex = 0,
            FrameCount = 1
        });
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".svg" or ".svgz")
        {
            settings.BackgroundColor = MagickColors.Transparent;
            settings.Density = new Density(box is > 0 and < 1000 ? 96 : 288);
        }
        using var img = new MagickImage();
        img.Progress += (_, e) => { if (ct.IsCancellationRequested) e.Cancel = true; };
        if (file != null)
            img.Read(file, settings);
        else
            img.Read(path, settings);
        ct.ThrowIfCancellationRequested();
        return FromMagick(img, box, ct, ext is ".avif" or ".heic" or ".heif" or ".hif" ? HdrStill.Detect(path, file) : HdrStill.Transfer.Sdr);
    }

    static DecodedImage FromMagick(MagickImage img, int box, CancellationToken ct, HdrStill.Transfer hdr = HdrStill.Transfer.Sdr)
    {
        if (hdr == HdrStill.Transfer.Sdr && Direct(img, box, ct) is { } d)
            return d;
        img.AutoOrient();
        int fw = (int)img.Width, fh = (int)img.Height;
        if (box > 0 && Math.Max(fw, fh) > box)
            img.Thumbnail(new MagickGeometry((uint)box, (uint)box));
        else if (Math.Max(fw, fh) > MaxTexture)
            img.Resize(MaxTexture, MaxTexture);
        ct.ThrowIfCancellationRequested();
        ToSrgb(img);
        ct.ThrowIfCancellationRequested();
        using var px = img.GetPixelsUnsafe();
        var bytes = px.ToByteArray(PixelMapping.BGRA) ?? throw new InvalidDataException("no pixels");
        if (hdr != HdrStill.Transfer.Sdr)
            HdrStill.ToneMap(bytes, hdr);
        if (img.HasAlpha)
            Premultiply(bytes);
        return new(bytes, (int)img.Width, (int)img.Height, fw, fh);
    }

    /// <summary>The same for ordinary RGB pictures, without the slow ways of ImageMagick to turn, resize, convert and copy them.</summary>
    static unsafe DecodedImage? Direct(MagickImage img, int box, CancellationToken ct)
    {
        int w = (int)img.Width, h = (int)img.Height, n = (int)img.ChannelCount;
        if (img.ColorSpace != ColorSpace.sRGB || n != (img.HasAlpha ? 4 : 3) || (long)w * h > 100_000_000 || Math.Max(w, h) > MaxTexture)
            return null;
        ColourProfile? colours = null;
        if (img.GetColorProfile() is { } p)
        {
            colours = ColourProfile.Parse(p.ToByteArray(), out var ok);
            if (!ok)
                return null;
        }
        var turn = (int)img.Orientation;
        var px = Pixels.New(w * h * 4);
        using (var all = img.GetPixelsUnsafe())
        {
            var s = (byte*)all.GetAreaPointer(0, 0, (uint)w, (uint)h);
            if (s == null)
                return null;
            fixed (byte* d = px)
                Pixels.FromRgb(s, d, (long)w * h, n);
        }
        ct.ThrowIfCancellationRequested();
        var k = box > 0 ? Math.Min(1.0, (double)box / Math.Max(w, h)) : 1;
        int tw = Math.Max(1, (int)Math.Round(w * k)), th = Math.Max(1, (int)Math.Round(h * k));
        if (n == 4)
        {
            colours?.Apply(px);
            Premultiply(px);
        }
        if (k < 1)
            px = Pixels.Resize(px, w, h, tw, th);
        if (n == 3)
            colours?.Apply(px);
        return Pixels.Turn(new(px, tw, th, w, h), turn);
    }

    public static void ToSrgb(MagickImage img)
    {
        try
        {
            var p = img.GetColorProfile();
            if (p != null)
            {
                if (p.Description?.Contains("sRGB", StringComparison.OrdinalIgnoreCase) != true)
                    img.TransformColorSpace(ColorProfiles.SRGB);
            }
            else if (img.ColorSpace == ColorSpace.CMYK)
                img.TransformColorSpace(ColorProfiles.USWebCoatedSWOP, ColorProfiles.SRGB);
            if (img.ColorSpace is not (ColorSpace.sRGB or ColorSpace.Gray))
                img.ColorSpace = ColorSpace.sRGB;
        }
        catch (MagickException) { }
    }

    public static void Premultiply(byte[] b)
    {
        Parallel.For(0, (b.Length + 262143) / 262144, k =>
        {
            for (int i = k * 262144, e = Math.Min(b.Length, i + 262144); i < e; i += 4)
            {
                int a = b[i + 3];
                if (a == 255)
                    continue;
                b[i] = (byte)(b[i] * a / 255);
                b[i + 1] = (byte)(b[i + 1] * a / 255);
                b[i + 2] = (byte)(b[i + 2] * a / 255);
            }
        });
    }

    /// <summary>Cameras embed a finished JPEG in the raw file: showing it takes milliseconds
    /// instead of seconds of demosaicing, and matches what the camera screen showed.</summary>
    static DecodedImage LoadRaw(string path, byte[]? file, int box, CancellationToken ct)
    {
        NeedMagick();
        try
        {
            using var ping = new MagickImage();
            var settings = From(path, file, new(new DngReadDefines { ReadThumbnail = true }));
            if (file != null)
                ping.Ping(file, settings);
            else
                ping.Ping(path, settings);
            var jpeg = ping.GetProfile("dng:thumbnail")?.ToByteArray();
            if (jpeg is { Length: > 1000 } && jpeg[0] == 0xFF && jpeg[1] == 0xD8 && FromCamera(jpeg, box > 0 ? Math.Min(box, 600) : 1500) is { } ready)
                return ready;
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        try
        {
            return LoadMagick(path, file, box, ct);
        }
        catch (MagickException)
        {
            // A camera newer than the decoder: the finished JPEG can be found without knowing the camera
            ct.ThrowIfCancellationRequested();
            file ??= File.ReadAllBytes(path);
            if (JpegInside(file, box > 0 ? Math.Max(box, 600) : 0) is { } at && FromCamera(file.AsSpan(at), 1) is { } found)
                return found;
            throw;
        }

        DecodedImage? FromCamera(ReadOnlySpan<byte> jpeg, int least)
        {
            using var img = new MagickImage(jpeg);
            if (img.Width < least)
                return null;
            if (img.Orientation is Orientation.Undefined or Orientation.TopLeft)
            {
                var o = MetaReader.Orientation(path, file);
                if (o > 1)
                    img.Orientation = (Orientation)o;
            }
            ct.ThrowIfCancellationRequested();
            return FromMagick(img, box, ct);
        }
    }

    /// <summary>Where the best JPEG in a raw file begins: the largest one, for a preview the smallest that is large enough.</summary>
    public static int? JpegInside(ReadOnlySpan<byte> b, int box)
    {
        (int side, int at)? best = null;
        ReadOnlySpan<byte> start = [0xFF, 0xD8, 0xFF];
        for (int at = 0, n; (n = b[at..].IndexOf(start)) >= 0; at++)
        {
            at += n;
            // From one marker to the next up to the size of the picture. The raw data itself may be a lossless JPEG (C3), and that is not a picture yet
            for (var p = at + 2; p + 9 < b.Length && b[p] == 0xFF && b[p + 1] is >= 0xC0 and not (0xC3 or 0xD9 or 0xDA); p += 2 + (b[p + 2] << 8 | b[p + 3]))
            {
                if (b[p + 1] is not (0xC0 or 0xC1 or 0xC2))
                    continue;
                var side = Math.Max(b[p + 5] << 8 | b[p + 6], b[p + 7] << 8 | b[p + 8]);
                if (b[p + 4] == 8 && b[p + 9] == 3 && (best is not { } o || (box > 0 && o.side >= box ? side >= box && side < o.side : side > o.side)))
                    best = (side, at);
                break;
            }
        }
        return best?.at;
    }

    /// <summary>JPEG, or PNG when there is transparency.</summary>
    public static byte[] Encode(byte[] bgra, int w, int h)
    {
        var alpha = false;
        for (var i = 3; i < bgra.Length; i += 4)
            if (bgra[i] != 255)
            {
                alpha = true;
                break;
            }
        using var ms = new InMemoryRandomAccessStream();
        BitmapEncoder enc;
        if (alpha)
            enc = Wait(BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, ms));
        else
        {
            var props = new BitmapPropertySet { { "ImageQuality", new BitmapTypedValue(0.85, Windows.Foundation.PropertyType.Single) } };
            enc = Wait(BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, ms, props));
        }
        enc.SetPixelData(BitmapPixelFormat.Bgra8, alpha ? BitmapAlphaMode.Premultiplied : BitmapAlphaMode.Ignore, (uint)w, (uint)h, 96, 96, bgra);
        enc.FlushAsync().AsTask().GetAwaiter().GetResult();
        var res = new byte[ms.Size];
        ms.Seek(0);
        ms.ReadAsync(res.AsBuffer(), (uint)res.Length, InputStreamOptions.None).AsTask().GetAwaiter().GetResult();
        return res;
    }
}

/// <summary>HDR stills (PQ/HLG, BT.2020) look grey and flat if shown as is: map them to SDR.</summary>
public static class HdrStill
{
    public enum Transfer
    {
        Sdr, Pq, Hlg
    }

    public static Transfer Detect(string path, byte[]? file = null)
    {
        try
        {
            using Stream f = file != null ? new MemoryStream(file, false) : File.OpenRead(path);
            var buf = new byte[(int)Math.Min(f.Length, 65536)];
            f.ReadExactly(buf);
            var at = buf.AsSpan().IndexOf("colrnclx"u8);
            if (at < 0 || at + 12 > buf.Length)
                return Transfer.Sdr;
            return (buf[at + 10] << 8 | buf[at + 11]) switch
            {
                16 => Transfer.Pq,
                18 => Transfer.Hlg,
                _ => Transfer.Sdr
            };
        }
        catch { return Transfer.Sdr; }
    }

    public static void ToneMap(byte[] b, Transfer t)
    {
        var lin = new float[256];
        for (var i = 0; i < 256; i++)
        {
            double v = i / 255.0;
            if (t == Transfer.Pq)
            {
                const double m1 = 2610.0 / 16384, m2 = 2523.0 / 32, c1 = 3424.0 / 4096, c2 = 2413.0 / 128, c3 = 2392.0 / 128;
                var p = Math.Pow(v, 1 / m2);
                lin[i] = (float)(Math.Pow(Math.Max(p - c1, 0) / (c2 - c3 * p), 1 / m1) * 10000 / 203);
            }
            else
            {
                const double a = 0.17883277, bb = 0.28466892, c = 0.55991073;
                var s = v <= 0.5 ? v * v / 3 : (Math.Exp((v - c) / a) + bb) / 12;
                lin[i] = (float)(Math.Pow(s, 1.2) * 1000 / 203);
            }
        }
        var enc = new byte[4097];
        for (var i = 0; i <= 4096; i++)
        {
            var x = i / 4096.0;
            enc[i] = (byte)Math.Round(255 * (x <= 0.0031308 ? 12.92 * x : 1.055 * Math.Pow(x, 1 / 2.4) - 0.055));
        }
        const float white = 1000f / 203;
        Parallel.For(0, (b.Length + 262143) / 262144, k =>
        {
            for (int i = k * 262144, e = Math.Min(b.Length, i + 262144); i < e; i += 4)
            {
                float bl = lin[b[i]], g = lin[b[i + 1]], r = lin[b[i + 2]];
                float r2 = 1.6605f * r - 0.5876f * g - 0.0728f * bl, g2 = -0.1246f * r + 1.1329f * g - 0.0083f * bl, b2 = -0.0182f * r - 0.1006f * g + 1.1187f * bl;
                // Extended Reinhard on the brightest channel keeps the hue.
                var m = Math.Max(r2, Math.Max(g2, b2));
                var s = m <= 0 ? 0 : (1 + m / (white * white)) / (1 + m) * 1.25f;
                b[i] = enc[Q(b2 * s)];
                b[i + 1] = enc[Q(g2 * s)];
                b[i + 2] = enc[Q(r2 * s)];
            }
        });
        static int Q(float v) => (int)(Math.Clamp(v, 0f, 1f) * 4096);
    }
}
