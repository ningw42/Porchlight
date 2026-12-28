using namespace System.IO.Pipes
using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/BackstagePicker.ps1"
. "$PSScriptRoot/../fixture/NotificationLog.ps1"
. "$PSScriptRoot/../fixture/SettingsWindow.ps1"

# A shipping executable launched without an explicit gateway could discover a live core.
if (Test-Path -LiteralPath (Join-Path (Split-Path $exePath) 'Porchlight.Multiplexer.HerdrCore.dll')) {
    throw 'BackendIndependence requires the MultiplexerFixture build.'
}

function Receive-Step($expected) {
    $reply = $reader.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(10)).GetAwaiter().GetResult()
    if ($reply -cne $expected) { throw "Expected '$expected', received '$reply'" }
}
function Step($name) {
    Write-Verbose "Multiplexer step: $name"
    $writer.WriteLine($name)
    Receive-Step 'ok'
}
function InvokeButton($id) { (Pattern $id ([InvokePattern]::Pattern)).Invoke() }
function SelectItem($id) { (Pattern $id ([SelectionItemPattern]::Pattern)).Select() }
function Selected($id) { (Pattern $id ([SelectionItemPattern]::Pattern)).Current.IsSelected }
function CheckPane($tab, $session) {
    [void](WaitFor "ready pane on tab $tab" { (Selected "TerminalTab-$tab") -and (FindId PaneHost).Current.Name })
    [void](WaitForTerminalText PaneHost $root "VT $session")
}
function CheckOrder($container, $prefix, $expected) {
    $ids = (FindId $container).FindAll('Descendants', [Condition]::TrueCondition) |
        ForEach-Object { $_.Current.AutomationId } | Where-Object { $_.StartsWith($prefix) }
    if (($ids -join ',') -cne $expected) { throw "Wrong order in $container : $ids" }
}

function CollapseMachine($id) {
    $group = Pattern "MachineGroup-$id" ([ExpandCollapsePattern]::Pattern)
    $group.Collapse()
    [void](WaitFor "collapsed machine $id" { $group.Current.ExpandCollapseState -eq 'Collapsed' })
    $group
}
function CheckCatalogOrder {
    CheckOrder MachineBrowser 'MachineGroup-' 'MachineGroup-z:9,MachineGroup-a:1,MachineGroup-k:0'
    CheckOrder Spaces-z:9 'Space-' 'Space-z:work,Space-a:lab'
    CheckOrder TerminalTabs 'TerminalTab-' 'TerminalTab-z@nine,TerminalTab-a@two'
}

function ShowMirroredStatus($message) {
    $toggle.Toggle()
    [void](WaitFor 'pane status with sidebar hidden' { (FindId PaneStatus).Current.Name -ceq $message })
}

function CheckAttachmentFailure($message) {
    [void](WaitFor "terminal area cleared without handoff: $message" {
        (FindId Status).Current.Name -ceq $message -and !(StatusHidden) -and
            (FindId MachineBrowser).Current.IsEnabled -and (Selected Space-z:work) -and
            (TabsMatch @('Zulu','Atlas') '') -and !(FindId PaneHost).Current.Name
    })
    CheckCatalogOrder
    ShowMirroredStatus $message
    $toggle.Toggle()
    [void](WaitFor 'status returns to sidebar' { (FindId Status).Current.Name -ceq $message -and !(FindId PaneStatus) })
}

function DismissMirroredStatus($message) {
    ShowMirroredStatus $message
    InvokeButton DismissPaneStatus
    [void](WaitFor 'dismissal leaves the sidebar collapsed' { !(FindId PaneStatus) -and $toggle.Current.ToggleState -eq 'Off' })
    $toggle.Toggle()
    [void](WaitFor 'sidebar returns without the dismissed status' { (SettingsButton) -and (StatusHidden) })
}

function CloseGlyph($tab) {
    $item = FindId "TerminalTab-$tab"
    if ($item) { $item.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Button)) }
}
function Available($button) { $button -and $button.Current.IsEnabled -and !$button.Current.IsOffscreen }
function CreationMatches($button, $expected) {
    if ($expected) { return (Available $button) }
    !$button -or $button.Current.IsOffscreen
}
function CheckControls($space, $tab, $close) {
    [void](WaitFor "create space=$space, add tab=$tab, close=$close" {
        (CreationMatches (SpaceButton 'z:9' Zephyr) $space) -and (CreationMatches (SpaceButton 'a:1' Alpine) $space) -and
            (CreationMatches (SpaceButton 'k:0' Mesa) $false) -and (CreationMatches (FindId AddButton (FindId TerminalTabs)) $tab) -and
            (Available (CloseGlyph 'z@nine')) -eq $close -and (Available (CloseGlyph 'a@two')) -eq $close
    })
}
function RetryMesa {
    $button = WaitFor 'enabled Mesa retry' {
        $action = FindId RefreshMachine-k:0
        if ((Available $action) -and $action.Current.Name -ceq 'Reconnect Mesa') { $action }
    }
    $button.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    [void](WaitFor 'disabled retry with the same adapter status' {
        !$button.Current.IsEnabled -and (FindId MachineGroup-k:0).Current.Name -ceq 'Mesa, Behind schedule'
    })
}
function AddTab {
    InvokeButton AddButton
    [void](WaitFor 'pending creation' { !(Available (FindId AddButton (FindId TerminalTabs))) })
}
function CloseTab($tab) {
    (WaitFor "close glyph for $tab" { CloseGlyph $tab }).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    [void](WaitFor "pending close of $tab" { !(Available (CloseGlyph $tab)) })
}

function OpenBackstagePicker {
    [void](WaitFor 'both Backstage sessions counted on their origin' {
        (FindId MachineBackstage-z:9).Current.Name -ceq 'Machine Backstage, 2' -and !(FindId MachineBackstage-a:1)
    })
    OpenFlatPicker MachineBackstage-z:9 Zinc Argon
    if ((FindId ProgramIcon (FindId Results)).Current.Name -cne 'Zinc editor') { throw 'Missing Backstage program icon' }
}
function OpenFlatPicker($button, $first, $second, $badge = 'RemoteExecutionIcon') {
    InvokeButton $button
    [void](WaitFor "flat $button in adapter order with $badge" {
        $list = FindId Results
        if (!$list -or !(FindId BackstageSearch).Current.HasKeyboardFocus) { return }
        $rows = @(Results $list)
        $rows.Count -eq 2 -and $rows[0].Current.Name -clike "$first,*On Alpine" -and $rows[1].Current.Name -ceq "$second, On Alpine" -and
            !$list.FindFirst('Children', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Group)) -and
            !$list.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::NameProperty, 'Orphans')) -and
            (HasExecutionBadge $rows[0] $badge Alpine)
    })
}
function OpenBackstage {
    OpenBackstagePicker
    SendFixtureKey $root Enter
    [void](WaitForTerminalText BackstageCard $root 'VT zinc:6')
    [void](WaitFor 'execution machine badge on the card' {
        (FindId CardSwitcher).Current.Name -ceq 'Alpine · Zinc' -and (FindId ExecutionMachine).Current.Name -ceq 'Alpine' -and
            (FindId ProgramIcon (FindId CardSwitcher)).Current.Name -ceq 'Zinc editor'
    })
}

function MinimizeFixture {
    $window = $root.GetCurrentPattern([WindowPattern]::Pattern)
    $window.SetWindowVisualState('Minimized')
    [void](WaitFor 'minimized window' {
        $window.Current.WindowVisualState -eq 'Minimized' -and [PorchlightChrome]::GetForegroundWindow() -ne $hwnd
    })
    $window
}

function FindNotification($action, $session) {
    Read-NotificationLog $log | Where-Object { $_.action -ceq $action -and $_.sessionId -ceq $session }
}

$chime = @{ action = 'chime'; sound = 'Reminder' }
function ExpectedPrompt($session) {
    @{ action = 'show'; sessionId = $session; kind = 'NeedsInput'; sound = 'Reminder'; requestedInput = $null
        app = 'Pi'; machineName = 'Zephyr'; spaceName = 'Work' }
}
function CheckNotificationLog($path, [hashtable[]]$expected) {
    $entries = @(Read-NotificationLog $path)
    if ($entries.Count -ne $expected.Count) { throw "Expected $($expected.Count) notification records, got $($entries.Count)" }
    # Allow only these flat fields and scalar values, never locators or nested backend IDs.
    for ($i = 0; $i -lt $entries.Count; $i++) {
        $names = @($entries[$i].PSObject.Properties.Name)
        if ($names.Count -ne $expected[$i].Count) { throw "Unexpected fields in notification record $i" }
        foreach ($key in $expected[$i].Keys) {
            if ($key -cnotin $names -or ![object]::Equals($entries[$i].$key, $expected[$i][$key])) {
                throw "Invalid $key in notification record $i"
            }
        }
    }
}

function Invoke-MultiplexerFixture([scriptblock]$test, [string[]]$ExtraArguments = @(), [switch]$ExpectLaunchError,
    [hashtable[]]$ExpectedNotifications = @(), [string[]]$SettingsLines = @('[appearance]', 'mode = "Dark"')) {
    $name = 'porchlight-mux-' + [guid]::NewGuid().ToString('N')
    $pipe = [NamedPipeServerStream]::new($name, 'InOut', 1, 'Byte', 'Asynchronous,CurrentUserOnly')
    $log = Join-Path $env:TEMP "$name.jsonl"
    $config = Join-Path $env:TEMP "$name.toml"
    $viewer = $root = $peer = $null
    try {
        $start = [Diagnostics.ProcessStartInfo]::new($exePath)
        $start.UseShellExecute = $false
        $start.Environment['PORCHLIGHT_MUX_FIXTURE'] = $name
        Set-Content -LiteralPath $config -Value $SettingsLines
        $launchArgs = "--settings=$config","--notification-log=$log",'--no-sidebar-animation'
        foreach ($arg in $launchArgs + $ExtraArguments) { $start.ArgumentList.Add($arg) }
        $connected = $pipe.WaitForConnectionAsync()
        $viewer = [Diagnostics.Process]::Start($start)
        . InitializeFixtureWindow
        ActivateFixtureWindow
        if (!$ExpectLaunchError) {
            [void]$connected.WaitAsync([TimeSpan]::FromSeconds(10)).GetAwaiter().GetResult()
            $reader = [IO.StreamReader]::new($pipe)
            $writer = [IO.StreamWriter]::new($pipe); $writer.AutoFlush = $true; $writer.NewLine = "`n"
            [void](WaitFor 'adapter startup status' { (FindId Status).Current.Name -ceq 'Opening test catalog…' })
        }
        & $test
        InvokeButton Close
        if (!$ExpectLaunchError) { Receive-Step 'disposed ok' }
        if (!$viewer.WaitForExit(5000) -or $viewer.ExitCode) { throw 'MultiplexerFixture did not close normally' }
        if ($ExpectLaunchError) {
            if ($connected.IsCompleted) { throw 'Invalid launch connected to the fixture pipe' }
            if (Test-Path -LiteralPath $log) { throw 'Invalid launch created a notification log' }
        } else {
            # Include withdrawals and any late writes flushed during shutdown.
            CheckNotificationLog $log $ExpectedNotifications
        }
    } finally {
        $pipe.Dispose()
        if ($viewer) {
            if (!$viewer.HasExited) { $viewer.Kill(); $viewer.WaitForExit() }
            $viewer.Dispose()
        }
        if (Test-Path -LiteralPath $log) { Remove-Item -LiteralPath $log }
        if (Test-Path -LiteralPath $config) { Remove-Item -LiteralPath $config }
    }
}

Invoke-MultiplexerFixture -ExpectLaunchError -ExtraArguments '--pipe=\\.\pipe\porchlight-fixture' -Test {
    [void](WaitFor 'rejected --pipe before settings startup' {
        $settings = FindId SettingsButton
        $settings -and !$settings.Current.IsEnabled -and (FindId Status).Current.Name -ceq
            'Launch settings: Unknown launch option. See build-and-run.md. Correct the options and reopen Porchlight.'
    })
}

Invoke-MultiplexerFixture -ExtraArguments '--browse' -SettingsLines '[appearance]', 'mode = "Light"' -Test {
    Step local-icons
    [void](WaitFor 'local Alpine and remote Zephyr' { (FindId MachineGroup-a:1) -and (FindId MachineBackstage-z:9) })
    OpenFlatPicker MachineBackstage-z:9 Zinc Argon LocalExecutionIcon
    Step detect-laptop
    SendFixtureKey $root Escape
    [void](WaitFor 'dismissed local execution picker' { !(FindId BackstageSearch) })
}

# Exercise the native picker without sending desktop input. The fixture supplies
# the hit and screen pixel; UIA observes focus, selection, geometry and paint.
Invoke-MultiplexerFixture -ExtraArguments '--browse' -Test {
    Step pointer-family
    ResizeFixtureInDips 920 620
    [void](WaitFor 'family catalog' { (FindId SpaceBackstage).Current.Name -ceq 'Space Backstage, 34' })
    InvokeButton SpaceBackstage
    [void](WaitFor 'picker ready for pointer navigation' { (FindId BackstageSearch).Current.HasKeyboardFocus })
    $list = FindId Results
    $search = Pattern BackstageSearch ([ValuePattern]::Pattern)
    $scroll = $list.GetCurrentPattern([ScrollPattern]::Pattern)
    $first = @(Results $list)[0]
    CheckPickerPaint $first 0
    $rowHeight = $first.Current.BoundingRectangle.Height
    $scroll.SetScrollPercent(-1, 23.5)
    $visible = @(WaitFor 'clipped last row' {
        $rows = @(Results $list | Where-Object { !$_.Current.IsOffscreen })
        if ($rows.Count -ge 4 -and $rows[-1].Current.BoundingRectangle.Height -lt $rowHeight - 1 -and
            [Math]::Abs($scroll.Current.VerticalScrollPercent - 23.5) -lt 0.1) { $rows }
    })
    $focused = $visible[1]
    $clipped = $visible[-1]
    $focused.SetFocus()
    [void](WaitFor 'keyboard focus in results at the same scroll offset' {
        $focused.Current.HasKeyboardFocus -and [Math]::Abs($scroll.Current.VerticalScrollPercent - 23.5) -lt 0.1
    })
    $bounds = $clipped.Current.BoundingRectangle
    Step hover-last-result
    [void](WaitForWithDetail 'retarget clipped result without moving keyboard focus or scrolling' {
        param($capture)
        $capture.Last = "focus $($focused.Current.HasKeyboardFocus), scroll $($scroll.Current.VerticalScrollPercent), $bounds now $($clipped.Current.BoundingRectangle)"
        $clipped.GetCurrentPattern([SelectionItemPattern]::Pattern).Current.IsSelected -and
            $focused.Current.HasKeyboardFocus -and $clipped.Current.BoundingRectangle.Equals($bounds)
    })
    SendFixtureKey $root UpArrow
    [void](WaitFor 'arrow resumes keyboard focus from the pointer target' {
        $visible[-2].Current.HasKeyboardFocus -and $visible[-2].GetCurrentPattern([SelectionItemPattern]::Pattern).Current.IsSelected
    })
    (FindId BackstageSearch).SetFocus()
    $targetName = $visible[-2].Current.Name
    $scroll.SetScrollPercent(-1, 0)
    [void](WaitFor 'family root back under parked pointer' { $scroll.Current.VerticalScrollPercent -eq 0 })
    Step hover-last-result
    $selected = $list.GetCurrentPattern([SelectionPattern]::Pattern).Current.GetSelection()
    if ($selected.Count -ne 1 -or $selected[0].Current.Name -cne $targetName) { throw 'Scrolling under a parked pointer changed the target' }

    $search.SetValue('needle')
    [void](WaitFor 'matching parent and child' { @(Results $list).Count -eq 2 })
    $parent, $child = @(Results $list)
    CheckPickerPaint $parent 0
    Step hover-last-result
    CheckPickerPaint $parent 0 -Untargeted
    CheckPickerPaint $child 1 -Last
    SendFixtureKey $root UpArrow
    CheckPickerPaint $parent 0
    Step hover-last-result
    CheckPickerPaint $child 1 -Untargeted -Last
    if (!(FindId BackstageSearch).Current.HasKeyboardFocus) { throw 'Pointer took focus from search' }
    Step hover-search
    Step hover-last-result
    CheckPickerPaint $child 1 -Last
    Step hover-search
    CheckPickerPaint $child 1 -Last
    SendFixtureKey $root Enter
    [void](WaitForTerminalText BackstageCard $root 'VT seed:85')
    if (FindId BackstageSearch) { throw 'Enter left the picker open' }
    Step picked-child
}

Invoke-MultiplexerFixture -ExtraArguments '--browse' -Test {
    Step family
    # Use the same work-area-clamped size on opening and restoring, not the launch default.
    ResizeFixtureInDips 920 620
    [void](WaitFor 'complete family' { (FindId SpaceBackstage).Current.Name -ceq 'Space Backstage, 34' })
    InvokeButton SpaceBackstage
    [void](WaitFor 'search focus' { (FindId BackstageSearch).Current.HasKeyboardFocus })
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    $list = FindId Results
    $search = Pattern BackstageSearch ([ValuePattern]::Pattern)
    function CaptionMatches($item, $expected) {
        $texts = $item.FindAll('Descendants', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Text))
        @($texts | Where-Object { !$_.Current.IsOffscreen -and $_.Current.Name -clike $expected }).Count -eq 1
    }
    function Highlighted {
        $list.GetCurrentPattern([SelectionPattern]::Pattern).Current.GetSelection()[0]
    }
    [void](WaitForWithDetail 'sparse root, two compact indents, distinguishing suffixes and capped fourth row' {
        param($capture)
        $rows = @(Results $list)
        if ($rows.Count -lt 4) { return }
        $capture.Last = ($rows[0..3] | ForEach-Object { "$($_.Current.Name) at $($_.Current.BoundingRectangle)" }) -join '; '
        $first = (FindId ProgramIcon $rows[0]).Current
        if ($first.Name -cne 'Program' -or !(PickerHeightMatches $rows[0].Current.BoundingRectangle.Height 40)) { return }
        foreach ($i in 1..3) {
            $offset = (FindId ProgramIcon $rows[$i]).Current.BoundingRectangle.Left - $first.BoundingRectangle.Left
            if ([Math]::Abs($offset - @(0,16,32,32)[$i] * $scale) -gt 1 -or
                !(PickerHeightMatches $rows[$i].Current.BoundingRectangle.Height 40)) { return }
        }
        $rows[1].Current.Name -clike 'Compile, ref 1, */hidden-segment/*/build-1/artifacts, From Foundation, On Alpine' -and
            (CaptionMatches $rows[1] 'ref 1 · *…*1/artifacts') -and (CaptionMatches $rows[2] 'ref 2 · *…*2/artifacts') -and
            (CaptionMatches $rows[3] 'ref 3 · From Compile') -and !$list.GetCurrentPattern([ScrollPattern]::Pattern).Current.HorizontallyScrollable
    })
    [void](WaitForWithDetail 'complete grouped opening viewport' {
        param($capture)
        $bounds = $list.Current.BoundingRectangle
        $first = @(Results $list)[0].Current.BoundingRectangle
        $header = $first.Top - $bounds.Top
        $field = FindId BackstageSearch
        $searchBounds = $field.Current.BoundingRectangle
        $frame = PickerFrame $field
        $bottomInset = $searchBounds.Top - $frame.Top
        $available = (GetWindowFrameGeometry $hwnd).Client.Bottom - $searchBounds.Top - $bottomInset
        $capture.Last = "list $bounds, heading $header, first $first, available $available"
        $count = [Math]::Floor(([Math]::Min(440 * $scale, $available) - $searchBounds.Height - 4 * $scale - $header) / $first.Height)
        (PickerHeightMatches $header 20) -and [Math]::Abs($bounds.Height - $header - $count * $first.Height) -le 1
    })
    CheckPickerPaint (Highlighted) 0
    CheckSearchGlyph
    SendFixtureKey $root DownArrow
    [void](WaitFor 'highlighted child' { (Highlighted).Current.Name -like 'Compile, ref 1,*' })
    CheckPickerPaint (Highlighted) 1
    $family = @(Results $list)
    CheckPickerBranch $family[0] $family[1]
    CheckPickerBranch $family[1] $family[2] -Last
    $initial = $list.Current.BoundingRectangle
    $headerHeight = $family[0].Current.BoundingRectangle.Top - $initial.Top
    $pinned = (FindId BackstageSearch).Current.BoundingRectangle
    $scroll = $list.GetCurrentPattern([ScrollPattern]::Pattern)
    $rowHeight = $family[1].Current.BoundingRectangle.Height
    $scroll.SetScrollPercent(-1, 23.5)
    [void](WaitFor 'free scrolling clips a row without moving search or refitting the viewport' {
        $partial = @(Results $list | Where-Object {
            $height = $_.Current.BoundingRectangle.Height
            $height -gt 1 -and $height -lt $rowHeight - 2
        })
        $partial.Count -and [Math]::Abs($scroll.Current.VerticalScrollPercent - 23.5) -lt 0.1 -and
            $pinned.Equals((FindId BackstageSearch).Current.BoundingRectangle) -and $initial.Equals($list.Current.BoundingRectangle)
    })
    $search.SetValue('ref')
    [void](WaitFor 'filtered family' { (Highlighted).Current.Name -like 'Compile, ref 1,*' })
    foreach ($i in 1..8) { SendFixtureKey $root DownArrow }
    [void](WaitFor 'fully visible keyboard selection' {
        (Highlighted).Current.Name -like 'Task 11, ref 11,*' -and
            [Math]::Abs((Highlighted).Current.BoundingRectangle.Height - $rowHeight) -le 1
    })
    $shorter = [Math]::Min(412.0, (GetWindowFrameGeometry $hwnd).Window.Height / $scale - 2 * $rowHeight / $scale)
    ResizeFixtureInDips 920 $shorter
    [void](WaitForWithDetail 'shorter whole rows viewport with the same search and selection' {
        param($capture)
        $field = FindId BackstageSearch
        if (!$field) { $capture.Last = 'picker dismissed'; return }
        $list = FindId Results
        $bounds = $list.Current.BoundingRectangle
        $target = Highlighted
        $capture.Last = "search $($field.Current.BoundingRectangle), list $bounds, selection $($target.Current.Name) at $($target.Current.BoundingRectangle)"
        $field.Current.HasKeyboardFocus -and $field.GetCurrentPattern([ValuePattern]::Pattern).Current.Value -ceq 'ref' -and
            $bounds.Height -lt $initial.Height -and [Math]::Abs($bounds.Top - $field.Current.BoundingRectangle.Bottom - 4 * $scale) -le 1 -and
            $target.Current.Name -like 'Task 11, ref 11,*' -and [Math]::Abs($target.Current.BoundingRectangle.Height - $rowHeight) -le 1 -and
            [Math]::Abs([Math]::IEEERemainder($bounds.Height - $headerHeight, $rowHeight)) -le 1
    })
    # Below the deck, allow a row but only half a heading. A live heading then requires side placement.
    $window = GetWindowFrameGeometry $hwnd
    $frame = PickerFrame (FindId BackstageSearch)
    $short = ($frame.Top - $window.Window.Top + $frame.Height - (FindId Results).Current.BoundingRectangle.Height + $rowHeight + $headerHeight / 2 + $window.Insets.Bottom) / $scale
    Step flat-family
    [void](WaitFor 'family is flat' { [Math]::Abs([Math]::IEEERemainder((FindId Results).Current.BoundingRectangle.Height, $rowHeight)) -le 1 })
    ResizeFixtureInDips 920 $short
    [void](WaitFor 'one flat row below the deck' {
        $list = FindId Results
        $field = FindId BackstageSearch
        $field -and $field.Current.HasKeyboardFocus -and $field.Current.BoundingRectangle.Top -gt (FindId SpaceBackstage).Current.BoundingRectangle.Bottom -and
            [Math]::Abs($list.Current.BoundingRectangle.Height - $rowHeight) -le 1
    })
    Step grouped-family
    [void](WaitFor 'live heading moves the retained result beside the deck' {
        $field = FindId BackstageSearch
        $list = FindId Results
        $field -and $field.Current.HasKeyboardFocus -and $field.Current.BoundingRectangle.Right -lt (FindId SpaceBackstage).Current.BoundingRectangle.Left -and
            $list.Current.BoundingRectangle.Height -ge $rowHeight + $headerHeight - 1 -and (Highlighted).Current.Name -like 'Task 11, ref 11,*' -and
            $field.GetCurrentPattern([ValuePattern]::Pattern).Current.Value -ceq 'ref'
    })
    # Return to the original size before WinUI has necessarily raised Flyout.Closed.
    $window = (GetWindowFrameGeometry $hwnd).Window
    foreach ($height in ($window.Height - 12), $window.Height) {
        # SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE
        if (![PorchlightSmoke.ScreenPixels]::SetWindowPos($hwnd, [IntPtr]::Zero, 0, 0, $window.Width, $height, 0x0016)) {
            throw 'Could not resize the picker fixture'
        }
    }
    [void](WaitFor 'resize bounce keeps the picker and selected session' {
        $list = FindId Results
        $field = FindId BackstageSearch
        $list -and $field.Current.HasKeyboardFocus -and $field.GetCurrentPattern([ValuePattern]::Pattern).Current.Value -ceq 'ref' -and
            (Highlighted).Current.Name -like 'Task 11, ref 11,*'
    })
    ResizeFixtureInDips 920 95
    [void](WaitFor 'results remain scrollable when no complete first group fits' {
        $list = FindId Results
        $height = $list.Current.BoundingRectangle.Height
        $height -gt 0 -and $height -lt $headerHeight + $rowHeight -and
            $list.GetCurrentPattern([ScrollPattern]::Pattern).Current.VerticallyScrollable
    })
    SendFixtureKey $root DownArrow
    [void](WaitFor 'next result reachable in minimal space' {
        $list = FindId Results
        (Highlighted).Current.Name -like 'Task 12, ref 12,*' -and !(Highlighted).Current.BoundingRectangle.IsEmpty
    })
    ResizeFixtureInDips 920 56
    [void](WaitFor 'search and scrolling remain reachable even below the normal pinned height' {
        $list = FindId Results
        $field = (FindId BackstageSearch).Current.BoundingRectangle
        if (!$field -or !$list) { return }
        $bounds = $list.Current.BoundingRectangle
        !$field.IsEmpty -and !$bounds.IsEmpty -and $field.Bottom -le $bounds.Top -and
            $bounds.Bottom -le (GetWindowFrameGeometry $hwnd).Client.Bottom -and
            $list.GetCurrentPattern([ScrollPattern]::Pattern).Current.VerticallyScrollable
    })
    SendFixtureKey $root UpArrow
    [void](WaitFor 'previous session reachable below pinned height' {
        $list = FindId Results
        (Highlighted).Current.Name -like 'Task 11, ref 11,*' -and !(Highlighted).Current.BoundingRectangle.IsEmpty
    })
    ResizeFixtureInDips 920 620
    [void](WaitFor 'restored viewport retains keyboard selection' {
        $list = FindId Results
        [Math]::Abs($list.Current.BoundingRectangle.Height - $initial.Height) -le 1 -and (Highlighted).Current.Name -like 'Task 11, ref 11,*'
    })
    $list = FindId Results
    $search = Pattern BackstageSearch ([ValuePattern]::Pattern)
    $search.SetValue('sibling')
    [void](WaitForWithDetail 'caption-only row without a reserved title line' {
        param($capture)
        $row = Highlighted
        $capture.Last = "$($row.Current.Name) at $($row.Current.BoundingRectangle)"
        (CaptionMatches $row 'Sibling · From Foundation') -and (PickerHeightMatches $row.Current.BoundingRectangle.Height 40)
    })
    CheckPickerPaint (Highlighted) 0 -Last
    $field = FindId BackstageSearch
    $text = $field.GetCurrentPattern([TextPattern]::Pattern).DocumentRange.GetBoundingRectangles()[0]
    if ([Math]::Abs($text.Left - $field.Current.BoundingRectangle.Left - 36 * $scale) -gt 1) { throw 'Search text is not aligned with root titles' }
    $search.SetValue('·')
    [void](WaitFor 'the real middle dot in the shortened folder, not just the separator' {
        (Highlighted).Current.Name -like 'Task 6,*' -and (CaptionMatches (Highlighted) 'ref 6 · …·real/*')
    })
    $search.SetValue('needle')
    [void](WaitFor 'matching locator pair' { (Highlighted).Current.Name -like 'Task 4, needle,*' })
    SendFixtureKey $root DownArrow
    [void](WaitFor 'matching locator suffix survives truncation' { CaptionMatches (Highlighted) '…needle*' })
    $search.SetValue('W' * 80)
    [void](WaitFor 'no false ellipsis before a match at the start of a long locator' { CaptionMatches (Highlighted) 'WW*needle*' })
    $search.SetValue('hidden-segment')
    [void](WaitFor 'the matched part of a shortened folder is visible' { (Highlighted).Current.Name -like 'Compile, ref 1,*' -and (CaptionMatches (Highlighted) '*hidden-segment*') })
    $search.SetValue('Foundation')
    [void](WaitForWithDetail 'selection survived widening' {
        param($capture)
        $item = Highlighted
        if (!$item) { return }
        $capture.Last = $item.Current.Name
        $item.Current.Name -like 'Compile, ref 1,*' -and (CaptionMatches $item 'ref 1 · From Foundation')
    })
    foreach ($i in 2..5) { SendFixtureKey $root DownArrow }
    [void](WaitForWithDetail 'overlong locator gives way to the unabridged ancestor cue' {
        param($capture)
        $item = Highlighted
        $capture.Last = ($item.FindAll('Descendants', [Condition]::TrueCondition) | ForEach-Object { $_.Current.Name }) -join '; '
        $item.Current.Name -like 'Task 5,*' -and (CaptionMatches $item 'Under Foundation')
    })
    foreach ($i in 6..32) { SendFixtureKey $root DownArrow }
    [void](WaitFor 'visible deep match after scrolling' { (Highlighted).Current.Name -like 'Finish, ref 32, From Task 31, Under Foundation,*' -and (CaptionMatches (Highlighted) 'ref 32 · Under Foundation') })
    [void](WaitForWithDetail 'uninterrupted sibling branch after scrolling, without an extra deep elbow' {
        param($capture)
        $bounds = (Highlighted).Current.BoundingRectangle
        if ($bounds.IsEmpty) { return }
        $y = ($bounds.Top + $bounds.Bottom) / 2
        $stem = MeasureThemeRegion $hwnd (NewScreenRect ($bounds.Left + 17 * $scale) ($y - 5 * $scale) (6 * $scale) (10 * $scale))
        $clear = MeasureThemeRegion $hwnd (NewScreenRect ($bounds.Left + 33 * $scale) ($y - 5 * $scale) (8 * $scale) (10 * $scale))
        $capture.Last = "stem $stem, inner indent $clear"
        $stem.Owned -and $clear.Owned -and $stem.Max - $stem.Min -gt 20 -and $clear.Max - $clear.Min -lt 10
    })
    Step refresh-family
    [void](WaitFor 'same highlighted ID after refresh' { $search.Current.Value -ceq 'Foundation' -and (Highlighted).Current.Name -like 'Complete, ref 32,*' })
    $search.SetValue('complete')
    [void](WaitFor 'deep leaf alone at base inset' {
        $leaf = Highlighted
        $icon = FindId ProgramIcon $leaf
        $icon -and [Math]::Abs($icon.Current.BoundingRectangle.Left - $leaf.Current.BoundingRectangle.Left - 12 * $scale) -le 1 -and
            (CaptionMatches $leaf 'ref 32 · From Task 31')
    })
    $search.SetValue('')
    [void](WaitFor 'leaf scrolled back into view' { (Highlighted).Current.Name -like 'Complete, ref 32,*' -and (CaptionMatches (Highlighted) 'ref 32 · From Task 31') })
    SendFixtureKey $root DownArrow
    [void](WaitFor 'locator alone without blank lines or separators at the end of the family' {
        $sibling = Highlighted
        (CaptionMatches $sibling 'Sibling') -and (PickerHeightMatches $sibling.Current.BoundingRectangle.Height 40)
    })
    CheckPickerPaint (Highlighted) 1 -Last
    SendFixtureKey $root UpArrow
    [void](WaitFor 'back to the leaf' { (Highlighted).Current.Name -like 'Complete, ref 32,*' })
    $target = Highlighted
    if ([Math]::Abs($target.Current.BoundingRectangle.Width - $list.Current.BoundingRectangle.Width) -gt 1) {
        throw 'The invokable result does not span the list'
    }
    SendFixtureKey $root UpArrow
    [void](WaitFor 'invoke a visible leaf different from the highlighted result' {
        (Highlighted).Current.Name -like 'Task 31, ref 31,*' -and !$target.Current.IsOffscreen -and
            !$target.GetCurrentPattern([SelectionItemPattern]::Pattern).Current.IsSelected
    })
    Step still-browsing
    $target.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    [void](WaitForTerminalText BackstageCard $root 'VT seed:58')
    if (FindId BackstageSearch) { throw 'Row invocation left the picker open' }
    # Recycle the open leaf out of view, then back. Scrolling alone must not select a visible substitute.
    InvokeButton CardSwitcher
    [void](WaitFor 'switcher over the picked leaf' { (FindId BackstageSearch).Current.HasKeyboardFocus })
    $list = FindId Results
    $search = Pattern BackstageSearch ([ValuePattern]::Pattern)
    $search.SetValue('complete')
    [void](WaitFor 'open leaf alone' { (Highlighted).Current.Name -clike 'Complete, *Open in card' })
    CheckPickerPaint (Highlighted) 0 -Open -Last
    $search.SetValue('')
    [void](WaitFor 'open leaf restored at depth two' { (CaptionMatches (Highlighted) 'ref 32 · From Task 31') })
    CheckPickerPaint (Highlighted) 2 -Open
    $scroll = $list.GetCurrentPattern([ScrollPattern]::Pattern)
    $scroll.SetScrollPercent(-1, 0)
    [void](WaitFor 'family root back in view' { $scroll.Current.VerticalScrollPercent -eq 0 })
    CheckPickerPaint @(Results $list)[0] 0 -Untargeted
    $scroll.SetScrollPercent(-1, 100)
    [void](WaitFor 'same target after recycling' { $scroll.Current.VerticalScrollPercent -eq 100 -and (Highlighted).Current.Name -clike 'Complete, *Open in card' })
    CheckPickerPaint (Highlighted) 2 -Open
    SendFixtureKey $root Escape
    [void](WaitFor 'Escape dismisses only the switcher' { !(FindId BackstageSearch) -and (FindId BackstageCard) })
    Step picked-leaf
}

# Compare the same unselected tab against canonical glyphs on this display, not a fixed DPI bitmap.
Invoke-MultiplexerFixture -ExtraArguments '--browse' -Test {
    Step icon-references
    $tab = WaitFor 'Zulu reference tab' { FindId 'TerminalTab-z@nine' }
    function TabMask {
        $mask = CaptureRectGlyphMask $hwnd (TabIconRect $tab)
        if ($mask.Owned -and $mask.Ink -gt 0 -and $mask.Ink -lt $mask.MaskLength) { $mask.Hash }
    }
    # UIA can expose the tab while its first nonblank frames are still changing.
    # As with Settings glyphs, require three identical owned samples for a reference.
    function ReferenceMask($label, $differentFrom = $null) {
        $sample = @{ hash = $null; stable = 0 }
        WaitFor "stable $label glyph" {
            $hash = TabMask
            if (!$hash -or $hash -eq $differentFrom) { $sample.stable = 0; return }
            if ($hash -eq $sample.hash) { $sample.stable++ } else { $sample.stable = 1 }
            $sample.hash = $hash
            if ($sample.stable -ge 3) { $hash }
        }
    }
    WithTopMostOnScreen $hwnd {
        $program = ReferenceMask 'canonical program'
        Step agent-reference
        $agent = ReferenceMask 'distinct canonical agent' $program
        Step unknown-program
        [void](WaitFor 'unknown terminal uses program glyph' { (TabMask) -eq $program })
        Step unknown-agent
        [void](WaitFor 'roster membership alone changes fallback to agent' { (TabMask) -eq $agent })
    }
}

Invoke-MultiplexerFixture -ExtraArguments '--select=east:9' -Test {
    Step launch
    CheckPane 'p@pair' 'east:9'
    # West (the first pane) supplies the alias even though the active agent is East.
    CheckClaudeTab (FindId 'TerminalTab-p@pair') Pair Dark
}

Invoke-MultiplexerFixture -ExtraArguments '--machine=Alpine','--select=argon:8' -Test {
    Step live-card
    [void](WaitForTerminalText BackstageCard $root 'VT argon:8')
    InvokeButton MachineBackstage-z:9
    [void](WaitFor 'independent machine picker over the card' { (FindId BackstageSearch).Current.HasKeyboardFocus })
    $search = Pattern BackstageSearch ([ValuePattern]::Pattern)
    $search.SetValue('Argo')
    [void](WaitFor 'machine picker marks the open card' { @(Results)[0].Current.Name -ceq 'Argon, On Alpine, Open in card' })
    CheckPickerPaint @(Results)[0] 0 -Open -Last
    Step lose-card
    [void](WaitForWithDetail 'stream loss clears the marker without closing the filtered deck picker' {
        param($capture)
        $row = @(Results)[0]
        $capture.Last = "card: $([bool](FindId BackstageCard)), row: $($row.Current.Name)"
        !(FindId BackstageCard) -and (FindId BackstageSearch).Current.HasKeyboardFocus -and $search.Current.Value -ceq 'Argo' -and
            $row.Current.Name -ceq 'Argon, On Alpine'
    })
    CheckPickerPaint @(Results)[0] 0 -Last
    $search.SetValue('')
    [void](WaitFor 'clearing the query does not resurrect the card marker' {
        $rows = @(Results)
        $rows.Count -eq 2 -and $rows[1].Current.Name -ceq 'Argon, On Alpine' -and
            $rows[1].GetCurrentPattern([SelectionItemPattern]::Pattern).Current.IsSelected
    })
    SendFixtureKey $root Escape
}

Invoke-MultiplexerFixture -ExtraArguments '--select=missing' -Test {
    Step launch-unattached
    [void](WaitFor 'exact miss without a substitute terminal' {
        (FindId SettingsButton).Current.IsEnabled -and
            (FindId Status).Current.Name -ceq 'The requested terminal is not live on this machine.' -and
            !(FindId PaneHost).Current.Name -and !(FindId BackstageCard)
    })
    Step unattached
}

Invoke-MultiplexerFixture -ExtraArguments '--browse' -Test {
    Step launch-unattached
    [void](WaitFor 'interactive catalog after settings resolve' {
        (FindId SettingsButton).Current.IsEnabled -and (FindId MachineBrowser).Current.IsEnabled -and (Selected Space-z:work)
    })
    $group = CollapseMachine 'z:9'
    $group.Expand()
    [void](WaitFor 'expanded Zephyr spaces' { $group.Current.ExpandCollapseState -eq 'Expanded' -and (FindId Space-a:lab) })
    SelectItem AgentsMode
    $agent = WaitFor 'agent on the other space' { FindId AgentRow-east:9 }
    if ((FindId ProgramIcon $agent).Current.Name -cne 'pi') { throw 'Missing agent program icon' }
    SelectItem SpacesMode
    [void](WaitFor 'returned to Work' { Selected Space-z:work })
    CheckCatalogOrder
    OpenBackstagePicker
    SendFixtureKey $root Escape
    [void](WaitFor 'dismissed Backstage picker' { !(FindId BackstageSearch) })
    if (!(TabsMatch @('Zulu','Atlas') '') -or (FindId PaneHost).Current.Name -or (FindId BackstageCard)) {
        throw 'Browsing selected a tab or opened a terminal'
    }
    Step unattached
    SelectItem 'TerminalTab-a@two'
    CheckPane 'a@two' 'amber:4'
}

Invoke-MultiplexerFixture {
    Step reject
    CheckAttachmentFailure 'Pane access refused.'
    SelectItem 'TerminalTab-a@two'
    CheckPane 'a@two' 'amber:4'
    [void](WaitFor 'cleared refusal' { StatusHidden })
    Step recovered
}

# Invalid backdrop produces a sticky settings warning alongside the catalog warning.
Invoke-MultiplexerFixture -SettingsLines @('[appearance]', 'backdrop = "Mica Alt"') -Test {
    Step stream-loss
    CheckPane 'z@nine' 'olive:7'
    SelectItem 'TerminalTab-a@two'
    CheckPane 'a@two' 'amber:4'
    Step lose-stream
    CheckAttachmentFailure 'Pane stream interrupted.'
    [void](WaitFor 'settings warning before dismissal' { (FindId SettingsStatus).Current.Name -clike '*appearance.backdrop*' })
    DismissMirroredStatus 'Pane stream interrupted.'
    [void](WaitFor 'dismissal preserves both warnings before the next snapshot' {
        (FindId SettingsStatus).Current.Name -clike '*appearance.backdrop*' -and
            (FindId LayoutStatus).Current.Name -ceq 'Test catalog warning.'
    })
    Step remove-lost-tab
    [void](WaitFor 'no exit handoff or status replay after layout removal' {
        (TabsMatch @('Zulu') '') -and !(FindId PaneHost).Current.Name -and (StatusHidden)
    })
    SelectItem 'TerminalTab-z@nine'
    CheckPane 'z@nine' 'olive:7'
    Step warm-sibling
}

Invoke-MultiplexerFixture -ExtraArguments '--select=amber:4' -ExpectedNotifications @(
    (ExpectedPrompt 'olive:7')
    @{ action = 'withdraw'; sessionId = 'olive:7' }
) -Test {
    Step renewal
    CheckPane 'a@two' 'amber:4'
    $window = MinimizeFixture
    Step before-drop
    [void](WaitFor 'background Zulu notice and toast before the drop' {
        (FindId NoticeTitle).Current.Name -ceq 'private-Zulu' -and
            (FindNotification 'show' 'olive:7')
    })
    Step drop-machine
    [void](WaitFor 'Zephyr unavailable, pane cleared and Zulu attention retracted' {
        (FindId MachineGroup-z:9).Current.Name -ceq 'Zephyr, Reconnecting' -and !(FindId Space-z:work) -and
            !(FindId PaneHost).Current.Name -and !(FindId ActivateNotice) -and
            (FindNotification 'withdraw' 'olive:7')
    })
    Step reconnect
    [void](WaitFor 'reconnected attention roster while still minimized' {
        $window.Current.WindowVisualState -eq 'Minimized' -and
            (FindId AgentsMode).Current.Name -ceq 'Agents, 1 needs attention' -and (Selected 'TerminalTab-a@two')
    })
    if (FindId ActivateNotice) { throw 'Reconnect replayed the baseline in the background' }
    $window.SetWindowVisualState('Normal')
    ActivateFixtureWindow
    CheckPane 'a@two' 'amber:4'
    SelectItem AgentsMode
    [void](WaitFor 'unwatched Done baseline in Agents' {
        (FindId AgentRow-olive:7).Current.Name -ceq 'Done, private-Zulu, Pi, Zephyr · Work'
    })
    if (FindId ActivateNotice) { throw 'Restoring the window revealed a replayed baseline' }
    Step renewed
}

Invoke-MultiplexerFixture -ExpectedNotifications @($chime, (ExpectedPrompt 'amber:4'), @{ action = 'withdraw_all' }) -Test {
    Step catalog
    [void](WaitFor 'browsable catalog before settings' { (FindId MachineBrowser).Current.IsEnabled -and (FindId 'TerminalTab-a@two') })
    SelectItem 'TerminalTab-a@two'
    [void](WaitFor 'tab navigation while settings load' { Selected 'TerminalTab-a@two' })
    CheckControls $false $false $false
    if ((FindId SettingsButton).Current.IsEnabled) { throw 'Settings enabled before resolution' }
    SelectItem 'TerminalTab-z@nine'
    Step settings
    CheckPane 'z@nine' 'olive:7'
    CheckControls $true $true $false
    [void](WaitFor 'connected catalog and adapter copy' {
        (StatusHidden) -and (FindId LayoutStatus).Current.Name -ceq 'Test catalog warning.' -and
            (FindId MachineGroup-k:0).Current.Name -ceq 'Mesa, Behind schedule'
    })
    CheckCatalogOrder

    OpenFlatPicker SpaceBackstage Ruby Jade
    SendFixtureKey $root Escape
    [void](WaitFor 'dismissed space picker' { !(FindId BackstageSearch) })
    $original = (WaitForTerminalText PaneHost $root 'DSR ok').DocumentRange.GetEnclosingElement()
    $original.SetFocus()
    [void](WaitFor 'focused pane' { $original.Current.HasKeyboardFocus })
    ResizeFixtureInDips 1010 660
    SendFixtureKey $root Enter
    [void](WaitForTerminalText PaneHost $root 'Enter 1')
    SelectItem 'TerminalTab-a@two'
    CheckPane 'a@two' 'amber:4'
    SelectItem 'TerminalTab-z@nine'
    CheckPane 'z@nine' 'olive:7'
    [void](WaitForTerminalText PaneHost $root 'Enter 1')
    Step warm

    CheckControls $false $false $false
    $mesa = CollapseMachine 'k:0'
    RetryMesa
    Step accept-mesa
    [void](WaitFor 'accepted retry without a catalog change or navigation' {
        (Available (FindId RefreshMachine-k:0)) -and $mesa.Current.ExpandCollapseState -eq 'Collapsed' -and
            (Selected 'TerminalTab-z@nine') -and (Selected Space-z:work) -and (StatusHidden)
    })
    Step tab-only
    CheckControls $false $true $false
    AddTab
    Step refuse-tab
    [void](WaitFor 'safe create error' { (FindId Status).Current.Name -ceq 'No capacity.' })
    CheckPane 'z@nine' 'olive:7'
    Step space-close
    CheckControls $true $false $true
    (SpaceButton 'z:9' Zephyr).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    [void](WaitFor 'pending space' { !(SpaceButton 'z:9' Zephyr) })
    Step refuse-space
    [void](WaitFor 'safe space refusal' { (FindId Status).Current.Name -ceq 'Space quota reached.' })
    CheckPane 'z@nine' 'olive:7'
    CloseTab 'a@two'
    CheckPane 'z@nine' 'olive:7'
    Step refuse-close
    [void](WaitFor 'background refusal without a locator' {
        (FindId Status).Current.Name -ceq 'Could not confirm closing this tab. Still busy.'
    })
    CheckPane 'z@nine' 'olive:7'
    Step full
    CheckControls $true $true $true

    AddTab
    Step place-tab
    [void](WaitFor 'placement before confirmation' { FindId 'TerminalTab-b@new' })
    CheckPane 'z@nine' 'olive:7'
    Step confirm-tab
    CheckPane 'b@new' 'iris:2'
    CloseTab 'b@new'
    Step remove-tab
    [void](WaitFor 'removed tab awaiting close acceptance' {
        !(FindId 'TerminalTab-b@new') -and !(Selected 'TerminalTab-a@two') -and !(Selected 'TerminalTab-z@nine')
    })
    Step accept-close
    CheckPane 'a@two' 'amber:4'

    $group = CollapseMachine 'a:1'
    (SpaceButton 'a:1' Alpine).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    [void](WaitFor 'pending Alpine space' { !(SpaceButton 'a:1' Alpine) })
    Step create-space
    CheckPane 's@first' 'fern:3'
    [void](WaitFor 'confirmed Alpine space expanded and selected' {
        $group.Current.ExpandCollapseState -eq 'Expanded' -and (Selected Space-b:garden)
    })
    SelectItem Space-z:work
    CheckPane 'a@two' 'amber:4'
    $covered = (WaitForTerminalText PaneHost $root 'VT amber:4').DocumentRange.GetEnclosingElement()
    OpenBackstage
    if ($covered.Current.IsEnabled) { throw 'Backstage did not disable the covered pane' }
    SendFixtureKey $root Enter
    [void](WaitForTerminalText BackstageCard $root 'Enter 1')
    $settings = OpenSettings
    Step dark
    $switcher = FindId CardSwitcher
    CheckClaudeIcon $switcher Dark
    SelectColorMode $settings Light
    Step light
    CheckClaudeIcon $switcher Light
    SelectColorMode $settings System
    CloseSettings $settings
    ActivateFixtureWindow
    Step system
    Step toggle-system-theme
    Step toggle-system-theme
    $settings = OpenSettings
    SelectSettingsPage $settings Terminal
    SetTerminalFontSize $settings 22
    CloseSettings $settings
    ActivateFixtureWindow
    Step font
    Step exit-card
    [void](WaitFor 'Backstage exit banner' { (FindId ExitMessage).Current.Name -ceq 'Zinc finished.' })
    [void](WaitForTerminalText BackstageCard $root @('VT zinc:6', "Final: `u{FFFD}"))
    if ($covered.Current.IsEnabled) { throw 'Exit unblocked the covered pane' }
    InvokeButton DismissExit
    [void](WaitFor 'same pane ready after dismissal' { $covered.Current.IsEnabled -and $covered.Current.HasKeyboardFocus })
    SendFixtureKey $root Enter
    [void](WaitForTerminalText PaneHost $root 'Enter 1')

    SelectItem Space-a:lab
    CheckPane 'p@pair' 'west:5'
    SelectItem AgentsMode
    InvokeButton AgentRow-east:9
    CheckPane 'p@pair' 'east:9'
    SelectItem SpacesMode
    $east = (WaitForTerminalText PaneHost $root 'VT east:9').DocumentRange.GetEnclosingElement()
    $east.SetFocus()
    [void](WaitFor 'focused departing pane' { $east.Current.HasKeyboardFocus })
    Step remove-sibling
    CheckPane 'p@pair' 'west:5'
    $west = (WaitForTerminalText PaneHost $root 'VT west:5').DocumentRange.GetEnclosingElement()
    [void](WaitFor 'keyboard focus handed to surviving sibling' { $west.Current.HasKeyboardFocus })
    Step remove-last
    [void](WaitFor 'empty Lab after last pane exits' {
        (Selected Space-a:lab) -and (TabsMatch @() '') -and !(FindId PaneHost).Current.Name
    })
    SelectItem Space-z:work
    CheckPane 'a@two' 'amber:4'

    Step foreground
    [void](WaitFor 'foreground attention for Zulu' {
        $notice = FindId ActivateNotice
        $notice -and $notice.Current.Name -ceq 'Pi · Needs input, private-Zulu, Zephyr · Work' -and
            (FindId Eyebrow $notice).Current.Name -ceq 'Needs input' -and (FindId ProgramIcon $notice).Current.Name -ceq 'Pi'
    })
    InvokeButton ActivateNotice
    CheckPane 'z@nine' 'olive:7'
    [void](WaitFor 'watch retracts the notice' { !(FindId ActivateNotice) })
    Step watched

    $window = MinimizeFixture
    Step background
    [void](WaitFor 'title-free background alert for the opaque session' {
        FindNotification 'show' 'amber:4'
    })
    $window.SetWindowVisualState('Normal')
    ActivateFixtureWindow
    [void](WaitFor 'restored Atlas card' { (FindId NoticeTitle).Current.Name -ceq 'private-Atlas' })
    $stale = Pattern ActivateNotice ([InvokePattern]::Pattern)
    Step vanish
    [void](WaitFor 'vanished session and notice' { !(FindId ActivateNotice) -and !(FindId 'TerminalTab-a@two') })
    $stale.Invoke()
    [void](WaitFor 'stale click feedback' { (FindId Status).Current.Name -ceq 'That terminal is no longer available.' })
    CheckPane 'z@nine' 'olive:7'
}

Invoke-MultiplexerFixture -ExtraArguments '--machine=Mesa' -ExpectedNotifications $chime -Test {
    Step offline
    [void](WaitFor 'adapter guidance for offline launch target' {
        (FindId Status).Current.Name -ceq 'Wait for Mesa.' -and !(FindId TerminalTabs).Current.IsEnabled -and
            !(Available (SpaceButton 'k:0' Mesa)) -and !(FindId AddButton (FindId TerminalTabs))
    })
    $elsewhere = WaitFor 'creation available on Alpine' { SpaceButton 'a:1' Alpine }
    $elsewhere.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    [void](WaitFor 'pending creation elsewhere' { !(SpaceButton 'a:1' Alpine) })
    Step refuse-elsewhere
    [void](WaitFor 'unrelated creation feedback does not replace offline guidance' {
        (Available (SpaceButton 'a:1' Alpine)) -and (FindId Status).Current.Name -ceq 'Wait for Mesa.'
    })
    RetryMesa
    Step refuse-mesa
    [void](WaitFor 'sidebar refusal on the selected offline machine' {
        (FindId Status).Current.Name -ceq 'Mesa cannot retry yet.' -and (Available (FindId RefreshMachine-k:0))
    })
    SelectItem Space-z:work
    CheckPane 'z@nine' 'olive:7'
    AddTab
    CloseTab 'a@two'
    OpenBackstage
    RetryMesa
    [void](WaitForTerminalText BackstageCard $root 'VT zinc:6')
    if (!(Selected 'TerminalTab-z@nine') -or !(Selected Space-z:work)) { throw 'Retry under Backstage moved selection' }
    Step alert
    [void](WaitFor 'notice over Backstage' { (FindId NoticeTitle).Current.Name -ceq 'private-Atlas' })
    Step disconnect
    [void](WaitFor 'disconnect clears pending operations, catalog, views and notices' {
        (FindId Status).Current.Name -ceq 'Test multiplexer offline.' -and !(FindId LayoutStatus) -and
            !(FindId MachineGroup-z:9) -and !(FindId MachineBrowser).Current.IsEnabled -and
            !(FindId TerminalTabs).Current.IsEnabled -and !(FindId 'TerminalTab-z@nine') -and
            !(FindId PaneHost).Current.Name -and !(FindId BackstageCard) -and !(FindId ActivateNotice)
    })
    DismissMirroredStatus 'Test multiplexer offline.'
    CloseSettings (OpenSettings)
}
