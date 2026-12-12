param([string]$Out)
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$p = Get-Process DeepSeekCHAN -ErrorAction SilentlyContinue | Select-Object -First 1
if(-not $p){ 'NO PROCESS'; exit 1 }
$p.Refresh(); $h = $p.MainWindowHandle
if($h -eq 0){ 'NO WINDOW'; exit 1 }
$root = [System.Windows.Automation.AutomationElement]::FromHandle($h)
$all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
$lines = foreach($e in $all){
  $n = $e.Current.Name
  if([string]::IsNullOrWhiteSpace($n)){ continue }
  if($n -match '[\u4e00-\u9fff]'){ $n }
}
$lines | Sort-Object -Unique | Set-Content $Out -Encoding utf8
Write-Output ('HAN=' + ($lines | Sort-Object -Unique).Count)
