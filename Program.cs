using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Safelight.Core;
using Microsoft.Graphics.Canvas;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Safelight;

public static class Program
{
    // One process per folder with the app: opening the next photo then takes no start-up time.
    static readonly string Id = "Safelight-" + Convert.ToHexString(System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes(Paths.App.ToLowerInvariant() + Environment.UserName)))[..16];
    static Mutex? _mutex;

    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);

    /// <summary>The first picture is decoded and sent to the graphics card while the interface is still being built.</summary>
    public static Task<(CanvasBitmap Bmp, DecodedImage Image)>? Prefetch;
    public static string? PrefetchPath;

    /// <summary>The same for a video: a player that is opening it already.</summary>
    static Task<MpvPlayer>? _player;

    public static async Task<MpvPlayer?> TakePlayer(string path)
    {
        if (Interlocked.Exchange(ref _player, null) is not { } t)
            return null;
        try
        {
            var p = await t;
            if (string.Equals(PrefetchPath, path, StringComparison.OrdinalIgnoreCase))
                return p;
            p.Dispose();
        }
        catch (Exception e) { Paths.LogError("mpv", e); }
        finally { VideoCrash.Open(typeof(Program), null); }
        return null;
    }

    /// <summary>What is still being read when the last window closes comes back to nobody. The one from the Windows App SDK ends with an error then.</summary>
    sealed class Ui(DispatcherQueue queue) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => queue.TryEnqueue(() => d(state));
        public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();
        public override SynchronizationContext CreateCopy() => new Ui(queue);
    }

    [STAThread]
    static int Main(string[] args)
    {
        if (args is ["--previews"])
            return Previews();
        if (args is ["--helper"])
            return Helper.Run();
        var path = args.FirstOrDefault(a => a.Length > 0);
        if (path != null)
            try
            {
                path = Path.GetFullPath(path);
            }
            catch { }
        _mutex = new Mutex(true, "Local\\" + Id, out var first);
        if (!first && HandOver(path ?? ""))
            return 0;
        Listen();

        new Thread(ReadAhead) { IsBackground = true }.Start();
        Paths.Ensure();
        VideoCrash.Start();
        if (path != null && Formats.IsImage(path) && File.Exists(path))
        {
            PrefetchPath = path;
            var device = Task.Run(CanvasDevice.GetSharedDevice);
            Prefetch = Task.Run(() =>
            {
                var i = ImageLoader.Load(path);
                return (ImageLoader.Upload(i, device.Result), i with
                {
                    Pixels = []
                });
            });
        }
        else if (path != null && Formats.IsVideo(path) && File.Exists(path))
        {
            PrefetchPath = path;
            VideoCrash.Open(typeof(Program), path);   // until the window has it
            _player = Task.Run(() => new MpvPlayer(1280, 720, path));
        }
        Task.Run(() => Settings.Current);
        new Thread(() =>
        {
            Thread.Sleep(15000);
            Paths.TidyTemp();
            Cache.Tidy();
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal
        }.Start();
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(_ =>
        {
            SynchronizationContext.SetSynchronizationContext(new Ui(DispatcherQueue.GetForCurrentThread()));
            new App(path == null ? [] : [path]);
        });
        VideoCrash.Flush();
        return 0;
    }

    /// <summary>After a restart of Windows the libraries are not in memory yet. Reading them whole is much faster
    /// than the small pieces in which Windows would fetch them.</summary>
    static void ReadAhead()
    {
        var b = new byte[1 << 20];
        foreach (var n in new[]
        {
            "Microsoft.UI.Xaml.dll", "Microsoft.UI.Xaml.Controls.dll", "dwmcorei.dll", "dcompi.dll", "Microsoft.WindowsAppRuntime.dll",
            "Microsoft.Graphics.Canvas.dll", "WinUIEdit.dll", "CoreMessagingXP.dll", "Microsoft.UI.Input.dll", "e_sqlite3.dll",
            "coreclr.dll", "System.Private.CoreLib.dll", "Microsoft.WinUI.dll", "WinRT.Runtime.dll", "Microsoft.InteractiveExperiences.Projection.dll",
            "Microsoft.Graphics.Canvas.Interop.dll", "Safelight.dll", "System.Text.Json.dll", "Microsoft.Windows.SDK.NET.dll"
        })
            try
            {
                using var f = new FileStream(Path.Combine(Paths.App, n), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
                while (f.Read(b) > 0)
                {
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Decodes pictures and videos for Explorer without a window. Started by safelight-thumbs.dll (thumbs.c, "the decoders of Safelight").
    /// A request is 48 bytes: 1 for a video, the side in pixels, the size of the file, its extension. The file is not given, only its parts:
    /// 12 bytes go out (offset, count), 4 bytes and the data come back. Offset -1 means that the picture follows, empty when it cannot be decoded.</summary>
    static int Previews()
    {
        // Explorer waits for the answer: a damaged file must not keep it waiting forever. And nobody needs this process without work
        using var limit = new Timer(_ => System.Diagnostics.Process.GetCurrentProcess().Kill(), null, Timeout.Infinite, Timeout.Infinite);
        try
        {
            using Stream input = Console.OpenStandardInput(), output = Console.OpenStandardOutput();
            var ask = new byte[48];
            while (true)
            {
                limit.Change(5000, Timeout.Infinite);
                if (input.ReadAtLeast(ask, ask.Length, false) < ask.Length)
                    return 0;
                limit.Change(30000, Timeout.Infinite);
                var side = Math.Clamp(BitConverter.ToInt32(ask, 4), 16, 2560);
                var source = new RemoteFile(input, output, BitConverter.ToInt64(ask, 8));
                var ext = Encoding.Unicode.GetString(ask, 16, 32).TrimEnd('\0');
                DecodedImage? i = null;
                try
                {
                    i = BitConverter.ToInt32(ask) == 1 ? VideoPreview(source, ext, side) : PicturePreview(source, ext, side);
                }
                catch (Exception e) { Paths.LogError("preview " + ext, e); }
                source.Finish(i);
            }
        }
        catch { return 1; }
    }

    static DecodedImage PicturePreview(RemoteFile source, string ext, int side)
    {
        var file = new byte[source.Length];
        source.ReadExactly(file);
        var i = ImageLoader.Load("picture" + ext, side, file: file);
        var b = i.Pixels;
        // Explorer expects straight alpha
        for (var k = 0; k < b.Length; k += 4)
        {
            int a = b[k + 3];
            if (a is 0 or 255)
                continue;
            for (var c = k; c < k + 3; c++)
                b[c] = (byte)Math.Min(255, b[c] * 255 / a);
        }
        return i;
    }

    static DecodedImage? VideoPreview(RemoteFile source, string ext, int side)
    {
        using var v = new VideoThumbnailer(exact: true);
        if (v.Grab(source, ext, side)?.Picture is not { } i)
            return null;
        var k = (double)side / Math.Max(i.Width, i.Height);
        int w = Math.Max(1, (int)Math.Round(i.Width * k)), h = Math.Max(1, (int)Math.Round(i.Height * k));
        return k < 1 ? i with
        {
            Pixels = Pixels.Resize(i.Pixels, i.Width, i.Height, w, h),
            Width = w,
            Height = h
        } : i;
    }

    sealed class RemoteFile(Stream input, Stream output, long length) : Stream
    {
        readonly Lock _lock = new();
        bool _done;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get; set; }

        void Ask(long offset, int count)
        {
            output.Write([.. BitConverter.GetBytes(offset), .. BitConverter.GetBytes(count)]);
        }

        public override int Read(Span<byte> to)
        {
            lock (_lock)
            {
                if (_done || Position >= length || to.Length == 0)
                    return 0;
                Ask(Position, to.Length);
                output.Flush();
                Span<byte> head = stackalloc byte[4];
                input.ReadExactly(head);
                var n = BitConverter.ToInt32(head);
                if (n < 0 || n > to.Length)
                    throw new IOException();
                input.ReadExactly(to[..n]);
                Position += n;
                return n;
            }
        }
        public void Finish(DecodedImage? i)
        {
            lock (_lock)
            {
                _done = true;
                Ask(-1, i == null ? 0 : i.Width * i.Height * 4);
                if (i != null)
                    output.Write([.. BitConverter.GetBytes(i.Width), .. BitConverter.GetBytes(i.Height), .. i.Pixels.AsSpan(0, i.Width * i.Height * 4)]);
                output.Flush();
            }
        }
        public override int Read(byte[] b, int o, int n) => Read(b.AsSpan(o, n));
        public override long Seek(long at, SeekOrigin from)
        {
            Position = from switch
            {
                SeekOrigin.Begin => at,
                SeekOrigin.Current => Position + at,
                _ => length + at
            };
            return Position;
        }
        public override void Flush()
        {
        }
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int n) => throw new NotSupportedException();
    }

    /// <summary>Gives the file to the Safelight that is running. Two of them at once would overwrite the settings and
    /// favourites of each other, so this one goes on alone only when the other has gone or does not answer at all.</summary>
    static bool HandOver(string path)
    {
        for (var until = Environment.TickCount64 + 10000; Environment.TickCount64 < until;)
        {
            try
            {
                if (Send(path))
                    return true;
            }
            catch (UnauthorizedAccessException) { return false; }   // that one runs as administrator
            catch (Exception e) when (e is IOException or TimeoutException) { }
            try
            {
                if (_mutex!.WaitOne(100))
                    return false;
            }
            catch (AbandonedMutexException) { return false; }   // it has just closed, and this one takes its place
        }
        return false;
    }

    static bool Send(string path)
    {
        using var p = new NamedPipeClientStream(".", Id, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
        p.Connect(500);
        AllowSetForegroundWindow(-1);
        p.Write(Encoding.UTF8.GetBytes(path + "\n"));
        return p.ReadByte() == 1;
    }

    static readonly Lock Gate = new();
    static List<string>? _early = [];
    static Func<string, bool>? _open;

    /// <summary>Files come from now on, also those that were sent while the interface was still being built.</summary>
    public static void Receive(Func<string, bool> open)
    {
        lock (Gate)
        {
            _open = open;
            foreach (var p in _early!)
                open(p);
            _early = null;
        }
    }

    static bool Take(string path)
    {
        lock (Gate)
        {
            if (_early == null)
                return _open!(path);
            _early.Add(path);
            return true;
        }
    }

    /// <summary>Starts before the interface: at a cold start that one takes seconds, and the second file must not wait for it.</summary>
    static void Listen() => Task.Run(async () =>
    {
        while (true)
        {
            try
            {
                using var s = new NamedPipeServerStream(Id, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
                await s.WaitForConnectionAsync();
                using var r = new StreamReader(s, Encoding.UTF8, false, 1024, true);
                var line = await r.ReadLineAsync();
                s.WriteByte((byte)(line != null && Take(line) ? 1 : 0));
                s.WaitForPipeDrain();
            }
            catch { await Task.Delay(200); }
        }
    });
}
