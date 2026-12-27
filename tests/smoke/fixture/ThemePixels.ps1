using namespace System.Windows.Automation

. "$PSScriptRoot/ScreenPixels.ps1"

function RgbDelta([Drawing.Color]$a, [Drawing.Color]$b) {
    [Math]::Max([Math]::Abs($a.R - $b.R), [Math]::Max([Math]::Abs($a.G - $b.G), [Math]::Abs($a.B - $b.B)))
}

function WindowsAppsUseLightTheme {
    $val = (Get-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize' -Name AppsUseLightTheme -ErrorAction SilentlyContinue).AppsUseLightTheme
    ($null -eq $val) -or ([int]$val -ne 0)
}

function WindowsHighContrastEnabled {
    EnsureScreenPixelHelpers
    [Windows.Forms.SystemInformation]::HighContrast
}

function WindowsTransparencyEnabled {
    $val = (Get-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize' -Name EnableTransparency -ErrorAction SilentlyContinue).EnableTransparency
    ($null -eq $val) -or ([int]$val -ne 0)
}

function WindowsSupportsMica {
    [Environment]::OSVersion.Version.Build -ge 22000
}

function Test-BackdropPixelEligibility(
    [bool]$HighContrast = (WindowsHighContrastEnabled),
    [bool]$Transparency = (WindowsTransparencyEnabled),
    [bool]$SupportsMica = (WindowsSupportsMica),
    [switch]$RequireMica) {
    (!$HighContrast) -and $Transparency -and (!$RequireMica -or $SupportsMica)
}

function MainWindowTitleBarDragRect([double]$scale) {
    $toggleEl = FindId SidebarToggle
    $tabsEl = FindId TerminalTabs
    if (!$toggleEl -or !$tabsEl) { return }
    $toggleRect = $toggleEl.Current.BoundingRectangle
    $tabsRect = $tabsEl.Current.BoundingRectangle
    if ($toggleRect.IsEmpty -or $tabsRect.IsEmpty) { return }
    $dragSpan = $tabsRect.Left - $toggleRect.Right
    if ($dragSpan -ge 40 * $scale) {
        $dx = [int][Math]::Floor($toggleRect.Right + 16 * $scale)
        $dw = [int][Math]::Floor([Math]::Min(64 * $scale, $tabsRect.Left - $dx - 16 * $scale))
        $dy = [int][Math]::Floor($toggleRect.Top + 4 * $scale)
        $dh = [Math]::Max(8, [int][Math]::Floor($toggleRect.Height - 8 * $scale))
        return NewScreenRect $dx $dy $dw $dh
    }
    $minEl = FindId Minimize
    if (!$minEl) { return }
    $minRect = $minEl.Current.BoundingRectangle
    if ($minRect.IsEmpty) { return }
    $dw = [Math]::Max(16, [int][Math]::Floor(24 * $scale))
    $dx = [int][Math]::Floor($minRect.Left - $dw - 8 * $scale)
    $dy = [int][Math]::Floor($toggleRect.Top + 4 * $scale)
    $dh = [Math]::Max(8, [int][Math]::Floor($toggleRect.Height - 8 * $scale))
    NewScreenRect $dx $dy $dw $dh
}

function SettingsWindowNavPaneRect($settings, [double]$scale) {
    $termEl = FindId TerminalCategory $settings
    $categoriesEl = FindId Categories $settings
    if (!$termEl -or !$categoriesEl) { return }
    $termItem = $termEl.Current.BoundingRectangle
    $categories = $categoriesEl.Current.BoundingRectangle
    if ($termItem.IsEmpty -or $categories.IsEmpty) { return }
    $nx = [int][Math]::Floor($termItem.Left + 16 * $scale)
    $nw = [Math]::Max(24, [int][Math]::Floor([Math]::Min(48 * $scale, $termItem.Width - 32 * $scale)))
    $ny = [int][Math]::Ceiling($termItem.Bottom + 24 * $scale)
    $nh = [Math]::Max(16, [int][Math]::Floor([Math]::Min(24 * $scale, $categories.Bottom - $ny - 16 * $scale)))
    NewScreenRect $nx $ny $nw $nh
}

function ExpectedSystemTheme {
    if (WindowsAppsUseLightTheme) { 'Light' } else { 'Dark' }
}

function NewThemeSample([bool]$owned, [string]$reason, $rect, [double]$median = 0, [double]$min = 0, [double]$max = 0) {
    [pscustomobject]@{
        Owned = $owned
        Reason = $reason
        Median = [Math]::Round($median, 1)
        Min = [Math]::Round($min, 1)
        Max = [Math]::Round($max, 1)
        Rect = $rect
    }
}

function ReadOwnedWindowPixels([IntPtr]$ownerHwnd, [Parameter(Mandatory)]$rect) {
    Invoke-OwnedScreenCapture $rect {
        $occ = [IntPtr]::Zero; $bx = 0; $by = 0
        if (![PorchlightSmoke.ScreenPixels]::VerifyRectAllPixelsOwned($ownerHwnd, $rect.X, $rect.Y, $rect.Width, $rect.Height, [ref]$occ, [ref]$bx, [ref]$by)) {
            "at ($bx,$by) by HWND $occ (expected $ownerHwnd)"
        }
    } {
        param($bmp)
        $drawRect = [Drawing.Rectangle]::new(0, 0, $rect.Width, $rect.Height)
        $bits = $bmp.LockBits($drawRect, [Drawing.Imaging.ImageLockMode]::ReadOnly, $bmp.PixelFormat)
        $pixels = [int[]]::new($rect.Width * $rect.Height)
        try { [Runtime.InteropServices.Marshal]::Copy($bits.Scan0, $pixels, 0, $pixels.Length) }
        finally { $bmp.UnlockBits($bits) }
        [pscustomobject]@{ Owned = $true; Reason = ''; Pixels = $pixels }
    }
}

function SummarizeThemePixels([int[]]$pixels, $rect = $null) {
    EnsureScreenPixelHelpers
    $median = 0.0; $min = 0.0; $max = 0.0
    [PorchlightSmoke.ScreenPixels]::SummarizeLuma($pixels, [ref]$median, [ref]$min, [ref]$max)
    NewThemeSample $true '' $rect $median $min $max
}

function MeasureThemeRegion([IntPtr]$ownerHwnd, [Parameter(Mandatory)]$rect) {
    if ($rect.Width -lt 4 -or $rect.Height -lt 2) {
        return NewThemeSample $false "rect too small ($($rect.Width)x$($rect.Height))" $rect
    }
    $result = ReadOwnedWindowPixels $ownerHwnd $rect
    if (!$result.Owned) { return NewThemeSample $false $result.Reason $rect }
    SummarizeThemePixels $result.Pixels $rect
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
        $titleBand = [Math]::Ceiling(64 * [PorchlightChrome]::GetDpiForWindow($targetHwnd) / 96.0)
        $pt = [Drawing.Point]::Empty
        if ([PorchlightSmoke.ScreenPixels]::GetCursorPos([ref]$pt) -and
            $pt.X -ge $x -and $pt.X -lt $x + $w -and $pt.Y -ge $y -and $pt.Y -lt $y + $titleBand) {
            $y = if ($pt.Y -ge $area.Top + $titleBand) { $area.Top } else { $pt.Y + 1 }
            $h = [Math]::Min($h, $area.Bottom - $y)
        }
        if (![PorchlightSmoke.ScreenPixels]::SetWindowPos($targetHwnd, [intptr](-1), $x, $y, $w, $h, 0x0010)) {
            throw 'Could not position fixture window topmost for theme pixel check'
        }
    }
    try { & $Action }
    finally { RestoreWindowNotTopMost $targetHwnd $original }
}

# Claude's block silhouette should have a solid middle, unlike a missing-glyph box.
function TestClaudeGlyph($rect, $mode) {
    $sample = ReadOwnedWindowPixels $hwnd $rect
    if (!$sample.Owned) { return $false }
    $ink = switch ($mode) {
        Dark { 0xFFDB7F61 }
        Light { 0xFF9E5740 }
        Button { [Drawing.SystemColors]::ControlText.ToArgb() }
        Selected { [Drawing.SystemColors]::Highlight.ToArgb() }
        Unselected { [Drawing.SystemColors]::WindowText.ToArgb() }
    }
    $center = [int]($rect.Height / 2) * $rect.Width + [int]($rect.Width / 2)
    $sample.Pixels[$center] -eq $ink -and ($sample.Pixels -eq $ink).Count -gt $sample.Pixels.Count * 0.15
}

function CheckClaudeIcon($parent, $mode) {
    WithTopMostOnScreen $hwnd {
        [void](WaitFor "Claude glyph in $($parent.Current.AutomationId) in $mode" {
            $bounds = (FindId ProgramIcon $parent).Current.BoundingRectangle
            if (!$bounds -or $bounds.IsEmpty) { return }
            $rect = NewScreenRect $bounds.Left $bounds.Top $bounds.Width $bounds.Height
            if (WindowsHighContrastEnabled) { $mode = 'Button' }
            TestClaudeGlyph $rect $mode
        })
    }
}

# WinUI's tab IconSource is decorative (no UIA peer). Sample the 14 DIP slot before the title.
function TabIconRect($tab) {
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    $bounds = $tab.Current.BoundingRectangle
    NewScreenRect ($bounds.Left + 8 * $scale) (($bounds.Top + $bounds.Bottom) / 2 - 7 * $scale) (14 * $scale) (14 * $scale)
}

function CheckClaudeTab($tab, $title, $mode) {
    WithTopMostOnScreen $hwnd {
        [void](WaitFor "leading Claude glyph beside '$title' in $mode" {
            $label = $tab.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::NameProperty, $title))
            if (!$label -or $label.Current.IsOffscreen) { return }
            $rect = TabIconRect $tab
            if ($label.Current.BoundingRectangle.Left -le $rect.Right) { return }
            if (WindowsHighContrastEnabled) {
                # Follow the native TabViewItem selected/unselected foreground resources.
                $mode = if ($tab.GetCurrentPattern([SelectionItemPattern]::Pattern).Current.IsSelected) { 'Selected' } else { 'Unselected' }
            }
            TestClaudeGlyph $rect $mode
        })
    }
}

function WaitForSidebarToggleTheme([ValidateSet('Light','Dark')]$expected, [string]$label) {
    if (WindowsHighContrastEnabled) {
        Write-Host "Skipping $label SidebarToggle luminance check: Windows High Contrast is active."
        return
    }
    WithTopMostOnScreen $hwnd {
        $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
        $script:lastToggleThemeSample = $null
        try {
            [void](WaitFor "$label SidebarToggle ($expected)" {
                $toggleEl = FindId SidebarToggle
                if (!$toggleEl) { return }
                $toggleRect = $toggleEl.Current.BoundingRectangle
                if ($toggleRect.IsEmpty) { return }
                $inset = [Math]::Max(2, [int][Math]::Round(2 * $scale))
                $sample = MeasureThemeRegion $hwnd (NewScreenRect `
                    ([int][Math]::Floor($toggleRect.Left) + $inset) `
                    ([int][Math]::Floor($toggleRect.Top) + $inset) `
                    ([int][Math]::Floor($toggleRect.Width) - 2 * $inset) `
                    ([int][Math]::Floor($toggleRect.Height) - 2 * $inset))
                $script:lastToggleThemeSample = $sample
                Test-SurfacePolarity $sample $expected -requireGlyphContrast
            })
        } catch {
            $detail = if ($script:lastToggleThemeSample) { $script:lastToggleThemeSample | ConvertTo-Json -Compress -Depth 4 } else { '<none>' }
            throw "$($_.Exception.Message) [last sample: $detail]"
        }
    }
}

function WaitForMainWindowTheme([ValidateSet('Light','Dark')]$expected, [string]$label) {
    if (WindowsHighContrastEnabled) {
        Write-Host "Skipping $label MainWindow absolute Light/Dark luminance check: Windows High Contrast is active."
        return
    }
    WithTopMostOnScreen $hwnd {
        $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
        $script:lastMainThemeSample = $null
        try {
            [void](WaitFor "$label MainWindow chrome ($expected)" {
                $btnEl = FindId SettingsButton
                $browserEl = FindId MachineBrowser
                $frameEl = FindId TerminalArea
                $toggleEl = FindId SidebarToggle
                $closeEl = FindId Close
                if (!$btnEl -or !$browserEl -or !$frameEl -or !$toggleEl -or !$closeEl) { return }
                $btn = $btnEl.Current.BoundingRectangle
                $browser = $browserEl.Current.BoundingRectangle
                $frame = $frameEl.Current.BoundingRectangle
                $toggleRect = $toggleEl.Current.BoundingRectangle
                $closeRect = $closeEl.Current.BoundingRectangle
                if ($btn.IsEmpty -or $browser.IsEmpty -or $frame.IsEmpty -or $toggleRect.IsEmpty -or $closeRect.IsEmpty) { return }

                $dragRect = MainWindowTitleBarDragRect $scale
                if (!$dragRect) { return }
                $titleBarDrag = MeasureThemeRegion $hwnd $dragRect

                $sx = [int][Math]::Ceiling($btn.Right + 16 * $scale)
                $sw = [int][Math]::Floor([Math]::Min(48 * $scale, $browser.Right - $sx - 12 * $scale))
                $sh = [Math]::Max(8, [int][Math]::Floor([Math]::Min(16 * $scale, $btn.Height * 0.5)))
                $sy = [int][Math]::Floor($btn.Top + ($btn.Height - $sh) / 2)
                $sidebar = MeasureThemeRegion $hwnd (NewScreenRect $sx $sy $sw $sh)

                # Once mounted, the terminal covers the frame and uses its own color scheme.
                $mounted = $frameEl.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::ClassNameProperty, 'TermControl'))
                $terminalArea = if (!$mounted) {
                    MeasureThemeRegion $hwnd (NewScreenRect ($frame.Left + $frame.Width / 2) ($frame.Top + $frame.Height / 2) 8 8)
                }

                $tInset = [Math]::Max(2, [int][Math]::Round(2 * $scale))
                $sidebarToggle = MeasureThemeRegion $hwnd (NewScreenRect `
                    ([int][Math]::Floor($toggleRect.Left) + $tInset) `
                    ([int][Math]::Floor($toggleRect.Top) + $tInset) `
                    ([int][Math]::Floor($toggleRect.Width) - 2 * $tInset) `
                    ([int][Math]::Floor($toggleRect.Height) - 2 * $tInset))

                $cInset = [Math]::Max(3, [int][Math]::Round(4 * $scale))
                $closeButton = MeasureThemeRegion $hwnd (NewScreenRect `
                    ([int][Math]::Floor($closeRect.Left) + $cInset) `
                    ([int][Math]::Floor($closeRect.Top) + $cInset) `
                    ([int][Math]::Floor($closeRect.Width) - 2 * $cInset) `
                    ([int][Math]::Floor($closeRect.Height) - 2 * $cInset))

                $script:lastMainThemeSample = [pscustomobject]@{
                    Expected = $expected
                    TitleBarDrag = $titleBarDrag
                    Sidebar = $sidebar
                    TerminalArea = $terminalArea
                    SidebarToggle = $sidebarToggle
                    CloseButton = $closeButton
                }
                (Test-SurfacePolarity $titleBarDrag $expected) -and
                    (Test-SurfacePolarity $sidebar $expected) -and
                    ($mounted -or (Test-SurfacePolarity $terminalArea $expected)) -and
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
    if (WindowsHighContrastEnabled) {
        Write-Host "Skipping $label SettingsWindow absolute Light/Dark luminance check: Windows High Contrast is active."
        return
    }
    $settingsHwnd = [IntPtr]$settings.Current.NativeWindowHandle
    WithTopMostOnScreen $settingsHwnd {
        $scale = [PorchlightChrome]::GetDpiForWindow($settingsHwnd) / 96.0
        $script:lastSettingsThemeSample = $null
        try {
            [void](WaitFor "$label SettingsWindow body and title bar ($expected)" {
                $headingEl = FindId AppearancePageHeading $settings
                if (!$headingEl) { $headingEl = FindId TerminalPageHeading $settings }
                $heading = $headingEl.Current.BoundingRectangle
                if (!$heading -or $heading.IsEmpty) { return }

                $chrome = HitTestedSettingsTitleBar $settings
                if (!$chrome) { return }
                $tb = MeasureThemeRegion $settingsHwnd $chrome.Drag
                $buttons = [ordered]@{}
                foreach ($id in $chrome.Buttons.Keys) {
                    $r = $chrome.Buttons[$id]
                    # Sample the centered system glyph and its resting background, not the window border.
                    $buttonRect = NewScreenRect ($r.Left + $r.Width / 2 - 10 * $scale) ($r.Top + $r.Height / 2 - 9 * $scale) (20 * $scale) (18 * $scale)
                    $buttons[$id] = MeasureThemeRegion $settingsHwnd $buttonRect
                }

                $navRect = SettingsWindowNavPaneRect $settings $scale
                if (!$navRect) { return }
                $navPane = MeasureThemeRegion $settingsHwnd $navRect

                $px = [int][Math]::Floor($heading.Left + $heading.Width * 0.55)
                $pw = [Math]::Max(24, [int][Math]::Floor([Math]::Min(48 * $scale, $heading.Width * 0.30)))
                $py = [int][Math]::Floor($heading.Top + $heading.Height * 0.25)
                $ph = [Math]::Max(8, [int][Math]::Floor($heading.Height * 0.50))
                $pageBody = MeasureThemeRegion $settingsHwnd (NewScreenRect $px $py $pw $ph)

                $script:lastSettingsThemeSample = [pscustomobject]@{
                    Expected = $expected
                    TitleBar = $tb
                    CaptionButtons = $buttons
                    NavPane = $navPane
                    PageBody = $pageBody
                }
                foreach ($button in $buttons.Values) {
                    if (!(Test-SurfacePolarity $button $expected -requireGlyphContrast)) { return $false }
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

function WaitForCursorVisualTheme($settings, [string]$shapeName, [ValidateSet('Light','Dark')]$expected, [string]$label) {
    if (WindowsHighContrastEnabled) {
        Write-Host "Skipping $label cursor visual luminance check: Windows High Contrast is active."
        return
    }
    $settingsHwnd = [IntPtr]$settings.Current.NativeWindowHandle
    $item = WaitFor "$shapeName cursor shape option" {
        SegmentedItems (FindId CursorShapePicker $settings) | Where-Object { $_.Current.Name -ceq $shapeName }
    }
    $scrollItem = $null
    if ($item.TryGetCurrentPattern([ScrollItemPattern]::Pattern, [ref]$scrollItem)) {
        $scrollItem.ScrollIntoView()
    }
    WithTopMostOnScreen $settingsHwnd {
        $scale = [PorchlightChrome]::GetDpiForWindow($settingsHwnd) / 96.0
        $script:lastCursorThemeSample = $null
        try {
            [void](WaitFor "$label $shapeName cursor visual ($expected)" {
                $r = $item.Current.BoundingRectangle
                if ($r.IsEmpty -or $item.Current.IsOffscreen) { return }
                $inset = [Math]::Max(3, [int][Math]::Round(3 * $scale))
                $sample = MeasureThemeRegion $settingsHwnd (NewScreenRect `
                    ([int][Math]::Floor($r.Left) + $inset) `
                    ([int][Math]::Floor($r.Top) + $inset) `
                    ([int][Math]::Floor($r.Width) - 2 * $inset) `
                    ([int][Math]::Floor($r.Height) - 2 * $inset))
                $script:lastCursorThemeSample = $sample
                Test-SurfacePolarity $sample $expected -requireGlyphContrast
            })
        } catch {
            $detail = if ($script:lastCursorThemeSample) { $script:lastCursorThemeSample | ConvertTo-Json -Compress -Depth 4 } else { '<none>' }
            throw "$($_.Exception.Message) [last sample: $detail]"
        }
    }
}

function WaitForAppTheme($settings, [ValidateSet('Light','Dark')]$expected, [string]$label) {
    WaitForMainWindowTheme $expected $label
    if ($settings) { WaitForSettingsWindowTheme $settings $expected $label }
}

function WithActiveWindowOnScreen([IntPtr]$targetHwnd, [string]$label, [scriptblock]$Body) {
    WithTopMostOnScreen $targetHwnd {
        [void](WaitFor "$label foreground for active backdrop" {
            [PorchlightChrome]::GetForegroundWindow() -eq $targetHwnd -or [PorchlightChrome]::SetForegroundWindow($targetHwnd)
        })
        $scale = [PorchlightChrome]::GetDpiForWindow($targetHwnd) / 96.0
        & $Body $scale
    }
}

function SampleActiveBackdropLuma([IntPtr]$targetHwnd, [scriptblock]$getRect, [string]$label) {
    WithActiveWindowOnScreen $targetHwnd $label {
        param($scale)
        $state = @{ Previous = $null; Last = $null }
        try {
            WaitFor "$label settled backdrop luma" {
                $rect = & $getRect $scale
                if (!$rect) { return }
                $sample = MeasureThemeRegion $targetHwnd $rect
                $state.Last = $sample
                if (!$sample.Owned) { return }
                if ($null -ne $state.Previous -and [Math]::Abs($sample.Median - $state.Previous) -le 0.5) { return $sample }
                $state.Previous = $sample.Median
            }
        } catch {
            $detail = if ($state.Last) { $state.Last | ConvertTo-Json -Compress -Depth 4 } else { '<none>' }
            throw "$($_.Exception.Message) [last sample: $detail]"
        }
    }
}

function WaitForBackdropOpacity([IntPtr]$targetHwnd, [scriptblock]$getRect, [ValidateSet('Translucent','Opaque')]$expected, [string]$label) {
    if (!(Test-BackdropPixelEligibility)) {
        Write-Host "Skipping $label backdrop opacity check: High Contrast is active or Windows Transparency Effects are disabled."
        return
    }
    EnsureScreenPixelHelpers
    $backing = [Windows.Forms.Form]::new()
    $backing.FormBorderStyle = 'None'
    $backing.ShowInTaskbar = $false
    $backing.StartPosition = 'Manual'
    $backing.BackColor = [Drawing.Color]::White
    $script:lastOpacitySample = $null
    try {
        WithActiveWindowOnScreen $targetHwnd "$label above backing surface" {
            param($scale)
            $rect = SaveWindowRect $targetHwnd
            $backing.Bounds = [Drawing.Rectangle]::new($rect.X, $rect.Y, $rect.Width, $rect.Height)
            $backing.Show()
            # Keep the contrasting surface directly behind the active fixture window in Z-order.
            [void][PorchlightSmoke.ScreenPixels]::SetWindowPos($backing.Handle, $targetHwnd, $rect.X, $rect.Y, $rect.Width, $rect.Height, 0x0010)
            [void](WaitFor "$label foreground above backing surface" {
                [PorchlightChrome]::GetForegroundWindow() -eq $targetHwnd -or [PorchlightChrome]::SetForegroundWindow($targetHwnd)
            })
            $pendingWhite = [ref]$null
            try {
                [void](WaitFor "$label $expected backdrop over contrasting backing surface" {
                    $sampleRect = & $getRect $scale
                    if (!$sampleRect) { return }

                    # Capture one color per poll: repainting immediately after CopyFromScreen
                    # can leave Acrylic showing the preceding color even after DwmFlush.
                    [PorchlightSmoke.ScreenPixels]::DwmFlush()
                    $backing.BackColor = if ($pendingWhite.Value) { [Drawing.Color]::Black } else { [Drawing.Color]::White }
                    $backing.Refresh(); [Windows.Forms.Application]::DoEvents()
                    Start-Sleep -Milliseconds 120
                    $sample = MeasureThemeRegion $targetHwnd $sampleRect
                    if (!$pendingWhite.Value) { $pendingWhite.Value = $sample; return }
                    $overWhite = $pendingWhite.Value; $pendingWhite.Value = $null
                    $overBlack = $sample
                    if (!$overWhite.Rect.Equals($overBlack.Rect)) { return }
                    $delta = if ($overWhite.Owned -and $overBlack.Owned) { [Math]::Round($overWhite.Median - $overBlack.Median, 1) } else { [double]::NaN }
                    $script:lastOpacitySample = [pscustomobject]@{
                        Expected = $expected
                        OverWhite = $overWhite
                        OverBlack = $overBlack
                        Delta = $delta
                    }
                    if (!$overWhite.Owned -or !$overBlack.Owned) { return }
                    if ($expected -eq 'Translucent') { $delta -ge 10.0 } else { [Math]::Abs($delta) -le 1.0 }
                })
            } catch {
                $detail = if ($script:lastOpacitySample) { $script:lastOpacitySample | ConvertTo-Json -Compress -Depth 4 } else { '<none>' }
                throw "$($_.Exception.Message) [last sample: $detail]"
            }
        }
    } finally {
        $backing.Close()
        $backing.Dispose()
    }
}

function WaitForBackdropLumaContrast([IntPtr]$targetHwnd, [scriptblock]$getRect, [double]$baseline, [ValidateSet('Lighter','Darker')]$direction, [string]$label) {
    $script:lastBackdropContrastSample = $null
    try {
        WithActiveWindowOnScreen $targetHwnd $label {
            param($scale)
            WaitFor "$label $direction than baseline ($baseline)" {
                $rect = & $getRect $scale
                if (!$rect) { return }
                $sample = MeasureThemeRegion $targetHwnd $rect
                $diff = if ($direction -eq 'Lighter') { $sample.Median - $baseline } else { $baseline - $sample.Median }
                $script:lastBackdropContrastSample = [pscustomobject]@{ Baseline = $baseline; Observed = $sample.Median; Direction = $direction; Owned = $sample.Owned }
                if ($sample.Owned -and $diff -ge 8.0) { $sample }
            }
        }
    } catch {
        $detail = if ($script:lastBackdropContrastSample) { $script:lastBackdropContrastSample | ConvertTo-Json -Compress -Depth 4 } else { '<none>' }
        throw "$($_.Exception.Message) [last sample: $detail]"
    }
}
