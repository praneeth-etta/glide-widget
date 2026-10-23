# Load-then-idle resource test: starts GlideWidget, hovers the island 3x20 times, opens
# the hub (Ctrl+Alt+Down) and the shelf 10 times each, then samples 60 s and 5 min of
# idle. Prints memory, threads, handles, GDI/USER objects and CPU after each step.
# Stops any running instance first and moves the mouse. Results go in MEASUREMENTS.md (same folder),
# which also says how to prepare a run. From WSL:
#   powershell.exe -NoProfile -ExecutionPolicy Bypass -File measurements\measure-load.ps1 -Exe <path to GlideWidget.exe>
param([string]$Exe)
Add-Type @'
using System; using System.Runtime.InteropServices;
public static class W {
  [DllImport("user32.dll")] public static extern int GetGuiResources(IntPtr h, int flags);
  [DllImport("user32.dll")] public static extern IntPtr FindWindow(string cls, string title);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
  public struct RECT { public int L, T, R, B; }
  public static void Chord(byte key) {
    keybd_event(0x11,0,0,UIntPtr.Zero); keybd_event(0x12,0,0,UIntPtr.Zero);
    keybd_event(key,0,1,UIntPtr.Zero); keybd_event(key,0,3,UIntPtr.Zero);
    keybd_event(0x12,0,2,UIntPtr.Zero); keybd_event(0x11,0,2,UIntPtr.Zero);
  }
}
'@
[W]::SetProcessDPIAware() | Out-Null
Get-Process GlideWidget -ErrorAction SilentlyContinue | Stop-Process; Start-Sleep 1
$env:DOTNET_ROOT = "$env:LOCALAPPDATA\Microsoft\dotnet"
Start-Process $Exe; Start-Sleep 5
$p = Get-Process GlideWidget
function Sample($label) {
  $p.Refresh()
  "{0,-34} private {1,6:0.0} MB  ws {2,6:0.0} MB  thr {3,2}  hnd {4,4}  gdi {5,3}  user {6,3}  cpu {7,6:0} ms" -f $label,
    ($p.PrivateMemorySize64/1MB), ($p.WorkingSet64/1MB), $p.Threads.Count, $p.HandleCount,
    [W]::GetGuiResources($p.Handle,0), [W]::GetGuiResources($p.Handle,1), $p.TotalProcessorTime.TotalMilliseconds
}
$h = [W]::FindWindow([NullString]::Value, "Island"); $r = New-Object W+RECT; [W]::GetWindowRect($h, [ref]$r) | Out-Null
$cx = [int](($r.L + $r.R) / 2)
Sample "start (5 s)"
foreach ($batch in 1..3) {
  foreach ($i in 1..20) { [W]::SetCursorPos($cx, $r.T + 1) | Out-Null; Start-Sleep -Milliseconds 600; [W]::SetCursorPos($cx, $r.T + 600) | Out-Null; Start-Sleep -Milliseconds 600 }
  Sample "after island hover x$($batch*20)"
}
$c0 = $p.TotalProcessorTime.TotalMilliseconds; $t0 = Get-Date
foreach ($i in 1..10) { [W]::Chord(0x28); Start-Sleep -Milliseconds 900; [W]::Chord(0x28); Start-Sleep -Milliseconds 700 }
$p.Refresh(); "  cpu while using hub: {0:0.0}% of one core" -f (100 * ($p.TotalProcessorTime.TotalMilliseconds - $c0) / ((Get-Date) - $t0).TotalMilliseconds)
Sample "after hub x10"
$c0 = $p.TotalProcessorTime.TotalMilliseconds; $t0 = Get-Date
foreach ($i in 1..10) { [W]::Chord(0x25); Start-Sleep -Milliseconds 900; [W]::Chord(0x25); Start-Sleep -Milliseconds 700 }
$p.Refresh(); "  cpu while using shelf: {0:0.0}% of one core" -f (100 * ($p.TotalProcessorTime.TotalMilliseconds - $c0) / ((Get-Date) - $t0).TotalMilliseconds)
Sample "after shelf x10"
[W]::SetCursorPos($cx, $r.T + 600) | Out-Null
$c0 = $p.TotalProcessorTime.TotalMilliseconds; Start-Sleep 60; $p.Refresh()
"  idle cpu over 60 s: {0:0} ms" -f ($p.TotalProcessorTime.TotalMilliseconds - $c0)
Sample "after 60 s idle"
$c0 = $p.TotalProcessorTime.TotalMilliseconds; Start-Sleep 300; $p.Refresh()
"  idle cpu over 5 min: {0:0} ms" -f ($p.TotalProcessorTime.TotalMilliseconds - $c0)
Sample "after 5 more min idle"
