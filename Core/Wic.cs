using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Safelight.Core;

/// <summary>
/// The everyday pictures (JPEG, PNG, BMP, TIFF, GIF) straight from the Windows decoders. The WinRT classes over them always
/// decode the full size and convert colours even from sRGB to sRGB, which takes three times longer than the decoding.
/// Whatever is unusual returns null and takes the ordinary path.
/// </summary>
public static unsafe class Wic
{
    [DllImport("ole32.dll")] static extern int CoCreateInstance(in Guid clsid, nint outer, uint ctx, in Guid iid, out nint p);

    static readonly Guid FactoryClass = new("cacaf262-9370-4615-a13b-9f5539da4c0a"), FactoryId = new("ec5ec8a9-c395-4314-9c77-54d7a935ff70"),
        TransformId = new("3b16811b-6a43-4ec9-b713-3d5a0c13b940");

    // The last byte tells the pixel formats of WIC apart
    static Guid Format(byte n) => new(0x6fddc324, 0x4e03, 0x4bfe, 0xb1, 0x85, 0x3d, 0x77, 0x76, 0x8d, 0xc9, n);
    const byte Gray8 = 0x08, Bgr24 = 0x0c, Bgr32 = 0x0e, Bgra32 = 0x0f;

    static readonly Lazy<nint> Factory = new(() => CoCreateInstance(FactoryClass, 0, 1, FactoryId, out var p) >= 0 ? p : 0);

    static void** V(nint p) => *(void***)p;

    static void Free(nint p)
    {
        if (p != 0)
            Marshal.Release(p);
    }

    static void Check(int hr)
    {
        if (hr < 0)
            Marshal.ThrowExceptionForHR(hr);
    }

    /// <param name="fit">How much smaller the picture has to be, from its size.</param>
    public static DecodedImage? Load(ReadOnlySpan<byte> file, Func<int, int, double> fit, CancellationToken ct)
    {
        if (Factory.Value == 0)
            return null;
        fixed (byte* data = file)
        {
            nint stream = 0, dec = 0, frame = 0;
            try
            {
                var fac = Factory.Value;
                Check(((delegate* unmanaged<nint, nint*, int>)V(fac)[14])(fac, &stream));
                Check(((delegate* unmanaged<nint, byte*, uint, int>)V(stream)[16])(stream, data, (uint)file.Length));
                Check(((delegate* unmanaged<nint, nint, Guid*, uint, nint*, int>)V(fac)[4])(fac, stream, null, 0, &dec));
                Check(((delegate* unmanaged<nint, uint, nint*, int>)V(dec)[13])(dec, 0, &frame));
                return Decode(fac, frame, fit, ct);
            }
            finally
            {
                Free(frame);
                Free(dec);
                Free(stream);
            }
        }
    }

    static DecodedImage? Decode(nint fac, nint frame, Func<int, int, double> fit, CancellationToken ct)
    {
        uint fw, fh;
        Guid src;
        Check(((delegate* unmanaged<nint, uint*, uint*, int>)V(frame)[3])(frame, &fw, &fh));
        Check(((delegate* unmanaged<nint, Guid*, int>)V(frame)[4])(frame, &src));
        var kind = ((byte*)&src)[15];
        // Palettes, grey, 8 bits per channel. CMYK, 16 bits and HDR go the ordinary way.
        if (src != Format(kind) || kind is not ((>= 1 and <= 8) or Bgr24 or 0x0d or Bgr32 or Bgra32 or 0x10))
            return null;
        if (!Colours(fac, frame, out var profile))
            return null;
        var turn = Orientation(frame);

        int w = (int)fw, h = (int)fh;
        var k = fit(w, h);
        int tw = Math.Max(1, (int)Math.Round(w * k)), th = Math.Max(1, (int)Math.Round(h * k));

        var px = Scaled(frame, w, h, k < 1 ? 1.25 * k : 1, out var sw, out var sh, ct) ?? Whole(fac, frame, w, h, out sw, out sh);
        if (px == null)
            return null;
        ct.ThrowIfCancellationRequested();
        if (kind is Bgra32 or 0x10 or (>= 1 and <= 4))
        {
            profile?.Apply(px);
            ImageLoader.Premultiply(px);
            if (k < 1)
                px = Pixels.Resize(px, sw, sh, tw, th);
        }
        else
        {
            // The conversion is cheaper on the small picture
            if (k < 1)
                px = Pixels.Resize(px, sw, sh, tw, th);
            profile?.Apply(px);
        }
        if (k < 1)
        {
            sw = tw;
            sh = th;
        }
        ct.ThrowIfCancellationRequested();
        return Pixels.Turn(new(px, sw, sh, w, h), turn);
    }

    /// <summary>JPEG decodes to 1/2, 1/4 and 1/8 at a fraction of the cost.</summary>
    static byte[]? Scaled(nint frame, int w, int h, double k, out int sw, out int sh, CancellationToken ct)
    {
        sw = w;
        sh = h;
        if (Marshal.QueryInterface(frame, in TransformId, out var t) < 0)
            return null;
        try
        {
            // The smallest that is still large enough. If one only asks for a size in between, the answer may be too small a one
            var part = k <= 1 / 8.0 ? 8 : k <= 1 / 4.0 ? 4 : k <= 1 / 2.0 ? 2 : 1;
            uint cw = (uint)((w + part - 1) / part), ch = (uint)((h + part - 1) / part);
            if (((delegate* unmanaged<nint, uint*, uint*, int>)V(t)[4])(t, &cw, &ch) < 0 || cw < w / part || ch < h / part || cw > w || ch > h)
                (cw, ch) = ((uint)w, (uint)h);
            var f = Format(Bgra32);
            if (((delegate* unmanaged<nint, Guid*, int>)V(t)[5])(t, &f) < 0)
                return null;
            var n = ((byte*)&f)[15];
            if (f != Format(n) || n is not (Gray8 or Bgr24 or Bgr32 or Bgra32))
                return null;
            var bpp = n == Gray8 ? 1 : n == Bgr24 ? 3 : 4;
            long count = (long)cw * ch;
            if (count * 4 > Array.MaxLength)
                return null;
            var px = Pixels.New((int)(count * 4));
            fixed (byte* p = px)
            {
                // Narrow pixels go to the end of the buffer and spread from there over the whole of it
                var at = p + count * (4 - bpp);
                if (((delegate* unmanaged<nint, void*, uint, uint, Guid*, int, uint, uint, byte*, int>)V(t)[3])(t, null, cw, ch, &f, 0, cw * (uint)bpp, (uint)(count * bpp), at) < 0)
                    return null;
                ct.ThrowIfCancellationRequested();
                if (bpp < 4)
                    Pixels.Spread(at, p, count, bpp);
                else if (n == Bgr32)
                    Pixels.Opaque(px);
            }
            sw = (int)cw;
            sh = (int)ch;
            return px;
        }
        finally { Free(t); }
    }

    static byte[]? Whole(nint fac, nint frame, int w, int h, out int sw, out int sh)
    {
        sw = w;
        sh = h;
        if ((long)w * h * 4 > Array.MaxLength)
            return null;
        nint c = 0;
        try
        {
            Check(((delegate* unmanaged<nint, nint*, int>)V(fac)[10])(fac, &c));
            var f = Format(Bgra32);
            Check(((delegate* unmanaged<nint, nint, Guid*, int, nint, double, int, int>)V(c)[8])(c, frame, &f, 0, 0, 0, 0));
            var px = Pixels.New(w * h * 4);
            fixed (byte* p = px)
                Check(((delegate* unmanaged<nint, void*, uint, uint, byte*, int>)V(c)[7])(c, null, (uint)w * 4, (uint)px.Length, p));
            return px;
        }
        finally { Free(c); }
    }

    /// <summary>False: only the ordinary path can convert these colours. No profile means sRGB.</summary>
    static bool Colours(nint fac, nint frame, out ColourProfile? profile)
    {
        profile = null;
        uint n = 0;
        if (((delegate* unmanaged<nint, uint, nint*, uint*, int>)V(frame)[9])(frame, 0, null, &n) < 0 || n == 0)
            return true;
        n = Math.Min(n, 4);
        var c = stackalloc nint[4] { 0, 0, 0, 0 };
        try
        {
            for (var i = 0; i < n; i++)
                Check(((delegate* unmanaged<nint, nint*, int>)V(fac)[15])(fac, c + i));
            Check(((delegate* unmanaged<nint, uint, nint*, uint*, int>)V(frame)[9])(frame, n, c, &n));
            var adobe = false;
            for (var i = 0; i < n; i++)
            {
                int type;
                uint v;
                Check(((delegate* unmanaged<nint, int*, int>)V(c[i])[6])(c[i], &type));
                if (type == 1)
                {
                    Check(((delegate* unmanaged<nint, uint, byte*, uint*, int>)V(c[i])[7])(c[i], 0, null, &v));
                    var b = new byte[v];
                    fixed (byte* p = b)
                        Check(((delegate* unmanaged<nint, uint, byte*, uint*, int>)V(c[i])[7])(c[i], v, p, &v));
                    profile = ColourProfile.Parse(b, out var ok);
                    return ok;
                }
                if (type == 2 && ((delegate* unmanaged<nint, uint*, int>)V(c[i])[8])(c[i], &v) >= 0 && v == 2)
                    adobe = true;
            }
            return !adobe;
        }
        finally
        {
            for (var i = 0;
            i < 4;
            i++)
                Free(c[i]);
        }
    }

    static int Orientation(nint frame)
    {
        nint q = 0;
        if (((delegate* unmanaged<nint, nint*, int>)V(frame)[8])(frame, &q) < 0)
            return 1;
        try
        {
            var v = stackalloc long[3] { 0, 0, 0 };   // PROPVARIANT
            fixed (char* name = "System.Photo.Orientation")
                if (((delegate* unmanaged<nint, char*, long*, int>)V(q)[5])(q, name, v) < 0)
                    return 1;
            var o = *(ushort*)v == 18 ? *(ushort*)(v + 1) : 1;   // VT_UI2
            return o is >= 1 and <= 8 ? o : 1;
        }
        finally { Free(q); }
    }
}
