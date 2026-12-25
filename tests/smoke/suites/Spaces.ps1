using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/BackstageDeck.ps1"
. "$PSScriptRoot/../fixture/SettingsWindow.ps1"
. "$PSScriptRoot/../fixture/ThemePixels.ps1"

function CheckProgramTab($tab) {
    SendAgentEvent status t74 @{status=@{app='claude'; state='working'}}
    [void](WaitFor 'Claude Code tab' { $tab.Current.Name -ceq 't74 · Claude Code' })
    if ($CheckFocus -and !(FindId Space-core-local/sp4).Current.HasKeyboardFocus) { throw 'Program change stole focus' }
    (Pattern AgentsMode ([SelectionItemPattern]::Pattern)).Select()
    $row = WaitFor 'Claude agent' { FindId AgentRow-session/core-local/t74 }
    ActivateFixtureWindow
    SendAgentEvent status t77 @{status=@{app='claude'; state='blocked'}}
    $notice = WaitFor 'unwatched Claude prompt' { FindId ActivateNotice }
    $settings = OpenSettings
    foreach ($mode in 'Dark','Light','Dark') {
        SelectColorMode $settings $mode
        CheckClaudeTab $tab 'Claude Code' $mode
        CheckClaudeIcon $row $mode
        CheckClaudeIcon $notice $mode
    }
    CloseSettings $settings
}

function StartReconnect($machine, [switch]$Keyboard, [switch]$Dial) {
    $button = FindId "RefreshMachine-$machine"
    $expanded = IsExpanded $machine
    if (!$button.Current.IsEnabled) { throw "Expected enabled reconnect for $machine" }
    $state.expectReconnect = @{ id=$machine; dial=$Dial.IsPresent }
    if ($Keyboard) { SendFixtureKey $root Spacebar }
    else { $button.GetCurrentPattern([InvokePattern]::Pattern).Invoke() }
    [void](WaitFor "machine.connect on $machine" { !$state.expectReconnect })
    if ($Dial) {
        [void](WaitFor "connecting indicator instead of retry on $machine" {
            $group = FindId "MachineGroup-$machine"
            (FindId StateLabel $group).Current.Name -ceq 'connecting' -and !(FindId "RefreshMachine-$machine" $group) -and
                $group.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ProgressBar))
        })
    } else {
        [void](WaitFor "pending reconnect on $machine" { !$button.Current.IsEnabled })
        CheckUnavailable $button
    }
    if ((IsExpanded $machine) -ne $expanded) { throw "Reconnect toggled $machine" }
}

function CheckOfflineRetry($machine, [switch]$Keyboard) {
    StartReconnect $machine -Keyboard:$Keyboard
    SendCatalogEdit accept-reconnect
    [void](WaitFor "retry enabled again on unchanged $machine" { (FindId "RefreshMachine-$machine").Current.IsEnabled })
}

function CheckMachineHeader($group, $m, $scale) {
    $header = FindId "MachineGroupHeader-$($m.id)" $group
    $bounds = $header.Current.BoundingRectangle
    if (!$header -or $header.Current.Name -cne $group.Current.Name -or
        $header.GetCurrentPattern([TogglePattern]::Pattern).Current.ToggleState -ne 'On' -or
        [Math]::Abs($bounds.Height - 32 * $scale) -gt 1) {
        throw "Expected a distinct 32 DIP expanded toggle for '$($group.Current.Name)', got $bounds"
    }
    $nameText = FindId MachineName $header
    $range = $nameText.GetCurrentPattern([TextPattern]::Pattern).DocumentRange
    if ($range.GetAttributeValue([TextPattern]::FontSizeAttribute) -ne 14 -or
        $range.GetAttributeValue([TextPattern]::FontWeightAttribute) -ne 600) { throw "Expected 14 DIP semibold machine name on $($m.id)" }
    $name = $nameText.Current.BoundingRectangle
    if ([Math]::Abs($name.Left - $bounds.Left - 46 * $scale) -gt 2 -or
        [Math]::Abs($name.Top + $name.Bottom - $bounds.Top - $bounds.Bottom) -gt 2) {
        throw "Expected centered MachineName after the disclosure and machine icon: $name in $bounds"
    }
    $label = FindId StateLabel $header
    if ($label -and [Math]::Abs($bounds.Right - $label.Current.BoundingRectangle.Right - 4 * $scale) -gt 2) {
        throw "Expected right-aligned status on $($m.id)"
    }
    if ($m.expectedState -in 'connecting','connected') {
        if (FindId "RefreshMachine-$($m.id)" $header) { throw "Unexpected reconnect for $($m.id)" }
    } else {
        $refresh = FindId "RefreshMachine-$($m.id)" $header
        if ($refresh.Current.Name -cne "Reconnect $($m.name)") { throw "Missing reconnect on $($m.id)" }
        CheckOfflineRetry $m.id
        if (!(IsExpanded $m.id) -or $label.Current.Name -cne $m.expectedState -or !(StatusHidden)) {
            throw "Reconnect changed the machine or reported a status on $($m.id)"
        }
    }
}

function ExpandGroup($machine, $expanded) {
    $id = "MachineGroup-$machine"; $pattern = [ExpandCollapsePattern]::Pattern
    $target = if ($expanded) { 'Expanded' } else { 'Collapsed' }
    $p = Pattern $id $pattern
    if ($p.Current.ExpandCollapseState -ne $target) {
        if ($expanded) { $p.Expand() } else { $p.Collapse() }
    }
    [void](WaitFor "$id $target" { (FindId $id).GetCurrentPattern($pattern).Current.ExpandCollapseState -eq $target })
}
function IsExpanded($machine) {
    (Pattern "MachineGroup-$machine" ([ExpandCollapsePattern]::Pattern)).Current.ExpandCollapseState -eq 'Expanded'
}
function CheckLocalOrder {
    $items = (FindId Spaces-core-local).FindAll('Children', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ListItem))
    $names = ($items | ForEach-Object { $_.Current.Name }) -join ', '
    if ($names -cne 'Archive, Work, Personal, Tools') { throw "Wrong saved space order: $names" }
}
function CheckNoAttachButtons {
    foreach ($id in 'Attach','ConnectionButton','Disconnect') { if (FindId $id) { throw "Obsolete control: $id" } }
    foreach ($name in 'Attach','Disconnect') {
        if ($root.FindFirst('Descendants', [AndCondition]::new(
            [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Button),
            [PropertyCondition]::new([AutomationElement]::NameProperty, $name)))) { throw "Obsolete button: $name" }
    }
}

function CheckUnavailable($button) {
    if (!$button -or $button.Current.IsOffscreen) { return }
    if ($button.Current.IsEnabled) { throw "Unexpected available button: $($button.Current.Name)" }
    # If UIA exposes the disabled button, try it without authorizing a mutation.
    $invoke = $null
    if ($button.TryGetCurrentPattern([InvokePattern]::Pattern, [ref]$invoke)) {
        try { $invoke.Invoke() } catch [ElementNotEnabledException] { }
    }
}
function CheckCreateBlocked {
    CheckUnavailable (FindId AddButton (FindId TerminalTabs))
    CheckUnavailable (SpaceButton core-local $localHostName)
    CheckUnavailable (SpaceButton core-studio studio)
}
function CheckTabsAndPane($terminals, $address) {
    $label = $terminals[$address]
    [void](WaitFor "tabs and exact pane $address" { (TabsMatch $terminals.Values $label) -and (PaneMatches $address $label) })
}
function CheckLateCreate($terminals, $address) {
    CheckTabsAndPane $terminals $address # The event (actual or decoy) is visible; no handoff yet.
    CheckCreateBlocked
    # Withhold the other half past the real 10s deadline, not just until the first catalog repaint.
    Start-Sleep -Seconds 10
    [void](WaitFor 'delayed launch notice in the sidebar' {
        $s = FindId Status
        $s -and !$s.Current.IsOffscreen -and !$s.Current.BoundingRectangle.IsEmpty -and
            $s.Current.BoundingRectangle.Right -le (FindId TerminalArea).Current.BoundingRectangle.Left -and
            $s.Current.Name -ceq 'Still waiting for the new shell. Check the machine before trying again.'
    })
    CheckTabsAndPane $terminals $address
    CheckCreateBlocked
}

# Arm exactly one shell request before invoking the real control in this client.
function ClickCreate($machine, $id, $cwd, $space, [switch]$ackFirst) {
    $on = if ($machine -ceq 'core-studio') { $machine }
    $address = if ($on) { "studio/$id" } else { $id }
    $route = if ($on) { "$on/$id" } else { $id }
    $button = if ($space) {
        WaitFor 'tab strip AddButton' { FindId AddButton (FindId TerminalTabs) }
    } else {
        WaitFor "Create space on $machine" {
            $b = SpaceButton $machine
            if ($b -and $b.Current.IsEnabled) { $b }
        }
    }
    $state.runSpace = $null
    $state.expectRun = @{ on=$on; route=$route; address=$address; cwd=$cwd; space=$space; ackFirst=$ackFirst.IsPresent }
    $button.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    [void](WaitFor "terminal.run for $address" { $state.runSpace })
    if ($state.runColors -cne $state.roots[$state.activeAddress].colors) { throw 'Launch colors differ from the active scheme' }
}

# Sample the first six DIPs through the center, clear of the disclosure and the rounded ends of the bar.
function CheckActiveMark($element, [bool]$expected) {
    [void](WaitForWithDetail "active mark = $expected on $($element.Current.AutomationId)" {
        param($capture)
        $b = $element.Current.BoundingRectangle
        if ($b.IsEmpty) { return }
        $rect = NewScreenRect $b.Left (($b.Top + $b.Bottom) / 2 - $scale) (6 * $scale) (2 * $scale)
        $strip = ReadOwnedWindowPixels $hwnd $rect
        if (!$strip.Owned) { $capture.Last = $strip.Reason; return }
        $ink = $strip.Pixels[[int][Math]::Floor(2.5 * $scale)]
        $width = ($strip.Pixels -eq $ink).Count / $rect.Height
        $capture.Last = "ink width $width px at scale $scale, bounds $b"
        if (!$expected) {
            $sample = SummarizeThemePixels $strip.Pixels
            return $sample.Max - $sample.Min -lt 24 # Allow backdrop noise.
        }
        [Math]::Abs($width - 3 * $scale) -le 1 -and $ink -ne $strip.Pixels[$rect.Width - 1] -and
            (!(WindowsHighContrastEnabled) -or $ink -eq [Drawing.SystemColors]::ControlText.ToArgb())
    })
}

# Compare glyphs against their immediate background, inside button borders and focus visuals.
function HeaderContrast($bounds, $from, $width) {
    $rect = NewScreenRect ($bounds.Left + $from * $scale) (($bounds.Top + $bounds.Bottom) / 2 - 6 * $scale) ($width * $scale) (12 * $scale)
    $sample = MeasureThemeRegion $hwnd $rect
    if (!$sample.Owned) { throw $sample.Reason }
    $sample.Max - $sample.Min
}

function CheckMachineColors($mode) {
    $colors = if (WindowsHighContrastEnabled) {
        @{ extra=[Drawing.SystemColors]::WindowText.ToArgb(); offline=[Drawing.SystemColors]::WindowText.ToArgb() }
    } elseif ($mode -eq 'Dark') {
        @{ extra=0xFFFCE100; offline=0xFFFF99A4 }
    } else {
        @{ extra=0xFF9D5D00; offline=0xFFC42B1C }
    }
    foreach ($machine in $colors.Keys) {
        $header = FindId "MachineGroupHeader-core-$machine"
        $b = (FindId StateLabel $header).Current.BoundingRectangle
        [void](WaitFor "$mode semantic status text on $machine" {
            $sample = ReadOwnedWindowPixels $hwnd (NewScreenRect $b.Left $b.Top $b.Width $b.Height)
            $sample.Owned -and $sample.Pixels -contains $colors[$machine]
        })
        $bounds = $header.Current.BoundingRectangle
        if ((HeaderContrast $bounds 5 12) -gt 24) { throw "Unexpected empty disclosure on $machine" }
        $badge = ReadOwnedWindowPixels $hwnd (NewScreenRect ($bounds.Left + 32 * $scale) ($bounds.Top + 16 * $scale) (8 * $scale) (8 * $scale))
        if (!$badge.Owned -or $badge.Pixels -notcontains $colors[$machine]) { throw "Missing $mode health badge on $machine" }
    }
    $local = FindId MachineGroupHeader-core-local
    if ((HeaderContrast $local.Current.BoundingRectangle 5 12) -lt 35 -or
        (HeaderContrast $local.Current.BoundingRectangle 24 16) -lt 50 -or
        (HeaderContrast (FindId MachineGroupHeader-core-studio).Current.BoundingRectangle 24 16) -lt 50 -or
        (HeaderContrast (FindId MachineBackstage-core-local).Current.BoundingRectangle 10 14) -lt 50) {
        throw "Missing disclosure or resting Backstage count in $mode"
    }
    CheckActiveMark (SpaceItem core-local Work) $true
}

# Keep resting-state probes clear of a parked pointer. Move only the fixture, never the pointer.
function WithMachineHeaders([scriptblock]$test) {
    WithTopMostOnScreen $hwnd {
        $pt = [Drawing.Point]::Empty
        $browser = (FindId MachineBrowser).Current.BoundingRectangle
        if ([PorchlightSmoke.ScreenPixels]::GetCursorPos([ref]$pt) -and $browser.Contains($pt.X, $pt.Y)) {
            $area = [Windows.Forms.Screen]::FromHandle($hwnd).WorkingArea
            $window = SaveWindowRect $hwnd
            $x = if ($pt.X - $area.Left -gt $browser.Width + 16 * $scale) { $area.Left } else { $pt.X + 1 }
            if (![PorchlightSmoke.ScreenPixels]::SetWindowPos($hwnd, [intptr]::Zero, $x, $window.Y, 0, 0, 0x15)) {
                throw 'Could not move the fixture sidebar away from the pointer'
            }
        }
        & $test
    }
}

function WaitForHover($bounds, $description) {
    Write-Host "Hover $description without clicking."
    [void](WaitFor "pointer over $description" {
        $pt = [Drawing.Point]::Empty
        [PorchlightSmoke.ScreenPixels]::GetCursorPos([ref]$pt) -and $bounds.Contains($pt.X, $pt.Y)
    })
}

function CheckHeaderAction($machine, $previousTabStop) {
    $header = FindId "MachineGroupHeader-$machine"
    $name = (FindId MachineName $header).Current.BoundingRectangle
    $stack = FindId "MachineBackstage-$machine" $header
    $label = FindId StateLabel $header
    $action = if ($label) { FindId "RefreshMachine-$machine" $header } else { FindId CreateSpaceButton $header }
    $button = $action.Current.BoundingRectangle
    if (!$action -or [Math]::Abs($header.Current.BoundingRectangle.Right - $button.Right - 4 * $scale) -gt 1 -or
        [Math]::Abs($button.Width - 20 * $scale) -gt 1 -or [Math]::Abs($button.Height - 20 * $scale) -gt 1) {
        throw "Expected a reserved 20 DIP trailing action on ${machine}: $button"
    }
    if ($label) {
        $status = $label.Current.Name
        $slot = $label.Current.BoundingRectangle
        if ($slot.Right -ne $button.Right -or (HeaderContrast $slot 2 30) -lt 40) {
            throw "Expected status and reconnect in the same trailing slot: $slot, $button"
        }
    } else {
        $live = $stack.Current.BoundingRectangle
        CheckDeck $stack Machine 1
        if ([Math]::Abs($live.Top + $live.Bottom - $name.Top - $name.Bottom) -gt 2 -or
            [Math]::Abs($live.Left - $name.Right - 5 * $scale) -gt 1 -or $live.Right -gt $button.Left -or
            (HeaderContrast $button 4 12) -gt 24) { throw "Expected inline Backstage and hidden +: $name, $live, $button" }
        CheckDeckFan $stack $false
    }

    function Revealed {
        if ((HeaderContrast $button 4 12) -lt 50 -or !$name.Equals((FindId MachineName $header).Current.BoundingRectangle)) { return }
        if ($label) {
            $label.Current.Name -ceq $status -and $slot.Equals($label.Current.BoundingRectangle) -and (HeaderContrast $slot 2 30) -lt 24
        } else {
            $live.Equals($stack.Current.BoundingRectangle)
        }
    }
    if ($CheckMachineHover) {
        WaitForHover $name "the name on $($header.Current.Name)"
        [void](WaitFor 'header hover reveals the action without shifting the name' { Revealed })
        if ($stack) {
            CheckDeckFan $stack $false
            WaitForHover $live 'the Backstage deck'
            CheckDeckFan $stack $true
        }
        WaitForHover $button $action.Current.Name
        [void](WaitFor 'action remains visible under the pointer' { Revealed })
        if ($stack) { CheckDeckFan $stack $false }
        if (WindowsHighContrastEnabled) {
            [void](WaitFor 'native High Contrast hover outline' {
                $edge = ReadOwnedWindowPixels $hwnd (NewScreenRect ($button.Left + 6 * $scale) $button.Top (8 * $scale) (2 * $scale))
                $edge.Owned -and $edge.Pixels -contains [Drawing.SystemColors]::Highlight.ToArgb()
            })
        }
        WaitForHover (FindId TerminalArea).Current.BoundingRectangle 'the terminal area'
    }
    if ($CheckFocus) {
        # UIA SetFocus alone can give the toggle programmatic rather than keyboard focus.
        $previous = FindId $previousTabStop
        $previous.SetFocus()
        [void](WaitFor "focus before $machine" { $previous.Current.HasKeyboardFocus })
        SendFixtureKey $root Tab
        [void](WaitFor "Tab to $machine header reveals the action without moving the identity" {
            $header.Current.HasKeyboardFocus -and (Revealed)
        })
        if ($stack) {
            CheckDeckFan $stack $false
            SendFixtureKey $root Tab
            [void](WaitFor 'Tab to Backstage keeps Create space visible' { $stack.Current.HasKeyboardFocus -and (Revealed) })
            CheckDeckFan $stack $true
            $edge = MeasureThemeRegion $hwnd (NewScreenRect ($live.Left + 8 * $scale) $live.Top (16 * $scale) (4 * $scale))
            if (!$edge.Owned -or $edge.Max - $edge.Min -lt 50) { throw 'Missing keyboard focus outline on Backstage' }
        }
        SendFixtureKey $root Tab
        [void](WaitFor "visible $($action.Current.Name) with keyboard focus outline" {
            if (!$action.Current.HasKeyboardFocus -or !(Revealed)) { return }
            $edge = MeasureThemeRegion $hwnd (NewScreenRect ($button.Left + 6 * $scale) ($button.Top - 2 * $scale) (8 * $scale) (6 * $scale))
            $edge.Owned -and $edge.Max - $edge.Min -gt 50
        })
        if ($stack) { CheckDeckFan $stack $false }
        if ($label) { CheckOfflineRetry $machine -Keyboard }
        (FindId SettingsButton).SetFocus()
    }
    if ($label) {
        [void](WaitFor "unchanged $status restored on blur" {
            (IsExpanded $machine) -and (StatusHidden) -and $label.Current.Name -ceq $status -and (HeaderContrast $slot 2 30) -gt 40
        })
    }
}

Invoke-SmokeFixture -Instant -BeforeConnect {
    ResizeFixtureInDips 920 680
    $state.supportsRun = $true
    $state.extraMachines = @(@{ id='core-offline'; name='offline'; state='unreachable' })
    # Live children whose origin spaces are gone belong to the machine, not a space.
    $state.extraTargets = @{
        t99 = @{ address='t99'; state='finished'; labels=@{'porchlight.space'='removed'} }
        'core-studio/t99' = @{ address='studio/t99'; state='finished'; labels=@{'porchlight.space'='removed'} }
        t85 = @{ address='t85'; name='helper'; state='live'; parent='t99' }
        'core-studio/t85' = @{ address='studio/t85'; name='worker'; state='live'; parent='core-studio/t99' }
    }
} -Test {
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    $settings = OpenSettings
    foreach ($mode in 'Dark','Light','Dark') {
        SelectColorMode $settings $mode
        WithMachineHeaders { CheckMachineColors $mode }
    }
    CloseSettings $settings
    ActivateFixtureWindow
    WithMachineHeaders {
        $local = FindId MachineGroupHeader-core-local
        CheckHeaderAction core-local SpacesMode
        CheckHeaderAction core-extra Space-core-local/sp1
        CheckHeaderAction core-offline RefreshMachine-core-extra
        CheckActiveMark $local $false
        $toggleHeader = $local.GetCurrentPattern([TogglePattern]::Pattern)
        $toggleHeader.Toggle()
        [void](WaitFor 'collapsed active Local' { !(IsExpanded core-local) -and !(FindId Spaces-core-local) })
        CheckActiveMark $local $true
        $toggleHeader.Toggle()
        [void](WaitFor 'expanded Local' { IsExpanded core-local })
        CheckActiveMark $local $false
        CheckActiveMark (SpaceItem core-local Work) $true

        SelectSpace core-studio Work $remoteWork core-studio/t74
        ExpandGroup core-studio $false
        $studio = FindId MachineGroupHeader-core-studio
        # WinUI may focus the disclosure on collapse. Measure the mark without the keyboard focus outline.
        (FindId SettingsButton).SetFocus()
        CheckActiveMark $studio $true
        SelectSpace core-local Work $localWork ($startupTerminal ?? 't74')
        CheckActiveMark $studio $false
        if (IsExpanded core-studio) { throw 'Moving selection reopened studio' }
        # Compare the same Backstage stack before and after a fixture-controlled rename.
        CheckHeaderAction core-studio RefreshMachine-core-offline
        $shortName = (FindId MachineName $studio).Current.BoundingRectangle
        if ($shortName.Width -gt 40 * $scale) { throw "Backstage does not hug the short studio name: $shortName" }
        $shortStack = (FindId MachineBackstage-core-studio $studio).Current.BoundingRectangle
        $reserved = (SpaceButton core-studio studio).Current.BoundingRectangle
        SendMachineEdit rename core-studio -Name production-eu-west-long-machine
        [void](WaitFor 'long remote name' { $studio.Current.Name -ceq 'production-eu-west-long-machine, connected' })
        CheckHeaderAction core-studio RefreshMachine-core-offline
        $longStack = (FindId MachineBackstage-core-studio $studio).Current.BoundingRectangle
        $button = (SpaceButton core-studio production-eu-west-long-machine).Current.BoundingRectangle
        # At 14 DIP this fixture's ellipsized name occupies 127 DIP. Pin the text edge rather than
        # treating the fractional glyph left over before the 6-DIP action gutter as extra padding.
        $longName = (FindId MachineName $studio).Current.BoundingRectangle
        if (!$reserved.Equals($button) -or $longName.Left -ne $shortName.Left -or
            [Math]::Abs($longName.Width - 127 * $scale) -gt 1 -or $longStack.Width -ne $shortStack.Width -or
            $button.Left - $longStack.Right -lt 6 * $scale - 1) {
            throw "Expected trimmed name $longName beside Backstage $longStack before reserved action $button"
        }
        (Pattern MachineBackstage-core-studio ([InvokePattern]::Pattern)).Invoke()
        [void](WaitFor 'machine picker without expanding studio' { (FindId BackstageSearch) -and !(IsExpanded core-studio) })
    }
}

# A read-only gateway can still publish a layout warning and live tabs.
Invoke-SmokeFixture -BeforeConnect {
    $state.noKill = $true
    $state.layouts = [hashtable]::Synchronized(@{})
    $state.unsupportedStudioLayout = $true
} -Test {
    CheckCreateBlocked
    $tab = FindId TerminalTab-tab/core-local/t74
    if (!$tab) { throw 'Missing local tab' }
    CheckUnavailable $tab.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Button))
    $warning = 'studio: space layout uses an unsupported version. Update Porchlight to save changes.'
    [void](WaitFor 'adapter layout warning' { (FindId LayoutStatus).Current.Name -ceq $warning })
    $toolsRow = FindId Space-core-local/sp4
    if ($CheckFocus) { $toolsRow.SetFocus() }
    SendCatalogEdit update-folders
    [void](WaitFor 'sticky layout warning across a space rename' {
        (FindId Space-core-local/sp4).Current.Name -ceq 'Renamed Tools' -and (FindId LayoutStatus).Current.Name -ceq $warning
    })
    if (![Automation]::Compare($toolsRow, (FindId Space-core-local/sp4)) -or ($CheckFocus -and !$toolsRow.Current.HasKeyboardFocus)) {
        throw 'Space rename replaced the row or lost keyboard focus'
    }
    CheckScope core-local Work $localWork $startupTerminal
    CheckProgramTab $tab
}

$extraMachines = @(
    @{ id='core-dialing';  name='dialing';  wire='connecting';   expectedState='connecting'; settled='connected' }
    @{ id='core-outdated'; name='outdated'; wire='needs_update'; expectedState='needs update' }
    @{ id='core-offline';  name='offline';  wire='unreachable';  expectedState='unreachable' }
    @{ id='core-missing';  name='missing';  wire='connecting';   expectedState='connecting'; settled='unavailable' }
)

function ExtraRoutes([switch]$settled) {
    foreach ($m in $extraMachines) {
        $wire = if ($settled -and $m.settled) { $m.settled } else { $m.wire }
        @{ id=$m.id; name=$m.name; state=$wire }
    }
}

Invoke-SmokeFixture -BeforeConnect {
    $state.supportsRun = $true
    $state.layouts = [hashtable]::Synchronized(@{})
    $state.extraMachines = @(ExtraRoutes | ForEach-Object { [hashtable]::Synchronized($_) })
} -Test {
    CheckNoAttachButtons; CheckLocalOrder
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    $ringCondition = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ProgressBar)
    $machineHeaders = @(
        @{ id='core-local';  name=$localHostName; expectedState='connected' }
        @{ id='core-studio'; name='studio'; expectedState='connected' }
        @{ id='core-extra';  name='extra';  expectedState='needs login' }
    ) + $extraMachines
    $nameLeft = $null
    foreach ($m in $machineHeaders) {
        if (!(IsExpanded $m.id)) { throw "Machine $($m.id) must start expanded" }
        $group = WaitFor "MachineGroup-$($m.id)" { FindId "MachineGroup-$($m.id)" }
        $expectedAccessible = "$($m.name), $($m.expectedState)"
        if ($group.Current.Name -cne $expectedAccessible) {
            throw "Unexpected accessible machine header for $($m.id): '$($group.Current.Name)' (expected '$expectedAccessible')"
        }
        $group.GetCurrentPattern([ScrollItemPattern]::Pattern).ScrollIntoView()
        $connected = $m.expectedState -ceq 'connected'
        $connecting = $m.expectedState -ceq 'connecting'
        $label = FindId StateLabel $group
        $create = SpaceButton $m.id $m.name
        if ($connected) {
            if (!$create.Current.IsEnabled) { throw "Missing create action on $($m.id)" }
            if ($label) { throw "Connected machine $($m.id) should not have a state caption" }
        } else {
            if (!$label -or $label.Current.Name -cne $m.expectedState) {
                throw "Missing or wrong state caption for $($m.id): '$($label.Current.Name)'"
            }
            CheckUnavailable $create # non-connected: no launch armed in the peer
        }
        $machineName = WaitFor "visible MachineName for $($m.id)" {
            $n = FindId MachineName $group
            if ($n -and !$n.Current.IsOffscreen -and !$n.Current.BoundingRectangle.IsEmpty) { $n }
        }
        if ($null -eq $nameLeft) { $nameLeft = $machineName.Current.BoundingRectangle.Left }
        elseif ([Math]::Abs($machineName.Current.BoundingRectangle.Left - $nameLeft) -gt 1) {
            throw "MachineName horizontal shift on $($m.id): $($machineName.Current.BoundingRectangle.Left) vs $nameLeft"
        }
        CheckMachineHeader $group $m $scale
        $ring = $group.FindFirst('Descendants', $ringCondition)
        if ($connecting) {
            if (!$ring -or $ring.Current.IsOffscreen) { throw "Connecting machine $($m.id) must show native ProgressRing" }
            $bounds = $ring.Current.BoundingRectangle
            if ([Math]::Abs($bounds.Left - $group.Current.BoundingRectangle.Left - 24 * $scale) -gt 2 -or
                [Math]::Abs($bounds.Width / $scale - 16) -gt 1 -or [Math]::Abs($bounds.Height / $scale - 16) -gt 1) {
                throw "ProgressRing must be 16x16 DIPs, got $([Math]::Round($bounds.Width / $scale, 1))x$([Math]::Round($bounds.Height / $scale, 1))"
            }
        } elseif ($ring) {
            throw "Non-connecting machine $($m.id) must not expose a ProgressRing"
        }
    }
    (Pattern 'MachineGroup-core-local' ([ScrollItemPattern]::Pattern)).ScrollIntoView()
    ExpandGroup core-extra $false
    $dialing = FindId MachineGroup-core-dialing
    $missing = FindId MachineGroup-core-missing
    if ($CheckFocus) { (FindId SettingsButton).SetFocus() }
    # Only the next machine.list can observe this change. Neither route has a live terminal.
    foreach ($route in ExtraRoutes -settled) {
        ($state.extraMachines | Where-Object id -CEQ $route.id).state = $route.state
    }
    [void](WaitFor 'dialing connected with its saved space, missing unavailable' {
        $dialing.Current.Name -ceq 'dialing, connected' -and (SpaceItem core-dialing 'Saved on dialing') -and
            $missing.Current.Name -ceq 'missing, unavailable'
    })
    if ((FindId StateLabel $dialing) -or !(SpaceButton core-dialing dialing).Current.IsEnabled -or
        (FindId StateLabel $missing).Current.Name -cne 'unavailable' -or
        $dialing.FindFirst('Descendants', $ringCondition) -or $missing.FindFirst('Descendants', $ringCondition)) {
        throw 'Settled routes must clear their rings and show the corresponding caption and controls'
    }
    CheckUnavailable (SpaceButton core-missing missing)
    CheckScope core-local Work $localWork $startupTerminal
    if (IsExpanded core-extra) { throw 'Machine refresh reset expansion' }
    if ($CheckFocus -and !(FindId SettingsButton).Current.HasKeyboardFocus) { throw 'Machine refresh moved keyboard focus' }
    # UIA requests focus before Invoke. Check the focused control across the live update, not that gesture.
    CheckOfflineRetry core-missing
    StartReconnect core-extra -Dial
    if ($CheckFocus) { (FindId SettingsButton).SetFocus() }
    SendCatalogEdit connect-retry
    [void](WaitFor 'recovered extra with creation enabled and disclosure still closed' {
        (FindId MachineGroup-core-extra).Current.Name -ceq 'extra, connected' -and !(FindId RefreshMachine-core-extra) -and
            (SpaceButton core-extra extra).Current.IsEnabled -and !(IsExpanded core-extra)
    })
    if ($CheckFocus -and !(FindId SettingsButton).Current.HasKeyboardFocus) { throw 'Recovery moved keyboard focus' }
    CheckScope core-local Work $localWork $startupTerminal

    foreach ($expanded in $false,$true) {
        ExpandGroup core-studio $expanded; CheckScope core-local Work $localWork $startupTerminal
    }

    SelectSpace core-studio Work $remoteWork core-studio/t74
    CommitTerminal $remoteWork core-studio/t76
    # The local startup choice is independent of studio's t76. Browse left no remembered tab.
    SelectSpace core-local Work $localWork ($startupTerminal ?? 't74')
    if ($startupTerminal -ceq 't76') { CommitTerminal $localWork t74 }
    $localWork.t74 = 't74 · Git Changes'; $localWork.t73 = 't73 · new sibling'
    SendCatalogEdit insert -NoWait
    CheckScope core-local Work $localWork t74 # Inserted t73 and renamed t74; no new terminal view.
    $strip = FindId TerminalTabs
    $saved = (Find-TerminalItem $strip $viewer.Id $localWork.t74).Current.BoundingRectangle
    $unplaced = (Find-TerminalItem $strip $viewer.Id $localWork.t73).Current.BoundingRectangle
    if ($saved.Left -ge $unplaced.Left) { throw 'Saved t74 must precede label-only t73' }
    if (IsExpanded core-extra) { throw 'Catalog update reset machine expansion' }
    CheckLocalOrder
    CommitTerminal $localWork t76
    CommitTerminal $localWork t74
    CheckNoAttachButtons

    # Remember non-first tabs independently, including two cores with identical sp1/t74/t76 IDs.
    SelectSpace core-local Tools $tools t77
    CommitTerminal $tools t78
    SelectSpace core-local Work $localWork t74 -focusSettings:$CheckFocus
    SelectSpace core-local Tools $tools t78
    SelectSpace core-local Archive @{} # Hide the terminal view without detaching or attaching a neighbor.
    SelectSpace core-studio Work $remoteWork core-studio/t76
    SelectSpace core-local Work $localWork t74
    CommitTerminal $localWork t76
    SelectSpace core-studio Work $remoteWork core-studio/t76 # Same terminal ID, different terminal view/route.

    SendCatalogEdit finish-hidden -NoWait
    CheckScope core-studio 'Renamed Work' $remoteWork core-studio/t76 # Same terminal view through the sidebar rename.
    [void](WaitFor 'retirement of the hidden local twin' { !$state.roots.t76 -and $state.roots['core-studio/t76'] })
    # Drop finished t76 and use the first saved tab, t74 (not the label-only t73).
    $localWork.Remove('t76'); $localWork.t74 = 't74 · pwsh'
    SelectSpace core-local Work $localWork t74
    SelectSpace core-studio 'Renamed Work' $remoteWork core-studio/t76
    CommitTerminal $remoteWork core-studio/t74

    # Ack first: local t73 already exists in sp1 and a different studio tab appears in sp1.
    # Neither is the returned studio/t73; do not even detach the current terminal view yet.
    ClickCreate core-studio t73 '/work/sibling' sp1 -ackFirst
    $remoteWork['core-studio/t83'] = 'studio/t83 · other shell'
    CheckLateCreate $remoteWork core-studio/t74

    # Choose another tab before the exact event. Its arrival must refresh the strip but never close t76.
    $label = $remoteWork['core-studio/t76']
    $pick = Find-TerminalItem (FindId TerminalTabs) $viewer.Id $label
    AuthorizeAttach core-studio/t76
    $pick.GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    CheckTabsAndPane $remoteWork core-studio/t76
    CheckCreateBlocked # The new selection revokes the handoff, not the outstanding launch.
    if ($CheckFocus) {
        $settings = FindId SettingsButton; $settings.SetFocus()
        [void](WaitFor 'Settings focus before late confirmation' { $settings.Current.HasKeyboardFocus })
    }
    SendCatalogEdit confirm-after-navigation -NoWait
    # Fence on the launch completing, not just the earlier UI selection of t76.
    [void](WaitFor 'creation unblocked after the exact event' { (SpaceButton core-local $localHostName).Current.IsEnabled })
    $remoteWork['core-studio/t73'] = 'studio/t73 · fixture shell'
    CheckScope core-studio 'Renamed Work' $remoteWork core-studio/t76
    $strip = FindId TerminalTabs
    # Clipped WinUI headers can have empty bounds. Check their actual strip order, not coordinates.
    $order = $strip.FindAll('Descendants', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::TabItem)) |
        ForEach-Object { $_.Current.AutomationId }
    if (($order -join ',') -cne 'TerminalTab-tab/core-studio/t74,TerminalTab-tab/core-studio/t76,TerminalTab-tab/core-studio/t83,TerminalTab-tab/core-studio/t73') {
        throw "New shell did not append after the unplaced tab: $($order -join ', ')"
    }
    if ($CheckFocus -and !$settings.Current.HasKeyboardFocus) { throw 'Late create took focus from Settings' }

    # Event first: a new sidebar space can appear before the run acknowledgement, without selecting it.
    $localDraft = @{ t81='t81 · fixture shell' }
    ClickCreate core-local t81 'C:/fixture/Local Draft'
    [void](WaitFor 'local space named for its first terminal cwd' { SpaceItem core-local 'Local Draft' })
    CheckScope core-studio 'Renamed Work' $remoteWork core-studio/t76
    SendCatalogEdit confirm-create -NoWait
    CheckScope core-local 'Local Draft' $localDraft t81

    # Event first, late ack, no navigation: add a tab without reopening its collapsed machine.
    ExpandGroup core-local $false
    ClickCreate core-local t82 'C:/fixture/second pane' $state.runSpace
    $localDraft.t82 = 't82 · fixture shell'
    CheckLateCreate $localDraft t81
    SendCatalogEdit confirm-create -NoWait
    CheckTabsAndPane $localDraft t82
    if (IsExpanded core-local) { throw 'Adding a tab reopened its collapsed machine' }
    ExpandGroup core-local $true

    # A background first-tab exit renames the space without disturbing its second tab.
    SendCatalogEdit finish-terminal t81
    $localDraft.Remove('t81')
    CheckScope core-local 'second pane' $localDraft t82

    # Click the collapsed studio header while the local twin is active. Only studio/t82 may attach.
    ExpandGroup core-studio $false
    ClickCreate core-studio t82 '/work/Studio Draft'
    CheckScope core-local 'second pane' $localDraft t82
    if (IsExpanded core-studio) { throw 'Invoking Create space toggled the machine before confirmation' }
    SendCatalogEdit confirm-create -NoWait
    CheckScope core-studio 'Studio Draft' @{'core-studio/t82'='studio/t82 · fixture shell'} core-studio/t82
    if (!(IsExpanded core-studio) -or (SpaceItem core-local 'Studio Draft') -or (SpaceItem core-studio 'second pane')) {
        throw 'Created spaces must appear only under their own expanded machine'
    }
    # The destination is the last studio tab remembered here, not its first tab or Local's twin.
    ExpandGroup core-studio $false
    (Pattern AgentsMode ([SelectionItemPattern]::Pattern)).Select()
    AuthorizeAttach core-studio/t76
    SendCatalogEdit stream-end core-studio/t82 @{reason='exited'; exit_code=0}
    SendCatalogEdit finish-terminal core-studio/t82
    CheckTabsAndPane $remoteWork core-studio/t76
    if (!(Pattern AgentsMode ([SelectionItemPattern]::Pattern)).Current.IsSelected) { throw 'Exit switched sidebar modes' }
    (Pattern SpacesMode ([SelectionItemPattern]::Pattern)).Select()
    if (IsExpanded core-studio) { throw 'Exit expanded the collapsed machine' }
    ExpandGroup core-studio $true
    CheckScope core-studio 'Renamed Work' $remoteWork core-studio/t76
    if (SpaceItem core-studio 'Studio Draft') { throw 'Studio Draft was not removed' }
}

function CheckGroupOrder($expected) {
    $groups = (FindId MachineBrowser).FindAll('Descendants', [Condition]::TrueCondition) |
        ForEach-Object { $_.Current.AutomationId } | Where-Object { $_ -like 'MachineGroup-*' }
    if (($groups -join ',') -cne $expected) { throw "Wrong machine order: $($groups -join ',')" }
}

function EmptyTerminalArea {
    $strip = FindId TerminalTabs
    $strip -and !$strip.Current.IsEnabled -and !(FindId AddButton $strip) -and
        !$strip.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::TabItem)) -and
        (PaneMatches $null '')
}

# Keep one route connecting so silent drops are observed on the 1s cadence, inside the UIA deadline.
$Startup = 'Default'
Invoke-SmokeFixture -BeforeConnect {
    $state.extraMachines = @(@{id='core-dialing'; name='dialing'; state='connecting'})
} -Test {
    ExpandGroup core-extra $false
    $studio = WaitFor 'unrelated studio row' { SpaceItem core-studio Work }
    if ($CheckFocus) {
        $studio.SetFocus()
        [void](WaitFor 'keyboard focus on studio before adding lab' { $studio.Current.HasKeyboardFocus })
    }
    $layout = @{ version=1; value=@{ schema=1; spaces=@(
        @{ id='first'; folder='/First'; terminals=@('t1') }
        @{ id='second'; folder='/Second'; terminals=@('t2','t3') }
    ) } }
    $records = foreach ($id in 't1','t2','t3') { @{ address=$id; name="shell $id"; state='live' } }
    SendMachineEdit add core-lab -Name lab -Terminals $records -Layout $layout
    [void](WaitFor 'added machine with both saved spaces' {
        (FindId MachineGroup-core-lab).Current.Name -ceq 'lab, connected' -and (SpaceItem core-lab First) -and (SpaceItem core-lab Second)
    })
    CheckScope core-local Work $localWork t74
    CheckGroupOrder 'MachineGroup-core-local,MachineGroup-core-dialing,MachineGroup-core-extra,MachineGroup-core-lab,MachineGroup-core-studio'
    if (IsExpanded core-extra) { throw 'Adding lab expanded extra' }
    if ($CheckFocus -and !$studio.Current.HasKeyboardFocus) { throw 'Adding lab moved focus out of studio' }

    $second = @{ 'core-lab/t2'='lab/t2 · shell t2'; 'core-lab/t3'='lab/t3 · shell t3' }
    SelectSpace core-lab Second $second core-lab/t2
    CommitTerminal $second core-lab/t3
    foreach ($stateName in 'unreachable','needs_login') {
        SendMachineEdit drop core-lab -Status $stateName
        $caption = $stateName.Replace('_',' ')
        [void](WaitFor "lab $caption with no live tabs or terminal views" {
            (FindId MachineGroup-core-lab).Current.Name -ceq "lab, $caption" -and !(FindId Spaces-core-lab) -and
                !$state.roots['core-lab/t2'] -and !$state.roots['core-lab/t3'] -and (EmptyTerminalArea)
        })
        $action = if ($stateName -eq 'needs_login') { 'hc machine login lab' } else { 'hc machine ls' }
        $status = (FindId Status).Current.Name
        if ((StatusHidden) -or $status -notlike "*$action*" -or $status -match 'reopen Porchlight|Detached\.') {
            throw "Expected $action after $stateName, got '$status'"
        }
        $toggle.Toggle()
        [void](WaitFor 'same offline guidance with sidebar hidden' { (FindId PaneStatus).Current.Name -ceq $status })
        $toggle.Toggle()
        [void](WaitFor 'offline guidance returns to the sidebar' { (FindId Status).Current.Name -ceq $status -and !(FindId PaneStatus) })
        if ($stateName -eq 'needs_login') {
            StartReconnect core-lab
            SendCatalogEdit refuse-reconnect
            [void](WaitFor 'safe reconnect refusal without opening another pane' {
                (FindId Status).Current.Name -ceq 'Could not confirm the reconnect request. Check the machine and try again.' -and
                    (FindId RefreshMachine-core-lab).Current.IsEnabled -and (EmptyTerminalArea)
            })
        }
        StartReconnect core-lab -Dial
        AuthorizeAttach core-lab/t3
        SendCatalogEdit connect-retry
        CheckScope core-lab Second $second core-lab/t3
        [void](WaitForTerminalText PaneHost $root 'Fixture core-lab/t3')
        if ($state.roots['core-lab/t3'].colors -cne $state.roots.t74.colors) { throw 'Renewed view lost its colors' }
    }

    # A recovery in the background must not reselect, attach, or move typing focus.
    ExpandGroup core-lab $false
    SendMachineEdit drop core-lab -Status needs_login
    [void](WaitFor 'lab offline again' { !$state.roots['core-lab/t3'] -and (EmptyTerminalArea) })
    # Keep the disclosure's keyboard focus outline out of the active-mark sample.
    (FindId SettingsButton).SetFocus()
    WithTopMostOnScreen $hwnd {
        $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
        CheckActiveMark (FindId MachineGroupHeader-core-lab) $false
    }
    SelectSpace core-local Work $localWork t74
    SendMachineEdit reconnect core-lab
    [void](WaitFor 'lab reconnected without opening its disclosure' { (FindId MachineGroup-core-lab).Current.Name -ceq 'lab, connected' })
    if (IsExpanded core-lab) { throw 'Dropping and reconnecting lab reset its collapse choice' }
    CheckScope core-local Work $localWork t74
    if ($CheckFocus) { CheckTerminalFocus t74 }
    ExpandGroup core-lab $true
    [void](WaitFor 'saved lab spaces restored after reconnect' { SpaceItem core-lab Second })
    if (IsExpanded core-extra) { throw 'Reconnecting lab expanded extra' }

    # Reordering and removing a group above the focused row must not reinsert that row.
    if ($CheckFocus) {
        $studio.SetFocus()
        [void](WaitFor 'keyboard focus on studio before renaming lab' { $studio.Current.HasKeyboardFocus })
    }
    SendMachineEdit rename core-lab -Name build
    [void](WaitFor 'unselected lab renamed' { (FindId MachineGroup-core-lab).Current.Name -ceq 'build, connected' })
    if ($CheckFocus -and !$studio.Current.HasKeyboardFocus) { throw 'Renaming lab moved focus out of studio' }
    SendMachineEdit remove core-lab
    [void](WaitFor 'unselected lab removed' { !(FindId MachineGroup-core-lab) })
    CheckScope core-local Work $localWork t74
    if ($CheckFocus -and !$studio.Current.HasKeyboardFocus) { throw 'Removing lab moved focus out of studio' }
    if (IsExpanded core-extra) { throw 'Removing lab expanded extra' }

    # The last group stays last. Its own focused row must stay in the visual tree.
    SendMachineEdit rename core-studio -Name workshop
    [void](WaitFor 'studio renamed in place' { (FindId MachineGroup-core-studio).Current.Name -ceq 'workshop, connected' })
    if (![Automation]::Compare($studio, (SpaceItem core-studio Work))) { throw 'In-place rename replaced the space row' }
    if ($CheckFocus -and !$studio.Current.HasKeyboardFocus) { throw 'In-place rename lost focus inside the renamed group' }
    $remoteWork = @{ 'core-studio/t74'='workshop/t74 · remote twin'; 'core-studio/t76'='workshop/t76 · remote sibling' }
    SelectSpace core-studio Work $remoteWork core-studio/t74
    CommitTerminal $remoteWork core-studio/t76
    $pane = (WaitForTerminalText PaneHost $root 'Fixture core-studio/t76').DocumentRange.GetEnclosingElement()
    if ($CheckFocus) { FocusFixturePane core-studio/t76 }
    SendMachineEdit rename core-studio -Name atlas
    $renamed = @{ 'core-studio/t74'='atlas/t74 · remote twin'; 'core-studio/t76'='atlas/t76 · remote sibling' }
    CheckScope core-studio Work $renamed core-studio/t76
    CheckGroupOrder 'MachineGroup-core-local,MachineGroup-core-studio,MachineGroup-core-dialing,MachineGroup-core-extra'
    if ((FindId MachineGroup-core-studio).Current.Name -cne 'atlas, connected' -or (IsExpanded core-extra)) {
        throw 'Renaming studio did not update its header in place or changed unrelated expansion'
    }
    $current = (WaitForTerminalText PaneHost $root 'Fixture core-studio/t76').DocumentRange.GetEnclosingElement()
    if (![Automation]::Compare($pane, $current)) { throw 'Rename replaced the mounted terminal view' }
    if ($CheckFocus) { CheckTerminalFocus core-studio/t76 }
    CommitTerminal $renamed core-studio/t74 # Warm sibling must still have its original channel.
    SendMachineEdit remove core-studio
    [void](WaitFor 'selected machine removed, both terminal views retired and no stale selection or notice' {
        !(FindId MachineGroup-core-studio) -and !$state.roots['core-studio/t74'] -and !$state.roots['core-studio/t76'] -and
            (EmptyTerminalArea) -and (StatusHidden) -and !(SpacePattern core-local Work).Current.IsSelected
    })
    if (IsExpanded core-extra) { throw 'Removing studio expanded extra' }
    SelectSpace core-local Work $localWork t74

    # The selected terminal session is still live but now belongs in Backstage, not on the strip.
    $state.roots.t74.expectDetach = $true
    SendAgentEvent restarted t74 @{address='t74'; state='live'; parent='t76'}
    [void](WaitFor 'connected disown clears selection and reports the detach' {
        !$state.roots.t74 -and (TabsMatch @($localWork.t76) '') -and (PaneMatches $null '') -and
            (FindId SpaceBackstage).Current.Name -ceq 'Space Backstage, 1' -and (FindId Status).Current.Name -ceq 'Detached.'
    })
}
