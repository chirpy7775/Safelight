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

    public static void Ensure()
    {
        try
        {
            Directory.CreateDirectory(Temp);
        }
        catch { }
    }

    static readonly Lock LogLock = new();

    public static void LogError(string where, Exception e) => Write(where, e.ToString());

    public static void Write(string where, string what)
    {
        lock (LogLock)
            try
            {
                if (new FileInfo(Log) is { Exists: true, Length: > 1 << 20 })
                    File.Move(Log, System.IO.Path.ChangeExtension(Log, "old.log"), true);
                File.AppendAllText(Log, $"{DateTime.Now:s} [{where}] {what}\r\n");
            }
            catch { }
    }

    /// <summary>What was left in the temporary folder by a program that was closed by force.</summary>
    public static void TidyTemp()
    {
        try
        {
            foreach (var f in new DirectoryInfo(Temp).EnumerateFiles())
                if (f.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1))
                    try
                    {
                        f.Delete();
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
