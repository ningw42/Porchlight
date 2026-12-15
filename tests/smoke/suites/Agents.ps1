using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/SettingsWindow.ps1"

function CheckTyping($route) {
    if (!$CheckFocus) { return }
    CheckTerminalFocus $route
    $state.expectInputByte = 13
    SendFixtureKey $root Enter
    [void](WaitFor 'first key on the same terminal channel' { $null -eq $state.expectInputByte })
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
    $frame = (FindId WorkspaceFrame).Current.BoundingRectangle
    $resizes = $state.resizeCount
    SelectMode AgentsMode
    [void](WaitFor 'empty agent roster' {
        (FindId AgentRoster) -and (FindId AgentEmpty).Current.Name -ceq 'No active agents' -and !(FindId MachineBrowser)
    })
    if ((FindId AgentsMode).Current.Name -cne 'Agents' -or (VisibleBadge)) { throw 'Empty roster must not show a badge' }
    CheckTyping $route
    SelectMode SpacesMode
    CheckScope core-local Work $localWork $route
    if ($state.resizeCount -ne $resizes -or !$frame.Equals((FindId WorkspaceFrame).Current.BoundingRectangle)) {
        throw 'Changing sidebar mode resized the terminal'
    }
    CheckTyping $route
}

# Browse has a selected space but no viewed terminal, even when --select names a reporting agent.
$Startup = 'Browse'
Invoke-SmokeFixture -Instant -BeforeConnect {
    # All six rows must be visible together for the inset and indentation checks.
    ResizeFixtureInDips 1200 800
    $state.supportsLabel = $true
    $state.layouts = [hashtable]::Synchronized(@{})
    $state.extraTargets = @{
        t75 = @{ address='t75'; state='live'; title='π - ScopeJobs'; status=@{app='pi'; state='idle'}; labels=@{'porchlight.space'='sp2'} }
        t76 = @{ address='t76'; name='work sibling'; state='live'; status=@{app='pi'; state='working'}; labels=@{'porchlight.space'='sp1'} }
        t77 = @{ address='t77'; name='loose first'; state='live'; status=@{app='codex'; state='blocked'; kind='permission'}; status_ms=1 }
        t78 = @{ address='t78'; name='loose second'; state='live'; parent='t99'; status=@{app='pi'; state='blocked'}; status_ms=2 }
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
    $parentId = 'AgentRow-core-studio-studio/t76'; $childId = 'AgentRow-core-studio-studio/t85'
    $order = 'AgentRow-core-local-t77','AgentRow-core-local-t78',$parentId,$childId,'AgentRow-core-local-t76','AgentRow-core-local-t75'
    function AgentButtons {
        $roster.FindAll('Descendants', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Button)) |
            Where-Object { $_.Current.AutomationId -like 'AgentRow-*' }
    }
    $rows = WaitFor 'agent rows' { AgentButtons }
    if (($rows.Current.AutomationId -join ',') -cne ($order -join ',')) { throw "Wrong agent order: $($rows.Current.AutomationId)" }
    if ($rows[0].Current.Name -cne 'Needs input: Permission, loose first, Codex, Local · Tools' -or
        $rows[2].Current.Name -cne 'Done, remote sibling, Pi, studio · Work' -or
        $rows[3].Current.Name -cne 'Needs input: Question, worker, Codex, studio · Work') { throw "Wrong agent descriptions: $($rows.Current.Name)" }
    # UIA exposes the clipped viewport while the newly visible sidebar is being arranged.
    [void](WaitFor 'settled agent rows with 16-DIP sidebar insets' {
        $viewport = $roster.Current.BoundingRectangle
        foreach ($row in $rows) {
            $bounds = $row.Current.BoundingRectangle
            if ($bounds.IsEmpty -or [Math]::Abs($viewport.Right - $bounds.Right - 16 * $scale) -gt 1 -or
                $bounds.Left -lt $viewport.Left + 16 * $scale - 1) { return }
        }
        $true
    })
    if ($rows[3].Current.BoundingRectangle.Left -le $rows[2].Current.BoundingRectangle.Left) { throw 'Child row is not indented' }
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
    $state.catalogEdit.SetResult('agent-resumed')
    $afterResume = $order[1,2,3,0,4,5] -join ','
    [void](WaitFor 'resumed agent moves below Done and badge updates' {
        (FindId AgentsMode).Current.Name -ceq 'Agents, 1 needs attention' -and (VisibleBadge).Current.Name -ceq '1' -and ((AgentButtons).Current.AutomationId -join ',') -ceq $afterResume
    })

    ActivateFixtureWindow # Seen writes require an active window, independently of optional keyboard checks.
    $state.expectSeen = @{ route='core-studio/t76'; turn='7'; hold=$true }
    AuthorizeAttach core-studio/t76
    (Pattern $parentId ([InvokePattern]::Pattern)).Invoke()
    [void](WaitFor 'exact remote pane, read state and pinned seen write' {
        $row = FindId $parentId
        $agentsMode.Current.IsSelected -and (PaneMatches core-studio/t76 $remoteWork['core-studio/t76']) -and !$state.expectSeen -and
            $row.Current.Name -ceq 'Idle, remote sibling, Pi, studio · Work' -and $row.Current.ItemStatus -ceq 'Current terminal' -and
            (FindId AgentsMode).Current.Name -ceq 'Agents' -and !(VisibleBadge)
    })
    CheckSwitcherLayout (FindId $parentId) 0 $scale
    $state.catalogEdit.SetResult('release-seen')
    if ($CheckFocus) { CheckTerminalFocus core-studio/t76 }
    $settings = OpenSettings -WaitForActivation
    $state.catalogEdit.SetResult('background-turn')
    [void](WaitFor 'rendered completion stays unread under Settings without a card' {
        (FindId $parentId).Current.Name -clike 'Done,*' -and (FindId AgentsMode).Current.Name -ceq 'Agents, 1 needs attention' -and !(FindId ActivateNotice)
    })
    $state.expectSeen = @{ route='core-studio/t76'; turn='8' }
    ActivateFixtureWindow
    [void](WaitFor 'only main window activation marks the mounted turn seen' { !$state.expectSeen -and (FindId $parentId).Current.Name -clike 'Idle,*' })
    CloseSettings $settings
    $state.expectSeen = @{ route='core-studio/t85'; turn='0' }
    AuthorizeAttach core-studio/t85
    (Pattern $childId ([InvokePattern]::Pattern)).Invoke()
    $remoteWork['core-studio/t85'] = 'studio/t85 · worker'
    [void](WaitFor 'exact child remains highlighted in Agents' {
        $agentsMode.Current.IsSelected -and (PaneMatches core-studio/t85 $remoteWork['core-studio/t85']) -and !$state.expectSeen -and (FindId $childId).Current.ItemStatus -ceq 'Current terminal'
    })
    if ($CheckFocus) {
        CheckTerminalFocus core-studio/t85
        # First select the parent tab, then invoke its row while the gateway withholds the attach grant.
        $state.holdAttach = $true
        AuthorizeAttach core-studio/t76
        (Find-TerminalItem (FindId TerminalTabs) $viewer.Id $remoteWork['core-studio/t76']).GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
        [void](WaitFor 'pending remote attach' { $state.activeAddress -ceq 'core-studio/t76' })
        (Pattern $parentId ([InvokePattern]::Pattern)).Invoke()
        $state.catalogEdit.SetResult('grant-attach')
        CheckTerminalFocus core-studio/t76
        AuthorizeAttach core-studio/t85
        (Pattern $childId ([InvokePattern]::Pattern)).Invoke()
        CheckTerminalFocus core-studio/t85
    }
    (FindId SettingsButton).SetFocus()
    (Pattern $childId ([InvokePattern]::Pattern)).Invoke() # No second attach or seen write authorized.
    if ($CheckFocus) { CheckTerminalFocus core-studio/t85 }
    if (!$agentsMode.Current.IsSelected) { throw 'Refocusing the mounted agent left Agents mode' }
    SelectMode SpacesMode
    CheckScope core-studio Work $remoteWork core-studio/t85
    $saved = $state.layouts['core-studio'].value.spaces[0].terminals
    if (($saved -join ',') -cne 't74,t76') { throw "Expected only the direct tabs in Work, got $saved" }
    if ((Pattern MachineGroup-core-studio ([ExpandCollapsePattern]::Pattern)).Current.ExpandCollapseState -ne 'Expanded') { throw 'Jump did not expand the machine' }
    CommitTerminal $remoteWork core-studio/t74
    CommitTerminal $remoteWork core-studio/t85
    SelectSpace core-local Work $localWork t74
    SelectSpace core-studio Work $remoteWork core-studio/t85 # Remember the jumped-to child, not the first sibling.
    SelectMode AgentsMode
    $stale = Pattern AgentRow-core-local-t77 ([InvokePattern]::Pattern)
    SendCatalogEdit finish-terminal t77
    [void](WaitFor 'local agent left the roster' { !(FindId AgentRow-core-local-t77) })
    $stale.Invoke() # A click carrying the old identity, after the catalog changed. No attach/detach authorized.
    [void](WaitFor 'stale-target notice without replacing the pane' {
        (FindId Status).Current.Name -ceq 'That terminal is no longer available.' -and (PaneMatches core-studio/t85 $remoteWork['core-studio/t85'])
    })
    (Pattern $childId ([InvokePattern]::Pattern)).Invoke()
    [void](WaitFor 'refocusing the live child clears the stale-target notice' { StatusHidden })
    $state.expectDetach = $true
    $state.catalogEdit.SetResult('agent-vanished')
    [void](WaitFor 'lost parent removes its child and detaches without selecting the surviving tab' {
        !(FindId $parentId) -and !(FindId $childId) -and (PaneMatches $null '') -and (TabsMatch @($remoteWork['core-studio/t74']) '')
    })
    SelectMode SpacesMode
    $state.catalogEdit.SetResult('disconnect')
    [void](WaitFor 'disconnected machine browser is disabled' { !(FindId MachineBrowser).Current.IsEnabled })
    SelectMode AgentsMode
    [void](WaitFor 'disconnected roster is empty and disabled' {
        (FindId AgentEmpty).Current.Name -ceq 'No active agents' -and
            !(FindId AgentRoster).Current.IsEnabled -and !(FindId $childId) -and !(VisibleBadge)
    })
}

Invoke-SmokeFixture -Instant -BeforeConnect {
    ResizeFixtureInDips 920 700
    $clientWidth = (GetWindowFrameGeometry $hwnd).Client.Width
    $state.emptyLabel = WaitFor 'visible Agents label in the wide sidebar before the catalog arrives' {
        $label = FindId AgentsLabel; $browser = FindId MachineBrowser; $frame = FindId WorkspaceFrame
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
