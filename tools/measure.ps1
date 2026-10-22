# Baseline measurement for milestone 11a: starts GlideWidget, opens and closes the top
# and left panels with simulated hotkeys, and samples memory and CPU from outside.
# Stops any running instance first. Run from WSL:
#   powershell.exe -NoProfile -ExecutionPolicy Bypass -File tools\measure.ps1 -Exe <path to GlideWidget.exe>
param([string]$Exe, [int]$Rounds = 3, [int]$IdleSeconds = 60)

Add-Type @'
using System.Runtime.InteropServices;
public static class Keys {
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, System.UIntPtr extra);
    const uint Up = 2, Extended = 1;
    public static void Chord(byte key) {
        keybd_event(0x11, 0, 0, System.UIntPtr.Zero);          // Ctrl
        keybd_event(0x12, 0, 0, System.UIntPtr.Zero);          // Alt
        keybd_event(key, 0, Extended, System.UIntPtr.Zero);
        keybd_event(key, 0, Extended | Up, System.UIntPtr.Zero);
        keybd_event(0x12, 0, Up, System.UIntPtr.Zero);
        keybd_event(0x11, 0, Up, System.UIntPtr.Zero);
    }
}
'@

function Sample($label) {
    $p = Get-Process GlideWidget -ErrorAction Stop
    "{0,-28} private {1,6:0.0} MB  working set {2,6:0.0} MB  threads {3,3}  handles {4,4}  cpu {5,7:0} ms" -f `
        $label, ($p.PrivateMemorySize64 / 1MB), ($p.WorkingSet64 / 1MB), $p.Threads.Count, $p.HandleCount, $p.TotalProcessorTime.TotalMilliseconds
}

Get-Process GlideWidget -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep 1
$env:DOTNET_ROOT = "$env:LOCALAPPDATA\Microsoft\dotnet"
Start-Process $Exe
Start-Sleep 5
Sample "5 s after start"

foreach ($round in 1..$Rounds) {
    foreach ($key in 0x28, 0x25) {   # Down (top panel), Left (file shelf)
        [Keys]::Chord($key); Start-Sleep -Milliseconds 1200
        [Keys]::Chord($key); Start-Sleep -Milliseconds 1200
    }
    Sample "after open/close round $round"
}

$p = Get-Process GlideWidget
$cpu = $p.TotalProcessorTime.TotalMilliseconds
Start-Sleep $IdleSeconds
$p.Refresh()
"idle cpu over $IdleSeconds s: {0:0} ms" -f ($p.TotalProcessorTime.TotalMilliseconds - $cpu)
Sample "after $IdleSeconds s idle"
