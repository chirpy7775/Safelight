using Safelight.Core;
using Xunit;

namespace Safelight.Tests;

public class RenameTests : Files
{
    static readonly DateTime Shot = new(2025, 9, 20, 19, 38, 0), Written = new(2025, 10, 1, 8, 5, 9);

    MediaItem Item(string name, DateTime? taken = null) => new() { Path = At(name), Taken = taken, Modified = Written, Read = true, Size = 3 };
    static string[] Names(IEnumerable<NewName> plan) => [.. plan.Select(x => Path.GetFileName(x.To))];
    string[] Plan(string template, IEnumerable<MediaItem> files, long start = 1, NewExtension ext = NewExtension.Same)
    {
        var all = files.ToList();
        return Names(BatchRename.Plan(all, template, start, ext, BatchRename.Names(all)));
    }

    void Put(params string[] names) { foreach (var n in names) { Directory.CreateDirectory(Path.GetDirectoryName(At(n))!); File.WriteAllText(At(n), n); } }
    /// <summary>What is in the folder, with the text of every file: its first name.</summary>
    string[] There => [.. Directory.GetFiles(Dir).Select(p => $"{Path.GetFileName(p)}={File.ReadAllText(p)}").Order(StringComparer.Ordinal)];
    (string, string) To(string from, string to) => (At(from), At(to));

    [Theory]
    [InlineData("$Y$M$D_$H$N$S", "20250920_193800.JPG")]
    [InlineData("$y-$m-$d $h.$n.$s", "2025-09-20 19.38.00.JPG")]
    [InlineData("*_###", "DSC_001_007.JPG")]
    [InlineData("Image#####", "Image00007.JPG")]
    [InlineData("#", "7.JPG")]
    [InlineData("$X 100% $", "$X 100% $.JPG")]
    public void Template(string template, string name) => Assert.Equal([name], Plan(template, [Item("DSC_001.JPG", Shot)], 7));

    [Fact]
    public void FolderAndExtension()
    {
        var m = Item(@"Trip\DSC.JPG", Shot);
        Assert.Equal(["Trip 1.jpg"], Plan("$P #", [m], 1, NewExtension.Lower));
        Assert.Equal(["DSC.JPG"], Plan("*", [m], 1, NewExtension.Upper));
        Assert.Equal(["10.JPG", "11.JPG"], Plan("#", [m, Item("b.JPG")], 10));   // one digit is the least, not the most
    }

    [Theory]
    [InlineData("$Y$M$D", true)]
    [InlineData("*", true)]
    [InlineData("a:b", false)]
    [InlineData("a?", false)]
    [InlineData(@"a\b", false)]
    [InlineData("a/b", false)]
    public void CharactersThatAreNotAllowed(string template, bool ok) => Assert.Equal(ok, BatchRename.Allowed(template));

    [Fact]
    public void WhereTheDateComesFrom()
    {
        Assert.Equal((Shot, DateFrom.Picture), BatchRename.DateOf(Item("a.jpg", Shot)));
        Assert.Equal((Written, DateFrom.File), BatchRename.DateOf(Item("a.jpg")));
        // Only the day is in the name. The time is taken from the file when it was written on the same day
        Assert.Equal((Shot.Date, DateFrom.Name), BatchRename.DateOf(Item("IMG-20250920-WA0001.jpg", Shot.Date)));
        Assert.Equal((Written, DateFrom.Name), BatchRename.DateOf(Item("IMG-20251001-WA0001.jpg", Written.Date)));
        // Taken at midnight, and the camera says so itself
        Assert.Equal((Shot.Date, DateFrom.Picture), BatchRename.DateOf(Item("a.jpg", Shot.Date)));
    }

    [Fact]
    public void TheSameSecond()
    {
        Put("1.jpg", "2.jpg", "3.jpg", "4.png", "20250920_193800_2.jpg");
        MediaItem[] files = [Item("1.jpg", Shot), Item("2.jpg", Shot), Item("3.jpg", Shot), Item("4.png", Shot)];
        // The name with _2 belongs to a file that is not being renamed
        Assert.Equal(["20250920_193800.jpg", "20250920_193800_3.jpg", "20250920_193800_4.jpg", "20250920_193800.png"], Plan(BatchRename.ByDate, files));
    }

    [Fact]
    public void TwiceChangesNothing()
    {
        Put("20250920_193800.jpg", "20250920_193800_2.jpg", "20250920_193800_3.jpg", "new.jpg");
        string[] names = ["20250920_193800_3.jpg", "new.jpg", "20250920_193800_2.jpg", "20250920_193800.jpg"];
        Assert.Equal(["20250920_193800_3.jpg", "20250920_193800_4.jpg", "20250920_193800_2.jpg", "20250920_193800.jpg"], Plan(BatchRename.ByDate, names.Select(n => Item(n, Shot))));
    }

    [Fact]
    public void ADateFromTheOldNameIsLookedUpAgain()
    {
        // Only the day was in the name, now the time is there too
        File.WriteAllText(At("20251001_080509.jpg"), "");
        var m = Item("IMG-20251001-WA0001.jpg", Written.Date).At(At("20251001_080509.jpg"));
        Assert.False(m.Read);
        MetaReader.Fill(m);
        Assert.Equal((Written, DateFrom.Picture), BatchRename.DateOf(m));
        Assert.True(Item("DSC_001.jpg", Shot).At(At("a.jpg")).Read);
    }

    [Fact]
    public void ManyFilesOfTheSameSecond()
    {
        var files = Enumerable.Range(0, 20000).Select(i => Item($"{i}.jpg", Shot)).ToList();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(20000, Names(BatchRename.Plan(files, BatchRename.ByDate, 1, NewExtension.Same, BatchRename.Names(files))).Distinct().Count());
        Assert.InRange(clock.ElapsedMilliseconds, 0, 3000);
    }

    [Fact]
    public void NothingIsOverwritten()
    {
        Put("a.jpg", "b.jpg");
        var (done, failed) = BatchRename.Run([To("a.jpg", "b.jpg")]);
        Assert.Empty(done);
        Assert.Equal(At("a.jpg"), Assert.Single(failed).path);
        Assert.Equal(["a.jpg=a.jpg", "b.jpg=b.jpg"], There);
    }

    [Fact]
    public void ChainsAndCircles()
    {
        Put("1.jpg", "2.jpg", "3.jpg", "a.jpg", "b.jpg", "c.jpg", "x.jpg", "y.jpg", "Case.JPG");
        (string, string)[] names = [To("1.jpg", "2.jpg"), To("2.jpg", "3.jpg"), To("3.jpg", "4.jpg"), To("a.jpg", "b.jpg"), To("b.jpg", "c.jpg"), To("c.jpg", "a.jpg"), To("x.jpg", "y.jpg"), To("y.jpg", "x.jpg"), To("Case.JPG", "case.jpg")];
        var (done, failed) = BatchRename.Run(names);
        Assert.Empty(failed);
        Assert.Equal(9, done.Count);
        Assert.Equal(["2.jpg=1.jpg", "3.jpg=2.jpg", "4.jpg=3.jpg", "a.jpg=c.jpg", "b.jpg=a.jpg", "c.jpg=b.jpg", "case.jpg=Case.JPG", "x.jpg=y.jpg", "y.jpg=x.jpg"], There);

        // And everything back
        Assert.Empty(BatchRename.Run([.. done.Select(x => (x.to, x.from))]).failed);
        Assert.Equal(["1.jpg=1.jpg", "2.jpg=2.jpg", "3.jpg=3.jpg", "Case.JPG=Case.JPG", "a.jpg=a.jpg", "b.jpg=b.jpg", "c.jpg=c.jpg", "x.jpg=x.jpg", "y.jpg=y.jpg"], There);
    }

    [Fact]
    public void AFileThatIsInUse()
    {
        Put("1.jpg", "2.jpg", "3.jpg", "a.jpg", "b.jpg");
        using (File.Open(At("2.jpg"), FileMode.Open, FileAccess.Read, FileShare.Read))
        using (File.Open(At("b.jpg"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var (done, failed) = BatchRename.Run([To("1.jpg", "2.jpg"), To("2.jpg", "3.jpg"), To("3.jpg", "4.jpg"), To("a.jpg", "b.jpg"), To("b.jpg", "a.jpg")]);
            Assert.Equal([At("4.jpg")], done.Select(x => x.to));
            Assert.Equal(4, failed.Count);
        }
        // Everybody else keeps the old name, and nothing is left under a temporary one
        Assert.Equal(["1.jpg=1.jpg", "2.jpg=2.jpg", "4.jpg=3.jpg", "a.jpg=a.jpg", "b.jpg=b.jpg"], There);
    }

    [Fact]
    public async Task WaitsForAFileInUse()
    {
        Put("a.jpg");
        var held = File.Open(At("a.jpg"), FileMode.Open, FileAccess.Read, FileShare.Read);
        new Thread(() => { Thread.Sleep(400); held.Dispose(); }).Start();
        Assert.Single((await Task.Run(() => BatchRename.Run([To("a.jpg", "b.jpg")]))).done);
    }

    [Fact]
    public void HeartsOfManyFiles()
    {
        var s = new Settings();
        foreach (var n in new[] { "a", "b", "other" })
            s.Favorites.Add(At(n));
        Assert.True(s.MoveFavorites(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [At("A")] = At("b"), [At("b")] = At("c"), [At("d")] = At("e") }));
        Assert.Equal([At("b"), At("c"), At("other")], s.Favorites.Order());
        Assert.False(s.MoveFavorites(new Dictionary<string, string> { [At("none")] = At("x") }));
    }
}

[Collection("cache")]
public class RenamedInTheCache : Files
{
    [Fact]
    public void RecordsAndThumbnailsGoAlong()
    {
        MediaItem Item(string name, int size) => new() { Path = At(name), Size = size, Modified = new(2024, 1, 2, 3, 4, 5), Width = size, Height = 30, Taken = new(2020, 5, 6), Read = true };
        MediaItem a = Item("a.jpg", 5), b = Item("b.jpg", 6), b1 = a.At(At("b.jpg")), a1 = b.At(At("a.jpg"));
        Cache.PutMeta([a, b]);
        Cache.PutThumb(ThumbService.Key(a, false), new([1], 10, 20, 0));
        Cache.PutThumb(ThumbService.Key(a, true), new([2], 10, 20, 0));
        Cache.PutThumb(ThumbService.Key(b, false), new([3], 10, 20, 0));
        Cache.Renamed([(a, b1), (b, a1)]);
        Assert.Equal([1], Cache.GetThumb(ThumbService.Key(b1, false))!.Data);
        Assert.Equal([2], Cache.GetThumb(ThumbService.Key(b1, true))!.Data);
        Assert.Equal([3], Cache.GetThumb(ThumbService.Key(a1, false))!.Data);
        Assert.Null(Cache.GetThumb(ThumbService.Key(a, false)));
        var known = Cache.LoadMeta(Dir);
        Assert.Equal(2, known.Count);
        var m = new MediaItem { Path = At("b.jpg"), Size = 5, Modified = a.Modified };
        Assert.True(Cache.Fill(m, known));
        Assert.Equal((5, new DateTime(2020, 5, 6)), (m.Width, m.Taken));
    }
}
