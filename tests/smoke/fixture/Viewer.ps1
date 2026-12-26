using namespace System.Windows.Automation
using namespace System.IO.Pipes
# Query the fixture HWND's non-client hit test; don't move the mouse or send clicks to the desktop.
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class PorchlightChrome {
    [DllImport("user32")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32")] public static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32")] public static extern bool ShowWindowAsync(IntPtr hwnd, int command);
    [DllImport("user32")] public static extern uint MapVirtualKey(uint code, uint mapType);
    [DllImport("user32")] public static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32")] static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32", EntryPoint="GetWindowLongW")] static extern int GetWindowLong32(IntPtr hwnd, int index);

    public static bool HasMaximizeBox(IntPtr hwnd) => (GetWindowLong32(hwnd, -16) & 0x00010000) != 0;
    static IntPtr PackPoint(int x, int y) => (IntPtr)(uint)((x & 0xffff) | ((y & 0xffff) << 16));

    public static int Hit(IntPtr hwnd, int x, int y) =>
        (int)SendMessage(hwnd, 0x0084, IntPtr.Zero, PackPoint(x, y));

    public static void DoubleClickCaption(IntPtr hwnd, int x, int y) {
        int hit = Hit(hwnd, x, y);
        if (hit != 2) throw new InvalidOperationException($"Expected HTCAPTION (2) at ({x},{y}), got {hit}.");
        if (!PostMessage(hwnd, 0x00A3, (IntPtr)hit, PackPoint(x, y))) throw new System.ComponentModel.Win32Exception();
    }
}
'@
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
. "$PSScriptRoot/../Find-TerminalItem.ps1"
. "$PSScriptRoot/WindowFrame.ps1"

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
        $range = $text.DocumentRange # A newly mounted renderer may not have its first buffer yet.
        if (!$range) { return }
        $screen = $range.GetText(-1)
        foreach ($line in $expected) { if (!$screen.Contains($line)) { return } }
        $text
    }
}
# Use the distance between adjacent ASCII starts: the UIA range can include an extra trailing cell.
function TerminalCellPixels($text, [string]$word) {
    $range = $text.DocumentRange.FindText($word, $false, $false)
    if (!$range) { return }
    $first = $range.GetBoundingRectangles()
    [void]$range.MoveEndpointByUnit('Start', 'Character', 1)
    $second = $range.GetBoundingRectangles()
    if ($first.Count -eq 1 -and $second.Count -eq 1) {
        "$($second[0].Left - $first[0].Left)x$($first[0].Height)"
    }
}
function WaitFor($description, [scriptblock]$condition, [switch]$FastPoll) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($peer.State -in 'Failed','Stopped' -or ($peer.State -eq 'Completed' -and !$state.disconnected)) { Receive-Job $peer; throw 'Fixture stopped unexpectedly' }
        if ($viewer.HasExited) { throw "Viewer exited ($($viewer.ExitCode)) waiting for $description" }
        $v = & $condition; if ($v) { return $v }
        if (!$FastPoll) { Start-Sleep -Milliseconds 80 }
    } while ($clock.Elapsed.TotalSeconds -lt 10)
    $status = if ($root) { (FindId Status).Current.Name }
    throw "Timed out waiting for $description (Status: $status)"
}
function WaitForHover($bounds, $description) {
    EnsureScreenPixelHelpers
    Write-Host "Hover $description without clicking."
    [void](WaitFor "pointer over $description" {
        $pt = [Drawing.Point]::Empty
        [PorchlightSmoke.ScreenPixels]::GetCursorPos([ref]$pt) -and $bounds.Contains($pt.X, $pt.Y)
    })
}
# Release held fixture work in order. A routed edit carries its terminal and optional stream CLOSE.
function SendCatalogEdit([string[]]$edits, [string]$route, [hashtable]$end, [switch]$NoWait) {
    if ($NoWait -and $edits.Count -ne 1) { throw 'Only one catalog edit can be sent without waiting' }
    foreach ($edit in $edits) {
        if ($route) { $state.exitSignal = @{route=$route; end=$end} }
        $pending = $state.catalogEdit; $pending.SetResult($edit)
        if ($NoWait) { return }
        [void](WaitFor "fixture took $edit" { $state.catalogEdit -ne $pending })
    }
}
function SendMachineEdit([ValidateSet('drop','reconnect','rename','add','remove')][string]$operation,
    [string]$id, [string]$Name, [string]$Status, [hashtable[]]$Terminals, [hashtable]$Layout) {
    $state.machineEdit = @{ operation=$operation; id=$id; name=$Name; status=$PSBoundParameters['Status']; terminals=$Terminals; layout=$Layout }
    SendCatalogEdit machine
}
function SendAgentEvent($type, $address, $data) {
    $state.agentEvent = @{ type=$type; terminal=$address; data=$data }
    SendCatalogEdit agent-event
}
function ActivateFixtureWindow {
    # Give UIA a focusable target in this fixture before the first connection.
    if (!$peer -and [PorchlightChrome]::GetForegroundWindow() -ne $hwnd) { (FindId SidebarToggle).SetFocus() }
    [void](WaitFor 'foreground fixture window' {
        [PorchlightChrome]::GetForegroundWindow() -eq $hwnd -or [PorchlightChrome]::SetForegroundWindow($hwnd)
    })
}
function Pattern($id, $pattern) {
    (WaitFor $id { FindId $id }).GetCurrentPattern($pattern)
}
function SpaceButton($machineId, $expectedName) {
    $header = FindId "MachineGroupHeader-$machineId"
    if (!$header) { return }
    $button = FindId CreateSpaceButton $header
    if ($button -and $expectedName -and $button.Current.Name -cne "Create space on $expectedName") {
        throw "Wrong create action on ${machineId}: $($button.Current.Name)"
    }
    $button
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
function LeadingProgramIcon($parent, $name, $size, $title) {
    $icon = FindId ProgramIcon $parent
    if (!$icon -or $icon.Current.IsOffscreen -or $icon.Current.Name -cne $name -or !$title -or $title.IsEmpty) { return }
    $bounds = $icon.Current.BoundingRectangle
    $pixels = $size * [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    if (!$bounds.IsEmpty -and [Math]::Abs($bounds.Width - $pixels) -le 1 -and [Math]::Abs($bounds.Height - $pixels) -le 1 -and
        $bounds.Right -lt $title.Left -and $bounds.Top -lt $title.Bottom -and $bounds.Bottom -gt $title.Top) { $bounds }
}
function HasExecutionBadge($row, $icon, $machine) {
    $badges = $row.FindAll('Descendants', [PropertyCondition]::new([AutomationElement]::NameProperty, $machine))
    $badges.Count -eq 1 -and $badges[0].Current.AutomationId -ceq $icon -and !$badges[0].Current.IsOffscreen
}
function StatusHidden {
    $status = FindId Status
    !$status -or $status.Current.IsOffscreen
}
function CaptionFits($expectedHeight, [Nullable[int]]$TopEdgeY = $null) {
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    $row = (FindId AppTitleBar).Current.BoundingRectangle
    if (!$row -or $row.IsEmpty -or [Math]::Abs($row.Height / $scale - $expectedHeight) -gt 1) { return $false }
    # Check the visual bounds, bottom hit, and (when requested) exact top-edge hit of each button.
    $roles = @{ Minimize=8; Maximize=9; Close=20 }
    foreach ($id in $roles.Keys) {
        $r = (FindId $id).Current.BoundingRectangle
        if (!$r -or $r.IsEmpty -or [Math]::Abs($r.Top - $row.Top) -gt 1 -or [Math]::Abs($r.Bottom - $row.Bottom) -gt 1) { return $false }
        $cx = [int]($r.Left + $r.Width / 2)
        if ([PorchlightChrome]::Hit($hwnd, $cx, $r.Bottom - 2 * $scale) -ne $roles[$id]) { return $false }
        if ($null -ne $TopEdgeY -and [PorchlightChrome]::Hit($hwnd, $cx, $TopEdgeY) -ne $roles[$id]) { return $false }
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
    $frame = (FindId TerminalArea).Current.BoundingRectangle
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
    if (!$address -or $state.nextTerminal) {
        throw "Cannot authorize $address (pending: '$($state.nextTerminal)', active: '$($state.activeAddress)')"
    }
    if ($state.roots.ContainsKey($address)) { return } # A warm selection must reuse the original channel.
    $state.nextTerminal = $address # Consumed exactly once by the peer, never inferred from a client request.
}
function PaneMatches($address, $label) {
    if ($state.nextTerminal -or ($address -and !$state.roots.ContainsKey($address)) -or
        [string](FindId PaneHost).Current.Name -cne [string]$label) { return $false }
    $state.activeAddress = $address # The displayed pane comes from UIA, not the last grant or keyboard focus.
    return $true
}
function CheckTerminalFocus($address) {
    [void](WaitFor "keyboard focus in the native pane for $address" {
        $hostPane = FindId PaneHost
        if ($hostPane -and $state.focusedAddress -ceq $address) {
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
function CheckRemovedSpace($machine, $space, $id) {
    [void](WaitFor "removed $machine / $space, no selected space, tabs or pane" {
        $add = FindId AddButton (FindId TerminalTabs)
        $selected = (FindId MachineBrowser).FindFirst('Descendants', [AndCondition]::new(
            [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ListItem),
            [PropertyCondition]::new([SelectionItemPattern]::IsSelectedProperty, $true)))
        $layout = $state.layouts[$machine]
        $layout -and $id -cnotin $layout.value.spaces.id -and !(SpaceItem $machine $space) -and
            !$selected -and (!$add -or $add.Current.IsOffscreen) -and (TabsMatch @() '') -and (PaneMatches $null '')
    })
}
function CheckScope($machine, $space, $terminals, $address) {
    $label = if ($address) { $terminals[$address] } else { '' }
    [void](WaitFor "$machine / $space, tabs [$($terminals.Values -join ', ')], pane '$address'" {
        $item = SpaceItem $machine $space
        # A layout move can replace the sidebar row between lookup and selection.
        $selection = $null
        (StatusHidden) -and $item -and $item.TryGetCurrentPattern([SelectionItemPattern]::Pattern, [ref]$selection) -and $selection.Current.IsSelected -and
            (TabsMatch $terminals.Values $label) -and (PaneMatches $address $label)
    })
    if ($machine -eq 'core-studio' -and (SpacePattern core-local Work).Current.IsSelected) { throw 'Two spaces selected' }
}
function SelectSpace($machine, $space, $terminals, $address, [switch]$focusSettings) {
    $selection = SpacePattern $machine $space
    if ($terminals.Count) { AuthorizeAttach $address }
    if ($CheckFocus) { (SpaceItem $machine $space).SetFocus() } # Start from the same focus owner as a sidebar click.
    $selection.Select()
    if ($focusSettings) { (FindId SettingsButton).SetFocus() }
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
    foreach ($key in $ChildEnvironment.Keys) {
        if ($null -eq $ChildEnvironment[$key]) { [void]$start.Environment.Remove($key) }
        else { $start.Environment[$key] = $ChildEnvironment[$key] }
    }
    $start.ArgumentList.Add("--pipe=\\.\pipe\$name")
    if ($null -ne $NotificationLog) { $start.ArgumentList.Add("--notification-log=$NotificationLog") } else { $start.ArgumentList.Add('--no-notifications') }
    if ($SettingsPath) { $start.ArgumentList.Add("--settings=$SettingsPath") } else { $start.ArgumentList.Add('--no-settings') }
    $start
}

function AssertMainWindowLaunch {
    $window = $root.GetCurrentPattern([WindowPattern]::Pattern)
    [void](WaitForWithDetail 'restored, centered 80% launch and initial sidebar layout' {
        param($capture)
        $geo = GetWindowFrameGeometry $hwnd
        $work = $geo.WorkArea
        $bounds = $geo.Window
        $visualState = $window.Current.WindowVisualState
        $frame = (FindId TerminalArea).Current.BoundingRectangle
        # XAML lays out the client, not the outer resize borders.
        $expected = if ($geo.Client.Width * 96 -ge 800 * $geo.WindowDpi) { 'On' } else { 'Off' }
        $sidebar = $toggle.Current.ToggleState
        $capture.Last = "$(FormatWindowFrameGeometry $geo) state=$visualState terminalArea=$frame sidebar=$sidebar expected=$expected"
        if (!$frame -or $frame.IsEmpty -or [Math]::Abs($frame.Right - $geo.Client.Right) -gt 1 -or
            $visualState -ne 'Normal' -or $geo.IsZoomed -or $geo.WindowDpi -ne $geo.MonitorDpi -or
            [Math]::Abs($bounds.Width - 0.8 * $work.Width) -gt 1 -or [Math]::Abs($bounds.Height - 0.8 * $work.Height) -gt 1 -or
            [Math]::Abs(($bounds.Left - $work.Left) - ($work.Right - $bounds.Right)) -gt 2 -or
            [Math]::Abs(($bounds.Top - $work.Top) - ($work.Bottom - $bounds.Bottom)) -gt 2 -or $sidebar -ne $expected) { return }
        $mainWindowLaunches.Add($geo)
        Write-Verbose "Verified initial MainWindow: $($capture.Last)"
        $true
    })
}

function ResizeFixtureInDips($width, $height) {
    $geo = GetWindowFrameGeometry $hwnd
    $work = $geo.WorkArea
    $size = FitWindowSizeInDips $work $geo.WindowDpi $width $height
    $x = $work.Left + [int](($work.Width - $size.Width) / 2)
    $y = $work.Top + [int](($work.Height - $size.Height) / 2)
    [void](SetRestoredWindowBounds $hwnd (NewScreenRect $x $y $size.Width $size.Height))
}

function ResizeAcrossSidebarThreshold($width, $height) {
    $geo = GetWindowFrameGeometry $hwnd
    $threshold = [int][Math]::Ceiling(800 * $geo.WindowDpi / 96.0)
    if ($geo.Client.Width -lt $threshold) {
        # Center the intermediate frame on this monitor even if a portrait display cannot fit it.
        $work = $geo.WorkArea
        $wideWidth = $threshold + $geo.Insets.Left + $geo.Insets.Right
        $x = $work.Left + [int](($work.Width - $wideWidth) / 2)
        $flags = 0x0014 # SWP_NOZORDER | SWP_NOACTIVATE
        if ($wideWidth -gt $work.Width) { $flags = $flags -bor 0x0400 } # SWP_NOSENDCHANGING: avoid the tracking limit.
        if (![PorchlightSmoke.ScreenPixels]::SetWindowPos($hwnd, [IntPtr]::Zero, $x, $geo.Window.Top, $wideWidth, $geo.Window.Height, $flags)) {
            throw "Could not establish a wide layout on $($geo.MonitorDevice)"
        }
    }
    [void](WaitForWithDetail 'wide layout before auto-collapse' {
        param($capture)
        $live = GetWindowFrameGeometry $hwnd
        $frame = (FindId TerminalArea).Current.BoundingRectangle
        $capture.Last = "$(FormatWindowFrameGeometry $live) terminalArea=$frame"
        $live.MonitorDevice -ceq $geo.MonitorDevice -and $live.WindowDpi -eq $live.MonitorDpi -and
            $frame -and !$frame.IsEmpty -and [Math]::Abs($frame.Right - $live.Client.Right) -le 1 -and
            ($frame.Right - $live.Client.Left) * 96 -ge 800 * $live.WindowDpi
    })
    ResizeFixtureInDips $width $height
    [void](WaitFor 'sidebar auto-collapsed after the narrow resize' { $toggle.Current.ToggleState -eq 'Off' })
}

# Dot-source in either launcher to initialize its $root, $hwnd and $toggle.
function InitializeFixtureWindow {
    $hwnd = WaitFor 'viewer HWND' { $viewer.Refresh(); if ($viewer.MainWindowHandle -ne [IntPtr]::Zero) { $viewer.MainWindowHandle } }
    $root = [AutomationElement]::FromHandle($hwnd)
    if ($root.Current.ProcessId -ne $viewer.Id) { throw 'Wrong HWND owner' }
    $toggle = Pattern SidebarToggle ([TogglePattern]::Pattern)
    AssertMainWindowLaunch
    # The remaining fixture checks need the sidebar even on narrow displays.
    if ($toggle.Current.ToggleState -ne 'On') { $toggle.Toggle() }
}

# Each invocation owns its viewer, pipe, peer and mutable expectations. Suite scriptblocks
# run in this scope chain so UI helpers always address this viewer and its authorized channel.
function Invoke-SmokeFixture([Parameter(Mandatory)][scriptblock]$Test, [scriptblock]$BeforeConnect, [string]$SelectAddress, [switch]$ExpectUnavailable, [switch]$Instant, [switch]$PaintCells, [string[]]$FontArguments = @(), [hashtable]$ChildEnvironment = @{}, [string]$SettingsPath, $NotificationLog = $null) {
    # Expected wire routes and their UI labels are deliberately distinct on the relayed core.
    $localWork = @{ t74='t74 · pwsh'; t76='t76 · work sibling' }
    $remoteWork = @{ 'core-studio/t74'='studio/t74 · remote twin'; 'core-studio/t76'='studio/t76 · remote sibling' }
    $tools = @{ t77='t77 · build logs'; t78='t78 · test logs' }
    $personal = @{ t75='t75 · π - ScopeJobs' }
    # Bind before starting the viewer. One hello and one subscription on this pipe; no real core or program.
    $name = 'porchlight-smoke-' + [guid]::NewGuid().ToString('N')
    $pipe = [NamedPipeServerStream]::new($name, 'InOut', 1, 'Byte', 'Asynchronous,CurrentUserOnly')
    $state = [hashtable]::Synchronized(@{ catalogEdit=[Threading.Tasks.TaskCompletionSource[string]]::new(); closing=$false; roots=[hashtable]::Synchronized(@{})
        nextTerminal=$null; activeAddress=$null; paintCells=$PaintCells.IsPresent; measureTabs=$MeasureSwitchTabs; deferLocalLayout=($Startup -eq 'Select') })
    $viewer = $peer = $root = $null
    try {
        $start = New-FixtureStartInfo $name $SettingsPath $NotificationLog $ChildEnvironment
        foreach ($arg in $FontArguments) { $start.ArgumentList.Add($arg) }
        if ($Instant) { $start.ArgumentList.Add('--no-sidebar-animation') }
        if ($SelectAddress) { $start.ArgumentList.Add("--select=$SelectAddress") }
        elseif ($Startup -ne 'Default') { $start.ArgumentList.Add('--select=t76') }
        if ($Startup -eq 'Browse') { $start.ArgumentList.Add('--browse') }
        $startupTerminal = switch ($Startup) { 'Default' { 't74' } 'Select' { 't76' } 'Browse' { $null } }
        if ($startupTerminal -and !$ExpectUnavailable) { AuthorizeAttach $startupTerminal }
        $viewer = [Diagnostics.Process]::Start($start)
        . InitializeFixtureWindow
        if ($BeforeConnect) { & $BeforeConnect }
        if ($CheckFocus) {
            # Allow startup auto-selection only after the fixture owns keyboard focus, not in a background window.
            ActivateFixtureWindow
        }
        $peer = Start-ThreadJob -FilePath "$PSScriptRoot/FakeGateway.ps1" -ArgumentList $pipe,$state
        if ($ExpectUnavailable) {
            [void](WaitFor "unavailable exact selection: $SelectAddress" {
                (FindId Status).Current.Name -ceq 'The requested terminal is not live on this machine.'
            })
        } else {
            if ($CheckFocus -and $startupTerminal -and !$SelectAddress) { CheckTerminalFocus $startupTerminal }
            CheckScope core-local Work $localWork $startupTerminal # No manual tab selection at launch.
        }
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
