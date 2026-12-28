using System.Runtime.InteropServices.WindowsRuntime;
using ImageMagick;
using ImageMagick.Formats;
using Microsoft.Graphics.Canvas;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Safelight.Core;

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
