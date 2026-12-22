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
    static void Main(string[] args)
    {
        var path = args.FirstOrDefault(a => a.Length > 0);
        if (path != null) try { path = Path.GetFullPath(path); } catch { }
        _mutex = new Mutex(true, "Local\\" + Id, out var first);
        if (!first && Send(path ?? "")) return;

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
