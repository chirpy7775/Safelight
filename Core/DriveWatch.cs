using System.Runtime.InteropServices;

namespace Safelight.Core;

/// <summary>Windows tells every window when a drive has been connected or removed.</summary>
public sealed class DriveWatch : IDisposable
{
    delegate nint Proc(nint hwnd, uint msg, nint w, nint l, nuint id, nuint data);
    [DllImport("comctl32.dll")] static extern bool SetWindowSubclass(nint hwnd, Proc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] static extern bool RemoveWindowSubclass(nint hwnd, Proc proc, nuint id);
    [DllImport("comctl32.dll")] static extern nint DefSubclassProc(nint hwnd, uint msg, nint w, nint l);

    const uint DeviceChange = 0x219;
    const int Arrived = 0x8000, Gone = 0x8004, Volume = 2;

    readonly nint _hwnd;
    readonly Proc _proc;   // Windows calls it, so it must not be collected

    /// <summary>The drive, such as E:\, and whether it is there now.</summary>
    public event Action<string, bool>? Changed;

    public DriveWatch(nint hwnd)
    {
        (_hwnd, _proc) = (hwnd, On);
        SetWindowSubclass(hwnd, _proc, 1, 0);
    }

    nint On(nint hwnd, uint msg, nint w, nint l, nuint id, nuint data)
    {
        if (msg == DeviceChange && w is Arrived or Gone && l != 0 && Marshal.ReadInt32(l, 4) == Volume)
            foreach (var d in Letters(Marshal.ReadInt32(l, 12)))
                Changed?.Invoke(d, w == Arrived);
        return DefSubclassProc(hwnd, msg, w, l);
    }

    /// <summary>One bit for each letter, A is the lowest.</summary>
    internal static IEnumerable<string> Letters(int mask)
    {
        for (var i = 0; i < 26; i++)
            if ((mask & 1 << i) != 0)
                yield return $"{(char)('A' + i)}:\\";
    }

    public void Dispose() => RemoveWindowSubclass(_hwnd, _proc, 1);
}
