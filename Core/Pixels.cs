using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Safelight.Core;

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
