using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/SettingsWindow.ps1"

function CheckShortcutLayout {
    $handle = [IntPtr]$settings.Current.NativeWindowHandle
    $frame = GetWindowFrameGeometry $handle
    $scale = $frame.WindowDpi / 96.0
    $list = FindId ShortcutResults $settings
    $heading = FindId ShortcutsPageHeading $settings
    $search = (FindId ShortcutSearch $settings).Current.BoundingRectangle
    $toggle = (FindId Modified $settings).Current.BoundingRectangle
    $first = (FindId Shortcut_create_tab $settings).Current.BoundingRectangle
    if ($heading.Current.Name -cne 'Shortcuts' -or $heading.Current.BoundingRectangle.Bottom -gt $search.Top -or
        [Math]::Abs($search.Left - $first.Left) -gt 3 * $scale -or [Math]::Abs($toggle.Right - $first.Right) -gt 3 * $scale) {
        throw 'Expected a standalone heading and toolbar aligned to the shortcut cards.'
    }
    $rows = @($list.FindAll('Descendants', [PropertyCondition]::new([AutomationElement]::IsInvokePatternAvailableProperty, $true)) |
        Where-Object { $_.Current.AutomationId -like 'Shortcut_*' })
    $groups = $list.FindAll('Descendants', [PropertyCondition]::new([AutomationElement]::HeadingLevelProperty, [AutomationHeadingLevel]::Level2))
    if ($rows.Count -ne 12 -or ($groups.Current.Name -join ',') -cne 'Tabs,Spaces,Agents,Window') { throw 'Missing or reordered shortcut groups' }
    $textScale = (Get-ItemProperty 'HKCU:\Software\Microsoft\Accessibility' -Name TextScaleFactor -ErrorAction SilentlyContinue).TextScaleFactor
    if ($textScale -le 100 -and $frame.Window.Height -ge 559 * $scale -and $frame.Window.Width -ge 919 * $scale) {
        foreach ($row in $rows[0..6]) {
            $r = $row.Current.BoundingRectangle
            if ($r.IsEmpty -or $r.Height -lt 41 * $scale -or [Math]::Abs($r.Height - $first.Height) -gt 2 -or
                $r.Bottom -gt $list.Current.BoundingRectangle.Bottom) { throw "Incomplete shortcut row: $($row.Current.Name), $r" }
            $labels = $row.FindAll('Descendants', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Text))
            $last = $labels[$labels.Count - 1].Current.BoundingRectangle
            if ($last.IsEmpty -or ($r.Right - $last.Right) -gt 34 * $scale) { throw "Expected right-aligned binding for $($row.Current.Name)" }
        }
    }
    $scroll = $list.GetCurrentPattern([ScrollPattern]::Pattern)
    $scroll.SetScrollPercent(-1,100)
    [void](WaitFor 'reset below the last row, heading and toolbar stationary' {
        $footer = FindId ResetShortcuts $settings
        !$footer.Current.IsOffscreen -and !$footer.Current.IsEnabled -and
            $footer.Current.BoundingRectangle.Top -ge $rows[-1].Current.BoundingRectangle.Bottom -and
            (FindId ShortcutSearch $settings).Current.BoundingRectangle -eq $search
    })
    $scroll.SetScrollPercent(-1,0)
    $width = FitDipsToWorkArea 550 $frame.WindowDpi $frame.WorkArea.Width
    [void](SetRestoredWindowBounds $handle (NewScreenRect $frame.Window.Left $frame.Window.Top $width $frame.Window.Height))
    [void](WaitFor 'narrow search, filter and first result inside the window' {
        $bounds = $settings.Current.BoundingRectangle
        $field = (FindId ShortcutSearch $settings).Current.BoundingRectangle
        $filter = (FindId Modified $settings).Current.BoundingRectangle
        $row = $rows[0].Current.BoundingRectangle
        $field.Width -gt 0 -and $field.Right -lt $bounds.Right -and $filter.Top -ge $field.Bottom -and
            $row.Top -gt $filter.Bottom -and $row.Right -lt $bounds.Right -and !$scroll.Current.HorizontallyScrollable
    })
    [void](SetRestoredWindowBounds $handle $frame.Window)
}

function CheckShortcutKeys {
    # Post only to the verified Settings input site. Real modifier state is covered by Shortcuts.
    $field = FindId ShortcutSearch $settings
    $field.SetFocus()
    WaitShortcutFocus ShortcutSearch
    SendFixtureKey $settings Escape
    [void](WaitFor 'Escape clears search' { $search.Current.Value -ceq '' })
    SendFixtureKey $settings DownArrow
    WaitShortcutFocus Shortcut_create_tab
    SendFixtureKey $settings End
    WaitShortcutFocus Shortcut_switch_sidebar_mode
    SendFixtureKey $settings Home
    WaitShortcutFocus Shortcut_create_tab
    SendFixtureKey $settings UpArrow
    WaitShortcutFocus ShortcutSearch
    SendFixtureKey $settings Enter
    [void](WaitFor 'Enter opens the first result' { (FindId RecorderField $settings).Current.HasKeyboardFocus })
    SendFixtureKey $settings A
    [void](WaitFor 'typing is not a shortcut' {
        (FindId Feedback $settings).Current.Name -like 'Use Ctrl*' -and !(FindId SetShortcut $settings).Current.IsEnabled
    })
    SendFixtureKey $settings F8
    [void](WaitFor 'complete draft' { (FindId RecorderField $settings).Current.Name -ceq 'F8' -and (FindId SetShortcut $settings).Current.IsEnabled })
    SendFixtureKey $settings Escape
    WaitShortcutFocus Shortcut_create_tab
    CheckModified 0
}

function CheckModified($count) {
    [void](WaitFor "$count effective changes" { (FindId Modified $settings).Current.Name -ceq "Modified, $count" })
}

$Startup = 'Browse'
$path = Join-Path ([IO.Path]::GetTempPath()) "porchlight-editor-$([guid]::NewGuid()).toml"
try {
    Invoke-SmokeFixture -Instant -SettingsPath $path -Test {
        $settings = OpenSettings
        SelectSettingsPage $settings Shortcuts
        [void](WaitFor 'New tab default binding' { (FindId Shortcut_create_tab $settings).Current.Name -ceq 'New tab, Ctrl+Shift+T' })
        CheckShortcutLayout
        $search = (FindId ShortcutSearch $settings).GetCurrentPattern([ValuePattern]::Pattern)
        $filter = (FindId Modified $settings).GetCurrentPattern([TogglePattern]::Pattern)
        $filter.Toggle()
        [void](WaitFor 'no changes' { (FindId EmptyMessage $settings).Current.Name -ceq 'No modified shortcuts' })
        ClickShortcut ShowAll
        $search.SetValue('missing')
        [void](WaitFor 'no matches' { (FindId EmptyMessage $settings).Current.Name -ceq 'No matching actions' })
        $search.SetValue('current machine')
        [void](WaitFor 'description-only search result without reset' {
            $description = FindId Explanation $settings
            (FindId Shortcut_create_space $settings) -and $description.Current.Name -ceq 'Create a space on the current machine.' -and
                !$description.Current.IsOffscreen -and
                !(FindId Shortcut_create_tab $settings) -and !(FindId ResetShortcuts $settings)
        })
        $search.SetValue('LEFT move')
        $previous = WaitFor 'regardless of case or word order' {
            $row = FindId Shortcut_previous_tab $settings
            # Filtering changes help text before the next layout pass. Wait for the explanation to appear in the card.
            if (!$row) { return }
            $why = FindId Explanation $row
            if ($why.Current.Name -ceq 'Move left in the tab strip.' -and !$why.Current.BoundingRectangle.IsEmpty -and
                $row.Current.BoundingRectangle.Contains($why.Current.BoundingRectangle)) { $row }
        }
        $before = $previous.Current.BoundingRectangle
        ClickShortcut Shortcut_previous_tab
        [void](WaitFor 'focused recorder with a disabled Set action' {
            $field = FindId RecorderField $settings
            $field.Current.Name -ceq 'Press a shortcut…' -and (!$CheckFocus -or $field.Current.HasKeyboardFocus) -and
                !(FindId SetShortcut $settings).Current.IsEnabled
        })
        if ($previous.Current.BoundingRectangle -ne $before) { throw "Opening the shortcut editor moved the list: $before to $($previous.Current.BoundingRectangle)" }
        ClickShortcut CancelShortcut
        WaitShortcutFocus Shortcut_previous_tab
        if ($CheckFocus) { CheckShortcutKeys }
        CloseSettings $settings
    }
    if (Test-Path -LiteralPath $path) { throw 'Browsing shortcuts wrote settings' }

    if ($CheckFocus) {
        Invoke-SmokeFixture -Instant -Test {
            $settings = OpenSettings
            SelectSettingsPage $settings Shortcuts
            (FindId ShortcutSearch $settings).GetCurrentPattern([ValuePattern]::Pattern).SetValue('switch sidebar')
            [void](WaitFor 'mode action in view' { !(FindId Shortcut_create_tab $settings) })
            ClickShortcut Shortcut_switch_sidebar_mode
            WaitShortcutFocus RecorderField
            SendFixtureKey $settings F8
            [void](WaitFor 'recorded F8' { (FindId RecorderField $settings).Current.Name -ceq 'F8' })
            SendFixtureKey $settings Enter
            CheckModified 1
            ActivateFixtureWindow
            (FindId SidebarToggle).SetFocus()
            [void](WaitFor 'focus back in main window' { (FindId SidebarToggle).Current.HasKeyboardFocus })
            SendFixtureKey $root F8
            [void](WaitFor 'new F8 shortcut switches mode with Settings open' {
                (Pattern AgentsMode ([SelectionItemPattern]::Pattern)).Current.IsSelected -and (FindSettings)
            })
        }
    }

    $prefix = "# retain formatting`n[appearance]`nmode='Light'`n[shortcuts]`nfuture  =  42 # keep`n"
    [IO.File]::WriteAllText($path, $prefix + "switch_sidebar_mode = 'Ctrl+Shift+T'`n")
    Invoke-SmokeFixture -Instant -SettingsPath $path -Test {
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
        ClickShortcut ShowAll
        $search.SetValue('New tab')
        [void](WaitFor 'shadowed tab without its owner in view' {
            (FindId Shortcut_create_tab $settings).Current.Name -ceq 'New tab, Default used by Switch sidebar mode' -and
                !(FindId Shortcut_switch_sidebar_mode $settings)
        })
        ClickShortcut Shortcut_create_tab
        [void](WaitFor 'owner link and no blocked restore or unassign' {
            (FindId OwnerLink $settings).Current.Name -ceq 'Switch sidebar mode' -and
                !(FindId RestoreDefault $settings) -and !(FindId Unassign $settings)
        })
        ClickShortcut OwnerLink
        WaitShortcutFocus Shortcut_switch_sidebar_mode
        ClickShortcut Shortcut_switch_sidebar_mode
        ClickShortcut RestoreDefault
        CheckModified 0
        $search.SetValue('close')
        ClickShortcut Shortcut_close_current_tab
        ClickShortcut Unassign
        CheckModified 1
        CloseSettings $settings
        $settings = OpenSettings
        SelectSettingsPage $settings Shortcuts
        [void](WaitFor 'reopened unassigned shortcut' { (FindId Shortcut_close_current_tab $settings).Current.Name -ceq 'Close current tab, Unassigned' })
    }
    $saved = [IO.File]::ReadAllText($path)
    if (!$saved.StartsWith($prefix) -or $saved -match 'switch_sidebar_mode' -or $saved -notmatch 'close_current_tab\s*=\s*"none"') { throw 'Expected only the unassignment' }
    [IO.File]::AppendAllText($path, "switch_sidebar_mode = 'Ctrl+Shift+E'`n")
    Invoke-SmokeFixture -Instant -SettingsPath $path -Test {
        $settings = OpenSettings
        SelectSettingsPage $settings Shortcuts
        CheckModified 2
        $filter = (FindId Modified $settings).GetCurrentPattern([TogglePattern]::Pattern)
        $filter.Toggle()
        [void](WaitFor 'custom and unassigned changes survive restart' {
            (FindId Shortcut_close_current_tab $settings).Current.Name -ceq 'Close current tab, Unassigned' -and
                (FindId Shortcut_switch_sidebar_mode $settings).Current.Name -ceq 'Switch sidebar mode, Custom, Ctrl+Shift+E' -and
                !(FindId Shortcut_create_tab $settings)
        })
        ClickShortcut ResetShortcuts
        [void](WaitFor 'reset confirmation defaults to Cancel' {
            $cancel = FindId CloseButton $settings
            $cancel.Current.Name -ceq 'Cancel' -and (!$CheckFocus -or $cancel.Current.HasKeyboardFocus)
        })
        ClickShortcut CloseButton
        [void](WaitFor 'cancel keeps the filter and reset context' {
            !(FindId CloseButton $settings) -and (FindId ResetShortcuts $settings).Current.IsEnabled -and $filter.Current.ToggleState -eq 'On' -and
                (!$CheckFocus -or (FindId ResetShortcuts $settings).Current.HasKeyboardFocus)
        })
        CheckModified 2
        ClickShortcut ResetShortcuts
        ClickShortcut PrimaryButton
        CheckModified 0
        WaitShortcutFocus ShortcutSearch
        if ($filter.Current.ToggleState -ne 'Off' -or (FindId Shortcut_create_tab $settings).Current.IsOffscreen -or
            (FindId Shortcut_close_current_tab $settings).Current.Name -cne 'Close current tab, Ctrl+Shift+W' -or
            (FindId Shortcut_switch_sidebar_mode $settings).Current.Name -cne 'Switch sidebar mode, Ctrl+Shift+S') {
            throw 'Reset did not restore both defaults and show all actions from the top'
        }
    }
    if ([IO.File]::ReadAllText($path) -cne $prefix) { throw 'Reset touched unrelated settings or retained a shortcut' }
} finally {
    Remove-Item -LiteralPath $path -ErrorAction SilentlyContinue
}
