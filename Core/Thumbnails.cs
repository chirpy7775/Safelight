using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Safelight.Core;

/// <summary>
/// Pictures instead of the app icon in Explorer, also in its table view. Optional: only on the switch in Settings.
/// Uses safelight-thumbs.dll next to the app (source: thumbnails/thumbs.c) and only the registry entries of Safelight itself,
/// so it works for the files that open in Safelight by default and replaces nothing of Windows or of other programs.
/// </summary>
public static class Thumbnails
{
    [DllImport("shell32.dll")] static extern void SHChangeNotify(int ev, uint flags, nint a, nint b);

    // The same ids are in thumbnails/thumbs.c
    const string Thumb = "{6B0F2C1E-93D4-4C57-A81D-5E27C4903BF6}", Icon = "{2D7A95B3-41FE-4E08-9C62-B10A7F58D324}";
    const string Classes = @"Software\Classes\", ThumbKey = @"\ShellEx\{e357fccd-a995-4576-b01f-234630154e96}", IconKey = @"\ShellEx\IconHandler";
    // The first one is used after "Open with… → Always", the second one after choosing Safelight in Windows Settings
    const string App = Classes + @"Applications\Safelight.exe", Image = Classes + "Safelight.Image";

    static string Dll => Path.Combine(Paths.App, "safelight-thumbs.dll");

    static string? Read(string key, string? name = null)
    {
        using var k = Registry.CurrentUser.OpenSubKey(key);
        return k?.GetValue(name) as string;
    }
    static void Write(string key, string value)
    {
        using var k = Registry.CurrentUser.CreateSubKey(key);
        k.SetValue(null, value);
    }

    public static bool Available => File.Exists(Dll);
    public static bool Enabled => Read(Classes + @"CLSID\" + Thumb + @"\InprocServer32") != null;

    public static void Set(bool on)
    {
        if (on) Register(); else Unregister();
        SHChangeNotify(0x08000000, 0, 0, 0);
    }

    static void Register()
    {
        foreach (var (id, name) in new[] { (Thumb, "Safelight thumbnails"), (Icon, "Safelight picture icons") })
        {
            Write(Classes + @"CLSID\" + id, name);
            using var s = Registry.CurrentUser.CreateSubKey(Classes + @"CLSID\" + id + @"\InprocServer32");
            s.SetValue(null, Dll); s.SetValue("ThreadingModel", "Apartment");
        }
        Attach(App);
        if (Shell.RegisteredExe != null) Attach(Image);
    }

    static void Attach(string type)
    {
        Write(type + ThumbKey, Thumb);
        Write(type + IconKey, Icon);
        Write(type + @"\DefaultIcon", "%1");   // "ask the handler about every file"
    }

    static void Unregister()
    {
        foreach (var type in new[] { App, Image })
        {
            Registry.CurrentUser.DeleteSubKeyTree(type + ThumbKey, false);
            Registry.CurrentUser.DeleteSubKeyTree(type + IconKey, false);
            Shell.DropIfEmpty(type + @"\ShellEx");
            if (Read(type + @"\DefaultIcon") != "%1") continue;
            if (type == Image) Write(type + @"\DefaultIcon", $"\"{Paths.Exe}\",0");
            else Registry.CurrentUser.DeleteSubKeyTree(type + @"\DefaultIcon", false);
        }
        Shell.DropIfEmpty(App);
        foreach (var id in new[] { Thumb, Icon }) Registry.CurrentUser.DeleteSubKeyTree(Classes + @"CLSID\" + id, false);
    }

    /// <summary>The folder has been moved: point the entries to the new place.</summary>
    public static void FixRegistration()
    {
        try { if (Enabled && Available && !File.Exists(Read(Classes + @"CLSID\" + Thumb + @"\InprocServer32"))) Set(true); } catch { }
    }
}
