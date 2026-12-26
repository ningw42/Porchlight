using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/BackstageDeck.ps1"
. "$PSScriptRoot/../fixture/SettingsWindow.ps1"

function CheckTyping($route) {
    if (!$CheckFocus) { return }
    CheckTerminalFocus $route
    $state.roots[$route].expectInputByte = 13
    SendFixtureKey $root Enter
    [void](WaitFor 'first key on the same terminal channel' { $null -eq $state.roots[$route].expectInputByte })
}

function VisibleBadge {
    (FindId AgentsMode).FindAll('Descendants', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Text)) |
        Where-Object { $_.Current.Name -match '^\d+$' -and !$_.Current.IsOffscreen -and !$_.Current.BoundingRectangle.IsEmpty }
}

function CheckSwitcherLayout([AutomationElement]$row, [int]$count, [double]$scale) {
    $rowBounds = $row.Current.BoundingRectangle
    $switcher = (FindId SidebarMode).Current.BoundingRectangle
    $spaces = FindId SpacesMode; $agents = FindId AgentsMode
    $spacesBounds = $spaces.Current.BoundingRectangle; $agentsBounds = $agents.Current.BoundingRectangle
    $gap = $agentsBounds.Left - $spacesBounds.Right
    # WinUI rounds the 1-DIP gap to physical pixels; UIA edge quantization can shift it by one more pixel.
    $minGap = [Math]::Max(0, [Math]::Floor($scale) - 1)
    $maxGap = [Math]::Ceiling($scale) + 1
    if ($rowBounds.IsEmpty -or [Math]::Abs($switcher.Left - $rowBounds.Left) -gt 1 -or [Math]::Abs($switcher.Right - $rowBounds.Right) -gt 1 -or
        [Math]::Abs($spacesBounds.Left - $switcher.Left) -gt 1 -or [Math]::Abs($agentsBounds.Right - $switcher.Right) -gt 1 -or
        $spacesBounds.Top -ne $agentsBounds.Top -or [Math]::Abs($spacesBounds.Width - $agentsBounds.Width) -gt 1 -or
        $gap -lt $minGap -or $gap -gt $maxGap) {
        throw "Expected two equal segments across row $rowBounds (switcher $switcher); got $spacesBounds and $agentsBounds with gap $gap px (expected [$minGap..$maxGap] px at scale $scale)"
    }
    foreach ($item in $spaces, $agents) {
        $text = $item.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Text))
        $label = $text.Current.BoundingRectangle; $segment = $item.Current.BoundingRectangle
        if ($label.IsEmpty -or [Math]::Abs(($label.Left + $label.Right - $segment.Left - $segment.Right) / 2) -gt 1) {
            throw "Label '$($text.Current.Name)' is not centered in $segment with attention count $count"
        }
    }
    $badge = VisibleBadge
    if ($count) {
        if ($badge.Current.Name -cne "$count") { throw "Expected visible attention count $count" }
        # UIA exposes ValueTextBlock, not the pill. Its 4,0,4,2 DIP margin leaves 14 DIPs of the
        # 16-DIP badge height. Use its rendered scale (the Viewbox may shrink) and the round minimum width.
        $value = $badge.Current.BoundingRectangle
        $dip = $value.Height / 14
        $height = $value.Height + 2 * $dip
        $width = [Math]::Max($height, $value.Width + 8 * $dip)
        $pill = [Windows.Rect]::new($value.Left - ($width - $value.Width) / 2, $value.Top, $width, $height)
        $word = (FindId AgentsLabel $agents).Current.BoundingRectangle
        if ([Math]::Abs($pill.Left - $word.Right - 4 * $scale) -gt 1 -or $agentsBounds.Right - $pill.Right -lt $scale -or
            [Math]::Abs(($pill.Top + $pill.Bottom - $word.Top - $word.Bottom) / 2) -gt 1) {
            throw "Badge $count at $pill must be centered beside $word with a 4-DIP gap and clear the border of $agentsBounds"
        }
    } elseif ($badge) { throw 'Unexpected badge at zero attention count' }
}

function AgentText($row, $text) {
    $row.FindFirst('Descendants', [AndCondition]::new(
        [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Text),
        [PropertyCondition]::new([AutomationElement]::NameProperty, $text)))
}

function ExpandedAgentHeaders($roster) {
    foreach ($status in 'NeedsInput','Done','Working','Idle') {
        $group = WaitFor "$status group" { FindId "AgentGroup-$status" $roster }
        if ($group.GetCurrentPattern([ExpandCollapsePattern]::Pattern).Current.ExpandCollapseState -ne 'Expanded') {
            throw "Expected expanded $status group"
        }
        FindId "AgentGroupHeader-$status" $group
    }
}

function HeaderCountBounds($header, $label, $count) {
    if ($header.Current.Name -cne "$label, $count") { return }
    $value = AgentText $header "$count"
    if (!$value -or $value.Current.IsOffscreen) { return }
    $bounds = $value.Current.BoundingRectangle
    if (!$bounds.IsEmpty) { $bounds }
}

function CheckPrompt($row, $kind, $context) {
    [void](WaitFor "two-line prompt '$kind' with context '$context'" {
        $metadata = (AgentText $row $context).Current.BoundingRectangle
        if (!$metadata -or $metadata.IsEmpty -or (AgentText $row 'Needs input') -or (AgentText $row "Needs input: $kind")) { return }
        if (!$kind) { return !(AgentText $row '·') }
        $prefix = (AgentText $row $kind).Current.BoundingRectangle
        $separator = (AgentText $row '·').Current.BoundingRectangle
        $prefix -and !$prefix.IsEmpty -and $separator -and !$separator.IsEmpty -and $prefix.Right -lt $separator.Left -and
            $separator.Right -lt $metadata.Left -and $prefix.Top -eq $metadata.Top -and $row.Current.Name -clike "Needs input: $kind, *"
    })
}

function SelectMode($id) {
    (Pattern $id ([SelectionItemPattern]::Pattern)).Select()
    [void](WaitFor "selected $id" { (Pattern $id ([SelectionItemPattern]::Pattern)).Current.IsSelected })
}

Invoke-SmokeFixture -Test {
    if (!(FindId SidebarMode) -or !(Pattern SpacesMode ([SelectionItemPattern]::Pattern)).Current.IsSelected) {
        throw 'Expected the sidebar to start in Spaces mode'
    }
    $spaces = Pattern SpacesMode ([SelectionItemPattern]::Pattern)
    try { $spaces.RemoveFromSelection() } catch [InvalidOperationException] { } # A required-selection peer may reject deselection itself.
    if (!$spaces.Current.IsSelected) { throw 'The sidebar must always have a selected mode' }
    if (!$startupTerminal) { CommitTerminal $localWork t74 }
    $route = $state.activeAddress
    $frame = (FindId TerminalArea).Current.BoundingRectangle
    $resizes = $state.roots[$route].resizeCount
    SelectMode AgentsMode
    [void](WaitFor 'empty agent roster' {
        (FindId AgentRoster) -and (FindId AgentEmpty).Current.Name -ceq 'No active agents' -and !(FindId MachineBrowser)
    })
    if ((FindId AgentsMode).Current.Name -cne 'Agents' -or (VisibleBadge)) { throw 'Empty roster must not show a badge' }
    CheckTyping $route
    SelectMode AgentsMode # An explicit choice, even when already selected.
    CheckTyping $route
    SelectMode SpacesMode
    CheckScope core-local Work $localWork $route
    if ($state.roots[$route].resizeCount -ne $resizes -or !$frame.Equals((FindId TerminalArea).Current.BoundingRectangle)) {
        throw 'Changing sidebar mode resized the terminal'
    }
    CheckTyping $route
    if ($CheckFocus) {
        $spacesItem = FindId SpacesMode
        $spacesItem.SetFocus()
        [void](WaitFor 'explicit focus on the selected segment' { $spacesItem.Current.HasKeyboardFocus })
        SelectMode SpacesMode
        if (!$spacesItem.Current.HasKeyboardFocus) { throw 'Reselection restored focus from an earlier request' }
        $button = FindId SidebarToggle
        $button.SetFocus()
        [void](WaitFor 'sidebar button focus' { $button.Current.HasKeyboardFocus })
        SelectMode AgentsMode
        if (!$button.Current.HasKeyboardFocus) { throw 'Selecting Agents moved focus from the sidebar button' }
        $agentsItem = FindId AgentsMode
        $agentsItem.SetFocus()
        [void](WaitFor 'explicit focus from the sidebar button' { $agentsItem.Current.HasKeyboardFocus })
        $tab = FindId "TerminalTab-tab/core-local/$route"
        $tab.SetFocus()
        [void](WaitFor 'terminal tab focus' { $tab.Current.HasKeyboardFocus })
        SelectMode SpacesMode
        if (!$tab.Current.HasKeyboardFocus) { throw 'Selecting Spaces moved focus from the terminal tab' }
    }
}

# Browse has a selected space but no viewed terminal, even when --select names a reporting agent.
$Startup = 'Browse'
Invoke-SmokeFixture -Instant -BeforeConnect {
    $state.extraTargets = @{
        t76 = @{ address='t76'; name='work sibling'; state='live'; labels=@{'porchlight.space'='sp1'}; status=@{app='pi'; state='blocked'} }
        t85 = @{ address='t85'; name='helper'; state='live'; parent='t76' }
    }
} -Test {
    [void](WaitFor 'Work tab, Backstage child and attention badge while browsing' {
        (FindId TerminalTab-tab/core-local/t76).Current.Name -ceq $localWork.t76 -and
            (FindId SpaceBackstage).Current.Name -ceq 'Space Backstage, 1' -and (VisibleBadge).Current.Name -ceq '1'
    })
    SelectMode AgentsMode
    $agent = WaitFor 'initial agent row after switching modes' { FindId AgentRow-session/core-local/t76 }
    if ($agent.Current.Name -cne "Needs input, work sibling, Pi, $localHostName · Work") { throw 'Wrong initial agent context' }
    CheckPrompt $agent $null "$localHostName · Work"
    ActivateFixtureWindow
    $stack = FindId AgentBackstage-session/core-local/t76
    if ($CheckFocus) {
        $agent.SetFocus()
        SendFixtureKey $root Tab
        [void](WaitFor 'Tab from the agent to its Backstage button' { $stack.Current.HasKeyboardFocus })
        CheckDeckAppearance $stack $true
    }
    $icon = FindId ProgramIcon $agent
    if (!$icon -or $icon.Current.IsOffscreen -or $stack.Current.IsOffscreen -or
        $icon.Current.BoundingRectangle.Right -ge $stack.Current.BoundingRectangle.Left) {
        throw 'Expected leading program icon beside the focused Backstage button'
    }
    if ($CheckFocus) { SendFixtureKey $root Spacebar }
    else { $stack.GetCurrentPattern([InvokePattern]::Pattern).Invoke() }
    [void](WaitFor 'agent picker opens without navigating or hiding the icon' {
        $search = FindId BackstageSearch
        $search -and (!$CheckFocus -or $search.Current.HasKeyboardFocus) -and (FindId Results) -and !$icon.Current.IsOffscreen -and !$state.roots.Count
    })
    SendFixtureKey $root Escape
    [void](WaitFor 'agent picker closed' { !(FindId BackstageSearch) })
    SendCatalogEdit move-t76 -NoWait
    [void](WaitFor 'agent move to Tools' { $agent.Current.Name -ceq "Needs input, work sibling, Pi, $localHostName · Tools" } -FastPoll)
    # Once the new roster is visible, do not wait for a second repaint to catch the strip up.
    if ((FindId TerminalTab-tab/core-local/t76) -or (FindId SpaceBackstage) -or
        (FindId AgentBackstage-session/core-local/t76).Current.Name -cne 'Agent Backstage, 1' -or
        (VisibleBadge).Current.Name -cne '1') { throw 'Roster and terminal area disagree on the move to Tools' }
    if ($CheckFocus) {
        $agent.SetFocus()
        [void](WaitFor 'keyboard focus on the agent' { $agent.Current.HasKeyboardFocus })
    }
    SendAgentEvent status t76 @{status=@{app='codex'; state='working'}}
    [void](WaitFor 'focused row and icon tooltip follow the new program to Working' {
        $group = FindId AgentGroup-Working
        $group -and (FindId AgentRow-session/core-local/t76 $group) -and $icon.Current.Name -ceq 'Codex' -and
            $agent.Current.Name -ceq "Working, work sibling, Codex, $localHostName · Tools" -and (!$CheckFocus -or $agent.Current.HasKeyboardFocus)
    })
    if ($CheckFocus) {
        $header = FindId AgentGroupHeader-Working
        $header.SetFocus()
        [void](WaitFor 'keyboard focus on the Working header' { $header.Current.HasKeyboardFocus })
        SendFixtureKey $root Spacebar
    } else { (Pattern AgentGroup-Working ([ExpandCollapsePattern]::Pattern)).Collapse() }
    [void](WaitFor 'collapsed working agent' { !(FindId AgentRow-session/core-local/t76) -and !(FindId AgentEmpty) })
    SendAgentEvent status t76 @{status=@{app='pi'; state='blocked'; kind='question'}}
    [void](WaitFor 'prompt replaces the empty Working group' { !(FindId AgentGroup-Working) -and (FindId AgentGroup-NeedsInput) })
    CheckPrompt $agent Question "$localHostName · Tools"
    SendAgentEvent status t76 @{status=@{app='pi'; state='blocked'; kind='auth'}}
    [void](WaitFor 'prompt changes to Auth' { $agent.Current.Name -clike 'Needs input: Auth,*' })
    CheckPrompt $agent Auth "$localHostName · Tools"
    if ($CheckFocus) {
        $agent.SetFocus()
        [void](WaitFor 'focus before moving into a collapsed group' { $agent.Current.HasKeyboardFocus })
    }
    SendAgentEvent status t76 @{status=@{app='pi'; state='working'}}
    [void](WaitFor 'Working returns still collapsed' {
        $group = FindId AgentGroup-Working
        $group -and $group.GetCurrentPattern([ExpandCollapsePattern]::Pattern).Current.ExpandCollapseState -eq 'Collapsed' -and
            !(FindId AgentRow-session/core-local/t76) -and !(FindId AgentGroup-NeedsInput) -and
            (!$CheckFocus -or (FindId AgentGroupHeader-Working).Current.HasKeyboardFocus)
    })
    SelectMode SpacesMode
    CheckScope core-local Work @{t74=$localWork.t74} $null
    if ($state.roots.Count -or (FindId BackstageCard)) { throw 'Browse attached during a catalog refresh' }
}

Invoke-SmokeFixture -Instant -BeforeConnect {
    # All six agent rows must be visible together for the inset checks.
    ResizeFixtureInDips 1200 800
    $state.supportsLabel = $true
    $state.layouts = [hashtable]::Synchronized(@{})
    $state.extraTargets = @{
        t75 = @{ address='t75'; state='live'; title='π - ScopeJobs'; status=@{app='pi'; state='idle'}; labels=@{'porchlight.space'='sp2'} }
        t76 = @{ address='t76'; name='work sibling'; state='live'; status=@{app='pi'; state='working'}; labels=@{'porchlight.space'='sp1'} }
        t77 = @{ address='t77'; name='build logs for a very long integration run'; state='live'; status=@{app='codex'; state='blocked'; kind='permission'}; status_ms=1 }
        t78 = @{ address='t78'; name='test logs'; state='live'; parent='t99'; status=@{app='pi'; state='blocked'}; status_ms=2 }
        t80 = @{ address='t80'; state='live'; status=@{app='pi'; state='idle'}; labels=@{'porchlight.space'='sp2'} }
        t81 = @{ address='t81'; state='live'; status=@{app='pi'; state='idle'}; labels=@{'porchlight.space'='sp2'} }
        t82 = @{ address='t82'; state='live'; parent='t77' }
        t83 = @{ address='t83'; state='live'; parent='t76' }
        t84 = @{ address='t84'; state='live'; parent='t75' }
        t90 = @{ address='t90'; state='live'; status=@{app='pi'; state='blocked'} }
        t91 = @{ address='t91'; state='live'; parent='t90'; status=@{app='pi'; state='working'} }
        'core-studio/t76' = @{ address='studio/t76'; name='remote sibling'; state='live'; turn=7; status=@{app='pi'; state='idle'}; labels=@{'porchlight.space'='sp1'; 'porchlight.seen'='6'} }
        'core-studio/t85' = @{ address='studio/t85'; name='worker'; state='live'; parent='core-studio/t76'; status=@{app='codex'; state='blocked'; kind='question'} }
    }
} -Test {
    [void](WaitFor 'two top-level agents need attention while browsing Spaces' { (FindId AgentsMode).Current.Name -ceq 'Agents, 2 need attention' })
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    CheckSwitcherLayout (FindId MachineGroup-core-local) 2 $scale
    (Pattern MachineGroup-core-studio ([ExpandCollapsePattern]::Pattern)).Collapse()
    SelectMode AgentsMode
    $agentsMode = Pattern AgentsMode ([SelectionItemPattern]::Pattern)
    $roster = FindId AgentRoster
    $parentId = 'AgentRow-session/core-studio/t76'; $childId = 'AgentRow-session/core-studio/t85'
    $order = 'AgentRow-session/core-local/t77',$parentId,'AgentRow-session/core-local/t76','AgentRow-session/core-local/t75','AgentRow-session/core-local/t80','AgentRow-session/core-local/t81'
    function AgentButtons {
        $roster.FindAll('Descendants', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Button)) |
            Where-Object { $_.Current.AutomationId -like 'AgentRow-*' }
    }
    $rows = WaitFor 'all six agent rows' {
        $found = @(AgentButtons)
        if ($found.Count -eq 6) { $found }
    }
    $headers = ExpandedAgentHeaders $roster
    [void](WaitFor 'visible group counts in priority order' {
        (HeaderCountBounds $headers[0] 'Needs input' 1) -and (HeaderCountBounds $headers[1] Done 1) -and
            (HeaderCountBounds $headers[2] Working 1) -and (HeaderCountBounds $headers[3] Idle 3) -and !(FindId AgentEmpty) -and
            $headers[0].Current.BoundingRectangle.Top -lt $headers[1].Current.BoundingRectangle.Top -and
            $headers[1].Current.BoundingRectangle.Top -lt $headers[2].Current.BoundingRectangle.Top -and
            $headers[2].Current.BoundingRectangle.Top -lt $headers[3].Current.BoundingRectangle.Top
    })
    if (($rows.Current.AutomationId -join ',') -cne ($order -join ',')) { throw "Wrong agent order: $($rows.Current.AutomationId)" }
    if ($rows[0].Current.Name -cne "Needs input: Permission, build logs for a very long integration run, Codex, $localHostName · Tools" -or
        $rows[1].Current.Name -cne 'Done, remote sibling, Pi, studio · Work' -or (FindId $childId)) { throw "Wrong agent descriptions: $($rows.Current.Name)" }
    # UIA exposes the clipped viewport while the newly visible sidebar is being arranged.
    [void](WaitFor 'settled agent rows with 16-DIP sidebar insets' {
        $viewport = $roster.Current.BoundingRectangle
        foreach ($row in $rows + $headers) {
            $bounds = $row.Current.BoundingRectangle
            if ($bounds.IsEmpty -or [Math]::Abs($viewport.Right - $bounds.Right - 16 * $scale) -gt 1 -or
                [Math]::Abs($bounds.Left - $viewport.Left - 16 * $scale) -gt 1) { return }
        }
        $true
    })
    foreach ($header in $headers) {
        if ([Math]::Abs($header.Current.BoundingRectangle.Height - 24 * $scale) -gt 1) {
            throw "Expected a 24 DIP header for '$($header.Current.Name)'"
        }
    }
    # The first three groups each contain one row in this fixture.
    for ($i = 1; $i -lt $headers.Count; ++$i) {
        $gap = $headers[$i].Current.BoundingRectangle.Top - $rows[$i - 1].Current.BoundingRectangle.Bottom
        if ([Math]::Abs($gap - 10 * $scale) -gt 1) { throw "Expected 10 DIP group spacing, got $gap px at scale $scale" }
    }
    CheckPrompt $rows[0] Permission "$localHostName · Tools"
    foreach ($row in $rows) {
        if ([Math]::Abs($row.Current.BoundingRectangle.Height - $rows[0].Current.BoundingRectangle.Height) -gt 1) {
            throw 'All four states must have the same two-line row height'
        }
        $app = if ($row -eq $rows[0]) { 'Codex' } else { 'Pi' }
        # The icon name is bound to the actual WinUI tooltip.
        $title = (FindId TitleText $row).Current
        $bounds = LeadingProgramIcon $row $app 16 $title.BoundingRectangle
        if (!$bounds -or $bounds.Right -ge (FindId ContextText $row).Current.BoundingRectangle.Left -or
            [Math]::Abs($bounds.Top + $bounds.Bottom - $row.Current.BoundingRectangle.Top - $row.Current.BoundingRectangle.Bottom) -gt 2) {
            throw "Expected a centered 16 DIP leading $app icon with tooltip in '$($row.Current.Name)'"
        }
        $captions = $row.FindAll('Descendants', [AndCondition]::new(
            [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Text),
            [PropertyCondition]::new([AutomationElement]::NameProperty, $app)))
        if ($captions.Count -ne [int]($title.Name -ceq $app)) { throw "Duplicate app caption for $app" }
    }
    if ($rows[4].Current.Name -cne "Idle, Pi, $localHostName · Personal" -or !(AgentText $rows[4] Pi) -or (FindId AgentBackstage-session/core-local/t80)) {
        throw 'A title matching the app must appear only once, with no empty Backstage button'
    }
    foreach ($row in $rows[0..3]) {
        $id = $row.Current.AutomationId -replace '^AgentRow-', 'AgentBackstage-'
        $deck = FindId $id $row
        CheckDeck $deck Agent 1 36
        $b = $deck.Current.BoundingRectangle
        $icon = (FindId ProgramIcon $row).Current.BoundingRectangle
        if ([Math]::Abs($b.Top + $b.Bottom - $icon.Top - $icon.Bottom) -gt 2 -or
            [Math]::Abs($row.Current.BoundingRectangle.Height - 48 * $scale) -gt 2 * $scale) {
            throw "Expected full-row deck opposite $icon on $id, got $b in $($row.Current.BoundingRectangle)"
        }
        foreach ($line in 'TitleText','ContextText') {
            $edge = (FindId $line $row).Current.BoundingRectangle.Right
            $free = (FindId $line $rows[4]).Current.BoundingRectangle.Right
            if ($edge -ge $b.Left -or $free -lt $b.Right - 1) { throw "$line did not yield to $b and recover at zero ($edge, $free)" }
        }
    }
    CheckSwitcherLayout $rows[0] 2 $scale
    ResizeFixtureInDips 920 380
    $scroll = $roster.GetCurrentPattern([ScrollPattern]::Pattern)
    [void](WaitFor 'overflowing roster' { $scroll.Current.VerticallyScrollable })
    $scroll.SetScrollPercent([ScrollPattern]::NoScroll, 100)
    [void](WaitFor 'last agent visible clear of the expanded scrollbar lane' {
        $last = FindId $order[-1]; $bounds = $last.Current.BoundingRectangle
        $scroll.Current.VerticalScrollPercent -ge 99.9 -and !$last.Current.IsOffscreen -and !$bounds.IsEmpty -and
            $bounds.Right -le $roster.Current.BoundingRectangle.Right - 14 * $scale
    })
    # Return to a full roster before exercising row invocations.
    ResizeFixtureInDips 1200 800
    [void](WaitFor 'visible attention count of two' { (VisibleBadge).Current.Name -ceq '2' })
    $working = Pattern AgentGroup-Working ([ExpandCollapsePattern]::Pattern)
    $header = Pattern AgentGroupHeader-Working ([TogglePattern]::Pattern)
    $header.Toggle()
    [void](WaitFor 'only Working collapses, leaving its count and the selected pane intact' {
        $working.Current.ExpandCollapseState -eq 'Collapsed' -and $header.Current.ToggleState -eq 'Off' -and
            (HeaderCountBounds $headers[2] Working 1) -and
            ((AgentButtons).Current.AutomationId -join ',') -ceq ($order[0,1,3,4,5] -join ',') -and !$state.roots.Count
    })
    [void](WaitForWithDetail '10 DIP gap between collapsed Working and Idle' {
        param($capture)
        $gap = $headers[3].Current.BoundingRectangle.Top - $headers[2].Current.BoundingRectangle.Bottom
        $capture.Last = "gap=$gap px at scale $scale"
        [Math]::Abs($gap - 10 * $scale) -le 1
    })
    SendCatalogEdit agent-resumed -NoWait
    [void](WaitFor 'Needs input empties and collapsed Working gains its second member' {
        (HeaderCountBounds $headers[2] Working 2) -and $working.Current.ExpandCollapseState -eq 'Collapsed' -and
            !(FindId AgentGroupHeader-NeedsInput) -and !(FindId AgentGroup-NeedsInput) -and
            ((AgentButtons).Current.AutomationId -join ',') -ceq ($order[1,3,4,5] -join ',') -and
            (FindId AgentsMode).Current.Name -ceq 'Agents, 1 needs attention' -and (VisibleBadge).Current.Name -ceq '1'
    })
    $working.Expand()
    [void](WaitFor 'resumed agent moves below Done in expanded Working' {
        $header.Current.ToggleState -eq 'On' -and (FindId $order[0] (FindId AgentGroup-Working)) -and
            ((AgentButtons).Current.AutomationId -join ',') -ceq ($order[1,0,2,3,4,5] -join ',')
    })

    ActivateFixtureWindow # Seen writes require an active window, independently of optional keyboard checks.
    $state.expectSeen = @{ route='core-studio/t76'; turn='7'; hold=$true }
    AuthorizeAttach core-studio/t76
    (Pattern $parentId ([InvokePattern]::Pattern)).Invoke()
    [void](WaitFor 'exact remote pane, read state and pinned seen write' {
        $row = FindId $parentId (FindId AgentGroup-Idle)
        !(FindId AgentGroup-Done) -and !(FindId AgentGroupHeader-Done) -and (HeaderCountBounds $headers[3] Idle 4) -and
            $agentsMode.Current.IsSelected -and (PaneMatches core-studio/t76 $remoteWork['core-studio/t76']) -and !$state.expectSeen -and
            $row.Current.Name -ceq 'Idle, remote sibling, Pi, studio · Work' -and $row.Current.ItemStatus -ceq 'Current terminal' -and
            (FindId AgentsMode).Current.Name -ceq 'Agents' -and !(VisibleBadge)
    })
    CheckSwitcherLayout (FindId $parentId) 0 $scale
    SendCatalogEdit release-seen -NoWait
    if ($CheckFocus) { CheckTerminalFocus core-studio/t76 }
    $deck = FindId AgentBackstage-session/core-studio/t76
    if ($CheckAgentHover) {
        $title = (FindId TitleText (FindId $parentId)).Current.BoundingRectangle
        $target = $deck.Current.BoundingRectangle
        WaitForHover $title 'the selected remote sibling title'
        CheckDeckAppearance $deck $false
        WaitForHover $target 'its Backstage deck'
        CheckDeckAppearance $deck $true
        WaitForHover (FindId TerminalArea).Current.BoundingRectangle 'the terminal area'
        CheckDeckAppearance $deck $false
        if (!$target.Equals($deck.Current.BoundingRectangle)) { throw 'Agent deck moved on hover' }
    }
    $settings = OpenSettings -WaitForActivation
    foreach ($mode in 'Dark','Light') {
        SelectColorMode $settings $mode
        WithTopMostOnScreen $hwnd { CheckDeckAppearance $deck $false $mode }
    }
    SendCatalogEdit background-turn -NoWait
    [void](WaitFor 'rendered completion stays unread under Settings without a card' {
        (FindId $parentId).Current.Name -clike 'Done,*' -and (FindId AgentsMode).Current.Name -ceq 'Agents, 1 needs attention' -and !(FindId ActivateNotice)
    })
    $state.expectSeen = @{ route='core-studio/t76'; turn='8' }
    ActivateFixtureWindow
    [void](WaitFor 'only main window activation marks the mounted turn seen' { !$state.expectSeen -and (FindId $parentId).Current.Name -clike 'Idle,*' })
    CloseSettings $settings
    (FindId SettingsButton).SetFocus()
    (Pattern $parentId ([InvokePattern]::Pattern)).Invoke() # No second attach or seen write authorized.
    if ($CheckFocus) { CheckTerminalFocus core-studio/t76 }
    if (!$agentsMode.Current.IsSelected) { throw 'Refocusing the mounted agent left Agents mode' }
    SelectMode SpacesMode
    CheckScope core-studio Work $remoteWork core-studio/t76
    $saved = $state.layouts['core-studio'].value.spaces[0].terminals
    if (($saved -join ',') -cne 't74,t76') { throw "Expected only the direct tabs in Work, got $saved" }
    if ((Pattern MachineGroup-core-studio ([ExpandCollapsePattern]::Pattern)).Current.ExpandCollapseState -ne 'Expanded') { throw 'Jump did not expand the machine' }
    CommitTerminal $remoteWork core-studio/t74
    CommitTerminal $remoteWork core-studio/t76
    SelectSpace core-local Work $localWork t74
    SelectSpace core-studio Work $remoteWork core-studio/t76 # Remember the jumped-to pane, not the first sibling.
    SelectMode AgentsMode
    $stale = Pattern AgentRow-session/core-local/t77 ([InvokePattern]::Pattern)
    # Invoke as soon as the row leaves the roster. The normal 80 ms fixture
    # polling delay can outlive the detached button's automation peer.
    SendCatalogEdit finish-terminal t77 -NoWait
    [void](WaitFor 'local agent left the roster' { !(FindId AgentRow-session/core-local/t77) } -FastPoll)
    $stale.Invoke() # A click carrying the old identity, after the catalog changed. No attach/detach authorized.
    [void](WaitFor 'stale-target notice without replacing the pane' {
        (FindId Status).Current.Name -ceq 'That terminal is no longer available.' -and (PaneMatches core-studio/t76 $remoteWork['core-studio/t76'])
    })
    $toggle.Toggle()
    [void](WaitFor 'sidebar hidden after stale-target feedback' { !(FindId AgentRoster) })
    if (FindId PaneStatus) { throw 'Collapsing the sidebar replayed stale-target feedback' }
    $toggle.Toggle()
    (Pattern $parentId ([InvokePattern]::Pattern)).Invoke()
    [void](WaitFor 'refocusing the live pane clears the stale-target notice' { StatusHidden })
    SelectMode SpacesMode
    SendCatalogEdit disconnect -NoWait
    [void](WaitFor 'disconnected machine browser is disabled' { !(FindId MachineBrowser).Current.IsEnabled })
    SelectMode AgentsMode
    [void](WaitFor 'disconnected roster is empty and disabled' {
        (FindId AgentEmpty).Current.Name -ceq 'No active agents' -and
            !(FindId AgentRoster).Current.IsEnabled -and !(FindId $childId) -and !(VisibleBadge)
    })
}

Invoke-SmokeFixture -Instant -BeforeConnect {
    ResizeFixtureInDips 920 700
    $state.extraTargets = @{
        t77 = @{ address='t77'; state='live'; status=@{app='pi'; state='blocked'} }
        t78 = @{ address='t78'; state='live'; turn=2; labels=@{'porchlight.seen'='1'}; status=@{app='pi'; state='idle'} }
        t76 = @{ address='t76'; name='work sibling'; state='live'; labels=@{'porchlight.space'='sp1'}; status=@{app='pi'; state='working'} }
    }
    foreach ($n in 100..108) {
        $id = "t$n"
        $state.extraTargets[$id] = @{ address=$id; state='live'; labels=@{'porchlight.space'='sp4'}; status=@{app='pi'; state='idle'} }
    }
} -Test {
    SelectMode AgentsMode
    $headers = ExpandedAgentHeaders (FindId AgentRoster)
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    function WaitForCountColumn($idle) {
        WaitForWithDetail "aligned counts with $idle idle agents" {
            param($capture)
            # Compare the text itself, not the badge or header bounds.
            $bounds = @(
                HeaderCountBounds $headers[0] 'Needs input' 1
                HeaderCountBounds $headers[1] Done 1
                HeaderCountBounds $headers[2] Working 1
                HeaderCountBounds $headers[3] Idle $idle
            )
            if ($bounds.Count -ne 4) { return }
            # The name can update one frame before UIA publishes the new tabular text width.
            $capture.Last = "count bounds: $bounds"
            if ([Math]::Abs($bounds[3].Width - "$idle".Length * $bounds[0].Width) -gt 2) { return }
            $range = $bounds.Right | Measure-Object -Minimum -Maximum
            if ($range.Maximum - $range.Minimum -gt 1) { return }
            # A shared shift would still align the column. Preserve the original badge inset.
            for ($i = 0; $i -lt $headers.Count; ++$i) {
                $inset = $headers[$i].Current.BoundingRectangle.Right - $bounds[$i].Right
                if ([Math]::Abs($inset - 10 * $scale) -gt 1) {
                    $capture.Last = "$($headers[$i].Current.Name): expected 10 DIP right inset, got $inset px at scale $scale"
                    return
                }
            }
            $bounds[3]
        }
    }
    function CheckIdleGrowth {
        $nine = WaitForCountColumn 9
        SendAgentEvent status t74 @{status=@{app='pi'; state='idle'}}
        $ten = WaitForCountColumn 10
        if ($ten.Left -ge $nine.Left -or [Math]::Abs($ten.Right - $nine.Right) -gt 1) {
            throw "Idle count must grow to the left from 9 ($nine) to 10 ($ten)"
        }
    }
    CheckIdleGrowth
    foreach ($header in $headers) {
        $disclosure = $header.GetCurrentPattern([TogglePattern]::Pattern)
        $disclosure.Toggle()
        [void](WaitFor "collapse $($header.Current.Name)" { $disclosure.Current.ToggleState -eq 'Off' })
    }
    SendAgentEvent status t74 @{status=$null}
    CheckIdleGrowth
}

Invoke-SmokeFixture -Instant -BeforeConnect {
    ResizeFixtureInDips 920 700
    $clientWidth = (GetWindowFrameGeometry $hwnd).Client.Width
    $state.emptyLabel = WaitFor 'visible Agents label in the wide sidebar before the catalog arrives' {
        $label = FindId AgentsLabel; $browser = FindId MachineBrowser; $frame = FindId TerminalArea
        if (!$label -or $label.Current.IsOffscreen -or !$browser -or !$frame) { return }
        $bounds = $label.Current.BoundingRectangle
        if ($bounds.Width -gt 0 -and $bounds.Height -gt 0 -and
            [Math]::Abs($frame.Current.BoundingRectangle.Right - $browser.Current.BoundingRectangle.Left - $clientWidth) -le 1) { $bounds }
    }
    $state.extraTargets = @{}
    foreach ($n in 100..111) {
        $id = "t$n"
        $state.extraTargets[$id] = @{ address=$id; state='live'; labels=@{'porchlight.space'='sp4'}; status=@{app='codex'; state='blocked'} }
    }
} -Test {
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    [void](WaitFor 'multi-digit badge' { (VisibleBadge).Current.Name -ceq '12' })
    CheckSwitcherLayout (FindId MachineGroup-core-local) 12 $scale
    if (!$state.emptyLabel.Equals((FindId AgentsLabel).Current.BoundingRectangle)) { throw 'Multi-digit badge moved the Agents label' }
    $fullHeight = (VisibleBadge).Current.BoundingRectangle.Height
    ResizeAcrossSidebarThreshold 399 700
    $toggle.Toggle()
    [void](WaitFor 'badge shrinks in the narrow sidebar' { $b = VisibleBadge; $b -and $b.Current.BoundingRectangle.Height -lt $fullHeight })
    CheckSwitcherLayout (FindId MachineGroup-core-local) 12 $scale
}
