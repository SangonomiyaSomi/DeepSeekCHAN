Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$p = Get-Process DeepSeekCHAN -ErrorAction SilentlyContinue | Select-Object -First 1
if(-not $p){ 'NO PROCESS'; exit }
$root=[System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
$all=$root.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.Condition]::TrueCondition)
$found=@()
foreach($e in $all){
  $n=$e.Current.Name
  if($n -and ($n.Contains('选择一个软件包') -or $n -eq '详细信息' -or $n -eq '软件包 ID')){ $r=$e.Current.BoundingRectangle; $found += ($n + ' => ' + [int]$r.X + ',' + [int]$r.Y + ' ' + [int]$r.Width + 'x' + [int]$r.Height) }
}
$found | Select-Object -First 10
