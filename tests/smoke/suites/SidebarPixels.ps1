. "$PSScriptRoot/../fixture/ToggleSidebarWithViewer.ps1"
$sidebarPixelSampler = Join-Path $PSScriptRoot '../Test-SidebarPixels.ps1'

function MeasureSidebarPixels([switch]$Instant, $Baseline) {
    # Both arms start on the same painted terminal with the sidebar closed (wide grid).
    SelectSpace core-local Personal $personal t75
    ToggleSidebarWithViewer
    & $sidebarPixelSampler -Hwnd $hwnd -Frame (FindId WorkspaceFrame) -Toggle $toggle `
        -State $state -Instant:$Instant -Baseline $Baseline
}

# Probe the painted terminal itself, not the native scrollbar indicator at the same edge.
$settingsFile = New-TemporaryFile
try {
    Set-Content -LiteralPath $settingsFile.FullName -Value '[terminal]', 'scrollbar_visibility = "Hidden"'
    $instantTimings = Invoke-SmokeFixture -SettingsPath $settingsFile.FullName -Instant -PaintCells -Test { MeasureSidebarPixels -Instant }
    Invoke-SmokeFixture -SettingsPath $settingsFile.FullName -PaintCells -Test { MeasureSidebarPixels -Baseline $instantTimings }
} finally { Remove-Item -LiteralPath $settingsFile.FullName }
