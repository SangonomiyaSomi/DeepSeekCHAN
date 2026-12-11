param([string]$Out)
Add-Type -AssemblyName System.Drawing,UIAutomationClient,UIAutomationTypes
Add-Type @"
using System;
using System.Runtime.InteropServices;
public class DShot {
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr a, int x, int y, int cx, int cy, uint f);
  [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT r, int size);
  public struct RECT { public int Left, Top, Right, Bottom; }
}
"@
$exe='D:\Somi\OneDrive\Documents\Deepseek Harness\Workspace\Vibe Coding\DeepSeekCHAN\app\bin\win-x64\Debug\DeepSeekCHAN.exe'
Get-Process DeepSeekCHAN -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 1
$p=Start-Process -FilePath $exe -PassThru
for($i=0;$i -lt 40;$i++){ Start-Sleep -Seconds 1; $p.Refresh(); if($p.MainWindowHandle -ne 0){ break } }
Start-Sleep -Seconds 8
$h=$p.MainWindowHandle
if($h -eq 0){ Write-Output 'NO WINDOW'; exit 1 }
[DShot]::SetWindowPos($h,[IntPtr](-1),0,0,0,0,0x0043)|Out-Null
$root=[System.Windows.Automation.AutomationElement]::FromHandle($h)
function ById($id){
  $c=New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty,$id)
  return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants,$c)
}
# 选 D: 卷
$list=ById 'VolumesList'
if($list -ne $null){
  $items=$list.FindAll([System.Windows.Automation.TreeScope]::Descendants,(New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::ListItem)))
  foreach($it in $items){
    if($it.Current.Name -like '*D:*'){
      ($it.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)).Select()
      Write-Output ('SELECTED ' + $it.Current.Name)
      break
    }
  }
}
Start-Sleep -Seconds 1
$start=ById 'StartButton'
($start.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke()
Start-Sleep -Seconds 22
$status=ById 'StatusText'
$log=ById 'LogBox'
Write-Output ('STATUS1=' + $status.Current.Name)
if($log -ne $null){ try { Write-Output ('LOG1=' + ($log.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)).Current.Value) } catch { Write-Output 'LOGNAME=' + $log.Current.Name } }
Add-Type -AssemblyName System.Drawing
$rc=New-Object DShot+RECT
[DShot]::DwmGetWindowAttribute($h,9,[ref]$rc,16)|Out-Null
$bmp=New-Object System.Drawing.Bitmap(($rc.Right-$rc.Left),($rc.Bottom-$rc.Top))
$g=[System.Drawing.Graphics]::FromImage($bmp); $g.CopyFromScreen($rc.Left,$rc.Top,0,0,$bmp.Size); $g.Dispose()
$bmp.Save(($Out + '.mid.png'),[System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
$stop=ById 'StopButton'
if($stop -ne $null -and $stop.Current.IsEnabled){ ($stop.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke() }
Start-Sleep -Seconds 10
Write-Output ('STATUS2=' + (ById 'StatusText').Current.Name)
$rc2=New-Object DShot+RECT
[DShot]::DwmGetWindowAttribute($h,9,[ref]$rc2,16)|Out-Null
$bmp=New-Object System.Drawing.Bitmap(($rc2.Right-$rc2.Left),($rc2.Bottom-$rc2.Top))
$g=[System.Drawing.Graphics]::FromImage($bmp); $g.CopyFromScreen($rc2.Left,$rc2.Top,0,0,$bmp.Size); $g.Dispose()
$bmp.Save($Out,[System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
Write-Output 'DONE'
