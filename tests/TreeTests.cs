using System.Collections.Concurrent;
using Safelight.Core;
using Xunit;

namespace Safelight.Tests;

/// <summary>The tree of the sidebar. A plus is an open folder, a minus a closed one, a dot one with nothing inside, a star marks the current line.</summary>
public class TreeTests : Files
{
    /// <summary>The tree lives on one thread, like in a window.</summary>
    static void Run(Func<Task> test)
    {
        var queue = new BlockingCollection<(SendOrPostCallback, object?)>();
        var before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new Pump(queue));
        try
        {
            var t = test();
            t.ContinueWith(_ => queue.CompleteAdding(), TaskScheduler.Default);
            foreach (var (what, with) in queue.GetConsumingEnumerable())
                what(with);
            t.GetAwaiter().GetResult();
        }
        finally { SynchronizationContext.SetSynchronizationContext(before); }
    }

    sealed class Pump(BlockingCollection<(SendOrPostCallback, object?)> queue) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            try
            {
                queue.Add((d, state));
            }
            catch (InvalidOperationException) { }
        }
    }

    void Put(params string[] names)
    {
        foreach (var n in names)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(At(n))!);
            File.WriteAllText(At(n), n);
        }
    }
    void Trip() => Put(@"Trip\b.jpg", @"Trip\a.jpg", @"Trip\note.txt", @"Trip\Day 10\x.jpg", @"Trip\Day 2\y.jpg", @"Trip\Day 2\z.mp4", @"Other\o.jpg");

    static Place Root(string path, string name, int wait = 0) => new(path, () =>
    {
        Thread.Sleep(wait);
        return name;
    }, "");
    FileTree Tree(params Place[] places) => new(places.Length > 0 ? places : [Root(Dir, "root")]);

    static string See(FileTree t) => string.Join('\n', t.Rows.Select((o, i) => new string(' ', o is TreeFolder d ? d.Depth : ((TreeFile)o).In.Depth + 1)
        + (o is TreeFolder f ? (f.IsOpen ? "+" : t.Opens(f) ? "-" : ".") + f.Name : ((TreeFile)o).Item.Name) + (i == t.Marked ? " *" : "")));
    static TreeFolder Folder(FileTree t, string name) => t.Rows.OfType<TreeFolder>().First(f => f.Name == name);
    static TreeFile File1(FileTree t, string name) => t.Rows.OfType<TreeFile>().First(f => f.Item.Name == name);

    [Fact]
    public void TheWayToAFile() => Run(async () =>
    {
        Trip();
        var t = Tree();
        await t.Show(At(@"Trip\Day 2"), At(@"Trip\Day 2\y.jpg"));
        await t.Ready;
        Assert.Equal("+root\n -Other\n +Trip\n  +Day 2\n   y.jpg *\n   z.mp4\n  -Day 10\n  a.jpg\n  b.jpg", See(t));
        t.Point(At(@"Trip\Day 2\z.mp4"));
        Assert.Equal("z.mp4", ((TreeFile)t.Rows[t.Marked]).Item.Name);
        t.Point(At(@"Trip\a.jpg"));   // another folder: only Show goes there
        Assert.Equal("z.mp4", ((TreeFile)t.Rows[t.Marked]).Item.Name);
    });

    [Fact]
    public void DrivesComeAndGo() => Run(async () =>
    {
        Trip();
        Put(@"Disk\in\1.jpg");
        var t = Tree(Root(At("Trip"), "Trip"), Root(At("Other"), "Other"));
        await t.Show(At("Trip"), At(@"Trip\a.jpg"));
        await t.Ready;
        var before = See(t);
        await t.DriveChanged(Root(At("Disk"), "Disk"), true);
        Assert.Contains("Disk", See(t));
        await t.DriveChanged(Root(At("Disk"), "Disk"), true);   // told twice
        Assert.Single(t.Rows.OfType<TreeFolder>(), f => f.Name == "Disk");
        Assert.Equal("a.jpg", ((TreeFile)t.Rows[t.Marked]).Item.Name);
        await t.Show(At(@"Disk\in"), At(@"Disk\in\1.jpg"));
        Assert.Equal("1.jpg", ((TreeFile)t.Rows[t.Marked]).Item.Name);
        await t.DriveChanged(Root(At("Disk"), "Disk"), false);
        Assert.DoesNotContain("Disk", See(t));
        Assert.Equal(-1, t.Marked);
        await t.Show(At("Trip"), At(@"Trip\a.jpg"));
        Assert.Equal(before, See(t));
        Assert.Equal(["A:\\", "C:\\", "Z:\\"], DriveWatch.Letters(1 | 4 | 1 << 25));
    });

    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool SetFileTime(Microsoft.Win32.SafeHandles.SafeFileHandle f, in long made, in long read, in long written);

    [Fact]
    public void OneFileWithAnImpossibleTimeDoesNotSpoilTheFolder()
    {
        Trip();
        using (var f = File.OpenHandle(At(@"Trip\b.jpg"), FileMode.Open, FileAccess.Write))
            Assert.True(SetFileTime(f, long.MaxValue - 9, long.MaxValue - 9, long.MaxValue - 9));
        Assert.Equal(["a.jpg", "b.jpg"], FileScan.Media(At("Trip"), false).Select(m => m.Name).Order());
        Assert.Equal(1970, FileScan.Media(At("Trip"), false).First(m => m.Name == "b.jpg").Modified.ToUniversalTime().Year);
        Assert.Equal(["Day 2", "Day 10"], FileScan.Folders(At("Trip")).Select(m => m.Name));
        Assert.Throws<DirectoryNotFoundException>(() => FileScan.Open(At("nothing")));
        FileScan.Open(At("Trip"));
    }

    [Fact]
    public void FoldersOpenedOnTheWayCloseAgain() => Run(async () =>
    {
        Trip();
        var t = Tree();
        await t.Ready;
        await t.Show(At(@"Trip\Day 2"), At(@"Trip\Day 2\y.jpg"));
        await t.Show(At("Other"), At(@"Other\o.jpg"));
        Assert.Equal("+root\n +Other\n  o.jpg *\n -Trip", See(t));
        // What the user has opened stays
        await t.Toggle(Folder(t, "Trip"));
        await t.Show(At(@"Trip\Day 2"), At(@"Trip\Day 2\y.jpg"));
        Assert.Equal("+root\n -Other\n +Trip\n  +Day 2\n   y.jpg *\n   z.mp4\n  -Day 10\n  a.jpg\n  b.jpg", See(t));
        await t.Show(At("Other"), At(@"Other\o.jpg"));
        Assert.Equal("+root\n +Other\n  o.jpg *\n +Trip\n  -Day 2\n  -Day 10\n  a.jpg\n  b.jpg", See(t));
    });

    [Fact]
    public void AClosedFolderStaysClosed() => Run(async () =>
    {
        Trip();
        var t = Tree();
        await t.Ready;
        await t.Show(At("Trip"), At(@"Trip\a.jpg"));
        await t.Toggle(Folder(t, "Trip"));
        Assert.Equal("+root\n -Other\n -Trip *", See(t));
        t.Point(At(@"Trip\b.jpg"));
        await t.Show(At("Trip"), At(@"Trip\b.jpg"));
        Assert.Equal("+root\n -Other\n -Trip *", See(t));
        await t.Toggle(Folder(t, "root"));
        Assert.Equal("-root *", See(t));
        await t.Toggle(Folder(t, "root"));
        await t.Toggle(Folder(t, "Trip"));
        Assert.Equal("+root\n -Other\n +Trip\n  -Day 2\n  -Day 10\n  a.jpg\n  b.jpg *", See(t));
    });

    [Fact]
    public void AClickOnAFolder() => Run(async () =>
    {
        Trip();
        var t = Tree();
        await t.Ready;
        await t.Show(At("Other"), At(@"Other\o.jpg"));
        var (files, _) = await t.Choose(Folder(t, "Trip"))!;
        Assert.Equal(["a.jpg", "b.jpg"], files.Select(m => m.Name));
        Assert.Equal("+root\n +Other\n  o.jpg\n +Trip *\n  -Day 2\n  -Day 10\n  a.jpg\n  b.jpg", See(t));
        t.SetFiles(At("Trip"), files, default);
        t.Point(files[0].Path);
        Assert.Equal("a.jpg", ((TreeFile)t.Rows[t.Marked]).Item.Name);
        // The folder that is open in the viewer is only folded
        Assert.Null(t.Choose(Folder(t, "Trip")));
        Assert.Equal("+root\n +Other\n  o.jpg\n -Trip *", See(t));
        Assert.Null(t.Choose(Folder(t, "Trip")));
        Assert.True(Folder(t, "Trip").IsOpen);
    });

    [Fact]
    public void AFolderWithoutFiles() => Run(async () =>
    {
        Trip();
        Directory.CreateDirectory(At("Empty"));
        var t = Tree();
        await t.Ready;
        await t.Show(At("Other"), At(@"Other\o.jpg"));
        Assert.StartsWith("+root\n .Empty\n", See(t));
        Assert.Empty((await t.Choose(Folder(t, "Empty"))!).files);
        t.SetFiles(At("Empty"), [], default);
        t.Point(null);
        await t.Show(At("Empty"), null);
        Assert.Equal("Empty", ((TreeFolder)t.Rows[t.Marked]).Name);
        // Files have come there meanwhile: the second click after closing reads again
        Put(@"Empty\new.jpg");
        Assert.Null(t.Choose(Folder(t, "Empty")));
        Assert.Single((await t.Choose(Folder(t, "Empty"))!).files);
        Assert.Contains("  new.jpg", See(t));
    });

    [Fact]
    public void OpenedAgainItIsReadAgain() => Run(async () =>
    {
        Trip();
        var t = Tree();
        await t.Ready;
        await t.Show(At("Trip"), At(@"Trip\a.jpg"));
        await t.Toggle(Folder(t, "Day 2"));
        var day = Folder(t, "Day 2");
        TreeFolder? read = null;
        t.Refreshed += f => read = f;
        File.Delete(At(@"Trip\b.jpg"));
        Put(@"Trip\c.jpg");
        Directory.Delete(At(@"Trip\Day 10"), true);
        Directory.CreateDirectory(At(@"Trip\Day 1"));
        await t.Toggle(Folder(t, "Trip"));
        Assert.Null(read);
        await t.Toggle(Folder(t, "Trip"));
        Assert.Equal("Trip", read?.Name);
        Assert.Same(day, Folder(t, "Day 2"));
        Assert.Equal("+root\n -Other\n +Trip\n  .Day 1\n  +Day 2\n   y.jpg\n   z.mp4\n  a.jpg *\n  c.jpg", See(t));
    });

    [Fact]
    public void AFolderThatIsGone() => Run(async () =>
    {
        Trip();
        var t = Tree();
        await t.Ready;
        await t.Show(At("Other"), At(@"Other\o.jpg"));
        await t.Toggle(Folder(t, "Trip"));
        Directory.Delete(At(@"Trip\Day 10"), true);
        await t.Toggle(Folder(t, "Day 10"));
        Assert.DoesNotContain("Day 10", See(t));
        Directory.Delete(At("Trip"), true);
        Assert.Empty((await t.Choose(Folder(t, "Trip"))!).files);   // chosen: it stays until something else is
        Assert.Equal("Trip", ((TreeFolder)t.Rows[t.Marked]).Name);
    });

    [Fact]
    public void AHiddenFolder() => Run(async () =>
    {
        Trip();
        Put(@"Secret\Deep\s.jpg");
        new DirectoryInfo(At("Secret")).Attributes |= FileAttributes.Hidden;
        var t = Tree();
        await t.Ready;
        await t.Show(At(@"Secret\Deep"), At(@"Secret\Deep\s.jpg"));
        Assert.Equal("+root\n -Other\n +Secret\n  +Deep\n   s.jpg *\n -Trip", See(t));
        await t.Toggle(Folder(t, "root"));
        await t.Toggle(Folder(t, "root"));
        Assert.Equal("+root\n -Other\n +Secret\n  +Deep\n   s.jpg *\n -Trip", See(t));
    });

    [Fact]
    public void NotUnderAnyPlace() => Run(async () =>
    {
        Trip();
        var t = Tree(Root(At("Other"), "other"), Root(At("nowhere"), "nowhere"));
        await t.Ready;
        Assert.Equal("-other", See(t));
        await t.Show(At("Trip"), At(@"Trip\a.jpg"));
        Assert.Equal("a.jpg", ((TreeFile)t.Rows[t.Marked]).Item.Name);
        var top = (TreeFolder)t.Rows[1];
        Assert.Equal((Path.GetPathRoot(Dir), 0), (top.Path, top.Depth));
        Assert.Contains(t.Rows, o => o is TreeFolder { Name: "Day 2" });
    });

    [Theory]
    [InlineData(0, 300)]
    [InlineData(300, 0)]
    public void TheNearestPlace(int drive, int pictures) => Run(async () =>
    {
        // Pictures are also on the drive, and either of them can answer first
        Trip();
        var t = Tree(Root(At("Trip"), "Pictures", pictures), Root(Dir, "Drive", drive));
        await t.Show(At(@"Trip\Day 2"), At(@"Trip\Day 2\y.jpg"));
        await t.Ready;
        Assert.Equal("+Pictures\n +Day 2\n  y.jpg *\n  z.mp4\n -Day 10\n a.jpg\n b.jpg\n-Drive", See(t));
    });

    [Fact]
    public void TheChoiceOfTheUserStays() => Run(async () =>
    {
        // Opened through the drive: the mark does not jump to the other place with the same folder
        Trip();
        var t = Tree(Root(At("Trip"), "Pictures"), Root(Dir, "Drive"));
        await t.Ready;
        await t.Toggle(Folder(t, "Drive"));
        await t.Toggle(Folder(t, "Trip"));
        var a = t.Rows.OfType<TreeFile>().Last(f => f.Item.Name == "a.jpg");
        t.Choose(a);
        t.Point(a.Item.Path);
        await t.Show(At("Trip"), a.Item.Path);
        Assert.Same(a, t.Rows[t.Marked]);
        Assert.Equal("Drive", t.Rows.OfType<TreeFolder>().Last(f => f.Depth == 0).Name);
        Assert.False(Folder(t, "Pictures").IsOpen);
        await t.Show(At(@"Trip\Day 2"), At(@"Trip\Day 2\y.jpg"));   // and it goes on there
        Assert.False(Folder(t, "Pictures").IsOpen);
    });

    [Fact]
    public void ThroughManyFoldersInTheSamePlace() => Run(async () =>
    {
        // With subfolders one folder comes after the other, and the tree must not jump to Pictures at the second one
        Trip();
        var t = Tree(Root(At("Trip"), "Pictures"), Root(Dir, "Drive"));
        await t.Ready;
        await t.Toggle(Folder(t, "Drive"));
        await t.Choose(Folder(t, "Trip"))!;
        foreach (var f in new[] { @"Trip\Day 2\y.jpg", @"Trip\Day 10\x.jpg", @"Trip\a.jpg" })
        {
            await t.Show(Path.GetDirectoryName(At(f))!, At(f));
            Assert.Equal(At(f), ((TreeFile)t.Rows[t.Marked]).Item.Path);
            Assert.False(Folder(t, "Pictures").IsOpen);
        }
        await t.Show(At("Other"), At(@"Other\o.jpg"));
        await t.Show(At("Trip"), At(@"Trip\a.jpg"));
        Assert.False(Folder(t, "Pictures").IsOpen);
    });

    [Fact]
    public void AFolderWithItsSubfolders() => Run(async () =>
    {
        Trip();
        var t = Tree();
        await t.Ready;
        await t.Include(At("Trip"));
        await t.Show(At(@"Trip\Day 2"), At(@"Trip\Day 2\y.jpg"));
        // The folder of the current file is not the chosen one here: a click goes into it
        var (files, _) = await t.Choose(Folder(t, "Day 2"))!;
        Assert.Equal(["y.jpg", "z.mp4"], files.Select(m => m.Name));
        await t.Include(At(@"Trip\Day 2"));
        t.Point(files[0].Path);
        Assert.Null(t.Choose(Folder(t, "Day 2")));   // and now it is only folded
        Assert.Equal("+root\n -Other\n +Trip\n  -Day 2 *\n  -Day 10\n  a.jpg\n  b.jpg", See(t));
        // Back to all: the current file is somewhere inside, and the folder can be folded too
        Assert.NotNull(await t.Choose(Folder(t, "Trip"))!);
        await t.Include(At("Trip"));
        await t.Show(At(@"Trip\Day 2"), At(@"Trip\Day 2\y.jpg"));
        Assert.Equal("y.jpg", ((TreeFile)t.Rows[t.Marked]).Item.Name);
        Assert.Null(t.Choose(Folder(t, "Trip")));
        Assert.Equal("+root\n -Other\n -Trip *", See(t));
    });

    [Fact]
    public void OnlyFolders() => Run(async () =>
    {
        Trip();
        Put(@"Trip\Day 2\Deep\d.jpg");
        var t = new FileTree([Root(Dir, "root")], true);
        await t.Ready;
        await t.Show(At(@"Trip\Day 2"), At(@"Trip\Day 2\y.jpg"));
        Assert.Equal("+root\n .Other\n +Trip\n  -Day 2 *\n  .Day 10", See(t));   // an arrow only where there are folders
        var moved = 0;
        t.Changed += _ => moved++;
        t.Point(At(@"Trip\Day 2\z.mp4"));
        await t.Show(At(@"Trip\Day 2"), At(@"Trip\Day 2\z.mp4"));
        Assert.Equal(0, moved);   // the next file of the same folder: the list stays where the user has scrolled it
        var (files, _) = await t.Choose(Folder(t, "Trip"))!;
        Assert.Equal(["a.jpg", "b.jpg"], files.Select(m => m.Name));
        Assert.Equal("+root\n .Other\n +Trip *\n  -Day 2\n  .Day 10", See(t));
        // With the subfolders the mark stays there, wherever the current file is
        await t.Include(At("Trip"));
        moved = 0;
        t.Point(At(@"Trip\Day 10\x.jpg"));
        await t.Show(At(@"Trip\Day 10"), At(@"Trip\Day 10\x.jpg"));
        Assert.Equal(0, moved);
        Assert.Equal("+root\n .Other\n +Trip *\n  -Day 2\n  .Day 10", See(t));
        Assert.Null(t.Choose(Folder(t, "Trip")));
        Assert.Equal("+root\n .Other\n -Trip *", See(t));
        // Without them it goes to the folder of the file
        await t.Include(null);
        await t.Show(At(@"Trip\Day 10"), At(@"Trip\Day 10\x.jpg"));
        Assert.Equal("+root\n .Other\n +Trip\n  -Day 2\n  .Day 10 *", See(t));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheOrderIsThatOfTheTree(bool desc) => Run(async () =>
    {
        Trip();
        Put(@"Trip\Day 2\Deep\d.jpg", @"Trip\Day 2 more\m.jpg", @"Trip\img10.jpg", @"Trip\img9.jpg", @"Trip\Secret\s.jpg");
        new DirectoryInfo(At(@"Trip\Secret")).Attributes |= FileAttributes.Hidden;
        var s = Settings.Current;
        var before = (s.FolderSort, s.FolderSortDesc);
        try
        {
            (s.FolderSort, s.FolderSortDesc) = (SortBy.Name, desc);
            var t = Tree();
            await t.Ready;
            await t.Toggle(Folder(t, "root"));
            foreach (var n in new[] { "Trip", "Day 2", "Deep", "Day 2 more", "Day 10" })
                await t.Toggle(Folder(t, n));
            var seen = t.Rows.OfType<TreeFile>().Select(f => f.Item.Path);
            var (files, sorts, _) = FolderReader.ReadDeep(At("Trip"), true, default);
            Assert.Equal(seen, files.Select(m => m.Path));
            Assert.Equal(9, files.Count);
            // The same after a rename, from any order
            Assert.Equal(seen, FolderReader.Order(files.AsEnumerable().Reverse(), sorts).Select(m => m.Path));
        }
        finally { (s.FolderSort, s.FolderSortDesc) = before; }
    });

    [Fact]
    public void EachFolderHasItsOwnOrder()
    {
        Trip();
        var (files, _, unread) = FolderReader.ReadDeep(Dir, true, default);
        Assert.Empty(unread);   // nobody needs the dates
        var list = FolderReader.Order(files, new(StringComparer.OrdinalIgnoreCase)
        {
            [At("trip")] = (SortBy.Name, true),
            [At(@"Trip\Day 2")] = (SortBy.Name, false)
        });
        Assert.Equal(["o.jpg", "y.jpg", "z.mp4", "x.jpg", "b.jpg", "a.jpg"], list.Select(m => m.Name));
    }

    [Fact]
    public void AsOnThePageWithTheFolders()
    {
        Trip();
        var day = 1;
        foreach (var n in new[] { @"Trip\b.jpg", @"Trip\Day 10\x.jpg", @"Other\o.jpg", @"Trip\a.jpg", @"Trip\Day 2\y.jpg", @"Trip\Day 2\z.mp4" })
            File.SetLastWriteTime(At(n), new(2026, 1, day++));
        var (files, sorts, unread) = FolderReader.ReadDeep(Dir, false, default);
        Assert.Equal(["z.mp4", "y.jpg", "a.jpg", "o.jpg", "x.jpg", "b.jpg"], files.Select(m => m.Name));
        // The dates come from the files later, and then the order can be another one
        Assert.Equal(6, unread.Count);
        files.First(m => m.Name == "a.jpg").Taken = new(2026, 1, 9);
        Assert.Equal("a.jpg", FolderReader.Order(files, sorts)[0].Name);
        Assert.Empty(FolderReader.ReadDeep(At("nowhere"), false, default).files);
        Assert.Empty(FolderReader.ReadDeep(Dir, true, new(true)).files);   // nobody waits for it any more
        // The list there can be sorted in another way
        var s = Settings.Current;
        var before = (s.FolderList, s.FolderSort, s.FolderSortDesc);
        try
        {
            (s.FolderList, s.FolderSort, s.FolderSortDesc) = (true, SortBy.Name, true);
            (files, _, unread) = FolderReader.ReadDeep(Dir, false, default);
            Assert.Equal(["z.mp4", "y.jpg", "x.jpg", "o.jpg", "b.jpg", "a.jpg"], files.Select(m => m.Name));
            Assert.Empty(unread);
        }
        finally { (s.FolderList, s.FolderSort, s.FolderSortDesc) = before; }
    }

    [Fact]
    public void OnlyTheLastWish() => Run(async () =>
    {
        Trip();
        var t = Tree();
        await t.Ready;
        var one = t.Show(At(@"Trip\Day 2"), At(@"Trip\Day 2\y.jpg"));
        var two = t.Show(At(@"Trip\Day 10"), At(@"Trip\Day 10\x.jpg"));
        var three = t.Show(At("Other"), At(@"Other\o.jpg"));
        await Task.WhenAll(one, two, three);
        Assert.Equal("+root\n +Other\n  o.jpg *\n -Trip", See(t));
        var four = t.Show(At(@"Trip\Day 2"), At(@"Trip\Day 2\y.jpg"));
        t.Choose(File1(t, "o.jpg"));
        await four;
        Assert.Equal("+root\n +Other\n  o.jpg *\n -Trip", See(t));
    });

    [Fact]
    public void DeletedAndRenamed() => Run(async () =>
    {
        Trip();
        var t = Tree(Root(At("Trip"), "Pictures"), Root(Dir, "Drive"));
        await t.Ready;
        await t.Toggle(Folder(t, "Drive"));
        await t.Toggle(Folder(t, "Trip"));
        await t.Show(At("Trip"), At(@"Trip\a.jpg"));
        var a = File1(t, "a.jpg").Item;
        t.Renamed(new Dictionary<string, MediaItem>(StringComparer.OrdinalIgnoreCase) { [a.Path] = a.At(At(@"Trip\c.jpg")) });
        Assert.Equal(["b.jpg", "c.jpg", "b.jpg", "c.jpg"], t.Rows.OfType<TreeFile>().Select(f => f.Item.Name));   // in both places, and sorted
        Assert.Equal("c.jpg", ((TreeFile)t.Rows[t.Marked]).Item.Name);
        t.Gone(At(@"Trip\b.jpg"));
        Assert.Equal(["c.jpg", "c.jpg"], t.Rows.OfType<TreeFile>().Select(f => f.Item.Name));
    });

    [Fact]
    public void ATurnedPicture() => Run(async () =>
    {
        Trip();
        var t = Tree();
        await t.Ready;
        await t.Show(At("Trip"), At(@"Trip\a.jpg"));
        var m = MediaItem.FromFile(At(@"Trip\a.jpg"))!;
        m.Modified = new(2026, 1, 2);
        m.Size = 77;
        t.Touch(m);
        Assert.Equal((m.Modified, 77), (File1(t, "a.jpg").Item.Modified, File1(t, "a.jpg").Item.Size));
    });

    [Fact]
    public void ThousandsOfFiles() => Run(async () =>
    {
        Directory.CreateDirectory(At("Many"));
        for (var i = 0; i < 5000; i++)
            File.WriteAllBytes(At($@"Many\{i}.jpg"), [1]);
        var t = Tree();
        await t.Ready;
        await t.Show(At("Many"), At(@"Many\4999.jpg"));
        Assert.Equal(5002, t.Rows.Count);
        Assert.Equal(5001, t.Marked);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 100; i++)
            t.Point(At($@"Many\{4000 + i}.jpg"));
        Assert.True(clock.ElapsedMilliseconds < 1000, $"{clock.ElapsedMilliseconds} ms");
    });
}
