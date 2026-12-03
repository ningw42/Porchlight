using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/SettingsWindow.ps1"

function CheckCategoryFocus($settings, $categoryId) {
    [void](WaitFor "$categoryId focused with no suggestion list open" {
        (FindId $categoryId $settings).Current.HasKeyboardFocus -and !(VisibleSuggestions $settings)
    })
}
function CheckNoGatewayControls($within) {
    foreach ($id in 'CoreLabel','RefreshMachinesButton','PipePath') {
        if (FindId $id $within) { throw "Obsolete gateway control: $id" }
    }
    if ($within.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::NameProperty, 'Gateway'))) { throw 'Obsolete Gateway section' }
    $buttons = $within.FindAll('Descendants', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Button))
    foreach ($button in $buttons) {
        if ($button.Current.Name -match '^(Refresh|Retry)\b') { throw "Obsolete action: $($button.Current.Name)" }
    }
}
function CheckPreviewPointer($settings, $text) {
    $pane = $text.DocumentRange.GetEnclosingElement()
    if ($pane.Current.ClassName -cne 'TermControl' -or !$pane.Current.IsEnabled) { throw 'Expected an enabled native preview for faithful scrollbar rendering' }
    if ($pane.Current.IsKeyboardFocusable -or $pane.Current.HasKeyboardFocus) { throw 'Expected a non-focusable read-only preview' }
    $sb = WaitForScrollbarGutter $pane $true 'preview pointer check' -requireScrollback
    if (!$CheckFocus) { return } # Like Tab, screen hit-testing requires the foreground fixture.
    Add-Type -Namespace PorchlightSmoke -Name PreviewPointer -MemberDefinition @'
[DllImport("user32")] public static extern IntPtr WindowFromPhysicalPoint(System.Drawing.Point point);
[DllImport("user32")] public static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
'@
    $window = $settings.Current.NativeWindowHandle
    $ancestor = [TreeWalker]::new([OrCondition]::new(
        [PropertyCondition]::new([AutomationElement]::ClassNameProperty, 'TermControl'),
        [PropertyCondition]::new([AutomationElement]::NativeWindowHandleProperty, $window)))
    foreach ($target in @(
        @{ Name = 'preview body'; Element = $pane },
        @{ Name = 'preview scrollbar'; Element = $sb }
    )) {
        [void](WaitFor "Settings owns the $($target.Name) point and hits outside the hit-test-transparent terminal" {
            $r = $target.Element.Current.BoundingRectangle
            if ($r.IsEmpty -or $r.Width -le 0 -or $r.Height -le 0) { return }
            $p = [Drawing.Point]::new($r.X + $r.Width / 2, $r.Y + $r.Height / 2)
            $under = [PorchlightSmoke.PreviewPointer]::WindowFromPhysicalPoint($p)
            if ([PorchlightSmoke.PreviewPointer]::GetAncestor($under, 2) -ne [IntPtr]$window) { return }
            $hit = [AutomationElement]::FromPoint([Windows.Point]::new($p.X, $p.Y))
            $hit -and $hit.Current.ProcessId -eq $viewer.Id -and $settings.Equals($ancestor.Normalize($hit))
        })
    }
    # Confirm read-only / non-interactive invariant: the preview cannot take keyboard focus and its specimen remains unmodified.
    if ($pane.Current.HasKeyboardFocus) { throw 'Preview unexpectedly acquired keyboard focus' }
    $specimen = ($previewLines -join '') -creplace '\s', ''
    $visible = (($text.GetVisibleRanges() | ForEach-Object { $_.GetText(-1) }) -join '') -creplace '\s', ''
    if ($visible -cne $specimen) { throw "Preview specimen unexpectedly changed: '$visible'" }
}
function CheckPreviewViewport($settings, $text, $launchHeight) {
    $window = [IntPtr]$settings.Current.NativeWindowHandle
    $scale = [PorchlightChrome]::GetDpiForWindow($window) / 96.0
    $original = $settings.Current.BoundingRectangle
    $frame = FindId TerminalPreviewSample $settings
    $pane = $text.DocumentRange.GetEnclosingElement()
    $pageContainer = SettingsPageScrollContainer $settings
    $page = $pageContainer.Page
    $scroll = $pageContainer.Scroll
    $size = (FindId TerminalFontSize $settings).GetCurrentPattern([RangeValuePattern]::Pattern)
    $specimen = ($previewLines -join '') -creplace '\s', ''
    # Return to a smaller effective size between 100 and 128: a stale 100-pt frame must not pass.
    foreach ($step in (920,14),(920,32),(920,14),(550,100),(550,14),(550,128),(920,14)) {
        $width, $pt = $step
        if ($scroll.Current.VerticallyScrollable) { $scroll.SetScrollPercent(-1, 0) }
        [PorchlightChrome]::Resize($window, $width * $scale, $original.Height)
        $size.SetValue($pt)
        $cell = WaitFor "visible specimen, real scrollback, and end cursor at $width DIPs / $pt pt" {
            $bounds = $frame.Current.BoundingRectangle
            if ($scroll.Current.VerticalScrollPercent -gt 0) { $scroll.SetScrollPercent(-1, 0); return }
            if ($size.Current.Value -ne $pt -or $bounds.IsEmpty -or
                [Math]::Abs($settings.Current.BoundingRectangle.Width / $scale - $width) -gt 16 -or
                ($bounds.Width / $scale -gt 550) -ne ($width -eq 920)) { return }
            $sb = TerminalScrollBar $pane
            $rv = $null
            if (!$sb -or $sb.Current.IsOffscreen -or !$sb.Current.IsEnabled -or $sb.Current.BoundingRectangle.Width -le 0 -or
                !$sb.TryGetCurrentPattern([RangeValuePattern]::Pattern, [ref]$rv) -or $rv.Current.Maximum -le 0) { return }
            # GetVisibleRanges excludes scrollback. Tiny grids can insert line breaks/padding between glyphs.
            $visible = ($text.GetVisibleRanges() | ForEach-Object { $_.GetText(-1) }) -join ''
            if (($visible -creplace '\s', '') -cne $specimen) { return }
            $doc = $text.DocumentRange
            $first = $doc.FindText('C', $false, $false).GetBoundingRectangles()
            if ($first.Count -ne 1 -or $first[0].Height -le 0) { return }
            $h = $first[0].Height # One ASCII cell even when words wrap across many rows.
            if (($pt -eq 14 -and $h -ne $launchHeight) -or ($pt -eq 32 -and $h -le $launchHeight) -or
                ($pt -eq 100 -and $h -le $mediumHeight) -or ($pt -eq 128 -and $h -ne $capHeight)) { return }
            $last = $doc.FindText('語', $false, $false)
            $last.ExpandToEnclosingUnit('Character') # Both cells of the final wide glyph.
            $caret = $text.GetSelection()[0] # TermControl returns a degenerate range at the native cursor.
            if (!$caret -or $caret.GetText(-1)) { return }
            # The sample reserves a blank cursor cell after the last wide character.
            if ($caret.CompareEndpoints('Start', $last, 'Start') -le 0) { return }
            $caret.ExpandToEnclosingUnit('Character')
            $end = $caret.GetBoundingRectangles()
            if ($end.Count -eq 1 -and $last.GetBoundingRectangles().Count) {
                [pscustomobject]@{ Height = $h; Span = $end[0].Bottom - $first[0].Top }
            }
        }
        if ($pt -eq 32) { $mediumHeight = $cell.Height }
        if ($pt -eq 100) { $capHeight = $cell.Height }
        # Native UIA caches a clipped origin. Use only its row span; anchor it to the XAML host at
        # page offset zero. A tall specimen is fine if ordinary outer scrolling can reveal its end.
        $start = $frame.Current.BoundingRectangle.Top
        [void](WaitFor "last preview row reachable on the Settings page at $width DIPs / $pt pt" {
            $view = $page.Current.BoundingRectangle
            $travel = $view.Height * (100 / $scroll.Current.VerticalViewSize - 1)
            $y = $start + $cell.Span - $cell.Height / 2 - $travel * $scroll.Current.VerticalScrollPercent / 100
            $shown = [Windows.Rect]::Intersect($view, $frame.Current.BoundingRectangle)
            if ($y -ge $shown.Top -and $y -lt $shown.Bottom) { return $true }
            if ($travel -gt 0) { $scroll.SetScrollPercent(-1, [Math]::Min(100, 100 * ($cell.Span - $cell.Height) / $travel)) }
        })
    }
    [PorchlightChrome]::Resize($window, $original.Width, $original.Height)
}
function CheckPreviewScrollbarParity($settings, $text) {
    $settingsHwnd = [IntPtr]$settings.Current.NativeWindowHandle
    $original = SaveWindowRect $settingsHwnd
    $pane = $text.DocumentRange.GetEnclosingElement()
    $scroll = (SettingsPageScrollContainer $settings).Scroll
    if ($scroll.Current.VerticallyScrollable) { $scroll.SetScrollPercent(-1, 0) }
    $visibleExpanded = !(WindowsAutoHideScrollBars)
    PositionWindowAvoidCursor $settingsHwnd ([int]$original.Width) ([int]$original.Height) Right
    try {
        [void](WaitForScrollbarGutter $pane $true 'preview (Visible)' -requireScrollback)
        [void](WaitForScrollbarExpandedState $pane $visibleExpanded 'preview (initial Visible)')

        SelectScrollbarVisibility $settings Always
        [void](WaitForScrollbarGutter $pane $true 'preview (Always)' -requireScrollback)
        [void](WaitForScrollbarExpandedState $pane $true 'preview (Always)')

        SelectScrollbarVisibility $settings Visible
        [void](WaitForScrollbarGutter $pane $true 'preview (Visible again)' -requireScrollback)
        [void](WaitForScrollbarExpandedState $pane $visibleExpanded 'preview (Visible again)')

        SelectScrollbarVisibility $settings Hidden
        [void](WaitForScrollbarGutter $pane $false 'preview (Hidden)')

        SelectScrollbarVisibility $settings Always
        [void](WaitForScrollbarGutter $pane $true 'preview (Hidden -> Always)' -requireScrollback)
        [void](WaitForScrollbarExpandedState $pane $true 'preview (Hidden -> Always)')

        SelectScrollbarVisibility $settings Visible
        [void](WaitForScrollbarGutter $pane $true 'preview (restored Visible)' -requireScrollback)
        [void](WaitForScrollbarExpandedState $pane $visibleExpanded 'preview (restored Visible)')
    } finally {
        RestoreWindowNotTopMost $settingsHwnd $original
    }
}
function CheckSettingsLayout($settings) {
    $settingsHwnd = [IntPtr]$settings.Current.NativeWindowHandle
    $original = $settings.Current.BoundingRectangle
    $scale = [PorchlightChrome]::GetDpiForWindow($settingsHwnd) / 96.0
    $expander = [PropertyCondition]::new([AutomationElement]::ClassNameProperty, 'Microsoft.UI.Xaml.Controls.Expander')
    $fonts = [PropertyCondition]::new([AutomationElement]::NameProperty, 'Terminal fonts')
    # Exercise a narrow window and the old capped layout. UIA Resize can drop the WinUI input-site subtree.
    $narrow = 550
    $paneWidths = foreach ($width in $narrow,1150) {
        [PorchlightChrome]::Resize($settingsHwnd, $width * $scale, $original.Height)
        WaitFor "expanded Terminal navigation and font page at $width DIPs" {
            $window = $settings.Current.BoundingRectangle
            if ([Math]::Abs($window.Width / $scale - $width) -gt 16) { return }
            $nav = FindId Categories $settings
            if (!$nav -or $nav.Current.Name -cne 'Settings categories') { return }
            $category = FindId TerminalCategory $nav
            if (!$category -or $category.Current.IsOffscreen -or $category.Current.Name -cnotlike '*Terminal*' -or
                !$category.GetCurrentPattern([SelectionItemPattern]::Pattern).Current.IsSelected) { return }
            $row = $category.Current.BoundingRectangle
            if ($row.IsEmpty -or $row.Width -lt 120 * $scale -or $row.Left -lt $window.Left -or $row.Left -gt $window.Left + 40 * $scale) { return }
            foreach ($id in 'TerminalPageHeading','TerminalPreviewSample','TypographyHeading','FontSettingsCard','TerminalFontPicker','ResetFontsButton') {
                $control = FindId $id $settings
                $r = $control.Current.BoundingRectangle
                if (!$control -or $control.Current.IsOffscreen -or $r.IsEmpty -or $r.Left -lt $row.Right -or $r.Right -gt $window.Right) { return }
                if ($id -eq 'TerminalPageHeading' -and ($control.Current.ControlType -ne [ControlType]::Text -or $control.Current.Name -cne 'Terminal' -or
                    $control.GetCurrentPropertyValue([AutomationElement]::HeadingLevelProperty) -ne 'Level1')) { return }
                # Wait for the wide page to lay out, not just for the outer HWND to change size.
                if ($width -gt $narrow -and $id -eq 'ResetFontsButton' -and $r.Right -le $window.Left + $narrow * $scale) { return }
            }
            $sample = (FindId TerminalPreviewSample $settings).Current.BoundingRectangle
            $heading = FindId TypographyHeading $settings
            if ($heading.Current.Name -cne 'Typography' -or $heading.GetCurrentPropertyValue([AutomationElement]::HeadingLevelProperty) -ne 'Level2') { return }
            if ($sample.Top -lt (FindId TerminalPageHeading $settings).Current.BoundingRectangle.Bottom -or
                $sample.Bottom -gt $heading.Current.BoundingRectangle.Top -or
                $heading.Current.BoundingRectangle.Bottom -gt (FindId FontSettingsCard $settings).Current.BoundingRectangle.Top) { return }
            $togglePane = FindId TogglePaneButton $nav
            if ($togglePane -and !$togglePane.Current.IsOffscreen) { throw 'Settings navigation can be collapsed' }
            $row.Width
        }
        CheckNoGatewayControls $settings
        if ($settings.FindFirst('Descendants', [OrCondition]::new($expander, $fonts))) { throw 'Terminal fonts are behind an expander' }
    }
    if ([Math]::Abs($paneWidths[0] - $paneWidths[1]) -gt 2 * $scale) { throw 'Settings navigation width changed on resize' }
    [PorchlightChrome]::Resize($settingsHwnd, $original.Width, $original.Height)

    # Verify the Scrolling section below Cursor with accessible Level 2 heading and Visible/Hidden/Always choices.
    $scroll = (SettingsPageScrollContainer $settings).Scroll
    if ($scroll.Current.VerticallyScrollable) { $scroll.SetScrollPercent(-1, 100) }
    [void](WaitFor 'Scrolling section below Cursor with Scrollbar visibility segmented control' {
        $scrolling = FindId ScrollingHeading $settings
        $picker = FindId ScrollbarVisibilityPicker $settings
        $cursorPicker = FindId CursorShapePicker $settings
        if (!$scrolling -or !$picker -or !$cursorPicker -or $scrolling.Current.IsOffscreen -or $picker.Current.IsOffscreen) { return }
        if ($scrolling.Current.Name -cne 'Scrolling' -or $scrolling.GetCurrentPropertyValue([AutomationElement]::HeadingLevelProperty) -ne 'Level2') { return }
        if ($picker.Current.Name -cne 'Scrollbar visibility') { return }
        $items = @(SegmentedItems $picker)
        if (($items.Current.Name -join ',') -cne 'Visible,Hidden,Always') { return }
        if ((SelectedScrollbarVisibility $settings) -cne 'Visible') { return }
        $cursorPicker.Current.BoundingRectangle.Bottom -lt $scrolling.Current.BoundingRectangle.Top -and
            $scrolling.Current.BoundingRectangle.Bottom -lt $picker.Current.BoundingRectangle.Top
    })
    if ($scroll.Current.VerticallyScrollable) { $scroll.SetScrollPercent(-1, 0) }
}

Invoke-SmokeFixture -BeforeConnect {
    CheckNoGatewayControls $root
    $settings = OpenSettings # The fake peer has not even read the gateway hello.
    if ($CheckFocus) { CheckCategoryFocus $settings AppearanceCategory }
    if ((FindId AppearanceCategory $settings).Current.BoundingRectangle.Top -ge (FindId TerminalCategory $settings).Current.BoundingRectangle.Top) {
        throw 'Expected Appearance above Terminal'
    }
    CloseSettings $settings
} -Test {
    CheckNoGatewayControls $root
    SelectSpace core-local Personal $personal t75
    $live = WaitForTerminalText PaneHost $root 'Fixture t75'
    $liveHeight = WaitFor 'initial live terminal cell height' { TerminalRowHeight $live 'Fixture' }
    $settings = OpenSettings
    SelectSettingsPage $settings Terminal
    $text = WaitForTerminalText TerminalPreviewSample $settings $previewLines
    CheckPreviewPointer $settings $text
    if ($CheckFocus) {
        CheckCategoryFocus $settings TerminalCategory
        # The preview sits between navigation and the first editor. Tab must skip it.
        SendSettingsKey $settings 0x09 0x0f
        [void](WaitFor 'Tab skips the preview and enters the font picker' {
            $picker = FindId TerminalFontPicker $settings
            $picker.Current.HasKeyboardFocus -or $picker.FindFirst('Descendants',
                [PropertyCondition]::new([AutomationElement]::HasKeyboardFocusProperty, $true))
        })
    }
    CheckScope core-local Personal $personal t75
    CheckSettingsLayout $settings
    CheckPreviewViewport $settings $text $liveHeight
    CheckPreviewScrollbarParity $settings $text
    if ($CheckFocus) {
        [void](WaitFor 'main window active with Settings open' {
            [PorchlightChrome]::GetForegroundWindow() -eq $hwnd -or [PorchlightChrome]::SetForegroundWindow($hwnd)
        })
    }
    $again = OpenSettings
    if ($again.Current.NativeWindowHandle -ne $settings.Current.NativeWindowHandle) { throw 'Settings opened a different window' }
    CloseSettings $settings
}
