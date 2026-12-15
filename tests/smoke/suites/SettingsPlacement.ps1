using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/SettingsWindow.ps1"
. "$PSScriptRoot/../fixture/WindowFrame.ps1"

function WorkAreaSize($work, $dpi, $widthDips, $heightDips) {
    $scale = $dpi / 96.0
    [Drawing.Size]::new(
        [Math]::Min($work.Width, [int][Math]::Truncate($widthDips * $scale)),
        [Math]::Min($work.Height, [int][Math]::Truncate($heightDips * $scale)))
}

function OpenAndCheckPlacement($viewerGeo, [ValidateSet('Center','TopLeft','BottomRight')]$placement) {
    # Restoring a narrow viewer can collapse the sidebar that contains the Settings button.
    if ($toggle.Current.ToggleState -ne 'On') { $toggle.Toggle() }
    $settings = OpenSettings
    [void](WaitFor 'initial Settings page' { FindId AppearancePageHeading $settings })
    $settingsGeo = GetWindowFrameGeometry ([IntPtr]$settings.Current.NativeWindowHandle)
    $work = $viewerGeo.WorkArea
    $size = WorkAreaSize $work $viewerGeo.WindowDpi 920 560
    switch ($placement) {
        Center {
            $x = ($viewerGeo.Window.Left + $viewerGeo.Window.Right - $size.Width) / 2.0
            $y = ($viewerGeo.Window.Top + $viewerGeo.Window.Bottom - $size.Height) / 2.0
        }
        TopLeft { $x = $work.Left; $y = $work.Top }
        BottomRight { $x = $work.Right - $size.Width; $y = $work.Bottom - $size.Height }
    }
    $bounds = $settingsGeo.Window
    if ($settingsGeo.IsZoomed -or $settingsGeo.MonitorDevice -cne $viewerGeo.MonitorDevice -or
        $settingsGeo.WindowDpi -ne $viewerGeo.WindowDpi -or $bounds.Size -ne $size -or !$work.Contains($bounds) -or
        [Math]::Abs($bounds.Left - $x) -gt 1 -or [Math]::Abs($bounds.Top - $y) -gt 1) {
        throw "Expected initial Settings at ($x,$y) $size over $(FormatWindowFrameGeometry $viewerGeo); got $(FormatWindowFrameGeometry $settingsGeo)"
    }
    Write-Host "Verified initial Settings ($placement): $(FormatWindowFrameGeometry $settingsGeo)"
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
    if (!($monitors | Where-Object { $_.Origin.X -lt 0 -or $_.Origin.Y -lt 0 })) {
        Write-Host 'Negative-origin Settings placement coverage unavailable: no display starts left of or above the primary.'
    }
    if ($monitors.Count -gt 1) { $monitors += $monitors[0] }
    foreach ($monitor in $monitors) {
        [void](MoveRestoredWindowToMonitor $hwnd $monitor)
        $pattern.SetWindowVisualState('Maximized')
        $maximizedGeo = WaitFor "main window maximized on $($monitor.DeviceName)" {
            $geo = GetWindowFrameGeometry $hwnd
            if ($geo.IsZoomed -and $geo.MonitorDevice -ceq $monitor.DeviceName -and
                $geo.WindowDpi -eq $monitor.Dpi -and $geo.Window.Contains($monitor.WorkArea)) { $geo }
        }
        CloseSettings (OpenAndCheckPlacement $maximizedGeo Center)
        $pattern.SetWindowVisualState('Normal')
        [void](WaitFor 'main window restored' { $pattern.Current.WindowVisualState -eq 'Normal' })

        # Centering over a smaller viewer in the corner would put Settings outside the work area.
        $work = $monitor.WorkArea
        $size = WorkAreaSize $work $monitor.Dpi 840 480
        [PorchlightChrome]::Resize($hwnd, $size.Width, $size.Height)
        $topLeftGeo = MoveRestoredWindowToOrigin $hwnd $work.Location $monitor
        $settings = OpenAndCheckPlacement $topLeftGeo TopLeft
        CheckReactivation $settings $work
        CloseSettings $settings

        $bottomRight = [Drawing.Point]::new($work.Right - $size.Width, $work.Bottom - $size.Height)
        $bottomRightGeo = MoveRestoredWindowToOrigin $hwnd $bottomRight $monitor
        CloseSettings (OpenAndCheckPlacement $bottomRightGeo BottomRight)
    }
}
