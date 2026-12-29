using System.Globalization;
using Safelight.Core;
using Xunit;

namespace Safelight.Tests;

public class SettingsTests : Files
{
    string File_ => At("settings.json");
    string Heart(string name) => At(name + ".jpg");

    Settings Saved(params string[] hearts)
    {
        var s = Settings.Load(File_);
        foreach (var h in hearts)
            s.Favorites.Add(Heart(h));
        s.Save();
        return s;
    }

    [Fact]
    public void KeepsEverything()
    {
        var s = Saved("a", "b");
        s.Theme = "Dark";
        s.Save();
        var r = Settings.Load(File_);
        Assert.Equal("Dark", r.Theme);
        Assert.Equal(2, r.Favorites.Count);
        Assert.Contains(Heart("A").ToUpperInvariant(), r.Favorites);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ \"Favorites\": [\"C:\\\\a.j")]
    [InlineData("null")]
    public void DamagedFileDoesNotCostTheHearts(string damaged)
    {
        Saved("a", "b");
        Saved("c");
        File.WriteAllText(File_, damaged);
        var s = Settings.Load(File_);
        Assert.Contains(Heart("a"), s.Favorites);
        Assert.Contains(Heart("b"), s.Favorites);
        s.Save();
        Assert.Equal(damaged, File.ReadAllText(At("settings.broken.json")));
        Assert.Contains(Heart("a"), Settings.Load(File_).Favorites);
        // The copy must still be the good one, not the damaged one
        File.WriteAllText(File_, damaged);
        Assert.Contains(Heart("a"), Settings.Load(File_).Favorites);
    }

    [Fact]
    public async Task WaitsForAFileInUse()
    {
        Saved("a");
        var held = new FileStream(File_, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        new Thread(() =>
        {
            Thread.Sleep(300);
            held.Dispose();
        }).Start();
        var s = await Task.Run(() => Settings.Load(File_));
        Assert.Contains(Heart("a"), s.Favorites);
    }

    [Theory]
    [InlineData("settings.json")]
    [InlineData("settings.backup.json")]
    public async Task SavesAlsoWhenTheFileIsBeingRead(string read)
    {
        var s = Saved("a");
        s.Save();   // now there is a copy too
        var held = new FileStream(At(read), FileMode.Open, FileAccess.Read, FileShare.Read);
        new Thread(() =>
        {
            Thread.Sleep(200);
            held.Dispose();
        }).Start();
        s.Favorites.Add(Heart("b"));
        await Task.Run(s.Save);
        Assert.Contains(Heart("b"), Settings.Load(File_).Favorites);
    }

    [Fact]
    public void SavesAlsoWhenSomebodyKeepsTheFileOpen()
    {
        var s = Saved("a");
        using (new FileStream(File_, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            s.Favorites.Add(Heart("b"));
            s.Save();
        }
        Assert.Equal([Heart("a"), Heart("b")], Settings.Load(File_).Favorites.Order());
        Assert.Equal([Heart("a")], Settings.Load(At("settings.backup.json")).Favorites);
        Assert.False(File.Exists(File_ + ".tmp"));
    }

    [Fact]
    public void HeartsMoveWithTheirFolder()
    {
        var s = new Settings();
        foreach (var p in new[] { @"C:\p\one.jpg", @"C:\p\sub\two.jpg", @"C:\pictures\three.jpg" })
            s.Favorites.Add(p);
        Assert.True(s.MoveFavorites(@"C:\P", @"D:\new"));
        Assert.Equal([@"C:\pictures\three.jpg", @"D:\new\one.jpg", @"D:\new\sub\two.jpg"], s.Favorites.Order());
        Assert.True(s.MoveFavorites(@"D:\new\one.jpg", @"D:\new\1.jpg"));
        Assert.Contains(@"D:\new\1.jpg", s.Favorites);
        Assert.False(s.MoveFavorites(@"C:\none", @"C:\other"));
    }
}

/// <summary>One database for all, so not at the same time.</summary>
[Collection("cache")]
public class CacheTests : Files
{
    MediaItem Item(string path) => new() { Path = path, Size = 5, Modified = new(2024, 1, 2, 3, 4, 5), Width = 40, Height = 30, Taken = new(2020, 5, 6), Read = true };

    [Fact]
    public void RecordsOfOneFolderOnly()
    {
        string[] inside = [At(@"a\1.jpg"), At(@"a\b\2.jpg")], outside = [At("3.jpg"), At(@"a b\4.jpg"), At(@"ab\5.jpg"), At(@"a]\6.jpg")];
        Cache.PutMeta(inside.Concat(outside).Select(Item).ToList());
        Assert.Equal(inside.Order(), Cache.LoadMeta(At("a")).Keys.Order());
        Assert.Equal(6, Cache.LoadMeta(Dir).Count);

        var m = Item(inside[0]);
        m.Width = m.Height = 0;
        m.Taken = null;
        Assert.True(Cache.Fill(m, Cache.LoadMeta(At("a"))));
        Assert.Equal((40, 30, new DateTime(2020, 5, 6)), (m.Width, m.Height, m.Taken));
        m.Size++;
        Assert.False(Cache.Fill(m, Cache.LoadMeta(At("a"))));

        Cache.DropMeta(inside);
        Assert.Empty(Cache.LoadMeta(At("a")));
        Assert.Equal(4, Cache.LoadMeta(Dir).Count);
    }

    [Fact]
    public void ThumbnailsDoNotGrowForEver()
    {
        Cache.Clear();
        const int Count = 80, Size = 100_000;
        for (var i = 0; i < Count; i++)
        {
            var b = new byte[Size];
            Random.Shared.NextBytes(b);
            Cache.PutThumb(i + 1, new(b, 10, 20, 1.5));
        }
        int Left() => Enumerable.Range(1, Count).Count(i => Cache.GetThumb(i) != null);
        Cache.Tidy();
        Assert.Equal(Count, Left());
        Cache.Tidy(limit: Size * 40);
        Assert.InRange(Left(), 20, 40);
        Assert.InRange(Cache.Bytes, 1, Size * 45);
        Cache.Tidy(days: -1);   // everything counts as old
        Assert.Equal(0, Left());
    }
}

[Collection("cache")]
public class LibraryTests : Files
{
    readonly Library _lib = new();
    public override void Dispose()
    {
        _lib.Dispose();
        base.Dispose();
    }

    string Put(string name)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(name))!);
        File.WriteAllBytes(At(name), [1, 2, 3]);
        return At(name);
    }
    string[] Names => _lib.Items.Select(m => m.Path[(Dir.Length + 1)..]).Order(StringComparer.Ordinal).ToArray();

    async Task Becomes(params string[] names)
    {
        for (var until = Environment.TickCount64 + 60000; Environment.TickCount64 < until; await Task.Delay(50))
            if (!_lib.Loading && Names.SequenceEqual(names))
                return;
        Assert.Equal(names, Names);
    }
    MediaItem One(string name) => _lib.Items.Single(m => m.Path == At(name));

    [Fact]
    public async Task FollowsTheFolders()
    {
        Put("a.jpg");
        Put(@"sub\b.png");
        Put("text.txt");
        Put(@"secret\c.jpg");
        new DirectoryInfo(At("secret")).Attributes |= FileAttributes.Hidden;
        _lib.Open([Dir, At("sub")]);   // one inside the other: no duplicates
        await Becomes("a.jpg", @"sub\b.png");
        MediaItem a = One("a.jpg"), b = One(@"sub\b.png");

        Put("new.jpg");
        Put(@"secret\d.jpg");
        Put("more.txt");
        await Becomes("a.jpg", "new.jpg", @"sub\b.png");
        Assert.Same(a, One("a.jpg"));   // the tiles stay
        Assert.Same(b, One(@"sub\b.png"));

        File.WriteAllBytes(At("a.jpg"), [1, 2, 3, 4, 5]);
        for (var i = 0; i < 200 && One("a.jpg").Size != 5; i++)
            await Task.Delay(50);
        Assert.Equal(5, One("a.jpg").Size);
        Assert.Same(b, One(@"sub\b.png"));

        Directory.Move(At("sub"), At("other"));
        await Becomes("a.jpg", "new.jpg", @"other\b.png");
        Directory.Delete(At("other"), true);
        await Becomes("a.jpg", "new.jpg");
    }

    [Fact]
    public async Task DoesNotWaitForALostNetworkFolder()
    {
        Put("a.jpg");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        _lib.Open([$@"\\10.255.255.{Random.Shared.Next(1, 250)}\photos", Dir]);
        while (Names.Length == 0 && clock.ElapsedMilliseconds < 5000)
            await Task.Delay(20);
        Assert.Equal(["a.jpg"], Names);
        // The app does not wait for it either when the list of folders changes
        _lib.Open([Dir]);
        await Becomes("a.jpg");
        Put("b.jpg");
        await Becomes("a.jpg", "b.jpg");
        Assert.InRange(clock.ElapsedMilliseconds, 0, 10000);
    }

    [Fact]
    public async Task NothingIsReadForAGalleryThatIsNotLookedAt()
    {
        Put("a.jpg");
        using var lib = new Library();
        var changed = 0;
        lib.Changed += () => changed++;
        lib.Rescan();   // it was never opened
        Assert.False(lib.Opened);
        lib.Reading.Open = false;   // another page is on the screen
        lib.Open([At("")]);
        await Task.Delay(500);
        Assert.Equal(0, changed);
        Assert.Empty(lib.Items);
        lib.Reading.Open = true;
        for (var until = Environment.TickCount64 + 10000; lib.Items.Count == 0 && Environment.TickCount64 < until;)
            await Task.Delay(20);
        Assert.Single(lib.Items);
    }

    [Fact]
    public async Task DatesAreNotReadBehindAnOpenPhoto()
    {
        Put("a.jpg");
        Put("b.jpg");
        var files = FileScan.Media(At(""), false);
        var gate = new Gate { Open = false };
        var reading = FolderReader.ReadUnknown(files, default, gate);
        await Task.Delay(300);
        Assert.All(files, m => Assert.False(m.Read));
        gate.Open = true;
        await reading;
        Assert.All(files, m => Assert.True(m.Read));

        var stop = new CancellationTokenSource();
        gate.Open = false;
        reading = FolderReader.ReadUnknown(FileScan.Media(At(""), false), stop.Token, gate);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
    }

    [Fact]
    public async Task AFolderThatAnswersIsShownWhileAnotherIsStillAwaited()
    {
        Put(@"slow\a.jpg");
        Put(@"late\b.jpg");
        // A drive that wakes up in a second, and one that takes much longer
        using var gate = new ManualResetEventSlim();
        using var lib = new Library
        {
            There = p =>
            {
                if (p.Contains("late"))
                    gate.Wait();
                else
                    Thread.Sleep(1000);
                return Directory.Exists(p);
            }
        };
        async Task Shows(bool loading, params string[] names)
        {
            string[] Now() => [.. lib.Items.Select(m => m.Name).Order(StringComparer.Ordinal)];
            for (var until = Environment.TickCount64 + 15000; Environment.TickCount64 < until; await Task.Delay(20))
                if (lib.Loading == loading && Now().SequenceEqual(names))
                    return;
            Assert.Equal(names, Now());
            Assert.Equal(loading, lib.Loading);
        }
        lib.Open([At("late"), At("slow")]);
        await Shows(true, "a.jpg");
        gate.Set();
        await Shows(false, "a.jpg", "b.jpg");
    }

    [Fact]
    public async Task FolderWithADotInItsName()
    {
        _lib.Open([Dir]);
        await Becomes();
        Put(@"trip.jpg\1.jpg");
        Put(@"trip.jpg\2.jpg");
        await Becomes(@"trip.jpg\1.jpg", @"trip.jpg\2.jpg");
    }

    [Fact]
    public async Task ManyFilesAtOnce()
    {
        _lib.Open([Dir]);
        await Becomes();
        for (var i = 0; i < 4000; i++)
            File.WriteAllBytes(At($"{i:0000}.jpg"), [1]);   // more than is followed one by one
        await Becomes(Enumerable.Range(0, 4000).Select(i => $"{i:0000}.jpg").ToArray());
    }

    [Fact]
    public async Task ForgetsAtOnceWhatTheAppDeletes()
    {
        Put("a.jpg");
        Put(@"sub\b.jpg");
        Put("sub2.jpg");
        _lib.Open([Dir]);
        await Becomes("a.jpg", "sub2.jpg", @"sub\b.jpg");
        _lib.Remove([At("sub")]);
        Assert.Equal(["a.jpg", "sub2.jpg"], Names);
    }
}

public class OtherTests : Files
{
    [Fact]
    public async Task GivesAllFilesNotTheFirst500()
    {
        var all = Enumerable.Range(0, 700).Select(i => At($"{i:000}.jpg")).ToList();
        foreach (var p in all)
            File.WriteAllBytes(p, [1]);
        Directory.CreateDirectory(At("folder"));
        all.Add(At("folder"));
        var items = await Shell.Items([.. all, At("gone.jpg")]);
        Assert.Equal(all, items.Select(i => i.Path));
    }

    [Fact]
    public async Task RoomWaitsForMemory()
    {
        var r = new Room(100);
        r.Take(500);   // alone it may have more
        var second = Task.Run(() => r.Take(60));
        await Task.Delay(100);
        Assert.False(second.IsCompleted);
        r.Free(500);
        await second.WaitAsync(TimeSpan.FromSeconds(5));
        r.Take(40);
        var third = Task.Run(() => r.Take(1));
        await Task.Delay(100);
        Assert.False(third.IsCompleted);
        r.Free(60);
        await third.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void OldTemporaryFilesAndLogs()
    {
        Paths.Ensure();
        string old = Path.Combine(Paths.Temp, "old.tmp"), now = Path.Combine(Paths.Temp, "now.tmp");
        File.WriteAllText(old, "");
        File.WriteAllText(now, "");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
        Paths.TidyTemp();
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(now));
        File.Delete(now);

        File.WriteAllBytes(Paths.Log, new byte[2 << 20]);
        Paths.LogError("test", new IOException("text"));
        Assert.InRange(new FileInfo(Paths.Log).Length, 1, 20000);
        Assert.True(File.Exists(Path.Combine(Paths.Data, "error.old.log")));
    }

    [Fact]
    public void TheDateToSortBy()
    {
        DateTime early = new(2020, 1, 2), late = new(2024, 5, 6), none = DateTime.UnixEpoch;
        Assert.Equal(early, new MediaItem { Created = late, Modified = early }.Date);   // a copy
        Assert.Equal(early, new MediaItem { Created = early, Modified = late }.Date);   // it was edited
        Assert.Equal(late, new MediaItem { Created = early, Modified = early, Taken = late }.Date);
        Assert.Equal(late, new MediaItem { Created = none, Modified = late }.Date);
        Assert.Equal(late, new MediaItem { Created = late, Modified = none }.Date);
        Assert.Equal(late, new MediaItem { Modified = late }.Date);
        Assert.Equal(late, new MediaItem { Kind = MediaKind.Folder, Created = early, Modified = late }.Date);
    }

    /// <summary>The time inside a video is that in Greenwich. The name, which says something else, does not matter.</summary>
    [Theory]
    [InlineData("20240311_150847.mp4", "2024-03-11 12:10:14")]
    [InlineData("VID_20200405_201500.mp4", "2022-02-03 18:00:00")]
    public void DateOfAVideo(string name, string inside)
    {
        var utc = DateTime.ParseExact(inside, "yyyy-MM-dd HH:mm:ss", null);
        Assert.Equal(DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime(), TakenOfVideo(name, utc, []));
    }

    /// <summary>HandBrake writes the date as a text too. It must not depend on the date format of Windows which number is the month.</summary>
    [Theory]
    [InlineData("en-US")]
    [InlineData("ru-RU")]
    public void DateOfAConvertedVideo(string windows)
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new(windows);
        try
        {
            var text = Box("data", Number(1), Number(0), "2021-07-02T22:44:44+0000"u8.ToArray());
            var more = Box("udta", Box("meta", Number(0), Box("hdlr", new byte[8], "mdirappl"u8.ToArray(), new byte[9]), Box("ilst", Box("\u00a9day", text))));
            var utc = new DateTime(2021, 7, 2, 22, 44, 44, DateTimeKind.Utc);
            Assert.Equal(utc.ToLocalTime(), TakenOfVideo("converted.mp4", utc.AddYears(1), more));
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    /// <summary>The videos of old cameras begin with the pictures and do not say what they are.</summary>
    [Fact]
    public void DateOfAnOldMov()
    {
        var utc = new DateTime(2006, 7, 8, 9, 10, 11, DateTimeKind.Utc);
        Assert.Equal(utc.ToLocalTime(), TakenOfVideo("MVI_0001.MOV", utc, [], Box("mdat", new byte[5000])));
    }

    [Fact]
    public void DateOfAnAvi()
    {
        static byte[] Part(string type, params byte[][] parts)
        {
            var b = Box(type, parts);
            BitConverter.TryWriteBytes(b.AsSpan(0, 4), b.Length - 8);
            return [.. b[4..8], .. b[..4], .. b[8..]];
        }
        File.WriteAllBytes(At("a.avi"), Part("RIFF", "AVI "u8.ToArray(), Part("LIST", "hdrl"u8.ToArray(), Part("IDIT", "Tue Apr 26 16:14:29 2005\n\0"u8.ToArray()))));
        Assert.Equal(new(2005, 4, 26, 16, 14, 29), TakenOf("a.avi"));
    }

    DateTime? TakenOfVideo(string name, DateTime made, byte[] more, byte[]? begin = null)
    {
        var when = Number((long)(made - new DateTime(1904, 1, 1)).TotalSeconds);
        File.WriteAllBytes(At(name), [.. begin ?? Box("ftyp", "mp42"u8.ToArray(), Number(512), "mp42"u8.ToArray()),
            .. Box("moov", Box("mvhd", Number(0), when, when, Number(1000), Number(9000), new byte[80]), more)]);
        return TakenOf(name);
    }

    DateTime? TakenOf(string name)
    {
        var m = MediaItem.FromFile(At(name))!;
        MetaReader.Fill(m);
        return m.Taken;
    }

    static byte[] Box(string type, params byte[][] parts)
    {
        var b = parts.SelectMany(p => p).ToArray();
        return [.. Number(b.Length + 8), .. System.Text.Encoding.Latin1.GetBytes(type), .. b];
    }

    static byte[] Number(long n) => [(byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n];

    /// <summary>A file without a date inside has that of the file, whatever its name says.</summary>
    [Fact]
    public void ADateInTheNameIsNotTheDateOfTheFile()
    {
        File.WriteAllText(At("IMG_20230514_123456.jpg"), "");
        File.SetLastWriteTime(At("IMG_20230514_123456.jpg"), new(2024, 1, 2));
        var m = MediaItem.FromFile(At("IMG_20230514_123456.jpg"))!;
        MetaReader.Fill(m);
        Assert.Null(m.Taken);
        Assert.Equal(new(2024, 1, 2), m.Date);
    }

    /// <summary>Everything but the pixels is read. The date may come after them, and the file may be called something else.</summary>
    [Theory]
    [InlineData(ImageMagick.MagickFormat.Png, "a.png")]
    [InlineData(ImageMagick.MagickFormat.WebP, "a.webp")]
    [InlineData(ImageMagick.MagickFormat.Jpeg, "a.jpg")]
    [InlineData(ImageMagick.MagickFormat.Png, "a.jpg")]
    [InlineData(ImageMagick.MagickFormat.Jpeg, "a.png")]
    public void DateOfAPicture(ImageMagick.MagickFormat format, string name)
    {
        using (var i = new ImageMagick.MagickImage(ImageMagick.MagickColors.Red, 30, 20) { Format = format })
        {
            var exif = new ImageMagick.ExifProfile();
            exif.SetValue(ImageMagick.ExifTag.DateTimeOriginal, "2021:02:03 04:05:06");
            i.SetProfile(exif);
            File.WriteAllBytes(At(name), i.ToByteArray());
        }
        var m = MediaItem.FromFile(At(name))!;
        MetaReader.Fill(m);
        Assert.Equal((new DateTime(2021, 2, 3, 4, 5, 6), 30, 20), (m.Taken, m.Width, m.Height));
    }

    /// <summary>What a camera writes into a JPEG is a small TIFF itself.</summary>
    [Fact]
    public void DateOfATiff()
    {
        var exif = new ImageMagick.ExifProfile();
        exif.SetValue(ImageMagick.ExifTag.DateTimeOriginal, "2021:02:03 04:05:06");
        exif.SetValue(ImageMagick.ExifTag.ImageWidth, (ImageMagick.Number)30u);
        exif.SetValue(ImageMagick.ExifTag.ImageLength, (ImageMagick.Number)20u);
        var data = exif.ToByteArray()!;
        File.WriteAllBytes(At("a.tif"), data[data.AsSpan().IndexOf("II*\0"u8)..]);
        var m = MediaItem.FromFile(At("a.tif"))!;
        MetaReader.Fill(m);
        Assert.Equal((new DateTime(2021, 2, 3, 4, 5, 6), 30, 20), (m.Taken, m.Width, m.Height));
    }

    [Theory]
    [InlineData("a.gif")]
    [InlineData("a.webp")]
    public void SizeOfAPictureWithoutADate(string name)
    {
        using (var i = new ImageMagick.MagickImage(ImageMagick.MagickColors.Red, 301, 200))
        {
            i.AddNoise(ImageMagick.NoiseType.Gaussian);
            i.Write(At(name));
        }
        var m = MediaItem.FromFile(At(name))!;
        MetaReader.Fill(m);
        Assert.Equal((true, null, 301, 200), (m.Read, m.Taken, m.Width, m.Height));
    }

    /// <summary>Another program holds the file. That must not be remembered as a file without a date.</summary>
    [Fact]
    public async Task AFileThatCannotBeOpenedNow()
    {
        TakenOfVideo("a.mp4", new(2009, 1, 2, 12, 0, 0), []);
        TakenOfVideo("b.mp4", new(2010, 1, 2, 12, 0, 0), []);
        List<MediaItem> Read() => FolderReader.Read(Dir, SortBy.Date, false);
        using (new FileStream(At("a.mp4"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var held = Read();
            Assert.Equal([(false, null), (true, 2010)], held.OrderBy(m => m.Name).Select(m => (m.Read, m.Taken?.Year)));
            Assert.Equal([At("b.mp4")], Cache.LoadMeta(Dir).Keys);
        }
        Assert.Equal(["a.mp4", "b.mp4"], Read().Select(m => m.Name));
        Assert.Equal(2, Cache.LoadMeta(Dir).Count);
        await FolderReader.ReadUnknown([new() { Path = At("nothing.jpg") }]);   // and one that is gone does not stop the others
    }

    [Theory]
    [InlineData(SortBy.Name, "1 2 3")]
    [InlineData(SortBy.Date, "2 3 1")]
    [InlineData(SortBy.Created, "3 1 2")]
    [InlineData(SortBy.Modified, "1 3 2")]
    public void SortedByEachDate(SortBy by, string order)
    {
        MediaItem Of(string name, int taken, int created, int modified) => new() { Path = At(name), Taken = new(taken, 1, 1), Created = new(created, 1, 1), Modified = new(modified, 1, 1) };
        List<MediaItem> list = [Of("3", 2012, 2021, 2020), Of("1", 2015, 2022, 2019), Of("2", 2009, 2023, 2021)];
        FileScan.Sort(list, by, false);
        Assert.Equal(order, string.Join(' ', list.Select(m => m.Name)));
        FileScan.Sort(list, by, true);
        Assert.Equal(order, string.Join(' ', list.AsEnumerable().Reverse().Select(m => m.Name)));
    }
}

public class VideoThumbnailerTests
{
    /// <summary>One after another without a pause, and nobody gets the picture of the file before.</summary>
    [Fact]
    public void EachVideoHasItsOwnPicture()
    {
        using var v = new VideoThumbnailer();
        string Sample(string name) => Path.Combine(AppContext.BaseDirectory, "samples", name);
        for (var k = 0; k < 10; k++)
        {
            var (clip, upright) = (v.Grab(Sample("clip.mp4"), 90)!, v.Grab(Sample("upright.mp4"), 90)!);
            Assert.Equal((320, 180, 160, 90), (clip.Picture.FullWidth, clip.Picture.FullHeight, clip.Picture.Width, clip.Picture.Height));
            Assert.Equal(4, clip.Duration, 1);
            // It lies on its side in the file
            Assert.Equal((90, 160, 90, 160), (upright.Picture.FullWidth, upright.Picture.FullHeight, upright.Picture.Width, upright.Picture.Height));
            Assert.Equal(2, upright.Duration, 1);
            Assert.True(Blue(upright) && !Blue(clip));
            Assert.Null(v.Grab(Sample("wide.icc"), 90));
        }
        static bool Blue(VideoFrame f) => f.Picture.Pixels is [> 200, < 50, < 50, 255, ..];
    }
}

public class VideoCrashTests
{
    // Once with the names of the values (Windows 11) and once without (Windows 10)
    static string Event(string pid, string exe, string name) => $"<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Application Error'/><EventID>1000</EventID></System><EventData>"
        + string.Concat(new[] { "Safelight.exe", "1.3.0.0", "66a0", "igd11dxva64.dll", "31.0.101.2", "65b1", "c0000005", "00000000000a12f4", pid, "01db", exe, @"C:\Windows\x.dll", "id", "", "" }
            .Select(v => $"<Data{(name.Length > 0 ? $" Name='{name}'" : "")}>{System.Net.WebUtility.HtmlEncode(v)}</Data>")) + "</EventData></Event>";

    const string Exe = @"D:\Фото & видео\Safelight.exe";

    [Theory]
    [InlineData("0x1a2c", "")]
    [InlineData("1a2c", "AppName")]
    public void FindsItsOwnCrash(string pid, string name)
    {
        var log = Event("0x1111", Exe, name) + "\r\n" + Event(pid, @"D:\Other\Safelight.exe", name) + "\r\n" + Event(pid, Exe.ToUpperInvariant(), name) + "\r\n";
        Assert.Equal("igd11dxva64.dll 31.0.101.2, c0000005 at 00000000000a12f4, Safelight 1.3.0.0", VideoCrash.Find(log, 0x1A2C, Exe));
        Assert.Null(VideoCrash.Find(log, 0x1A2D, Exe));
        Assert.Null(VideoCrash.Find("", 0x1A2C, Exe));
    }
}
