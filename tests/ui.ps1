# Starts the built app like a user does, presses keys and buttons and looks at the windows.
# Pictures of the windows are left in tests\out. Usage: tests\ui.ps1 [-App folder] [-Only name]
param([string]$App, [string]$Only = '*')
$ErrorActionPreference = 'Stop'
Set-Location "$PSScriptRoot\.."
if (-not $App) { $App = 'dist\Safelight' }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing, System.Windows.Forms
Add-Type -ReferencedAssemblies System.Drawing @'
using System; using System.Drawing; using System.Runtime.InteropServices; using System.Text; using System.Collections.Generic;
public static class Win {
  public delegate bool Each(IntPtr h, IntPtr p);
  [DllImport("user32.dll")] static extern bool EnumWindows(Each e, IntPtr p);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr h, out int pid);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool PostMessageW(IntPtr h, uint m, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, int x, int y, int d, IntPtr e);
  [DllImport("user32.dll")] public static extern void keybd_event(byte key, byte scan, uint f, IntPtr e);
  public struct RECT { public int L, T, R, B; }
  public static List<IntPtr> Of(int pid) { return Of(pid, "WinUIDesktopWin32WindowClass"); }
  // Without a class: all windows, also those of tooltips and menus
  public static List<IntPtr> Of(int pid, string cls) { var l = new List<IntPtr>(); EnumWindows((h, p) => { int q; GetWindowThreadProcessId(h, out q); var c = new StringBuilder(80); GetClassNameW(h, c, 80); if (q == pid && IsWindowVisible(h) && (cls == "" || c.ToString() == cls)) l.Add(h); return true; }, IntPtr.Zero); return l; }
  public static string Title(IntPtr h) { var s = new StringBuilder(300); GetWindowTextW(h, s, 300); return s.ToString(); }
  public static RECT Rect(IntPtr h) { RECT r; GetWindowRect(h, out r); return r; }
  // A picture that Windows cannot open itself: four coloured quarters, not compressed
  public static void Tga(string path, int w, int h) {
    var b = new byte[18 + w * h * 3]; b[2] = 2; b[12] = (byte)w; b[13] = (byte)(w >> 8); b[14] = (byte)h; b[15] = (byte)(h >> 8); b[16] = 24; b[17] = 32;
    for (int y = 0, i = 18; y < h; y++) for (int x = 0; x < w; x++, i += 3) { bool r = x >= w / 2, d = y >= h / 2; b[i] = (byte)(d ? 255 : 0); b[i + 1] = (byte)(r ? 255 : 0); b[i + 2] = (byte)(r == d ? 255 : 0); }
    System.IO.File.WriteAllBytes(path, b);
  }
  [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IShellItemImageFactory { [PreserveSig] int GetImage(long size, int flags, out IntPtr bitmap); }
  [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)] static extern void SHCreateItemFromParsingName(string path, IntPtr ctx, [In] ref Guid id, out IShellItemImageFactory f);
  [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);
  // The thumbnail the way Explorer gets it. Null when there is only an icon
  public static Bitmap Thumbnail(string path, int side) {
    var id = typeof(IShellItemImageFactory).GUID; IShellItemImageFactory f; IntPtr h;
    SHCreateItemFromParsingName(path, IntPtr.Zero, ref id, out f);
    int hr = f.GetImage((long)side << 32 | (uint)side, 8, out h);
    if (hr < 0) { Console.WriteLine("GetImage 0x" + hr.ToString("x8")); return null; }
    var b = Image.FromHbitmap(h); DeleteObject(h); return b;
  }
  [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct Device { public int Size; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Text; public int Flags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key; }
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplayDevicesW(string name, int i, ref Device d, int flags);
  [DllImport("mscms.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool InstallColorProfileW(string machine, string path);
  [DllImport("mscms.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool WcsSetUsePerUserProfiles(string device, uint cls, bool on);
  [DllImport("mscms.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool WcsAssociateColorProfileWithDevice(int scope, string profile, string device);
  [DllImport("mscms.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool WcsSetDefaultColorProfile(int scope, string device, int type, int subtype, int id, string profile);
  // Gives the monitor a colour profile, like the control panel does. The answer tells what went wrong
  public static string Profile(string icc) {
    var a = new Device(); a.Size = Marshal.SizeOf(a);
    for (int i = 0; EnumDisplayDevicesW(null, i, ref a, 0); i++) {
      if ((a.Flags & 4) == 0) continue;
      var m = new Device(); m.Size = Marshal.SizeOf(m);
      if (!EnumDisplayDevicesW(a.Name, 0, ref m, 0)) return "no monitor on " + a.Text;
      string file = System.IO.Path.GetFileName(icc);
      if (!InstallColorProfileW(null, icc)) return "install " + Marshal.GetLastWin32Error();
      if (!WcsSetUsePerUserProfiles(m.Key, 0x6d6e7472, true)) return "per user " + Marshal.GetLastWin32Error();
      if (!WcsAssociateColorProfileWithDevice(1, file, m.Key)) return "associate " + Marshal.GetLastWin32Error();
      return WcsSetDefaultColorProfile(1, m.Key, 0, 4, 0, file) ? "" : "default " + Marshal.GetLastWin32Error();
    }
    return "no display";
  }
  public static Bitmap Shot(IntPtr h) { var r = Rect(h); var b = new Bitmap(r.R - r.L, r.B - r.T); using (var g = Graphics.FromImage(b)) g.CopyFromScreen(r.L, r.T, 0, 0, b.Size); return b; }
}
'@
$out = "$PSScriptRoot\out"
New-Item -ItemType Directory -Force $out | Out-Null
$work = Join-Path ([IO.Path]::GetTempPath()) "safelight-ui"
if (Test-Path $work) { Remove-Item $work -Recurse -Force }
New-Item -ItemType Directory $work | Out-Null
$copy = "$work\app"
Copy-Item $App $copy -Recurse
$exe = "$copy\Safelight.exe"
$pics = "$work\pics"
New-Item -ItemType Directory $pics | Out-Null

$failed = 0
function Wait([scriptblock]$What, [int]$Seconds = 20) {
    $start = [DateTime]::Now
    do {
        $r = & $What
        $took = ([DateTime]::Now - $start).TotalSeconds
        if ($r) { if ($took -gt 4) { Write-Host ("      {0:0.0} s: {1}" -f $took, "$What".Trim()) }; return $r }
        Start-Sleep -Milliseconds 100
    } while ($took -lt $Seconds)
    $null
}
function Check($Ok, [string]$Text) { if (-not $Ok) { throw $Text } }
function Procs { @(Get-Process Safelight -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }) }
function Windows { foreach ($p in Procs) { [Win]::Of($p.Id) } }
# without the helper, which has no window
function Shown { @(Procs | Where-Object { [Win]::Of($_.Id).Count }) }
function Titled([string]$Like) { Wait { Windows | Where-Object { [Win]::Title($_) -like $Like } | Select-Object -First 1 } }
function Shot($h, [string]$Name) { $b = [Win]::Shot($h); $b.Save("$out\$Name.png"); $b }
function Keys($h, [string]$k) { [void][Win]::SetForegroundWindow($h); Start-Sleep -Milliseconds 150; [Windows.Forms.SendKeys]::SendWait($k) }
function Find($h, [string]$Name, [int]$Seconds = 15) {
    $c = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::NameProperty, $Name)
    Wait { [Windows.Automation.AutomationElement]::FromHandle($h).FindFirst('Descendants', $c) } $Seconds
}
# The name may belong to a text inside of the thing: go up to what can be used
function As($e, $Pattern) {
    $p = $null
    while ($e) {
        if ($e.TryGetCurrentPattern($Pattern::Pattern, [ref]$p)) { return $p }
        $e = [Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($e)
    }
    throw "nothing to use as $Pattern"
}
function Quit {
    foreach ($h in @(Windows)) { [void][Win]::PostMessageW($h, 0x10, 0, 0) }
    if (-not (Wait { (Procs).Count -eq 0 } 10)) { Procs | Stop-Process -Force; throw 'the app did not close' }
}
function Test([string]$Name, [scriptblock]$Do) {
    if ($Name -notlike $Only) { return }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $log = "$copy\Data\error.log"
    if (Test-Path "$copy\Data") { Remove-Item "$copy\Data" -Recurse -Force }
    try {
        & $Do
        Quit
        if (Test-Path $log) { throw "error.log: $(Get-Content $log -Raw)" }
        Write-Host ("ok    {0}  {1:0.0} s" -f $Name, $clock.Elapsed.TotalSeconds)
    }
    catch {
        $script:failed++
        Write-Host "FAIL  ${Name}: $_ $($_.ScriptStackTrace)"
        if (Test-Path $log) { Write-Host (Get-Content $log -Raw) }
        foreach ($h in @(Windows)) { try { [void](Shot $h "FAIL $Name") } catch { } }
        Procs | Stop-Process -Force
        Start-Sleep 1
    }
}
function Given([hashtable]$Settings) {
    New-Item -ItemType Directory -Force "$copy\Data" | Out-Null
    $Settings | ConvertTo-Json | Set-Content "$copy\Data\settings.json" -Encoding UTF8
}
# The file is closed again before anything else is done: the app has to write it
function Hearts {
    $r = New-Object IO.StreamReader ([IO.File]::Open("$copy\Data\settings.json", 'Open', 'Read', 'ReadWrite, Delete'))
    try { $text = $r.ReadToEnd() } finally { $r.Dispose() }
    @((ConvertFrom-Json $text).Favorites)
}
function Picture([string]$Path, [string]$Colour, [int]$W = 1600, [int]$H = 1000) {
    $b = New-Object Drawing.Bitmap $W, $H
    $g = [Drawing.Graphics]::FromImage($b); $g.Clear([Drawing.Color]::FromName($Colour)); $g.Dispose()
    $b.Save($Path, [Drawing.Imaging.ImageFormat]::Jpeg); $b.Dispose()
}
# The dates that a camera writes into the file: into a JPEG and into a copy of the clip
function Shoot([string]$Path, [string]$When) {
    $exif = [byte[]](-split 'FF E1 00 48 45 78 69 66 00 00 4D 4D 00 2A 00 00 00 08 00 01 87 69 00 04 00 00 00 01 00 00 00 1A 00 00 00 00 00 01 90 03 00 02 00 00 00 14 00 00 00 2C 00 00 00 00' | ForEach-Object { [Convert]::ToByte($_, 16) })
    $b = [IO.File]::ReadAllBytes($Path)
    [IO.File]::WriteAllBytes($Path, [byte[]]($b[0..1] + $exif + [Text.Encoding]::ASCII.GetBytes(([DateTime]$When).ToString('yyyy:MM:dd HH:mm:ss', [Globalization.CultureInfo]::InvariantCulture) + "`0") + $b[2..($b.Length - 1)]))
}
function Film([string]$Path, [string]$When) {
    $b = [IO.File]::ReadAllBytes($Path)
    $at = [Text.Encoding]::GetEncoding(28591).GetString($b).IndexOf('mvhd', [StringComparison]::Ordinal) + 8
    $n = [long](([DateTime]$When).ToUniversalTime() - [DateTime]'1904-01-01').TotalSeconds
    foreach ($i in 0..3) { $b[$at + $i] = ($n -shr (24 - 8 * $i)) -band 255 }
    [IO.File]::WriteAllBytes($Path, $b)
}
function Middle($h) { $b = [Win]::Shot($h); $c = $b.GetPixel($b.Width / 2, $b.Height * 0.4); $b.Dispose(); $c }
function Is-Now($h, [string]$Colour) { $want = [Drawing.Color]::FromName($Colour); $c = Middle $h; [Math]::Abs($c.R - $want.R) + [Math]::Abs($c.G - $want.G) + [Math]::Abs($c.B - $want.B) -lt 40 }
function Looks($h, [string]$Colour) { Wait { Is-Now $h $Colour } }

$i = 0
foreach ($c in 'Red', 'Blue', 'Yellow', 'Purple', 'Orange') { $i++; Picture "$pics\0$i $c.jpg" $c }
Copy-Item "$PSScriptRoot\samples\clip.mp4" "$pics\09 clip.mp4"

Test 'viewer' {
    Start-Process $exe "`"$pics\01 Red.jpg`""
    $h = Titled '01 Red.jpg'; Check $h 'no window'
    Check (Looks $h 'Red') 'the picture is not on the screen'
    Start-Sleep 1
    Keys $h '{RIGHT}'
    Check (Looks $h 'Blue') 'the next picture did not come'
    [void](Shot $h 'viewer')
}
# Held down, the left button shows the picture one to one at the place under the mouse. The wheel goes to the next file, also then
Test 'magnifier' {
    $dir = "$work\magnifier"
    New-Item -ItemType Directory $dir | Out-Null
    $b = New-Object Drawing.Bitmap 4800, 3000
    $g = [Drawing.Graphics]::FromImage($b); $g.Clear([Drawing.Color]::Yellow)
    $g.FillRectangle([Drawing.Brushes]::Red, 0, 0, 1600, 3000); $g.FillRectangle([Drawing.Brushes]::Blue, 3200, 0, 1600, 3000); $g.Dispose()
    $b.Save("$dir\1 stripes.jpg", [Drawing.Imaging.ImageFormat]::Jpeg)
    $c = New-Object Drawing.Bitmap $b, 1200, 750; $c.Save("$dir\3 small.jpg", [Drawing.Imaging.ImageFormat]::Jpeg); $c.Dispose(); $b.Dispose()
    Picture "$dir\2 Purple.jpg" 'Purple' 4800 3000
    Start-Process $exe "`"$dir\1 stripes.jpg`""
    $h = Titled '1 stripes.jpg'; Check $h 'no window'
    Check (Looks $h 'Yellow') 'the picture is not on the screen'
    Start-Sleep 1
    [void][Win]::SetForegroundWindow($h); $r = [Win]::Rect($h)
    function Mouse([double]$Part, [int]$Do = 1, [int]$Turn = 0) {
        [void][Win]::SetCursorPos($r.L + ($r.R - $r.L) * $Part, $r.T + ($r.B - $r.T) * 0.4)
        [Win]::mouse_event(1, 1, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 150
        if ($Do -ne 1) { [Win]::mouse_event($Do, 0, 0, $Turn, [IntPtr]::Zero); Start-Sleep -Milliseconds 300 }
    }
    try {
        Mouse 0.12 2
        Check (Find $h '100%' 3) 'not one to one'
        Check (Looks $h 'Red') 'not the place under the mouse'
        [void](Shot $h 'magnifier')
        # A hand goes on moving, and a slow machine can lose one step
        Check (Wait { Mouse 0.87; Mouse 0.88; Is-Now $h 'Blue' }) 'the picture does not follow the mouse'
        [Win]::keybd_event(16, 0, 0, [IntPtr]::Zero)
        try { Mouse 0.88 0x800 120 } finally { [Win]::keybd_event(16, 0, 2, [IntPtr]::Zero) }
        Check (Find $h '125%' 3) 'the wheel with Shift does not change the zoom'
        # The next picture is seen at the same place, to compare two shots. A smaller copy is magnified more
        Keys $h '{RIGHT}'; Check (Looks $h 'Purple') 'the next picture did not come'
        Check (Find $h '125%' 3) 'the zoom is lost with the next picture'
        Mouse 0.88 0x800 -120; Check (Looks $h 'Blue') 'the place is lost with the next picture, or the wheel does not go there'
        Check (Find $h '500%' 3) 'the small copy is not as large as the big one'
        Keys $h '{LEFT}{LEFT}'; Check (Looks $h 'Blue') 'the place is lost on the way back'
        Check (Find $h '125%' 3) 'the zoom is lost on the way back'
        Mouse 0.88 4
        Check (Looks $h 'Yellow') 'the whole picture is not back'
        Mouse 0.12 2
        Check (Find $h '100%' 3) 'the zoom of the last time is still there'
    }
    finally { [Win]::mouse_event(4, 0, 0, 0, [IntPtr]::Zero) }
    Start-Sleep -Milliseconds 700
    Mouse 0.5 0x800 -120
    Check (Titled '2 Purple.jpg') 'the wheel does not go to the next picture'
}
# Two or more quick clicks at one place of the window
# A hand moves the mouse a little between the clicks
function Twice($h, [double]$X = 0.5, [double]$Y = 0.5, [int]$Times = 2, [int]$Shake = 0) {
    $r = [Win]::Rect($h); [void][Win]::SetForegroundWindow($h)
    [void][Win]::SetCursorPos($r.L + ($r.R - $r.L) * $X, $r.T + ($r.B - $r.T) * $Y); [Win]::mouse_event(1, 1, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 300
    foreach ($n in 1..$Times) { [Win]::mouse_event(2, 0, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 40; [Win]::mouse_event(4, 0, 0, 0, [IntPtr]::Zero); [Win]::mouse_event(1, $Shake, $Shake, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 60 }
}
function TwiceOn($h, [string]$Name, [int]$Shake = 0, [int]$Times = 2) {
    # The tile, not the line of the same name in the tree on the left
    $c = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::NameProperty, $Name)
    $e = Wait { [Windows.Automation.AutomationElement]::FromHandle($h).FindAll('Descendants', $c) | ForEach-Object { $_.Current.BoundingRectangle } | Where-Object Width -gt 0 | Sort-Object X | Select-Object -Last 1 }
    Check $e "no $Name"
    $r = [Win]::Rect($h)
    Twice $h (($e.X + $e.Width / 2 - $r.L) / ($r.R - $r.L)) (($e.Y + $e.Height / 2 - $r.T) / ($r.B - $r.T)) $Times $Shake
}
# One click shows the picture one to one at the place under the mouse, and there it can be moved. Another click shows the whole one again
Test 'click' {
    $dir = "$work\click"
    New-Item -ItemType Directory $dir | Out-Null
    $b = New-Object Drawing.Bitmap 4800, 3000
    $g = [Drawing.Graphics]::FromImage($b); $g.Clear([Drawing.Color]::Yellow)
    $g.FillRectangle([Drawing.Brushes]::Red, 0, 0, 1600, 3000); $g.FillRectangle([Drawing.Brushes]::Blue, 3200, 0, 1600, 3000); $g.Dispose()
    $b.Save("$dir\1 stripes.jpg", [Drawing.Imaging.ImageFormat]::Jpeg); $b.Dispose()
    Picture "$dir\2 Purple.jpg" 'Purple' 4800 3000
    Start-Process $exe "`"$dir\1 stripes.jpg`""
    $h = Titled '1 stripes.jpg'; Check $h 'no window'
    Check (Looks $h 'Yellow') 'the picture is not on the screen'
    Start-Sleep 1
    [void][Win]::SetForegroundWindow($h); $r = [Win]::Rect($h); $w = $r.R - $r.L; $y = $r.T + ($r.B - $r.T) * 0.4
    function At([double]$Part) { [void][Win]::SetCursorPos($r.L + $w * $Part, $y); [Win]::mouse_event(1, 1, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 150 }
    function Press([int]$Do) { [Win]::mouse_event($Do, 0, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 40 }
    function Whole { (Looks $h 'Yellow') -and (Wait { -not (Find $h '100%' 0) } 3) }
    At 0.12; Press 2; Press 4
    # At once: no waiting for a second click and no animation
    $clock = [Diagnostics.Stopwatch]::StartNew(); while (-not (Is-Now $h 'Red') -and $clock.ElapsedMilliseconds -lt 3000) { }
    Write-Host "      a click zooms after $($clock.ElapsedMilliseconds) ms"
    Check ($clock.ElapsedMilliseconds -lt 220) 'a click takes too long'
    Check (Find $h '100%' 3) 'a click does not zoom'
    Check (Looks $h 'Red') 'not the place under the mouse'
    Start-Sleep 1
    Check (Is-Now $h 'Red') 'the zoom does not stay without the button'
    foreach ($n in 1, 2) {
        At 0.8; Press 2
        try { foreach ($step in 1..12) { [void][Win]::SetCursorPos($r.L + $w * (0.8 - $step * 0.05), $y); [Win]::mouse_event(1, 1, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 20 } } finally { Press 4 }
        Start-Sleep -Milliseconds 700
    }
    Check (Wait { -not (Is-Now $h 'Red') } 3) 'the mouse does not move the picture'
    Check (Find $h '100%' 0) 'moving the picture changes the zoom'
    [void](Shot $h 'click')
    $there = Middle $h
    Keys $h '{RIGHT}'; Check (Looks $h 'Purple') 'the next picture did not come'
    Check (Find $h '100%' 3) 'the zoom is lost with the next picture'
    Keys $h '{LEFT}'; Check (Wait { $c = Middle $h; [Math]::Abs($c.R - $there.R) + [Math]::Abs($c.B - $there.B) -lt 40 } 5) 'the place is lost with the next picture'
    At 0.3; Press 2; Press 4
    Check (Whole) 'another click does not show the whole picture'
    # Two clicks still lead to the folder, also from there
    Start-Sleep 1
    At 0.12; Press 2; Press 4
    Check (Find $h '100%' 3) 'a click does not zoom again'
    Start-Sleep 1
    Twice $h
    Check (Titled 'Safelight') 'a double click does not leave the zoomed picture'
}
Test 'double click' {
    Given @{ StartPage = 'Gallery'; Sources = @($pics) }
    # From Explorer to the folder of the file, also out of the full screen
    Start-Process $exe "`"$pics\02 Blue.jpg`""
    $h = Titled '02 Blue.jpg'; Check $h 'no window'
    Check (Looks $h 'Blue') 'the picture is not on the screen'
    Start-Sleep 1
    Keys $h '{RIGHT}'; Check (Looks $h 'Yellow') 'the next picture did not come'
    Keys $h '{F11}'; Start-Sleep 1
    Twice $h
    Check (Titled 'Safelight') 'a double click does not leave the picture'
    Check (Find $h '05 Orange.jpg') 'the folder is not shown'
    Start-Sleep 2
    [void](Shot $h 'double click')
    Keys $h '{ENTER}'
    Check (Titled '03 Yellow.jpg') 'the file is not selected in the folder'
    Start-Sleep 1
    Twice $h
    Check (Titled 'Safelight') 'a double click does not go back to the folder'
    # In the gallery one click only selects a file, as in the folders. The second one opens it and must not throw out again
    (As (Find $h 'Gallery') ([Windows.Automation.SelectionItemPattern])).Select()
    Start-Sleep 2
    $e = (Find $h '04 Purple.jpg').Current.BoundingRectangle; $r = [Win]::Rect($h)
    [void][Win]::SetForegroundWindow($h); [void][Win]::SetCursorPos($e.X + $e.Width / 2, $e.Y + $e.Height / 2); [Win]::mouse_event(1, 1, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 300
    [Win]::mouse_event(2, 0, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 40; [Win]::mouse_event(4, 0, 0, 0, [IntPtr]::Zero); Start-Sleep 2
    Check ([Win]::Title($h) -eq 'Safelight') 'one click opens the file'
    Twice $h (($e.X + $e.Width / 2 - $r.L) / ($r.R - $r.L)) (($e.Y + $e.Height / 2 - $r.T) / ($r.B - $r.T))
    Check (Titled '04 Purple.jpg') 'the tile does not open'
    Start-Sleep 2
    Check ([Win]::Title($h) -eq '04 Purple.jpg') 'two clicks on a tile open the file and close it again'
    Twice $h
    Check (Titled 'Safelight') 'a double click does not go back to the gallery'
}
Test 'double click on folders and videos' {
    $dir = "$work\clicks"
    New-Item -ItemType Directory "$dir\inner" | Out-Null
    Copy-Item "$pics\01 Red.jpg" "$dir\inner\first.jpg"; Copy-Item "$PSScriptRoot\samples\clip.mp4" "$dir\inner\second.mp4"
    foreach ($list in $false, $true) {
        foreach ($shake in 0, 1, 3) {
            Given @{ StartPage = 'Folders'; LastFolder = $dir; FolderList = $list; FolderTile = 200 }
            Start-Process $exe
            $h = Titled 'Safelight'; Check $h 'no window'
            Start-Sleep 1
            TwiceOn $h 'inner' $shake
            Check (Find $h 'first.jpg') "two clicks do not open the folder: list $list, the mouse moves by $shake"
            if ($shake -lt 3) { Quit; continue }
            TwiceOn $h 'second.mp4' $shake
            Check (Titled 'second.mp4') 'the video does not open'
            Start-Sleep 2
            Check ([Win]::Title($h) -eq 'second.mp4') 'two clicks open the video and close it again'
            Twice $h 0.5 0.4 2 $shake
            Check (Titled 'Safelight') 'a double click on the video does not go back to the folder'
            Check (Find $h 'first.jpg') 'the folder is not shown'
            Quit
        }
    }
}
function Percent($h) {
    $text = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Text)
    [Windows.Automation.AutomationElement]::FromHandle($h).FindAll('Descendants', $text) | ForEach-Object { $_.Current.Name } | Where-Object { $_ -match '^\d+%$' } | Select-Object -First 1
}
Test 'triple click' {
    Given @{ ShowFilmstrip = $false; AutoplayVideo = $false }
    $screen = [Windows.Forms.Screen]::PrimaryScreen.Bounds
    function Full([bool]$Want) { Wait { $r = [Win]::Rect($h); (($r.R - $r.L -eq $screen.Width) -and ($r.B - $r.T -eq $screen.Height)) -eq $Want } 4 }
    foreach ($file in "$pics\02 Blue.jpg", "$PSScriptRoot\samples\anim.webp", "$pics\09 clip.mp4") {
        $name = Split-Path $file -Leaf
        Start-Process $exe "`"$file`""
        $h = Titled $name; Check $h "no window with $name"
        Start-Sleep 3
        Check (Full $false) "$name is in full screen from the start"
        $zoom = Percent $h
        foreach ($want in $true, $false) {
            Twice $h 0.5 0.5 3
            Check (Full $want) "${name}: three clicks, and the full screen is not $want"
            Start-Sleep 1
            Check (Full $want) "${name}: the full screen does not stay $want"
            Check ([Win]::Title($h) -eq $name) "three clicks leave $name"
        }
        Check ((Percent $h) -eq $zoom) "${name}: the zoom was $zoom, after three clicks it is $(Percent $h)"
        Quit
    }
}
Test 'properties' {
    Start-Process $exe "`"$pics\01 Red.jpg`""
    $h = Titled '01 Red.jpg'; Check $h 'no window'
    $e = Find $h 'More'; Check $e 'no menu button'
    (As $e ([Windows.Automation.InvokePattern])).Invoke()
    # The menu is a window of its own
    $any = [Windows.Automation.AutomationElement]
    $mine = New-Object Windows.Automation.PropertyCondition($any::ProcessIdProperty, (Shown)[0].Id)
    $item = New-Object Windows.Automation.PropertyCondition($any::NameProperty, 'Properties')
    $e = Wait { foreach ($w in $any::RootElement.FindAll('Children', $mine)) { $w.FindFirst('Descendants', $item) } }
    Check $e 'no such line in the menu'
    (As $e ([Windows.Automation.InvokePattern])).Invoke()
    $w = Wait { [Win]::Of((Shown)[0].Id, '#32770') } 10; Check $w 'Windows has not shown the properties'
    [void][Win]::PostMessageW(@($w)[0], 0x10, 0, 0)
    Start-Sleep 1
}
Test 'video' {
    Given @{ Theme = 'Light'; ShowFilmstrip = $false; LoopVideo = $true }
    Start-Process $exe "`"$pics\09 clip.mp4`""
    $h = Titled '09 clip.mp4'; Check $h 'no window'
    Start-Sleep 4
    [void][Win]::SetForegroundWindow($h)
    $r = [Win]::Rect($h)
    # The controls are a light plate above the bottom of the window
    function Plate { $b = [Win]::Shot($h); $c = $b.GetPixel($b.Width / 2 - 150, $b.Height - 105); $b.Dispose(); $c.R -gt 235 -and $c.G -gt 235 -and $c.B -gt 235 }
    function Click { [Win]::mouse_event(2, 0, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 40; [Win]::mouse_event(4, 0, 0, 0, [IntPtr]::Zero) }
    foreach ($i in 0, 9) { [void][Win]::SetCursorPos(($r.L + $r.R) / 2 + $i, ($r.T + $r.B) / 2); [Win]::mouse_event(1, 1, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 100 }
    Check (Wait { Plate } 3) 'the mouse does not show the controls'
    [void](Shot $h 'video')
    Start-Sleep 1   # a click together with the movement that brings the controls only shows them
    Click; Check (Wait { -not (Plate) } 2) 'a click does not hide the controls'
    Start-Sleep 1
    Click; Check (Wait { Plate } 2) 'the next click does not show them'
    $id = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::AutomationIdProperty, 'PosText')
    $time = [Windows.Automation.AutomationElement]::FromHandle($h).FindFirst('Descendants', $id); $was = $time.Current.Name
    Check (Wait { $time.Current.Name -ne $was } 3) 'a click has paused the video'
}
Test 'gallery' {
    Given @{ Sources = @($pics); StartPage = 'Gallery' }
    Start-Process $exe
    $h = Titled 'Safelight'; Check $h 'no window'
    Check (Find $h '01 Red.jpg') 'no tile'
    Start-Sleep 3
    [void](Shot $h 'gallery')
}

Test 'several at once' {
    # Nothing is running and nothing is in the cache: all of them race for the first place
    $names = '01 Red.jpg', '02 Blue.jpg', '03 Yellow.jpg', '04 Purple.jpg', '05 Orange.jpg'
    foreach ($n in $names) { Start-Process $exe "`"$pics\$n`"" }
    foreach ($n in $names) { Check (Titled $n) "no window for $n" }
    Check (Wait { (Shown).Count -eq 1 }) "$((Shown).Count) processes"
}
Test 'animation' {
    Copy-Item "$PSScriptRoot\samples\anim.webp" "$work\anim.webp"
    Start-Process $exe "`"$work\anim.webp`""
    $h = Titled 'anim.webp'; Check $h 'no window'
    foreach ($c in 'Red', 'Blue', 'Red', 'Blue') { Check (Looks $h $c) "it does not come to $c" }
}
Test 'folders' {
    $dir = "$work\folders"
    New-Item -ItemType Directory "$dir\alpha", "$dir\beta" | Out-Null
    Copy-Item "$pics\01 Red.jpg" "$dir\alpha\inside.jpg"
    Copy-Item "$pics\02 Blue.jpg" "$dir\blue.jpg"
    Copy-Item "$pics\03 Yellow.jpg" "$dir\yellow.jpg"
    Given @{ StartPage = 'Folders'; LastFolder = $dir; Favorites = @("$dir\alpha\inside.jpg", "$dir\blue.jpg") }
    Start-Process $exe
    $h = Titled 'Safelight'; Check $h 'no window'
    Check (Find $h 'yellow.jpg') 'no tile'
    Check (Find $h '2 photos') 'the number of files is not shown'
    Start-Sleep 2
    [void](Shot $h 'folders')

    # The heart of a file goes along when its folder is renamed
    Keys $h '{HOME}'; Keys $h '{F2}'
    Start-Sleep 1
    Keys $h '^a'; Keys $h 'renamed{ENTER}'
    Check (Wait { Test-Path "$dir\renamed\inside.jpg" }) 'the folder is not renamed'
    Check (Wait { (Hearts) -contains "$dir\renamed\inside.jpg" }) "hearts: $(Hearts)"
    Check (Find $h 'renamed') 'the new name is not shown'

    # Cut and paste into another folder: beta, renamed, blue, yellow
    Start-Sleep 1
    Keys $h '{HOME}'; Keys $h '{RIGHT}'; Keys $h '{RIGHT}'; Keys $h '^x'
    Check (Find $h 'Cut: 1') 'nothing is cut'
    Keys $h '{HOME}'; Keys $h '{ENTER}'
    Check (Wait { -not (Find $h 'yellow.jpg' 0) }) 'the folder did not open'
    Start-Sleep 1
    Keys $h '^v'
    Check (Wait { (Test-Path "$dir\beta\blue.jpg") -and -not (Test-Path "$dir\blue.jpg") }) 'the file is not moved'
    Check (Wait { (Hearts) -contains "$dir\beta\blue.jpg" }) "hearts: $(Hearts)"
    Check (Find $h 'blue.jpg') 'the moved file is not shown'

    # A file from another program appears by itself
    Copy-Item "$pics\04 Purple.jpg" "$dir\beta\purple.jpg"
    Check (Find $h 'purple.jpg') 'the new file did not appear'
    [void](Shot $h 'folders moved')
}
Test 'list' {
    $dir = "$work\list"
    New-Item -ItemType Directory "$dir\inside" | Out-Null
    foreach ($n in 1..60) { Picture ("$dir\{0:00}.jpg" -f $n) 'Red' (200 + 10 * $n) 300 }
    Given @{ StartPage = 'Folders'; LastFolder = $dir; FolderList = $true }
    Start-Process $exe
    $h = Titled 'Safelight'; Check $h 'no window'
    # It can be found a moment before it has got its place
    function Line([string]$Name) { Wait { $q = (Find $h $Name).Current.BoundingRectangle; if (-not $q.IsEmpty -and $q.Width -gt 0) { $q } } }
    $a = Line '01.jpg'; $b = Line '02.jpg'
    Check ($a.X -eq $b.X -and $a.Width -gt 5 * $a.Height -and $b.Y -eq $a.Y + $a.Height) "not a list: $a, $b"
    Check (Find $h 'JPG') 'no type'
    Start-Sleep 2
    [void](Shot $h 'list')

    # One click of the wheel is three lines, and the list does not glide on
    [void][Win]::SetForegroundWindow($h)
    [void][Win]::SetCursorPos($a.X + 200, $a.Y + $a.Height * 2.5); Start-Sleep -Milliseconds 300
    $was = (Line '09.jpg').Y
    [Win]::mouse_event(0x800, 0, 0, -120, [IntPtr]::Zero)
    Check (Wait { (Line '09.jpg').Y -eq $was - 3 * $a.Height } 3) "moved by $($was - (Line '09.jpg').Y), a line is $($a.Height)"
    Start-Sleep -Milliseconds 500
    Check ((Line '09.jpg').Y -eq $was - 3 * $a.Height) 'it goes on moving'

    # The largest first, folders stay on top
    (As (Find $h 'Size') ([Windows.Automation.InvokePattern])).Invoke()
    Check (Wait { (Line '60.jpg').Y -eq (Line 'inside').Y + $a.Height } 5) 'not sorted by size'
    (As (Find $h 'List') ([Windows.Automation.TogglePattern])).Toggle()
    Check (Wait { (Line '60.jpg').Height -gt 2 * $a.Height } 5) 'the tiles are not back'
}
function SideFolders {
    # The temporary folder is inside of a hidden folder, and the tree does not show it
    $script:dir = "$out\sidebar"
    if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
    New-Item -ItemType Directory "$dir\one", "$dir\two", "$dir\zero" | Out-Null
    Copy-Item "$pics\01 Red.jpg", "$pics\02 Blue.jpg" "$dir\one"
    Copy-Item "$pics\03 Yellow.jpg", "$pics\04 Purple.jpg", "$pics\05 Orange.jpg" "$dir\two"
}
function Label($h, [string]$Name) {
    $c = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Text)
    $e = Find $h $Name; Check $e "no $Name"
    $e.FindAll('Subtree', $c) | Where-Object { $_.Current.Name -eq $Name } | Select-Object -First 1
}
# On the name, because the arrow of a folder can be in the middle of its line, or so many pixels to the left of the name
function Click($h, [string]$Name, [int]$Left = 0) {
    $e = Label $h $Name; Start-Sleep -Milliseconds 700
    $e = Label $h $Name; Check $e "no text $Name"
    if ($e.Current.BoundingRectangle.IsEmpty) { (As $e ([Windows.Automation.ScrollItemPattern])).ScrollIntoView(); Start-Sleep -Milliseconds 500; $e = Label $h $Name }   # a small screen
    $r = $e.Current.BoundingRectangle; Check (-not $r.IsEmpty) "$Name is out of sight"
    $x = if ($Left) { $r.X - $Left } else { $r.X + $r.Width / 2 }
    [void][Win]::SetForegroundWindow($h); [void][Win]::SetCursorPos($x, $r.Y + $r.Height / 2); [Win]::mouse_event(1, 1, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 150
    [Win]::mouse_event(2, 0, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 40; [Win]::mouse_event(4, 0, 0, 0, [IntPtr]::Zero)
}
Test 'sidebar' {
    SideFolders
    Given @{ SideShows = 1; ShowFilmstrip = $false }   # in the filmstrip the files have the same names
    Start-Process $exe "`"$dir\one\01 Red.jpg`""
    $h = Titled '01 Red.jpg'; Check $h 'no window'
    Check (Looks $h 'Red') 'the picture is not on the screen'
    Keys $h 'b'
    Click $h '02 Blue.jpg'
    Check (Titled '02 Blue.jpg') 'a click on a file does not open it'
    [void](Shot $h 'sidebar')
    Click $h 'two'
    Check (Titled '03 Yellow.jpg') 'a click on a folder does not open its first file'
    Click $h '05 Orange.jpg'
    Check (Titled '05 Orange.jpg') 'the files are not in their folder'
    Keys $h '{LEFT}'
    Check (Titled '04 Purple.jpg') 'the arrow key does not go through this folder'
    Click $h '01 Red.jpg'
    Check (Titled '01 Red.jpg') 'a file of another folder does not open'
    Keys $h '{RIGHT}'
    Check (Titled '02 Blue.jpg') 'the arrow key does not go through the other folder'
    Click $h 'zero'
    Check (Find $h 'No photos or videos here') 'nothing is said about an empty folder'
    Check (Titled 'zero') 'the old file is still open'
    Click $h 'two'
    Check (Titled '03 Yellow.jpg') 'there is no way back from an empty folder'
    Click $h 'two'
    Check (Wait { -not (Find $h '04 Purple.jpg' 0) } 5) 'the folder does not close'
    Keys $h '{RIGHT}'
    Check (Titled '04 Purple.jpg') 'closing the folder has changed what is open'
    Keys $h 'b'
    Check (Wait { -not (Find $h 'two' 0) } 5) 'the sidebar does not close'
    Quit
    Remove-Item $dir -Recurse -Force
}
# A letter for a folder comes and goes like a drive that is plugged in
Test 'drives' {
    $z = [char[]]'ZYXWVUTS' | Where-Object { -not (Test-Path "${_}:\") } | Select-Object -First 1
    $dir = "$work\drives"
    New-Item -ItemType Directory "$dir\closed", "$dir\disk" | Out-Null
    Copy-Item "$pics\01 Red.jpg" "$dir\disk\on the disk.jpg"; Copy-Item "$pics\02 Blue.jpg" "$dir\blue.jpg"
    Given @{ StartPage = 'Folders'; LastFolder = $dir }
    Start-Process $exe
    $h = Titled 'Safelight'; Check $h 'no window'
    Check (Find $h 'blue.jpg') 'no tile'
    $text = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Text)
    # The drives are at the end, and in a small window the tree has to be scrolled there
    function Line {
        $r = [Win]::Rect($h); [void][Win]::SetCursorPos($r.L + 200, $r.T + 220); [Win]::mouse_event(0x800, 0, 0, -12000, [IntPtr]::Zero); Start-Sleep -Milliseconds 200
        [Windows.Automation.AutomationElement]::FromHandle($h).FindAll('Descendants', $text) | Where-Object { $_.Current.Name -like "*(${z}:)" } | Select-Object -First 1
    }
    Check (-not (Line)) 'the drive is there already'
    subst "${z}:" "$dir\disk"
    try {
        $line = Wait { Line }; Check $line 'the new drive is not in the tree'
        Click $h $line.Current.Name
        Check (Find $h 'on the disk.jpg') 'the drive does not open'
        Check (Wait { -not (Find $h 'blue.jpg' 0) } 5) 'the files of the last folder are still there'
        [void](Shot $h 'drives')
    }
    finally { subst "${z}:" /D }
    Check (Find $h 'The folder is not available') 'nothing is said about a drive that is gone'
    Check (Wait { -not (Line) } 5) 'the drive is still in the tree'
    Check (-not (Find $h 'on the disk.jpg' 0)) 'its files are still there'
    Quit

    # A folder that must not be read is not just an empty one
    icacls "$dir\closed" /deny "${env:USERNAME}:(RD)" | Out-Null
    try {
        Given @{ StartPage = 'Folders'; LastFolder = "$dir\closed" }
        Start-Process $exe
        $h = Titled 'Safelight'; Check $h 'no window'
        Check (Find $h 'Windows does not allow this folder to be opened') 'nothing is said about a folder that must not be read'
    }
    finally { icacls "$dir\closed" /remove:d $env:USERNAME | Out-Null }
}
Test 'divided sidebar' {
    SideFolders
    Given @{ SideShows = 2 }
    Start-Process $exe "`"$dir\one\01 Red.jpg`""
    $h = Titled '01 Red.jpg'; Check $h 'no window'
    Check (Looks $h 'Red') 'the picture is not on the screen'
    Keys $h 'b'
    Check (Find $h '2 photos') 'the sidebar is not open'
    Click $h '02 Blue.jpg'
    Check (Titled '02 Blue.jpg') 'a click on a file does not open it'
    [void](Shot $h 'divided sidebar')
    Click $h 'two'
    Check (Titled '03 Yellow.jpg') 'a click on a folder does not open its first file'
    Check (Find $h '3 photos') 'the files of the other folder are not there'
    Keys $h '{RIGHT}'
    Check (Titled '04 Purple.jpg') 'the arrow key does not work after that'
    Click $h 'zero' 44   # where the arrow would be if the folder had subfolders
    Check (Find $h 'No photos or videos here') 'nothing is said about an empty folder'
    Check (Titled 'zero') 'the old file is still open'
    Click $h 'one'
    Check (Titled '01 Red.jpg') 'there is no way back from an empty folder'
    Keys $h 'b'
    Check (Wait { -not (Find $h '2 photos' 0) }) 'the sidebar does not close'
    Quit
    Remove-Item $dir -Recurse -Force
}
# The switch above the folders
function Gone($h, [string]$Name) { Wait { -not (Find $h $Name 0) } 5 }
function Subfolders($h) { (As (Find $h 'Include subfolders') ([Windows.Automation.TogglePattern])).Toggle() }
function Nested {
    SideFolders
    New-Item -ItemType Directory "$dir\two\deep" | Out-Null
    Copy-Item "$pics\02 Blue.jpg" "$dir\two\deep\06 deep.jpg"
    $day = 1; foreach ($n in 'one\01 Red.jpg', 'two\deep\06 deep.jpg', 'one\02 Blue.jpg', 'two\03 Yellow.jpg', 'two\04 Purple.jpg', 'two\05 Orange.jpg') { (Get-Item "$dir\$n").LastWriteTime = "2026-01-0$day"; $day++ }
}
Test 'subfolders' {
    Nested
    Given @{ SideShows = 1; ShowFilmstrip = $false; ShowSidebar = $true }
    Start-Process $exe "`"$dir\two\03 Yellow.jpg`""
    $h = Titled '03 Yellow.jpg'; Check $h 'no window'
    Check (Looks $h 'Yellow') 'the picture is not on the screen'
    Check (Find $h '05 Orange.jpg') 'the sidebar is not open'
    Subfolders $h
    Start-Sleep 1
    Keys $h '{LEFT}'
    Check (Titled '06 deep.jpg') 'the file in the subfolder does not come before those of the folder'
    Check (Looks $h 'Blue') 'and it is not on the screen'
    [void](Shot $h 'subfolders')
    # The folder above: the file that is open is in it and stays
    Click $h 'sidebar'
    Start-Sleep 1
    Check ([Win]::Title($h) -eq '06 deep.jpg') 'the file of the chosen folder does not stay'
    Keys $h '{LEFT}'; Check (Titled '02 Blue.jpg') 'the files of the folder before are missing'
    Keys $h '{HOME}'; Check (Titled '01 Red.jpg') 'it does not begin with the first folder'
    Keys $h '{END}'; Check (Titled '05 Orange.jpg') 'it does not end with the last folder'
    # Back to the page with the folders: all of them are there too
    Start-Sleep 1
    Twice $h 0.7
    Check (Titled 'Safelight') 'a double click does not leave the picture'
    Check (Find $h '05 Orange.jpg') 'the files of the subfolders are not shown'
    Start-Sleep 1
    Keys $h '{ENTER}'
    Check (Titled '05 Orange.jpg') 'the file is not selected'
    Keys $h '{RIGHT}'
    Check (Titled '04 Purple.jpg') 'the order is not that of the page'
    # Without them again
    Check (Find $h 'one') 'the sidebar is not there'
    Subfolders $h
    Start-Sleep 1
    Keys $h '{HOME}'; Check (Titled '03 Yellow.jpg') 'the subfolders are still there'
    Quit
    Remove-Item $dir -Recurse -Force
}
Test 'the folder behind a photo' {
    # It is not read while the photo is open. What has changed meanwhile must be right as soon as it is seen again
    Nested
    (Get-Item "$dir\two\deep\06 deep.jpg").LastWriteTime = '2026-01-08'   # the newest is at the top, also on a small screen
    Given @{ StartPage = 'Folders'; LastFolder = "$dir\two"; ConfirmDelete = $false; ShowFilmstrip = $false; FolderPreview = $false; FolderTile = 100 }
    Start-Process $exe
    $h = Titled 'Safelight'; Check $h 'no window'
    Check (Find $h '05 Orange.jpg') 'the folder is not shown'
    Subfolders $h
    Check (Find $h '06 deep.jpg') 'the files of the subfolder are not shown'
    Start-Sleep 1
    TwiceOn $h '06 deep.jpg'
    Check (Titled '06 deep.jpg') 'the photo does not open'
    Start-Sleep 1
    Keys $h '{DELETE}'
    Check (Wait { -not (Test-Path "$dir\two\deep\06 deep.jpg") } 8) 'the photo is not deleted'
    Copy-Item "$pics\01 Red.jpg" "$dir\two\07 new.jpg"
    Start-Sleep 2
    Twice $h 0.5 0.4
    Check (Titled 'Safelight') 'a double click does not leave the picture'
    Check (Find $h '07 new.jpg') 'the new file is not shown'
    Check (Gone $h '06 deep.jpg') 'the deleted file is still shown'
    Check (Find $h '05 Orange.jpg' 0) 'the other files are not shown'
    Quit
    Remove-Item $dir -Recurse -Force
}
Test 'subfolders in the divided sidebar' {
    Nested
    Given @{ SideShows = 2; ShowFilmstrip = $false; ShowSidebar = $true }
    Start-Process $exe "`"$dir\two\03 Yellow.jpg`""
    $h = Titled '03 Yellow.jpg'; Check $h 'no window'
    Check (Find $h '3 photos') 'the sidebar is not open'
    Subfolders $h
    Check (Find $h '4 photos') 'the files of the subfolders are not there'
    Check ([Win]::Title($h) -eq '03 Yellow.jpg') 'the file does not stay'
    Start-Sleep 1
    Keys $h '{RIGHT}'; Check (Titled '06 deep.jpg') 'they are not listed by date'
    [void](Shot $h 'subfolders in the divided sidebar')
    Click $h 'one'
    Check (Find $h '2 photos') 'the files of the other folder are not there'
    Click $h 'two'
    Check (Find $h '4 photos') 'the subfolders do not come with the next folder'
    Check (Titled '05 Orange.jpg') 'it does not begin with the newest file'
    Subfolders $h
    Check (Find $h '3 photos') 'the files are not those of one folder'
    Check ([Win]::Title($h) -eq '05 Orange.jpg') 'the file has changed'
    Quit
    Remove-Item $dir -Recurse -Force
}
# Deleted files go to a folder in the root of the same drive and have the same way there
Test 'own trash' {
    $z = [char[]]'ZYXWVUTS' | Where-Object { -not (Test-Path "${_}:\") } | Select-Object -First 1
    $dir = "$work\own trash"
    New-Item -ItemType Directory "$dir\DOC\Camera\inner" | Out-Null
    foreach ($n in '01 Red', '02 Blue', '03 Yellow', '04 Purple') { Copy-Item "$pics\$n.jpg" "$dir\DOC\Camera" }
    Copy-Item "$pics\05 Orange.jpg" "$dir\DOC\Camera\inner"
    subst "${z}:" $dir
    try {
        $there = "${z}:\DOC\Camera"; $trash = "${z}:\Safelight Trash\DOC\Camera"
        Given @{ StartPage = 'Folders'; LastFolder = $there; OwnTrash = $true }
        Start-Process $exe
        $h = Titled 'Safelight'; Check $h 'no window'
        Check (Find $h '01 Red.jpg') 'no tile'
        Start-Sleep 1
        # A file
        Keys $h '{HOME}'; Keys $h '{RIGHT}'; Keys $h '{DEL}'
        Check (Find $h ('The files will be moved to ' + [char]0x201C + "${z}:\Safelight Trash" + [char]0x201D + '.')) 'it is not said where the file goes'
        [void](Shot $h 'own trash question')
        Keys $h '{ENTER}'
        Check (Wait { (Test-Path "$trash\01 Red.jpg") -and -not (Test-Path "$there\01 Red.jpg") }) 'the file is not moved'
        Check (Gone $h '01 Red.jpg') 'the tile is still there'
        # The one in the viewer
        Start-Sleep 1
        Keys $h '{HOME}'; Keys $h '{RIGHT}'; Keys $h '{ENTER}'
        Check (Titled '02 Blue.jpg') 'the file does not open'
        Check (Looks $h 'Blue') 'the picture is not on the screen'
        Keys $h '{DEL}'; Check (Find $h 'Delete this file?') 'no question'; Start-Sleep 1
        Keys $h '{ENTER}'
        Check (Titled '03 Yellow.jpg') 'the next picture did not come'
        Check (Wait { (Test-Path "$trash\02 Blue.jpg") -and -not (Test-Path "$there\02 Blue.jpg") }) 'the file is not moved out of the viewer'
        Keys $h '{ESC}'
        Check (Titled 'Safelight') 'the viewer does not close'
        # A whole folder
        Start-Sleep 1
        Keys $h '{HOME}'; Keys $h '{DEL}'
        Check (Find $h ('Delete ' + [char]0x201C + 'inner' + [char]0x201D + '?')) 'no question about the folder'; Start-Sleep 1
        Keys $h '{ENTER}'
        Check (Wait { (Test-Path "$trash\inner\05 Orange.jpg") -and -not (Test-Path "$there\inner") }) 'the folder is not moved'
        # It is an ordinary folder, but not one of the subfolders of the drive
        Start-Sleep 1
        Keys $h '{BACKSPACE}'; Check (Find $h 'Camera') 'not one level up'; Start-Sleep 1
        Keys $h '{BACKSPACE}'
        Check (Wait { @([Windows.Automation.AutomationElement]::FromHandle($h).FindAll('Descendants', (New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::NameProperty, 'Safelight Trash')))).Count -ge 2 }) 'the folder is not in the tree and among the tiles'
        Start-Sleep 1
        [void](Shot $h 'own trash')
        Subfolders $h
        Check (Find $h '2 photos') 'deleted files are shown with the subfolders'
        Subfolders $h; Start-Sleep 2
        TwiceOn $h 'Safelight Trash'
        Check (Find $h 'DOC') 'the folder does not open'
        Subfolders $h
        Check (Find $h '3 photos') 'the deleted files are not shown in their own folder'
        # Out of it only the Recycle Bin remains
        Start-Sleep 1
        TwiceOn $h '01 Red.jpg' 0 1
        Keys $h '{DEL}'
        Check (Find $h 'The files will be moved to the Recycle Bin.') 'from the folder a file does not go to the Recycle Bin'
        Keys $h '{ESC}'
        Check ((Get-ChildItem "${z}:\Safelight Trash" -Recurse -File).Count -eq 3) 'a file is gone'
        Quit
    }
    finally { subst "${z}:" /D }
}
Test 'only folders' {
    Nested
    Given @{ ShowFilmstrip = $false; ShowSidebar = $true }
    Start-Process $exe "`"$dir\one\01 Red.jpg`""
    $h = Titled '01 Red.jpg'; Check $h 'no window'
    Check (Find $h 'two') 'the sidebar is not open'
    Start-Sleep 1
    Check (Gone $h '02 Blue.jpg') 'there are files in the sidebar'
    Click $h 'two'
    Check (Titled '03 Yellow.jpg') 'a click on a folder does not open its first file'
    Keys $h '{RIGHT}'; Check (Titled '04 Purple.jpg') 'the arrow key does not go through this folder'
    Click $h 'zero'
    Check (Find $h 'No photos or videos here') 'nothing is said about an empty folder'
    Click $h 'two'
    Check (Titled '03 Yellow.jpg') 'there is no way back from an empty folder'
    # All of its subfolders too, in the order of the page with the folders
    Subfolders $h
    Start-Sleep 1
    Check ([Win]::Title($h) -eq '03 Yellow.jpg') 'the file does not stay'
    Keys $h '{END}'; Check (Titled '06 deep.jpg') 'the file in the subfolder is missing'
    Check (Looks $h 'Blue') 'and it is not on the screen'
    Click $h 'sidebar'
    Start-Sleep 1
    Check ([Win]::Title($h) -eq '06 deep.jpg') 'the file of the chosen folder does not stay'
    Keys $h '{END}'; Check (Titled '01 Red.jpg') 'the oldest file is not the last one'
    Keys $h '{HOME}'; Check (Titled '05 Orange.jpg') 'the newest file is not the first one'
    Check (Gone $h '04 Purple.jpg') 'there are files in the sidebar with the subfolders'
    [void](Shot $h 'only folders')
    Click $h 'one'
    Check (Titled '02 Blue.jpg') 'the newest file of another folder does not open'
    Click $h 'sidebar'
    Start-Sleep 1
    Twice $h 0.7
    Check (Titled 'Safelight') 'a double click does not leave the picture'
    Check (Find $h '02 Blue.jpg') 'the files of the subfolders are not shown'
    Start-Sleep 1
    Keys $h '{ENTER}'
    Check (Titled '02 Blue.jpg') 'the file is not selected'
    Keys $h '{RIGHT}'; Check (Titled '06 deep.jpg') 'the order is not that of the page'
    # Without them again: only the folder of this file
    Check (Find $h 'sidebar') 'the sidebar is not there'
    Subfolders $h
    Check (Find $h 'deep') 'the way to the folder of the file is not open'
    Start-Sleep 1
    Keys $h '{LEFT}'; Keys $h '{RIGHT}'
    Check ([Win]::Title($h) -eq '06 deep.jpg') 'the other folders are still there'
    Quit
    Remove-Item $dir -Recurse -Force
}
Test 'batch rename' {
    $dir = "$work\rename"
    New-Item -ItemType Directory $dir | Out-Null
    Copy-Item "$pics\01 Red.jpg" "$dir\a.jpg"; Copy-Item "$pics\02 Blue.jpg" "$dir\b.jpg"; Copy-Item "$PSScriptRoot\samples\clip.mp4" "$dir\c.mp4"
    Copy-Item "$pics\01 Red.jpg" "$dir\d.jpg"
    foreach ($n in 'a.jpg', 'b.jpg') { Shoot "$dir\$n" '2025-09-20 19:38:00' }
    Film "$dir\c.mp4" '2024-02-03 04:05:06'
    function Names { (Get-ChildItem $dir | Sort-Object Name | ForEach-Object Name) -join ' ' }
    Given @{ Favorites = @("$dir\a.jpg"); LoopVideo = $true }
    Start-Process $exe "`"$dir\c.mp4`""   # a file that is being played has to be let go
    $h = Titled 'c.mp4'; Check $h 'no window'
    Start-Sleep 2
    Keys $h '+{F2}'
    Check (Find $h 'Rename (3)') 'no window with the new names'
    Check (Find $h '20250920_193800_2.jpg') 'two photos of the same second'
    Check (Find $h 'No date taken: 1. These files keep their names') 'it does not tell about the file without a date'
    [void](Shot $h 'batch rename')
    Keys $h '{ENTER}'
    Check (Find $h 'Renamed: 3') 'not renamed'
    Check ((Names) -eq '20240203_040506.mp4 20250920_193800.jpg 20250920_193800_2.jpg d.jpg') "names: $(Names)"
    Check (Titled '20240203_040506.mp4') 'the viewer does not know the new name'
    Check (Wait { (Hearts) -contains "$dir\20250920_193800.jpg" }) "hearts: $(Hearts)"
    (As (Find $h 'Undo') ([Windows.Automation.InvokePattern])).Invoke()
    Check (Find $h 'The old names are back: 3') 'not taken back'
    Check ((Names) -eq 'a.jpg b.jpg c.mp4 d.jpg') "names: $(Names)"
    Keys $h '{ESC}'
    Check (Titled 'c.mp4') 'the viewer does not know the old name'
}
Test 'info' {
    $dir = "$work\info"
    New-Item -ItemType Directory $dir | Out-Null
    Copy-Item "$pics\01 Red.jpg" "$dir\1.jpg"; Copy-Item "$pics\02 Blue.jpg" "$dir\2 20200102_030405.jpg"; Copy-Item "$PSScriptRoot\samples\clip.mp4" "$dir\3.mp4"
    Shoot "$dir\1.jpg" '2021-07-03 05:44:00'; Film "$dir\3.mp4" '2021-02-08 03:04:00'
    foreach ($f in Get-ChildItem $dir) { $f.CreationTime = '2023-04-05 06:07:00'; $f.LastWriteTime = '2022-03-04 05:06:00' }
    Given @{ ShowInfo = $true }
    Start-Process $exe "`"$dir\1.jpg`""
    $h = Titled '1.jpg'; Check $h 'no window'
    foreach ($d in '3 July 2021, 05:44', '5 April 2023, 06:07', '4 March 2022, 05:06') { Check (Find $h $d) "the photo: no $d" }
    [void](Shot $h 'info')
    Keys $h '{RIGHT}'; Check (Titled '2 *') 'the next picture did not come'
    Check (Gone $h 'Date taken') 'a date that is not in the file'
    foreach ($t in 'Date created', 'Date modified') { Check (Find $h $t) "no $t" }
    Keys $h '{RIGHT}'; Check (Titled '3.mp4') 'the video did not come'
    Check (Find $h '8 February 2021, 03:04') 'the video: no date taken'
    Keys $h 'i'; Check (Gone $h 'Date created') 'the pane does not close'
    Keys $h 'i'; Check (Find $h 'Date created') 'the pane does not open'
}
# The month next to the date scale is a window of its own. It must not stay when the mouse is let go beside the scale
Test 'date scale' {
    $dir = "$work\scale"
    New-Item -ItemType Directory $dir | Out-Null
    foreach ($n in 1..60) { Copy-Item "$pics\01 Red.jpg" "$dir\$n.jpg"; (Get-Item "$dir\$n.jpg").LastWriteTime = ([DateTime]'2020-01-15').AddMonths($n) }
    Given @{ Sources = @($dir); StartPage = 'Gallery'; GalleryTile = 300 }
    Start-Process $exe
    $h = Titled 'Safelight'; Check $h 'no window'
    Check (Find $h '60 photos') 'not all of them are there'
    Start-Sleep 2
    function Extra { @(foreach ($p in Procs) { [Win]::Of($p.Id, '') }).Count - 1 }
    function To([double]$X, [double]$Y) { [void][Win]::SetCursorPos($r.R - $X, $r.T + ($r.B - $r.T) * $Y); [Win]::mouse_event(1, 1, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 60 }
    [void][Win]::SetForegroundWindow($h); $r = [Win]::Rect($h)
    To 400 0.5; Start-Sleep 1
    $before = Extra
    To 40 0.4; [Win]::mouse_event(2, 0, 0, 0, [IntPtr]::Zero)
    try {
        foreach ($n in 1..10) { To 40 (0.4 + $n * 0.03) }
        Check (Wait { (Extra) -gt $before } 3) 'no month next to the scale'
        [void](Shot $h 'date scale')
        foreach ($n in 1..10) { To (40 + $n * 30) (0.7 - $n * 0.01) }
    }
    finally { [Win]::mouse_event(4, 0, 0, 0, [IntPtr]::Zero) }
    Check (Wait { (Extra) -eq $before } 3) 'the month stays when the mouse is let go'
    Start-Sleep 2
    Check ((Extra) -eq $before) 'the month comes back'
    [void](Shot $h 'date scale after')
}
Test 'gallery follows' {
    $dir = "$work\follows"
    New-Item -ItemType Directory $dir | Out-Null
    foreach ($n in 1..60) { Copy-Item "$pics\01 Red.jpg" "$dir\$n.jpg" }
    Given @{ Sources = @($dir); StartPage = 'Gallery'; GalleryTile = 420 }
    Start-Process $exe
    $h = Titled 'Safelight'; Check $h 'no window'
    Check (Find $h '60 photos') 'not all of them are there'
    Picture "$dir\new.jpg" 'Green'
    Check (Find $h '61 photos') 'the new file did not appear'
    Remove-Item "$dir\1.jpg", "$dir\2.jpg"
    Check (Find $h '59 photos') 'the deleted files are still there'
}
Test 'lists in the settings' {
    foreach ($page in 'Settings', 'Настройки') {
        Given @{ StartPage = 'Folders'; Language = $(if ($page -eq 'Settings') { 'en' } else { 'ru' }) }
        Start-Process $exe
        $h = Titled 'Safelight'; Check $h 'no window'
        $e = Find $h $page; Check $e 'no settings'
        (As $e ([Windows.Automation.SelectionItemPattern])).Select()
        $c = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::ComboBox)
        Check (Wait { [Windows.Automation.AutomationElement]::FromHandle($h).FindAll('Descendants', $c).Count -eq 4 } 10) 'there are not four lists'
        Start-Sleep 1
        [void][Win]::SetForegroundWindow($h)
        foreach ($box in [Windows.Automation.AutomationElement]::FromHandle($h).FindAll('Descendants', $c)) {
            $name = $box.Current.Name; $was = $box.Current.BoundingRectangle
            $list = As $box ([Windows.Automation.ExpandCollapsePattern]); $list.Expand(); Start-Sleep -Milliseconds 600
            $now = $box.Current.BoundingRectangle
            $item = (As $box ([Windows.Automation.SelectionPattern])).Current.GetSelection()[0].Current.BoundingRectangle
            [void](Shot $h "list $page")
            $list.Collapse(); Start-Sleep -Milliseconds 400
            Check ([Math]::Abs($now.Width - $was.Width) -lt 2) "$name gets $($now.Width) wide from $($was.Width) when it opens"
            Check ($item.X -ge $was.X - 1 -and $item.Right -le $was.Right + 1) "the list of $name is from $($item.X) to $($item.Right), the box from $($was.X) to $($was.Right)"
        }
        Quit
    }
}
Test 'large tiles' {
    $dir = "$work\large"
    New-Item -ItemType Directory $dir | Out-Null
    # Stripes 4 pixels wide at this size: on a small thumbnail stretched to the tile they melt into grey
    $b = New-Object Drawing.Bitmap 420, 420
    $g = [Drawing.Graphics]::FromImage($b); $g.Clear([Drawing.Color]::White)
    for ($x = 0; $x -lt 420; $x += 4) { $g.FillRectangle([Drawing.Brushes]::Black, $x, 0, 2, 420) }
    $g.Dispose(); $b.Save("$dir\stripes.png", [Drawing.Imaging.ImageFormat]::Png); $b.Dispose()
    Given @{ Sources = @($dir); StartPage = 'Gallery'; GalleryTile = 420; Mosaic = $true }
    Start-Process $exe
    $h = Titled 'Safelight'; Check $h 'no window'
    $tile = Find $h 'stripes.png'; Check $tile 'no tile'
    Start-Sleep 3
    $r = $tile.Current.BoundingRectangle; $w = [Win]::Rect($h)
    $b = Shot $h 'large tiles'
    $light = 0; $dark = 255
    foreach ($i in 0..40) { $v = $b.GetPixel($r.X - $w.L + $r.Width / 2 + $i, $r.Y - $w.T + $r.Height / 2).R; $light = [Math]::Max($light, $v); $dark = [Math]::Min($dark, $v) }
    $b.Dispose()
    Check ($light - $dark -gt 150) "blurred: from $dark to $light, the tile is $($r.Width) wide"
}
Test 'long list' {
    # Tiles are used again and again while scrolling: each has to be at its place, with its own name and picture
    $dir = "$work\long"
    New-Item -ItemType Directory $dir | Out-Null
    foreach ($n in 1..600) { Copy-Item "$pics\$(if ($n % 2) { '01 Red.jpg' } else { '02 Blue.jpg' })" ("$dir\{0:000}.jpg" -f $n) }
    function Shown([int]$n) {
        [bool](Wait {
            $e = Find $h ('{0:000}.jpg' -f $n) 0; if (-not $e) { return $false }
            $q = $e.Current.BoundingRectangle; $w = [Win]::Rect($h)
            if ($q.IsEmpty -or $q.Y -lt $w.T -or $q.Bottom -gt $w.B) { return $false }
            $b = [Win]::Shot($h); $c = $b.GetPixel($q.X - $w.L + $at, $q.Y - $w.T + $q.Height * 0.45); $b.Dispose()
            if ($n % 2) { $c.R -gt 200 -and $c.B -lt 60 } else { $c.B -gt 200 -and $c.R -lt 60 }
        } 8)
    }
    foreach ($list in $false, $true) {
        $at = if ($list) { 50 } else { 40 }
        Given @{ StartPage = 'Folders'; LastFolder = $dir; FolderList = $list; FolderPreview = $false; FolderTile = 100 }
        Start-Process $exe
        $h = Titled 'Safelight'; Check $h 'no window'
        Check (Shown 1) "the first file, list: $list"
        $e = (Find $h '001.jpg').Current.BoundingRectangle
        [void][Win]::SetForegroundWindow($h); [void][Win]::SetCursorPos($e.X + 45, $e.Y + 15); [Win]::mouse_event(1, 1, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 200
        [Win]::mouse_event(2, 0, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 40; [Win]::mouse_event(4, 0, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 300
        Keys $h '{END}'; Check (Shown 600) "the last file, list: $list"
        [void](Shot $h "long list, end, $list")
        Keys $h '{LEFT}'; Keys $h '{HOME}'; Check (Shown 1) "the first file again, list: $list"
        Check (Shown 2) "the second file, list: $list"
        # The wheel down and back, faster than the pictures come
        foreach ($d in -120, 120) { foreach ($n in 1..60) { [Win]::mouse_event(0x800, 0, 0, $d, [IntPtr]::Zero); Start-Sleep -Milliseconds 15 }; Start-Sleep -Milliseconds 300 }
        Check (Shown 1) "the first file after the wheel, list: $list"
        Keys $h '{PGDN}'; Keys $h '{ENTER}'; Start-Sleep 2
        Check ([Win]::Title($h) -match '^\d+\.jpg$') "Enter opens nothing, list: $list"
        Quit
    }
}
# The menu is a window of its own
function Choose($h, [string]$Button, [string]$Line) {
    $any = [Windows.Automation.AutomationElement]
    (As (Find $h $Button) ([Windows.Automation.InvokePattern])).Invoke()
    $mine = New-Object Windows.Automation.PropertyCondition($any::ProcessIdProperty, (Shown)[0].Id)
    $c = New-Object Windows.Automation.AndCondition((New-Object Windows.Automation.PropertyCondition($any::NameProperty, $Line)),
        (New-Object Windows.Automation.PropertyCondition($any::ControlTypeProperty, [Windows.Automation.ControlType]::MenuItem)))
    $e = Wait { foreach ($w in $any::RootElement.FindAll('Children', $mine)) { $w.FindFirst('Descendants', $c) } }
    Check $e "no $Line in the menu"
    Start-Sleep -Milliseconds 500   # it opens slowly
    $q = $e.Current.BoundingRectangle
    [void][Win]::SetCursorPos($q.X + $q.Width / 2, $q.Y + $q.Height / 2); [Win]::mouse_event(1, 1, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 150
    [Win]::mouse_event(2, 0, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 40; [Win]::mouse_event(4, 0, 0, 0, [IntPtr]::Zero)
    Start-Sleep 1
}
Test 'sorting' {
    $dir = "$work\sorting"
    New-Item -ItemType Directory $dir | Out-Null
    # taken, created, modified
    $dates = @{ '1' = 2015, 2022, 2019; '2' = 2009, 2023, 2021; '3' = 2012, 2021, 2020 }
    foreach ($n in '1', '2', '3') {
        $f = "$dir\$n.mp4"; $d = $dates[$n]
        Copy-Item "$PSScriptRoot\samples\clip.mp4" $f; Film $f "$($d[0])-06-07 08:09:10"
        (Get-Item $f).CreationTime = "$($d[1])-02-03"; (Get-Item $f).LastWriteTime = "$($d[2])-04-05"
    }
    function Order {
        (1..3 | ForEach-Object { [pscustomobject]@{ N = $_; R = (Find $h "$_.mp4").Current.BoundingRectangle } } | Sort-Object { $_.R.Y }, { $_.R.X } | ForEach-Object N) -join ' '
    }
    function Is([string]$Want, [string]$What) { Check (Wait { (Order) -eq $Want } 5) "$What`: $(Order), not $Want" }
    Given @{ StartPage = 'Folders'; LastFolder = $dir }
    Start-Process $exe
    $h = Titled 'Safelight'; Check $h 'no window'
    Is '1 2 3' 'by name'
    foreach ($s in ('Date taken', '2 3 1'), ('Date created', '3 1 2'), ('Date modified', '1 3 2')) { Choose $h 'Sort' $s[0]; Is $s[1] $s[0] }
    Choose $h 'Sort' 'Descending'; Is '2 3 1' 'the other way round'
    # All subfolders together: by the date taken at first, and the choice counts there too
    (As (Find $h 'Include subfolders') ([Windows.Automation.TogglePattern])).Toggle()
    Is '1 3 2' 'with the subfolders'
    Check (Find $h '7 June 2009') 'no title above the day'
    Choose $h 'Sort' 'Date created'; Is '2 1 3' 'with the subfolders by the date created'
    Check (Find $h '3 February 2023') 'no title above the day it was created'
    [void](Shot $h 'sorting')
    Choose $h 'Sort' 'Name'; Is '3 2 1' 'with the subfolders by name'
    Check (Gone $h '3 February 2023') 'titles with dates in an order by name'
    (As (Find $h 'List') ([Windows.Automation.TogglePattern])).Toggle()
    Is '3 2 1' 'the list'
    Choose $h 'Sort' 'Date modified'; Is '2 3 1' 'the list by the date modified'
    Check (Find $h '05.04.2021 00:00') 'the list shows another date'
    [void](Shot $h 'sorting list')
    (As (Find $h 'Include subfolders') ([Windows.Automation.TogglePattern])).Toggle()
    Is '2 3 1' 'without the subfolders again'
}
Test 'only what is in sight is read' {
    $dir = "$work\sight"
    New-Item -ItemType Directory $dir | Out-Null
    $b = New-Object Drawing.Bitmap 2400, 1600
    $all = New-Object Drawing.Rectangle 0, 0, 2400, 1600
    $d = $b.LockBits($all, 'WriteOnly', 'Format24bppRgb'); $noise = New-Object byte[] ($d.Stride * 1600); (New-Object Random 1).NextBytes($noise)
    [Runtime.InteropServices.Marshal]::Copy($noise, 0, $d.Scan0, $noise.Length); $b.UnlockBits($d)
    $b.Save("$dir\001.jpg", [Drawing.Imaging.ImageFormat]::Jpeg); $b.Dispose()
    foreach ($n in 2..300) { New-Item -ItemType HardLink -Path ('{0}\{1:000}.jpg' -f $dir, $n) -Target "$dir\001.jpg" | Out-Null }
    $size = (Get-Item "$dir\001.jpg").Length
    # The second process does it
    function Files { [int]((Get-CimInstance Win32_Process -Filter "Name='Safelight.exe'" | Where-Object { $_.ExecutablePath -eq $exe -and $_.CommandLine -like '*--helper*' }).ReadTransferCount / $size) }
    Given @{ StartPage = 'Folders'; LastFolder = $dir; FolderPreview = $false; FolderTile = 200 }
    Start-Process $exe
    $h = Titled 'Safelight'; Check $h 'no window'
    Check (Find $h '300 photos') 'not all of them are there'
    $r = [Win]::Rect($h)
    function Seen { @(foreach ($n in 1..100) { $q = (Find $h ('{0:000}.jpg' -f $n) 0); if ($q -and $q.Current.BoundingRectangle.Y -lt $r.B -and $q.Current.BoundingRectangle.Bottom -gt $r.T) { $n } }).Count }
    Start-Sleep 6
    $seen = Seen; $read = Files
    Write-Host "      $seen in sight, $read read"
    Check ($seen -gt 5 -and $read -ge $seen -and $read -le $seen + 5) "$seen are in sight, $read have been read"
    Start-Sleep 3
    Check ((Files) -eq $read) "it goes on reading: $(Files) after $read"
    # The next ones come when they are scrolled to
    $e = (Find $h '001.jpg').Current.BoundingRectangle
    [void][Win]::SetForegroundWindow($h); [void][Win]::SetCursorPos($e.X + 50, $e.Y + 50); [Win]::mouse_event(1, 1, 0, 0, [IntPtr]::Zero)
    foreach ($n in 1..10) { [Win]::mouse_event(0x800, 0, 0, -120, [IntPtr]::Zero); Start-Sleep -Milliseconds 50 }
    Check (Wait { (Files) -gt $read + 5 } 5) 'nothing comes after scrolling'
    Start-Sleep 3
    [void](Shot $h 'only what is in sight')
}
Test 'closing while busy' {
    $dir = "$work\many"
    New-Item -ItemType Directory $dir | Out-Null
    foreach ($n in 1..150) { Copy-Item "$pics\01 Red.jpg" "$dir\$n.jpg" }
    foreach ($round in 1..4) {
        Given @{ Sources = @($dir); StartPage = 'Gallery' }
        if ($round % 2) { Start-Process $exe } else { Start-Process $exe "`"$dir\1.jpg`"" }
        $h = Wait { Windows | Select-Object -First 1 }; Check $h 'no window'
        Start-Sleep -Milliseconds ($round * 150)
        Quit
    }
}

# These change settings of Windows itself, so never on somebody's computer
if ($env:GITHUB_ACTIONS) {
    Test 'monitor profile' {
        $trouble = [Win]::Profile("$PSScriptRoot\samples\wide.icc")
        if ($trouble) { Write-Host "      skipped, this machine has no monitor to set up: $trouble"; return }
        Start-Process $exe "`"$pics\01 Red.jpg`""
        $h = Titled '01 Red.jpg'; Check $h 'no window'
        Check (Wait { $c = Middle $h; [Math]::Abs($c.R - 219) -le 4 -and $c.G -le 4 }) "the colour is $(Middle $h), not 219, 0, 0"
        [void](Shot $h 'monitor profile')
    }
    Test 'previews in Explorer' {
        $dir = "$work\previews"
        # The title of the card has the same name as the switch in it
        function TheSwitch {
            $c = New-Object Windows.Automation.AndCondition(
                (New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::NameProperty, 'Picture previews in Explorer')),
                (New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::IsTogglePatternAvailableProperty, $true)))
            Wait { [Windows.Automation.AutomationElement]::FromHandle($h).FindFirst('Descendants', $c) }
        }
        New-Item -ItemType Directory $dir | Out-Null
        foreach ($n in 1..6) { [Win]::Tga("$dir\$n.tga", 900, 600) }
        Check (-not [Win]::Thumbnail("$dir\1.tga", 256)) 'Windows can do it itself'
        Start-Process $exe
        $h = Titled 'Safelight'; Check $h 'no window'
        $e = Find $h 'Settings'; Check $e 'no settings'
        (As $e ([Windows.Automation.SelectionItemPattern])).Select()
        $e = Find $h 'Turn on…'; Check $e 'no button to turn it on'
        (As $e ([Windows.Automation.InvokePattern])).Invoke()
        Start-Sleep 3
        $e = TheSwitch; Check $e 'no switch'
        (As $e ([Windows.Automation.TogglePattern])).Toggle()
        [void](Shot $h 'settings')
        # This machine works as an administrator, and Windows does not use classes of a single user there
        foreach ($id in '{6B0F2C1E-93D4-4C57-A81D-5E27C4903BF6}', '{2D7A95B3-41FE-4E08-9C62-B10A7F58D324}') {
            Check (Wait { Test-Path "HKCU:\Software\Classes\CLSID\$id\InprocServer32" } 5) 'the switch has not registered the handlers'
            Copy-Item "HKCU:\Software\Classes\CLSID\$id" 'HKLM:\Software\Classes\CLSID' -Recurse -Force
        }
        # Nearly the same as the choice that a user makes in Windows Settings: that one cannot be made by a program,
        # and unlike it this does not work for the formats that have a handler of Windows, such as WebP
        [void](New-Item -Force 'HKCU:\Software\Classes\.tga' -Value 'Safelight.Image')
        Start-Sleep 2
        foreach ($n in 1..6) {
            $clock = [Diagnostics.Stopwatch]::StartNew()
            $b = [Win]::Thumbnail("$dir\$n.tga", 256)
            Check $b "no thumbnail for $n.tga"
            Write-Host "      $n.tga $($clock.ElapsedMilliseconds) ms, $($b.Width) x $($b.Height)"
            $c = $b.GetPixel($b.Width / 4, $b.Height / 4)
            Check ($c.R -gt 200 -and $c.G -lt 60) "wrong colours: $c"
        }
        Start-Process explorer.exe $dir
        Start-Sleep 5
        $s = [Windows.Forms.Screen]::PrimaryScreen.Bounds
        $b = New-Object Drawing.Bitmap $s.Width, $s.Height
        $g = [Drawing.Graphics]::FromImage($b); $g.CopyFromScreen(0, 0, 0, 0, $b.Size); $g.Dispose(); $b.Save("$out\explorer.png"); $b.Dispose()
        Check (-not (Get-ChildItem "$copy\Data\temp" -ErrorAction SilentlyContinue)) 'files are left in the temporary folder'
        # Everything is taken back
        (As (TheSwitch) ([Windows.Automation.TogglePattern])).Toggle()
        Check (Wait { -not (Test-Path 'HKCU:\Software\Classes\CLSID\{6B0F2C1E-93D4-4C57-A81D-5E27C4903BF6}') }) 'the registry entry is still there'
    }
}

Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
if ($failed) { Write-Host "$failed failed"; exit 1 }
