param([string]$Out = 'docs\screenshots\hw_now.png', [string]$Exe = 'app\bin\win-x64\Debug\DeepSeekCHAN.exe', [int]$Wait = 9)
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
public class Cap2 {
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr a, int x, int y, int cx, int cy, uint f);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
}
"@
Get-Process DeepSeekCHAN -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 1
$exePath = (Resolve-Path $Exe).Path
$p = Start-Process -FilePath $exePath -PassThru
for($i=0;$i -lt 40;$i++){ Start-Sleep -Seconds 1; $p.Refresh(); if($p.MainWindowHandle -ne 0){ break } }
if($p.MainWindowHandle -eq 0){ Write-Output 'NO WINDOW'; exit 1 }
Start-Sleep -Seconds $Wait
$h = $p.MainWindowHandle
[Cap2]::ShowWindow($h,9)|Out-Null
[Cap2]::SetWindowPos($h,[IntPtr](-1),0,0,0,0,0x0043)|Out-Null
[Cap2]::SetForegroundWindow($h)|Out-Null
[Cap2]::BringWindowToTop
Start-Sleep -Seconds 3
$bmp=New-Object System.Drawing.Bitmap(1920,1080)
$g=[System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen(0,0,0,0,$bmp.Size); $g.Dispose()
$outPath = [System.IO.Path]::GetFullPath((Join-Path (Get-Location) $Out))
$bmp.Save($outPath,[System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
Write-Output ('SHOT ' + $outPath)
