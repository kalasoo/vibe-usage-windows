# Acts on one control of a window through UI Automation, by its Narrator
# name: selects a radio button (a settings page), toggles a switch or
# invokes a button. No pointer or keyboard input. Prints what it did, or
# 「not found」. Runs under Windows PowerShell 5.1, which always has the UI
# Automation client. Runner only.
param(
    [Parameter(Mandatory = $true)][int]$ProcessId,
    [Parameter(Mandatory = $true)][string]$WindowName,
    [Parameter(Mandatory = $true)][string]$Name,
    [switch]$ReadButtonPrefix
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$A = [System.Windows.Automation.AutomationElement]
$scope = [System.Windows.Automation.TreeScope]
$window = New-Object System.Windows.Automation.AndCondition(
    (New-Object System.Windows.Automation.PropertyCondition($A::ProcessIdProperty, $ProcessId)),
    (New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, $WindowName)))
$named = New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, $Name)
# A label and its button can share a name: act on the first element that is a control.
$found = $false
foreach ($w in $A::RootElement.FindAll($scope::Children, $window)) {
    if ($ReadButtonPrefix) {
        $buttons = New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)
        foreach ($b in $w.FindAll($scope::Descendants, $buttons)) {
            if ($b.Current.Name.StartsWith($Name)) { $b.Current.Name; exit 0 }
        }
        continue
    }
    foreach ($e in $w.FindAll($scope::Descendants, $named)) {
        $found = $true
        $pattern = $null
        if ($e.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$pattern)) { $pattern.Select(); 'selected'; exit 0 }
        if ($e.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$pattern)) { $pattern.Invoke(); 'invoked'; exit 0 }
        if ($e.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$pattern)) { $pattern.Toggle(); 'toggled'; exit 0 }
    }
}
if ($found) { 'no pattern' } else { 'not found' }
exit 1
