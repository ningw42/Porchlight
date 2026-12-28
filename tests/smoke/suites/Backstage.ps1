using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/BackstageDeck.ps1"
. "$PSScriptRoot/../fixture/BackstagePicker.ps1"
. "$PSScriptRoot/../fixture/TerminalProbes.ps1"
. "$PSScriptRoot/../fixture/ToggleSidebarWithPane.ps1"
. "$PSScriptRoot/../fixture/ViewerRendererThreads.ps1"

function CheckBackstageIcon($parent, $name, $size, $label) {
    [void](WaitFor "$size DIP $name icon beside $label" {
        $text = $parent.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::NameProperty, $label))
        LeadingProgramIcon $parent $name $size $text.Current.BoundingRectangle
    })
}

function CheckCard($route) {
    [void](WaitFor "card attachment on $route" { $state.auxiliary.activeAddress -ceq $route })
    $control = (WaitForTerminalText BackstageCard $root "Fixture $route").DocumentRange.GetEnclosingElement()
    [void](WaitFor "focused card on $route over a covered pane" {
        $control.Current.HasKeyboardFocus -and $state.auxiliary.focusedAddress -ceq $route -and !$state.focusedAddress -and !$original.Current.IsEnabled
    })
    $frame = (FindId TerminalArea).Current.BoundingRectangle
    $bounds = (FindId BackstageCard).Current.BoundingRectangle
    if ([Math]::Abs($bounds.Width - .88 * $frame.Width) -gt 2 -or [Math]::Abs($bounds.Height - .88 * $frame.Height) -gt 2 -or
        [Math]::Abs($bounds.Left + $bounds.Right - $frame.Left - $frame.Right) -gt 2 -or
        [Math]::Abs($bounds.Top + $bounds.Bottom - $frame.Top - $frame.Bottom) -gt 2) { throw "Card $bounds should be centered at 88% of $frame" }
}

function InvokeButton($id) { (Pattern $id ([InvokePattern]::Pattern)).Invoke() }

function CheckGroupHeader($name) {
    $byName = [PropertyCondition]::new([AutomationElement]::NameProperty, $name)
    # The flyout can still be sliding when UIA first exposes its children.
    [void](WaitFor "group header outside selectable rows: $name" {
        $header = (FindId Results).FindFirst('Descendants', $byName)
        if (!$header -or $header.Current.IsOffscreen) { return }
        $rows = @(Results)
        foreach ($item in $rows) {
            if ($item.FindFirst('Descendants', $byName)) { throw "Group header '$name' belongs to a terminal row" }
            if ($item.Current.BoundingRectangle.IntersectsWith($header.Current.BoundingRectangle)) { return }
        }
        $rows.Count -gt 0
    })
}

# Browsing the family targets one result without attaching or taking focus from search.
$Startup = 'Default'
Invoke-SmokeFixture -Instant -BeforeConnect {
    $state.extraTargets = @{
        t85 = @{address='t85'; name='Review'; state='live'; parent='t74'}
        t86 = @{address='t86'; name='Trace'; state='live'; parent='t85'}
    }
    ActivateFixtureWindow
} -Test {
    $original = (WaitForTerminalText PaneHost $root 'Fixture t74').DocumentRange.GetEnclosingElement()
    InvokeButton SpaceBackstage
    [void](WaitFor 'parent and child in space picker' { (FindId BackstageSearch).Current.HasKeyboardFocus -and @(Results).Count -eq 2 })
    function CheckFamilyTargets([switch]$ChildOpen) {
        $parent, $child = @(Results)
        CheckPickerPaint $parent 0
        CheckPickerPaint $child 1 -Untargeted -Last -Open:$ChildOpen
        SendFixtureKey $root DownArrow
        CheckPickerPaint $parent 0 -Untargeted
        CheckPickerPaint $child 1 -Last -Open:$ChildOpen
        if (!(FindId BackstageSearch).Current.HasKeyboardFocus) { throw 'Browsing took focus from search' }
    }
    CheckFamilyTargets
    $child = @(Results)[1]
    $child.GetCurrentPattern([SelectionItemPattern]::Pattern).RemoveFromSelection()
    CheckPickerPaint $child 1 -Last
    if (FindId BackstageCard) { throw 'Browsing opened a card' }
    $state.auxiliary = [hashtable]::Synchronized(@{nextTerminal='t86'; resizeCount=0})
    SendFixtureKey $root Enter
    CheckCard t86

    InvokeButton CardSwitcher
    [void](WaitFor 'switcher opens with search focused' { (FindId BackstageSearch).Current.HasKeyboardFocus -and @(Results).Count -eq 2 })
    CheckFamilyTargets -ChildOpen

    $search = Pattern BackstageSearch ([ValuePattern]::Pattern)
    $search.SetValue('t85')
    [void](WaitFor 'filtered out the open child' { @(Results).Count -eq 1 -and @(Results)[0].Current.Name -clike 'Review, *' })
    CheckPickerPaint @(Results)[0] 0 -Last
    $search.SetValue('')
    [void](WaitFor 'open child returns without displacing parent' { @(Results).Count -eq 2 })
    $parent, $child = @(Results)
    CheckPickerPaint $parent 0
    CheckPickerPaint $child 1 -Open -Untargeted -Last
    $parent.SetFocus()
    [void](WaitFor 'keyboard focus on parent' { $parent.Current.HasKeyboardFocus })
    SendFixtureKey $root DownArrow
    [void](WaitFor 'keyboard focus on open child' { $child.Current.HasKeyboardFocus })
    CheckPickerPaint $child 1 -Open -Last
    $state.auxiliary.expectDetach = $true
    $state.auxiliary.nextTerminal = 't85'
    $parent.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    CheckCard t85
    if (FindId BackstageSearch) { throw 'Invoking a different row did not dismiss the picker' }
}

# The pane breadcrumb leads to the child's origin, not the pane covered by the card.
$Startup = 'Default'
Invoke-SmokeFixture -Instant -BeforeConnect {
    $state.extraTargets = @{ t85 = @{address='t85'; name='Review'; state='live'; parent='t76'} }
    $state.auxiliary = [hashtable]::Synchronized(@{nextTerminal='t85'; resizeCount=0})
    ActivateFixtureWindow
} -Test {
    $original = (WaitForTerminalText PaneHost $root 'Fixture t74').DocumentRange.GetEnclosingElement()
    InvokeButton SpaceBackstage
    [void](WaitFor 'sibling picker' { (FindId BackstageSearch).Current.HasKeyboardFocus })
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    [void](WaitForWithDetail 'compact search, group and two-line result' {
        param($capture)
        $search = (FindId BackstageSearch).Current.BoundingRectangle
        $list = (FindId Results).Current.BoundingRectangle
        $row = @(Results)[0].Current.BoundingRectangle
        $capture.Last = "search $search, list $list, row $row at $scale"
        [Math]::Abs($search.Width - 346 * $scale) -le 1 -and [Math]::Abs($list.Top - $search.Bottom - 4 * $scale) -le 1 -and
            (PickerHeightMatches $search.Height 32) -and (PickerHeightMatches ($row.Top - $list.Top) 20) -and (PickerHeightMatches $row.Height 40)
    })
    CheckPickerPaint @(Results)[0] 0 -Last
    $full = (FindId Results).Current.BoundingRectangle
    (Pattern BackstageSearch ([ValuePattern]::Pattern)).SetValue('absent')
    [void](WaitFor 'empty message replaces the results viewport' {
        $message = FindId Empty
        !(Results) -and $message.Current.Name -ceq 'No matching terminals' -and $message.Current.BoundingRectangle.Bottom -lt $full.Bottom
    })
    SendFixtureKey $root Enter
    (Pattern BackstageSearch ([ValuePattern]::Pattern)).SetValue('')
    [void](WaitFor 'one selectable session after clearing' { @(Results).Count -eq 1 })
    SendFixtureKey $root Enter
    [void](WaitFor 'choice dismissed picker' { !(FindId BackstageSearch) })
    CheckCard t85
    $state.auxiliary.expectDetach = $true
    AuthorizeAttach t76
    InvokeButton Crumb-session/core-local/t76
    CheckScope core-local Work $localWork t76
    CheckTerminalFocus t76
    [void](WaitFor 'pane breadcrumb dismissed the card' { !(FindId BackstageCard) -and !$state.auxiliary.activeAddress })
}

# A selected terminal follows a layout edit. Both spaces still have live children, but only the new one owns the deck.
$Startup = 'Select'
Invoke-SmokeFixture -Instant -BeforeConnect {
    $state.extraTargets = @{
        t85 = @{address='t85'; name='stays'; state='live'; parent='t74'}
        t86 = @{address='t86'; name='moves'; state='live'; parent='t76'}
    }
    ActivateFixtureWindow
} -Test {
    InvokeButton SpaceBackstage
    [void](WaitFor 'Work picker' { (FindId BackstageSearch).Current.HasKeyboardFocus -and @(Results).Count -eq 2 })
    SendCatalogEdit move-t76
    $tools.t76 = $localWork.t76
    CheckScope core-local Tools $tools t76
    [void](WaitFor 'Work picker dismissed when its deck changes to Tools' {
        !(FindId BackstageSearch) -and (FindId SpaceBackstage).Current.Name -ceq 'Space Backstage, 1'
    })
    CheckTerminalFocus t76
    InvokeButton SpaceBackstage
    [void](WaitFor 'Tools picker contains only the moved child' {
        $rows = @(Results)
        $rows.Count -eq 1 -and $rows[0].Current.Name -clike 'moves, t86,*'
    })
    SendFixtureKey $root Escape
}

# Change one set of children in complete gateway snapshots while the space picker is filtered.
$Startup = 'Browse'
Invoke-SmokeFixture -Instant -BeforeConnect {
    ResizeFixtureInDips 920 680
    $state.extraTargets = @{
        t76 = @{address='t76'; name='work sibling'; state='live'; labels=@{'porchlight.space'='sp1'}; status=@{app='pi'; state='working'}}
        t90 = @{address='t90'; state='finished'; labels=@{'porchlight.space'='gone'}}
        t91 = @{address='t91'; state='live'; name='machine only'; parent='t90'}
        t92 = @{address='t92'; state='live'; name='second'; parent='t90'}
        t93 = @{address='t93'; state='finished'; name='other pane'; parent='t74'}
    }
    foreach ($i in 1..999) {
        $id = "t$(1000 + $i)"
        $state.extraTargets[$id] = @{address=$id; state='finished'; name="child $i"; parent='t76'}
    }
    ActivateFixtureWindow
} -Test {
    $agentId = 'AgentBackstage-session/core-local/t76'
    if ((FindId SpaceBackstage) -or (FindId MachineBackstage-core-local).Current.Name -cne 'Machine Backstage, 2') {
        throw 'An empty space must not include machine-only sessions'
    }
    (Pattern AgentsMode ([SelectionItemPattern]::Pattern)).Select()
    [void](WaitFor 'working agent without a deck' { (FindId AgentRow-session/core-local/t76) -and !(FindId $agentId) })
    WithTopMostOnScreen $hwnd {
        foreach ($count in 1,12,99,100,128,999,0) {
            foreach ($i in 1..999) {
                $state.extraTargets["t$(1000 + $i)"].state = if ($i -le $count) { 'live' } else { 'finished' }
            }
            # Reconnecting a fixture machine republishes the full terminal catalog.
            SendMachineEdit reconnect core-studio
            if (!$count) {
                [void](WaitFor 'last child gone, both anchors and picker removed' { !(FindId SpaceBackstage) -and !(FindId $agentId) -and !(FindId BackstageSearch) })
                break
            }
            $space = WaitFor "space and agent counts of $count" {
                $button = FindId SpaceBackstage
                if ($button.Current.Name -ceq "Space Backstage, $count" -and (FindId $agentId).Current.Name -ceq "Agent Backstage, $count") { $button }
            }
            $agent = FindId $agentId
            CheckDeck $space Space $count
            CheckDeck $agent Agent $count 36
            CheckDeckAppearance $agent $false
            $numeral = (DeckNumeral $space).Current.BoundingRectangle
            # Keep both targets fixed across count changes until larger text actually needs more width.
            if ($count -eq 1 -or $numeral.Width -gt 24 * [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0 + 1) {
                $initialSpace = $space.Current.BoundingRectangle
                $initialAgent = $agent.Current.BoundingRectangle
            }
            if ($count -eq 1) {
                CheckDeckAppearance $space $false
                InvokeButton SpaceBackstage
                [void](WaitFor 'open picker' { (FindId BackstageSearch).Current.HasKeyboardFocus })
                (Pattern BackstageSearch ([ValuePattern]::Pattern)).SetValue('t1001')
            }
            CheckDeckAppearance $space $true
            if (!$initialSpace.Equals($space.Current.BoundingRectangle) -or !$initialAgent.Equals($agent.Current.BoundingRectangle) -or
                !$numeral.Equals((DeckNumeral $space).Current.BoundingRectangle)) {
                throw "Deck or count moved at $count sessions"
            }
            [void](WaitFor 'filtered picker retains search and focus' {
                $rows = @(Results)
                (FindId BackstageSearch).Current.HasKeyboardFocus -and $rows.Count -eq 1 -and $rows[0].Current.Name -clike 'child 1, t1001,*'
            })
            if ($count -eq 999) {
                SendFixtureKey $root Escape
                [void](WaitFor 'space picker dismissed' { !(FindId BackstageSearch) })
                # In browse mode Escape can return keyboard focus to the deck itself.
                (FindId SettingsButton).SetFocus()
                [void](WaitFor 'keyboard focus away from the deck' { (FindId SettingsButton).Current.HasKeyboardFocus })
                CheckDeckAppearance $space $false
                # One more child in a different pane: the agent count stays put, the space grows past three digits.
                $state.extraTargets.t93.state = 'live'
                SendMachineEdit reconnect core-studio
                CheckDeck $space Space 1000
                CheckDeck $agent Agent 999 36
                InvokeButton $agentId
                [void](WaitFor 'agent search' { (FindId BackstageSearch).Current.HasKeyboardFocus })
                [void](WaitForWithDetail 'flat picker fits whole rows and scrolls the rest' {
                    param($capture)
                    $list = FindId Results
                    $first = @(Results $list)[0].Current.BoundingRectangle
                    $height = $list.Current.BoundingRectangle.Height
                    $capture.Last = "first $first, viewport $height"
                    (PickerHeightMatches $first.Height 40) -and
                        [Math]::Abs([Math]::IEEERemainder($height, $first.Height)) -le 1 -and
                        $list.GetCurrentPattern([ScrollPattern]::Pattern).Current.VerticallyScrollable
                })
                (Pattern BackstageSearch ([ValuePattern]::Pattern)).SetValue('other pane')
                [void](WaitFor 'agent excludes the sibling pane' { @(Results).Count -eq 0 })
                SendAgentEvent status t76 @{status=@{app='pi';state='idle'}}
                # WinUI dismisses a flyout when its placement target leaves the tree during regrouping.
                [void](WaitFor 'Done agent reappears without a stale picker' {
                    $done = FindId AgentGroup-Done
                    $done -and (FindId $agentId $done) -and !(FindId BackstageSearch)
                })
                (FindId SettingsButton).SetFocus()
                CheckDeckAppearance $agent $false
                InvokeButton $agentId
                [void](WaitFor 'regrouped agent can reopen its picker' { (FindId BackstageSearch).Current.HasKeyboardFocus })
                CheckDeckAppearance $agent $true
                $state.extraTargets.t93.state = 'finished'
            }
        }
        (Pattern SpacesMode ([SelectionItemPattern]::Pattern)).Select()
        $machine = WaitFor 'machine deck survived' { FindId MachineBackstage-core-local }
        CheckDeck $machine Machine 2
        CheckDeckAppearance $machine $false
        InvokeButton MachineBackstage-core-local
        [void](WaitFor 'only machine-origin sessions' {
            $names = @(Results).Current.Name
            $names.Count -eq 2 -and ($names -clike 'machine only, t91,*') -and ($names -clike 'second, t92,*')
        })
        CheckDeckAppearance $machine $true
        SendFixtureKey $root Escape
    }
}

# When the last origin pane exits, keep its children in the open space picker as a flat list.
$Startup = 'Browse'
Invoke-SmokeFixture -BeforeConnect {
    $state.extraTargets = @{ t85 = @{address='t85'; name='Review'; state='live'; parent='t74'} }
    ActivateFixtureWindow
} -Test {
    # At default text size this leaves ~97 DIPs below the anchor: enough for a
    # flat row, but not a heading plus its first row. Test the first opening.
    ResizeFixtureInDips 920 146
    InvokeButton SpaceBackstage
    [void](WaitFor 'fresh grouped picker opens beside the deck' {
        $field = FindId BackstageSearch
        $field -and $field.Current.HasKeyboardFocus -and
            $field.Current.BoundingRectangle.Right -lt (FindId SpaceBackstage).Current.BoundingRectangle.Left
    })
    ResizeFixtureInDips 920 620
    [void](WaitFor 'search restored below the deck' {
        $field = FindId BackstageSearch
        $field -and $field.Current.HasKeyboardFocus -and
            $field.Current.BoundingRectangle.Top -gt (FindId SpaceBackstage).Current.BoundingRectangle.Bottom
    })
    CheckGroupHeader pwsh
    $grouped = (FindId Results).Current.BoundingRectangle.Height
    SendCatalogEdit finish-terminal t74
    [void](WaitFor 'flat Backstage after the only origin exits, without attaching' {
        $list = FindId Results
        $rows = @(Results)
        $list -and $rows.Count -eq 1 -and $rows[0].Current.Name -clike 'Review, t85,*' -and
            (PickerHeightMatches ($grouped - $list.Current.BoundingRectangle.Height) 20) -and
            [Math]::Abs($list.Current.BoundingRectangle.Height - $rows[0].Current.BoundingRectangle.Height) -le 1 -and
            !(FindId TerminalTab-tab/core-local/t74) -and (FindId TerminalTab-tab/core-local/t76) -and
            !$list.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::NameProperty, 'Orphans')) -and
            !$list.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::NameProperty, 'pwsh')) -and
            (PaneMatches $null '')
    })
    SendFixtureKey $root Escape
}

# A bare local locator alone cannot tell which machine runs a remote agent's child.
Invoke-SmokeFixture -BeforeConnect {
    $state.extraTargets = @{
        'core-studio/t74' = @{address='studio/t74'; name='remote twin'; state='live'; status=@{app='pi'; state='working'}}
        t85 = @{address='t85'; name='local helper'; state='live'; parent='studio/t74'}
    }
    ActivateFixtureWindow
} -Test {
    (Pattern AgentsMode ([SelectionItemPattern]::Pattern)).Select()
    InvokeButton AgentBackstage-session/core-studio/t74
    [void](WaitFor 'local execution cue in remote agent picker' {
        $row = @(Results)[0]
        $row -and $row.Current.Name -clike 'local helper, t85,*' -and
            (HasExecutionBadge $row LocalExecutionIcon $localHostName)
    })
    SendAgentEvent status studio/t74 @{status=$null}
    [void](WaitFor 'agent deck and picker disappear when its pane stops reporting as an agent' {
        !(FindId AgentRow-session/core-studio/t74) -and !(FindId BackstageSearch)
    })
}

# A switch can lose its target while the old card is still detaching. In
# browse mode there is no pane selection to supply a status instead.
Invoke-SmokeFixture -BeforeConnect {
    $state.extraTargets = @{
        t85 = @{address='t85'; name='Review'; state='live'; parent='t74'}
        t86 = @{address='t86'; name='Trace'; state='live'; parent='t85'}
    }
    $state.auxiliary = [hashtable]::Synchronized(@{nextTerminal='t86'; resizeCount=0})
    ActivateFixtureWindow
} -Test {
    InvokeButton SpaceBackstage
    [void](WaitFor 'browse picker' { (FindId BackstageSearch).Current.HasKeyboardFocus -and @(Results).Count -eq 2 })
    SendFixtureKey $root DownArrow
    SendFixtureKey $root Enter
    [void](WaitForTerminalText BackstageCard $root 'Fixture t86')
    $state.auxiliary.expectDetach = $state.auxiliary.holdClose = $true
    InvokeButton Crumb-session/core-local/t85
    [void](WaitFor 'switch waiting for outgoing card CLOSE' { $state.auxiliary.awaitingAck })
    SendCatalogEdit finish-terminal t85
    [void](WaitFor 'switch target exited' { (FindId SpaceBackstage).Current.Name -ceq 'Space Backstage, 1' })
    SendCatalogEdit ack-auxiliary
    [void](WaitFor 'failed switch dismissed the card' { !(FindId BackstageCard) })
    if ((FindId Status).Current.Name -cne 'That terminal or machine is no longer available.') {
        throw 'Automatic card dismissal erased the Backstage error while browsing'
    }
}

$Startup = 'Default'
# A pane diagnostic belongs behind the card, including its retained exit banner.
Invoke-SmokeFixture -Instant -BeforeConnect {
    $state.extraTargets = @{ t85 = @{address='t85'; name='Review'; state='live'; parent='t74'} }
    $state.auxiliary = [hashtable]::Synchronized(@{nextTerminal='t85'; resizeCount=0})
    ActivateFixtureWindow
} -Test {
    $notice = 'Terminal stream lost; no program exit confirmed.'
    SendCatalogEdit stream-end t74 @{reason='holder_lost'}
    [void](WaitFor 'pane stream loss' { (FindId Status).Current.Name -ceq $notice })
    $toggle.Toggle()
    [void](WaitFor 'pane notice before card open' { (FindId PaneStatus).Current.Name -ceq $notice })
    InvokeButton SpaceBackstage
    [void](WaitFor 'picker over disconnected pane' { (FindId BackstageSearch).Current.HasKeyboardFocus })
    SendFixtureKey $root Enter
    [void](WaitForTerminalText BackstageCard $root 'Fixture t85')
    if (FindId PaneStatus) { throw 'Pane notice overlaps the Backstage terminal' }
    $toggle.Toggle()
    [void](WaitFor 'sidebar retains the pane notice' { (FindId Status).Current.Name -ceq $notice })
    $toggle.Toggle()
    [void](WaitFor 'sidebar collapsed over live card' { !(FindId MachineBrowser) })
    if (FindId PaneStatus) { throw 'Collapsing the sidebar put the pane notice over the card' }
    SendCatalogEdit stream-end t85 @{reason='exited'; exit_code=0}
    [void](WaitFor 'card exit banner' { FindId DismissExit })
    if (FindId PaneStatus) { throw 'Pane notice overlaps the exit banner' }
    InvokeButton DismissExit
    [void](WaitFor 'pane notice restored on dismissal' {
        !(FindId BackstageCard) -and (FindId PaneStatus).Current.Name -ceq $notice
    })
}

# Invoking the active space raises ItemClick without changing the selection.
Invoke-SmokeFixture -BeforeConnect {
    $state.extraTargets = @{ t85 = @{address='t85'; name='Review'; state='live'; parent='t74'} }
    $state.auxiliary = [hashtable]::Synchronized(@{nextTerminal='t85'; resizeCount=0})
    ActivateFixtureWindow
} -Test {
    $original = (WaitForTerminalText PaneHost $root 'Fixture t74').DocumentRange.GetEnclosingElement()
    InvokeButton SpaceBackstage
    [void](WaitFor 'picker ready' { (FindId BackstageSearch).Current.HasKeyboardFocus })
    SendFixtureKey $root Enter
    CheckCard t85
    $state.auxiliary.expectDetach = $true
    $work = SpaceItem core-local Work
    if (!(SpacePattern core-local Work).Current.IsSelected) { throw 'Work was not selected before invocation' }
    if ($CheckFocus) {
        $work.SetFocus()
        [void](WaitFor 'focus on active space' { $work.Current.HasKeyboardFocus })
        SendFixtureKey $root Enter # Must not type into the pane being uncovered.
    } else {
        $work.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    }
    [void](WaitFor 'invoking Work dismisses the card without replacing the pane' {
        !(FindId BackstageCard) -and !$state.auxiliary.activeAddress -and $original.Current.IsEnabled -and $original.Current.HasKeyboardFocus
    })
    CheckScope core-local Work $localWork t74
}

Invoke-SmokeFixture -BeforeConnect {
    $state.extraTargets = @{
        'core-studio/t85' = @{ address='studio/t85'; name='worker'; state='live'; parent='t74'; cwd='/build'; status=@{app='codex'; state='blocked'} }
    }
} -Test {
    $original = (WaitForTerminalText PaneHost $root 'Fixture t74').DocumentRange.GetEnclosingElement()
    [void](WaitFor 'one child on Space stack' { (FindId SpaceBackstage).Current.Name -ceq 'Space Backstage, 1' })
    $original.SetFocus()
    ActivateFixtureWindow
    InvokeButton SpaceBackstage
    [void](WaitFor 'single-item picker with remote execution cue before attaching' {
        $row = @(Results)[0]
        (FindId BackstageSearch).Current.HasKeyboardFocus -and $row.Current.Name -like 'worker, studio/t85*' -and
            (HasExecutionBadge $row RemoteExecutionIcon studio)
    })
    if (FindId BackstageCard) { throw 'A single item bypassed the picker' }
    CheckGroupHeader pwsh
    CheckBackstageIcon @(Results)[0] Codex 16 worker
    (Pattern BackstageSearch ([ValuePattern]::Pattern)).SetValue('no match')
    [void](WaitFor 'filtered out worker' { @(Results).Count -eq 0 })
    (Pattern BackstageSearch ([ValuePattern]::Pattern)).SetValue('CoDeX')
    [void](WaitFor 'worker matched by program name with locality intact' {
        $row = @(Results)[0]
        $row -and (HasExecutionBadge $row RemoteExecutionIcon studio) -and (FindId ProgramIcon $row).Current.Name -ceq 'Codex' -and
            $row.Current.Name -clike 'worker, studio/t85, /build, Codex, On studio*' -and
            $row.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::NameProperty, 'studio/t85 · Codex'))
    })
    SendFixtureKey $root Escape
    CheckTerminalFocus t74
    InvokeButton SpaceBackstage
    [void](WaitFor 'search focus' { (FindId BackstageSearch).Current.HasKeyboardFocus })
    $state.auxiliary = $aux = [hashtable]::Synchronized(@{ nextTerminal='core-studio/t85'; resizeCount=0; holdAttach=$true })
    SendFixtureKey $root Enter
    [void](WaitFor 'withheld card grant' { !$aux.holdAttach })
    $settings = FindId SettingsButton
    $settings.SetFocus()
    SendCatalogEdit grant-attach
    $child = (WaitForTerminalText BackstageCard $root 'Fixture core-studio/t85').DocumentRange.GetEnclosingElement()
    if (!$settings.Current.HasKeyboardFocus) { throw 'A late card attachment stole focus' }
    $child.SetFocus()
    CheckCard core-studio/t85
    $switcher = FindId CardSwitcher
    CheckBackstageIcon $switcher Codex 14 worker
    if ($switcher.Current.Name -cne 'studio · worker' -or
        (FindId ExecutionMachine).Current.BoundingRectangle.Right -ge (FindId ProgramIcon $switcher).Current.BoundingRectangle.Left) {
        throw 'Missing remote execution cue before the icon'
    }
    SendMachineEdit rename core-studio -Name lab
    [void](WaitFor 'renamed execution host on the same focused Backstage card' {
        (FindId CardSwitcher).Current.Name -ceq 'lab · worker' -and (FindId Crumb-session/core-local/t74) -and $child.Current.HasKeyboardFocus
    })
    CheckCard core-studio/t85
    $aux.expectInputByte = 27
    SendFixtureKey $root Escape
    [void](WaitFor 'Escape passes through to the card' { $null -eq $aux.expectInputByte })
    ToggleSidebarWithPane
    CheckCard core-studio/t85
    $aux.expectDetach = $true
    InvokeButton DismissBackstage
    CheckTerminalFocus t74
    if (!$original.Current.IsEnabled -or !$original.Current.HasKeyboardFocus) { throw 'Dismissal replaced the covered terminal view' }

    # The card can outlive both its own process and its last live ancestor.
    InvokeButton SpaceBackstage
    [void](WaitFor 'search while sidebar collapsed' { (FindId BackstageSearch).Current.HasKeyboardFocus })
    $aux.nextTerminal = 'core-studio/t85'
    SendFixtureKey $root Enter
    CheckCard core-studio/t85
    SendCatalogEdit finish-terminal,stream-end core-studio/t85 @{reason='exited'; exit_code=0}
    [void](WaitFor 'retained final output with a live origin pane' { (FindId DismissExit) -and (FindId Crumb-session/core-local/t74) })
    AuthorizeAttach t76
    SendCatalogEdit stream-end,finish-terminal t74 @{reason='exited'; exit_code=0}
    [void](WaitFor 'no stale origin pane link on the exit banner' { (PaneMatches t76 $localWork.t76) -and !(FindId Crumb-session/core-local/t74) })
    [void](WaitForTerminalText BackstageCard $root 'Fixture core-studio/t85')
    InvokeButton DismissExit
    CheckTerminalFocus t76
}

# An agent picker on a different machine shows the origin above the Local pane.
Invoke-SmokeFixture -BeforeConnect {
    $state.extraMachines = @(@{id='core-dialing'; name='dialing'; state='connecting'})
    $state.extraTargets = @{
        'core-studio/t74' = @{address='studio/t74'; name='remote twin'; state='live'; status=@{app='pi'; state='working'}}
        'core-studio/t85' = @{address='studio/t85'; name='helper'; state='live'; parent='studio/t74'}
    }
    $state.auxiliary = [hashtable]::Synchronized(@{nextTerminal='core-studio/t85'; resizeCount=0})
    ActivateFixtureWindow
} -Test {
    $original = (WaitForTerminalText PaneHost $root 'Fixture t74').DocumentRange.GetEnclosingElement()
    $original.SetFocus()
    (Pattern AgentsMode ([SelectionItemPattern]::Pattern)).Select()
    InvokeButton AgentBackstage-session/core-studio/t74
    [void](WaitFor 'remote picker' { (FindId BackstageSearch).Current.HasKeyboardFocus -and @(Results).Count -eq 1 })
    $row = @(Results)[0]
    CheckPickerPaint $row 0 -Last
    if ((FindId LocalExecutionIcon $row) -or (FindId RemoteExecutionIcon $row)) { throw 'Same-machine row has an execution badge' }
    SendFixtureKey $root Enter
    CheckCard core-studio/t85
    $child = (WaitForTerminalText BackstageCard $root 'Fixture core-studio/t85').DocumentRange.GetEnclosingElement()
    SendMachineEdit rename core-studio -Name atlas
    [void](WaitFor 'updated origin breadcrumb on the mounted card' {
        $card = FindId BackstageCard
        $card -and $card.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::NameProperty, 'atlas')) -and
            (FindId Crumb-session/core-studio/t74) -and $child.Current.HasKeyboardFocus
    })
    CheckCard core-studio/t85
    SendMachineEdit drop core-studio -Status unreachable
    [void](WaitFor 'drop dismisses the card and restores the covered Local pane' {
        !(FindId BackstageCard) -and !$state.auxiliary.activeAddress -and $original.Current.IsEnabled -and $original.Current.HasKeyboardFocus
    })
    (Pattern SpacesMode ([SelectionItemPattern]::Pattern)).Select()
    CheckScope core-local Work $localWork t74
}

Invoke-SmokeFixture -Instant -BeforeConnect {
    $state.layouts = [hashtable]::Synchronized(@{})
    $state.extraTargets = @{
        t75 = @{address='t75'; name='Personal agent'; state='live'; labels=@{'porchlight.space'='sp2'}; status=@{app='pi'; state='working'}}
        t83 = @{address='t83'; name='Review'; state='live'; parent='t75'; argv=@('nvim')}
        t84 = @{address='t84'; name='Trace'; state='finished'; parent='t83'}
        t85 = @{address='t85'; name='Shell'; state='live'; parent='t84'; cwd='/somewhere'; labels=@{'porchlight.space'='sp1'}}
        t86 = @{address='t86'; name='Helper'; state='live'; parent='t75'}
    }
} -Test {
    $original = (WaitForTerminalText PaneHost $root 'Fixture t74').DocumentRange.GetEnclosingElement()
    $original.SetFocus()
    ActivateFixtureWindow
    (Pattern AgentsMode ([SelectionItemPattern]::Pattern)).Select()
    $row = WaitFor 'agent in Personal' { FindId AgentRow-session/core-local/t75 }
    $row.SetFocus()
    InvokeButton AgentBackstage-session/core-local/t75
    [void](WaitFor 'agent picker for all live descendants' { (FindId BackstageSearch).Current.HasKeyboardFocus -and @(Results).Count -eq 3 })
    (Pattern BackstageSearch ([ValuePattern]::Pattern)).SetValue('ReVieW')
    [void](WaitFor 'filter by live ancestor, omitting the finished hop' { @(Results).Count -eq 2 -and @(Results)[1].Current.Name -like 'Shell, t85*' })
    $state.auxiliary = $aux = [hashtable]::Synchronized(@{ nextTerminal='t85'; resizeCount=0; holdAttach=$true })
    SendFixtureKey $root DownArrow
    SendFixtureKey $root Enter
    [void](WaitFor 'pending card attach without switching Spaces' { !$aux.holdAttach -and !$original.Current.IsEnabled -and (FindId Crumb-session/core-local/t75) -and (FindId Crumb-session/core-local/t83) -and !(FindId Crumb-session/core-local/t84) })
    CheckBackstageIcon (FindId Crumb-session/core-local/t75) Pi 14 'Personal agent'
    CheckBackstageIcon (FindId Crumb-session/core-local/t83) Neovim 14 Review
    $icons = (FindId BackstageCard).FindAll('Descendants', [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, 'ProgramIcon'))
    if ($icons.Count -ne 3) { throw 'Only the switcher and the two session crumbs should have icons' }
    SendAgentEvent status t74 @{status=@{state='working'}}
    [void](WaitFor 'covered pane working' { (FindId AgentRow-session/core-local/t74).Current.Name -like 'Working,*' })
    SendAgentEvent status t74 @{status=@{state='idle'}}
    SendAgentEvent turn t74 @{turn=1}
    [void](WaitFor 'covered completion is unread with foreground notice above veil' { (FindId AgentRow-session/core-local/t74).Current.Name -like 'Done,*' -and (FindId ActivateNotice) })
    SendCatalogEdit grant-attach
    CheckCard t85
    InvokeButton CardSwitcher
    [void](WaitFor 'card picker for the Personal agent over Work' { (FindId BackstageSearch).Current.HasKeyboardFocus -and @(Results).Count -eq 3 })
    CheckPickerPaint @(Results)[0] 0
    $marked = @(Results)[1]
    $leading = (FindId ProgramIcon $marked).Current.BoundingRectangle
    SendFixtureKey $root DownArrow
    CheckPickerPaint $marked 1 -Open
    if ($marked.Current.Name -cnotlike 'Shell, *' -or !(FindId ProgramIcon $marked).Current.BoundingRectangle.Equals($leading)) {
        throw 'Targeting the open Shell row changed its identity or shifted the icon'
    }
    SendAgentEvent status t75 @{status=$null}
    [void](WaitFor 'agent shortcut disappears without dismissing the card picker' {
        !(FindId AgentRow-session/core-local/t75) -and (FindId BackstageSearch).Current.HasKeyboardFocus -and @(Results).Count -eq 3
    })
    SendFixtureKey $root Escape
    CheckCard t85
    InvokeButton CardSwitcher
    [void](WaitFor 'switcher steps down to grouped Space scope' { (FindId BackstageSearch).Current.HasKeyboardFocus -and @(Results).Count -eq 3 })
    SendFixtureKey $root Escape
    CheckCard t85
    SendCatalogEdit finish-terminal t75
    [void](WaitFor 'closed Space steps down without replay' { !(FindId Crumb-session/core-local/t75) -and (FindId Crumb-session/core-local/t83) -and !($state.layouts['core-local'].value.spaces.id -contains 'sp2') })
    CheckCard t85
    $aux.expectDetach = $true
    $aux.nextTerminal = 't83'
    InvokeButton Crumb-session/core-local/t83
    CheckCard t83
    SendCatalogEdit finish-terminal t83
    CursorProbe t83 ([byte[]]([Text.Encoding]::UTF8.GetBytes('Final: ') + 0xe2)) '' 'to credit a partial UTF-8 scalar before exit'
    SendCatalogEdit stream-end t83 @{reason='exited'; exit_code=7}
    [void](WaitFor 'exit banner' { (FindId ExitMessage).Current.Name -eq 'Program exited (code 7).' })
    [void](WaitForTerminalText BackstageCard $root @('Fixture t83', "Final: `u{FFFD}"))
    if ($original.Current.IsEnabled -or $state.focusedAddress) { throw 'Exit redirected input to the covered pane' }
    InvokeButton DismissExit
    CheckTerminalFocus t74
    [void](WaitFor 'dismissal watches the same pane' { (FindId AgentRow-session/core-local/t74).Current.Name -like 'Idle,*' -and !(FindId ActivateNotice) })
    (Pattern SpacesMode ([SelectionItemPattern]::Pattern)).Select()
    [void](WaitFor 'remaining two children on Machine stack' { (FindId MachineBackstage-core-local).Current.Name -ceq 'Machine Backstage, 2' })
    InvokeButton MachineBackstage-core-local
    [void](WaitFor 'machine picker' { (FindId BackstageSearch).Current.HasKeyboardFocus -and @(Results).Count -eq 2 })
    CheckPickerPaint @(Results)[0] 0
    $aux.nextTerminal = 't85'
    SendFixtureKey $root Enter
    CheckCard t85
    $aux.expectDetach = $true
    (Pattern AgentsMode ([SelectionItemPattern]::Pattern)).Select()
    InvokeButton AgentRow-session/core-local/t74
    CheckTerminalFocus t74
    if (FindId BackstageCard) { throw 'Explicit navigation left the card open' }
}

# Visited panes keep their terminal views while Backstage cards share one renderer and one attachment slot.
Invoke-SmokeFixture -BeforeConnect {
    $state.extraTargets = @{}
    foreach ($n in 81..100) {
        $state.extraTargets["t$n"] = @{address="t$n"; name="child $n"; state='live'; parent='t74'}
    }
    $state.auxiliary = [hashtable]::Synchronized(@{resizeCount=0})
    ActivateFixtureWindow
} -Test {
    CommitTerminal $localWork t76
    CommitTerminal $localWork t74
    $original = (WaitForTerminalText PaneHost $root 'Fixture t74').DocumentRange.GetEnclosingElement()
    function SelectChild($n) {
        [void](WaitFor 'switcher open' { (FindId BackstageSearch).Current.HasKeyboardFocus })
        (Pattern BackstageSearch ([ValuePattern]::Pattern)).SetValue("child $n")
        [void](WaitFor 'one matching child' { @(Results).Count -eq 1 })
        $state.auxiliary.nextTerminal = "t$n"
        SendFixtureKey $root Enter
        CheckCard "t$n"
    }
    foreach ($n in 81..88) {
        if ($n -eq 81) { InvokeButton SpaceBackstage }
        else { $state.auxiliary.expectDetach = $true; InvokeButton CardSwitcher }
        SelectChild $n
        if ([ViewerRendererThreads]::Count($viewer) -ne 3) { throw 'Expected two retained pane renderers and one Backstage renderer' }
    }
    $state.auxiliary.expectDetach = $true
    InvokeButton DismissBackstage
    CheckTerminalFocus t74
    [void](WaitFor 'only the two retained pane renderers after dismissal' { !$state.auxiliary.activeAddress -and [ViewerRendererThreads]::Count($viewer) -eq 2 })

    InvokeButton SpaceBackstage
    SelectChild 81
    $toggle.Toggle()
    [void](WaitFor 'sidebar hidden before gateway loss' { !(FindId MachineBrowser) })
    SendCatalogEdit disconnect -NoWait
    [void](WaitFor 'disconnect clears Backstage and the terminal area and shows the status' {
        $status = FindId PaneStatus
        $status -and !$status.Current.IsOffscreen -and $status.Current.Name -like 'Connection lost*' -and
            !(FindId BackstageCard) -and !(FindId TerminalTabs).Current.IsEnabled -and (PaneMatches $null '')
    })
    [void](WaitFor 'all three renderers retire after gateway loss' { [ViewerRendererThreads]::Count($viewer) -eq 0 })
    $toggle.Toggle()
    [void](WaitFor 'disconnect moves to the sidebar' { (FindId Status).Current.Name -like 'Connection lost*' -and !(FindId PaneStatus) })
    $toggle.Toggle()
    [void](WaitFor 'disconnect remains visible after collapsing the sidebar' { (FindId PaneStatus).Current.Name -like 'Connection lost*' })
}

# Only the live target's origin can supply a missing placement. Neither an
# unrelated layout nor an unresponsive origin can suppress the error forever.
foreach ($withheld in 'core-studio', 'core-local') {
    Invoke-SmokeFixture -SelectAddress 'studio/t85' -ExpectUnavailable -BeforeConnect {
        $state.withholdLayout = $withheld
        $state.extraTargets = @{
            t89 = @{address='t89'; state='live'}
            'core-studio/t85' = @{address='studio/t85'; state='live'; parent=$(if ($withheld -eq 'core-local') { 't74' } else { 't89' })}
        }
    } -Test {
        [void](WaitFor "withheld layout on $withheld" { $state.layoutWithheld })
        if (FindId BackstageCard) { throw 'An unknown placement opened a card' }
    }
}

Invoke-SmokeFixture -SelectAddress 'studio/t85' -BeforeConnect {
    $state.delayLocalLayout = $true
    $state.layouts = [hashtable]::Synchronized(@{})
    $state.extraTargets = @{
        'core-studio/t85' = @{address='studio/t85'; name='helper'; state='live'; parent='t74'}
        t86 = @{address='t86'; name='sibling child'; state='live'; parent='t76'}
    }
    $state.auxiliary = [hashtable]::Synchronized(@{nextTerminal='core-studio/t85'; resizeCount=0})
    (FindId SidebarToggle).SetFocus()
    ActivateFixtureWindow
} -Test {
    $original = (WaitForTerminalText PaneHost $root 'Fixture t74').DocumentRange.GetEnclosingElement()
    CheckCard core-studio/t85
    AuthorizeAttach t76
    SendCatalogEdit finish-terminal,stream-end t74 @{reason='exited'; exit_code=0}
    [void](WaitFor 'covered tab handoff' { PaneMatches t76 $localWork.t76 })
    $original = (WaitForTerminalText PaneHost $root 'Fixture t76').DocumentRange.GetEnclosingElement()
    CheckCard core-studio/t85
    if (FindId Crumb-session/core-local/t74) { throw 'The exited session still has a pane breadcrumb' }
    InvokeButton CardSwitcher
    [void](WaitFor 'switcher search after handoff' { (FindId BackstageSearch).Current.HasKeyboardFocus })
    CheckGroupHeader 'work sibling'
    CheckGroupHeader Orphans
    [void](WaitFor 'both headings and their complete rows fit in the switcher' {
        $rows = @(Results)
        $last = $rows[1].Current.BoundingRectangle
        (PickerHeightMatches $last.Height 40) -and [Math]::Abs($last.Bottom - (FindId Results).Current.BoundingRectangle.Bottom) -le 1
    })
    $rows = @(Results)
    if ($rows.Count -ne 2 -or $rows[0].Current.Name -notlike 'sibling child,*' -or $rows[0].Current.Name -like '*Open in card*' -or
        $rows[1].Current.Name -notlike 'helper,*Open in card') { throw 'Expected highlighted pane before the open orphan' }
    SendFixtureKey $root DownArrow
    [void](WaitFor 'Down skips the Orphans header' { $rows[1].GetCurrentPattern([SelectionItemPattern]::Pattern).Current.IsSelected })
    SendFixtureKey $root UpArrow
    [void](WaitFor 'Up returns to the live group' { $rows[0].GetCurrentPattern([SelectionItemPattern]::Pattern).Current.IsSelected })
    (Pattern BackstageSearch ([ValuePattern]::Pattern)).SetValue('studio/t85')
    [void](WaitFor 'filtered Orphans group only' { @(Results).Count -eq 1 -and @(Results)[0].Current.Name -like 'helper,*' })
    CheckGroupHeader Orphans
    (Pattern BackstageSearch ([ValuePattern]::Pattern)).SetValue('')
    [void](WaitFor 'clearing the filter keeps the selected child in its group' {
        $matches = @(Results)
        $matches.Count -eq 2 -and $matches[1].Current.Name -like 'helper,*' -and
            $matches[1].GetCurrentPattern([SelectionItemPattern]::Pattern).Current.IsSelected
    })
    $matches = @(Results)
    $matches[1].SetFocus()
    [void](WaitFor 'keyboard focus on the open card result' { $matches[1].Current.HasKeyboardFocus })
    SendFixtureKey $root UpArrow
    [void](WaitFor 'focus and highlight move together past Orphans' {
        $matches[0].Current.HasKeyboardFocus -and $matches[0].GetCurrentPattern([SelectionItemPattern]::Pattern).Current.IsSelected -and
            $matches[1].Current.Name -like '*Open in card'
    })
    SendFixtureKey $root Escape
    CheckCard core-studio/t85
    $state.holdAttach = $true
    AuthorizeAttach t75
    SendCatalogEdit stream-end,finish-terminal t76 @{reason='exited'; exit_code=0}
    [void](WaitFor 'space handoff behind the card' { !$state.holdAttach -and $state.auxiliary.focusedAddress -ceq 'core-studio/t85' })
    $state.auxiliary.expectDetach = $true
    InvokeButton DismissBackstage
    [void](WaitFor 'card dismissed before the successor is ready' { !$state.auxiliary.activeAddress })
    SendCatalogEdit grant-attach
    CheckTerminalFocus t75
}
