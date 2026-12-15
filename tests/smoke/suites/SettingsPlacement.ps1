using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/SettingsWindow.ps1"
. "$PSScriptRoot/../fixture/WindowFrame.ps1"

function OpenAndCheckPlacement($main) {
    # Restoring a narrow viewer can collapse the sidebar that contains the Settings button.
    if ($toggle.Current.ToggleState -ne 'On') { $toggle.Toggle() }
    $settings = OpenSettings
    [void](WaitFor 'initial Settings page' { FindId AppearancePageHeading $settings })
    $actual = GetWindowFrameGeometry ([IntPtr]$settings.Current.NativeWindowHandle)
    $work = $main.WorkArea
    $scale = $main.WindowDpi / 96.0
    $width = [Math]::Min($work.Width, [int][Math]::Truncate(920 * $scale))
    $height = [Math]::Min($work.Height, [int][Math]::Truncate(560 * $scale))
    # The maximized viewer and Settings should share a center. In the corner they share an origin.
    $x = $work.Left
    $y = $work.Top
    if ($main.IsZoomed) {
        $x = ($main.Window.Left + $main.Window.Right - $width) / 2.0
        $y = ($main.Window.Top + $main.Window.Bottom - $height) / 2.0
    }
    $bounds = $actual.Window
    if ($actual.IsZoomed -or $actual.MonitorDevice -cne $main.MonitorDevice -or $actual.WindowDpi -ne $main.WindowDpi -or
        $bounds.Width -ne $width -or $bounds.Height -ne $height -or !$work.Contains($bounds) -or
        [Math]::Abs($bounds.Left - $x) -gt 1 -or [Math]::Abs($bounds.Top - $y) -gt 1) {
        throw "Expected initial Settings at ($x,$y,${width}x$height) over $(FormatWindowFrameGeometry $main); got $(FormatWindowFrameGeometry $actual)"
    }
    Write-Host "Verified initial Settings: $(FormatWindowFrameGeometry $actual)"
    $settings
}

function CheckReactivation($settings, $work) {
    $handle = [IntPtr]$settings.Current.NativeWindowHandle
    $initial = SaveWindowRect $handle
    $width = [int]($initial.Width * 0.8)
    $height = [int]($initial.Height * 0.8)
    $chosen = NewScreenRect ($work.Right - $width) ($work.Bottom - $height) $width $height
    RestoreWindowNotTopMost $handle $chosen
    [void](WaitFor 'Settings moved and resized' { (SaveWindowRect $handle) -eq $chosen })
    ActivateFixtureWindow
    $again = OpenSettings -WaitForActivation
    if ([IntPtr]$again.Current.NativeWindowHandle -ne $handle -or (SaveWindowRect $handle) -ne $chosen) {
        throw 'Reactivating Settings replaced the window or reset its bounds'
    }
}

Invoke-SmokeFixture -Instant -Test {
    $pattern = $root.GetCurrentPattern([WindowPattern]::Pattern)
    $monitors = @(GetDesktopMonitors | Sort-Object IsPrimary -Descending)
    if (($monitors.Dpi | Select-Object -Unique).Count -lt 2) {
        Write-Host 'Mixed-DPI Settings placement coverage unavailable: all displays have the same scale.'
    }
    if ($monitors.Count -gt 1) { $monitors += $monitors[0] }
    foreach ($monitor in $monitors) {
        [void](MoveRestoredWindowToMonitor $hwnd $monitor)
        $pattern.SetWindowVisualState('Maximized')
        $main = WaitFor "main window maximized on $($monitor.DeviceName)" {
            $geo = GetWindowFrameGeometry $hwnd
            if ($geo.IsZoomed -and $geo.MonitorDevice -ceq $monitor.DeviceName -and
                $geo.WindowDpi -eq $monitor.Dpi -and $geo.Window.Contains($monitor.WorkArea)) { $geo }
        }
        CloseSettings (OpenAndCheckPlacement $main)
        $pattern.SetWindowVisualState('Normal')
        [void](WaitFor 'main window restored' { $pattern.Current.WindowVisualState -eq 'Normal' })

        # Centering over a smaller viewer in the corner would put Settings outside the work area.
        $work = $monitor.WorkArea
        $scale = $monitor.Dpi / 96.0
        $width = [Math]::Min($work.Width, [int](840 * $scale))
        $height = [Math]::Min($work.Height, [int](480 * $scale))
        [PorchlightChrome]::Resize($hwnd, $width, $height)
        $corner = MoveRestoredWindowToOrigin $hwnd $work.Location $monitor
        $settings = OpenAndCheckPlacement $corner
        CheckReactivation $settings $work
        CloseSettings $settings
    }
}
