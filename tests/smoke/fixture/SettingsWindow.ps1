using namespace System.Windows.Automation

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
function OpenSettings {
    (WaitFor 'enabled main window Settings button' { SettingsButton }).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    $settings = WaitFor 'fixture Settings window' { FindSettings }
    if ($settings.GetCurrentPattern([WindowPattern]::Pattern).Current.IsModal -or !$root.Current.IsEnabled) { throw 'Settings blocked the main window' }
    if ($CheckFocus) {
        [void](WaitFor 'active Settings window' { [PorchlightChrome]::GetForegroundWindow() -eq [IntPtr]$settings.Current.NativeWindowHandle })
    }
    $settings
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
function SendSettingsKey($settings, [int]$key, [int]$scan) {
    # Address only this fixture's Settings input site, never the desktop keyboard.
    $site = $settings.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::ClassNameProperty, 'InputSiteWindowClass'))
    $child = [IntPtr]$site.Current.NativeWindowHandle
    if ($child -eq [IntPtr]::Zero -or $site.Current.ProcessId -ne $viewer.Id -or [PorchlightChrome]::GetForegroundWindow() -ne [IntPtr]$settings.Current.NativeWindowHandle) {
        throw 'No active fixture Settings input site'
    }
    $down = ($scan -shl 16) -bor 1
    if (![PorchlightChrome]::PostMessage($child, 0x100, $key, $down) -or ![PorchlightChrome]::PostMessage($child, 0x101, $key, (0xc0000000L -bor $down))) {
        throw "Could not send key $key to Settings"
    }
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
    $combo = WaitFor "enabled $mode color scheme picker" {
        $c = FindId "${mode}SchemePicker" $settings
        if ($c.Current.IsEnabled -and $c.Current.ControlType -eq [ControlType]::ComboBox) { $c }
    }
    $dropdown = $combo.GetCurrentPattern([ExpandCollapsePattern]::Pattern)
    $dropdown.Expand()
    $items = WaitFor "$mode color scheme items" {
        $found = @(SegmentedItems $combo)
        if ($found.Count -ge $expected.Count) { $found }
    }
    $selected = $combo.GetCurrentPattern([SelectionPattern]::Pattern).Current.GetSelection()
    if (($items.Current.Name -join ',') -cne ($expected -join ',') -or $selected.Count -lt 1 -or $selected[0].Current.Name -cne $current) {
        throw "Unexpected $mode schemes: [$($items.Current.Name -join ', ')] selected '$($selected[0].Current.Name)'"
    }
    ($items | Where-Object { $_.Current.Name -ceq $next }).GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    if ($dropdown.Current.ExpandCollapseState -ne 'Collapsed') { $dropdown.Collapse() }
    [void](WaitFor 'Appearance page accessible after closing the popup' {
        $picker = FindId ColorModePicker $settings
        $picker -and @(SegmentedItems $picker).Count -eq 3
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

function SelectScrollbarVisibility($settings, [ValidateSet('Visible','Hidden','Always')]$mode) {
    $option = WaitFor "$mode scrollbar visibility option" {
        SegmentedItems (FindId ScrollbarVisibilityPicker $settings) | Where-Object { $_.Current.Name -ceq $mode }
    }
    $pattern = $option.GetCurrentPattern([SelectionItemPattern]::Pattern)
    $pattern.Select()
    [void](WaitFor "scrollbar visibility $mode selected" { $pattern.Current.IsSelected })
}

function SelectedScrollbarVisibility($settings) {
    $picker = FindId ScrollbarVisibilityPicker $settings
    if (!$picker) { return }
    $selected = $picker.GetCurrentPattern([SelectionPattern]::Pattern).Current.GetSelection()
    if ($selected.Count -eq 1) { $selected[0].Current.Name }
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

function EnsureScrollbarPixelHelpers {
    if ('PorchlightSmoke.ScrollbarPixels' -as [type]) { return }
    Add-Type -AssemblyName System.Drawing.Common,System.Windows.Forms
    Add-Type -Namespace PorchlightSmoke -Name ScrollbarPixels -MemberDefinition @'
[StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
[DllImport("user32")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
[DllImport("user32")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
[DllImport("user32")] public static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
[DllImport("user32")] public static extern bool GetCursorPos(out System.Drawing.Point point);
'@
}

function SaveWindowRect([IntPtr]$targetHwnd) {
    EnsureScrollbarPixelHelpers
    $oldDpi = [PorchlightSmoke.ScrollbarPixels]::SetThreadDpiAwarenessContext([intptr](-4))
    try {
        $rect = New-Object PorchlightSmoke.ScrollbarPixels+Rect
        if (![PorchlightSmoke.ScrollbarPixels]::GetWindowRect($targetHwnd, [ref]$rect)) {
            throw 'Could not read window bounds'
        }
        [pscustomobject]@{ X = $rect.Left; Y = $rect.Top; Width = $rect.Right - $rect.Left; Height = $rect.Bottom - $rect.Top }
    } finally {
        [void][PorchlightSmoke.ScrollbarPixels]::SetThreadDpiAwarenessContext($oldDpi)
    }
}

function MeasureScrollbarArrowContrast($scrollBar) {
    EnsureScrollbarPixelHelpers
    $oldDpi = [PorchlightSmoke.ScrollbarPixels]::SetThreadDpiAwarenessContext([intptr](-4))
    try {
        $r = $scrollBar.Current.BoundingRectangle
        if ($r.IsEmpty -or $r.Width -lt 8 -or $r.Height -lt 32) { return -1 }
        $x = [int][Math]::Floor($r.X); $y = [int][Math]::Floor($r.Y)
        $w = [int][Math]::Ceiling($r.Width); $boxH = [Math]::Min($w, [int][Math]::Ceiling($r.Height))
        $pt = [Drawing.Point]::Empty
        if ([PorchlightSmoke.ScrollbarPixels]::GetCursorPos([ref]$pt) -and
            $pt.X -ge $x - 4 -and $pt.X -le $x + $w + 4 -and
            $pt.Y -ge $y - 4 -and $pt.Y -le $y + [int][Math]::Ceiling($r.Height) + 4) {
            throw "Pointer at ($($pt.X),$($pt.Y)) overlaps sampled scrollbar ($x,$y,${w}x$([int]$r.Height))."
        }
        $bmp = [Drawing.Bitmap]::new($w, $boxH, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $g = [Drawing.Graphics]::FromImage($bmp)
        try {
            $g.CopyFromScreen($x, $y, 0, 0, [Drawing.Size]::new($w, $boxH))
            $bg = $bmp.GetPixel(1, 1)
            $maxDiff = 0
            $x0 = [Math]::Max(2, [int]($w / 5)); $x1 = [Math]::Min($w - 2, [int](4 * $w / 5))
            $y0 = [Math]::Max(2, [int]($boxH / 5)); $y1 = [Math]::Min($boxH - 2, [int](4 * $boxH / 5))
            for ($py = $y0; $py -lt $y1; $py++) {
                for ($px = $x0; $px -lt $x1; $px++) {
                    $c = $bmp.GetPixel($px, $py)
                    $diff = [Math]::Abs([int]$c.R - [int]$bg.R) + [Math]::Abs([int]$c.G - [int]$bg.G) + [Math]::Abs([int]$c.B - [int]$bg.B)
                    if ($diff -gt $maxDiff) { $maxDiff = $diff }
                }
            }
            $maxDiff
        } finally { $g.Dispose(); $bmp.Dispose() }
    } finally {
        [void][PorchlightSmoke.ScrollbarPixels]::SetThreadDpiAwarenessContext($oldDpi)
    }
}

function WaitForScrollbarExpandedState($pane, [bool]$expanded, $label) {
    $sb = WaitForScrollbarGutter $pane $true $label
    WaitFor "$label scrollbar $(if ($expanded) { 'expanded' } else { 'collapsed (thin indicator)' })" {
        $contrast = MeasureScrollbarArrowContrast $sb
        if ($expanded) { $contrast -ge 120 } else { $contrast -ge 0 -and $contrast -lt 60 }
    }
}

function PositionWindowAvoidCursor([IntPtr]$targetHwnd, [int]$width, [int]$height, [ValidateSet('Left','Right')]$prefer) {
    EnsureScrollbarPixelHelpers
    $oldDpi = [PorchlightSmoke.ScrollbarPixels]::SetThreadDpiAwarenessContext([intptr](-4))
    try {
        $area = [Windows.Forms.Screen]::FromHandle($targetHwnd).WorkingArea
        $w = [Math]::Min($width, $area.Width); $h = [Math]::Min($height, $area.Height)
        $x = if ($prefer -eq 'Left') { $area.X } else { $area.X + $area.Width - $w }
        $y = $area.Y
        $pt = [Drawing.Point]::Empty
        if ([PorchlightSmoke.ScrollbarPixels]::GetCursorPos([ref]$pt) -and
            $pt.X -ge $x -and $pt.X -lt $x + $w -and $pt.Y -ge $y -and $pt.Y -lt $y + $h) {
            # Shift vertically if possible so the stationary cursor stays outside the scrollbar edge.
            $altY = if ($pt.Y - $area.Y -gt $area.Height / 2) { $area.Y } else { $area.Y + $area.Height - $h }
            if ($pt.Y -lt $altY -or $pt.Y -ge $altY + $h) { $y = $altY }
        }
        if (![PorchlightSmoke.ScrollbarPixels]::SetWindowPos($targetHwnd, [intptr](-1), $x, $y, $w, $h, 0x0040)) {
            throw 'Could not position fixture window topmost for scrollbar pixel check'
        }
    } finally {
        [void][PorchlightSmoke.ScrollbarPixels]::SetThreadDpiAwarenessContext($oldDpi)
    }
}

function RestoreWindowNotTopMost([IntPtr]$targetHwnd, $originalRect = $null) {
    EnsureScrollbarPixelHelpers
    if ($originalRect) {
        $oldDpi = [PorchlightSmoke.ScrollbarPixels]::SetThreadDpiAwarenessContext([intptr](-4))
        try {
            [void][PorchlightSmoke.ScrollbarPixels]::SetWindowPos(
                $targetHwnd, [intptr](-2),
                [int][Math]::Round($originalRect.X), [int][Math]::Round($originalRect.Y),
                [int][Math]::Round($originalRect.Width), [int][Math]::Round($originalRect.Height),
                0x0010)
            return
        } finally {
            [void][PorchlightSmoke.ScrollbarPixels]::SetThreadDpiAwarenessContext($oldDpi)
        }
    }
    [void][PorchlightSmoke.ScrollbarPixels]::SetWindowPos($targetHwnd, [intptr](-2), 0, 0, 0, 0, 0x13)
}
