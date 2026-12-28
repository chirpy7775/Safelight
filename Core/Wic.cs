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
            finally { Free(frame); Free(dec); Free(stream); }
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

        var px = Scaled(frame, w, h, k < 1 ? 1.6 * k : 1, out var sw, out var sh, ct) ?? Whole(fac, frame, w, h, out sw, out sh);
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
            uint cw = (uint)Math.Min(w, Math.Ceiling(w * k)), ch = (uint)Math.Min(h, Math.Ceiling(h * k));
            if (((delegate* unmanaged<nint, uint*, uint*, int>)V(t)[4])(t, &cw, &ch) < 0 || cw < w * Math.Min(1, k) * 0.99 || cw > w || ch > h)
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
        finally { for (var i = 0; i < 4; i++) Free(c[i]); }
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

/// <summary>Work on whole BGRA pictures.</summary>
public static unsafe class Pixels
{
    // Two whole photos, and enough small ones for all threads that make thumbnails
    static readonly WeakReference<byte[]>?[] Large = new WeakReference<byte[]>?[2], Small = new WeakReference<byte[]>?[16];
    static int _next;
    static WeakReference<byte[]>?[] Spare(int length) => length > 12 << 20 ? Large : Small;

    /// <summary>A buffer with any content. Photos of one camera have one size, so the last buffers fit again.</summary>
    public static byte[] New(int length)
    {
        var spare = Spare(length);
        if (length > 1 << 16)
            lock (spare)
                for (var i = 0; i < spare.Length; i++)
                    if (spare[i] is { } w && w.TryGetTarget(out var b) && b.Length == length)
                    {
                        spare[i] = null;
                        return b;
                    }
        return GC.AllocateUninitializedArray<byte>(length);
    }

    /// <summary>Nobody uses this buffer any more.</summary>
    public static void Done(byte[] b)
    {
        if (b.Length <= 1 << 16)
            return;
        var spare = Spare(b.Length);
        lock (spare)
        {
            var i = Array.IndexOf(spare, null);
            spare[i >= 0 ? i : (_next++ & int.MaxValue) % spare.Length] = new(b);
        }
    }

    /// <summary>Grey or BGR pixels to BGRA. The source may lie at the end of the target.</summary>
    public static void Spread(byte* s, byte* d, long n, int bpp)
    {
        long i = 0;
        if (Ssse3.IsSupported)
        {
            var opaque = Vector128.Create(0xFF000000u).AsByte();
            var order = bpp == 3 ? Vector128.Create((byte)0, 1, 2, 128, 3, 4, 5, 128, 6, 7, 8, 128, 9, 10, 11, 128) : Vector128.Create((byte)0, 0, 0, 128, 1, 1, 1, 128, 2, 2, 2, 128, 3, 3, 3, 128);
            for (; i + 8 <= n; i += 4)
                (Ssse3.Shuffle(Sse2.LoadVector128(s + i * bpp), order) | opaque).Store(d + i * 4);
        }
        for (; i < n; i++)
        {
            byte b = s[i * bpp], g = bpp == 3 ? s[i * 3 + 1] : b, r = bpp == 3 ? s[i * 3 + 2] : b;
            d[i * 4] = b;
            d[i * 4 + 1] = g;
            d[i * 4 + 2] = r;
            d[i * 4 + 3] = 255;
        }
    }

    /// <summary>RGB or RGBA pixels to BGRA.</summary>
    public static void FromRgb(byte* s, byte* d, long n, int bpp)
    {
        const int Part = 1 << 18;
        var parts = (int)((n + Part - 1) / Part);
        void Run(int part)
        {
            long i = (long)part * Part, end = Math.Min(n, i + Part);
            if (Ssse3.IsSupported)
            {
                var opaque = Vector128.Create(bpp == 3 ? 0xFF000000u : 0).AsByte();
                var order = bpp == 3 ? Vector128.Create((byte)2, 1, 0, 128, 5, 4, 3, 128, 8, 7, 6, 128, 11, 10, 9, 128) : Vector128.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
                for (; i + 8 <= end; i += 4)
                    (Ssse3.Shuffle(Sse2.LoadVector128(s + i * bpp), order) | opaque).Store(d + i * 4);
            }
            for (; i < end; i++)
            {
                var a = s + i * bpp;
                var b = d + i * 4;
                b[0] = a[2];
                b[1] = a[1];
                b[2] = a[0];
                b[3] = bpp == 4 ? a[3] : (byte)255;
            }
        }
        if (parts < 4)
            for (var i = 0; i < parts; i++)
                Run(i);
        else
            Parallel.For(0, parts, Run);
    }

    public static void Opaque(byte[] px)
    {
        var p = MemoryMarshal.Cast<byte, uint>(px.AsSpan());
        for (var i = 0; i < p.Length; i++)
            p[i] |= 0xFF000000;
    }

    /// <summary>Makes a picture smaller: every new pixel is the exact average of the area it covers. The source is used up.</summary>
    public static byte[] Resize(byte[] s, int sw, int sh, int w, int h)
    {
        if (w >= sw && h >= sh)
            return s;
        static (int[] first, int[] count, int[] weights, int most) Weights(int from, int to, int one)
        {
            var k = (double)from / to;
            var most = (int)Math.Ceiling(k) + 1;
            int[] first = new int[to], count = new int[to], weights = new int[to * most];
            for (var i = 0; i < to; i++)
            {
                double a = i * k, b = Math.Min(from, a + k);
                int x0 = (int)a, x1 = Math.Min(from, (int)Math.Ceiling(b - 1e-9)), sum = 0;
                first[i] = x0;
                count[i] = x1 - x0;
                for (var x = x0; x < x1; x++)
                    sum += weights[i * most + x - x0] = (int)((Math.Min(b, x + 1) - Math.Max(a, x)) / k * one);
                weights[i * most + (x1 - x0) / 2] += one - sum;
            }
            return (first, count, weights, most);
        }
        var (xf, xc, xw, xm) = Weights(sw, w, 1 << 16);
        var (yf, yc, yw, ym) = Weights(sh, h, 1 << 12);
        var r = GC.AllocateUninitializedArray<byte>(w * h * 4);
        var bands = (long)sw * sh > 1_000_000 ? Math.Min(h, Environment.ProcessorCount) : 1;
        void Band(int band)
        {
            int from = (int)((long)h * band / bands), to = (int)((long)h * (band + 1) / bands);
            var line = new Vector128<int>[w];
            var sum = new Vector128<int>[w];
            fixed (byte* src = s, dst = r)
            fixed (int* xwp = xw)
                for (var y = from; y < to; y++)
                {
                    Array.Clear(sum);
                    for (var j = 0; j < yc[y]; j++)
                    {
                        var row = src + (long)(yf[y] + j) * sw * 4;
                        var vy = yw[y * ym + j];
                        for (var x = 0; x < w; x++)
                        {
                            var a = Vector128<int>.Zero;
                            var p = (uint*)row + xf[x];
                            var q = xwp + x * xm;
                            for (var c = xc[x]; c > 0; c--, p++, q++)
                                a += Wide(*p) * *q;
                            sum[x] += (a >>> 8) * vy >>> 8;
                        }
                    }
                    var o = (uint*)(dst + (long)y * w * 4);
                    for (var x = 0; x < w; x++)
                    {
                        var v = sum[x] + Vector128.Create(1 << 11) >>> 12;
                        o[x] = (uint)(Math.Min(255, v[0]) | Math.Min(255, v[1]) << 8 | Math.Min(255, v[2]) << 16 | Math.Min(255, v[3]) << 24);
                    }
                }
        }
        if (bands == 1)
            Band(0);
        else
            Parallel.For(0, bands, Band);
        Done(s);
        return r;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static Vector128<int> Wide(uint p) => Sse41.IsSupported ? Sse41.ConvertToVector128Int32(Vector128.CreateScalarUnsafe(p).AsByte())
        : Vector128.Create((int)(p & 255), (int)(p >> 8 & 255), (int)(p >> 16 & 255), (int)(p >> 24));

    /// <summary>Puts a picture upright by its EXIF orientation.</summary>
    public static DecodedImage Turn(DecodedImage i, int o)
    {
        if (o is < 2 or > 8)
            return i;
        var s = i.Pixels;
        int w = i.Width, h = i.Height;
        var side = o >= 5;
        int nw = side ? h : w, nh = side ? w : h;
        var r = New(s.Length);
        // Where the new pixel (x, y) comes from: start + x * dx + y * dy
        long start = o switch
        {
            2 => w - 1,
            3 => (long)w * h - 1,
            4 => (long)w * (h - 1),
            6 => (long)w * (h - 1),
            7 => (long)w * h - 1,
            8 => w - 1,
            _ => 0
        };
        long dx = o switch
        {
            2 or 3 => -1,
            4 => 1,
            5 or 8 => w,
            _ => -w
        }, dy = o switch
        {
            2 => w,
            3 or 4 => -w,
            5 or 6 => 1,
            _ => -1
        };
        const int Block = 32;
        Parallel.For(0, (nh + Block - 1) / Block, by =>
        {
            fixed (byte* sp = s, rp = r)
                for (var bx = 0; bx < nw; bx += Block)
                    for (int y = by * Block, ye = Math.Min(nh, y + Block); y < ye; y++)
                    {
                        var from = (uint*)sp + start + y * dy + bx * dx;
                        var to = (uint*)rp + (long)y * nw + bx;
                        for (var n = Math.Min(Block, nw - bx); n > 0; n--, from += dx)
                            *to++ = *from;
                    }
        });
        Done(s);
        return side ? new(r, nw, nh, i.FullHeight, i.FullWidth) : i with
        {
            Pixels = r
        };
    }
}

/// <summary>Colours of a camera, phone or editor (Display P3, Adobe RGB and the like) to sRGB.</summary>
public sealed unsafe class ColourProfile
{
    readonly float[][] _curve = [new float[256], new float[256], new float[256]];   // red, green, blue
    readonly float[] _m = new float[9];

    static readonly byte[] ToSrgb = Enumerable.Range(0, 4097).Select(i =>
    {
        var x = i / 4096.0;
        return (byte)Math.Round(255 * (x <= 0.0031308 ? 12.92 * x : 1.055 * Math.Pow(x, 1 / 2.4) - 0.055));
    }).ToArray();

    /// <summary>Null with ok: the colours are sRGB already. Null without ok: not a plain RGB profile.</summary>
    public static ColourProfile? Parse(byte[] b, out bool ok)
    {
        ok = false;
        try
        {
            int I(int at) => b[at] << 24 | b[at + 1] << 16 | b[at + 2] << 8 | b[at + 3];
            double S(int at) => I(at) / 65536.0;
            const int Rgb = 0x52474220, Xyz = 0x58595A20;
            if (b.Length < 132 || I(16) != Rgb || I(20) != Xyz)
                return null;
            var tags = new Dictionary<int, int>();
            for (int i = 0, n = Math.Min(I(128), 100); i < n; i++)
                tags[I(132 + i * 12)] = I(136 + i * 12);
            static int Tag(string s) => s[0] << 24 | s[1] << 16 | s[2] << 8 | s[3];
            if (tags.ContainsKey(Tag("A2B0")) || tags.ContainsKey(Tag("A2B1")))
                return null;
            var p = new ColourProfile();
            // XYZ of the profile (D50) to linear sRGB
            double[] inv = [3.1338561, -1.6168667, -0.4906146, -0.9787684, 1.9161415, 0.0334540, 0.0719453, -0.2289914, 1.4052427];
            for (var c = 0; c < 3; c++)
            {
                var x = tags[Tag("rXYZgXYZbXYZ".Substring(c * 4, 4))];
                for (var r = 0; r < 3; r++)
                    p._m[r * 3 + c] = (float)(inv[r * 3] * S(x + 8) + inv[r * 3 + 1] * S(x + 12) + inv[r * 3 + 2] * S(x + 16));
                var t = tags[Tag("rTRCgTRCbTRC".Substring(c * 4, 4))];
                for (var i = 0; i < 256; i++)
                    p._curve[c][i] = (float)Curve(b, t, i / 255.0, I, S);
            }
            ok = true;
            return p.IsSrgb() ? null : p;
        }
        catch { ok = false; return null; }
    }

    static double Curve(byte[] b, int t, double x, Func<int, int> I, Func<int, double> S)
    {
        if (I(t) == 0x63757276)   // curv
        {
            var n = I(t + 8);
            if (n == 0)
                return x;
            double At(int i) => (b[t + 12 + i * 2] << 8 | b[t + 13 + i * 2]);
            if (n == 1)
                return Math.Pow(x, At(0) / 256);
            var p = x * (n - 1);
            var i0 = Math.Min(n - 2, (int)p);
            return (At(i0) + (At(i0 + 1) - At(i0)) * (p - i0)) / 65535;
        }
        if (I(t) != 0x70617261)
            throw new InvalidDataException();   // para
        var kind = b[t + 8] << 8 | b[t + 9];
        double P(int i) => S(t + 12 + i * 4);
        double g = P(0), a = kind > 0 ? P(1) : 1, bb = kind > 0 ? P(2) : 0;
        return kind switch
        {
            0 => Math.Pow(x, g),
            1 => x >= -bb / a ? Math.Pow(a * x + bb, g) : 0,
            2 => x >= -bb / a ? Math.Pow(a * x + bb, g) + P(3) : P(3),
            3 => x >= P(4) ? Math.Pow(a * x + bb, g) : P(3) * x,
            4 => x >= P(4) ? Math.Pow(a * x + bb, g) + P(5) : P(3) * x + P(6),
            _ => throw new InvalidDataException()
        };
    }

    bool IsSrgb()
    {
        var t = new byte[9 * 9 * 9 * 4];
        for (var i = 0; i < 729; i++)
        {
            t[i * 4] = (byte)(i % 9 * 255 / 8);
            t[i * 4 + 1] = (byte)(i / 9 % 9 * 255 / 8);
            t[i * 4 + 2] = (byte)(i / 81 * 255 / 8);
        }
        var u = (byte[])t.Clone();
        Apply(u);
        for (var i = 0; i < t.Length; i++)
            if (Math.Abs(t[i] - u[i]) > 2)
                return false;
        return true;
    }

    public void Apply(byte[] px)
    {
        const int Part = 1 << 18;
        var parts = (px.Length + Part - 1) / Part;
        void Run(int part)
        {
            fixed (byte* p = px, enc = ToSrgb)
            fixed (float* cr = _curve[0], cg = _curve[1], cb = _curve[2])
            {
                Vector128<float> mr = Vector128.Create(_m[6], _m[3], _m[0], 0), mg = Vector128.Create(_m[7], _m[4], _m[1], 0), mb = Vector128.Create(_m[8], _m[5], _m[2], 0),
                    scale = Vector128.Create(4096f), half = Vector128.Create(0.5f);
                for (byte* q = p + (long)part * Part, end = p + Math.Min(px.Length, ((long)part + 1) * Part); q < end; q += 4)
                {
                    var v = (mr * cr[q[2]] + mg * cg[q[1]] + mb * cb[q[0]]) * scale + half;
                    var i = Vector128.ConvertToInt32(Vector128.Min(Vector128.Max(v, Vector128<float>.Zero), scale));
                    q[0] = enc[i[0]];
                    q[1] = enc[i[1]];
                    q[2] = enc[i[2]];
                }
            }
        }
        if (parts < 4)
            for (var i = 0; i < parts; i++)
                Run(i);
        else
            Parallel.For(0, parts, Run);
    }
}
