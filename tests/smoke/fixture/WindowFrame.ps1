. "$PSScriptRoot/ThemePixels.ps1"

function EnsureWindowFrameHelpers {
    EnsureScreenPixelHelpers
    if ('PorchlightSmoke.WindowFrame' -as [type]) { return }
    Add-Type -Namespace PorchlightSmoke -Name WindowFrame -MemberDefinition @'
[StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
public struct MonitorInfoEx {
    public int Size;
    public Rect Monitor;
    public Rect Work;
    public uint Flags;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
}
public delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref Rect lprcMonitor, IntPtr dwData);

[DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hwnd, out Rect rect);
[DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr hwnd, ref System.Drawing.Point point);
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
        DeviceName = $info.DeviceName
        IsPrimary = ($info.Flags -band 1) -ne 0
        Origin = [Drawing.Point]::new($info.Monitor.Left, $info.Monitor.Top)
        Dpi = [int]$dpiY
        ScalePct = [int][Math]::Round($dpiY * 100.0 / 96.0)
        WorkArea = [Drawing.Rectangle]::FromLTRB($info.Work.Left, $info.Work.Top, $info.Work.Right, $info.Work.Bottom)
    }
}

function GetDesktopMonitors {
    EnsureWindowFrameHelpers
    foreach ($hMon in [PorchlightSmoke.WindowFrame]::EnumerateMonitorHandles()) {
        ReadMonitorDetails $hMon
    }
}

function GetWindowFrameGeometry([IntPtr]$targetHwnd) {
    EnsureWindowFrameHelpers
    $window = SaveWindowRect $targetHwnd
    $clientSize = New-Object PorchlightSmoke.WindowFrame+Rect
    $origin = [Drawing.Point]::Empty
    if (![PorchlightSmoke.WindowFrame]::GetClientRect($targetHwnd, [ref]$clientSize) -or
        ![PorchlightSmoke.WindowFrame]::ClientToScreen($targetHwnd, [ref]$origin)) {
        throw "Could not read physical client bounds for $targetHwnd"
    }
    $client = NewScreenRect $origin.X $origin.Y $clientSize.Right $clientSize.Bottom
    $mon = ReadMonitorDetails ([PorchlightSmoke.WindowFrame]::MonitorFromWindow($targetHwnd, 2))
    [pscustomobject]@{
        IsZoomed = [PorchlightSmoke.WindowFrame]::IsZoomed($targetHwnd)
        WindowDpi = [int][PorchlightChrome]::GetDpiForWindow($targetHwnd)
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

function FormatWindowFrameGeometry($geo) {
    "monitor=$($geo.MonitorDevice)($($geo.MonitorScalePct)%/$($geo.MonitorDpi)dpi,primary=$($geo.MonitorPrimary)) " +
    "winDpi=$($geo.WindowDpi) zoomed=$($geo.IsZoomed) " +
    "work=($($geo.WorkArea.Left),$($geo.WorkArea.Top),$($geo.WorkArea.Width)x$($geo.WorkArea.Height)) " +
    "window=($($geo.Window.Left),$($geo.Window.Top),$($geo.Window.Width)x$($geo.Window.Height)) " +
    "client=($($geo.Client.Left),$($geo.Client.Top),$($geo.Client.Width)x$($geo.Client.Height)) " +
    "insets=($($geo.Insets.Left),$($geo.Insets.Top),$($geo.Insets.Right),$($geo.Insets.Bottom)) " +
    "topGap=$($geo.TopGap) heightDelta=$($geo.HeightDelta)"
}

function AssertMainWindowLaunch {
    $geo = GetWindowFrameGeometry $hwnd
    $work = $geo.WorkArea
    $bounds = $geo.Window
    $visualState = $root.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Current.WindowVisualState
    # XAML lays out the client, not the outer resize borders.
    $expected = if ($geo.Client.Width * 96 -ge 800 * $geo.WindowDpi) { 'On' } else { 'Off' }
    $sidebar = $toggle.Current.ToggleState
    if ($visualState -ne 'Normal' -or $geo.IsZoomed -or $geo.WindowDpi -ne $geo.MonitorDpi -or
        [Math]::Abs($bounds.Width - 0.8 * $work.Width) -gt 1 -or [Math]::Abs($bounds.Height - 0.8 * $work.Height) -gt 1 -or
        [Math]::Abs(($bounds.Left - $work.Left) - ($work.Right - $bounds.Right)) -gt 2 -or
        [Math]::Abs(($bounds.Top - $work.Top) - ($work.Bottom - $bounds.Bottom)) -gt 2 -or $sidebar -ne $expected) {
        throw "Expected centered 80% restored launch with sidebar $expected; got $visualState sidebar $sidebar, $(FormatWindowFrameGeometry $geo)"
    }
    Write-Verbose "Verified initial MainWindow sidebar $sidebar, $(FormatWindowFrameGeometry $geo)"
}

function WaitForWithDetail([string]$description, [scriptblock]$attempt) {
    $capture = @{ Last = '<none>' }
    try {
        return WaitFor $description { & $attempt $capture }
    } catch {
        throw "$($_.Exception.Message) [$($capture.Last)]"
    }
}

function AssertRestoredExtendedFrame([IntPtr]$targetHwnd, [int]$expectedDpi, $expectedGeo, [int]$sizeTolerance, [string]$stageLabel, [scriptblock]$CheckChrome) {
    WaitForWithDetail "$stageLabel geometry at $expectedDpi DPI" {
        param($capture)
        $geo = GetWindowFrameGeometry $targetHwnd
        $capture.Last = FormatWindowFrameGeometry $geo
        if ($geo.IsZoomed -or $geo.WindowDpi -ne $expectedDpi -or $geo.MonitorDpi -ne $expectedDpi) { return }
        if (![PorchlightChrome]::HasMaximizeBox($targetHwnd)) { return }
        if ($geo.Client.Top -ne $geo.Window.Top -or $geo.Insets.Left -le 0 -or $geo.Insets.Right -le 0 -or $geo.Insets.Bottom -le 0) { return }
        if ($expectedGeo) {
            if ($sizeTolerance -eq 0) {
                if ($geo.Window -ne $expectedGeo.Window -or $geo.Client -ne $expectedGeo.Client) { return }
            } else {
                if ($geo.Window.Location -ne $expectedGeo.Window.Location -or
                    [Math]::Abs($geo.Window.Width - $expectedGeo.Window.Width) -gt $sizeTolerance -or
                    [Math]::Abs($geo.Window.Height - $expectedGeo.Window.Height) -gt $sizeTolerance -or
                    [Math]::Abs($geo.Client.Width - $expectedGeo.Client.Width) -gt $sizeTolerance -or
                    [Math]::Abs($geo.Client.Height - $expectedGeo.Client.Height) -gt $sizeTolerance) { return }
            }
        }
        if (!(& $CheckChrome)) { return }
        $geo
    }
}

function SetRestoredWindowBounds([IntPtr]$targetHwnd, [Drawing.Rectangle]$bounds) {
    # SWP_NOZORDER | SWP_NOACTIVATE: move and resize together so a larger viewport stays on this display.
    if (![PorchlightSmoke.ScreenPixels]::SetWindowPos($targetHwnd, [IntPtr]::Zero, $bounds.X, $bounds.Y, $bounds.Width, $bounds.Height, 0x0014)) {
        throw "Could not set restored window bounds to $bounds"
    }
    WaitFor "restored window at $bounds inside the work area" {
        $geo = GetWindowFrameGeometry $targetHwnd
        if (!$geo.IsZoomed -and $geo.Window -eq $bounds -and $geo.WorkArea.Contains($bounds)) { $geo }
    }
}

function WorkAreaSize($work, $dpi, $widthDips, $heightDips) {
    $scale = $dpi / 96.0
    [Drawing.Size]::new(
        [Math]::Min($work.Width, [int][Math]::Truncate($widthDips * $scale)),
        [Math]::Min($work.Height, [int][Math]::Truncate($heightDips * $scale)))
}

function ResizeFixtureInDips($width, $height) {
    $geo = GetWindowFrameGeometry $hwnd
    $work = $geo.WorkArea
    $size = WorkAreaSize $work $geo.WindowDpi $width $height
    $x = $work.Left + [int](($work.Width - $size.Width) / 2)
    $y = $work.Top + [int](($work.Height - $size.Height) / 2)
    [void](SetRestoredWindowBounds $hwnd (NewScreenRect $x $y $size.Width $size.Height))
}

function ResizeAcrossSidebarThreshold($width, $height) {
    $geo = GetWindowFrameGeometry $hwnd
    $threshold = [int][Math]::Ceiling(800 * $geo.WindowDpi / 96.0)
    if ($geo.Client.Width -lt $threshold) {
        # A portrait display may not fit a wide client. Prime only the transition at the threshold;
        # all viewport checks run at the fitted sizes before and after this intermediate resize.
        [PorchlightChrome]::Resize($hwnd, $threshold + $geo.Insets.Left + $geo.Insets.Right, $geo.Window.Height)
    }
    [void](WaitFor 'wide layout before auto-collapse' {
        (FindId WorkspaceFrame).Current.BoundingRectangle.Right - $geo.Client.Left -ge $threshold
    })
    ResizeFixtureInDips $width $height
    [void](WaitFor 'sidebar auto-collapsed after the narrow resize' { $toggle.Current.ToggleState -eq 'Off' })
}

function MoveRestoredWindowToOrigin([IntPtr]$targetHwnd, [Drawing.Point]$origin, $monitor) {
    # SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE: let WM_DPICHANGED scale the restored frame naturally.
    if (![PorchlightSmoke.ScreenPixels]::SetWindowPos($targetHwnd, [IntPtr]::Zero, $origin.X, $origin.Y, 0, 0, 0x0015)) {
        throw "Could not move restored window to $($monitor.DeviceName)"
    }
    WaitFor "window moved to $($monitor.DeviceName) ($($monitor.Dpi) DPI)" {
        $geo = GetWindowFrameGeometry $targetHwnd
        if (!$geo.IsZoomed -and $geo.MonitorDevice -ceq $monitor.DeviceName -and $geo.WindowDpi -eq $monitor.Dpi -and
            $monitor.WorkArea.Contains($geo.Window)) { $geo }
    }
}

function MoveRestoredWindowToMonitor([IntPtr]$targetHwnd, $monitor) {
    $geo = GetWindowFrameGeometry $targetHwnd
    # Both the unscaled frame and the WM_DPICHANGED result must fit in both directions.
    # Leave two pixels for the natural return's DPI rounding, and record the fitted baseline before moving.
    $growth = [Math]::Max(1.0, $monitor.Dpi / $geo.WindowDpi)
    $availableWidth = [Math]::Min($geo.WorkArea.Width, $monitor.WorkArea.Width) - 2
    $availableHeight = [Math]::Min($geo.WorkArea.Height, $monitor.WorkArea.Height) - 2
    $fittedWidth = [Math]::Min($geo.Window.Width, [int][Math]::Floor($availableWidth / $growth))
    $fittedHeight = [Math]::Min($geo.Window.Height, [int][Math]::Floor($availableHeight / $growth))
    $before = SetRestoredWindowBounds $targetHwnd (NewScreenRect $geo.WorkArea.Left $geo.WorkArea.Top $fittedWidth $fittedHeight)
    $after = MoveRestoredWindowToOrigin $targetHwnd $monitor.WorkArea.Location $monitor
    [pscustomobject]@{ Before = $before; After = $after }
}

function Test-UniformSurfaceRow($rowSample, $interiorSample, [ValidateSet('Light','Dark')][string]$expectedPolarity) {
    (Test-SurfacePolarity $rowSample $expectedPolarity) -and
        [Math]::Abs($rowSample.Median - $interiorSample.Median) -le 6.0 -and
        ($rowSample.Max - $rowSample.Min) -le 16.0
}

function EvaluateTopRowBand([int[]]$row0, [int[]]$row1, [int[]]$interior, [ValidateSet('Light','Dark')][string]$expectedPolarity, [Drawing.Rectangle]$rect = [Drawing.Rectangle]::Empty) {
    $r0Rect = if ($rect.IsEmpty) { $null } else { NewScreenRect $rect.X $rect.Y $rect.Width 1 }
    $r1Rect = if ($rect.IsEmpty) { $null } else { NewScreenRect $rect.X ($rect.Y + 1) $rect.Width 1 }
    $inRect = if ($rect.IsEmpty) { $null } else { NewScreenRect $rect.X ($rect.Y + 6) $rect.Width 4 }
    $s0 = SummarizeThemePixels $row0 $r0Rect
    $s1 = SummarizeThemePixels $row1 $r1Rect
    $sIn = SummarizeThemePixels $interior $inRect
    [pscustomobject]@{
        Ok = ((Test-SurfacePolarity $sIn $expectedPolarity) -and
              (Test-UniformSurfaceRow $s0 $sIn $expectedPolarity) -and
              (Test-UniformSurfaceRow $s1 $sIn $expectedPolarity))
        Expected = $expectedPolarity
        Row0 = $s0
        Row1 = $s1
        Interior = $sIn
    }
}

function AssertTopRowBandEvaluatorSelfTest {
    if ($script:topRowBandEvaluatorVerified) { return }
    [int[]]$lightRow = @(for ($i = 0; $i -lt 16; $i++) { -789517 })     # 0xFFF3F3F3
    [int[]]$darkRow = @(for ($i = 0; $i -lt 16; $i++) { -14671840 })    # 0xFF202020
    [int[]]$lightWithOneDarkPx = @(-14671840) + $lightRow[1..15]
    [int[]]$darkWithOneLightPx = @(-789517) + $darkRow[1..15]
    [int[]]$lightInterior = $lightRow + $lightRow + $lightRow + $lightRow
    [int[]]$darkInterior = $darkRow + $darkRow + $darkRow + $darkRow
    if (!(EvaluateTopRowBand $lightRow $lightRow $lightInterior 'Light').Ok -or
        !(EvaluateTopRowBand $darkRow $darkRow $darkInterior 'Dark').Ok) {
        throw 'EvaluateTopRowBand rejected a clean uniform surface'
    }
    if ((EvaluateTopRowBand $darkRow $lightRow $lightInterior 'Light').Ok -or
        (EvaluateTopRowBand $lightWithOneDarkPx $lightRow $lightInterior 'Light').Ok) {
        throw 'EvaluateTopRowBand accepted a dark row or pixel on a Light surface'
    }
    if ((EvaluateTopRowBand $lightRow $darkRow $darkInterior 'Dark').Ok -or
        (EvaluateTopRowBand $darkWithOneLightPx $darkRow $darkInterior 'Dark').Ok) {
        throw 'EvaluateTopRowBand accepted a light row or pixel on a Dark surface'
    }
    $script:topRowBandEvaluatorVerified = $true
}

function SelectCursorSafeSpanX([int]$spanLeft, [int]$spanRight, [int]$sampleW, [int]$workTop, [Drawing.Point]$cursorPos, [bool]$hasCursor) {
    $sampleX = $spanLeft
    if ($hasCursor -and
        $cursorPos.Y -ge $workTop - 2 -and $cursorPos.Y -le $workTop + 16 -and
        $cursorPos.X -ge $sampleX - 4 -and $cursorPos.X -le $sampleX + $sampleW + 4) {
        $altX = $spanRight - $sampleW
        if ($cursorPos.X -lt $altX - 4 -or $cursorPos.X -gt $altX + $sampleW + 4) { $sampleX = $altX }
    }
    $sampleX
}

function CaptureTopRowBand([IntPtr]$targetHwnd, [Drawing.Rectangle]$rect, [string]$expectedPolarity) {
    $capture = ReadOwnedWindowPixels $targetHwnd $rect
    if (!$capture.Owned) {
        return [pscustomobject]@{ Owned = $false; Reason = $capture.Reason; Rect = $rect; Evaluation = $null }
    }
    $w = $rect.Width
    $pixels = $capture.Pixels
    $eval = EvaluateTopRowBand $pixels[0..($w - 1)] $pixels[$w..(2 * $w - 1)] $pixels[(6 * $w)..(10 * $w - 1)] $expectedPolarity $rect
    [pscustomobject]@{ Owned = $true; Reason = ''; Rect = $rect; Evaluation = $eval }
}

function AssertMaximizedTopRowsMatchPolarity([IntPtr]$targetHwnd, [object[]]$spans, [int]$workTop, [string]$expectedPolarity, [string]$label) {
    AssertTopRowBandEvaluatorSelfTest
    if (WindowsHighContrastEnabled) {
        Write-Host "Skipping $label top-row pixel check: Windows High Contrast is active."
        return
    }
    if (![PorchlightSmoke.ScreenPixels]::SetWindowPos($targetHwnd, [intptr](-1), 0, 0, 0, 0, 0x0013)) {
        throw "Could not bring maximized window topmost for $label"
    }
    try {
        foreach ($span in $spans) {
            $sampleW = [Math]::Min(32, $span.Right - $span.Left)
            if ($sampleW -lt 8) { throw "Title-bar span '$($span.Name)' too narrow for $label top-row sample ($($span.Left)..$($span.Right))" }
            WaitForWithDetail "$label $($span.Name) row 0 and row 1 ($expectedPolarity)" {
                param($sampleCapture)
                $pt = [Drawing.Point]::Empty
                $hasCursor = [PorchlightSmoke.ScreenPixels]::GetCursorPos([ref]$pt)
                $sampleX = SelectCursorSafeSpanX $span.Left $span.Right $sampleW $workTop $pt $hasCursor
                [PorchlightSmoke.ScreenPixels]::DwmFlush()
                $band = CaptureTopRowBand $targetHwnd (NewScreenRect $sampleX $workTop $sampleW 10) $expectedPolarity
                $sampleCapture.Last = $band | ConvertTo-Json -Compress -Depth 5
                if ($band.Owned -and $band.Evaluation.Ok) { $band }
            } | Out-Null
        }
    } finally {
        [void][PorchlightSmoke.ScreenPixels]::SetWindowPos($targetHwnd, [intptr](-2), 0, 0, 0, 0, 0x0013)
    }
}

function AssertMaximizedExtendedWindow([IntPtr]$targetHwnd, $windowElement, $monitor, [string]$expectedPolarity, [string]$stageLabel, [scriptblock]$InspectChrome) {
    $windowPattern = $windowElement.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)
    $settled = WaitForWithDetail "$stageLabel aligned to $($monitor.DeviceName) ($($monitor.ScalePct)% / $($monitor.Dpi) DPI)" {
        param($capture)
        $geo = GetWindowFrameGeometry $targetHwnd
        $vs = $windowPattern.Current.WindowVisualState
        if ($vs -ne 'Maximized') {
            $capture.Last = "$(FormatWindowFrameGeometry $geo) visualState=$vs"
            return
        }
        $uiaBounds = $windowElement.Current.BoundingRectangle
        if ($uiaBounds.IsEmpty -or [Math]::Abs($uiaBounds.Left - $geo.Window.Left) -gt 1 -or [Math]::Abs($uiaBounds.Top - $geo.Window.Top) -gt 1) {
            $capture.Last = "$(FormatWindowFrameGeometry $geo) uiaWindow=$uiaBounds [UIA/Win32 coordinate mismatch]"
            return
        }
        $probe = & $InspectChrome $monitor
        if (!$probe) {
            $capture.Last = "$(FormatWindowFrameGeometry $geo) [awaiting chrome layout]"
            return
        }
        $capture.Last = "$(FormatWindowFrameGeometry $geo) $($probe.Detail)"
        if (!$geo.IsZoomed -or $geo.MonitorDevice -cne $monitor.DeviceName -or $geo.WindowDpi -ne $monitor.Dpi) { return }
        if ($geo.Client -ne $monitor.WorkArea) { return }
        if (![PorchlightChrome]::HasMaximizeBox($targetHwnd) -or !$probe.Ok) { return }
        [pscustomobject]@{ Geo = $geo; Spans = $probe.Spans; DragTopX = $probe.DragTopX }
    }
    AssertMaximizedTopRowsMatchPolarity $targetHwnd $settled.Spans $monitor.WorkArea.Top $expectedPolarity $stageLabel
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

    function RestoreAndVerify([scriptblock]$restoreAction, [int]$dpi, $baselineGeo, [string]$stage) {
        & $restoreAction
        [void](WaitFor "$windowName restored ($stage)" { $windowPattern.Current.WindowVisualState -eq 'Normal' })
        $verified = AssertRestoredExtendedFrame $targetHwnd $dpi $baselineGeo 0 "$windowName restored ($stage)" $CheckRestoredChrome
        if ($PrepareRestored) { & $PrepareRestored $stage }
        $verified
    }

    $monitors = @(GetDesktopMonitors)
    $initialGeo = AssertRestoredExtendedFrame $targetHwnd ([int][PorchlightChrome]::GetDpiForWindow($targetHwnd)) $null 0 "initial $windowName" $CheckRestoredChrome
    $homeMonitor = $monitors | Where-Object { $_.DeviceName -ceq $initialGeo.MonitorDevice } | Select-Object -First 1
    if (!$homeMonitor) { throw "Could not match $windowName monitor $($initialGeo.MonitorDevice)" }

    # Maximize via caption button and restore via exact top-row (WorkArea.Top) double-click on the home display.
    & $InvokeMaximizeButton
    $homeMax = AssertMaximizedExtendedWindow $targetHwnd $windowElement $homeMonitor $expectedPolarity "$windowName maximized on home display" $InspectMaximizedChrome
    [void](RestoreAndVerify { [PorchlightChrome]::DoubleClickCaption($targetHwnd, $homeMax.DragTopX, $homeMonitor.WorkArea.Top) } $homeMonitor.Dpi $initialGeo 'home top-row double-click')

    $otherMonitor = $monitors | Where-Object { $_.Dpi -ne $homeMonitor.Dpi } | Select-Object -First 1
    if (!$otherMonitor) {
        Write-Host "Mixed-DPI $windowName coverage unavailable: $($monitors.Count) display(s) all at $($homeMonitor.Dpi) DPI ($($homeMonitor.ScalePct)%). Single-DPI maximized alignment verified."
        return
    }

    Write-Host ("Testing $windowName across mixed-DPI displays: home=$($homeMonitor.DeviceName)($($homeMonitor.ScalePct)%/$($homeMonitor.Dpi)dpi,work=$($homeMonitor.WorkArea.Left),$($homeMonitor.WorkArea.Top),$($homeMonitor.WorkArea.Width)x$($homeMonitor.WorkArea.Height)) " +
        "<-> other=$($otherMonitor.DeviceName)($($otherMonitor.ScalePct)%/$($otherMonitor.Dpi)dpi,work=$($otherMonitor.WorkArea.Left),$($otherMonitor.WorkArea.Top),$($otherMonitor.WorkArea.Width)x$($otherMonitor.WorkArea.Height))")

    # Direction 1: move restored home -> other, maximize via caption double-click, run window-specific exercises, and cycle restore/maximize.
    $move = MoveRestoredWindowToMonitor $targetHwnd $otherMonitor
    $restoredOther = AssertRestoredExtendedFrame $targetHwnd $otherMonitor.Dpi $move.After 0 "$windowName restored on secondary-DPI display" $CheckRestoredChrome
    if ($PrepareRestored) { & $PrepareRestored 'secondary-DPI entry' }

    $dragOther = & $GetRestoredDragPoint
    [PorchlightChrome]::DoubleClickCaption($targetHwnd, $dragOther.X, $dragOther.Y)
    [void](AssertMaximizedExtendedWindow $targetHwnd $windowElement $otherMonitor $expectedPolarity "$windowName maximized on secondary-DPI display (double-click)" $InspectMaximizedChrome)

    if ($ExerciseWhileMaximizedOnOther) {
        & $ExerciseWhileMaximizedOnOther $otherMonitor
    }

    [void](RestoreAndVerify $InvokeRestoreButton $otherMonitor.Dpi $restoredOther 'secondary-DPI button')

    & $InvokeMaximizeButton
    $otherMax = AssertMaximizedExtendedWindow $targetHwnd $windowElement $otherMonitor $expectedPolarity "$windowName re-maximized on secondary-DPI display" $InspectMaximizedChrome

    # Direction 2: verify exact restoredOther on top-row double-click before moving, then move naturally back to home without overwriting size.
    [void](RestoreAndVerify { [PorchlightChrome]::DoubleClickCaption($targetHwnd, $otherMax.DragTopX, $otherMonitor.WorkArea.Top) } $otherMonitor.Dpi $restoredOther 'secondary-DPI top-row double-click')
    [void](MoveRestoredWindowToOrigin $targetHwnd $move.Before.Window.Location $homeMonitor)
    $returnedHome = AssertRestoredExtendedFrame $targetHwnd $homeMonitor.Dpi $move.Before 2 "$windowName naturally returned to home display" $CheckRestoredChrome
    if ($PrepareRestored) { & $PrepareRestored 'home natural return' }

    & $InvokeMaximizeButton
    [void](AssertMaximizedExtendedWindow $targetHwnd $windowElement $homeMonitor $expectedPolarity "$windowName re-maximized after returning to home display" $InspectMaximizedChrome)
    [void](RestoreAndVerify $InvokeRestoreButton $homeMonitor.Dpi $returnedHome 'home final button')
}
