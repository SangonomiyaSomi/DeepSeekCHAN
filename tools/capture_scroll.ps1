param([string]$Out = 'docs\screenshots\scroll.png', [int]$Notches = 6)
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
public class CapS {
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr a, int x, int y, int cx, int cy, uint f);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, int dx, int dy, int data, int extra);
}
"@
$p = Get-Process DeepSeekCHAN -ErrorAction SilentlyContinue | Select-Object -First 1
if(-not $p){ Write-Output 'NO PROCESS'; exit 1 }
$p.Refresh(); $h = $p.MainWindowHandle
if($h -eq 0){ Write-Output 'NO WINDOW'; exit 1 }
[CapS]::SetWindowPos($h,[IntPtr](-1),0,0,0,0,0x0043)|Out-Null
[CapS]::SetForegroundWindow($h)|Out-Null
Start-Sleep -Seconds 2
[CapS]::SetCursorPos(900,700)|Out-Null
for($i=0;$i -lt $Notches;$i++){ [CapS]::mouse_event(0x0800,0,0,-120,0); Start-Sleep -Milliseconds 150 }
Start-Sleep -Seconds 1
$bmp=New-Object System.Drawing.Bitmap(1920,1080)
$g=[System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen(0,0,0,0,$bmp.Size); $g.Dispose()
$outPath = [System.IO.Path]::GetFullPath((Join-Path (Get-Location) $Out))
$bmp.Save($outPath,[System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
Write-Output ('SHOT ' + $outPath)
