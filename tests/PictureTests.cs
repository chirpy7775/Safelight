using ImageMagick;
using Safelight.Core;
using Xunit;

namespace Safelight.Tests;

/// <summary>A folder of its own for every test class, deleted afterwards.</summary>
public abstract class Files : IDisposable
{
    protected readonly string Dir = Directory.CreateTempSubdirectory("safelight-").FullName;
    protected string At(string name) => Path.Combine(Dir, name);
    public virtual void Dispose() { try { Directory.Delete(Dir, true); } catch (IOException) { } GC.SuppressFinalize(this); }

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
        return (r > 160, g > 160, b > 160) switch { (true, true, true) => "white", (true, false, false) => "red", (false, true, false) => "green", (false, false, true) => "blue", _ => $"{r},{g},{b}" };
    }
    protected static string Corners(DecodedImage d) => string.Join(' ', Colour(d, .25, .25), Colour(d, .75, .25), Colour(d, .25, .75), Colour(d, .75, .75));
}

public class PictureTests : Files
{
    [Theory]
    [InlineData("a.jpg")] [InlineData("a.png")] [InlineData("a.bmp")] [InlineData("a.gif")] [InlineData("a.tif")] [InlineData("a.webp")]
    [InlineData("a.avif")] [InlineData("a.jxl")] [InlineData("a.psd")] [InlineData("a.jp2")] [InlineData("a.tga")]
    public void OpensFormat(string name)
    {
        using (var i = Quarters(400, 200)) i.Write(At(name));
        var d = ImageLoader.Load(At(name));
        Assert.Equal((400, 200), (d.Width, d.Height));
        Assert.Equal("red green blue white", Corners(d));
        var small = ImageLoader.Load(At(name), 100);
        Assert.Equal((100, 50, 400, 200), (small.Width, small.Height, small.FullWidth, small.FullHeight));
        Assert.Equal("red green blue white", Corners(small));
    }
}
