namespace Safelight.Core;

/// <summary>Everything the app writes lives next to the exe, so the folder can be moved anywhere.</summary>
public static class Paths
{
    public static readonly string App = AppContext.BaseDirectory.TrimEnd('\\');
    public static readonly string Exe = System.IO.Path.Combine(App, "Safelight.exe");
    public static readonly string Data = System.IO.Path.Combine(App, "Data");
    public static readonly string Temp = System.IO.Path.Combine(Data, "temp");
    public static readonly string Settings = System.IO.Path.Combine(Data, "settings.json");
    public static readonly string Cache = System.IO.Path.Combine(Data, "cache.db");
    public static readonly string Log = System.IO.Path.Combine(Data, "error.log");

    public static void Ensure() { try { Directory.CreateDirectory(Temp); } catch { } }

    public static void LogError(string where, Exception e)
    {
        try { File.AppendAllText(Log, $"{DateTime.Now:s} [{where}] {e}\r\n"); } catch { }
    }
}
