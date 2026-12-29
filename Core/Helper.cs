using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Safelight.Core;

/// <summary>Thumbnails are made and dates are read in a second process with a low priority. So the window always gets the processor at once,
/// whatever the files are like, it does not stand still while the memory is cleaned up after them, and a file that ends a decoder does not end the window.</summary>
public static class Helper
{
    enum Job : byte
    {
        Dates, Picture, Video
    }

    enum Result : byte
    {
        Done, Bad, Gone
    }

    // ---- in the process with the window ----

    static readonly Lock Gate = new();
    static readonly Dictionary<int, TaskCompletionSource<byte[]>> Waiting = [];
    static readonly SemaphoreSlim Again = new(1);
    static BinaryWriter? _to;
    static int _last;
    /// <summary>Null: the work is done here, as in the unit tests.</summary>
    internal static string? Exe = File.Exists(Paths.Exe) ? Paths.Exe : null;

    /// <summary>Fills in the shooting date and the dimensions, unless the file cannot be opened: then nothing is known yet.</summary>
    public static async Task Fill(MediaItem m)
    {
        try
        {
            using var r = new BinaryReader(new MemoryStream(await Ask(Job.Dates, m.Path, 0)));
            if (r.ReadByte() != (byte)Result.Done)
                return;
            m.Taken = r.ReadInt64() is > 0 and var t ? new DateTime(t) : null;
            if (r.ReadInt32() is > 0 and var w)
                (m.Width, m.Height) = (w, r.ReadInt32());
            m.Read = true;   // at the end: others may be waiting for it
        }
        catch (Exception e) { Paths.LogError("dates", e); }   // all the others still need theirs
    }

    /// <param name="side">The shorter side need not be larger than this.</param>
    /// <returns>Null when the file cannot be decoded.</returns>
    public static Thumb? Make(MediaItem m, int side)
    {
        using var r = new BinaryReader(new MemoryStream(Ask(m.IsVideo ? Job.Video : Job.Picture, m.Path, side).GetAwaiter().GetResult()));
        return (Result)r.ReadByte() switch
        {
            Result.Done => new(r.ReadBytes(r.ReadInt32()), r.ReadInt32(), r.ReadInt32(), r.ReadDouble()),
            Result.Gone => throw new FileNotFoundException(),
            _ => null
        };
    }

    static async Task<byte[]> Ask(Job what, string path, int side)
    {
        if (Exe is not { } exe)
            return Do(what, path, side);
        try
        {
            return await Send(exe, what, path, side);
        }
        catch (EndOfStreamException) { }
        catch (Win32Exception e)
        {
            Paths.LogError("helper", e);
            Exe = null;
            return Do(what, path, side);
        }
        // The process has ended, and one of the files it had is to blame. Now each has to show alone that it was not this one
        await Again.WaitAsync();
        try
        {
            return await Send(exe, what, path, side);
        }
        catch (EndOfStreamException) { return [(byte)Result.Bad]; }
        finally { Again.Release(); }
    }

    static Task<byte[]> Send(string exe, Job what, string path, int side)
    {
        var answer = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (Gate)
        {
            _to ??= Start(exe);
            Waiting[++_last] = answer;
            try
            {
                _to.Write(_last);
                _to.Write((byte)what);
                _to.Write(side);
                // Not as a text: a name may have half a character in it, and a text cannot
                _to.Write(path.Length);
                _to.Write(MemoryMarshal.AsBytes(path.AsSpan()));
                _to.Flush();
            }
            catch (IOException) { }   // it has just ended, and Listen tells everybody
        }
        return answer.Task;
    }

    static BinaryWriter Start(string exe)
    {
        var p = Process.Start(new ProcessStartInfo(exe, ["--helper"])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        })!;
        new Thread(() => Listen(p)) { IsBackground = true, Name = "helper" }.Start();
        return new(new BufferedStream(p.StandardInput.BaseStream));
    }

    static void Listen(Process p)
    {
        try
        {
            using var from = new BinaryReader(new BufferedStream(p.StandardOutput.BaseStream));
            while (true)
            {
                var id = from.ReadInt32();
                var data = new byte[from.ReadInt32()];
                from.BaseStream.ReadExactly(data);
                TaskCompletionSource<byte[]>? answer;
                lock (Gate)
                    Waiting.Remove(id, out answer);
                answer?.SetResult(data);
            }
        }
        catch (IOException) { }
        TaskCompletionSource<byte[]>[] left;
        lock (Gate)
        {
            left = [.. Waiting.Values];
            Waiting.Clear();
            _to = null;
        }
        if (left.Length > 0 && p.WaitForExit(5000))
            Paths.Write("helper", $"ended with {p.ExitCode:X}");
        foreach (var t in left)
            t.SetException(new EndOfStreamException());
    }

    // ---- in the second process ----

    [DllImport("kernel32.dll")] static extern bool SetProcessInformation(nint process, int what, uint[] value, int size);

    static int _busy;
    static long _lastWork = Environment.TickCount64;

    /// <summary>Safelight.exe --helper. The window asks through the pipe, and it asks for no more at once than is good.</summary>
    public static int Run()
    {
        using var me = Process.GetCurrentProcess();
        me.PriorityClass = ProcessPriorityClass.BelowNormal;
        // ProcessPowerThrottling off: Windows keeps a process without a window on the slow cores of the processor
        SetProcessInformation(me.Handle, 4, [1, 1, 0], 12);
        ThreadPool.SetMinThreads(32, 32);
        // Nothing to do for a minute: give the memory back. The window starts the process again when it needs it
        using var rest = new Timer(_ =>
        {
            if (Volatile.Read(ref _busy) == 0 && Environment.TickCount64 - Volatile.Read(ref _lastWork) > 60_000)
                me.Kill();
        }, null, 10_000, 10_000);
        using var from = new BinaryReader(new BufferedStream(Console.OpenStandardInput()));
        using var to = new BinaryWriter(new BufferedStream(Console.OpenStandardOutput()));
        try
        {
            while (true)
            {
                var (id, what, side) = (from.ReadInt32(), (Job)from.ReadByte(), from.ReadInt32());
                var path = new string(MemoryMarshal.Cast<byte, char>(from.ReadBytes(from.ReadInt32() * 2)));
                Interlocked.Increment(ref _busy);
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    Answer(to, id, Do(what, path, side));
                    Volatile.Write(ref _lastWork, Environment.TickCount64);
                    Interlocked.Decrement(ref _busy);
                });
            }
        }
        catch (IOException) { me.Kill(); }   // the window has closed
        return 0;
    }

    static void Answer(BinaryWriter to, int id, byte[] data)
    {
        try
        {
            lock (to)
            {
                to.Write(id);
                to.Write(data.Length);
                to.Write(data);
                to.Flush();
            }
        }
        catch (IOException) { }
    }

    static byte[] Do(Job what, string path, int side)
    {
        using var data = new MemoryStream();
        using var w = new BinaryWriter(data);
        w.Write((byte)Result.Done);
        try
        {
            if (what == Job.Dates)
            {
                var m = new MediaItem { Path = path, Kind = Formats.IsVideo(path) ? MediaKind.Video : MediaKind.Image };
                FillGently(m);
                w.Write(m.Taken?.Ticks ?? 0);
                w.Write(m.Width);
                w.Write(m.Height);
            }
            else if (OfPictureOrVideo(what, path, side) is { } t)
            {
                w.Write(t.Data.Length);
                w.Write(t.Data);
                w.Write(t.Width);
                w.Write(t.Height);
                w.Write(t.Duration);
            }
            else
                return [(byte)Result.Bad];
            return data.ToArray();
        }
        catch (Exception e) { return [(byte)(e is FileNotFoundException or DirectoryNotFoundException ? Result.Gone : Result.Bad)]; }
    }

    static readonly Lock OneDate = new();
    static int _pictures;

    /// <summary>The pictures are on the screen and somebody waits for them, so the dates get only one thread meanwhile.</summary>
    static void FillGently(MediaItem m)
    {
        if (Volatile.Read(ref _pictures) == 0)
            MetaReader.Fill(m);
        else
            lock (OneDate)
                MetaReader.Fill(m);
    }

    static Thumb? OfPictureOrVideo(Job what, string path, int side)
    {
        Interlocked.Increment(ref _pictures);
        try
        {
            return what == Job.Video ? OfVideo(path, side) : OfPicture(path, side);
        }
        finally { Interlocked.Decrement(ref _pictures); }
    }

    static readonly Room Memory = new(Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 8, 400L << 20, 1500L << 20));
    static readonly ConcurrentBag<VideoThumbnailer> Players = [];

    static Thumb OfPicture(string path, int side)
    {
        long taken = 0;
        try
        {
            // Fills a square cell sharply without storing more than needed.
            var image = ImageLoader.Load(path, side * 5 / 2, default, side, n => Memory.Take(taken = n));
            var thumb = new Thumb(ImageLoader.Encode(image.Pixels, image.Width, image.Height), image.FullWidth, image.FullHeight, 0);
            Pixels.Done(image.Pixels);
            return thumb;
        }
        finally
        {
            if (taken > 0)
                Memory.Free(taken);
        }
    }

    static Thumb? OfVideo(string path, int side)
    {
        if (!Players.TryTake(out var player))
            player = new();
        try
        {
            return player.Grab(path, side) is ({ } p, var duration) ? new(ImageLoader.Encode(p.Pixels, p.Width, p.Height), p.FullWidth, p.FullHeight, duration) : null;
        }
        finally { Players.Add(player); }
    }
}
