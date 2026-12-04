using namespace System.Windows.Automation

. "$PSScriptRoot/ScreenPixels.ps1"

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

function MeasureThemeRegion([IntPtr]$ownerHwnd, [Parameter(Mandatory)]$rect) {
    if ($rect.Width -lt 4 -or $rect.Height -lt 2) {
        return NewThemeSample $false "rect too small ($($rect.Width)x$($rect.Height))" $rect
    }
    $result = Invoke-OwnedScreenCapture $rect {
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
        $median = 0.0; $min = 0.0; $max = 0.0
        [PorchlightSmoke.ScreenPixels]::SummarizeLuma($pixels, [ref]$median, [ref]$min, [ref]$max)
        NewThemeSample $true '' $rect $median $min $max
    }
    if (!$result.Owned) { return NewThemeSample $false $result.Reason $rect }
    $result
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
        if ([PorchlightSmoke.ScreenPixels]::GetCursorPos([ref]$pt) -and
            $pt.X -ge $x -and $pt.X -lt $x + $w -and $pt.Y -ge $y -and $pt.Y -lt $y + 96) {
            $altY = $area.Y + $area.Height - $h
            if ($pt.Y -lt $altY -or $pt.Y -ge $altY + 96) { $y = $altY }
        }
        if (![PorchlightSmoke.ScreenPixels]::SetWindowPos($targetHwnd, [intptr](-1), $x, $y, $w, $h, 0x0010)) {
            throw 'Could not position fixture window topmost for theme pixel check'
        }
    }
    try { & $Action }
    finally { RestoreWindowNotTopMost $targetHwnd $original }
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

                $dragRect = MainWindowTitleBarDragRect $scale
                if (!$dragRect) { return }
                $titleBarDrag = MeasureThemeRegion $hwnd $dragRect

                $sx = [int][Math]::Ceiling($btn.Right + 16 * $scale)
                $sw = [int][Math]::Floor([Math]::Min(48 * $scale, $browser.Right - $sx - 12 * $scale))
                $sh = [Math]::Max(8, [int][Math]::Floor([Math]::Min(16 * $scale, $btn.Height * 0.5)))
                $sy = [int][Math]::Floor($btn.Top + ($btn.Height - $sh) / 2)
                $sidebar = MeasureThemeRegion $hwnd (NewScreenRect $sx $sy $sw $sh)

                $pad = if (!$pane.IsEmpty -and ($pane.Top - $frame.Top) -ge 3) { [int][Math]::Floor($pane.Top - $frame.Top) } else { [Math]::Max(3, [int][Math]::Round(4 * $scale)) }
                $ww = [int][Math]::Floor([Math]::Min(64 * $scale, $frame.Width * 0.50))
                $wx = [int][Math]::Floor($frame.Left + ($frame.Width - $ww) / 2)
                $workspace = MeasureThemeRegion $hwnd (NewScreenRect $wx ([int][Math]::Floor($frame.Top) + 1) $ww ([Math]::Max(2, $pad - 2)))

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
                    WorkspaceFrame = $workspace
                    SidebarToggle = $sidebarToggle
                    CloseButton = $closeButton
                }
                (Test-SurfacePolarity $titleBarDrag $expected) -and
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
                    $ext = New-Object PorchlightSmoke.ScreenPixels+Rect
                    if ([PorchlightSmoke.ScreenPixels]::DwmGetWindowAttribute($settingsHwnd, 9, [ref]$ext, [Runtime.InteropServices.Marshal]::SizeOf($ext)) -ne 0) {
                        return
                    }
                    $origin = New-Object PorchlightSmoke.ScreenPixels+NativePoint
                    if (![PorchlightSmoke.ScreenPixels]::ClientToScreen($settingsHwnd, [ref]$origin)) { return }
                    $tbH = $origin.Y - $ext.Top
                    if ($tbH -lt 12) { return }
                    $tw = [Math]::Max(24, [int][Math]::Floor([Math]::Min(64 * $scale, ($ext.Right - $ext.Left) * 0.22)))
                    $tx = $ext.Left + [int][Math]::Floor(($ext.Right - $ext.Left) * 0.45)
                    $ty = $ext.Top + [int][Math]::Floor($tbH * 0.35)
                    $th = [Math]::Max(4, [int][Math]::Floor($tbH * 0.35))
                    MeasureThemeRegion $settingsHwnd (NewScreenRect $tx $ty $tw $th)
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

function SampleActiveBackdropLuma([IntPtr]$targetHwnd, [scriptblock]$getRect, [string]$label) {
    WithTopMostOnScreen $targetHwnd {
        [void](WaitFor "$label foreground for active backdrop" {
            [PorchlightChrome]::GetForegroundWindow() -eq $targetHwnd -or [PorchlightChrome]::SetForegroundWindow($targetHwnd)
        })
        $scale = [PorchlightChrome]::GetDpiForWindow($targetHwnd) / 96.0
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
    if (WindowsHighContrastEnabled -or !(WindowsTransparencyEnabled)) {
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
        WithTopMostOnScreen $targetHwnd {
            $rect = SaveWindowRect $targetHwnd
            $backing.Bounds = [Drawing.Rectangle]::new($rect.X, $rect.Y, $rect.Width, $rect.Height)
            $backing.Show()
            # Keep the contrasting surface directly behind the active fixture window in Z-order.
            [void][PorchlightSmoke.ScreenPixels]::SetWindowPos($backing.Handle, $targetHwnd, $rect.X, $rect.Y, $rect.Width, $rect.Height, 0x0010)
            [void](WaitFor "$label foreground above backing surface" {
                [PorchlightChrome]::GetForegroundWindow() -eq $targetHwnd -or [PorchlightChrome]::SetForegroundWindow($targetHwnd)
            })
            $scale = [PorchlightChrome]::GetDpiForWindow($targetHwnd) / 96.0
            try {
                [void](WaitFor "$label $expected backdrop over contrasting backing surface" {
                    $sampleRect = & $getRect $scale
                    if (!$sampleRect) { return }

                    $backing.BackColor = [Drawing.Color]::White
                    $backing.Refresh(); [Windows.Forms.Application]::DoEvents()
                    Start-Sleep -Milliseconds 120
                    $overWhite = MeasureThemeRegion $targetHwnd $sampleRect

                    $backing.BackColor = [Drawing.Color]::Black
                    $backing.Refresh(); [Windows.Forms.Application]::DoEvents()
                    Start-Sleep -Milliseconds 120
                    $overBlack = MeasureThemeRegion $targetHwnd $sampleRect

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

function WaitForMicaContrast($settings, [IntPtr]$targetHwnd, [scriptblock]$getRect, [string]$label) {
    if (WindowsHighContrastEnabled -or !(WindowsTransparencyEnabled) -or !(WindowsSupportsMica)) {
        Write-Host "Skipping $label Mica Alt vs Mica contrast check: requires Windows 11 with Transparency Effects enabled and High Contrast off."
        return
    }
    SelectBackdrop $settings 'Mica Alt'
    $micaAlt = SampleActiveBackdropLuma $targetHwnd $getRect "$label Mica Alt"
    SelectBackdrop $settings 'Mica'
    $script:lastMicaContrastSample = $null
    try {
        $mica = WithTopMostOnScreen $targetHwnd {
            [void](WaitFor "$label foreground for Mica contrast" {
                [PorchlightChrome]::GetForegroundWindow() -eq $targetHwnd -or [PorchlightChrome]::SetForegroundWindow($targetHwnd)
            })
            $scale = [PorchlightChrome]::GetDpiForWindow($targetHwnd) / 96.0
            WaitFor "$label Mica lighter than Mica Alt ($($micaAlt.Median))" {
                $rect = & $getRect $scale
                if (!$rect) { return }
                $sample = MeasureThemeRegion $targetHwnd $rect
                $script:lastMicaContrastSample = [pscustomobject]@{ MicaAlt = $micaAlt.Median; Mica = $sample.Median; Owned = $sample.Owned }
                if ($sample.Owned -and ($sample.Median - $micaAlt.Median) -ge 8.0) { $sample }
            }
        }
        SelectBackdrop $settings 'Mica Alt'
        [void](WithTopMostOnScreen $targetHwnd {
            [void](WaitFor "$label foreground for restored Mica Alt contrast" {
                [PorchlightChrome]::GetForegroundWindow() -eq $targetHwnd -or [PorchlightChrome]::SetForegroundWindow($targetHwnd)
            })
            $scale = [PorchlightChrome]::GetDpiForWindow($targetHwnd) / 96.0
            WaitFor "$label restored Mica Alt darker than Mica ($($mica.Median))" {
                $rect = & $getRect $scale
                if (!$rect) { return }
                $sample = MeasureThemeRegion $targetHwnd $rect
                $script:lastMicaContrastSample = [pscustomobject]@{ Mica = $mica.Median; RestoredMicaAlt = $sample.Median; Owned = $sample.Owned }
                if ($sample.Owned -and ($mica.Median - $sample.Median) -ge 8.0) { $sample }
            }
        })
    } catch {
        $detail = if ($script:lastMicaContrastSample) { $script:lastMicaContrastSample | ConvertTo-Json -Compress -Depth 4 } else { '<none>' }
        throw "$($_.Exception.Message) [last sample: $detail]"
    }
}
