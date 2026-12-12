Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
Get-Process DeepSeekCHAN -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 1
$s=Join-Path $env:LOCALAPPDATA 'DeepSeekCHAN\settings.json'
$j=Get-Content $s -Raw | ConvertFrom-Json
$j.StartPage='registry'
$j | ConvertTo-Json -Depth 6 | Set-Content $s -Encoding utf8
$exe=(Resolve-Path 'app\bin\win-x64\Debug\DeepSeekCHAN.exe').Path
$p=Start-Process -FilePath $exe -PassThru
Start-Sleep -Seconds 8
$root=$null
for($i=0;$i -lt 20;$i++){
  $c1=New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty,[int]$p.Id)
  $c2=New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::Window)
  $root=[System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children,(New-Object System.Windows.Automation.AndCondition($c1,$c2)))
  if($root -ne $null){ break }
  Start-Sleep -Seconds 1
}
function FindBtn($name){
  $c1=New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::Button)
  $c2=New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty,$name)
  return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants,(New-Object System.Windows.Automation.AndCondition($c1,$c2)))
}
function CheckedCount(){
  $cond=New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::CheckBox)
  $boxes=$root.FindAll([System.Windows.Automation.TreeScope]::Descendants,$cond)
  $on=0
  foreach($b in $boxes){ try{ if($b.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq 'On'){ $on++ } }catch{} }
  return ($boxes.Count.ToString() + ' boxes, on=' + $on)
}
(FindBtn '扫描').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() | Out-Null
Start-Sleep -Seconds 30
'before: ' + (CheckedCount)
(FindBtn '全不选').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() | Out-Null
Start-Sleep -Seconds 2
'after none: ' + (CheckedCount)
Add-Type -AssemblyName System.Drawing
$rc=New-Object 'System.Drawing.Rectangle'
$bmp=New-Object System.Drawing.Bitmap(1920,1080)
$g=[System.Drawing.Graphics]::FromImage($bmp); $g.CopyFromScreen(0,0,0,0,$bmp.Size); $g.Dispose()
$bmp.Save('D:\Somi\OneDrive\Documents\Deepseek Harness\Workspace\Vibe Coding\DeepSeekCHAN\docs\screenshots\chk_reg_none.png',[System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
Stop-Process -Id $p.Id -Force
