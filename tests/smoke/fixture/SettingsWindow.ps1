using namespace System.Windows.Automation

. "$PSScriptRoot/ScreenPixels.ps1"

function ClickShortcut($settings, $id) {
    (WaitFor "enabled $id" {
        $item = FindId $id $settings
        if ($item.Current.IsEnabled) { $item }
    }).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
}

function WaitShortcutFocus($settings, $id) {
    [void](WaitFor "shortcut control ready: $id (line $($MyInvocation.ScriptLineNumber))" {
        $row = FindId $id $settings
        $row -and !$row.Current.IsOffscreen -and $row.Current.ItemStatus -ne 'Editing' -and
            ($id -notlike 'Shortcut_*' -or !(FindId RecorderField $settings)) -and
            (!$CheckFocus -or $row.Current.HasKeyboardFocus)
    })
}

function SettingsButton {
    $button = FindId SettingsButton
    if ($button -and $button.Current.Name -ceq 'Settings' -and $button.Current.IsEnabled -and !$button.Current.IsOffscreen) { $button }
}
function FindSettings {
    $windows = [AutomationElement]::RootElement.FindAll('Children', [AndCondition]::new(
        [PropertyCondition]::new([AutomationElement]::ProcessIdProperty, $viewer.Id),
        [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Window),
        [PropertyCondition]::new([AutomationElement]::NameProperty, 'Porchlight Settings')))
    if ($windows.Count -gt 1) { throw 'More than one Settings window for this fixture' }
    if ($windows.Count) {
        $handle = [IntPtr]$windows[0].Current.NativeWindowHandle
        if ($handle -eq [IntPtr]::Zero -or $handle -eq $hwnd) { throw 'Settings is not a separate window' }
        $windows[0]
    }
}
function OpenSettings([switch]$WaitForActivation) {
    (WaitFor 'enabled main window Settings button' { SettingsButton }).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    WaitForOpenSettings -WaitForActivation:$WaitForActivation
}
function WaitForOpenSettings([switch]$WaitForActivation) {
    $settings = WaitFor 'fixture Settings window' { FindSettings }
    if ($settings.GetCurrentPattern([WindowPattern]::Pattern).Current.IsModal -or !$root.Current.IsEnabled) { throw 'Settings blocked the main window' }
    if ($CheckFocus -or $WaitForActivation) {
        [void](WaitFor 'active Settings window' { [PorchlightChrome]::GetForegroundWindow() -eq [IntPtr]$settings.Current.NativeWindowHandle })
    }
    $settings
}

function HitTestedSettingsTitleBar($settings, [Nullable[int]]$TopEdgeY = $null) {
    $window = [IntPtr]$settings.Current.NativeWindowHandle
    $titleBar = FindId SettingsTitleBar $settings
    if (!$titleBar -or $titleBar.Current.Name -cne $settings.Current.Name) { return }
    $bar = $titleBar.Current.BoundingRectangle
    if ($bar.IsEmpty) { return }
    $x = [int]($bar.Left + $bar.Width / 2)
    $y = [int]($bar.Top + $bar.Height / 2)
    if ([PorchlightChrome]::Hit($window, $x, $y) -ne 2) { return } # HTCAPTION
    if ($null -ne $TopEdgeY -and [PorchlightChrome]::Hit($window, $x, $TopEdgeY) -ne 2) { return }
    $scale = [PorchlightChrome]::GetDpiForWindow($window) / 96.0
    $drag = NewScreenRect ($x - 24 * $scale) ($y - 6 * $scale) (48 * $scale) (12 * $scale)

    # Maximize and Restore have different UIA IDs but must both hit HTMAXBUTTON.
    $maximized = $settings.GetCurrentPattern([WindowPattern]::Pattern).Current.WindowVisualState -eq 'Maximized'
    $zoom = if ($maximized) { 'Restore' } else { 'Maximize' }
    $hits = [ordered]@{ Minimize = 8; $zoom = 9; Close = 20 }
    $rects = [ordered]@{}
    foreach ($id in $hits.Keys) {
        $r = (FindId $id $settings).Current.BoundingRectangle
        if (!$r -or $r.IsEmpty) { return }
        $cx = [int]($r.Left + $r.Width / 2)
        if ([PorchlightChrome]::Hit($window, $cx, [int]($r.Top + $r.Height / 2)) -ne $hits[$id]) { return }
        if ($null -ne $TopEdgeY -and [PorchlightChrome]::Hit($window, $cx, $TopEdgeY) -ne $hits[$id]) { return }
        $rects[$id] = $r
    }
    [pscustomobject]@{ Bounds = $bar; Drag = $drag; Center = [Drawing.Point]::new($x, $y); Buttons = $rects }
}

function SelectSettingsPage($settings, $name) {
    $item = WaitFor "$name navigation item" { FindId "${name}Category" $settings }
    if ($CheckFocus) { $item.SetFocus() }
    $item.GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    [void](WaitFor "$name page heading" { FindId "${name}PageHeading" $settings })
}

function CloseSettings($settings) {
    $settings.GetCurrentPattern([WindowPattern]::Pattern).Close()
    [void](WaitFor 'Settings window to close' { !(FindSettings) })
}

$previewLines = @('C:\work> git diff', '└─ != => ffi 0123456789 日本語')

function SetTerminalFontSize($settings, $points) {
    (FindId TerminalFontSize $settings).GetCurrentPattern([RangeValuePattern]::Pattern).SetValue($points)
}

function TerminalRowHeight($text, $word) {
    # TermControl exposes cell geometry through text ranges, not the FontSize attribute.
    $match = $text.DocumentRange.FindText($word, $false, $false)
    if ($match) {
        $rects = $match.GetBoundingRectangles()
        if ($rects.Count -eq 1) { $rects[0].Height }
    }
}

function VisibleSuggestions($settings) {
    $settings.FindFirst('Descendants', [AndCondition]::new(
        [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, 'SuggestionsList'),
        [PropertyCondition]::new([AutomationElement]::IsOffscreenProperty, $false)))
}
function SegmentedItems($picker) {
    if ($picker) {
        $picker.FindAll('Descendants', [PropertyCondition]::new([AutomationElement]::IsSelectionItemPatternAvailableProperty, $true))
    }
}
function SetSteadyCursor($settings, $shape) {
    $option = WaitFor "$shape cursor option" {
        SegmentedItems (FindId CursorShapePicker $settings) | Where-Object { $_.Current.Name -ceq $shape }
    }
    $option.GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    $blink = (FindId CursorBlinkSwitch $settings).GetCurrentPattern([TogglePattern]::Pattern)
    if ($blink.Current.ToggleState -eq 'On') { $blink.Toggle() }
    [void](WaitFor "steady $shape cursor" { (FindId TerminalPreviewSample $settings).Current.HelpText -ceq "$shape cursor" })
}

$darkSchemes = 'Catppuccin Frappe','Catppuccin Macchiato','Catppuccin Mocha'
function ChooseScheme($settings, $mode, [string[]]$expected, $current, $next) {
    ChooseSettingsItem $settings "${mode}SchemePicker" $expected $current $next
    [void](WaitFor 'Appearance page accessible after closing the popup' {
        $picker = FindId ColorModePicker $settings
        $picker -and @(SegmentedItems $picker).Count -eq 3
    })
}

function ChooseSound($settings, $kind, $current, $next) {
    ChooseSettingsItem $settings "${kind}Sound" 'Default','Reminder','Mail','IM','SMS','None' $current $next
}

function ChooseSettingsItem($settings, $id, [string[]]$expected, $current, $next) {
    $combo = WaitFor "enabled $id" {
        $c = FindId $id $settings
        if ($c.Current.IsEnabled -and $c.Current.ControlType -eq [ControlType]::ComboBox) { $c }
    }
    $dropdown = $combo.GetCurrentPattern([ExpandCollapsePattern]::Pattern)
    $dropdown.Expand()
    $items = WaitFor "$id items" {
        $found = @(SegmentedItems $combo)
        if ($found.Count -ge $expected.Count) { $found }
    }
    $selected = $combo.GetCurrentPattern([SelectionPattern]::Pattern).Current.GetSelection()
    if (($items.Current.Name -join ',') -cne ($expected -join ',') -or $selected.Count -lt 1 -or $selected[0].Current.Name -cne $current) {
        throw "Unexpected $id choices: [$($items.Current.Name -join ', ')] selected '$($selected[0].Current.Name)'"
    }
    ($items | Where-Object { $_.Current.Name -ceq $next }).GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    if ($dropdown.Current.ExpandCollapseState -ne 'Collapsed') { $dropdown.Collapse() }
    [void](WaitFor "$id selection committed" {
        $restored = FindId $id $settings
        $restored -and $restored.GetCurrentPattern([SelectionPattern]::Pattern).Current.GetSelection()[0].Current.Name -ceq $next
    })
}

function NativeFace($text) {
    $text.DocumentRange.GetAttributeValue([TextPattern]::FontNameAttribute)
}
function TokensAre($picker, [string[]]$expected, [switch]$ordered) {
    if (!$picker -or $picker.GetCurrentPattern([ValuePattern]::Pattern).Current.Value) { return $false }
    # Count committed token containers, not TextBlocks in a suggestion popup.
    $listItem = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ListItem)
    $names = foreach ($item in $picker.FindAll('Children', $listItem)) {
        if (FindId PART_RemoveButton $item) { $item.Current.Name }
    }
    if (!$ordered) { $names = $names | Sort-Object; $expected = $expected | Sort-Object }
    ($names -join ',') -ceq ($expected -join ',')
}
function RemoveChip($picker, $tag) {
    $listItem = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ListItem)
    $name = [PropertyCondition]::new([AutomationElement]::NameProperty, $tag)
    $chip = WaitFor "$tag chip" { $picker.FindFirst('Children', [AndCondition]::new($listItem, $name)) }
    (FindId PART_RemoveButton $chip).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
}

function SelectSegmentedOption($settings, [string]$pickerId, [string]$choice, [string]$label, [string[]]$expectedOrder = @()) {
    $option = WaitFor "$label option $choice" {
        $items = @(SegmentedItems (FindId $pickerId $settings))
        if ($expectedOrder.Count -and ($items.Count -ne $expectedOrder.Count -or ($items.Current.Name -join ',') -cne ($expectedOrder -join ','))) { return }
        $items | Where-Object { $_.Current.Name -ceq $choice }
    }
    $pattern = $option.GetCurrentPattern([SelectionItemPattern]::Pattern)
    $pattern.Select()
    [void](WaitFor "$label $choice selected" { $pattern.Current.IsSelected })
}

function SelectedSegmentedOption($settings, [string]$pickerId) {
    $picker = FindId $pickerId $settings
    if (!$picker) { return }
    $selected = $picker.GetCurrentPattern([SelectionPattern]::Pattern).Current.GetSelection()
    if ($selected.Count -eq 1) { $selected[0].Current.Name }
}

function SelectColorMode($settings, [ValidateSet('System','Light','Dark')]$mode) {
    SelectSegmentedOption $settings ColorModePicker $mode 'color mode' @('System','Light','Dark')
}

function SelectBackdrop($settings, [ValidateSet('Mica','Mica Alt','Acrylic','None')]$backdrop) {
    SelectSegmentedOption $settings BackdropPicker $backdrop 'backdrop' @('Mica','Mica Alt','Acrylic','None')
}

function SelectedBackdrop($settings) {
    SelectedSegmentedOption $settings BackdropPicker
}

function SettingsToggle($settings, $id) {
    $switch = FindId $id $settings
    if ($switch) { $switch.GetCurrentPattern([TogglePattern]::Pattern) }
}

function SelectScrollbarVisibility($settings, [ValidateSet('Visible','Hidden','Always')]$mode) {
    SelectSegmentedOption $settings ScrollbarVisibilityPicker $mode 'scrollbar visibility'
}

function SelectedScrollbarVisibility($settings) {
    SelectedSegmentedOption $settings ScrollbarVisibilityPicker
}

function SelectIntenseTextStyle($settings, [ValidateSet('None','Bold','Bright','Both')]$style) {
    SelectSegmentedOption $settings IntenseTextStylePicker $style 'intense text style' @('None','Bold','Bright','Both')
}

function SelectedIntenseTextStyle($settings) {
    SelectedSegmentedOption $settings IntenseTextStylePicker
}

function TextSpanColor($text, [string]$word) {
    $match = $text.DocumentRange.FindText($word, $false, $false)
    if (!$match) { return $null }
    $color = $match.GetAttributeValue([TextPattern]::ForegroundColorAttribute)
    if ($color -isnot [int] -or $color -lt 0 -or $color -gt 0xFFFFFF) { return $null }
    # UI Automation puts red in the low byte of a COLORREF.
    '#{0:X2}{1:X2}{2:X2}' -f ($color -band 255), (($color -shr 8) -band 255), ($color -shr 16)
}

function MeasureTextSpanInk([IntPtr]$targetHwnd, $range, [string]$label, [ValidateSet('R','G')][string]$channel = 'R', [string]$requireFont = 'Cascadia Code') {
    if (!$range) { throw "Missing text range for $label" }
    if ($requireFont -and $range.GetAttributeValue([TextPattern]::FontNameAttribute) -notlike "*$requireFont*") {
        throw "$requireFont was not selected for $label"
    }
    $rects = $range.GetBoundingRectangles()
    if ($rects.Count -ne 1) {
        throw "Specimen rectangles for $label`: count=$($rects.Count), values=$($rects -join ';')"
    }
    $r = $rects[0]
    $rect = NewScreenRect ([int][Math]::Round($r.X)) ([int][Math]::Round($r.Y)) ([int][Math]::Round($r.Width)) ([int][Math]::Round($r.Height))
    $original = SaveWindowRect $targetHwnd
    $entry = @{ stable = 0; reason = '' }
    WithPerMonitorDpi {
        if (![PorchlightSmoke.ScreenPixels]::SetWindowPos($targetHwnd, [intptr](-1), 0, 0, 0, 0, 0x13)) {
            throw "Cannot expose fixture for $label"
        }
        try {
            try {
                [void](WaitFor "three stable, nonblank unobscured glyph masks for $label" {
                    $cap = CaptureRectGlyphMask $targetHwnd $rect $channel
                    if (!$cap.Owned) {
                        $entry.stable = 0
                        $entry.reason = $cap.Reason
                        return
                    }
                    $entry.reason = ''
                    if ($entry.hash -ceq $cap.Hash) { $entry.stable++ } else { $entry.stable = 1 }
                    $entry.hash = $cap.Hash; $entry.ink = $cap.Ink; $entry.size = $cap.Size
                    $cap.Ink -gt 50 -and $cap.Ink -lt $cap.MaskLength / 2 -and $entry.stable -ge 3
                })
            } catch {
                $detail = if ($entry.reason) { " [last capture: $($entry.reason)]" } elseif ($entry.size) { " [last capture: size=$($entry.size) ink=$($entry.ink) stable=$($entry.stable)]" } else { '' }
                throw "$($_.Exception.Message)$detail"
            }
        } finally {
            RestoreWindowNotTopMost $targetHwnd $original
        }
    }
    return $entry
}

function TerminalScrollBar($pane) {
    $pane.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ScrollBar))
}

function WaitForScrollbarGutter($pane, [bool]$visible, $label, [switch]$requireScrollback) {
    WaitFor "$label scrollbar gutter $(if ($visible) { 'shown' } else { 'hidden' })" {
        $sb = TerminalScrollBar $pane
        if (!$visible) {
            return !$sb -or $sb.Current.IsOffscreen -or $sb.Current.BoundingRectangle.Width -le 0
        }
        if (!$sb -or $sb.Current.IsOffscreen -or !$sb.Current.IsEnabled) { return }
        $r = $sb.Current.BoundingRectangle
        if ($r.IsEmpty -or $r.Width -le 0 -or $r.Height -le 0) { return }
        if ($requireScrollback) {
            $rv = $null
            if (!$sb.TryGetCurrentPattern([RangeValuePattern]::Pattern, [ref]$rv) -or $rv.Current.Maximum -le 0) { return }
        }
        $sb
    }
}

function WindowsAutoHideScrollBars {
    $val = (Get-ItemProperty -Path 'HKCU:\Control Panel\Accessibility' -Name DynamicScrollbars -ErrorAction SilentlyContinue).DynamicScrollbars
    ($null -eq $val) -or ([int]$val -ne 0)
}

function SettingsPageScrollContainer($settings) {
    $frame = FindId TerminalPreviewSample $settings
    $scrollable = [TreeWalker]::new([PropertyCondition]::new([AutomationElement]::IsScrollPatternAvailableProperty, $true))
    $page = $scrollable.GetParent($frame) # Only scroll the enclosing Settings page, never the terminal.
    [pscustomobject]@{ Page = $page; Scroll = $page.GetCurrentPattern([ScrollPattern]::Pattern) }
}

function MeasureScrollbarRect([IntPtr]$ownerHwnd, [int]$x, [int]$y, [int]$w, [int]$h) {
    $rect = NewScreenRect $x $y $w $h
    WithPerMonitorDpi {
        $bodyTop = $w + 2; $bodyBottom = $h - $w - 2
        $step = [Math]::Max(4, [int]($w / 4))
        if ($w -lt 8 -or $h -lt 32 -or ($bodyBottom - 3 * $step) -lt $bodyTop) {
            return [pscustomobject]@{ Owned = $false; Reason = "scrollbar rect too small for arrow+thumb scanlines (${w}x${h})"; Rect = $rect }
        }
        $pt = [Drawing.Point]::Empty
        if ([PorchlightSmoke.ScreenPixels]::GetCursorPos([ref]$pt) -and
            $pt.X -ge $x - 4 -and $pt.X -le $x + $w + 4 -and
            $pt.Y -ge $y - 4 -and $pt.Y -le $y + $h + 4) {
            throw "Pointer at ($($pt.X),$($pt.Y)) overlaps sampled scrollbar ($x,$y,${w}x${h})."
        }

        $ax0 = [Math]::Max(2, [int]($w / 5)); $ax1 = [Math]::Min($w - 2, [int](4 * $w / 5))
        [int[]]$arrowYs = @([Math]::Max(1, [int]($w / 2) - 1), [Math]::Min($w - 2, [int]($w / 2)))
        [int[]]$thumbYs = @(($bodyBottom - $step), ($bodyBottom - 2 * $step), ($bodyBottom - 3 * $step))

        Invoke-OwnedScreenCapture $rect {
            # Prove HWND ownership of every exact pixel coordinate read across all arrow and thumb scanlines.
            $occ = [IntPtr]::Zero; $bx = 0; $by = 0
            if (![PorchlightSmoke.ScreenPixels]::VerifyScanlinesOwned($ownerHwnd, $x, $y, $arrowYs, $ax0, $ax1, 1, [ref]$occ, [ref]$bx, [ref]$by) -or
                ![PorchlightSmoke.ScreenPixels]::VerifyScanlinesOwned($ownerHwnd, $x, $y, $thumbYs, 2, $w - 2, -1, [ref]$occ, [ref]$bx, [ref]$by)) {
                "at ($bx,$by) by HWND $occ (expected $ownerHwnd)"
            }
        } {
            param($bmp)
            $arrowDiff = 0
            foreach ($py in $arrowYs) {
                $bg = $bmp.GetPixel(1, $py)
                for ($px = $ax0; $px -lt $ax1; $px++) {
                    $c = $bmp.GetPixel($px, $py)
                    $d = [Math]::Abs([int]$c.R - [int]$bg.R) + [Math]::Abs([int]$c.G - [int]$bg.G) + [Math]::Abs([int]$c.B - [int]$bg.B)
                    if ($d -gt $arrowDiff) { $arrowDiff = $d }
                }
            }

            $thumbDiff = 0; $thumbPixels = 0
            foreach ($py in $thumbYs) {
                $bg = $bmp.GetPixel(2, $py)
                for ($px = 2; $px -lt ($w - 2); $px++) {
                    $c = $bmp.GetPixel($px, $py)
                    $d = [Math]::Abs([int]$c.R - [int]$bg.R) + [Math]::Abs([int]$c.G - [int]$bg.G) + [Math]::Abs([int]$c.B - [int]$bg.B)
                    if ($d -gt $thumbDiff) { $thumbDiff = $d }
                    if ($d -ge 30) { $thumbPixels++ }
                }
            }

            [pscustomobject]@{
                Owned = $true
                Reason = ''
                ArrowContrast = $arrowDiff
                ThumbContrast = $thumbDiff
                ThumbPixels = $thumbPixels
                Rect = $rect
            }
        }
    }
}

function MeasureScrollbarVisual($scrollBar, [IntPtr]$ownerHwnd) {
    $r = $scrollBar.Current.BoundingRectangle
    if ($r.IsEmpty) {
        return [pscustomobject]@{ Owned = $false; Reason = 'empty scrollbar rect' }
    }
    MeasureScrollbarRect $ownerHwnd ([int][Math]::Floor($r.X)) ([int][Math]::Floor($r.Y)) ([int][Math]::Ceiling($r.Width)) ([int][Math]::Ceiling($r.Height))
}

function WaitForScrollbarVisual($pane, [IntPtr]$ownerHwnd, [bool]$expanded, $label, [switch]$requireThumb) {
    $sb = WaitForScrollbarGutter $pane $true $label -requireScrollback:$requireThumb
    $script:lastScrollbarSample = $null
    try {
        return WaitFor "$label scrollbar $(if ($expanded) { 'expanded' } else { 'collapsed (thin indicator)' })$(if ($requireThumb) { ' with visible thumb' })" {
            $sample = MeasureScrollbarVisual $sb $ownerHwnd
            $script:lastScrollbarSample = $sample
            if (!$sample.Owned) { return }
            $arrowOk = if ($expanded) { $sample.ArrowContrast -ge 120 } else { $sample.ArrowContrast -lt 60 }
            $thumbOk = !$requireThumb -or ($sample.ThumbContrast -ge 30 -and $sample.ThumbPixels -ge 6)
            if ($arrowOk -and $thumbOk) { $sample }
        }
    } catch {
        $detail = if ($script:lastScrollbarSample) { $script:lastScrollbarSample | ConvertTo-Json -Compress } else { '<none>' }
        throw "$($_.Exception.Message) [last sample: $detail]"
    }
}

function PositionWindowAvoidCursor([IntPtr]$targetHwnd, [int]$width, [int]$height, [ValidateSet('Left','Right')]$prefer) {
    WithPerMonitorDpi {
        $area = [Windows.Forms.Screen]::FromHandle($targetHwnd).WorkingArea
        $w = [Math]::Min($width, $area.Width); $h = [Math]::Min($height, $area.Height)
        $x = if ($prefer -eq 'Left') { $area.X } else { $area.X + $area.Width - $w }
        $y = $area.Y
        $pt = [Drawing.Point]::Empty
        if ([PorchlightSmoke.ScreenPixels]::GetCursorPos([ref]$pt) -and
            $pt.X -ge $x -and $pt.X -lt $x + $w -and $pt.Y -ge $y -and $pt.Y -lt $y + $h) {
            # Shift vertically if possible so the stationary cursor stays outside the scrollbar edge.
            $altY = if ($pt.Y - $area.Y -gt $area.Height / 2) { $area.Y } else { $area.Y + $area.Height - $h }
            if ($pt.Y -lt $altY -or $pt.Y -ge $altY + $h) { $y = $altY }
        }
        if (![PorchlightSmoke.ScreenPixels]::SetWindowPos($targetHwnd, [intptr](-1), $x, $y, $w, $h, 0x0040)) {
            throw 'Could not position fixture window topmost for scrollbar pixel check'
        }
    }
}
