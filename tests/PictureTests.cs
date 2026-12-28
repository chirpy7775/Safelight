using System.Diagnostics;
using System.Numerics;
using ImageMagick;
using MetadataExtractor.Formats.Exif;
using Microsoft.Graphics.Canvas;
using Safelight.Core;
using Xunit;

namespace Safelight.Tests;

/// <summary>A folder of its own for every test class, deleted afterwards.</summary>
public abstract class Files : IDisposable
{
    protected readonly string Dir = Directory.CreateTempSubdirectory("safelight-").FullName;
    protected string At(string name) => Path.Combine(Dir, name);
    public virtual void Dispose()
    {
        try
        {
            Directory.Delete(Dir, true);
        }
        catch (IOException) { }
        GC.SuppressFinalize(this);
    }

    /// <summary>Four coloured quarters: red, green / blue, white. Any turn or swap of colours is visible.</summary>
    protected static MagickImage Quarters(uint w, uint h)
    {
        var i = new MagickImage(MagickColors.White, w, h);
        foreach (var (c, x, y) in new[] { (MagickColors.Red, 0u, 0u), (MagickColors.Lime, w / 2, 0u), (MagickColors.Blue, 0u, h / 2) })
        {
            using var q = new MagickImage(c, w / 2, h / 2);
            i.Composite(q, (int)x, (int)y, CompositeOperator.Over);
        }
        return i;
    }

    protected static string Colour(DecodedImage d, double x, double y)
    {
        var at = ((int)(d.Height * y) * d.Width + (int)(d.Width * x)) * 4;
        int b = d.Pixels[at], g = d.Pixels[at + 1], r = d.Pixels[at + 2];
        return (r > 160, g > 160, b > 160) switch
        {
            (true, true, true) => "white",
            (true, false, false) => "red",
            (false, true, false) => "green",
            (false, false, true) => "blue",
            _ => $"{r},{g},{b}"
        };
    }
    protected static string Corners(DecodedImage d) => string.Join(' ', Colour(d, .25, .25), Colour(d, .75, .25), Colour(d, .25, .75), Colour(d, .75, .75));
}

public class PictureTests : Files
{
    [Theory]
    [InlineData("a.jpg")]
    [InlineData("a.png")]
    [InlineData("a.bmp")]
    [InlineData("a.gif")]
    [InlineData("a.tif")]
    [InlineData("a.webp")]
    [InlineData("a.avif")]
    [InlineData("a.jxl")]
    [InlineData("a.psd")]
    [InlineData("a.jp2")]
    [InlineData("a.tga")]
    public void OpensFormat(string name)
    {
        using (var i = Quarters(400, 200))
            i.Write(At(name));
        var d = ImageLoader.Load(At(name));
        Assert.Equal((400, 200), (d.Width, d.Height));
        Assert.Equal("red green blue white", Corners(d));
        var small = ImageLoader.Load(At(name), 100);
        Assert.Equal((100, 50, 400, 200), (small.Width, small.Height, small.FullWidth, small.FullHeight));
        Assert.Equal("red green blue white", Corners(small));
    }

    [Fact]
    public void OpensFromMemoryTheSame()
    {
        RawPicture.Write(At("a.dng"), 640, 480);
        using (var i = Quarters(400, 200))
            foreach (var n in new[] { "a.jpg", "a.webp", "a.avif", "a.jxl", "a.psd", "a.jp2", "a.tga" })
                i.Write(At(n));
        foreach (var f in Directory.GetFiles(Dir))
        {
            DecodedImage a = ImageLoader.Load(f, 300), b = ImageLoader.Load("picture" + Path.GetExtension(f), 300, file: File.ReadAllBytes(f));
            Assert.Equal((a.Width, a.Height, a.FullWidth, a.FullHeight), (b.Width, b.Height, b.FullWidth, b.FullHeight));
            Assert.True(a.Pixels.AsSpan(0, a.Width * a.Height * 4).SequenceEqual(b.Pixels.AsSpan(0, a.Width * a.Height * 4)), f);
        }
    }

    /// <summary>The decoder does not know the newest cameras, but they all put finished JPEGs into the file.</summary>
    [Fact]
    public void OpensTheRawOfAnUnknownCamera()
    {
        byte[] Jpeg(uint w, uint h)
        {
            using var i = Quarters(w, h);
            return i.ToByteArray(MagickFormat.Jpeg);
        }
        byte[] junk = [.. Enumerable.Range(0, 5000).Select(i => (byte)(i * 7))];
        byte[] lossless = [0xFF, 0xD8, 0xFF, 0xC3, 0, 14, 14, 0x20, 0, 0x30, 0, 2, 0, 0x11, 0, 1, 0x11, 0];   // the raw data itself
        File.WriteAllBytes(At("a.arw"), [.. "II*\0"u8, .. junk, .. Jpeg(160, 120), .. junk, .. Jpeg(1200, 900), .. junk, .. Jpeg(2400, 1800), .. lossless, .. junk]);
        var d = ImageLoader.Load(At("a.arw"));
        Assert.Equal((2400, 1800, "red green blue white"), (d.Width, d.Height, Corners(d)));
        var small = ImageLoader.Load(At("a.arw"), 256);
        Assert.Equal((256, 192, 1200, "red green blue white"), (small.Width, small.Height, small.FullWidth, Corners(small)));
        File.WriteAllBytes(At("b.arw"), [.. "II*\0"u8, .. junk, .. lossless, .. junk]);
        Assert.ThrowsAny<Exception>(() => ImageLoader.Load(At("b.arw")));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void EveryOrientation(int orientation)
    {
        string want;
        using (var i = Quarters(400, 200))
        {
            i.Orientation = (Orientation)orientation;
            i.Write(At("a.tif"));
            i.AutoOrient();
            i.Write(At("upright.png"));
            want = Corners(ImageLoader.Load(At("upright.png")));
        }
        var d = ImageLoader.Load(At("a.tif"));
        Assert.Equal(orientation < 5 ? (400, 200) : (200, 400), (d.Width, d.Height));
        Assert.Equal(want, Corners(d));
    }

    [Fact]
    public void TurnsJpegWithoutLoss()
    {
        using (var i = Quarters(400, 200))
            i.Write(At("a.jpg"));
        var start = ImageLoader.Load(At("a.jpg")).Pixels.ToArray();
        Assert.Equal(Turned.Saved, JpegRotate.Rotate(At("a.jpg"), true));
        Assert.Equal("blue red white green", Corners(ImageLoader.Load(At("a.jpg"))));
        Assert.Equal(Turned.Saved, JpegRotate.Rotate(At("a.jpg"), false));
        Assert.Equal(Turned.Saved, JpegRotate.Rotate(At("a.jpg"), false));
        Assert.Equal("green white red blue", Corners(ImageLoader.Load(At("a.jpg"))));
        Assert.Equal(Turned.Saved, JpegRotate.Rotate(At("a.jpg"), true));
        Assert.True(start.AsSpan().SequenceEqual(ImageLoader.Load(At("a.jpg")).Pixels));
    }

    /// <summary>A JPEG with camera, date and a preview entry in its EXIF data, but without the orientation. The data has an odd length.</summary>
    byte[] WithExif(string name, bool le, int more = 0)
    {
        byte[] N(int v, int size)
        {
            var r = new byte[size];
            for (var i = 0; i < size; i++)
                r[le ? i : size - 1 - i] = (byte)(v >> 8 * i);
            return r;
        }
        byte[] Tag(int id, int type, int count, int value) => [.. N(id, 2), .. N(type, 2), .. N(count, 4), .. type == 3 ? (byte[])[.. N(value, 2), 0, 0] : N(value, 4)];
        // header 8, main list 8..50, details 50..68, list of the preview 68..86, texts from 86
        byte[] tiff = [.. le ? "II"u8 : "MM"u8, .. N(42, 2), .. N(8, 4),
            .. N(3, 2), .. Tag(0x10F, 2, 10, 86), .. Tag(0x131, 2, 10, 96), .. Tag(0x8769, 4, 1, 50), .. N(68, 4),
            .. N(1, 2), .. Tag(0x9003, 2, 20, 106), .. N(0, 4),
            .. N(1, 2), .. Tag(0x103, 3, 1, 6), .. N(0, 4),
            .. "Testmaker\0"u8, .. "Programme\0"u8, .. "2020:05:14 12:34:56\0"u8, 7, .. new byte[more]];
        byte[] plain;
        using (var i = Quarters(400, 200))
        {
            i.Strip();
            plain = i.ToByteArray(MagickFormat.Jpeg);
        }
        var size = tiff.Length + 8;
        byte[] b = [0xFF, 0xD8, 0xFF, 0xE1, (byte)(size >> 8), (byte)size, .. "Exif\0\0"u8, .. tiff, .. plain[2..]];
        File.WriteAllBytes(At(name), b);
        return plain[2..];
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TurnsJpegWithExifButNoOrientation(bool le)
    {
        var picture = WithExif("a.jpg", le);
        File.SetLastWriteTimeUtc(At("a.jpg"), new DateTime(2021, 2, 3, 4, 5, 6, DateTimeKind.Utc));
        var start = ImageLoader.Load(At("a.jpg")).Pixels.ToArray();
        string[] want = ["blue red white green", "white blue green red", "green white red blue", "red green blue white"];
        long size = 0;
        foreach (var corners in want)
        {
            Assert.Equal(Turned.Saved, JpegRotate.Rotate(At("a.jpg"), true));
            Assert.Equal(corners, Corners(ImageLoader.Load(At("a.jpg"))));
            var b = File.ReadAllBytes(At("a.jpg"));
            Assert.True(b.AsSpan().EndsWith(picture), "the picture itself has changed");
            if (size == 0)
                size = b.Length;
            else
                Assert.Equal(size, b.Length);      // only the first turn adds the tag
            var dirs = MetaReader.Read(At("a.jpg"));
            Assert.Equal("Testmaker", dirs.OfType<ExifIfd0Directory>().Single().GetDescription(ExifDirectoryBase.TagMake));
            Assert.Equal("Programme", dirs.OfType<ExifIfd0Directory>().Single().GetDescription(ExifDirectoryBase.TagSoftware));
            Assert.Equal("2020:05:14 12:34:56", dirs.OfType<ExifSubIfdDirectory>().Single().GetDescription(ExifDirectoryBase.TagDateTimeOriginal));
            Assert.Single(dirs.OfType<ExifThumbnailDirectory>());
            Assert.DoesNotContain(dirs, d => d.HasError);
        }
        Assert.True(start.AsSpan().SequenceEqual(ImageLoader.Load(At("a.jpg")).Pixels));
        Assert.Equal(new DateTime(2021, 2, 3, 4, 5, 6, DateTimeKind.Utc), File.GetLastWriteTimeUtc(At("a.jpg")), TimeSpan.FromMilliseconds(100));
        Assert.Single(Directory.GetFiles(Dir));
    }

    [Fact]
    public void SaysWhyATurnIsNotSaved()
    {
        void Not(Turned why, string name)
        {
            var before = File.ReadAllBytes(At(name));
            Assert.Equal(why, JpegRotate.Rotate(At(name), true));
            Assert.Equal(before, File.ReadAllBytes(At(name)));
            Assert.Empty(Directory.GetFiles(Dir, "*.safelight-tmp"));
        }
        using (var i = Quarters(40, 20))
        {
            i.Write(At("a.png"));
            i.Write(At("locked.jpg"));
        }
        Not(Turned.Format, "a.png");
        File.Copy(At("a.png"), At("in truth a png.jpg"));
        Not(Turned.Format, "in truth a png.jpg");

        WithExif("protected.jpg", true);
        File.SetAttributes(At("protected.jpg"), FileAttributes.ReadOnly);
        try
        {
            Not(Turned.ReadOnly, "protected.jpg");
        }
        finally { File.SetAttributes(At("protected.jpg"), FileAttributes.Normal); }

        WithExif("full.jpg", true, 65535 - 8 - 127);
        Not(Turned.NoPlace, "full.jpg");
        var b = File.ReadAllBytes(At("protected.jpg"));
        b[12 + 4] = 200;            // the list of tags is said to be outside of the data
        File.WriteAllBytes(At("damaged.jpg"), b);
        Not(Turned.NoPlace, "damaged.jpg");
        File.WriteAllBytes(At("pages.jpg"), [0xFF, 0xD8, 0xFF, 0xE2, 0, 10, .. "MPF\0"u8, 0, 0, 0, 0, .. File.ReadAllBytes(At("protected.jpg"))[2..]]);
        Not(Turned.NoPlace, "pages.jpg");

        using (new FileStream(At("locked.jpg"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(Turned.Failed, JpegRotate.Rotate(At("locked.jpg"), true));
        Assert.Equal(Turned.Failed, JpegRotate.Rotate(At("missing.jpg"), true));
        Assert.Equal(Turned.Saved, JpegRotate.Rotate(At("locked.jpg"), true));      // free again
    }

    static MagickImage Plain(int r, int g, int b) => new(MagickColor.FromRgb((byte)r, (byte)g, (byte)b), 64, 64);
    static void Near(int r, int g, int b, byte[] px, int by = 3)
    {
        var at = (32 * 64 + 32) * 4;
        Assert.True(Math.Abs(px[at + 2] - r) <= by && Math.Abs(px[at + 1] - g) <= by && Math.Abs(px[at] - b) <= by, $"{px[at + 2]},{px[at + 1]},{px[at]} instead of {r},{g},{b}");
    }

    [Theory]
    [InlineData("a.png")]
    [InlineData("a.jpg")]
    [InlineData("a.webp")]
    public void ConvertsTheColoursOfAPicture(string name)
    {
        using var i = Plain(200, 100, 50);
        i.SetProfile(ColorProfiles.SRGB);
        i.TransformColorSpace(ColorProfiles.AdobeRGB1998);
        i.Quality = 100;
        i.Write(At(name));
        Near(200, 100, 50, ImageLoader.Load(At(name)).Pixels, 5);
    }

    [Fact]
    public void ConvertsToTheColoursOfTheMonitor()
    {
        Assert.Null(MonitorColours.Make(null));
        Assert.Null(MonitorColours.Make(ColorProfiles.SRGB.ToByteArray()));
        var wide = MonitorColours.Make(ColorProfiles.AdobeRGB1998.ToByteArray());
        Assert.NotNull(wide);
        using var i = Plain(255, 0, 0);
        i.Write(At("red.png"));
        using var device = new CanvasDevice(true);
        using var picture = ImageLoader.Upload(ImageLoader.Load(At("red.png")), device);
        foreach (var (profile, red) in new[] { (null, 255), (wide, 219) })
        {
            using var screen = new CanvasRenderTarget(device, 64, 64, 96);
            using (var s = screen.CreateDrawingSession())
            {
                s.Clear(Microsoft.UI.Colors.Transparent);
                // Twice as large as the window: what is outside of it must not matter
                MonitorColours.Draw(s, picture, Matrix3x2.CreateScale(2) * Matrix3x2.CreateTranslation(32, 32), new(0, 0, 64, 64), CanvasImageInterpolation.HighQualityCubic, profile);
            }
            Near(red, 0, 0, screen.GetPixelBytes());
        }
    }

    void Animation(string name, int frames)
    {
        using var c = new MagickImageCollection();
        for (var i = 0; i < frames; i++)
            c.Add(new MagickImage(i % 2 == 0 ? MagickColors.Red : MagickColors.Blue, 64, 64) { AnimationDelay = (uint)(5 + i), AnimationTicksPerSecond = 100 });
        c.Write(At(name));
    }

    [Theory]
    [InlineData("a.webp")]
    [InlineData("a.gif")]
    [InlineData("a.jxl")]
    public void PlaysAnimations(string name)
    {
        Animation(name, 3);
        using var a = Animator.TryOpen(At(name));
        Assert.NotNull(a);
        for (var round = 0; round < 2; round++)
            for (var i = 0; i < 3; i++)
            {
                var (px, delay) = a.Next();
                if (i % 2 == 0)
                    Near(255, 0, 0, px, 8);
                else
                    Near(0, 0, 255, px, 8);
                Assert.Equal(50 + i * 10, delay.TotalMilliseconds, 1.0);
            }
        Near(255, 0, 0, ImageLoader.Load(At(name)).Pixels, 8);   // and the first frame alone
    }

    [Fact]
    public void LongAnimationTakesLittleMemory()
    {
        using (var c = new MagickImageCollection())
        {
            for (var i = 0; i < 40; i++)
                c.Add(new MagickImage(i % 2 == 0 ? MagickColors.Red : MagickColors.Blue, 1600, 1200) { AnimationDelay = 4, AnimationTicksPerSecond = 100 });
            c.Write(At("long.webp"));
        }
        long Used()
        {
            using var p = Process.GetCurrentProcess();
            return p.PrivateMemorySize64;
        }
        var before = Used();
        using var a = Animator.TryOpen(At("long.webp"));
        for (var i = 0; i < 45; i++)
            a!.Next();
        Assert.InRange(Used() - before, long.MinValue, 100 << 20);   // whole it would be 300 MB
    }
}
