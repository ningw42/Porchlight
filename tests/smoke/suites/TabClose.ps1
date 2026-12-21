using namespace System.Windows.Automation

function SidebarStatus {
    $status = FindId Status
    if ($status -and !$status.Current.IsOffscreen -and !$status.Current.BoundingRectangle.IsEmpty -and
        $status.Current.BoundingRectangle.Right -le (FindId TerminalArea).Current.BoundingRectangle.Left) { $status.Current.Name }
}
# Click × on the tab for $route. The fixture accepts one terminal.kill for exactly that route and
# sends the signals in -Now at once: catalog removal (finished), stream CLOSE, accept or refuse.
function CloseTab($terminals, $route, [string[]]$Now = @('finished','stream','accept')) {
    $glyph = WaitFor "close glyph on $route" {
        $tab = Find-TerminalItem (FindId TerminalTabs) $viewer.Id $terminals[$route]
        if ($tab) { $tab.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Button)) }
    }
    $state.expectedClose = @{ route=$route; now=$Now }
    $glyph.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    [void](WaitFor "terminal.kill for $route" { !$state.expectedClose })
}

# Displace the pending background header from both cached strips before the refusal.
Invoke-SmokeFixture -BeforeConnect {
    $state.extraTargets = @{ t85 = @{ address='t85'; name='Review'; state='live'; parent='t74' } }
    $state.auxiliary = [hashtable]::Synchronized(@{ nextTerminal='t85'; resizeCount=0 })
    ActivateFixtureWindow
} -Test {
    if (!$startupTerminal) { CommitTerminal $localWork t74 }
    $current = $startupTerminal ?? 't74'
    $background = if ($current -ceq 't74') { 't76' } else { 't74' }
    CloseTab $localWork $background -Now @()
    SelectSpace core-local Tools $tools t77
    SelectSpace core-local Personal $personal t75
    SelectSpace core-local Work $localWork $current
    SendCatalogEdit close-refuse
    CloseTab $localWork $background -Now refuse
    [void](WaitFor 'recreated background header supports retry without changing selection' {
        (SidebarStatus) -like "Could not confirm closing $background.*" -and (PaneMatches $current $localWork[$current])
    })
    $notice = SidebarStatus
    (Pattern SpaceBackstage ([InvokePattern]::Pattern)).Invoke()
    [void](WaitFor 'Backstage search focus' { (FindId BackstageSearch).Current.HasKeyboardFocus })
    SendFixtureKey $root Enter
    [void](WaitForTerminalText BackstageCard $root 'Fixture t85')
    if ((SidebarStatus) -cne $notice) { throw 'Opening a card cleared an unrelated close refusal' }
    $toggle.Toggle()
    [void](WaitFor 'collapsed sidebar after close refusal' { !(FindId MachineBrowser) })
    if (FindId PaneStatus) { throw 'A close refusal was replayed as an attachment failure' }
}

Invoke-SmokeFixture -BeforeConnect {
    $state.supportsRun = $true
    $state.layouts = [hashtable]::Synchronized(@{})
    $state.extraTargets = @{
        t76 = @{ address='t76'; name='work sibling'; state='live'; cwd='C:/fixture/Next'; labels=@{'porchlight.space'='sp1'} }
        'core-studio/t75' = @{ address='studio/t75'; name='remote third'; state='live'; labels=@{'porchlight.space'='sp1'} }
        'core-studio/t77' = @{ address='studio/t77'; name='remote fourth'; state='live'; status=@{state='working'; app='pi'}; labels=@{'porchlight.space'='sp1'} }
        'core-studio/t78' = @{ address='studio/t78'; name='remote fifth'; state='live'; labels=@{'porchlight.space'='sp1'} }
    }
} -Test {
    $remoteWork['core-studio/t75'] = 'studio/t75 · remote third'; $remoteWork['core-studio/t77'] = 'studio/t77 · remote fourth'
    $remoteWork['core-studio/t78'] = 'studio/t78 · remote fifth'
    SelectSpace core-studio Work $remoteWork core-studio/t74 # [t74 t75 t76 t77 t78]

    # A refused close keeps the terminal session, tab and view.
    CloseTab $remoteWork core-studio/t74 -Now refuse
    [void](WaitFor 'refused close kept the session and its terminal view' {
        (SidebarStatus) -like 'Could not confirm closing studio/t74.*' -and
            (PaneMatches core-studio/t74 $remoteWork['core-studio/t74']) -and (TabsMatch $remoteWork.Values $remoteWork['core-studio/t74'])
    })

    # Removal alone keeps the displayed view. Only acceptance can hand off to the tab now in its slot.
    CommitTerminal $remoteWork core-studio/t75
    CloseTab $remoteWork core-studio/t75 -Now finished
    $label = $remoteWork['core-studio/t75']; $remoteWork.Remove('core-studio/t75')
    [void](WaitFor 'removal alone keeps the terminal view without selecting a neighbor' {
        (PaneMatches core-studio/t75 $label) -and (TabsMatch $remoteWork.Values '')
    })
    if ($CheckFocus) {
        $button = FindId SettingsButton
        $button.SetFocus()
        [void](WaitFor 'Settings focused during a same-space close' { $button.Current.HasKeyboardFocus })
    }
    AuthorizeAttach core-studio/t76
    SendCatalogEdit close-accept
    CheckScope core-studio Work $remoteWork core-studio/t76 # [t74 t76 t77 t78]
    if ($CheckFocus -and !$button.Current.HasKeyboardFocus) { throw 'Same-space close took focus back from Settings' }

    # A new-shell click after × supersedes the follow even while its launch is pending: the confirmed
    # close only releases t76's terminal view, and t77, which slid into the slot, never takes over.
    CloseTab $remoteWork core-studio/t76 -Now @()
    $state.runSpace = $null; $state.expectRun = @{ on='core-studio'; route='core-studio/t80'; address='studio/t80'; space='sp1' }
    (WaitFor 'tab strip AddButton' { FindId AddButton (FindId TerminalTabs) }).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    [void](WaitFor 'terminal.run for studio/t80' { $state.runSpace })
    $remoteWork['core-studio/t80'] = 'studio/t80 · fixture shell'; $remoteWork.Remove('core-studio/t76')
    SendCatalogEdit close-finished,close-accept
    [void](WaitFor 'confirmed close before the launch commits only releases its terminal view' {
        (PaneMatches $null '') -and (TabsMatch $remoteWork.Values '')
    })
    SendCatalogEdit confirm-create
    CheckScope core-studio Work $remoteWork core-studio/t80 # [t74 t77 t78 t80]

    # Unanswered past the 10 s feedback deadline, then accepted before removal. Acceptance alone
    # moves nothing; removal of the rightmost tab then falls back to its left neighbor (not the first).
    $label = $remoteWork['core-studio/t80']
    CloseTab $remoteWork core-studio/t80 -Now @()
    Start-Sleep -Seconds 10
    [void](WaitFor 'feedback while the kill is unanswered' {
        (SidebarStatus) -ceq 'Still waiting to close studio/t80. Check the machine before trying again.' -and (PaneMatches core-studio/t80 $label)
    })
    SendCatalogEdit close-accept
    [void](WaitFor 'late acceptance clears the notice and keeps the terminal view' {
        (StatusHidden) -and (PaneMatches core-studio/t80 $label) -and (TabsMatch $remoteWork.Values $label)
    })
    $remoteWork.Remove('core-studio/t80')
    AuthorizeAttach core-studio/t78 # The core's CLOSE is still held: the handoff detaches t80 itself.
    SendCatalogEdit close-finished
    CheckScope core-studio Work $remoteWork core-studio/t78 # [t74 t77 t78]

    # Accepted while still live, then a refused retry: the accepted close still follows once removed.
    # The × is hidden until each answer lands, so CloseTab waits for it before retrying.
    CommitTerminal $remoteWork core-studio/t77
    $label = $remoteWork['core-studio/t77']
    CloseTab $remoteWork core-studio/t77 -Now accept
    CloseTab $remoteWork core-studio/t77 -Now refuse
    [void](WaitFor 'refused retry keeps the live session and its terminal view' {
        (SidebarStatus) -like 'Could not confirm closing studio/t77.*' -and (PaneMatches core-studio/t77 $label) -and
            (TabsMatch $remoteWork.Values $label)
    })
    # Refocusing is not a selection change: preserve the close feedback as well as the pending follow.
    $retryNotice = SidebarStatus
    (Pattern AgentsMode ([SelectionItemPattern]::Pattern)).Select()
    (Pattern 'AgentRow-session/core-studio/t77' ([InvokePattern]::Pattern)).Invoke()
    if ($CheckFocus) { CheckTerminalFocus core-studio/t77 }
    if ((SidebarStatus) -cne $retryNotice) { throw 'Refocusing an agent discarded its close feedback' }
    (Pattern SpacesMode ([SelectionItemPattern]::Pattern)).Select()
    $remoteWork.Remove('core-studio/t77')
    AuthorizeAttach core-studio/t78
    SendCatalogEdit close-finished
    CheckScope core-studio Work $remoteWork core-studio/t78 # [t74 t78]

    # Only the closed background tab may detach.
    CloseTab $remoteWork core-studio/t74 -Now finished,accept
    [void](WaitFor 'background close retires only its own channel' { !$state.roots['core-studio/t74'] -and $state.roots['core-studio/t78'] })
    $remoteWork.Remove('core-studio/t74')
    CheckScope core-studio Work $remoteWork core-studio/t78 # [t78]

    # Measure this machine's header at the current DPI before pruning its only space.
    $studio = FindId MachineGroup-core-studio
    $studio.GetCurrentPattern([ScrollItemPattern]::Pattern).ScrollIntoView()
    $expander = $studio.GetCurrentPattern([ExpandCollapsePattern]::Pattern)
    $expandedHeight = $studio.Current.BoundingRectangle.Height
    $expander.Collapse()
    [void](WaitFor 'studio collapsed to its header' { !(FindId Spaces-core-studio) })
    $headerHeight = $studio.Current.BoundingRectangle.Height
    $expander.Expand()
    [void](WaitFor 'studio fully expanded with Work' {
        $expander.Current.ExpandCollapseState -eq 'Expanded' -and $expandedHeight -gt $headerHeight -and
            $studio.Current.BoundingRectangle.Height -eq $expandedHeight -and (SpaceItem core-studio Work)
    })

    # terminal.get confirms the last tab is gone while both the kill reply and stream CLOSE are held.
    CloseTab $remoteWork core-studio/t78 -Now finished
    CheckRemovedSpace core-studio Work sp1
    [void](WaitFor 'empty studio stays expanded with only its header' {
        $expander.Current.ExpandCollapseState -eq 'Expanded' -and !(FindId Spaces-core-studio) -and
            $studio.Current.BoundingRectangle.Height -eq $headerHeight
    })
    SendCatalogEdit close-accept
    CheckRemovedSpace core-studio Work sp1
    if (!(StatusHidden)) { throw "Own detach left an exit notice: $(SidebarStatus)" }

    # Removal, then refusal: the close never completed, so the remaining tab doesn't take over.
    SelectSpace core-local Tools $tools t77 # [t77 t78]
    CloseTab $tools t77 -Now finished
    $label = $tools.t77; $tools.Remove('t77')
    [void](WaitFor 'removed tab keeps its terminal view until the core answers' { (TabsMatch $tools.Values '') -and (PaneMatches t77 $label) })
    SendCatalogEdit close-refuse
    SendCatalogEdit stream-end t77 @{reason='holder_lost'}
    [void](WaitFor 'refused close followed by stream loss leaves an empty pane' {
        (PaneMatches $null '') -and (TabsMatch $tools.Values '') -and (SidebarStatus) -ceq 'Terminal stream lost; no program exit confirmed.'
    })

    # A new shell committed before the closed tab's removal keeps the terminal view; t76 never takes over.
    SelectSpace core-local Work $localWork ($startupTerminal ?? 't74')
    if ($startupTerminal -ceq 't76') { CommitTerminal $localWork t74 }
    $state.runSpace = $null; $state.expectRun = @{ route='t79'; address='t79'; space='sp1'; cwd='C:/fixture/Last' }
    (WaitFor 'tab strip AddButton' { FindId AddButton (FindId TerminalTabs) }).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    [void](WaitFor 'terminal.run for t79' { $state.runSpace })
    $localWork.t79 = 't79 · fixture shell'
    CheckScope core-local Work $localWork t74 # [t74 t76 t79]; the launch still awaits its reply.
    CloseTab $localWork t74 -Now @()
    SendCatalogEdit confirm-create
    CheckScope core-local Work $localWork t79
    $localWork.Remove('t74')
    SendCatalogEdit close-finished,close-accept
    # The first live tab names the space, not the selected t79 or the saved home folder.
    CheckScope core-local Next $localWork t79 # [t76 t79]

    # A layout move to another space while the close is pending: the terminal view follows its session,
    # but the confirmed close only revokes it. The other tab in Tools never takes over.
    CommitTerminal $localWork t76
    CloseTab $localWork t76 -Now @()
    SendCatalogEdit move-t76
    $tools.t76 = $localWork.t76; $localWork.Remove('t76')
    CheckScope core-local Tools $tools t76 # [t78 t76]
    SendCatalogEdit close-finished,close-accept
    $tools.Remove('t76')
    CheckScope core-local Tools $tools $null

    # A refused kill arriving after stream loss cannot overwrite the disconnect notice, even
    # though this terminal is still catalogued. Keep its saved place for recovery.
    $state.recovering = 't75'
    SelectSpace core-local Personal $personal t75
    CloseTab $personal t75 -Now @()
    SendCatalogEdit stream-end t75 @{reason='holder_lost'}
    [void](WaitFor 'disconnect before kill reply' { (PaneMatches $null '') -and (TabsMatch $personal.Values '') })
    SendCatalogEdit close-refuse,close-finished
    [void](WaitFor 'late refusal did not replace disconnect notice' {
        (TabsMatch @() '') -and (SidebarStatus) -ceq 'Terminal stream lost; no program exit confirmed.'
    })

    # Prune before the kill reply, including the client's empty CLOSE acknowledgment. Only the
    # late acceptance can select Tools below Last; the intervening saved Personal is recovering.
    SelectSpace core-local Last $localWork t79
    CloseTab $localWork t79 -Now finished
    CheckRemovedSpace core-local Last sp1
    AuthorizeAttach t78
    SendCatalogEdit close-accept
    CheckScope core-local Tools $tools t78
    if (!(SpaceItem core-local Personal)) { throw 'Recovering Personal must remain in the sidebar' }
    if ($CheckFocus) { CheckTerminalFocus t78 }

    # No live local space remains after this burst. The empty saved spaces are not destinations.
    CloseTab $tools t78 -Now accept,finished,stream
    CheckRemovedSpace core-local Tools sp4
    [void](WaitFor 'last tab retained the confirmed stream reason' {
        (TabsMatch @() '') -and (PaneMatches $null '') -and (SidebarStatus) -ceq 'Program killed.'
    })
}

# Automatic focus relocation after removing the tab and add button should follow the close.
# A deliberate change during that same wait should keep focus on the chosen control.
if ($CheckFocus) {
    foreach ($moveFocus in $false, $true) {
        # Acceptance first: the warmed neighbor is revealed in the same turn that removes the focused header.
        Invoke-SmokeFixture -BeforeConnect { $state.supportsRun = $true } -Test {
            SelectSpace core-local Tools $tools t77
            CommitTerminal $tools t78
            CheckTerminalFocus t78
            $departing = Find-TerminalItem (FindId TerminalTabs) $viewer.Id $tools.t78
            $departing.SetFocus()
            [void](WaitFor 'departing header focused before accepted close' { $departing.Current.HasKeyboardFocus })
            CloseTab $tools t78 -Now accept
            if ($moveFocus) {
                $button = FindId SettingsButton
                $button.SetFocus()
                [void](WaitFor 'Settings button focused before removal' { $button.Current.HasKeyboardFocus })
            }
            SendCatalogEdit close-finished
            $tools.Remove('t78')
            CheckScope core-local Tools $tools t77
            if (!$moveFocus) { CheckTerminalFocus t77 }
            elseif (!$button.Current.HasKeyboardFocus) { throw 'Warm handoff stole focus from Settings' }
        }

        # Removal first: pruning can relocate focus before the cold neighbor is known.
        Invoke-SmokeFixture -BeforeConnect {
            $state.supportsRun = $true
            $state.layouts = [hashtable]::Synchronized(@{})
        } -Test {
            SelectSpace core-local Personal $personal t75
            if (!$moveFocus) {
                $departing = Find-TerminalItem (FindId TerminalTabs) $viewer.Id $personal.t75
                $departing.SetFocus()
                [void](WaitFor 'departing tab has keyboard focus' { $departing.Current.HasKeyboardFocus })
            }
            CloseTab $personal t75 -Now finished
            CheckRemovedSpace core-local Personal sp2
            if ($moveFocus) {
                $button = FindId SettingsButton
                $button.SetFocus()
                [void](WaitFor 'Settings button focused before acceptance' { $button.Current.HasKeyboardFocus })
            }
            AuthorizeAttach t77
            SendCatalogEdit close-accept
            CheckScope core-local Tools $tools t77
            if (!$moveFocus) { CheckTerminalFocus t77 }
            elseif (!$button.Current.HasKeyboardFocus) { throw 'Late kill acceptance stole focus from Settings button' }
        }
    }
}

# A rejected in-flight attachment is not the acknowledgment of our own detach.
Invoke-SmokeFixture -BeforeConnect {
    $state.layouts = [hashtable]::Synchronized(@{})
} -Test {
    $state.holdAttach = $true; AuthorizeAttach t75
    (SpacePattern core-local Personal).Select()
    [void](WaitFor 'Personal attachment pending' { !$state.holdAttach })
    CloseTab $personal t75 -Now finished
    [void](WaitFor 'pruned before attach grant or kill acceptance' { !(SpaceItem core-local Personal) -and (TabsMatch @() '') })
    SendCatalogEdit refuse-attach
    [void](WaitFor 'refusal notice from retired attachment' { (SidebarStatus) -like 'Core refused the attachment.*' })
    SendCatalogEdit close-accept
    SendCatalogEdit finish-terminal t77
    [void](WaitFor 'background removal processed after kill acceptance' {
        $toolsSpace = $state.layouts['core-local'].value.spaces | Where-Object id -CEQ sp4
        ($toolsSpace.terminals -join ',') -ceq 't78' -and (PaneMatches $null '') -and (TabsMatch @() '')
    })
}
