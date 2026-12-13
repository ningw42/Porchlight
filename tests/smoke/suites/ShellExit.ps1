using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/SettingsWindow.ps1"

function Signal($route, $command, $end) {
    $state.exitRoute = $route; $state.streamEnd = $end
    $pending = $state.catalogEdit; $pending.SetResult($command)
    [void](WaitFor "fixture took $command for $route" { $state.catalogEdit -ne $pending })
}
function StreamFirst($tabs, $route, $code) {
    Signal $route stream-end @{reason='exited'; exit_code=$code}
    [void](WaitFor "exit $code before removal of $route" {
        (FindId Status).Current.Name -ceq "Program exited (code $code)." -and (TabsMatch $tabs.Values '') -and (PaneMatches $null '')
    })
}
function CatalogFirst($tabs, $route) {
    $label = $tabs[$route]; $tabs.Remove($route)
    Signal $route finish-terminal
    [void](WaitFor "catalog removal without detaching $route" { (TabsMatch $tabs.Values '') -and (PaneMatches $route $label) })
}

Invoke-SmokeFixture -BeforeConnect {
    $state.extraTargets = @{}
    foreach ($id in 't79','t80','t81','t82') { $state.extraTargets[$id] = @{address=$id; name="shell $id"; state='live'} }
} -Test {
    foreach ($id in $state.extraTargets.Keys) { $unassigned[$id] = "$id · shell $id" }
    SelectSpace core-local Unassigned $unassigned t77
    CommitTerminal $unassigned t78
    if ($CheckFocus) { CheckTerminalFocus t78 }

    # Stream-first: the middle tab hands its keyboard to the right, clearing a nonzero exit notice.
    StreamFirst $unassigned t78 7
    AuthorizeAttach t79
    $unassigned.Remove('t78'); Signal t78 finish-terminal
    CheckScope core-local Unassigned $unassigned t79
    if ($CheckFocus) { CheckTerminalFocus t79 }
    SelectSpace core-local Personal $personal t75
    SelectSpace core-local Unassigned $unassigned t79 # remembered, not the first live tab (t77)

    # Catalog-first: fall back to the left without taking focus from a user-chosen button.
    CommitTerminal $unassigned t82
    $button = FindId SettingsButton
    if ($CheckFocus) { $button.SetFocus() }
    CatalogFirst $unassigned t82
    AuthorizeAttach t81
    Signal t82 stream-end @{reason='killed'}
    CheckScope core-local Unassigned $unassigned t81
    if ($CheckFocus -and !$button.Current.HasKeyboardFocus) { throw 'Exit stole focus from Settings button' }

    # Focus was in the pane at exit, but moves to the sidebar while the new attach is held.
    if ($CheckFocus) {
        (WaitForTerminalText PaneHost $root 'Fixture t81').DocumentRange.GetEnclosingElement().SetFocus()
        CheckTerminalFocus t81
    }
    CatalogFirst $unassigned t81
    $state.holdAttach = $true; AuthorizeAttach t80
    Signal t81 stream-end @{reason='exited'; exit_code=0}
    [void](WaitFor 'held neighbor attachment' { !$state.holdAttach })
    $sidebar = FindId SidebarToggle
    if ($CheckFocus) { $sidebar.SetFocus() }
    $state.catalogEdit.SetResult('grant-attach')
    CheckScope core-local Unassigned $unassigned t80
    if ($CheckFocus -and !$sidebar.Current.HasKeyboardFocus) { throw 'Late attachment stole focus from sidebar' }

    $settings = OpenSettings -WaitForActivation
    CatalogFirst $unassigned t80
    AuthorizeAttach t79
    Signal t80 stream-end @{reason='exited'; exit_code=0}
    CheckScope core-local Unassigned $unassigned t79
    if ([PorchlightChrome]::GetForegroundWindow() -ne [IntPtr]$settings.Current.NativeWindowHandle -or
        !(FindId AppearanceCategory $settings).Current.HasKeyboardFocus) { throw 'Exit moved focus out of Settings' }
    CloseSettings $settings

    # No attach or detach authorized for a background exit. Then the last exit keeps its actual notice.
    $unassigned.Remove('t77'); Signal t77 finish-terminal
    CheckScope core-local Unassigned $unassigned t79
    CatalogFirst $unassigned t79
    Signal t79 stream-end @{reason='exited'; exit_code=0}
    [void](WaitFor 'last shell left empty pane with exit code' {
        (TabsMatch @() '') -and (PaneMatches $null '') -and (FindId Status).Current.Name -ceq 'Program exited (code 0).'
    })

    SelectSpace core-local Work $localWork ($startupTerminal ?? 't74')
    $route = $state.activeAddress
    CatalogFirst $localWork $route
    Signal $route stream-end @{reason='server_stop'}
    [void](WaitFor 'stream loss never follows the surviving tab' {
        (TabsMatch $localWork.Values '') -and (PaneMatches $null '') -and (FindId Status).Current.Name -ceq 'Terminal stream lost; no program exit confirmed.'
    })
}
