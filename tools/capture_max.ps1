param([string]$Out = 'docs\screenshots\apps_max.png')
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
public class CapM {
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr a, int x, int y, int cx, int cy, uint f);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  public struct RECT { public int Left, Top, Right, Bottom; }
}
"@
$p = Get-Process DeepSeekCHAN -ErrorAction SilentlyContinue | Select-Object -First 1
if(-not $p){ Write-Output 'NO PROCESS'; exit 1 }
$p.Refresh(); $h=$p.MainWindowHandle
[CapM]::ShowWindow($h,3)|Out-Null
[CapM]::SetWindowPos($h,[IntPtr](-1),0,0,0,0,0x0043)|Out-Null
[CapM]::SetForegroundWindow($h)|Out-Null
Start-Sleep -Seconds 2
$rc=New-Object CapM+RECT
[CapM]::GetWindowRect($h,[ref]$rc)|Out-Null
$w=$rc.Right-$rc.Left; $hh=$rc.Bottom-$rc.Top
$bmp=New-Object System.Drawing.Bitmap($w,$hh)
$g=[System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($rc.Left,$rc.Top,0,0,$bmp.Size); $g.Dispose()
$outPath=[System.IO.Path]::GetFullPath((Join-Path (Get-Location) $Out))
$bmp.Save($outPath,[System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
Write-Output ('SHOT ' + $w + 'x' + $hh)
