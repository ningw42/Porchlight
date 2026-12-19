using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/SettingsWindow.ps1"
. "$PSScriptRoot/../fixture/TerminalProbes.ps1"

function StreamFirst($tabs, $route, $code) {
    SendCatalogEdit stream-end $route @{reason='exited'; exit_code=$code}
    [void](WaitFor "exit $code before removal of $route" {
        (FindId Status).Current.Name -ceq "Program exited (code $code)." -and (TabsMatch $tabs.Values '') -and (PaneMatches $null '')
    })
}
function CatalogFirst($tabs, $route) {
    $label = $tabs[$route]
    $tabs.Remove($route)
    SendCatalogEdit finish-terminal $route
    [void](WaitFor "catalog removal keeps $route until the stream result" { (TabsMatch $tabs.Values '') -and (PaneMatches $route $label) })
}

Invoke-SmokeFixture -BeforeConnect {
    $state.supportsRun = $true
    $state.layouts = [hashtable]::Synchronized(@{})
    $state.extraTargets = @{}
    foreach ($id in 't79','t80','t81','t82','t83') { $state.extraTargets[$id] = @{address=$id; name="shell $id"; state='live'; labels=@{'porchlight.space'='sp4'}} }
} -Test {
    foreach ($id in $state.extraTargets.Keys) { $tools[$id] = "$id · shell $id" }
    # Hold a launch in Work. Navigation revokes its selection intent, even while the RPC is pending.
    $state.expectRun = @{route='t84'; address='t84'; space='sp1'}
    (WaitFor 'Work AddButton' { FindId AddButton (FindId TerminalTabs) }).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    [void](WaitFor 'held launch in Work' { $state.runSpace })
    $localWork.t84 = 't84 · fixture shell'
    SelectSpace core-local Tools $tools t77
    CommitTerminal $tools t78
    if ($CheckFocus) { CheckTerminalFocus t78 }

    # Stream-first: the middle tab hands its keyboard to the right, clearing a nonzero exit notice.
    StreamFirst $tools t78 7
    AuthorizeAttach t79
    $tools.Remove('t78'); SendCatalogEdit finish-terminal t78
    CheckScope core-local Tools $tools t79
    if ($CheckFocus) { CheckTerminalFocus t79 }
    SendCatalogEdit confirm-after-navigation
    [void](WaitFor 'abandoned launch settled' { FindId AddButton (FindId TerminalTabs) })
    CheckScope core-local Tools $tools t79
    SelectSpace core-local Personal $personal t75
    SelectSpace core-local Tools $tools t79 # remembered, not the first live tab (t77)

    # Catalog-first: the right neighbor inherits focus from the exiting middle tab.
    CommitTerminal $tools t82
    if ($CheckFocus) { CheckTerminalFocus t82 }
    CatalogFirst $tools t82
    AuthorizeAttach t83
    SendCatalogEdit stream-end t82 @{reason='exited'; exit_code=0}
    CheckScope core-local Tools $tools t83
    if ($CheckFocus) { CheckTerminalFocus t83 }

    # Catalog-first: fall back to the left without taking focus from a user-chosen button.
    $button = FindId SettingsButton
    if ($CheckFocus) { $button.SetFocus() }
    CatalogFirst $tools t83
    AuthorizeAttach t81
    SendCatalogEdit stream-end t83 @{reason='killed'}
    CheckScope core-local Tools $tools t81
    if ($CheckFocus -and !$button.Current.HasKeyboardFocus) { throw 'Exit stole focus from Settings button' }

    # Focus was in the pane at exit, but moves to the sidebar while the new attach is held.
    if ($CheckFocus) { FocusFixturePane t81 }
    CatalogFirst $tools t81
    $state.holdAttach = $true; AuthorizeAttach t80
    SendCatalogEdit stream-end t81 @{reason='exited'; exit_code=0}
    [void](WaitFor 'held neighbor attachment' { !$state.holdAttach })
    $sidebar = FindId SidebarToggle
    if ($CheckFocus) { $sidebar.SetFocus() }
    SendCatalogEdit grant-attach
    CheckScope core-local Tools $tools t80
    if ($CheckFocus -and !$sidebar.Current.HasKeyboardFocus) { throw 'Late attachment stole focus from sidebar' }

    if ($CheckFocus) { FocusFixturePane t80 }
    $settings = OpenSettings -WaitForActivation
    CatalogFirst $tools t80
    AuthorizeAttach t79
    SendCatalogEdit stream-end t80 @{reason='exited'; exit_code=0}
    CheckScope core-local Tools $tools t79
    if ([PorchlightChrome]::GetForegroundWindow() -ne [IntPtr]$settings.Current.NativeWindowHandle -or
        !(FindId AppearanceCategory $settings).Current.HasKeyboardFocus) { throw 'Exit moved focus out of Settings' }
    CloseSettings $settings

    # Only t77 may retire on its background exit. Hold the last tab’s death check.
    $tools.Remove('t77'); SendCatalogEdit finish-terminal t77
    CheckScope core-local Tools $tools t79
    if ($CheckFocus) { FocusFixturePane t79 }
    $state.holdProbe = 't79'
    CatalogFirst $tools t79
    SendCatalogEdit stream-end t79 @{reason='exited'; exit_code=0}
    [void](WaitFor 'exit code in the selected space until terminal.get confirms removal' {
        !$state.holdProbe -and (SpacePattern core-local Tools).Current.IsSelected -and
            (TabsMatch @() '') -and (PaneMatches $null '') -and (FindId Status).Current.Name -ceq 'Program exited (code 0).'
    })
    AuthorizeAttach t75
    SendCatalogEdit release-probe
    CheckScope core-local Personal $personal t75 # nearest above, not the first live space (Work)
    if ($CheckFocus) { CheckTerminalFocus t75 }

    # Pruning overtakes the stream CLOSE. The gateway reports the real exit as the viewer detaches.
    $route = $startupTerminal ?? 't74'
    $state.endOnDetach = @{route='t75'; end=@{reason='exited'; exit_code=4}}
    $state.holdAttach = !$startupTerminal; AuthorizeAttach $route
    if ($CheckFocus) { $sidebar.SetFocus() }
    SendCatalogEdit finish-terminal t75
    if (!$startupTerminal) {
        [void](WaitFor 'held attachment after the retired viewer confirmed exit' { !$state.holdAttach })
        SendCatalogEdit grant-attach
    }
    CheckScope core-local Work $localWork $route
    if ($CheckFocus -and !$sidebar.Current.HasKeyboardFocus) { throw 'Space handoff stole focus from the sidebar' }
    CatalogFirst $localWork $route
    SendCatalogEdit stream-end $route @{reason='server_stop'}
    [void](WaitFor 'stream loss never follows the surviving tab' {
        (TabsMatch $localWork.Values '') -and (PaneMatches $null '') -and (FindId Status).Current.Name -ceq 'Terminal stream lost; no program exit confirmed.'
    })
    $toggle.Toggle()
    [void](WaitFor 'stream loss remains visible without the sidebar' {
        (FindId WorkspaceStatus).Current.Name -ceq 'Terminal stream lost; no program exit confirmed.'
    })
}

# A missing displayed tab can still receive final output. Navigating away without
# waiting for CLOSE must retire that attachment, even within the same strip.
Invoke-SmokeFixture -Test {
    if (!$startupTerminal) { CommitTerminal $localWork t74 }
    $route = $state.activeAddress
    CatalogFirst $localWork $route
    CursorProbe $route "Final output`e[5n" "`e[0n" 'to accept trailing DATA after catalog removal'
    [void](WaitForTerminalText PaneHost $root 'Final output')
    CommitTerminal $localWork @($localWork.Keys)[0]
    [void](WaitFor 'retirement of the unplaced outgoing tab' { !$state.roots[$route] })
}

# A spontaneous exit in the middle of the sidebar prefers Tools below over Work above.
Invoke-SmokeFixture -BeforeConnect {
    $state.layouts = [hashtable]::Synchronized(@{})
} -Test {
    SelectSpace core-local Personal $personal t75
    $settings = OpenSettings -WaitForActivation
    # Foreground activation can precede the keyboard focus transition out of t75.
    [void](WaitFor 'Settings owns focus before space handoff' {
        (FindId AppearanceCategory $settings).Current.HasKeyboardFocus -and !$state.focusedAddress
    })
    StreamFirst $personal t75 3
    AuthorizeAttach t77
    SendCatalogEdit finish-terminal t75
    CheckScope core-local Tools $tools t77
    if ([PorchlightChrome]::GetForegroundWindow() -ne [IntPtr]$settings.Current.NativeWindowHandle -or
        !(FindId AppearanceCategory $settings).Current.HasKeyboardFocus) { throw 'Space handoff moved focus out of Settings' }
    CloseSettings $settings
}

# First saved placement wins. Personal retains Work's duplicate t74 after its own last exit.
Invoke-SmokeFixture -BeforeConnect {
    $state.layouts = [hashtable]::Synchronized(@{})
    $state.duplicatePlacement = $true
} -Test {
    SelectSpace core-local Personal $personal t75
    StreamFirst $personal t75 6
    SendCatalogEdit finish-terminal t75
    [void](WaitFor 'Personal retained only the duplicate saved tab' {
        $saved = $state.layouts['core-local'].value.spaces | Where-Object id -CEQ sp2
        ($saved.terminals -join ',') -ceq 't74' -and (SpacePattern core-local Personal).Current.IsSelected
    })
    SendCatalogEdit finish-terminal t74
    CheckRemovedSpace core-local Personal sp2
    if ((FindId Status).Current.Name -cne 'Program exited (code 6).') { throw 'Background prune replaced exit notice' }
}
