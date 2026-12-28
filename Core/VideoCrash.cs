using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Safelight.Core;

/// <summary>The driver of a graphics card can end the whole program while it decodes a video, and the program itself does not notice that.
/// So the name of the open video is kept in a file. When it is still there at the next start, the event log of Windows tells whether
/// it was a crash. If so, videos are decoded without the graphics card from then on.</summary>
public static partial class VideoCrash
{
    static readonly string Note = Path.Combine(Paths.Data, "video.txt");
    static readonly Lock Gate = new();
    static readonly Dictionary<object, string> Now = [];
    static Task _written = Task.CompletedTask;
    static bool _waits;
    static Task<string?>? _asked;
    static volatile bool _careful;

    /// <summary>May the graphics card decode? Not either until it is known how the last time ended.</summary>
    public static bool Card => !_careful && Settings.Current.VideoOnCard;

    /// <summary>Written in the background: a disk that is busy with the videos themselves may take seconds even for this.</summary>
    /// <param name="path">Null when the video is closed.</param>
    public static void Open(object who, string? path)
    {
        lock (Gate)
        {
            if (path != null)
                Now[who] = path;
            else if (!Now.Remove(who))
                return;
            if (_waits)
                return;
            _waits = true;
            _written = _written.ContinueWith(_ => Write(), TaskScheduler.Default);
        }
    }

    static void Write()
    {
        string[] lines;
        lock (Gate)
        {
            _waits = false;
            lines = [.. Now.Values];
        }
        try
        {
            if (lines.Length > 0)
                File.WriteAllLines(Note, [$"{Environment.ProcessId}", .. lines]);
            else
                File.Delete(Note);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Before the program ends.</summary>
    public static void Flush()
    {
        Task t;
        lock (Gate)
            t = _written;
        t.Wait(2000);
    }

    /// <summary>To be called before the first video is opened.</summary>
    public static void Start()
    {
        try
        {
            if (!File.Exists(Note))
                return;
            var (then, lines) = (File.GetLastWriteTimeUtc(Note), File.ReadAllLines(Note));
            if (lines.Length < 2 || !int.TryParse(lines[0], out var pid))
                return;
            // After a crash it may take a moment to go
            try
            {
                using var p = Process.GetProcessById(pid);
                if (p.ProcessName == Path.GetFileNameWithoutExtension(Paths.Exe) && !p.WaitForExit(2000))
                    return;
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { }   // it has gone
            catch (System.ComponentModel.Win32Exception) { return; }   // it runs as administrator
            File.Delete(Note);
            _careful = true;
            _asked = Task.Run(() => Ask(pid, then) is { } what ? $"{what}\r\n   {string.Join("\r\n   ", lines[1..])}" : null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>On the thread of the interface, as everything that saves the settings.</summary>
    public static async void Finish()
    {
        if (_asked == null)
            return;
        try
        {
            if (await _asked is { } what)
            {
                Paths.Write("crash during a video", what);
                Settings.Current.VideoOnCard = false;
                Settings.Current.Save();
            }
        }
        catch (Exception e) { Paths.LogError("event log", e); }
        _careful = false;
    }

    static string? Ask(int pid, DateTime then)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0)
                Thread.Sleep(3000);   // Windows writes it down some seconds after the crash
            var age = (long)(DateTime.UtcNow - then).TotalMilliseconds + 5000;
            using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wevtutil.exe"),
                ["qe", "Application", $"/q:*[System[Provider[@Name='Application Error'] and EventID=1000 and TimeCreated[timediff(@SystemTime) <= {age}]]]", "/f:xml", "/rd:true", "/c:20", "/uni:true"])
            {
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.Unicode,
                CreateNoWindow = true
            })!;
            var text = p.StandardOutput.ReadToEnd();
            if (Find(text, pid, Paths.Exe) is { } what)
                return what;
        }
        return null;
    }

    /// <summary>The entry about one process: which module has failed, how and where.</summary>
    internal static string? Find(string events, int pid, string exe)
    {
        foreach (var e in events.Split("</Event>"))
        {
            // The program, its version and time, the module, its version and time, the code, the place, the process, its start, the paths of both
            var d = Data().Matches(e).Select(m => WebUtility.HtmlDecode(m.Groups[1].Value)).ToList();
            if (d.Count < 12 || !string.Equals(d[10], exe, StringComparison.OrdinalIgnoreCase))
                continue;
            var id = d[8].StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? d[8][2..] : d[8];
            if (int.TryParse(id, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var n) && n == pid)
                return $"{d[3]} {d[4]}, {d[6]} at {d[7]}, Safelight {d[1]}";
        }
        return null;
    }

    [GeneratedRegex("<Data[^>/]*>([^<]*)</Data>")] private static partial Regex Data();
}
