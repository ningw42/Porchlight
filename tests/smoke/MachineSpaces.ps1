#requires -Version 7.4
# Run from PowerShell on an interactive Windows desktop. Omit -Suite for all standard checks.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Exe,
    [ValidateRange(0,96)][int]$MeasureSwitchTabs,
    [ValidateRange(2,30)][int]$ViewerLifetimeBatches = 2,
    [ValidateSet('Default','Select','Browse')][string]$Startup = 'Default',
    [switch]$CheckFocus,
    [switch]$CheckSidebarPixels,
    [switch]$CheckMachineHover,
    [switch]$CheckAgentHover,
    [switch]$CheckShortcutHover,
    [ValidateNotNullOrEmpty()][ValidateSet('Settings','SettingsFocus','SettingsPlacement','SettingsLayout','SettingsColors','SettingsCursor','SettingsTypography','SettingsPersistence','SettingsNotifications','SettingsShortcuts','SettingsSelection','Shortcuts',
        'Sidebar','SpaceRows','Spaces','Backstage','Agents','AgentNotices','BackgroundNotifications','TabClose','ShellExit','TerminalResize','WarmSwitch','Hyperlinks','MultiView','BackendIndependence','SidebarPixels','ViewerLifetime','ViewerRecovery','PreviewLifetime','FontRendering')]
    [string[]]$Suite = @('Settings','Sidebar','SpaceRows','Spaces','Backstage','Agents','AgentNotices','BackgroundNotifications','TabClose','ShellExit','TerminalResize','WarmSwitch')
)
$ErrorActionPreference = 'Stop'
if ($MeasureSwitchTabs -and ($CheckSidebarPixels -or $PSBoundParameters.ContainsKey('Suite'))) {
    throw 'Run -MeasureSwitchTabs separately from -Suite or -CheckSidebarPixels.'
}
$exePath = (Get-Item -LiteralPath $Exe).FullName
$localHostName = [System.Net.Dns]::GetHostName()
. "$PSScriptRoot/fixture/Viewer.ps1"
. "$PSScriptRoot/fixture/NotificationRegistration.ps1"
$mainWindowLaunches = [Collections.Generic.List[object]]::new()
$oldThreadDpi = [PorchlightChrome]::SetThreadDpiAwarenessContext([IntPtr](-4))
try {
    Assert-NotificationRegistrationUnchanged $exePath {
        if ($MeasureSwitchTabs) {
            & "$PSScriptRoot/suites/SwitchBenchmark.ps1"
        } else {
            if ($CheckSidebarPixels -and 'SidebarPixels' -notin $Suite) { $Suite += 'SidebarPixels' }
            $expanded = foreach ($name in $Suite) {
                if ($name -eq 'Settings') {
                    'SettingsPlacement','SettingsLayout','SettingsColors','SettingsCursor','SettingsTypography','SettingsPersistence','SettingsNotifications','SettingsShortcuts'
                    if ($CheckFocus) { 'SettingsFocus' }
                } else { $name }
            }
            foreach ($name in $expanded | Select-Object -Unique -CaseInsensitive) {
                Write-Host "Running smoke suite: $name"
                & "$PSScriptRoot/suites/$name.ps1"
                Write-Host "Passed: $name"
            }
        }
    }
} finally {
    [void][PorchlightChrome]::SetThreadDpiAwarenessContext($oldThreadDpi)
}

# Count only fresh launches, not the monitors visited by subsequent move/restore checks.
if (@($mainWindowLaunches.WindowDpi | Select-Object -Unique).Count -lt 2) {
    Write-Host 'Mixed-DPI MainWindow launch coverage unavailable: fresh windows were observed at fewer than two DPIs.'
}
if (!($mainWindowLaunches | Where-Object { $_.WorkArea.Left -lt 0 -or $_.WorkArea.Top -lt 0 })) {
    Write-Host 'Negative-origin MainWindow launch coverage unavailable: no fresh window opened in a work area left of or above the primary.'
}
