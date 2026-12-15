. "$PSScriptRoot/ThemePixels.ps1"

function EnsureWindowFrameHelpers {
    if ('PorchlightSmoke.WindowFrame' -as [type]) { return }
    Add-Type -Namespace PorchlightSmoke -Name WindowFrame -MemberDefinition @'
[StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
[StructLayout(LayoutKind.Sequential)] public struct NativePoint { public int X, Y; }
[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
public struct MonitorInfoEx {
    public int Size;
    public Rect Monitor;
    public Rect Work;
    public uint Flags;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
}
public delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref Rect lprcMonitor, IntPtr dwData);

[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
[DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hwnd, out Rect rect);
[DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr hwnd, ref NativePoint point);
[DllImport("user32.dll")] public static extern bool IsZoomed(IntPtr hwnd);
[DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
[DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfoEx info);
[DllImport("user32.dll")] public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);
[DllImport("shcore.dll")] public static extern int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);

public static System.Collections.Generic.List<IntPtr> EnumerateMonitorHandles() {
    var list = new System.Collections.Generic.List<IntPtr>();
    EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr hdc, ref Rect rc, IntPtr data) => {
        list.Add(hMon);
        return true;
    }, IntPtr.Zero);
    return list;
}
'@
}

function ConvertFrameRect($rect) {
    NewScreenRect $rect.Left $rect.Top ($rect.Right - $rect.Left) ($rect.Bottom - $rect.Top)
}

function ReadMonitorDetails([IntPtr]$hMonitor) {
    EnsureWindowFrameHelpers
    $info = New-Object PorchlightSmoke.WindowFrame+MonitorInfoEx
    $info.Size = [Runtime.InteropServices.Marshal]::SizeOf($info)
    if (![PorchlightSmoke.WindowFrame]::GetMonitorInfoW($hMonitor, [ref]$info)) {
        throw "Could not read monitor info for $hMonitor"
    }
    $dpiX = 0u; $dpiY = 0u
    if ([PorchlightSmoke.WindowFrame]::GetDpiForMonitor($hMonitor, 0, [ref]$dpiX, [ref]$dpiY) -ne 0) {
        throw "Could not read monitor DPI for $($info.DeviceName)"
    }
    [pscustomobject]@{
        Handle = $hMonitor
        DeviceName = $info.DeviceName
        IsPrimary = ($info.Flags -band 1) -ne 0
        Dpi = [int]$dpiY
        ScalePct = [int][Math]::Round($dpiY * 100.0 / 96.0)
        Bounds = ConvertFrameRect $info.Monitor
        WorkArea = ConvertFrameRect $info.Work
    }
}

function GetDesktopMonitors {
    EnsureWindowFrameHelpers
    WithPerMonitorDpi {
        foreach ($hMon in [PorchlightSmoke.WindowFrame]::EnumerateMonitorHandles()) {
            ReadMonitorDetails $hMon
        }
    }
}

function GetWindowFrameGeometry([IntPtr]$targetHwnd) {
    EnsureWindowFrameHelpers
    WithPerMonitorDpi {
        $winRect = New-Object PorchlightSmoke.WindowFrame+Rect
        $clientSize = New-Object PorchlightSmoke.WindowFrame+Rect
        $origin = New-Object PorchlightSmoke.WindowFrame+NativePoint
        if (![PorchlightSmoke.WindowFrame]::GetWindowRect($targetHwnd, [ref]$winRect) -or
            ![PorchlightSmoke.WindowFrame]::GetClientRect($targetHwnd, [ref]$clientSize) -or
            ![PorchlightSmoke.WindowFrame]::ClientToScreen($targetHwnd, [ref]$origin)) {
            throw "Could not read physical window/client bounds for $targetHwnd"
        }
        $window = ConvertFrameRect $winRect
        $client = NewScreenRect $origin.X $origin.Y $clientSize.Right $clientSize.Bottom
        $hMon = [PorchlightSmoke.WindowFrame]::MonitorFromWindow($targetHwnd, 2)
        $mon = ReadMonitorDetails $hMon
        $winDpi = [int][PorchlightChrome]::GetDpiForWindow($targetHwnd)
        [pscustomobject]@{
            IsZoomed = [PorchlightSmoke.WindowFrame]::IsZoomed($targetHwnd)
            WindowDpi = $winDpi
            MonitorDevice = $mon.DeviceName
            MonitorPrimary = $mon.IsPrimary
            MonitorDpi = $mon.Dpi
            MonitorScalePct = $mon.ScalePct
            WorkArea = $mon.WorkArea
            Window = $window
            Client = $client
            Insets = [pscustomobject]@{
                Left = $client.Left - $window.Left
                Top = $client.Top - $window.Top
                Right = $window.Right - $client.Right
                Bottom = $window.Bottom - $client.Bottom
            }
            TopGap = $client.Top - $mon.WorkArea.Top
            HeightDelta = $client.Height - $mon.WorkArea.Height
        }
    }
}

function FormatWindowFrameGeometry($geo) {
    "monitor=$($geo.MonitorDevice)($($geo.MonitorScalePct)%/$($geo.MonitorDpi)dpi,primary=$($geo.MonitorPrimary)) " +
    "winDpi=$($geo.WindowDpi) zoomed=$($geo.IsZoomed) " +
    "work=($($geo.WorkArea.Left),$($geo.WorkArea.Top),$($geo.WorkArea.Width)x$($geo.WorkArea.Height)) " +
    "window=($($geo.Window.Left),$($geo.Window.Top),$($geo.Window.Width)x$($geo.Window.Height)) " +
    "client=($($geo.Client.Left),$($geo.Client.Top),$($geo.Client.Width)x$($geo.Client.Height)) " +
    "insets=($($geo.Insets.Left),$($geo.Insets.Top),$($geo.Insets.Right),$($geo.Insets.Bottom)) " +
    "topGap=$($geo.TopGap) heightDelta=$($geo.HeightDelta)"
}

function AssertRestoredExtendedFrame([IntPtr]$targetHwnd, [int]$expectedDpi, $expectedGeo, [string]$stageLabel, [scriptblock]$CheckChrome) {
    $capture = @{ Last = '<none>' }
    try {
        return WaitFor "$stageLabel geometry at $expectedDpi DPI" {
            $geo = GetWindowFrameGeometry $targetHwnd
            $capture.Last = FormatWindowFrameGeometry $geo
            if ($geo.IsZoomed -or $geo.WindowDpi -ne $expectedDpi -or $geo.MonitorDpi -ne $expectedDpi) { return }
            if (![PorchlightChrome]::HasMaximizeBox($targetHwnd)) { return }
            if ($geo.Client.Top -ne $geo.Window.Top -or $geo.Insets.Left -le 0 -or $geo.Insets.Right -le 0 -or $geo.Insets.Bottom -le 0) { return }
            if ($expectedGeo -and ($geo.Window.Left -ne $expectedGeo.Window.Left -or $geo.Window.Top -ne $expectedGeo.Window.Top -or
                $geo.Window.Width -ne $expectedGeo.Window.Width -or $geo.Window.Height -ne $expectedGeo.Window.Height -or
                $geo.Client.Left -ne $expectedGeo.Client.Left -or $geo.Client.Top -ne $expectedGeo.Client.Top -or
                $geo.Client.Width -ne $expectedGeo.Client.Width -or $geo.Client.Height -ne $expectedGeo.Client.Height)) { return }
            if (!(& $CheckChrome)) { return }
            $geo
        }
    } catch {
        throw "$($_.Exception.Message) [$($capture.Last)]"
    }
}

function MoveRestoredWindowToMonitor([IntPtr]$targetHwnd, $monitor) {
    WithPerMonitorDpi {
        $geo = GetWindowFrameGeometry $targetHwnd
        $x = $monitor.WorkArea.Left + [Math]::Max(0, [int](($monitor.WorkArea.Width - $geo.Window.Width) / 2))
        $y = $monitor.WorkArea.Top + [Math]::Max(0, [int](($monitor.WorkArea.Height - $geo.Window.Height) / 2))
        # SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE: let WM_DPICHANGED scale the restored frame naturally.
        if (![PorchlightSmoke.ScreenPixels]::SetWindowPos($targetHwnd, [IntPtr]::Zero, $x, $y, 0, 0, 0x0015)) {
            throw "Could not move restored window to $($monitor.DeviceName)"
        }
    }
    WaitFor "window moved to $($monitor.DeviceName) ($($monitor.Dpi) DPI)" {
        $geo = GetWindowFrameGeometry $targetHwnd
        if (!$geo.IsZoomed -and $geo.MonitorDevice -ceq $monitor.DeviceName -and $geo.WindowDpi -eq $monitor.Dpi) { $geo }
    }
}

function SetRestoredWindowBounds([IntPtr]$targetHwnd, $bounds, [int]$expectedDpi) {
    WithPerMonitorDpi {
        if (![PorchlightSmoke.ScreenPixels]::SetWindowPos(
            $targetHwnd, [IntPtr]::Zero, $bounds.Left, $bounds.Top, 0, 0, 0x0015)) {
            throw 'Could not move window back to target monitor'
        }
    }
    [void](WaitFor "window DPI $expectedDpi before restoring exact bounds" {
        [int][PorchlightChrome]::GetDpiForWindow($targetHwnd) -eq $expectedDpi
    })
    WithPerMonitorDpi {
        if (![PorchlightSmoke.ScreenPixels]::SetWindowPos(
            $targetHwnd, [IntPtr]::Zero, $bounds.Left, $bounds.Top, $bounds.Width, $bounds.Height, 0x0014)) {
            throw 'Could not restore window bounds'
        }
    }
    WaitFor "restored window bounds ($($bounds.Left),$($bounds.Top),$($bounds.Width)x$($bounds.Height)) at $expectedDpi DPI" {
        $geo = GetWindowFrameGeometry $targetHwnd
        if (!$geo.IsZoomed -and $geo.WindowDpi -eq $expectedDpi -and
            $geo.Window.Left -eq $bounds.Left -and $geo.Window.Top -eq $bounds.Top -and
            $geo.Window.Width -eq $bounds.Width -and $geo.Window.Height -eq $bounds.Height) { $geo }
    }
}

function AssertMaximizedTopRowMatchesPolarity([IntPtr]$targetHwnd, [int]$spanLeft, [int]$spanRight, [int]$workTop, [string]$expectedPolarity, [string]$label) {
    if (WindowsHighContrastEnabled) {
        Write-Host "Skipping $label top-row pixel check: Windows High Contrast is active."
        return
    }
    $sampleW = [Math]::Min(32, $spanRight - $spanLeft)
    if ($sampleW -lt 8) { throw "Title-bar drag span too narrow for $label top-row sample ($spanLeft..$spanRight)" }
    $sampleX = $spanLeft
    WithPerMonitorDpi {
        $pt = [Drawing.Point]::Empty
        if ([PorchlightSmoke.ScreenPixels]::GetCursorPos([ref]$pt) -and
            $pt.Y -ge $workTop - 2 -and $pt.Y -le $workTop + 16 -and
            $pt.X -ge $sampleX - 4 -and $pt.X -le $sampleX + $sampleW + 4) {
            $altX = $spanRight - $sampleW
            if ($pt.X -lt $altX - 4 -or $pt.X -gt $altX + $sampleW + 4) { $sampleX = $altX }
        }
        if (![PorchlightSmoke.ScreenPixels]::SetWindowPos($targetHwnd, [intptr](-1), 0, 0, 0, 0, 0x0013)) {
            throw "Could not bring maximized window topmost for $label"
        }
    }
    $state = @{ Last = $null }
    try {
        [void](WaitFor "$label top 2px row continuous ($expectedPolarity)" {
            [PorchlightSmoke.ScreenPixels]::DwmFlush()
            $topSample = MeasureThemeRegion $targetHwnd (NewScreenRect $sampleX $workTop $sampleW 2)
            $innerSample = MeasureThemeRegion $targetHwnd (NewScreenRect $sampleX ($workTop + 6) $sampleW 4)
            $state.Last = [pscustomobject]@{ Expected = $expectedPolarity; Top = $topSample; Inner = $innerSample }
            (Test-SurfacePolarity $topSample $expectedPolarity) -and
                (Test-SurfacePolarity $innerSample $expectedPolarity) -and
                [Math]::Abs($topSample.Median - $innerSample.Median) -le 6.0
        })
    } catch {
        $detail = if ($state.Last) { $state.Last | ConvertTo-Json -Compress -Depth 4 } else { '<none>' }
        throw "$($_.Exception.Message) [last sample: $detail]"
    } finally {
        WithPerMonitorDpi {
            [void][PorchlightSmoke.ScreenPixels]::SetWindowPos($targetHwnd, [intptr](-2), 0, 0, 0, 0, 0x0013)
        }
    }
}

function AssertMaximizedExtendedWindow([IntPtr]$targetHwnd, $windowElement, $monitor, [string]$expectedPolarity, [string]$stageLabel, [scriptblock]$InspectChrome) {
    $windowPattern = $windowElement.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)
    $capture = @{ Last = '<none>' }
    $settled = $null
    try {
        $settled = WaitFor "$stageLabel aligned to $($monitor.DeviceName) ($($monitor.ScalePct)% / $($monitor.Dpi) DPI)" {
            $geo = GetWindowFrameGeometry $targetHwnd
            $vs = $windowPattern.Current.WindowVisualState
            if ($vs -ne 'Maximized') {
                $capture.Last = "$(FormatWindowFrameGeometry $geo) visualState=$vs"
                return
            }
            # Guard against UIA coordinate virtualization on mixed-DPI displays.
            $uiaBounds = $windowElement.Current.BoundingRectangle
            if ($uiaBounds.IsEmpty -or [Math]::Abs($uiaBounds.Left - $geo.Window.Left) -gt 1 -or [Math]::Abs($uiaBounds.Top - $geo.Window.Top) -gt 1) {
                $capture.Last = "$(FormatWindowFrameGeometry $geo) uiaWindow=$uiaBounds [UIA/Win32 coordinate mismatch]"
                return
            }
            $probe = & $InspectChrome $geo $monitor
            if (!$probe) {
                $capture.Last = "$(FormatWindowFrameGeometry $geo) [awaiting chrome layout]"
                return
            }
            $capture.Last = "$(FormatWindowFrameGeometry $geo) $($probe.Detail)"
            if (!$geo.IsZoomed -or $geo.MonitorDevice -cne $monitor.DeviceName -or $geo.WindowDpi -ne $monitor.Dpi) { return }
            if ($geo.Client.Left -ne $monitor.WorkArea.Left -or $geo.Client.Top -ne $monitor.WorkArea.Top -or
                $geo.Client.Width -ne $monitor.WorkArea.Width -or $geo.Client.Height -ne $monitor.WorkArea.Height) { return }
            if (![PorchlightChrome]::HasMaximizeBox($targetHwnd) -or !$probe.Ok) { return }
            [pscustomobject]@{ Geo = $geo; SpanLeft = $probe.SpanLeft; SpanRight = $probe.SpanRight; DragTopX = $probe.DragTopX }
        }
    } catch {
        throw "$($_.Exception.Message) [$($capture.Last)]"
    }
    AssertMaximizedTopRowMatchesPolarity $targetHwnd $settled.SpanLeft $settled.SpanRight $monitor.WorkArea.Top $expectedPolarity $stageLabel
    Write-Host "Verified $stageLabel : $(FormatWindowFrameGeometry $settled.Geo)"
    $settled
}

function Invoke-MixedDpiMaximizeRoundTrip(
    [IntPtr]$targetHwnd,
    $windowElement,
    [string]$windowName,
    [string]$expectedPolarity,
    [scriptblock]$CheckRestoredChrome,
    [scriptblock]$PrepareRestored,
    [scriptblock]$GetRestoredDragPoint,
    [scriptblock]$InvokeMaximizeButton,
    [scriptblock]$InvokeRestoreButton,
    [scriptblock]$InspectMaximizedChrome,
    [scriptblock]$ExerciseWhileMaximizedOnOther = $null) {

    $windowPattern = $windowElement.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)
    $monitors = @(GetDesktopMonitors)
    $initialGeo = AssertRestoredExtendedFrame $targetHwnd ([int][PorchlightChrome]::GetDpiForWindow($targetHwnd)) $null "initial $windowName" $CheckRestoredChrome
    $homeMonitor = $monitors | Where-Object { $_.DeviceName -ceq $initialGeo.MonitorDevice } | Select-Object -First 1
    if (!$homeMonitor) { throw "Could not match $windowName monitor $($initialGeo.MonitorDevice)" }

    # Maximize via caption button and restore via top-row caption double-click on the home display.
    & $InvokeMaximizeButton
    $homeMax = AssertMaximizedExtendedWindow $targetHwnd $windowElement $homeMonitor $expectedPolarity "$windowName maximized on home display" $InspectMaximizedChrome
    [PorchlightChrome]::DoubleClickCaption($targetHwnd, $homeMax.DragTopX, $homeMonitor.WorkArea.Top + 1)
    [void](WaitFor "$windowName restored via top-row double-click on home display" { $windowPattern.Current.WindowVisualState -eq 'Normal' })
    [void](AssertRestoredExtendedFrame $targetHwnd $homeMonitor.Dpi $initialGeo "$windowName restored on home display" $CheckRestoredChrome)
    if ($PrepareRestored) { & $PrepareRestored 'home display' }

    $otherMonitor = $monitors | Where-Object { $_.Dpi -ne $homeMonitor.Dpi } | Select-Object -First 1
    if (!$otherMonitor) {
        Write-Host "Mixed-DPI $windowName coverage unavailable: $($monitors.Count) display(s) all at $($homeMonitor.Dpi) DPI ($($homeMonitor.ScalePct)%). Single-DPI maximized alignment verified."
        return
    }

    Write-Host ("Testing $windowName across mixed-DPI displays: home=$($homeMonitor.DeviceName)($($homeMonitor.ScalePct)%/$($homeMonitor.Dpi)dpi,work=$($homeMonitor.WorkArea.Left),$($homeMonitor.WorkArea.Top),$($homeMonitor.WorkArea.Width)x$($homeMonitor.WorkArea.Height)) " +
        "<-> other=$($otherMonitor.DeviceName)($($otherMonitor.ScalePct)%/$($otherMonitor.Dpi)dpi,work=$($otherMonitor.WorkArea.Left),$($otherMonitor.WorkArea.Top),$($otherMonitor.WorkArea.Width)x$($otherMonitor.WorkArea.Height))")

    # Direction 1: move restored home -> other, maximize via caption double-click, run window-specific exercises, and cycle restore/maximize.
    [void](MoveRestoredWindowToMonitor $targetHwnd $otherMonitor)
    $restoredOther = AssertRestoredExtendedFrame $targetHwnd $otherMonitor.Dpi $null "$windowName restored on secondary-DPI display" $CheckRestoredChrome
    if ($PrepareRestored) { & $PrepareRestored 'secondary-DPI display' }

    $dragOther = & $GetRestoredDragPoint
    [PorchlightChrome]::DoubleClickCaption($targetHwnd, $dragOther.X, $dragOther.Y)
    [void](AssertMaximizedExtendedWindow $targetHwnd $windowElement $otherMonitor $expectedPolarity "$windowName maximized on secondary-DPI display (double-click)" $InspectMaximizedChrome)

    if ($ExerciseWhileMaximizedOnOther) {
        & $ExerciseWhileMaximizedOnOther $otherMonitor
    }

    & $InvokeRestoreButton
    [void](WaitFor "$windowName restored via button on secondary-DPI display" { $windowPattern.Current.WindowVisualState -eq 'Normal' })
    [void](AssertRestoredExtendedFrame $targetHwnd $otherMonitor.Dpi $restoredOther "$windowName restored after cycle on secondary-DPI display" $CheckRestoredChrome)
    if ($PrepareRestored) { & $PrepareRestored 'secondary-DPI display after restore' }

    & $InvokeMaximizeButton
    $otherMax = AssertMaximizedExtendedWindow $targetHwnd $windowElement $otherMonitor $expectedPolarity "$windowName re-maximized on secondary-DPI display" $InspectMaximizedChrome

    # Direction 2: restore via top-row caption double-click, return other -> home, and verify restored + maximized geometry.
    [PorchlightChrome]::DoubleClickCaption($targetHwnd, $otherMax.DragTopX, $otherMonitor.WorkArea.Top + 1)
    [void](WaitFor "$windowName restored via top-row double-click before returning to home display" { $windowPattern.Current.WindowVisualState -eq 'Normal' })
    [void](SetRestoredWindowBounds $targetHwnd $initialGeo.Window $homeMonitor.Dpi)
    [void](AssertRestoredExtendedFrame $targetHwnd $homeMonitor.Dpi $initialGeo "$windowName returned to home display" $CheckRestoredChrome)
    if ($PrepareRestored) { & $PrepareRestored 'home display return' }

    & $InvokeMaximizeButton
    [void](AssertMaximizedExtendedWindow $targetHwnd $windowElement $homeMonitor $expectedPolarity "$windowName re-maximized after returning to home display" $InspectMaximizedChrome)
    & $InvokeRestoreButton
    [void](WaitFor "$windowName restored on home display after round-trip" { $windowPattern.Current.WindowVisualState -eq 'Normal' })
    [void](AssertRestoredExtendedFrame $targetHwnd $homeMonitor.Dpi $initialGeo "$windowName final restored geometry on home display" $CheckRestoredChrome)
    if ($PrepareRestored) { & $PrepareRestored 'home display final' }
}
