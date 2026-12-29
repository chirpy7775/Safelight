using System.Diagnostics;
using Safelight.Core;
using Xunit;

namespace Safelight.Tests;

/// <summary>The folder for deleted files, on a drive of its own: a letter for a temporary folder.</summary>
public class TrashTests : Files
{
    readonly string _drive = "ZYXWVUTSRQ".Select(c => $"{c}:").First(d => !Directory.Exists(d + @"\"));

    public TrashTests() => Subst(_drive, Dir);

    static void Subst(params string[] what)
    {
        using var p = Process.Start(new ProcessStartInfo("subst.exe", what) { CreateNoWindow = true })!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    public override void Dispose()
    {
        Subst(_drive, "/D");
        foreach (var x in new DirectoryInfo(Dir).EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            x.Attributes = FileAttributes.Normal;
        base.Dispose();
    }

    string On(string path) => $@"{_drive}\{path}";
    string In(string path) => $@"{_drive}\{Trash.Name}\{path}";

    string Write(string path, string text = "")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(On(path))!);
        File.WriteAllText(On(path), text.Length > 0 ? text : path);
        var when = new DateTime(2020, 1, 1).AddMinutes(path.Length);
        File.SetCreationTimeUtc(On(path), when);
        File.SetLastWriteTimeUtc(On(path), when.AddDays(1));
        return On(path);
    }

    /// <summary>All files with their contents and times. Windows marks a moved file as one to be archived.</summary>
    List<string> All(string folder) => [.. Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
        .Select(f => $"{Path.GetRelativePath(folder, f)}|{File.ReadAllText(f)}|{File.GetCreationTimeUtc(f):s}|{File.GetLastWriteTimeUtc(f):s}|{File.GetAttributes(f) & ~FileAttributes.Archive}")];

    [Fact]
    public void EverythingCanBeMovedBack()
    {
        Write("at the root.jpg");
        Write(@"DOC\Camera\1.jpg");
        Write(@"DOC\Camera\2.jpg");
        Write(@"DOC\Camera\more\notes.txt");
        Write(@"DOC\Фото 2024\ёж.jpg");
        Write(@"DOC\stays.jpg");
        File.SetAttributes(On(@"DOC\Camera\2.jpg"), FileAttributes.ReadOnly | FileAttributes.Hidden);
        var before = All(On(""));

        // One file, then the folder it was in, then others
        Assert.Empty(Trash.Move([On(@"DOC\Camera\1.jpg")]));
        new DirectoryInfo(On(@"DOC\Camera")).Attributes |= FileAttributes.ReadOnly;   // as Windows does with folders that have an icon
        Assert.Empty(Trash.Move([On(@"DOC\Camera"), On("at the root.jpg"), On(@"DOC\Фото 2024\ёж.jpg")]));
        Assert.Equal(["stays.jpg"], All(On("DOC")).Select(x => x.Split('|')[0]));
        Assert.False(Directory.Exists(On(@"DOC\Camera")));
        Assert.True(File.Exists(In(@"DOC\Camera\more\notes.txt")));

        // The way back, as Explorer does it
        foreach (var f in Directory.GetFiles(In(""), "*", SearchOption.AllDirectories))
        {
            var home = On(Path.GetRelativePath(In(""), f));
            Directory.CreateDirectory(Path.GetDirectoryName(home)!);
            File.Move(f, home);
        }
        Directory.Delete(In(""), true);
        Assert.Equal(before, All(On("")));
    }

    [Fact]
    public void NothingIsReplaced()
    {
        foreach (var text in new[] { "first", "second", "third" })
            Assert.Empty(Trash.Move([Write(@"a\b.jpg", text)]));
        Assert.Equal(["b (2).jpg second", "b (3).jpg third", "b.jpg first"], Directory.GetFiles(In("a")).Order(StringComparer.Ordinal).Select(f => $"{Path.GetFileName(f)} {File.ReadAllText(f)}"));
        // The same inside of a whole folder, and a folder with the name of a file
        Write(@"a\b.jpg", "fourth");
        Assert.Empty(Trash.Move([On("a")]));
        Assert.Equal("fourth", File.ReadAllText(In(@"a\b (4).jpg")));
        Write(@"a\b.jpg\inside.jpg");
        Assert.Empty(Trash.Move([On(@"a\b.jpg")]));
        Assert.True(File.Exists(In(@"a\b.jpg (2)\inside.jpg")));
        Assert.Equal("first", File.ReadAllText(In(@"a\b.jpg")));
    }

    [Fact]
    public void WhatCannotBeMovedStays()
    {
        Write(@"a\open.jpg");
        Write(@"a\other.jpg");
        using (File.Open(On(@"a\open.jpg"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Equal([On(@"a\open.jpg")], Trash.Move([On(@"a\open.jpg"), On(@"a\other.jpg"), On(@"a\never was.jpg")]));
            Assert.True(File.Exists(On(@"a\open.jpg")));
            Assert.True(File.Exists(In(@"a\other.jpg")));
        }
        // It was only being read for a moment
        var reading = File.Open(On(@"a\open.jpg"), FileMode.Open, FileAccess.Read, FileShare.Read);
        _ = Task.Delay(300).ContinueWith(_ => reading.Dispose());
        Assert.Empty(Trash.Move([On(@"a\open.jpg")]));

        Assert.Equal(3, Trash.Move([On(""), In(""), In(@"a\open.jpg")]).Count);
        Assert.True(File.Exists(In(@"a\open.jpg")));
    }

    [Fact]
    public void AnotherDriveBehindALinkIsNotCopied()
    {
        // A junction leads out of the drive only when the other one is there
        if (DriveInfo.GetDrives().FirstOrDefault(d => d is { DriveType: DriveType.Fixed, IsReady: true } && d.Name[0] != Dir[0] && d.Name[0] != _drive[0]) is not { } other)
            return;
        var there = Directory.CreateDirectory(Path.Combine(other.Name, $"safelight-{Guid.NewGuid():N}")).FullName;
        try
        {
            File.WriteAllText(Path.Combine(there, "far.jpg"), "far");
            using (var p = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", Path.Combine(Dir, "link"), there]) { CreateNoWindow = true })!)
                p.WaitForExit();
            Assert.Equal([On(@"link\far.jpg")], Trash.Move([On(@"link\far.jpg")]));
            Assert.Equal("far", File.ReadAllText(Path.Combine(there, "far.jpg")));
            // The link itself goes, not what it leads to
            Assert.Empty(Trash.Move([On("link")]));
            Assert.Equal("far", File.ReadAllText(Path.Combine(there, "far.jpg")));
            Directory.Delete(In("link"));
        }
        finally { Directory.Delete(there, true); }
    }

    [Fact]
    public void LongAndStrangeNames()
    {
        var deep = string.Join('\\', Enumerable.Repeat(new string('d', 60), 5));
        Directory.CreateDirectory(On(deep));
        File.WriteAllText(On($@"{deep}\a.jpg"), "deep");
        Assert.Empty(Trash.Move([On($@"{deep}\a.jpg")]));
        Assert.Equal("deep", File.ReadAllText(In($@"{deep}\a.jpg")));
        // Windows takes this name for "a.jpg", which is another file
        Write(@"b\a.jpg", "right");
        File.WriteAllText($@"\\?\{On(@"b\a.jpg.")}", "dot");
        Assert.Empty(Trash.Move([On(@"b\a.jpg.")]));
        Assert.Equal("right", File.ReadAllText(On(@"b\a.jpg")));
        Assert.Equal("dot", File.ReadAllText($@"\\?\{In(@"b\a.jpg.")}"));
        File.Delete($@"\\?\{In(@"b\a.jpg.")}");
    }

    [Fact]
    public void IsNotShownWithTheFoldersAbove()
    {
        byte[] picture = [0xFF, 0xD8, 0xFF, 0xE0, .. new byte[2000]];
        foreach (var f in new[] { @"a\1.jpg", @"a\2.jpg", $@"a\{Trash.Name}\3.jpg" })
        {
            Write(f);
            File.WriteAllBytes(On(f), picture);
        }
        Assert.Empty(Trash.Move([On(@"a\2.jpg")]));
        IEnumerable<string> Seen(string folder) => FileScan.Media(folder, true).Select(m => m.Name).Order();
        Assert.Equal(["1.jpg", "3.jpg"], Seen(On("")));   // the other one only has the same name
        Assert.Equal(["2.jpg"], Seen(In("")));
        Assert.Equal(["2.jpg"], Seen(In("a")));
        Assert.Contains(FileScan.Folders(On("")), f => f.Name == Trash.Name);
    }

    [Fact]
    public async Task IsNotInTheGalleryOfTheWholeDrive()
    {
        Write(@"a\1.jpg");
        Write(@"a\2.jpg");
        using var lib = new Library();
        async Task Becomes(params string[] names)
        {
            string[] Now() => [.. lib.Items.Select(m => m.Name).Order()];
            for (var until = Environment.TickCount64 + 30000; Environment.TickCount64 < until; await Task.Delay(50))
                if (!lib.Loading && Now().SequenceEqual(names))
                    return;
            Assert.Equal(names, Now());
        }
        lib.Open([On("")]);
        await Becomes("1.jpg", "2.jpg");
        // Only from the news of Windows: the new folder, and later a file in it
        Assert.Empty(Trash.Move([On(@"a\2.jpg")]));
        Write(@"a\3.jpg");
        await Becomes("1.jpg", "3.jpg");
        Assert.Empty(Trash.Move([On(@"a\1.jpg")]));
        Write(@"b\4.jpg");
        await Becomes("3.jpg", "4.jpg");
        lib.Rescan();
        await Becomes("3.jpg", "4.jpg");
    }

    [Fact]
    public void OnlyWhenItIsWanted()
    {
        Assert.Null(Trash.Instead(@"K:\DOC\1.jpg"));
        Settings.Current.OwnTrash = true;
        try
        {
            Assert.Equal(@"K:\Safelight Trash", Trash.Instead(@"K:\DOC\1.jpg"));
            Assert.Equal(@"\\server\photos\Safelight Trash", Trash.Instead(@"\\server\photos\2024\1.jpg"));
            Assert.Null(Trash.Instead(@"K:\Safelight Trash\DOC\1.jpg"));
            Assert.Null(Trash.Instead(@"K:\Safelight Trash"));
        }
        finally { Settings.Current.OwnTrash = false; }
    }
}
