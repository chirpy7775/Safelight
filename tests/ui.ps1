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
  public struct RECT { public int L, T, R, B; }
  public static List<IntPtr> Of(int pid) { var l = new List<IntPtr>(); EnumWindows((h, p) => { int q; GetWindowThreadProcessId(h, out q); var c = new StringBuilder(80); GetClassNameW(h, c, 80); if (q == pid && IsWindowVisible(h) && c.ToString() == "WinUIDesktopWin32WindowClass") l.Add(h); return true; }, IntPtr.Zero); return l; }
  public static string Title(IntPtr h) { var s = new StringBuilder(300); GetWindowTextW(h, s, 300); return s.ToString(); }
  public static RECT Rect(IntPtr h) { RECT r; GetWindowRect(h, out r); return r; }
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
    $end = [DateTime]::Now.AddSeconds($Seconds)
    do { $r = & $What; if ($r) { return $r }; Start-Sleep -Milliseconds 100 } while ([DateTime]::Now -lt $end)
    $null
}
function Check($Ok, [string]$Text) { if (-not $Ok) { throw $Text } }
function Procs { @(Get-Process Safelight -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }) }
function Windows { foreach ($p in Procs) { [Win]::Of($p.Id) } }
function Titled([string]$Like) { Wait { Windows | Where-Object { [Win]::Title($_) -like $Like } | Select-Object -First 1 } }
function Shot($h, [string]$Name) { $b = [Win]::Shot($h); $b.Save("$out\$Name.png"); $b }
function Keys($h, [string]$k) { [void][Win]::SetForegroundWindow($h); Start-Sleep -Milliseconds 150; [Windows.Forms.SendKeys]::SendWait($k) }
function Find($h, [string]$Name, [int]$Seconds = 15) {
    $c = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::NameProperty, $Name)
    Wait { [Windows.Automation.AutomationElement]::FromHandle($h).FindFirst('Descendants', $c) } $Seconds
}
function Press($e) { $e.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
function Quit {
    foreach ($h in @(Windows)) { [void][Win]::PostMessageW($h, 0x10, 0, 0) }
    if (-not (Wait { (Procs).Count -eq 0 } 10)) { Procs | Stop-Process -Force; throw 'the app did not close' }
}
function Test([string]$Name, [scriptblock]$Do) {
    if ($Name -notlike $Only) { return }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $log = "$copy\Data\error.log"
    Remove-Item $log -ErrorAction SilentlyContinue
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
function Picture([string]$Path, [string]$Colour, [int]$W = 1600, [int]$H = 1000) {
    $b = New-Object Drawing.Bitmap $W, $H
    $g = [Drawing.Graphics]::FromImage($b); $g.Clear([Drawing.Color]::FromName($Colour)); $g.Dispose()
    $b.Save($Path, [Drawing.Imaging.ImageFormat]::Jpeg); $b.Dispose()
}
function Middle($h) { $b = [Win]::Shot($h); $c = $b.GetPixel($b.Width / 2, $b.Height * 0.4); $b.Dispose(); $c }
function Looks($h, [string]$Colour) {
    $want = [Drawing.Color]::FromName($Colour)
    Wait { $c = Middle $h; [Math]::Abs($c.R - $want.R) + [Math]::Abs($c.G - $want.G) + [Math]::Abs($c.B - $want.B) -lt 40 }
}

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
Test 'video' {
    Start-Process $exe "`"$pics\09 clip.mp4`""
    $h = Titled '09 clip.mp4'; Check $h 'no window'
    Start-Sleep 4
    [void](Shot $h 'video')
}
Test 'gallery' {
    New-Item -ItemType Directory -Force "$copy\Data" | Out-Null
    @{ Sources = @($pics); StartPage = 'Gallery' } | ConvertTo-Json | Set-Content "$copy\Data\settings.json" -Encoding UTF8
    Start-Process $exe
    $h = Titled 'Safelight'; Check $h 'no window'
    Check (Find $h '01 Red.jpg') 'no tile'
    Start-Sleep 3
    [void](Shot $h 'gallery')
}

Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
if ($failed) { Write-Host "$failed failed"; exit 1 }
