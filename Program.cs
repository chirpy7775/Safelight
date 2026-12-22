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
