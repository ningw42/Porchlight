using namespace System.Windows.Automation

function WindowsAppsUseLightTheme {
    $val = (Get-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize' -Name AppsUseLightTheme -ErrorAction SilentlyContinue).AppsUseLightTheme
    ($null -eq $val) -or ([int]$val -ne 0)
}

function ExpectedSystemTheme {
    if (WindowsAppsUseLightTheme) { 'Light' } else { 'Dark' }
}

function EnsureThemePixelHelpers {
    EnsureScrollbarPixelHelpers
    if ('PorchlightSmoke.ThemePixels' -as [type]) { return }
    Add-Type -Namespace PorchlightSmoke -Name ThemePixels -MemberDefinition @'
[StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
[StructLayout(LayoutKind.Sequential)] public struct NativePoint { public int X, Y; }

[DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out Rect rect, int size);
[DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr hwnd, ref NativePoint point);
[DllImport("user32.dll")] static extern IntPtr WindowFromPhysicalPoint(System.Drawing.Point point);
[DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

public static bool VerifyRectOwned(IntPtr ownerHwnd, int x, int y, int w, int h, out IntPtr occluder, out int badX, out int badY) {
    int stepX = Math.Max(1, Math.Min(8, w - 1));
    int stepY = Math.Max(1, Math.Min(8, h - 1));
    for (int dy = 0; ; dy += stepY) {
        int py = y + Math.Min(dy, h - 1);
        for (int dx = 0; ; dx += stepX) {
            int px = x + Math.Min(dx, w - 1);
            var r = GetAncestor(WindowFromPhysicalPoint(new System.Drawing.Point(px, py)), 2);
            if (r != ownerHwnd) { occluder = r; badX = px; badY = py; return false; }
            if (dx >= w - 1) break;
        }
        if (dy >= h - 1) break;
    }
    occluder = IntPtr.Zero; badX = 0; badY = 0;
    return true;
}

public static void SummarizeLuma(int[] pixels, out double median, out double min, out double max) {
    var luma = new double[pixels.Length];
    for (int i = 0; i < pixels.Length; i++) {
        int argb = pixels[i];
        int r = (argb >> 16) & 0xFF;
        int g = (argb >> 8) & 0xFF;
        int b = argb & 0xFF;
        luma[i] = 0.2126 * r + 0.7152 * g + 0.0722 * b;
    }
    Array.Sort(luma);
    min = luma[0];
    max = luma[luma.Length - 1];
    median = luma[luma.Length / 2];
}
'@
}

function NewThemeSample([bool]$owned, [string]$reason, [int]$x, [int]$y, [int]$w, [int]$h, [double]$median = 0, [double]$min = 0, [double]$max = 0) {
    [pscustomobject]@{
        Owned = $owned
        Reason = $reason
        Median = [Math]::Round($median, 1)
        Min = [Math]::Round($min, 1)
        Max = [Math]::Round($max, 1)
        Rect = [pscustomobject]@{ X = $x; Y = $y; Width = $w; Height = $h }
    }
}

function MeasureThemeRegion([IntPtr]$ownerHwnd, [int]$x, [int]$y, [int]$w, [int]$h) {
    WithPerMonitorDpi {
        EnsureThemePixelHelpers
        if ($w -lt 4 -or $h -lt 2) {
            return NewThemeSample $false "rect too small (${w}x${h})" $x $y $w $h
        }
        $occ = [IntPtr]::Zero; $bx = 0; $by = 0
        if (![PorchlightSmoke.ThemePixels]::VerifyRectOwned($ownerHwnd, $x, $y, $w, $h, [ref]$occ, [ref]$bx, [ref]$by)) {
            return NewThemeSample $false "occluded before capture at ($bx,$by) by HWND $occ (expected $ownerHwnd)" $x $y $w $h
        }
        $bmp = [Drawing.Bitmap]::new($w, $h, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $g = [Drawing.Graphics]::FromImage($bmp)
        try {
            $g.CopyFromScreen($x, $y, 0, 0, [Drawing.Size]::new($w, $h))
            if (![PorchlightSmoke.ThemePixels]::VerifyRectOwned($ownerHwnd, $x, $y, $w, $h, [ref]$occ, [ref]$bx, [ref]$by)) {
                return NewThemeSample $false "occluded during capture at ($bx,$by) by HWND $occ (expected $ownerHwnd)" $x $y $w $h
            }
            $rect = [Drawing.Rectangle]::new(0, 0, $w, $h)
            $bits = $bmp.LockBits($rect, [Drawing.Imaging.ImageLockMode]::ReadOnly, $bmp.PixelFormat)
            $pixels = [int[]]::new($w * $h)
            try { [Runtime.InteropServices.Marshal]::Copy($bits.Scan0, $pixels, 0, $pixels.Length) }
            finally { $bmp.UnlockBits($bits) }
            $median = 0.0; $min = 0.0; $max = 0.0
            [PorchlightSmoke.ThemePixels]::SummarizeLuma($pixels, [ref]$median, [ref]$min, [ref]$max)
            NewThemeSample $true '' $x $y $w $h $median $min $max
        } finally { $g.Dispose(); $bmp.Dispose() }
    }
}

function Test-SurfacePolarity($sample, [ValidateSet('Light','Dark')]$expected, [switch]$requireGlyphContrast) {
    if (!$sample -or !$sample.Owned) { return $false }
    if ($expected -eq 'Light') {
        if ($sample.Median -lt 160) { return $false }
        if ($requireGlyphContrast -and ($sample.Min -gt 125 -or ($sample.Median - $sample.Min) -lt 50)) { return $false }
        return $true
    }
    if ($sample.Median -gt 100) { return $false }
    if ($requireGlyphContrast -and ($sample.Max -lt 130 -or ($sample.Max - $sample.Median) -lt 50)) { return $false }
    return $true
}

function WithTopMostOnScreen([IntPtr]$targetHwnd, [scriptblock]$Action) {
    $original = SaveWindowRect $targetHwnd
    WithPerMonitorDpi {
        $area = [Windows.Forms.Screen]::FromHandle($targetHwnd).WorkingArea
        $w = [Math]::Min($original.Width, $area.Width)
        $h = [Math]::Min($original.Height, $area.Height)
        $x = [Math]::Clamp($original.X, $area.X, $area.X + $area.Width - $w)
        $y = [Math]::Clamp($original.Y, $area.Y, $area.Y + $area.Height - $h)
        # Keep the top title bar away from a stationary cursor so buttons are sampled in their resting state.
        $pt = [Drawing.Point]::Empty
        if ([PorchlightSmoke.ScrollbarPixels]::GetCursorPos([ref]$pt) -and
            $pt.X -ge $x -and $pt.X -lt $x + $w -and $pt.Y -ge $y -and $pt.Y -lt $y + 96) {
            $altY = $area.Y + $area.Height - $h
            if ($pt.Y -lt $altY -or $pt.Y -ge $altY + 96) { $y = $altY }
        }
        if (![PorchlightSmoke.ScrollbarPixels]::SetWindowPos($targetHwnd, [intptr](-1), $x, $y, $w, $h, 0x0010)) {
            throw 'Could not position fixture window topmost for theme pixel check'
        }
    }
    try { & $Action }
    finally { RestoreWindowNotTopMost $targetHwnd $original }
}

function WaitForMainWindowTheme([ValidateSet('Light','Dark')]$expected, [string]$label) {
    WithTopMostOnScreen $hwnd {
        $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
        $script:lastMainThemeSample = $null
        try {
            [void](WaitFor "$label MainWindow chrome ($expected)" {
                $btnEl = FindId SettingsButton
                $browserEl = FindId MachineBrowser
                $frameEl = FindId WorkspaceFrame
                $paneEl = FindId PaneHost
                $toggleEl = FindId SidebarToggle
                $closeEl = FindId Close
                if (!$btnEl -or !$browserEl -or !$frameEl -or !$toggleEl -or !$closeEl) { return }
                $btn = $btnEl.Current.BoundingRectangle
                $browser = $browserEl.Current.BoundingRectangle
                $frame = $frameEl.Current.BoundingRectangle
                $pane = if ($paneEl) { $paneEl.Current.BoundingRectangle } else { [Windows.Rect]::Empty }
                $toggleRect = $toggleEl.Current.BoundingRectangle
                $closeRect = $closeEl.Current.BoundingRectangle
                if ($btn.IsEmpty -or $browser.IsEmpty -or $frame.IsEmpty -or $toggleRect.IsEmpty -or $closeRect.IsEmpty) { return }

                $sx = [int][Math]::Ceiling($btn.Right + 16 * $scale)
                $sw = [int][Math]::Floor([Math]::Min(64 * $scale, $browser.Right - $sx - 12 * $scale))
                $sh = [Math]::Max(8, [int][Math]::Floor($btn.Height * 0.5))
                $sy = [int][Math]::Floor($btn.Top + ($btn.Height - $sh) / 2)
                $sidebar = MeasureThemeRegion $hwnd $sx $sy $sw $sh

                $pad = if (!$pane.IsEmpty -and ($pane.Top - $frame.Top) -ge 3) { [int][Math]::Floor($pane.Top - $frame.Top) } else { [Math]::Max(3, [int][Math]::Round(4 * $scale)) }
                $wx = [int][Math]::Floor($frame.Left + $frame.Width * 0.25)
                $ww = [int][Math]::Floor($frame.Width * 0.50)
                $wy = [int][Math]::Floor($frame.Top) + 1
                $wh = [Math]::Max(2, $pad - 2)
                $workspace = MeasureThemeRegion $hwnd $wx $wy $ww $wh

                $tInset = [Math]::Max(2, [int][Math]::Round(2 * $scale))
                $sidebarToggle = MeasureThemeRegion $hwnd ([int][Math]::Floor($toggleRect.Left) + $tInset) ([int][Math]::Floor($toggleRect.Top) + $tInset) `
                    ([int][Math]::Floor($toggleRect.Width) - 2 * $tInset) ([int][Math]::Floor($toggleRect.Height) - 2 * $tInset)

                $cInset = [Math]::Max(3, [int][Math]::Round(4 * $scale))
                $closeButton = MeasureThemeRegion $hwnd ([int][Math]::Floor($closeRect.Left) + $cInset) ([int][Math]::Floor($closeRect.Top) + $cInset) `
                    ([int][Math]::Floor($closeRect.Width) - 2 * $cInset) ([int][Math]::Floor($closeRect.Height) - 2 * $cInset)

                $script:lastMainThemeSample = [pscustomobject]@{
                    Expected = $expected
                    Sidebar = $sidebar
                    WorkspaceFrame = $workspace
                    SidebarToggle = $sidebarToggle
                    CloseButton = $closeButton
                }
                (Test-SurfacePolarity $sidebar $expected) -and
                    (Test-SurfacePolarity $workspace $expected) -and
                    (Test-SurfacePolarity $sidebarToggle $expected -requireGlyphContrast) -and
                    (Test-SurfacePolarity $closeButton $expected -requireGlyphContrast)
            })
        } catch {
            $detail = if ($script:lastMainThemeSample) { $script:lastMainThemeSample | ConvertTo-Json -Compress -Depth 4 } else { '<none>' }
            throw "$($_.Exception.Message) [last sample: $detail]"
        }
    }
}

function WaitForSettingsWindowTheme($settings, [ValidateSet('Light','Dark')]$expected, [string]$label) {
    $settingsHwnd = [IntPtr]$settings.Current.NativeWindowHandle
    WithTopMostOnScreen $settingsHwnd {
        $scale = [PorchlightChrome]::GetDpiForWindow($settingsHwnd) / 96.0
        $script:lastSettingsThemeSample = $null
        try {
            [void](WaitFor "$label SettingsWindow body and title bar ($expected)" {
                $termEl = FindId TerminalCategory $settings
                $categoriesEl = FindId Categories $settings
                $headingEl = FindId AppearancePageHeading $settings
                if (!$headingEl) { $headingEl = FindId TerminalPageHeading $settings }
                if (!$termEl -or !$categoriesEl -or !$headingEl) { return }
                $termItem = $termEl.Current.BoundingRectangle
                $categories = $categoriesEl.Current.BoundingRectangle
                $heading = $headingEl.Current.BoundingRectangle
                if ($termItem.IsEmpty -or $categories.IsEmpty -or $heading.IsEmpty) { return }

                $tb = WithPerMonitorDpi {
                    EnsureThemePixelHelpers
                    $ext = New-Object PorchlightSmoke.ThemePixels+Rect
                    if ([PorchlightSmoke.ThemePixels]::DwmGetWindowAttribute($settingsHwnd, 9, [ref]$ext, [Runtime.InteropServices.Marshal]::SizeOf($ext)) -ne 0) {
                        return
                    }
                    $origin = New-Object PorchlightSmoke.ThemePixels+NativePoint
                    if (![PorchlightSmoke.ThemePixels]::ClientToScreen($settingsHwnd, [ref]$origin)) { return }
                    $tbH = $origin.Y - $ext.Top
                    if ($tbH -lt 12) { return }
                    $tx = $ext.Left + [int][Math]::Floor(($ext.Right - $ext.Left) * 0.42)
                    $tw = [Math]::Max(24, [int][Math]::Floor(($ext.Right - $ext.Left) * 0.22))
                    $ty = $ext.Top + [int][Math]::Floor($tbH * 0.35)
                    $th = [Math]::Max(4, [int][Math]::Floor($tbH * 0.35))
                    MeasureThemeRegion $settingsHwnd $tx $ty $tw $th
                }

                $nx = [int][Math]::Floor($termItem.Left + 16 * $scale)
                $nw = [Math]::Max(24, [int][Math]::Floor($termItem.Width - 32 * $scale))
                $ny = [int][Math]::Ceiling($termItem.Bottom + 24 * $scale)
                $nh = [Math]::Max(16, [int][Math]::Floor([Math]::Min(64 * $scale, $categories.Bottom - $ny - 16 * $scale)))
                $navPane = MeasureThemeRegion $settingsHwnd $nx $ny $nw $nh

                $px = [int][Math]::Floor($heading.Left + $heading.Width * 0.55)
                $pw = [Math]::Max(24, [int][Math]::Floor($heading.Width * 0.30))
                $py = [int][Math]::Floor($heading.Top + $heading.Height * 0.25)
                $ph = [Math]::Max(8, [int][Math]::Floor($heading.Height * 0.50))
                $pageBody = MeasureThemeRegion $settingsHwnd $px $py $pw $ph

                $script:lastSettingsThemeSample = [pscustomobject]@{
                    Expected = $expected
                    TitleBar = $tb
                    NavPane = $navPane
                    PageBody = $pageBody
                }
                (Test-SurfacePolarity $tb $expected) -and
                    (Test-SurfacePolarity $navPane $expected) -and
                    (Test-SurfacePolarity $pageBody $expected)
            })
        } catch {
            $detail = if ($script:lastSettingsThemeSample) { $script:lastSettingsThemeSample | ConvertTo-Json -Compress -Depth 4 } else { '<none>' }
            throw "$($_.Exception.Message) [last sample: $detail]"
        }
    }
}

function WaitForAppTheme($settings, [ValidateSet('Light','Dark')]$expected, [string]$label) {
    WaitForMainWindowTheme $expected $label
    if ($settings) { WaitForSettingsWindowTheme $settings $expected $label }
}
