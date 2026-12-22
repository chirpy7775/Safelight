using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Safelight.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Safelight;

public static class Program
{
    // One process per folder with the app: opening the next photo then takes no start-up time.
    static readonly string Id = "Safelight-" + Convert.ToHexString(System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes(Paths.App.ToLowerInvariant() + Environment.UserName)))[..16];
    static Mutex? _mutex;

    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);

    /// <summary>The first picture starts decoding before the interface exists.</summary>
    public static Task<DecodedImage>? Prefetch;
    public static string? PrefetchPath;

    [STAThread]
    static int Main(string[] args)
    {
        if (args is ["--thumbnail", var from, var to, var size]) return Thumbnail(from, to, size);
        if (args is ["--video-thumbnail", var ext, var length, var side]) return VideoThumbnail(ext, long.Parse(length), int.Parse(side));
        var path = args.FirstOrDefault(a => a.Length > 0);
        if (path != null) try { path = Path.GetFullPath(path); } catch { }
        _mutex = new Mutex(true, "Local\\" + Id, out var first);
        if (!first && Send(path ?? "")) return 0;

        Paths.Ensure();
        if (path != null && Formats.IsImage(path) && File.Exists(path))
        {
            PrefetchPath = path;
            Prefetch = Task.Run(() => ImageLoader.Load(path));
        }
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(_ =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            new App(path == null ? [] : [path]);
        });
        return 0;
    }

    /// <summary>Decodes one picture for Explorer and exits without a window. Started by safelight-thumbs.dll.</summary>
    static int Thumbnail(string from, string to, string size)
    {
        try
        {
            var i = ImageLoader.Load(from, Math.Clamp(int.Parse(size), 16, 2560));
            var b = i.Pixels;
            // Explorer expects straight alpha
            for (var k = 0; k < b.Length; k += 4)
            {
                int a = b[k + 3];
                if (a is 0 or 255) continue;
                for (var c = k; c < k + 3; c++) b[c] = (byte)Math.Min(255, b[c] * 255 / a);
            }
            using var f = File.Create(to);
            f.Write(BitConverter.GetBytes(i.Width)); f.Write(BitConverter.GetBytes(i.Height)); f.Write(b);
            return 0;
        }
        catch { return 1; }
    }

    /// <summary>The same for a video that Windows has no decoder for. The file is not given, only its parts on request:
    /// 12 bytes go out (offset, count), 4 bytes and the data come back. Offset -1 means that the picture follows.</summary>
    static int VideoThumbnail(string ext, long length, int side)
    {
        // Explorer waits for the answer: a damaged file must not keep it waiting forever
        using var limit = new Timer(_ => System.Diagnostics.Process.GetCurrentProcess().Kill(), null, 20000, Timeout.Infinite);
        try
        {
            using var output = Console.OpenStandardOutput();
            using var source = new RemoteFile(Console.OpenStandardInput(), output, length);
            using var v = new VideoThumbnailer(exact: true);
            side = Math.Clamp(side, 16, 2560);
            if (v.Grab(source, ext, side) is not { } g) return 1;
            var i = new DecodedImage(g.px, g.w, g.h, g.fw, g.fh);
            var k = (double)side / Math.Max(i.Width, i.Height);
            if (k < 1) i = ThumbService.Shrink(i, k);
            source.Finish([.. BitConverter.GetBytes(i.Width), .. BitConverter.GetBytes(i.Height), .. i.Pixels]);
            return 0;
        }
        catch { return 1; }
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

        void Ask(long offset, int count) { output.Write([.. BitConverter.GetBytes(offset), .. BitConverter.GetBytes(count)]); }

        public override int Read(Span<byte> to)
        {
            lock (_lock)
            {
                if (_done || Position >= length || to.Length == 0) return 0;
                Ask(Position, to.Length);
                output.Flush();
                Span<byte> head = stackalloc byte[4];
                input.ReadExactly(head);
                var n = BitConverter.ToInt32(head);
                if (n < 0 || n > to.Length) throw new IOException();
                input.ReadExactly(to[..n]);
                Position += n;
                return n;
            }
        }
        public void Finish(byte[] picture)
        {
            lock (_lock) { _done = true; Ask(-1, picture.Length); output.Write(picture); output.Flush(); }
        }
        public override int Read(byte[] b, int o, int n) => Read(b.AsSpan(o, n));
        public override long Seek(long at, SeekOrigin from)
        {
            Position = from switch { SeekOrigin.Begin => at, SeekOrigin.Current => Position + at, _ => length + at };
            return Position;
        }
        public override void Flush() { }
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int n) => throw new NotSupportedException();
    }

    static bool Send(string path)
    {
        try
        {
            using var p = new NamedPipeClientStream(".", Id, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            p.Connect(1500);
            AllowSetForegroundWindow(-1);
            p.Write(Encoding.UTF8.GetBytes(path + "\n"));
            p.ReadByte();
            return true;
        }
        catch { return false; }
    }

    public static void Listen(Action<string> open) => Task.Run(async () =>
    {
        while (true)
        {
            try
            {
                using var s = new NamedPipeServerStream(Id, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
                await s.WaitForConnectionAsync();
                using var r = new StreamReader(s, Encoding.UTF8, false, 1024, true);
                var line = await r.ReadLineAsync();
                if (line != null) open(line);
                s.WriteByte(1);
                s.WaitForPipeDrain();
            }
            catch { await Task.Delay(200); }
        }
    });
}
