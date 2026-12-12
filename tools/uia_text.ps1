Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$p = Get-Process DeepSeekCHAN -ErrorAction SilentlyContinue | Select-Object -First 1
if(-not $p){ 'NO PROCESS'; exit 1 }
$root = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
$cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::Text)
$all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants,$cond)
$names = foreach($e in $all){ $e.Current.Name }
$names | Where-Object { $_ -match 'Memory|MB|Device-Local|Host' } | Select-Object -First 40
