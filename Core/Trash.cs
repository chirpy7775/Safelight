using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Safelight.Core;

/// <summary>The other way to delete, chosen in the settings: into a folder in the root of the same drive, with the same folders inside.
/// There the files can be looked at like any others, and moved back to the root they are all in their old places.
/// A file only gets another path: nothing is copied, replaced or deleted, and what cannot be moved stays where it is.</summary>
public static class Trash
{
    public const string Name = "Safelight Trash";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool MoveFileExW(string from, string to, uint flags);
    const int AccessDenied = 5, InUse = 32;

    static string Root(string path) => (Path.GetPathRoot(path) ?? "").TrimEnd('\\');
    static string For(string path) => $@"{Root(path)}\{Name}";

    /// <summary>The folder itself. The files in it are deleted, so the gallery and the folders above do not show them.</summary>
    public static bool Is(string folder) => Place.Same(folder, For(folder));

    /// <summary>Where this file goes instead of the Recycle Bin. Null: nowhere, that is not wanted or it is there already.</summary>
    public static string? Instead(string path) => Settings.Current.OwnTrash && For(path) is var trash && !Place.Inside(path, trash) ? trash : null;

    /// <returns>What is still in its place. Of a folder that may be only a part.</returns>
    public static List<string> Move(IEnumerable<string> paths)
    {
        var clock = Stopwatch.StartNew();
        var left = new List<string>();
        foreach (var path in paths)
            try
            {
                var from = path.Replace('/', '\\').TrimEnd('\\');
                if (!Path.IsPathFullyQualified(from) || from.Length <= Root(from).Length || Place.Inside(from, For(from)))
                    throw new ArgumentException(path);
                if (Exists(Exact(from)))
                    Move(Exact(from), Exact(For(from) + from[Root(from).Length..]), clock);
            }
            catch (Exception e)
            {
                Paths.LogError("trash", e);
                left.Add(path);
            }
        return left;
    }

    static void Move(string from, string to, Stopwatch clock)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        var folder = (File.GetAttributes(from) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;
        for (var n = 1; ;)
        {
            var place = n == 1 ? to : Numbered(to, n, folder);
            // Without any flags: Windows does not replace what is there and does not make a copy on another drive
            if (MoveFileExW(from, place, 0))
                return;
            var error = Marshal.GetLastPInvokeError();
            if (folder && Directory.Exists(place))
            {
                // Something from this folder was deleted before
                foreach (var x in Directory.GetFileSystemEntries(from))
                    Move(x, Path.Combine(place, Path.GetFileName(x)), clock);
                new DirectoryInfo(from).Attributes &= ~FileAttributes.ReadOnly;
                Directory.Delete(from);   // only an empty one
                return;
            }
            if (Exists(place))
                n++;
            else if (error is AccessDenied or InUse && clock.ElapsedMilliseconds < 2000)
                Thread.Sleep(50);   // it may still be read for the screen
            else
                throw new Win32Exception(error, $"{from}: {new Win32Exception(error).Message}");
        }
    }

    static string Numbered(string path, int n, bool folder) =>
        folder ? $"{path} ({n})" : Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)} ({n}){Path.GetExtension(path)}");

    static bool Exists(string p) => File.Exists(p) || Directory.Exists(p);

    /// <summary>In this form a path may be long, and Windows does not take "a.jpg" for "a.jpg." or for "a.jpg ".</summary>
    static string Exact(string path) => path.StartsWith(@"\\?\") ? path : path.StartsWith(@"\\") ? @"\\?\UNC" + path[1..] : @"\\?\" + path;
}
