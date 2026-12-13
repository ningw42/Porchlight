using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/SettingsWindow.ps1"

function StreamFirst($tabs, $route, $code) {
    SendCatalogEdit stream-end $route @{reason='exited'; exit_code=$code}
    [void](WaitFor "exit $code before removal of $route" {
        (FindId Status).Current.Name -ceq "Program exited (code $code)." -and (TabsMatch $tabs.Values '') -and (PaneMatches $null '')
    })
}
function CatalogFirst($tabs, $route) {
    $label = $tabs[$route]; $tabs.Remove($route)
    SendCatalogEdit finish-terminal $route
    [void](WaitFor "catalog removal without detaching $route" { (TabsMatch $tabs.Values '') -and (PaneMatches $route $label) })
}

Invoke-SmokeFixture -BeforeConnect {
    $state.supportsRun = $true
    $state.extraTargets = @{}
    foreach ($id in 't79','t80','t81','t82','t83') { $state.extraTargets[$id] = @{address=$id; name="shell $id"; state='live'} }
} -Test {
    foreach ($id in $state.extraTargets.Keys) { $unassigned[$id] = "$id · shell $id" }
    # Hold a launch in Work. Navigation revokes its selection intent, even while the RPC is pending.
    $state.expectRun = @{route='t84'; address='t84'; space='sp1'}
    (WaitFor 'Work AddButton' { FindId AddButton (FindId TerminalTabs) }).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    [void](WaitFor 'held launch in Work' { $state.runSpace })
    $localWork.t84 = 't84 · fixture shell'
    SelectSpace core-local Unassigned $unassigned t77
    CommitTerminal $unassigned t78
    if ($CheckFocus) { CheckTerminalFocus t78 }

    # Stream-first: the middle tab hands its keyboard to the right, clearing a nonzero exit notice.
    StreamFirst $unassigned t78 7
    AuthorizeAttach t79
    $unassigned.Remove('t78'); SendCatalogEdit finish-terminal t78
    CheckScope core-local Unassigned $unassigned t79
    if ($CheckFocus) { CheckTerminalFocus t79 }
    SendCatalogEdit confirm-after-navigation
    [void](WaitFor 'abandoned launch settled' { FindId AddButton (FindId TerminalTabs) })
    CheckScope core-local Unassigned $unassigned t79
    SelectSpace core-local Personal $personal t75
    SelectSpace core-local Unassigned $unassigned t79 # remembered, not the first live tab (t77)

    # Catalog-first: the right neighbor inherits focus from the exiting middle tab.
    CommitTerminal $unassigned t82
    if ($CheckFocus) { CheckTerminalFocus t82 }
    CatalogFirst $unassigned t82
    AuthorizeAttach t83
    SendCatalogEdit stream-end t82 @{reason='exited'; exit_code=0}
    CheckScope core-local Unassigned $unassigned t83
    if ($CheckFocus) { CheckTerminalFocus t83 }

    # Catalog-first: fall back to the left without taking focus from a user-chosen button.
    $button = FindId SettingsButton
    if ($CheckFocus) { $button.SetFocus() }
    CatalogFirst $unassigned t83
    AuthorizeAttach t81
    SendCatalogEdit stream-end t83 @{reason='killed'}
    CheckScope core-local Unassigned $unassigned t81
    if ($CheckFocus -and !$button.Current.HasKeyboardFocus) { throw 'Exit stole focus from Settings button' }

    # Focus was in the pane at exit, but moves to the sidebar while the new attach is held.
    if ($CheckFocus) { FocusFixturePane t81 }
    CatalogFirst $unassigned t81
    $state.holdAttach = $true; AuthorizeAttach t80
    SendCatalogEdit stream-end t81 @{reason='exited'; exit_code=0}
    [void](WaitFor 'held neighbor attachment' { !$state.holdAttach })
    $sidebar = FindId SidebarToggle
    if ($CheckFocus) { $sidebar.SetFocus() }
    SendCatalogEdit grant-attach
    CheckScope core-local Unassigned $unassigned t80
    if ($CheckFocus -and !$sidebar.Current.HasKeyboardFocus) { throw 'Late attachment stole focus from sidebar' }

    if ($CheckFocus) { FocusFixturePane t80 }
    $settings = OpenSettings -WaitForActivation
    CatalogFirst $unassigned t80
    AuthorizeAttach t79
    SendCatalogEdit stream-end t80 @{reason='exited'; exit_code=0}
    CheckScope core-local Unassigned $unassigned t79
    if ([PorchlightChrome]::GetForegroundWindow() -ne [IntPtr]$settings.Current.NativeWindowHandle -or
        !(FindId AppearanceCategory $settings).Current.HasKeyboardFocus) { throw 'Exit moved focus out of Settings' }
    CloseSettings $settings

    # No attach or detach authorized for a background exit. Then the last exit keeps its actual notice.
    $unassigned.Remove('t77'); SendCatalogEdit finish-terminal t77
    CheckScope core-local Unassigned $unassigned t79
    CatalogFirst $unassigned t79
    SendCatalogEdit stream-end t79 @{reason='exited'; exit_code=0}
    [void](WaitFor 'last shell left empty pane with exit code' {
        (TabsMatch @() '') -and (PaneMatches $null '') -and (FindId Status).Current.Name -ceq 'Program exited (code 0).'
    })

    SelectSpace core-local Work $localWork ($startupTerminal ?? 't74')
    $route = $state.activeAddress
    CatalogFirst $localWork $route
    SendCatalogEdit stream-end $route @{reason='server_stop'}
    [void](WaitFor 'stream loss never follows the surviving tab' {
        (TabsMatch $localWork.Values '') -and (PaneMatches $null '') -and (FindId Status).Current.Name -ceq 'Terminal stream lost; no program exit confirmed.'
    })
}
