using namespace System.Windows.Automation
using namespace System.IO.Pipes
# Enter Per-Monitor V2 DPI awareness before UIAutomationClient initializes so UIA BoundingRectangle
# and Win32 window/hit-test calls agree on physical screen coordinates across mixed-DPI displays.
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class PorchlightChrome {
    [DllImport("user32")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32")] public static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32")] public static extern bool ShowWindowAsync(IntPtr hwnd, int command);
    [DllImport("user32", SetLastError=true)] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    public static void Resize(IntPtr hwnd, int w, int h) {
        var oldDpi = SetThreadDpiAwarenessContext((IntPtr)(-4));
        try {
            // SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE
            if (!SetWindowPos(hwnd, IntPtr.Zero, 0, 0, w, h, 0x16)) throw new System.ComponentModel.Win32Exception();
        } finally { SetThreadDpiAwarenessContext(oldDpi); }
    }
    [DllImport("user32")] public static extern uint MapVirtualKey(uint code, uint mapType);
    [DllImport("user32")] public static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32")] static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32", EntryPoint="GetWindowLongW")] static extern int GetWindowLong32(IntPtr hwnd, int index);
    public static bool HasMaximizeBox(IntPtr hwnd) => (GetWindowLong32(hwnd, -16) & 0x00010000) != 0;
    static IntPtr PackPoint(int x, int y) => (IntPtr)(uint)((x & 0xffff) | ((y & 0xffff) << 16));
    public static int Hit(IntPtr hwnd, int x, int y) {
        var oldDpi = SetThreadDpiAwarenessContext((IntPtr)(-4));
        try { return (int)SendMessage(hwnd, 0x0084, IntPtr.Zero, PackPoint(x, y)); }
        finally { SetThreadDpiAwarenessContext(oldDpi); }
    }
    public static void DoubleClickCaption(IntPtr hwnd, int x, int y) {
        var oldDpi = SetThreadDpiAwarenessContext((IntPtr)(-4));
        try {
            if (!PostMessage(hwnd, 0x00A3, (IntPtr)2, PackPoint(x, y))) throw new System.ComponentModel.Win32Exception();
        } finally { SetThreadDpiAwarenessContext(oldDpi); }
    }
}
'@
[void][PorchlightChrome]::SetProcessDpiAwarenessContext([IntPtr](-4))
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
. "$PSScriptRoot/../Find-TerminalItem.ps1"

function FindId($id, $within = $root) {
    $within.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, $id))
}
function SendFixtureKey($window, [ConsoleKey]$key) {
    # Address only this fixture window's input site, never the desktop keyboard.
    $site = $window.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::ClassNameProperty, 'InputSiteWindowClass'))
    $child = [IntPtr]$site.Current.NativeWindowHandle
    if ($child -eq [IntPtr]::Zero -or $site.Current.ProcessId -ne $viewer.Id -or [PorchlightChrome]::GetForegroundWindow() -ne [IntPtr]$window.Current.NativeWindowHandle) {
        throw 'No active fixture window input site'
    }
    $vk = [int]$key
    $down = ([PorchlightChrome]::MapVirtualKey($vk, 0) -shl 16) -bor 1
    if (![PorchlightChrome]::PostMessage($child, 0x100, $vk, $down) -or ![PorchlightChrome]::PostMessage($child, 0x101, $vk, (0xc0000000L -bor $down))) {
        throw "Could not send key $key to the fixture window"
    }
}

function WaitForTerminalText($hostId, $within, [string[]]$expected) {
    WaitFor "$hostId native terminal buffer: $($expected -join ' / ')" {
        $frame = FindId $hostId $within
        if (!$frame) { return }
        $pane = $frame.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::ClassNameProperty, 'TermControl'))
        $text = $null
        if (!$pane -or !$pane.TryGetCurrentPattern([TextPattern]::Pattern, [ref]$text)) { return }
        $screen = $text.DocumentRange.GetText(-1)
        foreach ($line in $expected) { if (!$screen.Contains($line)) { return } }
        $text
    }
}
function WaitFor($description, [scriptblock]$condition) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($peer.State -in 'Failed','Stopped' -or ($peer.State -eq 'Completed' -and !$state.disconnected)) { Receive-Job $peer; throw 'Fixture stopped unexpectedly' }
        if ($viewer.HasExited) { throw "Viewer exited ($($viewer.ExitCode)) waiting for $description" }
        $v = & $condition; if ($v) { return $v }
        Start-Sleep -Milliseconds 80
    } while ($clock.Elapsed.TotalSeconds -lt 10)
    $status = if ($root) { (FindId Status).Current.Name }
    throw "Timed out waiting for $description (Status: $status)"
}
# Release held fixture work in order. A routed edit carries its terminal and optional stream CLOSE.
function SendCatalogEdit([string[]]$edits, [string]$route, [hashtable]$end) {
    foreach ($edit in $edits) {
        if ($route) { $state.exitSignal = @{route=$route; end=$end} }
        $pending = $state.catalogEdit; $pending.SetResult($edit)
        [void](WaitFor "fixture took $edit" { $state.catalogEdit -ne $pending })
    }
}
function SendAgentEvent($type, $address, $data) {
    $state.agentEvent = @{ type=$type; terminal=$address; data=$data }
    $state.catalogEdit.SetResult('agent-event')
}
function ActivateFixtureWindow {
    [void](WaitFor 'foreground fixture window' {
        [PorchlightChrome]::GetForegroundWindow() -eq $hwnd -or [PorchlightChrome]::SetForegroundWindow($hwnd)
    })
}
function Pattern($id, $pattern) {
    (WaitFor $id { FindId $id }).GetCurrentPattern($pattern)
}
function SpaceItem($machine, $space) {
    $list = FindId "Spaces-$machine"
    if ($list) {
        $list.FindFirst('Children', [AndCondition]::new(
            [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ListItem),
            [PropertyCondition]::new([AutomationElement]::NameProperty, $space)))
    }
}
function SpacePattern($machine, $space) {
    (WaitFor "$machine / $space" { SpaceItem $machine $space }).GetCurrentPattern([SelectionItemPattern]::Pattern)
}
function StatusHidden {
    $status = FindId Status
    !$status -or $status.Current.IsOffscreen
}
function CaptionFits($expectedHeight) {
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    $row = (FindId AppTitleBar).Current.BoundingRectangle
    if (!$row -or $row.IsEmpty -or [Math]::Abs($row.Height / $scale - $expectedHeight) -gt 1) { return $false }
    # Check the visual bounds AND the native hit at the bottom of each button, not just its center.
    $roles = @{ Minimize=8; Maximize=9; Close=20 }
    foreach ($id in $roles.Keys) {
        $r = (FindId $id).Current.BoundingRectangle
        if (!$r -or $r.IsEmpty -or [Math]::Abs($r.Top - $row.Top) -gt 1 -or [Math]::Abs($r.Bottom - $row.Bottom) -gt 1 -or
            [PorchlightChrome]::Hit($hwnd, $r.Left + $r.Width / 2, $r.Bottom - 2 * $scale) -ne $roles[$id]) { return $false }
    }
    return $true
}
function TabsInCaption($firstTabLabel) {
    $strip = FindId TerminalTabs
    $tabs = $strip.Current.BoundingRectangle
    $minimize = (FindId Minimize).Current.BoundingRectangle
    $button = (FindId SidebarToggle).Current.BoundingRectangle
    if (!$tabs -or $tabs.IsEmpty -or !$minimize -or $minimize.IsEmpty -or !$button -or $button.IsEmpty) { return $false }
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    if ([PorchlightChrome]::Hit($hwnd, $button.Left + $button.Width / 2, $button.Top + $button.Height / 2) -ne 1) { return $false }
    $y = [int]($minimize.Top + $minimize.Height / 2)
    if ($tabs.Top -ge $y -or $tabs.Bottom -le $y -or $tabs.Right -gt $minimize.Left + 1) { return $false }
    if ([PorchlightChrome]::Hit($hwnd, $minimize.Left + $minimize.Width / 2, $y) -ne 8) { return $false } # HTMINBUTTON
    $open = $toggle.Current.ToggleState -eq 'On'
    if ($open -and [PorchlightChrome]::Hit($hwnd, ($button.Right + $tabs.Left) / 2, $y) -ne 2) { return $false } # HTCAPTION above the sidebar
    if ([PorchlightChrome]::Hit($hwnd, $tabs.Right - 8, $y) -ne 2) { return $false } # HTCAPTION in the footer
    if (!$firstTabLabel) { return $true }
    $tab = (Find-TerminalItem $strip $viewer.Id $firstTabLabel).Current.BoundingRectangle
    $frame = (FindId WorkspaceFrame).Current.BoundingRectangle
    if (!$frame -or $frame.IsEmpty -or !$tab -or $tab.IsEmpty) { return $false }
    # With the pane closed, the frame starts at the left client edge: mirror the toggle's outer gap.
    $expectedLeft = if ($open) { $frame.Left } else { $button.Right + ($button.Left - $frame.Left) }
    if ($open -and ([PorchlightChrome]::Hit($hwnd, $expectedLeft - 1, $y) -ne 2 -or
                    [PorchlightChrome]::Hit($hwnd, $expectedLeft + 1, $y) -ne 1)) { return $false }
    [Math]::Abs($tab.Left - $expectedLeft) -le 1 -and $tab.Top -lt $y -and $tab.Bottom -gt $y -and
        [Math]::Abs($button.Top - $tab.Top) -le $scale -and $tabs.Height -le $tab.Height + 9 * $scale -and
        [PorchlightChrome]::Hit($hwnd, $tab.Left + $tab.Width / 2, $y) -eq 1 # HTCLIENT on the tab itself
}
function TabsMatch([string[]]$expected, [string]$selected) {
    $tabs = FindId TerminalTabs
    if (!$tabs -or !$tabs.Current.IsEnabled) { return $false }
    $items = $tabs.FindAll('Descendants', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::TabItem))
    if ($items.Count -ne $expected.Count) { return $false }
    foreach ($label in $expected) {
        $item = Find-TerminalItem $tabs $viewer.Id $label
        if (!$item -or $item.GetCurrentPattern([SelectionItemPattern]::Pattern).Current.IsSelected -ne ($label -ceq $selected)) { return $false }
    }
    return $true
}
function AuthorizeAttach($address) {
    if (!$address -or $state.nextTerminal -or $state.expectDetach -or $state.activeAddress -ceq $address) {
        throw "Cannot authorize $address (pending: '$($state.nextTerminal)', active: '$($state.activeAddress)')"
    }
    $state.nextTerminal = $address # Consumed exactly once by the peer, never inferred from a client request.
}
function PaneMatches($address, $label) {
    !$state.nextTerminal -and !$state.expectDetach -and [string]$state.activeAddress -ceq [string]$address -and
        [string](FindId PaneHost).Current.Name -ceq [string]$label
}
function CheckTerminalFocus($address) {
    [void](WaitFor "keyboard focus in the native pane for $address" {
        $hostPane = FindId PaneHost
        if ($hostPane -and $state.activeAddress -ceq $address) {
            $pane = $hostPane.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::ClassNameProperty, 'TermControl'))
            $pane -and $pane.Current.HasKeyboardFocus
        }
    })
}
function FocusFixturePane($address) {
    $text = WaitForTerminalText PaneHost $root @("Fixture $address")
    $text.DocumentRange.GetEnclosingElement().SetFocus()
    CheckTerminalFocus $address
    [void](WaitFor "focus-in on $address" { $state.focusedAddress -ceq $address })
}
function CheckScope($machine, $space, $terminals, $address) {
    $label = if ($address) { $terminals[$address] } else { '' }
    [void](WaitFor "$machine / $space, tabs [$($terminals.Values -join ', ')], viewer '$address'" {
        $item = SpaceItem $machine $space
        (StatusHidden) -and $item -and $item.GetCurrentPattern([SelectionItemPattern]::Pattern).Current.IsSelected -and
            (TabsMatch $terminals.Values $label) -and (PaneMatches $address $label)
    })
    if ($machine -eq 'core-studio' -and (SpacePattern core-local Work).Current.IsSelected) { throw 'Two spaces selected' }
}
function SelectSpace($machine, $space, $terminals, $address, [switch]$focusSettings) {
    $selection = SpacePattern $machine $space
    if ($terminals.Count) { AuthorizeAttach $address }
    else { $state.expectDetach = [bool]$state.activeAddress } # Empty destination: CLOSE only if leaving a viewer.
    if ($CheckFocus) { (SpaceItem $machine $space).SetFocus() } # Start from the same focus owner as a sidebar click.
    $selection.Select()
    if ($focusSettings) { (FindId SettingsButton).SetFocus() } # The peer is still holding the old channel's CLOSE.
    CheckScope $machine $space $terminals $address
    if ($focusSettings) {
        if (!(FindId SettingsButton).Current.HasKeyboardFocus) { throw 'The new terminal took focus back from Settings.' }
    } elseif ($CheckFocus -and $address) { CheckTerminalFocus $address }
}
function CommitTerminal($terminals, $address) {
    $label = $terminals[$address]; $previous = $state.activeAddress
    $item = WaitFor "terminal tab $label" { Find-TerminalItem (FindId TerminalTabs) $viewer.Id $label }
    $selection = $item.GetCurrentPattern([SelectionItemPattern]::Pattern)
    AuthorizeAttach $address
    $selection.Select()
    if (!(StatusHidden)) { throw "Unexpected notice while switching to $label" }
    [void](WaitFor "selected and attached $label" {
        (TabsMatch $terminals.Values $label) -and (PaneMatches $address $label) -and (StatusHidden)
    })
    [void](WaitFor "repaint of $address in the native pane" {
        $hostElement = FindId PaneHost; if (!$hostElement) { return }
        $pane = $hostElement.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::ClassNameProperty, 'TermControl'))
        $pattern = $null
        if ($pane -and $pane.TryGetCurrentPattern([TextPattern]::Pattern, [ref]$pattern)) {
            $screen = $pattern.DocumentRange.GetText(-1)
            $screen.Contains("Fixture $address") -and (!$previous -or !$screen.Contains("Fixture $previous"))
        }
    })
}

function New-FixtureStartInfo($name, $SettingsPath, $NotificationLog, $ChildEnvironment) {
    $start = [Diagnostics.ProcessStartInfo]::new($exePath); $start.UseShellExecute = $false
    $start.Environment['HERDR_APP_HOME'] = Join-Path ([IO.Path]::GetTempPath()) $name # private, no programs.json overrides
    foreach ($key in $ChildEnvironment.Keys) {
        if ($null -eq $ChildEnvironment[$key]) { [void]$start.Environment.Remove($key) }
        else { $start.Environment[$key] = $ChildEnvironment[$key] }
    }
    $start.ArgumentList.Add("--pipe=\\.\pipe\$name")
    if ($null -ne $NotificationLog) { $start.ArgumentList.Add("--notification-log=$NotificationLog") } else { $start.ArgumentList.Add('--no-notifications') }
    if ($SettingsPath) { $start.ArgumentList.Add("--settings=$SettingsPath") } else { $start.ArgumentList.Add('--no-settings') }
    $start
}

function WaitForFixtureWindow {
    $handle = WaitFor 'viewer HWND' { $viewer.Refresh(); if ($viewer.MainWindowHandle -ne [IntPtr]::Zero) { $viewer.MainWindowHandle } }
    $window = [AutomationElement]::FromHandle($handle)
    if ($window.Current.ProcessId -ne $viewer.Id) { throw 'Wrong HWND owner' }
    $window
}

# Each invocation owns its viewer, pipe, peer and mutable expectations. Suite scriptblocks
# run in this scope chain so UI helpers always address this viewer and its authorized channel.
function Invoke-SmokeFixture([Parameter(Mandatory)][scriptblock]$Test, [scriptblock]$BeforeConnect, [switch]$Instant, [switch]$PaintCells, [string[]]$FontArguments = @(), [hashtable]$ChildEnvironment = @{}, [string]$SettingsPath, $NotificationLog = $null) {
    # Expected wire routes and their UI labels are deliberately distinct on the relayed core.
    $localWork = @{ t74='t74 · local twin · pwsh'; t76='t76 · work sibling' }
    $remoteWork = @{ 'core-studio/t74'='studio/t74 · remote twin'; 'core-studio/t76'='studio/t76 · remote sibling' }
    $unassigned = @{ t77='t77 · loose first'; t78='t78 · loose second' }
    $personal = @{ t75='t75 · π - ScopeJobs' }
    # Bind before starting the viewer. One hello and one subscription on this pipe; no real core or program.
    $name = 'porchlight-smoke-' + [guid]::NewGuid().ToString('N')
    $pipe = [NamedPipeServerStream]::new($name, 'InOut', 1, 'Byte', 'Asynchronous,CurrentUserOnly')
    $state = [hashtable]::Synchronized(@{ catalogEdit=[Threading.Tasks.TaskCompletionSource[string]]::new(); closing=$false; expectDetach=$false
        nextTerminal=$null; activeAddress=$null; resizeCount=0; columns=0; paintCells=$PaintCells.IsPresent; measureTabs=$MeasureSwitchTabs; deferLocalLayout=($Startup -eq 'Select') })
    $viewer = $peer = $root = $null
    try {
        $start = New-FixtureStartInfo $name $SettingsPath $NotificationLog $ChildEnvironment
        foreach ($arg in $FontArguments) { $start.ArgumentList.Add($arg) }
        if ($Instant) { $start.ArgumentList.Add('--no-sidebar-animation') }
        if ($Startup -ne 'Default') { $start.ArgumentList.Add('--select=t76') }
        if ($Startup -eq 'Browse') { $start.ArgumentList.Add('--browse') }
        $startupTerminal = switch ($Startup) { 'Default' { 't74' } 'Select' { 't76' } 'Browse' { $null } }
        if ($startupTerminal) { AuthorizeAttach $startupTerminal }
        $viewer = [Diagnostics.Process]::Start($start)
        $root = WaitForFixtureWindow
        $hwnd = [IntPtr]$root.Current.NativeWindowHandle
        $toggle = Pattern SidebarToggle ([TogglePattern]::Pattern)
        if ($toggle.Current.ToggleState -ne 'On') { $toggle.Toggle() } # Narrow windows start collapsed.
        if ($BeforeConnect) { & $BeforeConnect }
        if ($CheckFocus) {
            # Allow startup auto-selection only after the fixture owns keyboard focus, not in a background window.
            ActivateFixtureWindow
        }
        $peer = Start-ThreadJob -FilePath "$PSScriptRoot/FakeGateway.ps1" -ArgumentList $pipe,$state
        if ($CheckFocus -and $startupTerminal) { CheckTerminalFocus $startupTerminal } # No click or tab switch at launch.
        CheckScope core-local Work $localWork $startupTerminal # No manual tab selection at launch.
        & $Test

        $state.closing = $true
        (Pattern Close ([InvokePattern]::Pattern)).Invoke()
        if (!$viewer.WaitForExit(5000)) { throw 'Viewer did not close normally' }
        if ($viewer.ExitCode -ne 0) { throw "Viewer exit code $($viewer.ExitCode)" }
        if (!(Wait-Job $peer -Timeout 5)) { throw 'Fixture did not see viewer disconnect' }
        Receive-Job $peer
    } finally {
        try {
            if ($viewer -and !$viewer.HasExited) { $viewer.Kill(); $viewer.WaitForExit() }
        } finally {
            $pipe.Dispose(); if ($peer) { Remove-Job $peer -Force }; if ($viewer) { $viewer.Dispose() }
        }
    }
}
