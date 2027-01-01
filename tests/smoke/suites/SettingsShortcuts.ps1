using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/SettingsWindow.ps1"
. "$PSScriptRoot/../fixture/OfflineViewer.ps1"

function CheckRecorderBounds($settings, $controls, [switch]$OneLine) {
    WaitShortcutFocus $settings RecorderField
    $layout = WaitFor 'recorder controls fit within the popup' {
        $field = FindId RecorderField $settings
        $popup = [TreeWalker]::ControlViewWalker.GetParent($field)
        $bounds = $popup.Current.BoundingRectangle
        $window = $settings.Current.BoundingRectangle
        if ($bounds.IsEmpty -or !$window.Contains($bounds)) { return }
        $rects = @{ Popup = $bounds }
        foreach ($id in @('ActionName','RecorderField','Feedback','CancelShortcut','SetShortcut') + $controls) {
            $item = FindId $id $popup
            $rect = $item.Current.BoundingRectangle
            if (!$item -or $item.Current.IsOffscreen -or $rect.IsEmpty -or !$bounds.Contains($rect)) { return }
            $rects[$id] = $rect
        }
        $rects
    }
    if ($OneLine) {
        $scale = (GetWindowFrameGeometry ([IntPtr]$settings.Current.NativeWindowHandle)).WindowDpi / 96.0
        if ([Math]::Abs($layout.Popup.Width / $scale - 308) -gt 5 -or [Math]::Abs($layout.Popup.Height / $scale - 148) -gt 5 -or
            [Math]::Abs($layout.RecorderField.Height / $scale - 36) -gt 2 -or [Math]::Abs($layout.CancelShortcut.Height / $scale - 32) -gt 2) {
            throw "Unexpected one-line recorder at scale ${scale}: popup $($layout.Popup), field $($layout.RecorderField), cancel $($layout.CancelShortcut)"
        }
    }
}

function CheckRecorderRoundTrip($row, [switch]$OneLine) {
    $id = $row.Current.AutomationId
    $before = $row.Current.BoundingRectangle
    ClickShortcut $settings $id
    CheckRecorderBounds $settings @('Unassign') -OneLine:$OneLine
    if ((FindId RecorderField $settings).Current.Name -cne 'Press a shortcut…' -or (FindId SetShortcut $settings).Current.IsEnabled) {
        throw 'Expected the recording prompt with Set shortcut disabled'
    }
    if ($row.Current.BoundingRectangle -ne $before) { throw "Opening the recorder moved $id from $before to $($row.Current.BoundingRectangle)" }
    ClickShortcut $settings CancelShortcut
    WaitShortcutFocus $settings $id
}

function ScrollToLastShortcut {
    $scroll = (FindId ShortcutResults $settings).GetCurrentPattern([ScrollPattern]::Pattern)
    $scroll.SetScrollPercent(-1,100)
    [void](WaitFor 'scrolled to last action' { $scroll.Current.VerticalScrollPercent -eq 100 })
    $scroll
}

function CheckBindingAlignment {
    $scale = (GetWindowFrameGeometry ([IntPtr]$settings.Current.NativeWindowHandle)).WindowDpi / 96.0
    $unassigned = FindId Shortcut_close_current_tab $settings
    $bound = FindId Shortcut_create_tab $settings
    $text = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Text)
    $label = $unassigned.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::NameProperty, 'Unassigned'))
    $keys = $bound.FindAll('Descendants', $text)
    $last = $keys[$keys.Count - 1].Current.BoundingRectangle
    $status = $label.Current.BoundingRectangle
    # Both text bounds include their inline padding, leaving only the 1-DIP border outside.
    if ($last.IsEmpty -or $status.IsEmpty -or [Math]::Abs($last.Right - $status.Right) -gt 1 -or
        [Math]::Abs($unassigned.Current.BoundingRectangle.Right - $status.Right - 15 * $scale) -gt 2) {
        throw "Uneven trailing edges at scale ${scale}: keycap $last, Unassigned $status, row $($unassigned.Current.BoundingRectangle)"
    }
}

function CheckGroupAlignment($headings, $left, $scale) {
    # Each label follows a 15-DIP glyph and an 8-DIP gap, without any additional inset.
    foreach ($group in $headings) {
        $offset = ($group.Current.BoundingRectangle.Left - $left) / $scale
        if ([Math]::Abs($offset - 23) -gt 2) { throw "Unexpected heading inset for $($group.Current.Name): $offset" }
    }
}

function CheckShortcutScrollbar($list, $first, $scale) {
    # WinUI insets the auto-hidden indicator, so compare the viewport edge, not the thumb.
    $right = (FindId Categories $settings).Current.BoundingRectangle.Right
    $viewport = $list.Current.BoundingRectangle
    if ([Math]::Abs($viewport.Right - $right) -gt 1) {
        throw "Shortcut results end at $($viewport.Right), not the page edge at $right."
    }
    $bar = $list.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ScrollBar))
    if ($viewport.Right - $first.Right -lt 16 * $scale -or
        ($bar -and !$bar.Current.IsOffscreen -and $bar.Current.BoundingRectangle.Left -le $first.Right)) {
        throw 'Expected a dedicated scrollbar gutter beyond the shortcut cards.'
    }
}

function CheckShortcutLayout {
    $handle = [IntPtr]$settings.Current.NativeWindowHandle
    $frame = GetWindowFrameGeometry $handle
    $scale = $frame.WindowDpi / 96.0
    $list = FindId ShortcutResults $settings
    $heading = FindId ShortcutsPageHeading $settings
    $title = $heading.Current.BoundingRectangle
    $search = (FindId ShortcutSearch $settings).Current.BoundingRectangle
    $toggle = (FindId Modified $settings).Current.BoundingRectangle
    $reset = (FindId ResetShortcuts $settings).Current
    $button = $reset.BoundingRectangle
    $first = (FindId Shortcut_create_tab $settings).Current.BoundingRectangle
    if ($reset.Name -cne 'Reset all shortcuts' -or $reset.IsEnabled -or $reset.IsOffscreen -or $reset.ControlType -ne [ControlType]::Button) {
        throw 'Expected a visible, named reset button disabled at zero changes.'
    }
    if ($heading.Current.Name -cne 'Shortcuts' -or $title.Bottom -gt $search.Top -or
        [Math]::Abs($title.Left - $search.Left) -gt 2 -or
        [Math]::Abs($search.Left - $first.Left) -gt 3 * $scale -or [Math]::Abs($button.Right - $first.Right) -gt 3 * $scale) {
        throw 'Expected a standalone heading and toolbar aligned to the shortcut cards.'
    }
    $rows = @($list.FindAll('Descendants', [PropertyCondition]::new([AutomationElement]::IsInvokePatternAvailableProperty, $true)) |
        Where-Object { $_.Current.AutomationId -like 'Shortcut_*' })
    $groups = $list.FindAll('Descendants', [PropertyCondition]::new([AutomationElement]::HeadingLevelProperty, [AutomationHeadingLevel]::Level2))
    if ($rows.Count -ne 12 -or ($groups.Current.Name -join ',') -cne 'Tabs,Spaces,Agents,Window') { throw 'Missing or reordered shortcut groups' }
    $textScale = (Get-ItemProperty 'HKCU:\Software\Microsoft\Accessibility' -Name TextScaleFactor -ErrorAction SilentlyContinue).TextScaleFactor
    $standardLayout = $textScale -le 100 -and $frame.Window.Height -ge 559 * $scale -and $frame.Window.Width -ge 919 * $scale
    if ($standardLayout) {
        if ([Math]::Abs($search.Height - 34 * $scale) -gt 2 -or [Math]::Abs($button.Width - $button.Height) -gt 2 -or
            [Math]::Abs($toggle.Left - $search.Right - 10 * $scale) -gt 2 -or [Math]::Abs($button.Left - $toggle.Right - 10 * $scale) -gt 2 -or
            [Math]::Abs($toggle.Top - $search.Top) -gt 1 -or [Math]::Abs($toggle.Bottom - $search.Bottom) -gt 1 -or
            [Math]::Abs($button.Top - $search.Top) -gt 1 -or [Math]::Abs($button.Bottom - $search.Bottom) -gt 1) {
            throw "Uneven shortcut toolbar at scale ${scale}: search $search, filter $toggle, reset $button"
        }
        CheckGroupAlignment $groups[0..1] $title.Left $scale
        foreach ($row in $rows[0..6]) {
            $r = $row.Current.BoundingRectangle
            if ($r.IsEmpty -or $r.Height -lt 41 * $scale -or [Math]::Abs($r.Height - $first.Height) -gt 2 -or
                $r.Bottom -gt $list.Current.BoundingRectangle.Bottom) { throw "Incomplete shortcut row: $($row.Current.Name), $r" }
            $labels = $row.FindAll('Descendants', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Text))
            $last = $labels[$labels.Count - 1].Current.BoundingRectangle
            if ($last.IsEmpty -or ($r.Right - $last.Right) -gt 34 * $scale) { throw "Expected right-aligned binding for $($row.Current.Name)" }
        }
    }
    CheckShortcutScrollbar $list $first $scale
    $scroll = ScrollToLastShortcut
    [void](WaitFor 'heading and toolbar stationary at the bottom of the results' {
        $rows[0].Current.IsOffscreen -and
            $heading.Current.BoundingRectangle -eq $title -and
            (FindId ShortcutSearch $settings).Current.BoundingRectangle -eq $search -and
            (FindId Modified $settings).Current.BoundingRectangle -eq $toggle -and
            (FindId ResetShortcuts $settings).Current.BoundingRectangle -eq $button
    })
    if ($standardLayout) { CheckGroupAlignment $groups[2..3] $title.Left $scale }
    $scroll.SetScrollPercent(-1,0)
    [void](WaitFor 'first shortcut back at the top' { $rows[0].Current.BoundingRectangle -eq $first })
    CheckRecorderRoundTrip $rows[0] -OneLine:$standardLayout
    $width = FitDipsToWorkArea 550 $frame.WindowDpi $frame.WorkArea.Width
    [void](SetRestoredWindowBounds $handle (NewScreenRect $frame.Window.Left $frame.Window.Top $width $frame.Window.Height))
    [void](WaitFor 'narrow search, filter and first result inside the window' {
        $bounds = $settings.Current.BoundingRectangle
        $field = (FindId ShortcutSearch $settings).Current.BoundingRectangle
        $filter = (FindId Modified $settings).Current.BoundingRectangle
        $reset = (FindId ResetShortcuts $settings).Current.BoundingRectangle
        $row = $rows[0].Current.BoundingRectangle
        $bounds.Contains($field) -and $bounds.Contains($filter) -and $bounds.Contains($reset) -and
            $filter.Top -gt $field.Bottom -and $reset.Left -gt $filter.Right -and [Math]::Abs($reset.Right - $field.Right) -le 2 -and
            $row.Top -gt $filter.Bottom -and $row.Right -lt $bounds.Right -and !$scroll.Current.HorizontallyScrollable
    })
    # At this width even the standard-size recorder has to stack its buttons.
    if ($textScale -le 100) {
        $width = FitDipsToWorkArea 328 $frame.WindowDpi $frame.WorkArea.Width
        [void](SetRestoredWindowBounds $handle (NewScreenRect $frame.Window.Left $frame.Window.Top $width $frame.Window.Height))
        [void](WaitFor 'first action after narrowing the window' {
            $button = (FindId ResetShortcuts $settings).Current.BoundingRectangle
            !$rows[0].Current.IsOffscreen -and $rows[0].Current.BoundingRectangle.Right -lt $settings.Current.BoundingRectangle.Right -and
                [Math]::Abs($button.Width - $button.Height) -le 2 -and $settings.Current.BoundingRectangle.Contains($button)
        })
        CheckShortcutScrollbar $list $rows[0].Current.BoundingRectangle $scale
    }
    CheckModified 0
    CheckRecorderRoundTrip $rows[0]
    [void](SetRestoredWindowBounds $handle $frame.Window)
}

function CheckShortcutKeys {
    # Post only to the verified Settings input site. Real modifier state is covered by Shortcuts.
    $field = FindId ShortcutSearch $settings
    $field.SetFocus()
    WaitShortcutFocus $settings ShortcutSearch
    SendFixtureKey $settings Escape
    [void](WaitFor 'Escape clears search' { $search.Current.Value -ceq '' })
    SendFixtureKey $settings DownArrow
    WaitShortcutFocus $settings Shortcut_create_tab
    SendFixtureKey $settings Spacebar
    WaitShortcutFocus $settings RecorderField
    SendFixtureKey $settings Escape
    WaitShortcutFocus $settings Shortcut_create_tab
    SendFixtureKey $settings Home
    WaitShortcutFocus $settings Shortcut_create_tab
    SendFixtureKey $settings UpArrow
    WaitShortcutFocus $settings ShortcutSearch
    SendFixtureKey $settings DownArrow
    WaitShortcutFocus $settings Shortcut_create_tab
    SendFixtureKey $settings End
    WaitShortcutFocus $settings Shortcut_switch_sidebar_mode
    $field.SetFocus()
    WaitShortcutFocus $settings ShortcutSearch
    $list = (FindId ShortcutResults $settings).GetCurrentPattern([ScrollPattern]::Pattern)
    [void](WaitFor 'first action scrolled offscreen' { (FindId Shortcut_create_tab $settings).Current.IsOffscreen })
    SendFixtureKey $settings Enter
    WaitShortcutFocus $settings RecorderField
    [void](WaitFor 'Enter reveals the edited first result' {
        $row = FindId Shortcut_create_tab $settings
        $row.Current.ItemStatus -eq 'Editing' -and !$row.Current.IsOffscreen -and $list.Current.VerticalScrollPercent -eq 0
    })
    SendFixtureKey $settings A
    [void](WaitFor 'typing is not a shortcut' {
        (FindId Feedback $settings).Current.Name -like 'Use Ctrl*' -and !(FindId SetShortcut $settings).Current.IsEnabled
    })
    SendFixtureKey $settings F8
    [void](WaitFor 'complete draft' { (FindId RecorderField $settings).Current.Name -ceq 'F8' -and (FindId SetShortcut $settings).Current.IsEnabled })
    SendFixtureKey $settings Escape
    WaitShortcutFocus $settings Shortcut_create_tab
    CheckModified 0
}

function CheckModified($count) {
    [void](WaitFor "$count effective changes and matching reset availability" {
        $reset = FindId ResetShortcuts $settings
        $modified = FindId Modified $settings
        $badge = $modified.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::NameProperty, "$count"))
        $modified.Current.Name -ceq "Modified, $count" -and $badge -and !$badge.Current.IsOffscreen -and
            $modified.Current.BoundingRectangle.Contains($badge.Current.BoundingRectangle) -and
            $reset -and !$reset.Current.IsOffscreen -and
            $reset.Current.IsEnabled -eq ($count -gt 0)
    })
}

function OpenResetDialog($count, [switch]$HiddenChanges, [switch]$Keyboard) {
    CheckModified $count
    if ($Keyboard) {
        (FindId Modified $settings).SetFocus()
        WaitShortcutFocus $settings Modified
        SendFixtureKey $settings Tab
        WaitShortcutFocus $settings ResetShortcuts
        SendFixtureKey $settings Spacebar
    } else {
        ClickShortcut $settings ResetShortcuts
    }
    $scope = if ($count -eq 1) { '1 modified shortcut will return to its default.' } else { "All $count modified shortcuts will return to their defaults." }
    if ($HiddenChanges) { $scope += ' This includes changes outside the current results.' }
    [void](WaitFor "reset scope: $scope (default Cancel)" {
        $cancel = FindId CloseButton $settings
        $cancel.Current.Name -ceq 'Cancel' -and (!$CheckFocus -or $cancel.Current.HasKeyboardFocus) -and
            (FindId PrimaryButton $settings).Current.Name -ceq 'Reset all' -and
            $settings.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::NameProperty, $scope))
    })
}

function CancelResetDialog([switch]$Escape) {
    if ($Escape) { SendFixtureKey $settings Escape } else { ClickShortcut $settings CloseButton }
    [void](WaitFor 'reset dialog dismissed and reset available again' {
        $reset = FindId ResetShortcuts $settings
        !(FindId CloseButton $settings) -and $reset.Current.IsEnabled -and !$reset.Current.IsOffscreen -and
            (!$CheckFocus -or $reset.Current.HasKeyboardFocus)
    })
}

function CheckSidebarShortcut($settings, $expected) {
    ActivateFixtureWindow
    $toggle = FindId SidebarToggle
    $toggle.SetFocus()
    [void](WaitFor 'focus back in main window' { $toggle.Current.HasKeyboardFocus })
    SendFixtureKey $root F8
    SendFixtureKey $root Tab # Fence the previous key before asserting no mode change after cancellation.
    [void](WaitFor 'main window processed both keys' { !$toggle.Current.HasKeyboardFocus })
    if (!(Pattern $expected ([SelectionItemPattern]::Pattern)).Current.IsSelected -or
        (FindSettings).Current.NativeWindowHandle -ne $settings.Current.NativeWindowHandle) {
        throw "Expected $expected with Settings still open"
    }
}

$path = Join-Path ([IO.Path]::GetTempPath()) "porchlight-editor-$([guid]::NewGuid()).toml"
try {
    Invoke-OfflineFixture -SettingsPath $path -TestAndClose {
        $settings = OpenSettings
        SelectSettingsPage $settings Shortcuts
        [void](WaitFor 'New tab default binding' { (FindId Shortcut_create_tab $settings).Current.Name -ceq 'New tab, Ctrl+Shift+T' })
        CheckShortcutLayout
        $search = (FindId ShortcutSearch $settings).GetCurrentPattern([ValuePattern]::Pattern)
        $filter = (FindId Modified $settings).GetCurrentPattern([TogglePattern]::Pattern)
        $filter.Toggle()
        [void](WaitFor 'no changes' { (FindId EmptyMessage $settings).Current.Name -ceq 'No modified shortcuts' })
        CheckModified 0
        ClickShortcut $settings ShowAll
        $search.SetValue('missing')
        [void](WaitFor 'no matches' { (FindId EmptyMessage $settings).Current.Name -ceq 'No matching actions' })
        $toolbarRight = (FindId ResetShortcuts $settings).Current.BoundingRectangle.Right
        $search.SetValue('current machine')
        [void](WaitFor 'description-only search result with reset still visible' {
            $description = FindId Explanation $settings
            (FindId Shortcut_create_space $settings) -and $description.Current.Name -ceq 'Create a space on the current machine.' -and
                !$description.Current.IsOffscreen -and !(FindId Shortcut_create_tab $settings) -and
                [Math]::Abs((FindId Shortcut_create_space $settings).Current.BoundingRectangle.Right - $toolbarRight) -le 3
        })
        CheckModified 0
        $search.SetValue('LEFT move')
        $previous = WaitFor 'regardless of case or word order' {
            $row = FindId Shortcut_previous_tab $settings
            # Filtering changes help text before the next layout pass. Wait for the explanation to appear in the card.
            if (!$row) { return }
            $why = FindId Explanation $row
            if ($why.Current.Name -ceq 'Move left in the tab strip.' -and !$why.Current.BoundingRectangle.IsEmpty -and
                $row.Current.BoundingRectangle.Contains($why.Current.BoundingRectangle)) { $row }
        }
        CheckRecorderRoundTrip $previous
        if ($CheckFocus) { CheckShortcutKeys }
        CloseSettings $settings
        (Pattern Close ([InvokePattern]::Pattern)).Invoke()
    }
    if (Test-Path -LiteralPath $path) { throw 'Browsing shortcuts wrote settings' }

    $prefix = "# retain formatting`n[appearance]`nmode='Light'`n[shortcuts]`nfuture  =  42 # keep`n"
    [IO.File]::WriteAllText($path, $prefix + "switch_sidebar_mode = 'Ctrl+Shift+T'`n")
    Invoke-OfflineFixture -SettingsPath $path -TestAndClose {
        $settings = OpenSettings
        SelectSettingsPage $settings Shortcuts
        CheckModified 2
        $search = (FindId ShortcutSearch $settings).GetCurrentPattern([ValuePattern]::Pattern)
        $filter = (FindId Modified $settings).GetCurrentPattern([TogglePattern]::Pattern)
        $search.SetValue('machine')
        $filter.Toggle()
        [void](WaitFor 'Modified intersects the query' {
            (FindId EmptyMessage $settings).Current.Name -ceq 'No modified actions match' -and $search.Current.Value -ceq 'machine'
        })
        CheckModified 2
        ClickShortcut $settings ShowAll
        $search.SetValue('New tab')
        [void](WaitFor 'shadowed tab without its owner in view' {
            (FindId Shortcut_create_tab $settings).Current.Name -ceq 'New tab, Default used by Switch sidebar mode' -and
                !(FindId Shortcut_switch_sidebar_mode $settings)
        })
        $handle = [IntPtr]$settings.Current.NativeWindowHandle
        $frame = GetWindowFrameGeometry $handle
        $width = FitDipsToWorkArea 550 $frame.WindowDpi $frame.WorkArea.Width
        [void](SetRestoredWindowBounds $handle (NewScreenRect $frame.Window.Left $frame.Window.Top $width $frame.Window.Height))
        [void](WaitFor 'narrow filtered list' { (FindId Shortcut_create_tab $settings).Current.BoundingRectangle.Right -lt $settings.Current.BoundingRectangle.Right })
        ClickShortcut $settings Shortcut_create_tab
        CheckRecorderBounds $settings @('OwnerLink')
        [void](WaitFor 'owner link and no blocked restore or unassign' {
            (FindId OwnerLink $settings).Current.Name -ceq 'Switch sidebar mode' -and
                !(FindId RestoreDefault $settings) -and !(FindId Unassign $settings)
        })
        ClickShortcut $settings OwnerLink
        WaitShortcutFocus $settings Shortcut_switch_sidebar_mode
        $filter.Toggle()
        [void](WaitFor 'only modified rows before restoring the owner' { !(FindId Shortcut_create_space $settings) })
        ClickShortcut $settings Shortcut_switch_sidebar_mode
        CheckRecorderBounds $settings @('RestoreDefault','Unassign')
        ClickShortcut $settings RestoreDefault
        CheckModified 0
        WaitShortcutFocus $settings ShortcutSearch
        $filter.Toggle()
        [void](SetRestoredWindowBounds $handle $frame.Window)
        $search.SetValue('close')
        ClickShortcut $settings Shortcut_close_current_tab
        ClickShortcut $settings Unassign
        CheckModified 1
        WaitShortcutFocus $settings Shortcut_close_current_tab
        if ($CheckFocus) {
            $search.SetValue('switch sidebar')
            [void](WaitFor 'only mode action in view' { (FindId Shortcut_switch_sidebar_mode $settings) -and !(FindId Shortcut_close_current_tab $settings) })
            ClickShortcut $settings Shortcut_switch_sidebar_mode
            WaitShortcutFocus $settings RecorderField
            SendFixtureKey $settings F8
            [void](WaitFor 'free F8 draft' { (FindId SetShortcut $settings).Current.IsEnabled })
            SendFixtureKey $settings Escape
            WaitShortcutFocus $settings Shortcut_switch_sidebar_mode
            CheckSidebarShortcut $settings SpacesMode
            $settings = OpenSettings
            ClickShortcut $settings Shortcut_switch_sidebar_mode
            WaitShortcutFocus $settings RecorderField
            SendFixtureKey $settings F8
            [void](WaitFor 'recorded F8' { (FindId RecorderField $settings).Current.Name -ceq 'F8' })
            SendFixtureKey $settings Enter
            CheckModified 2
            WaitShortcutFocus $settings Shortcut_switch_sidebar_mode
            CheckSidebarShortcut $settings AgentsMode
        }
        CloseSettings $settings
        $settings = OpenSettings
        SelectSettingsPage $settings Shortcuts
        [void](WaitFor 'reopened unassigned shortcut' { (FindId Shortcut_close_current_tab $settings).Current.Name -ceq 'Close current tab, Unassigned' })
        CheckBindingAlignment
        (Pattern Close ([InvokePattern]::Pattern)).Invoke()
    }
    $saved = [IO.File]::ReadAllText($path)
    if (!$saved.StartsWith($prefix) -or $saved -notmatch 'close_current_tab\s*=\s*"none"') { throw 'Expected the unassignment and unrelated settings' }
    if ($CheckFocus) {
        if ($saved -notmatch 'switch_sidebar_mode\s*=\s*"F8"') { throw 'Recorded chord was not persisted' }
        $custom = 'F8'
    } else {
        if ($saved -match 'switch_sidebar_mode') { throw 'Restore retained the override' }
        $custom = 'Ctrl+Shift+E'
        [IO.File]::AppendAllText($path, "switch_sidebar_mode = '$custom'`n")
    }
    Invoke-OfflineFixture -SettingsPath $path -TestAndClose {
        $settings = OpenSettings
        SelectSettingsPage $settings Shortcuts
        CheckModified 2
        $filter = (FindId Modified $settings).GetCurrentPattern([TogglePattern]::Pattern)
        if ($CheckFocus) {
            CheckSidebarShortcut $settings AgentsMode
            $settings = OpenSettings
        }
        $scroll = ScrollToLastShortcut
        OpenResetDialog 2 -Keyboard:$CheckFocus
        if ($scroll.Current.VerticalScrollPercent -ne 100) { throw "Opening reset moved from 100% to $($scroll.Current.VerticalScrollPercent)%" }
        CancelResetDialog
        if ($scroll.Current.VerticalScrollPercent -ne 100) { throw "Cancelled reset moved from 100% to $($scroll.Current.VerticalScrollPercent)%" }
        if ($CheckFocus) {
            ClickShortcut $settings Shortcut_toggle_sidebar
            WaitShortcutFocus $settings RecorderField
            SendFixtureKey $settings F8
            [void](WaitFor 'a recorded conflict identifies its owner and prevents setting' {
                (FindId Feedback $settings).Current.Name -ceq 'Already used by' -and
                    (FindId OwnerLink $settings).Current.Name -ceq 'Switch sidebar mode' -and !(FindId SetShortcut $settings).Current.IsEnabled
            })
            ClickShortcut $settings OwnerLink
            WaitShortcutFocus $settings Shortcut_switch_sidebar_mode
        }
        $filter.Toggle()
        [void](WaitFor 'custom and unassigned changes survive restart' {
            (FindId Shortcut_close_current_tab $settings).Current.Name -ceq 'Close current tab, Unassigned' -and
                (FindId Shortcut_switch_sidebar_mode $settings).Current.Name -ceq "Switch sidebar mode, Custom, $custom" -and
                !(FindId Shortcut_create_tab $settings)
        })
        $search = (FindId ShortcutSearch $settings).GetCurrentPattern([ValuePattern]::Pattern)
        $search.SetValue('close')
        [void](WaitFor 'only the unassigned action matches' {
            (FindId Shortcut_close_current_tab $settings) -and !(FindId Shortcut_switch_sidebar_mode $settings)
        })
        OpenResetDialog 2 -HiddenChanges
        CancelResetDialog -Escape:$CheckFocus
        if ($search.Current.Value -cne 'close' -or $filter.Current.ToggleState -ne 'On' -or
            (FindId Shortcut_close_current_tab $settings).Current.Name -cne 'Close current tab, Unassigned') {
            throw 'Cancelling reset lost the query, filter or binding'
        }
        $search.SetValue('machine')
        [void](WaitFor 'both modifications hidden' { (FindId EmptyMessage $settings).Current.Name -ceq 'No modified actions match' })
        OpenResetDialog 2 -HiddenChanges
        ClickShortcut $settings PrimaryButton
        CheckModified 0
        WaitShortcutFocus $settings ShortcutSearch
        [void](WaitFor 'reset keeps the query, clears Modified and acknowledges the change' {
            $match = FindId Shortcut_create_space $settings
            $filter.Current.ToggleState -eq 'Off' -and $search.Current.Value -ceq 'machine' -and
                (FindId ChangeMessage $settings).Current.Name -ceq 'All shortcuts reset' -and
                $match -and !$match.Current.IsOffscreen -and $scroll.Current.VerticalScrollPercent -le 0
        })
        (Pattern Close ([InvokePattern]::Pattern)).Invoke()
    }
    Invoke-OfflineFixture -SettingsPath $path -TestAndClose {
        $settings = OpenSettings
        SelectSettingsPage $settings Shortcuts
        CheckModified 0
        if ((FindId Shortcut_close_current_tab $settings).Current.Name -cne 'Close current tab, Ctrl+Shift+W' -or
            (FindId Shortcut_switch_sidebar_mode $settings).Current.Name -cne 'Switch sidebar mode, Ctrl+Shift+S') {
            throw 'Reset did not persist both defaults'
        }
        # Confirm from a real scroll offset, not just a one-result search with no scrollbar.
        $scroll = ScrollToLastShortcut
        ClickShortcut $settings Shortcut_switch_sidebar_mode
        ClickShortcut $settings Unassign
        WaitShortcutFocus $settings Shortcut_switch_sidebar_mode
        if ($scroll.Current.VerticalScrollPercent -le 0) { throw 'Expected a scrolled list before resetting' }
        OpenResetDialog 1
        ClickShortcut $settings PrimaryButton
        CheckModified 0
        WaitShortcutFocus $settings ShortcutSearch
        [void](WaitFor 'reset returns to the first action' {
            $scroll.Current.VerticalScrollPercent -eq 0 -and !(FindId Shortcut_create_tab $settings).Current.IsOffscreen
        })
        (Pattern Close ([InvokePattern]::Pattern)).Invoke()
    }
    if ([IO.File]::ReadAllText($path) -cne $prefix) { throw 'Reset touched unrelated settings or retained a shortcut' }
} finally {
    Remove-Item -LiteralPath $path -ErrorAction SilentlyContinue
}
