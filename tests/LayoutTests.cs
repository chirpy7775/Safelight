using Safelight.Core;
using Safelight.Views;
using Xunit;

/// <summary>Where the tiles of the grid are.</summary>
public class LayoutTests
{
    static MediaLayout Make(int files, double width, double tile, bool lines = false, bool mosaic = false, int perDay = 0)
    {
        var items = new List<object>();
        for (var i = 0; i < files; i++)
        {
            if (perDay > 0 && i % perDay == 0)
                items.Add(new DateHeader(new DateTime(2024, 1, 1).AddDays(i / perDay), false));
            items.Add(new MediaItem { Path = $@"C:\{i}.jpg", Width = i % 3 == 0 ? 300 : 200, Height = 200 });
        }
        var l = new MediaLayout();
        l.Set(items, tile, (0, 0), mosaic, lines);
        l.Width = width;
        return l;
    }

    [Fact]
    public void RangeCoversWhatIsSeen()
    {
        foreach (var l in new[] { Make(1000, 1000, 100), Make(1000, 1000, 100, perDay: 7), Make(1000, 1000, 100, lines: true), Make(1000, 1000, 100, mosaic: true) })
            for (double top = 0; top < l.Height; top += 333)
            {
                var (first, last) = l.Range(top, top + 700);
                Assert.True(first <= last);
                if (first > 0)
                    Assert.True(l.RectOf(first - 1).Bottom <= top + 0.01);
                Assert.True(l.RectOf(first).Bottom + MediaLayout.Gap >= top);
                Assert.True(l.RectOf(last).Y <= top + 700);
                if (l.RectOf(last + 1) is { Height: > 0 } next)
                    Assert.True(next.Y > top + 700);
            }
    }

    [Fact]
    public void TilesDoNotOverlapAndFitTheWidth()
    {
        foreach (var l in new[] { Make(200, 997, 120), Make(200, 997, 120, mosaic: true), Make(200, 997, 120, perDay: 11) })
            for (var i = 0; l.RectOf(i) is { Height: > 0 } r; i++)
            {
                Assert.InRange(r.X, 0, 997);
                Assert.InRange(r.Right, 0, 997.01);
                if (l.RectOf(i + 1) is { Height: > 0 } n)
                    Assert.True(n.X >= r.Right || n.Y >= r.Bottom);
            }
    }

    [Fact]
    public void NothingIsThereWithoutFilesOrWidth()
    {
        Assert.Equal((0, -1), Make(0, 1000, 100).Range(0, 500));
        var l = Make(50, 0, 100);
        Assert.Equal((0, -1), l.Range(0, 500));
        Assert.Equal(0, l.Height);
        Assert.Equal(0, l.OffsetOf(20));
        Assert.Equal(-1, l.Move(3, 0, 1));
    }

    [Fact]
    public void ArrowsSkipTheDates()
    {
        var l = Make(30, 1000, 100, perDay: 5);   // 9 in a row, so every day has one row: 0 is a date, 1 to 5 are files
        Assert.Equal(1, l.Move(-1, 0, 1));
        Assert.Equal(7, l.Move(5, 1, 0));
        Assert.Equal(5, l.Move(7, -1, 0));
        Assert.Equal(9, l.Move(3, 0, 1));
    }

    /// <summary>In a row with a folder there is more room for the names, also below the files next to it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FoldersHaveMoreRoomForTheirNames(bool mosaic)
    {
        var items = Enumerable.Range(0, 40).Select(i => (object)new MediaItem { Path = $@"C:\{i}", Kind = i < 7 ? MediaKind.Folder : MediaKind.Image, Width = 100, Height = 100 }).ToList();
        var l = new MediaLayout();
        l.Set(items, 100, (28, 52), mosaic, false);
        l.Width = 516;   // five in a row
        Assert.Equal([52, 52, 28], new[] { 0, 9, 10 }.Select(l.CaptionOf));
        Assert.Equal(l.RectOf(4).Bottom + MediaLayout.Gap, l.RectOf(5).Y);
        Assert.All(new[] { 0, 9, 10, 39 }, i => Assert.Equal(l.RectOf(i).Width, l.RectOf(i).Height - l.CaptionOf(i), 1));
    }
}
