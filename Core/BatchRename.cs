using System.Text.RegularExpressions;

namespace Safelight.Core;

/// <summary>Where the date in the new name comes from. The window tells it for each file.</summary>
public enum DateFrom
{
    Picture, Name, File
}
public enum NewExtension
{
    Same, Lower, Upper
}

public sealed record NewName(string From, string To, DateFrom Date);

/// <summary>Gives many files names after a template. The signs are the same as in FastStone Image Viewer.</summary>
public static partial class BatchRename
{
    public const string ByDate = "$Y$M$D_$H$N$S";

    [GeneratedRegex(@"\$[YMDHNSP]|\*|#+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Signs();
    [GeneratedRegex(@"\$[YMDHNS]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DateSigns();

    public static bool HasDate(string template) => DateSigns().IsMatch(template);
    public static bool HasNumber(string template) => template.Contains('#');
    public static bool Allowed(string template) => Signs().Replace(template, "").IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    /// <summary>The date taken. Without it the one in the old name, or it would be lost, and only then the date of the file.</summary>
    public static (DateTime when, DateFrom from) DateOf(MediaItem m)
    {
        if (m.Taken is { } taken)
            return (taken, DateFrom.Picture);
        if (MetaReader.DateFromName(m.Name) is not { } named)
            return (m.Modified, DateFrom.File);
        // Some programs write only the day into the name. The time comes from the file, if that is of the same day
        return (named.TimeOfDay == TimeSpan.Zero && m.Modified.Date == named ? m.Modified : named, DateFrom.Name);
    }

    static string Fill(string template, MediaItem m, DateTime d, long number) => Signs().Replace(template, s => s.Value.ToUpperInvariant() switch
    {
        "*" => Path.GetFileNameWithoutExtension(m.Path),
        "$P" => Path.GetFileName(Path.GetDirectoryName(m.Path)) is { Length: > 0 } p ? p : m.Path[..1],   // the drive itself has no name
        "$Y" => $"{d.Year:0000}",
        "$M" => $"{d.Month:00}",
        "$D" => $"{d.Day:00}",
        "$H" => $"{d.Hour:00}",
        "$N" => $"{d.Minute:00}",
        "$S" => $"{d.Second:00}",
        var n => number.ToString().PadLeft(n.Length, '0')
    }).Trim();

    /// <summary>All names in the folders of these files.</summary>
    public static Dictionary<string, HashSet<string>> Names(IEnumerable<MediaItem> files)
    {
        var r = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in files.Select(m => Path.GetDirectoryName(m.Path)!).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var names = r[dir] = new(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var p in Directory.EnumerateFileSystemEntries(dir))
                    names.Add(Path.GetFileName(p));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return r;
    }

    /// <summary>What each file will be called. Two pictures of the same second get different names: the second one ends with _2.</summary>
    /// <param name="there">From <see cref="Names"/>.</param>
    public static List<NewName> Plan(IReadOnlyList<MediaItem> files, string template, long start, NewExtension ext, IReadOnlyDictionary<string, HashSet<string>> there)
    {
        var n = files.Count;
        var want = new (string dir, string name, string ext, DateFrom from)[n];
        var to = new string?[n];
        // Taken by the files that keep their names, and later by those that have got a new one
        var taken = there.ToDictionary(x => x.Key, x => new HashSet<string>(x.Value, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < n; i++)
        {
            var (d, from) = DateOf(files[i]);
            var e = Path.GetExtension(files[i].Path);
            var dir = Path.GetDirectoryName(files[i].Path)!;
            want[i] = (dir, Fill(template, files[i], d, start + i), ext switch
            {
                NewExtension.Lower => e.ToLowerInvariant(),
                NewExtension.Upper => e.ToUpperInvariant(),
                _ => e
            }, from);
            if (taken.TryGetValue(dir, out var t))
                t.Remove(files[i].Name);
            else
                taken[dir] = new(StringComparer.OrdinalIgnoreCase);
        }
        // Who is called so already stays so: the same files renamed twice must not change places
        for (var i = 0; i < n; i++)
            if (files[i].Name == want[i].name + want[i].ext && taken[want[i].dir].Add(files[i].Name))
                to[i] = files[i].Name;
        for (var i = 0; i < n; i++)
        {
            var (dir, name, e, _) = want[i];
            var own = files[i].Name;
            if (to[i] == null && own.Length > name.Length + e.Length + 1 && own.StartsWith(name + "_", StringComparison.Ordinal) && own.EndsWith(e, StringComparison.Ordinal)
                && own[(name.Length + 1)..^e.Length].All(char.IsAsciiDigit) && taken[dir].Contains(name + e) && taken[dir].Add(own))
                to[i] = own;
        }
        var last = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var r = new List<NewName>(n);
        for (var i = 0; i < n; i++)
        {
            var (dir, name, e, from) = want[i];
            if (to[i] == null)
            {
                var same = Path.Combine(dir, name + e);
                var k = last.GetValueOrDefault(same, 0);
                do
                    to[i] = ++k == 1 ? name + e : $"{name}_{k}{e}";
                while (!taken[dir].Add(to[i]!));
                last[same] = k;
            }
            r.Add(new(files[i].Path, Path.Combine(dir, to[i]!), from));
        }
        return r;
    }

    /// <summary>Renames the files and never overwrites anything. Files that take over each other's names wait for one another,
    /// and when they go round in a circle, one of them steps aside for a moment.</summary>
    /// <returns>What has got a new name, and what has not and why.</returns>
    public static (List<(string from, string to)> done, List<(string path, Exception why)> failed) Run(IEnumerable<(string from, string to)> names)
    {
        var done = new List<(string, string)>();
        var failed = new List<(string, Exception)>();
        var left = names.Where(x => x.from != x.to).ToList();
        var held = left.Select(x => x.from).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var waiting = new Dictionary<string, (string from, string to)>(StringComparer.OrdinalIgnoreCase);
        var aside = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var waits = 60;

        // Somebody may be reading the file at this moment: a thumbnail is being made, or an antivirus looks at it
        void Move(string from, string to)
        {
            for (; ; Thread.Sleep(50))
                try
                {
                    File.Move(from, to);
                    return;
                }
                catch (IOException e) when ((e.HResult & 0xFFFF) is 32 or 33 && waits-- > 0) { }
        }

        void Go((string from, string to) x)
        {
            do
            {
                var at = aside.GetValueOrDefault(x.from, x.from);
                try
                {
                    Move(at, x.to);
                    done.Add(x);
                }
                catch (Exception e) when (Trouble(e))
                {
                    failed.Add((x.from, e));
                    if (at != x.from)
                        Return(at, x.from);
                }
                held.Remove(x.from);
            } while (waiting.Remove(x.from, out x));
        }

        // The old name may belong to another file by now
        void Return(string at, string to)
        {
            for (var k = 1; ; k++)
            {
                var free = k == 1 ? to : Path.Combine(Path.GetDirectoryName(to)!, $"{Path.GetFileNameWithoutExtension(to)}_{k}{Path.GetExtension(to)}");
                if (File.Exists(free) && k < 1000)
                    continue;
                try
                {
                    Move(at, free);
                    at = free;
                }
                catch (Exception e) when (Trouble(e)) { Paths.LogError("rename", e); }
                if (at != to)
                    done.Add((to, at));
                return;
            }
        }

        foreach (var x in left)
            if (held.Contains(x.to) && !string.Equals(x.from, x.to, StringComparison.OrdinalIgnoreCase))
                waiting[x.to] = x;
            else
                Go(x);
        while (waiting.Count > 0)
        {
            var x = waiting.Values.First();
            var place = Path.Combine(Path.GetDirectoryName(x.from)!, $"~{Guid.NewGuid():N}{Path.GetExtension(x.from)}");
            try
            {
                Move(x.from, place);
                aside[x.from] = place;
            }
            catch (Exception e) when (Trouble(e))
            {
                failed.Add((x.from, e));
                waiting.Remove(x.to);
            }
            held.Remove(x.from);
            if (waiting.Remove(x.from, out var next))
                Go(next);
        }
        return (done, failed);
    }

    static bool Trouble(Exception e) => e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
}
