using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/TerminalProbes.ps1"
. "$PSScriptRoot/../fixture/ToggleSidebarWithViewer.ps1"
. "$PSScriptRoot/../fixture/ViewerRendererThreads.ps1"

function CheckCard($route) {
    [void](WaitFor "card attachment on $route" { $state.auxiliary.activeAddress -ceq $route })
    $control = (WaitForTerminalText BackstageCard $root "Fixture $route").DocumentRange.GetEnclosingElement()
    [void](WaitFor "focused card on $route over a covered workspace" {
        $control.Current.HasKeyboardFocus -and $state.auxiliary.focusedAddress -ceq $route -and !$state.focusedAddress -and !$original.Current.IsEnabled
    })
    $frame = (FindId WorkspaceFrame).Current.BoundingRectangle
    $bounds = (FindId BackstageCard).Current.BoundingRectangle
    if ([Math]::Abs($bounds.Width - .88 * $frame.Width) -gt 2 -or [Math]::Abs($bounds.Height - .88 * $frame.Height) -gt 2 -or
        [Math]::Abs($bounds.Left + $bounds.Right - $frame.Left - $frame.Right) -gt 2 -or
        [Math]::Abs($bounds.Top + $bounds.Bottom - $frame.Top - $frame.Bottom) -gt 2) { throw "Card $bounds should be centered at 88% of $frame" }
}

function InvokeButton($id) { (Pattern $id ([InvokePattern]::Pattern)).Invoke() }

function Results {
    $list = FindId Results
    if ($list) { $list.FindAll('Descendants', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty,[ControlType]::ListItem)) }
}

function HasExecutionBadge($row, $icon, $machine) {
    $badges = $row.FindAll('Descendants', [PropertyCondition]::new([AutomationElement]::NameProperty, $machine))
    $badges.Count -eq 1 -and $badges[0].Current.AutomationId -ceq $icon -and !$badges[0].Current.IsOffscreen
}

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

# When the last origin pane exits, keep its children in the open space picker as a flat list.
$Startup = 'Browse'
Invoke-SmokeFixture -BeforeConnect {
    $state.extraTargets = @{ t85 = @{address='t85'; name='Review'; state='live'; parent='t74'} }
    ActivateFixtureWindow
} -Test {
    InvokeButton SpaceBackstage
    CheckGroupHeader pwsh
    SendCatalogEdit finish-terminal t74
    [void](WaitFor 'flat Backstage after the only origin exits, without attaching' {
        $list = FindId Results
        $rows = @(Results)
        $list -and $rows.Count -eq 1 -and $rows[0].Current.Name -ceq 'Review, t85' -and
            !(FindId TerminalTab-tab/core-local/t74) -and (FindId TerminalTab-tab/core-local/t76) -and
            !$list.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::NameProperty, 'Closed Terminals')) -and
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
        $row -and $row.Current.Name -ceq 'local helper, t85' -and
            (HasExecutionBadge $row LocalExecutionIcon Local)
    })
    SendFixtureKey $root Escape
}

# A switch can lose its target while the old card is still detaching. In
# browse mode there is no workspace selection to supply a status instead.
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
# A workspace diagnostic belongs behind the card, including its retained exit banner.
Invoke-SmokeFixture -Instant -BeforeConnect {
    $state.extraTargets = @{ t85 = @{address='t85'; name='Review'; state='live'; parent='t74'} }
    $state.auxiliary = [hashtable]::Synchronized(@{nextTerminal='t85'; resizeCount=0})
    ActivateFixtureWindow
} -Test {
    $notice = 'Terminal stream lost; no program exit confirmed.'
    SendCatalogEdit stream-end t74 @{reason='holder_lost'}
    [void](WaitFor 'workspace stream loss' { (FindId Status).Current.Name -ceq $notice })
    $toggle.Toggle()
    [void](WaitFor 'workspace notice before card open' { (FindId WorkspaceStatus).Current.Name -ceq $notice })
    InvokeButton SpaceBackstage
    [void](WaitFor 'picker over disconnected pane' { (FindId BackstageSearch).Current.HasKeyboardFocus })
    SendFixtureKey $root Enter
    [void](WaitForTerminalText BackstageCard $root 'Fixture t85')
    if (FindId WorkspaceStatus) { throw 'Workspace notice overlaps the Backstage terminal' }
    $toggle.Toggle()
    [void](WaitFor 'sidebar retains the workspace notice' { (FindId Status).Current.Name -ceq $notice })
    $toggle.Toggle()
    [void](WaitFor 'sidebar collapsed over live card' { !(FindId MachineBrowser) })
    if (FindId WorkspaceStatus) { throw 'Collapsing the sidebar put the workspace notice over the card' }
    SendCatalogEdit stream-end t85 @{reason='exited'; exit_code=0}
    [void](WaitFor 'card exit banner' { FindId DismissExit })
    if (FindId WorkspaceStatus) { throw 'Workspace notice overlaps the exit banner' }
    InvokeButton DismissExit
    [void](WaitFor 'workspace notice restored on dismissal' {
        !(FindId BackstageCard) -and (FindId WorkspaceStatus).Current.Name -ceq $notice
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
    if ((FindId CardSwitcher).Current.Name -notlike '*studio*') { throw 'Missing remote execution cue' }
    SendMachineEdit rename core-studio -Name lab
    [void](WaitFor 'renamed execution host on the same focused Backstage card' {
        (FindId CardSwitcher).Current.Name -ceq 'lab · worker' -and (FindId Crumb-session/core-local/t74) -and $child.Current.HasKeyboardFocus
    })
    CheckCard core-studio/t85
    $aux.expectInputByte = 27
    SendFixtureKey $root Escape
    [void](WaitFor 'Escape passes through to the card' { $null -eq $aux.expectInputByte })
    ToggleSidebarWithViewer
    CheckCard core-studio/t85
    $aux.expectDetach = $true
    InvokeButton DismissBackstage
    CheckTerminalFocus t74
    if (!$original.Current.IsEnabled -or !$original.Current.HasKeyboardFocus) { throw 'Dismissal replaced the covered viewer' }

    # The card can outlive both its own process and its last live ancestor.
    InvokeButton SpaceBackstage
    [void](WaitFor 'search while sidebar collapsed' { (FindId BackstageSearch).Current.HasKeyboardFocus })
    $aux.nextTerminal = 'core-studio/t85'
    SendFixtureKey $root Enter
    CheckCard core-studio/t85
    SendCatalogEdit finish-terminal,stream-end core-studio/t85 @{reason='exited'; exit_code=0}
    [void](WaitFor 'retained final output with a live root' { (FindId DismissExit) -and (FindId Crumb-session/core-local/t74) })
    AuthorizeAttach t76
    SendCatalogEdit stream-end,finish-terminal t74 @{reason='exited'; exit_code=0}
    [void](WaitFor 'no stale root link on the exit banner' { (PaneMatches t76 $localWork.t76) -and !(FindId Crumb-session/core-local/t74) })
    [void](WaitForTerminalText BackstageCard $root 'Fixture core-studio/t85')
    InvokeButton DismissExit
    CheckTerminalFocus t76
}

# An agent picker on a different machine shows the origin above the Local workspace.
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
    [void](WaitFor 'drop dismisses the card and restores the covered Local Root' {
        !(FindId BackstageCard) -and !$state.auxiliary.activeAddress -and $original.Current.IsEnabled -and $original.Current.HasKeyboardFocus
    })
    (Pattern SpacesMode ([SelectionItemPattern]::Pattern)).Select()
    CheckScope core-local Work $localWork t74
}

Invoke-SmokeFixture -Instant -BeforeConnect {
    $state.layouts = [hashtable]::Synchronized(@{})
    $state.extraTargets = @{
        t75 = @{address='t75'; name='Personal agent'; state='live'; labels=@{'porchlight.space'='sp2'}; status=@{app='pi'; state='working'}}
        t83 = @{address='t83'; name='Review'; state='live'; parent='t75'}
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
    SendAgentEvent status t74 @{status=@{state='working'}}
    [void](WaitFor 'covered root working' { (FindId AgentRow-session/core-local/t74).Current.Name -like 'Working,*' })
    SendAgentEvent status t74 @{status=@{state='idle'}}
    SendAgentEvent turn t74 @{turn=1}
    [void](WaitFor 'covered completion is unread with foreground notice above veil' { (FindId AgentRow-session/core-local/t74).Current.Name -like 'Done,*' -and (FindId ActivateNotice) })
    SendCatalogEdit grant-attach
    CheckCard t85
    SendAgentEvent status t75 @{status=$null}
    [void](WaitFor 'Agent shortcut disappears' { !(FindId AgentRow-session/core-local/t75) })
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
    if ($original.Current.IsEnabled -or $state.focusedAddress) { throw 'Exit redirected input to the workspace' }
    InvokeButton DismissExit
    CheckTerminalFocus t74
    [void](WaitFor 'dismissal watches the same workspace' { (FindId AgentRow-session/core-local/t74).Current.Name -like 'Idle,*' -and !(FindId ActivateNotice) })
    (Pattern SpacesMode ([SelectionItemPattern]::Pattern)).Select()
    [void](WaitFor 'remaining two children on Machine stack' { (FindId MachineBackstage-core-local).Current.Name -ceq 'Machine Backstage, 2' })
    InvokeButton MachineBackstage-core-local
    [void](WaitFor 'machine picker' { (FindId BackstageSearch).Current.HasKeyboardFocus -and @(Results).Count -eq 2 })
    $aux.nextTerminal = 't85'
    SendFixtureKey $root Enter
    CheckCard t85
    $aux.expectDetach = $true
    (Pattern AgentsMode ([SelectionItemPattern]::Pattern)).Select()
    InvokeButton AgentRow-session/core-local/t74
    CheckTerminalFocus t74
    if (FindId BackstageCard) { throw 'Explicit navigation left the card open' }
}

# V visited Roots stay mounted while all descendants share one renderer and one wire slot.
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
        if ([ViewerRendererThreads]::Count($viewer) -ne 3) { throw 'Expected two retained Roots and one Backstage renderer' }
    }
    $state.auxiliary.expectDetach = $true
    InvokeButton DismissBackstage
    CheckTerminalFocus t74
    [void](WaitFor 'only the two retained Roots after dismissal' { !$state.auxiliary.activeAddress -and [ViewerRendererThreads]::Count($viewer) -eq 2 })

    InvokeButton SpaceBackstage
    SelectChild 81
    $toggle.Toggle()
    [void](WaitFor 'sidebar hidden before gateway loss' { !(FindId MachineBrowser) })
    SendCatalogEdit disconnect -NoWait
    [void](WaitFor 'gateway loss clears Backstage and the workspace and shows the disconnect' {
        $status = FindId WorkspaceStatus
        $status -and !$status.Current.IsOffscreen -and $status.Current.Name -like 'Connection lost*' -and
            !(FindId BackstageCard) -and !(FindId TerminalTabs).Current.IsEnabled -and (PaneMatches $null '')
    })
    [void](WaitFor 'all three renderers retire after gateway loss' { [ViewerRendererThreads]::Count($viewer) -eq 0 })
    $toggle.Toggle()
    [void](WaitFor 'disconnect moves to the sidebar' { (FindId Status).Current.Name -like 'Connection lost*' -and !(FindId WorkspaceStatus) })
    $toggle.Toggle()
    [void](WaitFor 'disconnect remains visible after collapsing the sidebar' { (FindId WorkspaceStatus).Current.Name -like 'Connection lost*' })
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
    if (FindId Crumb-session/core-local/t74) { throw 'Exited root is still in the breadcrumb' }
    InvokeButton CardSwitcher
    [void](WaitFor 'switcher search after handoff' { (FindId BackstageSearch).Current.HasKeyboardFocus })
    CheckGroupHeader 'work sibling'
    CheckGroupHeader 'Closed Terminals'
    $rows = @(Results)
    if ($rows.Count -ne 2 -or $rows[0].Current.Name -notlike 'sibling child,*') { throw 'Expected live tab before Closed Terminals' }
    SendFixtureKey $root DownArrow
    [void](WaitFor 'Down skips the closed group header' { $rows[1].GetCurrentPattern([SelectionItemPattern]::Pattern).Current.IsSelected })
    SendFixtureKey $root UpArrow
    [void](WaitFor 'Up returns to the live group' { $rows[0].GetCurrentPattern([SelectionItemPattern]::Pattern).Current.IsSelected })
    (Pattern BackstageSearch ([ValuePattern]::Pattern)).SetValue('studio/t85')
    [void](WaitFor 'filtered closed group only' { @(Results).Count -eq 1 -and @(Results)[0].Current.Name -like 'helper,*' })
    CheckGroupHeader 'Closed Terminals'
    (Pattern BackstageSearch ([ValuePattern]::Pattern)).SetValue('')
    [void](WaitFor 'clearing the filter keeps the selected child in its group' {
        $matches = @(Results)
        $matches.Count -eq 2 -and $matches[1].Current.Name -like 'helper,*' -and
            $matches[1].GetCurrentPattern([SelectionItemPattern]::Pattern).Current.IsSelected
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
