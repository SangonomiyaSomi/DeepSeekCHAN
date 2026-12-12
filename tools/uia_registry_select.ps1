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
  $cond1=New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty,[int]$p.Id)
  $cond2=New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::Window)
  $cond=New-Object System.Windows.Automation.AndCondition($cond1,$cond2)
  $root=[System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children,$cond)
  if($root -ne $null){ break }
  Start-Sleep -Seconds 1
}
if($root -eq $null){ 'NO WINDOW'; exit 1 }
'window: ' + $root.Current.Name
function FindBtn($name){
  $c1=New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::Button)
  $c2=New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty,$name)
  return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants,(New-Object System.Windows.Automation.AndCondition($c1,$c2)))
}
function Snapshot(){
  $cond=New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::Text)
  $texts=$root.FindAll([System.Windows.Automation.TreeScope]::Descendants,$cond)
  $out=@()
  foreach($t in $texts){ $n=$t.Current.Name; if($n -match '共 \d+ 项|已勾选'){ $out += $n } }
  return ($out -join ' | ')
}
$scan=FindBtn '扫描'
if($scan -eq $null){ 'NO SCAN BUTTON' } else { ($scan.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke(); 'scan…' }
Start-Sleep -Seconds 30
'BEFORE: ' + (Snapshot)
foreach($n in @('全不选','全选','全不选')){
  $b=FindBtn $n
  if($b -eq $null){ 'MISS ' + $n; continue }
  ($b.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke()
  Start-Sleep -Seconds 2
  ($n + ' => ' + (Snapshot))
}
Stop-Process -Id $p.Id -Force
