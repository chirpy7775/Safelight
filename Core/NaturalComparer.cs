using System.IO.Enumeration;
using System.Runtime.InteropServices;

namespace Safelight.Core;

/// <summary>The same name order as in Explorer (img2 before img10).</summary>
public sealed class NaturalComparer : IComparer<string>
{
    public static readonly NaturalComparer Instance = new();
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] static extern int StrCmpLogicalW(string a, string b);
    public int Compare(string? a, string? b) => StrCmpLogicalW(a ?? "", b ?? "");
}
