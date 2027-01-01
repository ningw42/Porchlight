using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/SettingsWindow.ps1"

# Only this opt-in suite uses real desktop input. PostMessage doesn't set GetKeyState.
Add-Type @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
public static class ShortcutInput {
    // INPUT on x64/ARM64: type, aligned union of KEYBDINPUT and MOUSEINPUT.
    [StructLayout(LayoutKind.Explicit, Size=40)]
    struct Input {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public ushort Key;
        [FieldOffset(12)] public uint Flags;
        [FieldOffset(8)] public int X;
        [FieldOffset(12)] public int Y;
        [FieldOffset(20)] public uint MouseFlags;
    }
    [DllImport("user32")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32", SetLastError=true)] static extern uint SendInput(uint count, Input[] batch, int size);

    [DllImport("user32")] static extern int GetSystemMetrics(int metric);
    [DllImport("user32")] static extern IntPtr WindowFromPoint(System.Drawing.Point point);
    [DllImport("user32")] static extern IntPtr GetAncestor(IntPtr hwnd, int flags);
    [DllImport("user32")] public static extern bool GetCursorPos(out System.Drawing.Point point);

    public static void Move(IntPtr hwnd, uint pid, System.Drawing.Point point, bool restore) {
        if (!restore && GetAncestor(WindowFromPoint(point), 2) != hwnd)
            throw new InvalidOperationException("Hover point is not on the fixture.");
        var move = new Input {
            X = (int)((point.X - GetSystemMetrics(76) + 0.5) * 65536 / GetSystemMetrics(78)),
            Y = (int)((point.Y - GetSystemMetrics(77) + 0.5) * 65536 / GetSystemMetrics(79)),
            MouseFlags = 0xC001 // ABSOLUTE | VIRTUALDESK | MOVE
        };
        Send(hwnd, pid, new[] { move });
    }

    public static void Press(IntPtr hwnd, uint pid, ushort[] chord, int downs) {
        var batch = new List<Input>();
        // Distinguish right Alt and the dedicated arrow keys from left Alt and the keypad.
        foreach (var key in chord) {
            bool extended = key == 0xA5 || (key >= 0x25 && key <= 0x28);
            batch.Add(new Input { Type=1, Key=key, Flags=extended ? 1u : 0u });
        }
        for (int i=1; i<downs; i++) batch.Add(batch[^1]);
        for (int i=chord.Length-1; i>=0; i--)
            batch.Add(new Input { Type=1, Key=chord[i], Flags=batch[i].Flags | 2 });
        Send(hwnd, pid, batch.ToArray());
    }

    static void Send(IntPtr hwnd, uint pid, Input[] batch) {
        foreach (int key in new[] { 1, 2, 4, 0x10, 0x11, 0x12, 0x5B, 0x5C })
            if (GetAsyncKeyState(key) < 0) throw new InvalidOperationException("Release desktop modifiers before testing.");
        if (GetWindowThreadProcessId(hwnd, out var owner) == 0 || owner != pid || GetForegroundWindow() != hwnd)
            throw new InvalidOperationException("Foreground window is not the expected fixture; refusing input.");
        if (SendInput((uint)batch.Length, batch, Marshal.SizeOf<Input>()) != batch.Length)
            throw new System.ComponentModel.Win32Exception();
    }
}
'@

function Press([ushort[]]$keys, $downs = 1, $window = $root) {
    [ShortcutInput]::Press([IntPtr]$window.Current.NativeWindowHandle, $viewer.Id, $keys, $downs)
}
function CheckMode($mode) {
    [void](WaitFor "sidebar in $mode (line $($MyInvocation.ScriptLineNumber), binding: $binding)" { (Pattern $mode ([SelectionItemPattern]::Pattern)).Current.IsSelected })
}
function ExpectInput([ushort[]]$keys, [byte[]]$bytes, $view = $state.roots.t74) {
    $view.expectInputByte = $bytes
    Press $keys
    [void](WaitFor "expected input on $($view.activeAddress) ($binding)" { $null -eq $view.expectInputByte })
}
function CheckTyping($route = 't74') {
    CheckTerminalFocus $route
    ExpectInput 0x4B ([byte][char]'k') $state.roots[$route]
}
function CheckNavigation([ushort[]]$chord, $space, $terminals, $route, $downs = 1) {
    AuthorizeAttach $route
    Press $chord -downs $downs
    CheckScope core-local $space $terminals $route
    CheckTyping $route
}

$Startup = 'Default'
$CheckFocus = $true
$ctrlShift = 0xA2,0xA0 # Left Ctrl + Left Shift
$ctrlShiftAlt = $ctrlShift + 0xA4 # Left Alt, not AltGr
$newTabChord = $ctrlShift + [ConsoleKey]::T
$nextTabChord = $ctrlShift + [ConsoleKey]::RightArrow
$previousTabChord = $ctrlShift + [ConsoleKey]::LeftArrow
$nextSpaceChord = $ctrlShift + [ConsoleKey]::DownArrow
$previousSpaceChord = $ctrlShift + [ConsoleKey]::UpArrow
$nextAgentChord = $ctrlShiftAlt + [ConsoleKey]::DownArrow
$previousAgentChord = $ctrlShiftAlt + [ConsoleKey]::UpArrow
$switchModeChord = $ctrlShift + [ConsoleKey]::S
$visibilityChord = $ctrlShift + [ConsoleKey]::B
$settingsChord = 0xA2,[ConsoleKey]::OemComma

Invoke-SmokeFixture -BeforeConnect {
    $state.extraTargets = @{
        t76 = @{ address='t76'; name='work sibling'; state='live'; status=@{app='pi'; state='working'}; labels=@{'porchlight.space'='sp1'} }
        t77 = @{ address='t77'; name='build logs'; state='live'; status=@{app='pi'; state='idle'} }
    }
} -Test {
    # This gateway doesn't offer creation. It rejects any unexpected terminal DATA.
    Press $newTabChord -downs 2
    CheckTyping
    CheckNavigation $nextTabChord Work $localWork t76 -downs 4
    CheckNavigation $previousTabChord Work $localWork t74
    CheckNavigation $nextSpaceChord Personal $personal t75
    CheckNavigation $previousSpaceChord Work $localWork t74
    CheckNavigation $nextAgentChord Work $localWork t76 # First agent, not the next space
    CheckNavigation $previousAgentChord Tools $tools t77 # Wrap to the last agent
}

Invoke-SmokeFixture -Instant -Test {
    CheckTyping
    Press $switchModeChord
    CheckMode AgentsMode
    CheckTyping
    Press $switchModeChord -downs 4
    CheckTyping # Fence the whole burst before testing the final selection.
    CheckMode SpacesMode

    $old = [Drawing.Point]::Empty
    if (![ShortcutInput]::GetCursorPos([ref]$old)) { throw 'Cursor position unavailable' }
    $bounds = (FindId SidebarToggle).Current.BoundingRectangle
    $point = [Drawing.Point]::new($bounds.Left + $bounds.Width / 2, $bounds.Top + $bounds.Height / 2)
    [ShortcutInput]::Move($hwnd, $viewer.Id, $point, $false)
    try {
        $tooltip = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ToolTip)
        [void](WaitFor 'live hover tooltip' { $root.FindFirst('Descendants', $tooltip) })
        Press $switchModeChord
        CheckMode AgentsMode
        CheckTyping
        Press $switchModeChord
        CheckMode SpacesMode
    } finally {
        [ShortcutInput]::Move($hwnd, $viewer.Id, $old, $true)
    }

    Press $visibilityChord -downs 2
    [void](WaitFor 'collapsed sidebar' { !(FindId SidebarMode) })
    CheckTyping
    Press $switchModeChord
    CheckTyping
    if ($toggle.Current.ToggleState -ne 'Off') { throw 'Shortcut expanded the sidebar' }
    Press $visibilityChord
    CheckMode AgentsMode
    CheckTyping
    Press $settingsChord
    $settings = WaitForOpenSettings
    # Closing via UIA can overtake queued input. Fence it with a real Settings focus move.
    $category = WaitFor 'Appearance category' { FindId AppearanceCategory $settings }
    $category.SetFocus()
    [void](WaitFor 'keyboard focus on Settings navigation' { $category.Current.HasKeyboardFocus })
    Press $switchModeChord -window $settings
    Press 0x09 -window $settings
    [void](WaitFor 'Tab moved focus inside Settings' { !$category.Current.HasKeyboardFocus })
    CloseSettings $settings
    [void](WaitFor 'active main window' { [PorchlightChrome]::GetForegroundWindow() -eq $hwnd })
    CheckMode AgentsMode
    CheckTyping
}

Invoke-SmokeFixture -BeforeConnect {
    $state.extraTargets = @{ t85 = @{address='t85'; name='Review'; state='live'; parent='t74'} }
    $state.auxiliary = [hashtable]::Synchronized(@{nextTerminal='t85'; resizeCount=0})
} -Test {
    $open = Pattern SpaceBackstage ([InvokePattern]::Pattern)
    $open.Invoke()
    [void](WaitFor 'picker search focus' { (FindId BackstageSearch).Current.HasKeyboardFocus })
    Press $switchModeChord
    Press $visibilityChord
    Press 0x1B # Escape belongs to the picker
    [void](WaitFor 'picker closed' { !(FindId BackstageSearch) })
    CheckTerminalFocus t74
    CheckMode SpacesMode
    Press $switchModeChord
    CheckMode AgentsMode
    CheckTyping
    $open.Invoke()
    [void](WaitFor 'picker search focus' { (FindId BackstageSearch).Current.HasKeyboardFocus })
    Press 0x0D
    $card = (WaitForTerminalText BackstageCard $root 'Fixture t85').DocumentRange.GetEnclosingElement()
    [void](WaitFor 'card focus' { $card.Current.HasKeyboardFocus -and $state.auxiliary.focusedAddress -ceq 't85' })
    Press $switchModeChord
    CheckMode SpacesMode
    if (!$card.Current.HasKeyboardFocus) { throw 'Shortcut stole focus from Backstage' }
    ExpectInput 0x4B ([byte][char]'k') $state.auxiliary
}

$Startup = 'Browse'
Invoke-SmokeFixture -Test {
    $button = FindId SidebarToggle
    $button.SetFocus()
    [void](WaitFor 'sidebar button focus without a terminal' { $button.Current.HasKeyboardFocus })
    Press $switchModeChord
    CheckMode AgentsMode
    if (!$button.Current.HasKeyboardFocus) { throw 'Shortcut moved keyboard focus' }
}

function WaitShortcutFocus($id) {
    [void](WaitFor "focus on $id in the shortcut editor" {
        $item = FindId $id $settings
        $item.Current.HasKeyboardFocus -and !$item.Current.IsOffscreen -and $item.Current.ItemStatus -ne 'Editing'
    })
}
function InvokeShortcutControl($id) {
    (WaitFor "shortcut control $id" { FindId $id $settings }).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
}
function EditSidebarMode {
    $search.SetValue('switch sidebar')
    [void](WaitFor 'filtered sidebar action' { (FindId Shortcut_switch_sidebar_mode $settings) -and !(FindId Shortcut_create_tab $settings) })
    InvokeShortcutControl Shortcut_switch_sidebar_mode
    WaitShortcutFocus RecorderField
}
function RecordSidebarMode {
    EditSidebarMode
    Press $replacement -downs 3 -window $settings
    [void](WaitFor 'free chord preview' {
        (FindId RecorderField $settings).Current.Name -ceq 'Ctrl+Shift+E' -and (FindId SetShortcut $settings).Current.IsEnabled
    })
    Press 0x0D -window $settings
    WaitShortcutFocus Shortcut_switch_sidebar_mode
    [void](WaitFor 'custom binding applied' {
        (FindId Shortcut_switch_sidebar_mode $settings).Current.Name -ceq 'Switch sidebar mode, Custom, Ctrl+Shift+E'
    })
}
function ReturnToTerminal {
    ActivateFixtureWindow
    FocusFixturePane t74
    if (!(FindSettings)) { throw 'Settings closed while returning to the main window' }
}

$Startup = 'Default'
$path = Join-Path ([IO.Path]::GetTempPath()) "porchlight-shortcuts-$([guid]::NewGuid()).toml"
try {
    $binding = 'live editor'
    $replacement = $ctrlShift + [ConsoleKey]::E
    Invoke-SmokeFixture -Instant -SettingsPath $path -Test {
        $settings = OpenSettings
        SelectSettingsPage $settings Shortcuts
        Press 0xA2,0x46 -window $settings # Ctrl+F from the category
        WaitShortcutFocus ShortcutSearch
        $search = (FindId ShortcutSearch $settings).GetCurrentPattern([ValuePattern]::Pattern)
        $search.SetValue('New tab')
        [void](WaitFor 'owner filtered out' { !(FindId Shortcut_next_tab $settings) })
        Press 0x0D -window $settings
        WaitShortcutFocus RecorderField
        Press $nextTabChord -window $settings
        [void](WaitFor 'occupied chord cannot be committed' {
            (FindId Feedback $settings).Current.Name -ceq 'Already used by' -and
                (FindId OwnerLink $settings).Current.Name -ceq 'Next tab' -and !(FindId SetShortcut $settings).Current.IsEnabled
        })
        Press 0x0D -window $settings
        InvokeShortcutControl OwnerLink
        WaitShortcutFocus Shortcut_next_tab
        if ($search.Current.Value -or !(TabsMatch $localWork.Values $localWork.t74)) { throw 'Conflict link lost its target or ran Next tab' }
        EditSidebarMode
        foreach ($modifier in @(,0xA2) + (,$ctrlShift)) {
            foreach ($key in 0x43,0x56) {
                Press (@($modifier) + $key) -window $settings
                $warning = if ($key -eq 0x43) { '*copy*interrupt*' } else { '*paste*' }
                [void](WaitFor 'nonblocking terminal warning' {
                    (FindId Feedback $settings).Current.Name -like $warning -and (FindId SetShortcut $settings).Current.IsEnabled
                })
            }
        }
        Press $switchModeChord -window $settings
        [void](WaitFor 'current binding cannot be set' {
            (FindId Feedback $settings).Current.Name -like '*current shortcut*' -and !(FindId SetShortcut $settings).Current.IsEnabled
        })
        Press 0x1B -window $settings
        WaitShortcutFocus Shortcut_switch_sidebar_mode
        if (Test-Path -LiteralPath $path) { throw 'Capture wrote settings before a commit' }
        CheckMode SpacesMode
        RecordSidebarMode
        ReturnToTerminal
        Press $replacement -downs 4
        CheckTyping
        CheckMode AgentsMode
        ExpectInput $switchModeChord 19
        CheckMode AgentsMode

        $settings = OpenSettings
        EditSidebarMode
        InvokeShortcutControl Unassign
        WaitShortcutFocus Shortcut_switch_sidebar_mode
        ReturnToTerminal
        ExpectInput $replacement 5
        CheckMode AgentsMode
        $settings = OpenSettings
        EditSidebarMode
        InvokeShortcutControl RestoreDefault
        WaitShortcutFocus Shortcut_switch_sidebar_mode
        ReturnToTerminal
        Press $switchModeChord
        CheckTyping
        CheckMode SpacesMode

        $settings = OpenSettings
        RecordSidebarMode
        $search.SetValue('Close current tab')
        [void](WaitFor 'close action visible' { FindId Shortcut_close_current_tab $settings })
        InvokeShortcutControl Shortcut_close_current_tab
        WaitShortcutFocus RecorderField
        InvokeShortcutControl Unassign
        WaitShortcutFocus Shortcut_close_current_tab
    }
    Invoke-SmokeFixture -Instant -SettingsPath $path -Test {
        Press $replacement -downs 2
        CheckMode AgentsMode
        CheckTyping
        ExpectInput $switchModeChord 19
        ExpectInput ($ctrlShift + [ConsoleKey]::W) 23
        $settings = OpenSettings
        SelectSettingsPage $settings Shortcuts
        [void](WaitFor 'same two changes after restart' {
            (FindId Modified $settings).Current.Name -ceq 'Modified, 2' -and
                (FindId Shortcut_switch_sidebar_mode $settings).Current.Name -ceq 'Switch sidebar mode, Custom, Ctrl+Shift+E' -and
                (FindId Shortcut_close_current_tab $settings).Current.Name -ceq 'Close current tab, Unassigned'
        })
    }

    $bindings = [ordered]@{
        'Ctrl+Shift+T' = $newTabChord
        'Ctrl+Tab' = 0xA2,0x09
        'Ctrl+A' = 0xA2,0x41
        'Alt+1' = 0xA4,0x31
        'Ctrl+Q' = 0xA2,0x51
        'Ctrl+Alt+Q' = 0xA2,0xA4,0x51
        'none' = $null
    }
    foreach ($binding in $bindings.Keys) {
        [IO.File]::WriteAllText($path, "[shortcuts]`nswitch_sidebar_mode = '$binding'`n")
        Invoke-SmokeFixture -SettingsPath $path -Test {
            # The old default now reaches the terminal as Ctrl+S (DC3).
            ExpectInput $switchModeChord 19
            CheckMode SpacesMode
            if ($binding -in 'Ctrl+Q','Ctrl+Alt+Q') {
                ExpectInput 0xA2,0xA5,0x51 27,113 # AltGr+Q -> ESC q on the US keyboard layout
                CheckMode SpacesMode
            }
            if ($bindings[$binding]) {
                Press $bindings[$binding] -downs 2
                CheckMode AgentsMode
                CheckTyping
                if (!(TabsMatch $localWork.Values $localWork.t74)) { throw "$binding switched tabs" }
            }
        }
    }
} finally {
    Remove-Item -LiteralPath $path -ErrorAction SilentlyContinue
}
