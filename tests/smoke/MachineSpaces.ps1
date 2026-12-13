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
    [ValidateNotNullOrEmpty()][ValidateSet('Settings','SettingsFocus','SettingsLayout','SettingsColors','SettingsCursor','SettingsTypography','SettingsPersistence','SettingsSelection',
        'Sidebar','Spaces','Agents','AgentNotices','BackgroundNotifications','TabClose','TerminalResize','SidebarPixels','ViewerLifetime','ViewerRecovery','PreviewLifetime','FontRendering')]
    [string[]]$Suite = @('Settings','Sidebar','Spaces','Agents','AgentNotices','BackgroundNotifications','TabClose','TerminalResize')
)
$ErrorActionPreference = 'Stop'
if ($MeasureSwitchTabs -and ($CheckSidebarPixels -or $PSBoundParameters.ContainsKey('Suite'))) {
    throw 'Run -MeasureSwitchTabs separately from -Suite or -CheckSidebarPixels.'
}
$exePath = (Get-Item -LiteralPath $Exe).FullName
. "$PSScriptRoot/fixture/Viewer.ps1"
. "$PSScriptRoot/fixture/NotificationRegistration.ps1"
$registrationBefore = [FixtureNotificationRegistration]::Snapshot($exePath)

$suitesPassed = $false
try {
    if ($MeasureSwitchTabs) {
        & "$PSScriptRoot/suites/SwitchBenchmark.ps1"
    } else {
        if ($CheckSidebarPixels -and 'SidebarPixels' -notin $Suite) { $Suite += 'SidebarPixels' }
        $expanded = foreach ($name in $Suite) {
            if ($name -eq 'Settings') {
                'SettingsLayout','SettingsColors','SettingsCursor','SettingsTypography','SettingsPersistence'
                if ($CheckFocus) { 'SettingsFocus' }
            } else { $name }
        }
        foreach ($name in $expanded | Select-Object -Unique -CaseInsensitive) {
            Write-Host "Running smoke suite: $name"
            & "$PSScriptRoot/suites/$name.ps1"
            Write-Host "Passed: $name"
        }
    }
    $suitesPassed = $true
} finally {
    try {
        if ([FixtureNotificationRegistration]::Snapshot($exePath) -cne $registrationBefore) {
            throw 'The fixture changed its Windows notification registration in HKCU'
        }
    } catch {
        if ($suitesPassed) { throw }
        Write-Warning $_ # Preserve the original suite failure as well.
    }
}
