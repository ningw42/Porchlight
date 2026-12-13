using namespace System.Windows.Automation

function SidebarStatus {
    $status = FindId Status
    if ($status -and !$status.Current.IsOffscreen -and !$status.Current.BoundingRectangle.IsEmpty -and
        $status.Current.BoundingRectangle.Right -le (FindId WorkspaceFrame).Current.BoundingRectangle.Left) { $status.Current.Name }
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
# Release held fixture work in order: close signals (close-accept, ...) or catalog edits.
function Send([string[]]$edits) {
    foreach ($edit in $edits) {
        $pending = $state.catalogEdit; $pending.SetResult($edit)
        [void](WaitFor "fixture took $edit" { $state.catalogEdit -ne $pending })
    }
}

Invoke-SmokeFixture -BeforeConnect {
    $state.supportsRun = $true
    $state.extraTargets = @{
        'core-studio/t75' = @{ address='studio/t75'; name='remote third'; state='live'; labels=@{'herdr.space'='sp1'} }
        'core-studio/t77' = @{ address='studio/t77'; name='remote fourth'; state='live'; status=@{state='working'; app='pi'}; labels=@{'herdr.space'='sp1'} }
        'core-studio/t78' = @{ address='studio/t78'; name='remote fifth'; state='live'; labels=@{'herdr.space'='sp1'} }
    }
} -Test {
    $remoteWork['core-studio/t75'] = 'studio/t75 · remote third'; $remoteWork['core-studio/t77'] = 'studio/t77 · remote fourth'
    $remoteWork['core-studio/t78'] = 'studio/t78 · remote fifth'
    SelectSpace core-studio Work $remoteWork core-studio/t74 # [t74 t75 t76 t77 t78]

    # A refused close keeps the terminal, its tab and its viewer.
    CloseTab $remoteWork core-studio/t74 -Now refuse
    [void](WaitFor 'refused close kept the terminal and its viewer' {
        (SidebarStatus) -like 'Could not confirm closing studio/t74.*' -and
            (PaneMatches core-studio/t74 $remoteWork['core-studio/t74']) -and (TabsMatch $remoteWork.Values $remoteWork['core-studio/t74'])
    })

    # Removal alone does not release the viewer. Acceptance hands it to the tab now in its slot.
    CommitTerminal $remoteWork core-studio/t75
    CloseTab $remoteWork core-studio/t75 -Now finished
    $label = $remoteWork['core-studio/t75']; $remoteWork.Remove('core-studio/t75')
    [void](WaitFor 'removal alone keeps the viewer without selecting a neighbor' {
        (PaneMatches core-studio/t75 $label) -and (TabsMatch $remoteWork.Values '')
    })
    AuthorizeAttach core-studio/t76
    Send close-accept
    CheckScope core-studio Work $remoteWork core-studio/t76 # [t74 t76 t77 t78]

    # A new-shell click after × supersedes the follow even while its launch is pending: the confirmed
    # close only releases t76's viewer, and t77, which slid into the slot, never takes over.
    CloseTab $remoteWork core-studio/t76 -Now @()
    $state.runSpace = $null; $state.expectRun = @{ on='core-studio'; route='core-studio/t80'; address='studio/t80'; space='sp1' }
    (WaitFor 'tab strip AddButton' { FindId AddButton (FindId TerminalTabs) }).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    [void](WaitFor 'terminal.run for studio/t80' { $state.runSpace })
    $remoteWork['core-studio/t80'] = 'studio/t80 · fixture shell'; $remoteWork.Remove('core-studio/t76')
    $state.expectDetach = $true
    Send close-finished,close-accept
    [void](WaitFor 'confirmed close before the launch commits only releases its viewer' {
        (PaneMatches $null '') -and (TabsMatch $remoteWork.Values '')
    })
    Send confirm-create
    CheckScope core-studio Work $remoteWork core-studio/t80 # [t74 t77 t78 t80]

    # Unanswered past the 10 s feedback deadline, then accepted before removal. Acceptance alone
    # moves nothing; removal of the rightmost tab then falls back to its left neighbor (not the first).
    $label = $remoteWork['core-studio/t80']
    CloseTab $remoteWork core-studio/t80 -Now @()
    Start-Sleep -Seconds 10
    [void](WaitFor 'feedback while the kill is unanswered' {
        (SidebarStatus) -ceq 'Still waiting to close studio/t80. Check the machine in HerdR.' -and (PaneMatches core-studio/t80 $label)
    })
    Send close-accept
    [void](WaitFor 'late acceptance clears the notice and keeps the viewer' {
        (StatusHidden) -and (PaneMatches core-studio/t80 $label) -and (TabsMatch $remoteWork.Values $label)
    })
    $remoteWork.Remove('core-studio/t80')
    AuthorizeAttach core-studio/t78 # The core's CLOSE is still held: the handoff detaches t80 itself.
    Send close-finished
    CheckScope core-studio Work $remoteWork core-studio/t78 # [t74 t77 t78]

    # Accepted while still live, then a refused retry: the accepted close still follows once removed.
    # The × is hidden until each answer lands, so CloseTab waits for it before retrying.
    CommitTerminal $remoteWork core-studio/t77
    $label = $remoteWork['core-studio/t77']
    CloseTab $remoteWork core-studio/t77 -Now accept
    CloseTab $remoteWork core-studio/t77 -Now refuse
    [void](WaitFor 'refused retry keeps the live terminal and its viewer' {
        (SidebarStatus) -like 'Could not confirm closing studio/t77.*' -and (PaneMatches core-studio/t77 $label) -and
            (TabsMatch $remoteWork.Values $label)
    })
    # Refocusing is not a selection change: preserve the close feedback as well as the pending follow.
    $retryNotice = SidebarStatus
    (Pattern AgentsMode ([SelectionItemPattern]::Pattern)).Select()
    (Pattern 'AgentRow-core-studio-studio/t77' ([InvokePattern]::Pattern)).Invoke()
    if ($CheckFocus) { CheckTerminalFocus core-studio/t77 }
    if ((SidebarStatus) -cne $retryNotice) { throw 'Refocusing an agent discarded its close feedback' }
    (Pattern SpacesMode ([SelectionItemPattern]::Pattern)).Select()
    $remoteWork.Remove('core-studio/t77')
    AuthorizeAttach core-studio/t78
    Send close-finished
    CheckScope core-studio Work $remoteWork core-studio/t78 # [t74 t78]

    # Closing a background tab leaves the selected viewer attached (no CLOSE or attach is authorized).
    CloseTab $remoteWork core-studio/t74 -Now finished,accept
    $remoteWork.Remove('core-studio/t74')
    CheckScope core-studio Work $remoteWork core-studio/t78 # [t78]

    # The last tab: a confirmed close revokes its viewer even while the core's CLOSE is held back,
    # without attaching elsewhere or inventing an exit reason.
    $state.expectDetach = $true
    CloseTab $remoteWork core-studio/t78 -Now finished,accept
    $remoteWork.Remove('core-studio/t78')
    CheckScope core-studio Work $remoteWork $null

    # Removal, then refusal: the close never completed, so the remaining tab doesn't take over.
    SelectSpace core-local Unassigned $unassigned t77 # [t77 t78]
    CloseTab $unassigned t77 -Now finished
    $label = $unassigned.t77; $unassigned.Remove('t77')
    [void](WaitFor 'removed tab keeps its viewer until the core answers' { (TabsMatch $unassigned.Values '') -and (PaneMatches t77 $label) })
    $state.exitRoute = 't77'; $state.streamEnd = @{reason='holder_lost'}
    Send close-refuse,stream-end
    [void](WaitFor 'refused close followed by stream loss leaves an empty pane' {
        (PaneMatches $null '') -and (TabsMatch $unassigned.Values '') -and (SidebarStatus) -ceq 'Terminal stream lost; no program exit confirmed.'
    })

    # A new shell committed before the closed tab's removal keeps the viewer; t76 never takes over.
    SelectSpace core-local Work $localWork ($startupTerminal ?? 't74')
    if ($startupTerminal -ceq 't76') { CommitTerminal $localWork t74 }
    $state.runSpace = $null; $state.expectRun = @{ route='t79'; address='t79'; space='sp1' }
    (WaitFor 'tab strip AddButton' { FindId AddButton (FindId TerminalTabs) }).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    [void](WaitFor 'terminal.run for t79' { $state.runSpace })
    $localWork.t79 = 't79 · fixture shell'
    CheckScope core-local Work $localWork t74 # [t74 t76 t79]; the launch still awaits its reply.
    CloseTab $localWork t74 -Now @()
    Send confirm-create
    CheckScope core-local Work $localWork t79
    $localWork.Remove('t74')
    Send close-finished,close-accept
    # The unnamed saved space was named for t74's checkout; now its saved folder (home) names it.
    CheckScope core-local '~' $localWork t79 # [t76 t79]

    # A layout move to another space while the close is pending: the viewer follows its terminal,
    # but the confirmed close only revokes it. Unassigned's t78 never takes over.
    CommitTerminal $localWork t76
    CloseTab $localWork t76 -Now @()
    Send unassign-t76
    $unassigned.t76 = $localWork.t76; $localWork.Remove('t76')
    CheckScope core-local Unassigned $unassigned t76 # [t76 t78]
    $state.expectDetach = $true
    Send close-finished,close-accept
    $unassigned.Remove('t76')
    CheckScope core-local Unassigned $unassigned $null

    # A refused kill arriving after stream loss cannot overwrite the disconnect notice, even
    # though this terminal is still catalogued. Removal of the last tab must keep that notice.
    SelectSpace core-local Personal $personal t75
    CloseTab $personal t75 -Now @()
    $state.exitRoute = 't75'; $state.streamEnd = @{reason='holder_lost'}
    Send stream-end
    [void](WaitFor 'disconnect before kill reply' { (PaneMatches $null '') -and (TabsMatch $personal.Values '') })
    Send close-refuse,close-finished
    [void](WaitFor 'late refusal did not replace disconnect notice' {
        (TabsMatch @() '') -and (SidebarStatus) -ceq 'Terminal stream lost; no program exit confirmed.'
    })

    # This time the last tab's accepted kill, catalog removal and exited stream race in one burst.
    SelectSpace core-local '~' $localWork t79
    CloseTab $localWork t79 -Now accept,finished,stream
    [void](WaitFor 'last tab retained the confirmed stream reason' {
        (TabsMatch @() '') -and (PaneMatches $null '') -and (SidebarStatus) -ceq 'Program killed.'
    })
}
