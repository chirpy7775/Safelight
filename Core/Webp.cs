using System.Runtime.InteropServices;

namespace Safelight.Core;

/// <summary>Still WebP pictures with libwebp from safelight-thumbs.dll, several times faster than ImageMagick.</summary>
public static unsafe partial class Webp
{
    [LibraryImport("safelight-thumbs")] private static partial int SafelightWebpSize(byte* data, nuint size, int* w, int* h, int* alpha);
    [LibraryImport("safelight-thumbs")] private static partial int SafelightWebp(byte* data, nuint size, byte* to, int w, int h);

    [LibraryImport("safelight-thumbs")] private static partial nint SafelightAnimOpen(byte* data, nuint size, int* w, int* h, int* frames);
    [LibraryImport("safelight-thumbs")] private static partial int SafelightAnimNext(nint d, byte* to, nuint size, int* until);
    [LibraryImport("safelight-thumbs")] private static partial void SafelightAnimClose(nint d);

    /// <summary>Frames are decoded when their time comes, so an animation of any length starts at once and takes the memory of two frames.</summary>
    public sealed class Animation : Animator
    {
        readonly byte* _file;
        readonly nint _d;
        readonly byte[] _px;
        readonly ColourProfile? _colours;
        int _from;

        public int Count { get; }

        public Animation(string path) : this(File.ReadAllBytes(path)) { }

        public Animation(ReadOnlySpan<byte> file)
        {
            var size = file.Length;
            _file = (byte*)NativeMemory.Alloc((nuint)size);
            try
            {
                file.CopyTo(new(_file, size));
                int w, h, n;
                _d = SafelightAnimOpen(_file, (nuint)size, &w, &h, &n);
                if (_d == 0)
                    throw new InvalidDataException("webp");
                (Width, Height, Count) = (w, h, n);
                _px = new byte[checked(w * h * 4)];
                _colours = Colours(new ReadOnlySpan<byte>(_file, size));
            }
            catch
            {
                Free();
                throw;
            }
        }

        public override (byte[], TimeSpan) Next()
        {
            int until;
            fixed (byte* p = _px)
                if (SafelightAnimNext(_d, p, (nuint)_px.Length, &until) == 0)
                {
                    _from = 0;
                    if (SafelightAnimNext(_d, p, (nuint)_px.Length, &until) == 0)
                        throw new InvalidDataException("webp");
                }
            var ms = until - _from;
            _from = until;
            _colours?.Apply(_px);
            ImageLoader.Premultiply(_px);
            return (_px, TimeSpan.FromMilliseconds(ms < 11 ? 100 : ms));
        }

        void Free()
        {
            if (_d != 0)
                SafelightAnimClose(_d);
            NativeMemory.Free(_file);
        }
        public override void Dispose() => Free();

        static ColourProfile? Colours(ReadOnlySpan<byte> file)
        {
            for (long at = 12; at + 8 <= file.Length;)
            {
                long size = BitConverter.ToUInt32(file[((int)at + 4)..]);
                if (at + 8 + size > file.Length)
                    break;
                if (file.Slice((int)at, 4).SequenceEqual("ICCP"u8))
                    return ColourProfile.Parse(file.Slice((int)at + 8, (int)size).ToArray(), out _);
                at += 8 + size + (size & 1);
            }
            return null;
        }
    }

    /// <summary>Of an animation, its first frame.</summary>
    public static DecodedImage? Load(ReadOnlySpan<byte> file, Func<int, int, double> fit, CancellationToken ct)
    {
        ColourProfile? colours = null;
        var turn = 1;
        if (file.Length < 30 || !file.Slice(8, 4).SequenceEqual("WEBP"u8))
            return null;
        if (file.Slice(12, 4).SequenceEqual("VP8X"u8))
        {
            if ((file[20] & 2) != 0)
            {
                using var a = new Animation(file);
                var k = fit(a.Width, a.Height);
                int tw = Math.Max(1, (int)Math.Round(a.Width * k)), th = Math.Max(1, (int)Math.Round(a.Height * k));
                return new(Pixels.Resize(a.Next().Item1, a.Width, a.Height, tw, th), tw, th, a.Width, a.Height);
            }
            for (long at = 12; at + 8 <= file.Length;)
            {
                var name = file.Slice((int)at, 4);
                long size = BitConverter.ToUInt32(file[((int)at + 4)..]);
                if (at + 8 + size > file.Length)
                    break;
                var part = file.Slice((int)at + 8, (int)size);
                if (name.SequenceEqual("EXIF"u8))
                    turn = Orientation(part);
                else if (name.SequenceEqual("ICCP"u8))
                {
                    colours = ColourProfile.Parse(part.ToArray(), out var ok);
                    if (!ok)
                        return null;
                }
                at += 8 + size + (size & 1);
            }
        }
        fixed (byte* data = file)
        {
            int w, h, alpha;
            if (SafelightWebpSize(data, (nuint)file.Length, &w, &h, &alpha) == 0)
                return null;
            var k = fit(w, h);
            int tw = Math.Max(1, (int)Math.Round(w * k)), th = Math.Max(1, (int)Math.Round(h * k));
            var px = Pixels.New(tw * th * 4);
            fixed (byte* to = px)
                if (SafelightWebp(data, (nuint)file.Length, to, tw, th) == 0)
                    return null;
            ct.ThrowIfCancellationRequested();
            colours?.Apply(px);
            if (alpha != 0)
                ImageLoader.Premultiply(px);
            return Pixels.Turn(new(px, tw, th, w, h), turn);
        }
    }

    static int Orientation(ReadOnlySpan<byte> e)
    {
        if (e.StartsWith("Exif\0\0"u8))
            e = e[6..];
        if (e.Length < 14)
            return 1;
        var little = e[0] == 'I';
        int Short(ReadOnlySpan<byte> s, int at) => little ? s[at] | s[at + 1] << 8 : s[at] << 8 | s[at + 1];
        long ifd = little ? BitConverter.ToUInt32(e[4..]) : System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(e[4..]);
        if (ifd + 2 > e.Length)
            return 1;
        for (int i = 0, n = Short(e, (int)ifd); i < n && ifd + 2 + (i + 1) * 12 <= e.Length; i++)
            if (Short(e, (int)ifd + 2 + i * 12) == 274)
                return Short(e, (int)ifd + 2 + i * 12 + 8);
        return 1;
    }
}
