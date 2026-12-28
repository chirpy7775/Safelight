using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Safelight.Core;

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
        catch
        {
            ok = false;
            return null;
        }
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
