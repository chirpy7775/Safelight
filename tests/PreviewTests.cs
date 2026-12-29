using System.Diagnostics;
using System.Runtime.InteropServices;
using ImageMagick;
using Safelight.Core;
using Xunit;
using IStream = System.Runtime.InteropServices.ComTypes.IStream;

namespace Safelight.Tests;

/// <summary>The previews for Explorer, the way Explorer asks for them, from the DLL of the built app. Without the registry.</summary>
public class PreviewTests(ITestOutputHelper output) : Files
{
    [ComImport, Guid("00000001-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IClassFactory
    {
        [return: MarshalAs(UnmanagedType.IUnknown)] object CreateInstance([MarshalAs(UnmanagedType.IUnknown)] object? outer, in Guid id); void LockServer(bool on);
    }
    [ComImport, Guid("b824b49d-22ac-4161-ac8a-9916e8fa3f7f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IInitializeWithStream
    {
        void Initialize(IStream s, uint mode);
    }
    [ComImport, Guid("e357fccd-a995-4576-b01f-234630154e96"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IThumbnailProvider
    {
        [PreserveSig] int GetThumbnail(uint side, out nint bitmap, out int alpha);
    }

    delegate int GetClassObject(in Guid cls, in Guid id, [MarshalAs(UnmanagedType.IUnknown)] out object o);
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, PreserveSig = false)] static extern IStream SHCreateStreamOnFileEx(string file, uint mode, uint attributes, bool create, IStream? template);
    [StructLayout(LayoutKind.Sequential)]
    struct Bitmap
    {
        public int Type, Width, Height, Stride; public ushort Planes, Bits; public nint Data;
    }
    [DllImport("gdi32.dll")] static extern int GetObjectW(nint h, int size, out Bitmap b);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint h);

    static readonly string? App = Built();
    static string? Built()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "Safelight.csproj")))
            d = d.Parent;
        return d != null && Path.Combine(d.FullName, @"dist\Safelight") is var a && File.Exists(Path.Combine(a, "safelight-thumbs.dll")) ? a : null;
    }

    static readonly Lazy<IClassFactory> Factory = new(() =>
    {
        var get = Marshal.GetDelegateForFunctionPointer<GetClassObject>(NativeLibrary.GetExport(NativeLibrary.Load(Path.Combine(App!, "safelight-thumbs.dll")), "DllGetClassObject"));
        Marshal.ThrowExceptionForHR(get(new Guid("6B0F2C1E-93D4-4C57-A81D-5E27C4903BF6"), typeof(IClassFactory).GUID, out var o));
        return (IClassFactory)o;
    });

    static DecodedImage? Preview(string path, uint side)
    {
        var p = Factory.Value.CreateInstance(null, new Guid("00000000-0000-0000-C000-000000000046"));
        var s = SHCreateStreamOnFileEx(path, 0x20, 0, false, null);
        try
        {
            ((IInitializeWithStream)p).Initialize(s, 0);
            if (((IThumbnailProvider)p).GetThumbnail(side, out var h, out _) < 0)
                return null;
            GetObjectW(h, Marshal.SizeOf<Bitmap>(), out var b);
            var px = new byte[b.Width * b.Height * 4];
            Marshal.Copy(b.Data, px, 0, px.Length);
            DeleteObject(h);
            return new(px, b.Width, b.Height, b.Width, b.Height);
        }
        finally
        {
            Marshal.ReleaseComObject(p);
            Marshal.ReleaseComObject(s);
        }
    }

    /// <summary>In a thread of its own. Many that wait in the threads of the pool would hold up the tests that run at the same time.</summary>
    static Task<T> Apart<T>(Func<T> work) => Task.Factory.StartNew(work, default, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    static Process[] Helpers() => Process.GetProcessesByName("Safelight").Where(p =>
    {
        try
        {
            return p.MainModule!.FileName.StartsWith(App!, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }).ToArray();

    [Fact]
    public async Task OneHelperForManyFilesAndNothingOnTheDisk()
    {
        Assert.SkipWhen(App == null, "The app is not built");
        string[] names = ["a.psd", "b.jp2", "c.tga", "d.jxl", "e.avif", "f.qoi", "g.webp"];
        foreach (var n in names)
        {
            using var i = Quarters(900, 600);
            i.Write(At(n));
        }
        RawPicture.Write(At("h.dng"), 640, 480);
        File.WriteAllBytes(At("broken.psd"), [.. "8BPS"u8, .. new byte[500]]);
        var ids = new HashSet<int>();
        foreach (var n in names)
        {
            var clock = Stopwatch.StartNew();
            var d = Preview(At(n), 256);
            output.WriteLine($"{n} {clock.ElapsedMilliseconds} ms");
            Assert.True(d != null, n);
            Assert.Equal((256, 171), (d.Width, d.Height));
            Assert.Equal("red green blue white", Corners(d));
            foreach (var p in Helpers())
                ids.Add(p.Id);
        }
        Assert.Single(ids);
        Assert.Null(Preview(At("broken.psd"), 256));
        Assert.NotNull(Preview(At("h.dng"), 256));
        Assert.Equal(ids.Single(), Assert.Single(Helpers()).Id);   // it survives a damaged file

        // From several threads at once
        var all = await Task.WhenAll(Enumerable.Range(0, 24).Select(i => Apart(() => Preview(At(names[i % 3]), 96))));
        Assert.All(all, d => Assert.Equal("red green blue white", Corners(d!)));
        Assert.InRange(Helpers().Length, 1, 4);

        var temp = Path.Combine(App!, @"Data\temp");
        Assert.Empty(Directory.Exists(temp) ? Directory.GetFiles(temp) : []);
        await AllGone();   // and they leave by themselves
        Assert.NotNull(Preview(At("a.psd"), 96));
    }

    static async Task AllGone()
    {
        for (var i = 0; i < 100 && Helpers().Length > 0; i++)
            await Task.Delay(100);
        Assert.Empty(Helpers());
    }

    /// <summary>The second process of the window. It comes back when a file has ended it, and nothing that was asked for is lost.</summary>
    [Fact]
    public async Task TheHelper()
    {
        Assert.SkipWhen(App == null, "The app is not built");
        using (var i = Quarters(900, 600))
            i.Write(At("a.jpg"));
        File.WriteAllBytes(At("broken.jpg"), new byte[5000]);
        MediaItem Of(string file) => new() { Path = file, Kind = Formats.IsVideo(file) ? MediaKind.Video : MediaKind.Image };
        await AllGone();   // those for Explorer, from the other tests
        Helper.Exe = Path.Combine(App!, "Safelight.exe");
        try
        {
            var t = Helper.Make(Of(At("a.jpg")), 288);
            Assert.Equal((900, 600), (t!.Width, t.Height));
            using (var small = new MagickImage(t.Data))
                Assert.Equal((432u, 288u), (small.Width, small.Height));
            Assert.Null(Helper.Make(Of(At("broken.jpg")), 288));
            Assert.Throws<FileNotFoundException>(() => Helper.Make(Of(At("nothing.jpg")), 288));
            Assert.InRange(Helper.Make(Of(Path.Combine(AppContext.BaseDirectory, @"samples\clip.mp4")), 288)!.Duration, 0.1, 100);
            var m = Of(At("a.jpg"));
            await Helper.Fill(m);
            Assert.Equal((true, 900, 600), (m.Read, m.Width, m.Height));
            // Windows allows half a character in a name
            File.Copy(At("a.jpg"), At("half \ud83d.jpg"));
            m = Of(At("half \ud83d.jpg"));
            await Helper.Fill(m);
            Assert.Equal((true, 900, 600), (m.Read, m.Width, m.Height));
            m = Of(At("nothing.jpg"));
            await Helper.Fill(m);
            Assert.False(m.Read);

            var id = Assert.Single(Helpers()).Id;
            var many = Enumerable.Range(0, 200).Select(_ => Apart(() => Helper.Make(Of(At("a.jpg")), 288))).ToList();
            await Task.WhenAny(many);   // in the middle of the work
            using (var first = Process.GetProcessById(id))
            {
                first.Kill();
                first.WaitForExit(5000);
            }
            Assert.All(await Task.WhenAll(many), x => Assert.Equal((900, 600), (x!.Width, x.Height)));
            Assert.NotNull(Helper.Make(Of(At("a.jpg")), 288));   // all of them may have been done before the end
            Assert.NotEqual(id, Assert.Single(Helpers()).Id);
        }
        finally
        {
            Helper.Exe = null;
            foreach (var p in Helpers())
            {
                p.Kill();
                p.WaitForExit(5000);
            }
        }
    }

    [Fact]
    public void AnimatedWebp()
    {
        Assert.SkipWhen(App == null, "The app is not built");
        var d = Preview(Path.Combine(AppContext.BaseDirectory, @"samples\anim.webp"), 256);
        Assert.NotNull(d);
        Assert.Equal((256, 160, "red"), (d.Width, d.Height, Colour(d, .5, .5)));
    }

    [Fact]
    public void Video()
    {
        Assert.SkipWhen(App == null, "The app is not built");
        var d = Preview(Path.Combine(AppContext.BaseDirectory, @"samples\clip.mp4"), 128);
        Assert.NotNull(d);
        Assert.Equal(128, Math.Max(d.Width, d.Height));
    }
}

/// <summary>The smallest picture that is still a camera one: an even grey under a colour mosaic.</summary>
static class RawPicture
{
    public static void Write(string path, int w, int h)
    {
        var tags = new List<(ushort tag, ushort type, uint count, byte[] data)>();
        void Add(ushort tag, ushort type, uint count, params byte[] data) => tags.Add((tag, type, count, data));
        static byte[] L(params int[] v) => [.. v.SelectMany(BitConverter.GetBytes)];
        static byte[] S(params int[] v) => [.. v.SelectMany(x => BitConverter.GetBytes((ushort)x))];
        var make = "Test\0"u8.ToArray();
        Add(254, 4, 1, L(0));
        Add(256, 4, 1, L(w));
        Add(257, 4, 1, L(h));
        Add(258, 3, 1, S(16));
        Add(259, 3, 1, S(1));
        Add(262, 3, 1, S(32803));
        Add(271, 2, 5, make);
        Add(272, 2, 5, make);
        Add(273, 4, 1, L(0));
        Add(274, 3, 1, S(1));
        Add(277, 3, 1, S(1));
        Add(278, 4, 1, L(h));
        Add(279, 4, 1, L(w * h * 2));
        Add(33421, 3, 2, S(2, 2));
        Add(33422, 1, 4, 0, 1, 1, 2);
        Add(50706, 1, 4, 1, 4, 0, 0);
        Add(50708, 2, 5, make);
        Add(50717, 4, 1, L(65535));
        Add(50721, 10, 9, L(1, 1, 0, 1, 0, 1, 0, 1, 1, 1, 0, 1, 0, 1, 0, 1, 1, 1));
        Add(50728, 5, 3, L(1, 1, 1, 1, 1, 1));
        Add(50778, 3, 1, S(21));
        int at = 8 + 2 + tags.Count * 12 + 4, pixels = at + tags.Sum(t => t.data.Length > 4 ? t.data.Length + 1 & ~1 : 0);
        var extra = new List<byte>();
        using var f = new BinaryWriter(File.Create(path));
        f.Write("II*\0"u8);
        f.Write(8);
        f.Write((ushort)tags.Count);
        foreach (var (tag, type, count, data) in tags)
        {
            f.Write(tag);
            f.Write(type);
            f.Write(count);
            if (tag == 273)
                f.Write(pixels);
            else if (data.Length <= 4)
                f.Write([.. data, .. new byte[4 - data.Length]]);
            else
            {
                f.Write(at + extra.Count);
                extra.AddRange(data);
                if ((data.Length & 1) != 0)
                    extra.Add(0);
            }
        }
        f.Write(0);
        f.Write(extra.ToArray());
        for (var i = 0; i < w * h; i++)
            f.Write((ushort)20000);
    }
}
