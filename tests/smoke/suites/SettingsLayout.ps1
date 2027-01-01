using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/SettingsWindow.ps1"

function SegmentedRowIs($picker, [string[]]$expected) {
    if (!$picker -or $picker.Current.IsOffscreen) { return $false }
    $items = @(SegmentedItems $picker)
    if ($items.Count -ne $expected.Count -or ($items.Current.Name -join ',') -cne ($expected -join ',')) { return $false }
    $previous = $null
    foreach ($item in $items) {
        $rect = $item.Current.BoundingRectangle
        if ($item.Current.IsOffscreen -or $rect.IsEmpty -or $rect.Width -le 0 -or $rect.Height -le 0) { return $false }
        if ($previous -and ($rect.Left -lt $previous.Right - 1 -or [Math]::Abs($rect.Top - $previous.Top) -gt 1)) { return $false }
        $previous = $rect
    }
    return $true
}

function CheckCategoryFocus($settings, $categoryId) {
    [void](WaitFor "$categoryId focused with no suggestion list open" {
        (FindId $categoryId $settings).Current.HasKeyboardFocus -and !(VisibleSuggestions $settings)
    })
}
function CheckTabWrap($settings, $lastId, $categoryId) {
    $last = FindId $lastId $settings
    $last.SetFocus()
    [void](WaitFor "$lastId focused" { $last.Current.HasKeyboardFocus })
    SendFixtureKey $settings Tab
    CheckCategoryFocus $settings $categoryId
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
    # UIA SetFocus must reject the non-focusable preview (note: upstream TermControl's UiaTextRangeBase hardcodes IsReadOnlyAttribute=false).
    $focusRejected = $false
    try { $pane.SetFocus() } catch { $focusRejected = $true }
    if (!$focusRejected -or $pane.Current.HasKeyboardFocus) { throw 'Preview accepted focus via UIA SetFocus' }
    $sb = WaitForScrollbarGutter $pane $true 'preview pointer check' -requireScrollback
    if (!$CheckFocus) { return } # Like Tab, screen hit-testing and input-site messages require the foreground fixture.
    EnsureScreenPixelHelpers
    $window = [IntPtr]$settings.Current.NativeWindowHandle
    $ancestor = [TreeWalker]::new([OrCondition]::new(
        [PropertyCondition]::new([AutomationElement]::ClassNameProperty, 'TermControl'),
        [PropertyCondition]::new([AutomationElement]::NativeWindowHandleProperty, $settings.Current.NativeWindowHandle)))
    foreach ($target in @(
        @{ Name = 'preview body'; Element = $pane },
        @{ Name = 'preview scrollbar'; Element = $sb }
    )) {
        [void](WaitFor "Settings owns the $($target.Name) point and hits outside the hit-test-transparent terminal" {
            $r = $target.Element.Current.BoundingRectangle
            if ($r.IsEmpty -or $r.Width -le 0 -or $r.Height -le 0) { return }
            $p = [Drawing.Point]::new($r.X + $r.Width / 2, $r.Y + $r.Height / 2)
            $under = [PorchlightSmoke.ScreenPixels]::WindowFromPhysicalPoint($p)
            if ([PorchlightSmoke.ScreenPixels]::GetAncestor($under, 2) -ne $window) { return }
            $hit = [AutomationElement]::FromPoint([Windows.Point]::new($p.X, $p.Y))
            $hit -and $hit.Current.ProcessId -eq $viewer.Id -and $settings.Equals($ancestor.Normalize($hit))
        })
    }
    # Attempt a non-destructive click+type edit strictly against this fixture's InputSiteWindowClass HWND.
    $site = $settings.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::ClassNameProperty, 'InputSiteWindowClass'))
    $siteHwnd = [IntPtr]$site.Current.NativeWindowHandle
    if ($siteHwnd -eq [IntPtr]::Zero -or $site.Current.ProcessId -ne $viewer.Id -or [PorchlightChrome]::GetForegroundWindow() -ne $window) {
        throw 'No active fixture Settings input site for preview edit probe'
    }
    $r = $pane.Current.BoundingRectangle
    $clientPt = New-Object PorchlightSmoke.ScreenPixels+NativePoint
    $clientPt.X = [int]($r.X + $r.Width / 2); $clientPt.Y = [int]($r.Y + $r.Height / 2)
    if (![PorchlightSmoke.ScreenPixels]::ScreenToClient($siteHwnd, [ref]$clientPt)) { throw 'ScreenToClient failed for preview click probe' }
    $lparam = [IntPtr](($clientPt.X -band 0xffff) -bor ($clientPt.Y -shl 16))
    if (![PorchlightChrome]::PostMessage($siteHwnd, 0x0201, [IntPtr]1, $lparam) -or
        ![PorchlightChrome]::PostMessage($siteHwnd, 0x0202, [IntPtr]0, $lparam) -or
        ![PorchlightChrome]::PostMessage($siteHwnd, 0x0102, [IntPtr]0x58, [IntPtr]1)) {
        throw 'Could not post click+type edit attempt to fixture Settings input site'
    }
    Start-Sleep -Milliseconds 150
    if ($pane.Current.HasKeyboardFocus) { throw 'Preview acquired keyboard focus after click+type attempt' }
    $specimen = ($previewLines -join '') -creplace '\s', ''
    $visible = (($text.GetVisibleRanges() | ForEach-Object { $_.GetText(-1) }) -join '') -creplace '\s', ''
    if ($visible -cne $specimen) { throw "Preview specimen changed after click+type attempt: '$visible'" }
    # Restore focus on TerminalCategory for the subsequent Tab-skip check.
    (FindId TerminalCategory $settings).SetFocus()
}
function SetSettingsWidth($handle, $original, $widthDips) {
    $work = $original.WorkArea
    $width = FitDipsToWorkArea $widthDips $original.WindowDpi $work.Width
    $x = $work.Left + [int](($work.Width - $width) / 2)
    SetRestoredWindowBounds $handle (NewScreenRect $x $original.Window.Top $width $original.Window.Height)
}

function CheckPreviewViewport($settings, $text, $launchHeight) {
    $window = [IntPtr]$settings.Current.NativeWindowHandle
    $scale = [PorchlightChrome]::GetDpiForWindow($window) / 96.0
    $original = GetWindowFrameGeometry $window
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
        $target = SetSettingsWidth $window $original $width
        $size.SetValue($pt)
        $cell = WaitFor "visible specimen, real scrollback, and end cursor at $width DIPs / $pt pt" {
            $bounds = $frame.Current.BoundingRectangle
            if ($scroll.Current.VerticalScrollPercent -gt 0) { $scroll.SetScrollPercent(-1, 0); return }
            if ($size.Current.Value -ne $pt -or $bounds.IsEmpty -or
                [Math]::Abs($settings.Current.BoundingRectangle.Width - $target.Window.Width) -gt 1) { return }
            # The preview fills the page beside the 200-DIP navigation pane, divider and two 24-DIP insets.
            if ([Math]::Abs($target.Client.Width - $bounds.Width - 249 * $scale) -gt 2) { return }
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
                [pscustomobject]@{ FrameTop = $bounds.Top; Height = $h; Span = $end[0].Bottom - $first[0].Top }
            }
        }
        if ($pt -eq 32) { $mediumHeight = $cell.Height }
        if ($pt -eq 100) { $capHeight = $cell.Height }
        # Native UIA caches a clipped origin. Use only its row span; anchor it to the XAML host at
        # page offset zero. A tall specimen is fine if ordinary outer scrolling can reveal its end.
        [void](WaitFor "last preview row reachable on the Settings page at $width DIPs / $pt pt" {
            $view = $page.Current.BoundingRectangle
            $travel = $view.Height * (100 / $scroll.Current.VerticalViewSize - 1)
            $y = $cell.FrameTop + $cell.Span - $cell.Height / 2 - $travel * $scroll.Current.VerticalScrollPercent / 100
            $shown = [Windows.Rect]::Intersect($view, $frame.Current.BoundingRectangle)
            if ($y -ge $shown.Top -and $y -lt $shown.Bottom) { return $true }
            if ($travel -gt 0) { $scroll.SetScrollPercent(-1, [Math]::Min(100, 100 * ($cell.Span - $cell.Height) / $travel)) }
        })
    }
    [void](SetRestoredWindowBounds $window $original.Window)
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
        # Verify native Windows Visible behavior AND an independent visible thumb in the body strip.
        $visibleSample = WaitForScrollbarVisual $pane $settingsHwnd $visibleExpanded 'preview (initial Visible)' -requireThumb
        $sbRect = $visibleSample.Rect

        SelectScrollbarVisibility $settings Hidden
        [void](WaitForScrollbarGutter $pane $false 'preview (Hidden)')
        # Confirm the exact same detector observes zero thumb pixels at the same scanlines when hidden.
        [void](WaitFor 'hidden preview strip shows zero thumb pixels' {
            $hiddenSample = MeasureScrollbarRect $settingsHwnd $sbRect.X $sbRect.Y $sbRect.Width $sbRect.Height
            $hiddenSample.Owned -and $hiddenSample.ThumbPixels -eq 0
        })

        # Hidden -> Always uses native TermControl::_ApplyUISettings (None -> MouseIndicator); verify expanded track + wider thumb.
        SelectScrollbarVisibility $settings Always
        $alwaysSample = WaitForScrollbarVisual $pane $settingsHwnd $true 'preview (Hidden -> Always)' -requireThumb
        if (!$visibleExpanded -and $alwaysSample.ThumbPixels -le $visibleSample.ThumbPixels) {
            throw "Expected wider expanded thumb in Always ($($alwaysSample.ThumbPixels) px) than thin Visible ($($visibleSample.ThumbPixels) px)"
        }

        # Remounting the preview in Always and back in Visible verifies native initial realization for both modes.
        SelectSettingsPage $settings Appearance
        SelectSettingsPage $settings Terminal
        $remountAlways = (WaitForTerminalText TerminalPreviewSample $settings $previewLines).DocumentRange.GetEnclosingElement()
        [void](WaitForScrollbarVisual $remountAlways $settingsHwnd $true 'preview (remounted Always)' -requireThumb)

        SelectScrollbarVisibility $settings Visible
        SelectSettingsPage $settings Appearance
        SelectSettingsPage $settings Terminal
        $remountVisible = (WaitForTerminalText TerminalPreviewSample $settings $previewLines).DocumentRange.GetEnclosingElement()
        [void](WaitForScrollbarVisual $remountVisible $settingsHwnd $visibleExpanded 'preview (remounted Visible)' -requireThumb)
    } finally {
        RestoreWindowNotTopMost $settingsHwnd $original
    }
}
function CheckSettingsLayout($settings) {
    $settingsHwnd = [IntPtr]$settings.Current.NativeWindowHandle
    $original = GetWindowFrameGeometry $settingsHwnd
    $scale = $original.WindowDpi / 96.0
    $expander = [PropertyCondition]::new([AutomationElement]::ClassNameProperty, 'Microsoft.UI.Xaml.Controls.Expander')
    $fonts = [PropertyCondition]::new([AutomationElement]::NameProperty, 'Terminal fonts')
    # Exercise a narrow window and the old capped layout. UIA Resize can drop the WinUI input-site subtree.
    $narrow = 550
    $paneWidths = foreach ($width in $narrow,1150) {
        $target = SetSettingsWidth $settingsHwnd $original $width
        WaitFor "expanded Terminal navigation and font page at $width DIPs" {
            $window = $settings.Current.BoundingRectangle
            if ([Math]::Abs($window.Width - $target.Window.Width) -gt 1) { return }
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
    [void](SetRestoredWindowBounds $settingsHwnd $original.Window)

    # Verify Intense text style sits under Typography directly after OpenType features and before Cursor.
    $scroll = (SettingsPageScrollContainer $settings).Scroll
    [void](WaitFor 'Intense text style card between OpenType features and Cursor with None/Bold/Bright/Both' {
        $featuresCard = FindId FeaturesCard $settings
        $intensePicker = FindId IntenseTextStylePicker $settings
        $cursorHeading = $settings.FindFirst('Descendants', [AndCondition]::new(
            [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Text),
            [PropertyCondition]::new([AutomationElement]::NameProperty, 'Cursor')))
        if (!$featuresCard -or !$intensePicker -or !$cursorHeading) { return }
        if ($intensePicker.Current.IsOffscreen -or $cursorHeading.Current.IsOffscreen) {
            if ($scroll.Current.VerticallyScrollable -and $scroll.Current.VerticalScrollPercent -lt 60) {
                $scroll.SetScrollPercent(-1, 60)
            }
            return
        }
        if ($intensePicker.Current.Name -cne 'Intense text style') { return }
        if (!(SegmentedRowIs $intensePicker 'None','Bold','Bright','Both')) { return }
        if ((SelectedIntenseTextStyle $settings) -cne 'Bright') { return }
        $featuresCard.Current.BoundingRectangle.Bottom -lt $intensePicker.Current.BoundingRectangle.Top -and
            $intensePicker.Current.BoundingRectangle.Bottom -lt $cursorHeading.Current.BoundingRectangle.Top
    })

    [void](WaitFor 'horizontal cursor shapes above the Scrolling section' {
        $cursorPicker = FindId CursorShapePicker $settings
        $scrolling = FindId ScrollingHeading $settings
        if (!$cursorPicker -or !$scrolling) { return }
        if ($cursorPicker.Current.IsOffscreen -or $scrolling.Current.IsOffscreen) {
            if ($scroll.Current.VerticallyScrollable -and $scroll.Current.VerticalScrollPercent -lt 100) {
                $scroll.Scroll('NoAmount', 'SmallIncrement')
            }
            return
        }
        (SegmentedRowIs $cursorPicker 'Vintage','Bar','Underscore','FilledBox','EmptyBox') -and
            $cursorPicker.Current.BoundingRectangle.Bottom -lt $scrolling.Current.BoundingRectangle.Top
    })

    # Verify the Scrolling section's accessible Level 2 heading and Visible/Hidden/Always choices.
    [void](WaitFor 'Scrolling section below Cursor with Scrollbar visibility segmented control' {
        if ($scroll.Current.VerticallyScrollable -and $scroll.Current.VerticalScrollPercent -lt 100) {
            $scroll.SetScrollPercent(-1, 100); return
        }
        $scrolling = FindId ScrollingHeading $settings
        $picker = FindId ScrollbarVisibilityPicker $settings
        if (!$scrolling -or !$picker -or $scrolling.Current.IsOffscreen) { return }
        if ($scrolling.Current.Name -cne 'Scrolling' -or $scrolling.GetCurrentPropertyValue([AutomationElement]::HeadingLevelProperty) -ne 'Level2') { return }
        if ($picker.Current.Name -cne 'Scrollbar visibility') { return }
        if (!(SegmentedRowIs $picker 'Visible','Hidden','Always')) { return }
        if ((SelectedScrollbarVisibility $settings) -cne 'Visible') { return }
        $scrolling.Current.BoundingRectangle.Bottom -lt $picker.Current.BoundingRectangle.Top
    })
    $selection = FindId SelectionHeading $settings
    $copy = FindId CopyOnSelectionSwitch $settings
    if ($selection.Current.Name -cne 'Selection' -or $selection.GetCurrentPropertyValue([AutomationElement]::HeadingLevelProperty) -ne 'Level2' -or
        $copy.Current.Name -cne 'Copy on selection' -or $copy.Current.IsOffscreen -or
        (FindId ScrollbarVisibilityPicker $settings).Current.BoundingRectangle.Bottom -ge $selection.Current.BoundingRectangle.Top -or
        $selection.Current.BoundingRectangle.Bottom -ge $copy.Current.BoundingRectangle.Top) { throw 'Expected accessible Selection section below Scrolling' }
    $switch = $copy.GetCurrentPattern([TogglePattern]::Pattern)
    if ($switch.Current.ToggleState -ne 'Off') { throw 'Copy on selection should default to Off' }

    $clipboard = FindId ClipboardHeading $settings
    $allow = FindId AllowOsc52ClipboardWriteSwitch $settings
    $label = 'Allow terminal programs to write to the clipboard'
    $tree = [TreeWalker]::ControlViewWalker
    $card = $tree.GetParent($allow)
    if ($clipboard.Current.Name -cne 'Clipboard' -or $clipboard.Current.ControlType -ne [ControlType]::Text -or
        $clipboard.GetCurrentPropertyValue([AutomationElement]::HeadingLevelProperty) -ne 'Level2' -or
        !$clipboard.Equals($tree.GetNextSibling($tree.GetParent($copy))) -or !$card.Equals($tree.GetNextSibling($clipboard)) -or
        $card.Current.ClassName -cne 'SettingsCard' -or $tree.GetNextSibling($card).Current.ClassName -ceq 'SettingsCard') {
        throw 'Expected a Clipboard heading and one SettingsCard immediately after the Selection card'
    }
    $header = $tree.GetFirstChild($card)
    if ($header.Current.ControlType -ne [ControlType]::Text -or $header.Current.Name -cne $label -or
        !$allow.Equals($tree.GetNextSibling($header)) -or $tree.GetNextSibling($allow) -or
        $allow.Current.Name -cne $label -or $allow.Current.HelpText -or !$allow.Current.IsEnabled -or
        $allow.GetCurrentPattern([TogglePattern]::Pattern).Current.ToggleState -ne 'Off') {
        throw 'Expected only the clipboard permission label and its named, default-off toggle'
    }
    $title = $header.Current.BoundingRectangle
    $control = $allow.Current.BoundingRectangle
    if ($clipboard.Current.IsOffscreen -or $header.Current.IsOffscreen -or $allow.Current.IsOffscreen -or
        $title.IsEmpty -or $control.IsEmpty -or $copy.Current.BoundingRectangle.Bottom -ge $clipboard.Current.BoundingRectangle.Top -or
        $clipboard.Current.BoundingRectangle.Bottom -ge $card.Current.BoundingRectangle.Top -or
        $title.Right -gt $control.Left -or $title.Top -ge $control.Bottom -or $title.Bottom -le $control.Top) {
        throw 'Expected the clipboard card label and switch side by side below the heading'
    }
    if ($CheckFocus) { CheckTabWrap $settings AllowOsc52ClipboardWriteSwitch TerminalCategory }
    if ($scroll.Current.VerticallyScrollable) { $scroll.SetScrollPercent(-1, 0) }
}

function CheckBehaviorSwitchesLeavePreviewAlone($settings, $text) {
    $copy = SettingsToggle $settings CopyOnSelectionSwitch
    $allow = SettingsToggle $settings AllowOsc52ClipboardWriteSwitch
    foreach ($step in @(@($copy,'On','Off'), @($allow,'On','On'), @($copy,'Off','On'), @($allow,'Off','Off'))) {
        $edited, $expectedCopy, $expectedAllow = $step
        # UIA can mark a range without a pointer or clipboard. A specimen replay erases that selection.
        $text.DocumentRange.FindText('diff', $false, $false).Select()
        $mark = $text.GetSelection()[0].GetText(-1)
        if ($mark.TrimEnd() -cne 'diff') { throw 'Could not mark the native preview specimen' }
        $edited.Toggle()
        [void](WaitFor "Copy on selection $expectedCopy with clipboard permission $expectedAllow" {
            $copy.Current.ToggleState -eq $expectedCopy -and $allow.Current.ToggleState -eq $expectedAllow
        })
        if (!$settings.GetCurrentPattern([WindowPattern]::Pattern).WaitForInputIdle(3000)) { throw 'Settings did not go idle after toggle' }
        if ($text.GetSelection()[0].GetText(-1) -cne $mark) { throw 'A behavioral toggle replayed the preview specimen' }
        if ($expectedCopy -eq 'On' -and $expectedAllow -eq 'On') { CheckPreviewPointer $settings $text }
    }
    $blink = (FindId CursorBlinkSwitch $settings).GetCurrentPattern([TogglePattern]::Pattern)
    $blink.Toggle()
    [void](WaitFor 'a visual edit clears the specimen mark' { !$text.GetSelection()[0].GetText(-1) })
    $blink.Toggle()
}

function Test-SettingsAppearanceTitleBar($settings, [Nullable[int]]$TopEdgeY = $null) {
    $chrome = HitTestedSettingsTitleBar $settings $TopEdgeY
    if (!$chrome) { return }
    $nav = (FindId Categories $settings).Current.BoundingRectangle
    $heading = (FindId AppearancePageHeading $settings).Current.BoundingRectangle
    if (!$nav -or $nav.IsEmpty -or !$heading -or $heading.IsEmpty -or
        $nav.Top -lt $chrome.Bounds.Bottom -or $heading.Top -lt $chrome.Bounds.Bottom) { return }
    foreach ($r in $chrome.Buttons.Values) { if ($r.Bottom -gt $nav.Top) { return } }
    $chrome
}

function CheckAppearanceTitleBar($settings) {
    [void](WaitFor 'extended Settings title bar with a native drag region above navigation and Appearance' {
        [bool](Test-SettingsAppearanceTitleBar $settings)
    })
}

function InvokeSettingsCaptionButton($settings, [string]$id) {
    (WaitFor "Settings $id caption button" { FindId $id $settings }).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
}

function InspectSettingsMaximizedChrome($settings, $monitor) {
    $topY = $monitor.WorkArea.Top
    $chrome = Test-SettingsAppearanceTitleBar $settings $topY
    if (!$chrome) { return }
    $scale = $monitor.Dpi / 96.0
    $minLeft = [int][Math]::Floor($chrome.Buttons['Minimize'].Left)
    $rightSpanEnd = $minLeft - [int][Math]::Ceiling(16 * $scale)
    $spans = @(
        [pscustomobject]@{
            Name = 'CenterDrag'
            Left = $chrome.Drag.Left
            Right = $chrome.Drag.Right
        },
        [pscustomobject]@{
            Name = 'RightDrag'
            Left = $rightSpanEnd - [int][Math]::Ceiling(48 * $scale)
            Right = $rightSpanEnd
        }
    )
    $ok = [Math]::Abs($chrome.Bounds.Top - $topY) -le 1 -and
        [Math]::Abs($chrome.Bounds.Height - 32 * $scale) -le 1.5
    [pscustomobject]@{
        Ok = $ok
        Spans = $spans
        DragTopX = $chrome.Center.X
        Detail = "titleTop=$($chrome.Bounds.Top) titleH=$($chrome.Bounds.Height) titleBottom=$($chrome.Bounds.Bottom)"
    }
}

function CheckSettingsMixedDpiMaximize($settings) {
    $settingsHwnd = [IntPtr]$settings.Current.NativeWindowHandle
    $windowPattern = $settings.GetCurrentPattern([WindowPattern]::Pattern)
    $contrastingMode = if ((ExpectedSystemTheme) -eq 'Light') { 'Dark' } else { 'Light' }
    $switchedMode = !(WindowsHighContrastEnabled)
    if ($switchedMode) { SelectColorMode $settings $contrastingMode }
    try {
        Invoke-MixedDpiMaximizeRoundTrip `
            -targetHwnd $settingsHwnd `
            -windowElement $settings `
            -windowName 'Settings' `
            -expectedPolarity $contrastingMode `
            -CheckRestoredChrome { [bool](Test-SettingsAppearanceTitleBar $settings) } `
            -PrepareRestored $null `
            -GetRestoredDragPoint { (HitTestedSettingsTitleBar $settings).Center } `
            -InvokeMaximizeButton { InvokeSettingsCaptionButton $settings Maximize } `
            -InvokeRestoreButton { InvokeSettingsCaptionButton $settings Restore } `
            -InspectMaximizedChrome { param($monitor) InspectSettingsMaximizedChrome $settings $monitor }

        # Verify Settings' system Minimize button as well, then return to Normal.
        InvokeSettingsCaptionButton $settings Minimize
        [void](WaitFor 'Settings minimized via system button' { $windowPattern.Current.WindowVisualState -eq 'Minimized' })
        $windowPattern.SetWindowVisualState('Normal')
        [void](WaitFor 'Settings restored after system Minimize' { $windowPattern.Current.WindowVisualState -eq 'Normal' })
        CheckAppearanceTitleBar $settings
    } finally {
        if ($switchedMode) { SelectColorMode $settings System }
    }
}

function CheckNotificationsLayout($settings) {
    $handle = [IntPtr]$settings.Current.NativeWindowHandle
    $original = GetWindowFrameGeometry $handle
    $heading = FindId NotificationsPageHeading $settings
    if ($heading.Current.Name -cne 'Notifications' -or $heading.GetCurrentPropertyValue([AutomationElement]::HeadingLevelProperty) -ne 'Level1') {
        throw 'Missing Notifications page heading'
    }
    $scale = $original.WindowDpi / 96.0
    $masterLabelCondition = [AndCondition]::new(
        [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Text),
        [PropertyCondition]::new([AutomationElement]::NameProperty, 'Agent notifications'))
    foreach ($width in 550,1150) {
        $target = SetSettingsWidth $handle $original $width
        # The page beside the navigation pane and divider caps at 840 DIPs, with 24-DIP insets.
        $expectedWidth = [Math]::Min($target.Client.Width - 201 * $scale, 840 * $scale) - 48 * $scale
        $previous = @{ Bounds = $null }
        [void](WaitForWithDetail "notification switches and joined sound pickers at $width DIPs" {
            param($capture)
            $window = $settings.Current.BoundingRectangle
            if ([Math]::Abs($window.Width - $target.Window.Width) -gt 1) { return }
            $left = (FindId NotificationsCategory $settings).Current.BoundingRectangle.Right
            $expander = FindId AgentNotificationsExpander $settings
            $expanderBounds = $expander.Current.BoundingRectangle
            $capture.Last = "expander=$expanderBounds expected width=$expectedWidth"
            if (!$expander -or [Math]::Abs($expanderBounds.Width - $expectedWidth) -gt 2) { return }
            $master = FindId AgentNotificationsSwitch $expander
            if (!$master -or $master.Current.Name -cne 'Agent notifications') { return }
            $masterBounds = $master.Current.BoundingRectangle
            $labelBounds = $expander.FindFirst('Descendants', $masterLabelCondition).Current.BoundingRectangle
            $headerBounds = [TreeWalker]::ControlViewWalker.GetParent($master).Current.BoundingRectangle
            $capture.Last = "header=$headerBounds label=$labelBounds master=$masterBounds"
            if (!$labelBounds -or $labelBounds.IsEmpty -or !$headerBounds -or $headerBounds.IsEmpty -or
                $master.Current.IsOffscreen -or $masterBounds.Width -lt 40 * $scale) { return }
            # The Toolkit's 476-DIP SettingsCardWrapThreshold applies to the header card, excluding the chevron.
            $inline = $masterBounds.Left -ge $labelBounds.Right
            if (!$inline -and $headerBounds.Width -ge 476 * $scale) { return }
            $bounds = @($headerBounds, $labelBounds, $masterBounds)
            $bottom = $masterBounds.Bottom
            foreach ($kind in 'NeedsInput','Done') {
                $p, $c, $t = foreach ($suffix in 'Preview','Sound','Switch') {
                    $control = (FindId "$kind$suffix" $expander).Current
                    $r = $control.BoundingRectangle
                    if (!$control.IsEnabled -or !$control.Name -or $control.IsOffscreen -or $r.IsEmpty -or
                        $r.Left -lt $left -or $r.Right -gt $window.Right -or $r.Top -lt $bottom) { return }
                    $r
                }
                $bounds += $p, $c, $t
                $capture.Last += "; ${kind}=$t preview=$p picker=$c"
                # ComboBox includes a four-DIP focus margin in its automation bounds.
                if ([Math]::Abs($p.Right - $c.Left) -gt 5 * $scale -or $c.Right -ge $t.Left -or
                    $p.Bottom -le $t.Top -or $c.Top -ge $t.Bottom) { return }
                if ([Math]::Abs($t.Width - $masterBounds.Width) -gt 1 -or
                    ($inline -and [Math]::Abs($t.Right - $masterBounds.Right) -gt 1)) { return }
                $bottom = $t.Bottom
            }
            $settled = [Collections.StructuralComparisons]::StructuralEqualityComparer.Equals($previous.Bounds, $bounds)
            $previous.Bounds = $bounds
            $settled
        })
    }
    [void](SetRestoredWindowBounds $handle $original.Window)
    if ($CheckFocus) {
        CheckTabWrap $settings DoneSwitch NotificationsCategory
        (SettingsToggle $settings AgentNotificationsSwitch).Toggle()
        [void](WaitFor 'master disables both rows' { !(FindId DoneSwitch $settings).Current.IsEnabled })
        CheckTabWrap $settings AgentNotificationsSwitch NotificationsCategory
    }
}

function CheckAppearanceLayout($settings) {
    $settingsHwnd = [IntPtr]$settings.Current.NativeWindowHandle
    $original = GetWindowFrameGeometry $settingsHwnd
    foreach ($width in 550,1150) {
        $target = SetSettingsWidth $settingsHwnd $original $width
        [void](WaitFor "horizontal Color mode and Backdrop rows at $width DIPs" {
            $window = $settings.Current.BoundingRectangle
            if ([Math]::Abs($window.Width - $target.Window.Width) -gt 1) { return }
            $nav = FindId Categories $settings
            $category = FindId AppearanceCategory $nav
            $modePicker = FindId ColorModePicker $settings
            $backdropPicker = FindId BackdropPicker $settings
            if (!$category -or !$modePicker -or !$backdropPicker) { return }
            $row = $category.Current.BoundingRectangle
            $mr = $modePicker.Current.BoundingRectangle
            $br = $backdropPicker.Current.BoundingRectangle
            if ($row.IsEmpty -or $mr.IsEmpty -or $br.IsEmpty -or $modePicker.Current.IsOffscreen -or $backdropPicker.Current.IsOffscreen) { return }
            if ($mr.Left -lt $row.Right -or $mr.Right -gt $window.Right -or $br.Left -lt $row.Right -or $br.Right -gt $window.Right) { return }
            if ($backdropPicker.Current.Name -cne 'Backdrop') { return }
            (SegmentedRowIs $modePicker 'System','Light','Dark') -and
                (SegmentedRowIs $backdropPicker 'Mica','Mica Alt','Acrylic','None') -and
                (SelectedBackdrop $settings) -ceq 'Mica Alt' -and
                $mr.Bottom -lt $br.Top
        })
        CheckAppearanceTitleBar $settings
    }
    [void](SetRestoredWindowBounds $settingsHwnd $original.Window)
    CheckSettingsMixedDpiMaximize $settings
}

Invoke-SmokeFixture -BeforeConnect {
    CheckNoGatewayControls $root
    $settings = OpenSettings # The fake peer has not even read the gateway hello.
    $titleBar = WaitFor 'Settings title bar' { FindId SettingsTitleBar $settings }
    if ($titleBar.Current.IsKeyboardFocusable) { throw 'The Settings title bar is keyboard-focusable' }
    if ($CheckFocus) {
        CheckCategoryFocus $settings AppearanceCategory
        CheckTabWrap $settings TintAppSwitch AppearanceCategory
    }
    $middle = (FindId TerminalCategory $settings).Current.BoundingRectangle.Top
    if ((FindId AppearanceCategory $settings).Current.BoundingRectangle.Top -ge $middle -or
        (FindId NotificationsCategory $settings).Current.BoundingRectangle.Top -le $middle -or
        (FindId ShortcutsCategory $settings).Current.BoundingRectangle.Top -le (FindId NotificationsCategory $settings).Current.BoundingRectangle.Top) {
        throw 'Expected Appearance, Terminal, Notifications, Shortcuts in order'
    }
    SelectSettingsPage $settings Notifications
    CheckNotificationsLayout $settings
    CloseSettings $settings
} -Test {
    CheckNoGatewayControls $root
    SelectSpace core-local Personal $personal t75
    $live = WaitForTerminalText PaneHost $root 'Fixture t75'
    $liveHeight = WaitFor 'initial live terminal cell height' { TerminalRowHeight $live 'Fixture' }
    $settings = OpenSettings
    CheckAppearanceLayout $settings
    SelectSettingsPage $settings Terminal
    $text = WaitForTerminalText TerminalPreviewSample $settings $previewLines
    # The specimen can have blank rows above it. Measure the first visible cell, inside the preview border.
    [void](WaitFor 'first visible preview cell flush with TermControl' {
        $pane = $text.DocumentRange.GetEnclosingElement().Current.BoundingRectangle
        $cell = $text.GetVisibleRanges()[0]
        if (!$cell -or $pane.IsEmpty) { return }
        $cell.ExpandToEnclosingUnit('Character')
        $rect = $cell.GetBoundingRectangles()
        $rect.Count -eq 1 -and [Math]::Abs($rect[0].Left - $pane.Left) -le 1 -and [Math]::Abs($rect[0].Top - $pane.Top) -le 1
    })
    CheckPreviewPointer $settings $text
    if ($CheckFocus) {
        CheckCategoryFocus $settings TerminalCategory
        # The preview sits between navigation and the first editor. Tab must skip it.
        SendFixtureKey $settings Tab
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
    CheckBehaviorSwitchesLeavePreviewAlone $settings (WaitForTerminalText TerminalPreviewSample $settings $previewLines)
    if ($CheckFocus) {
        [void](WaitFor 'main window active with Settings open' {
            [PorchlightChrome]::GetForegroundWindow() -eq $hwnd -or [PorchlightChrome]::SetForegroundWindow($hwnd)
        })
    }
    $again = OpenSettings
    if ($again.Current.NativeWindowHandle -ne $settings.Current.NativeWindowHandle) { throw 'Settings opened a different window' }
    CloseSettings $settings
}
