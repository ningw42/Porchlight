#requires -Version 7.4
using namespace System.Windows.Automation
param([Parameter(Mandatory)][string]$Exe)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
. "$PSScriptRoot/fixture/ScreenPixels.ps1"
if (!('PorchlightSmoke.PlaygroundWindow' -as [type])) {
    Add-Type -Namespace PorchlightSmoke -Name PlaygroundWindow -MemberDefinition @'
[DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
[DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
[DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
[StructLayout(LayoutKind.Sequential)] struct GuiThreadInfo {
    public int size, flags;
    public IntPtr active, focus, capture, menuOwner, moveSize, caret;
    public int left, top, right, bottom;
}
[DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint id, ref GuiThreadInfo info);
public static IntPtr FocusedWindow() {
    var info = new GuiThreadInfo { size = Marshal.SizeOf<GuiThreadInfo>() };
    return GetGUIThreadInfo(0, ref info) ? info.focus : IntPtr.Zero;
}
[DllImport("user32.dll")] public static extern bool IsChild(IntPtr parent, IntPtr child);
[DllImport("user32.dll")] public static extern short GetAsyncKeyState(int key);
[DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
[DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);
'@
}

function Assert-PlaygroundWindow {
    [uint32]$owner = 0
    if ($app.HasExited -or ![PorchlightSmoke.PlaygroundWindow]::GetWindowThreadProcessId($hwnd, [ref]$owner) -or $owner -ne $app.Id) {
        throw 'Playground HWND ownership changed.'
    }
}

function Find-Control([string]$id) {
    $root.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, $id))
}

function Wait-For([string]$description, [scriptblock]$probe, [int]$seconds = 10) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    do {
        if ($app.HasExited) { throw "Playground exited early: $($app.ExitCode)" }
        if ($guardForeground) { Assert-ActiveWindow }
        $result = & $probe
        if ($result) { return $result }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    # A failing privacy check must not copy unexpected terminal or notice text into logs.
    throw "Timed out waiting for $description"
}

function Assert-ActiveWindow {
    Assert-PlaygroundWindow
    if ([PorchlightSmoke.PlaygroundWindow]::GetForegroundWindow() -ne $hwnd) { throw 'Playground lost foreground.' }
}

function Invoke-Button([string]$id) {
    $button = Find-Control $id
    if ($button.Current.ProcessId -ne $app.Id) { throw "Missing Playground button: $id" }
    Assert-ActiveWindow
    $button.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
}

function Resize-PlaygroundWindow([int]$widthDelta, [int]$heightDelta) {
    $window = SaveWindowRect $hwnd
    WithPerMonitorDpi {
        Assert-ActiveWindow
        if (![PorchlightSmoke.ScreenPixels]::SetWindowPos($hwnd, 0, 0, 0,
                ($window.Width + $widthDelta), ($window.Height + $heightDelta), 0x0006)) {
            throw 'Could not resize the Playground.'
        }
    }
}

function Panel-Bounds {
    $view = (Find-Control 'TerminalViewport').Current.BoundingRectangle
    $bar = (Find-Control 'TerminalScrollBar').Current.BoundingRectangle
    if (!$view -or $view.IsEmpty -or !$bar -or $bar.IsEmpty) { return }
    # SwapChainPanel has no automation peer. Its column ends at the reserved scrollbar.
    NewScreenRect $view.Left $view.Top ($bar.Left - $view.Left) $view.Height
}

function Get-CellSize {
    if ((Find-Control 'CellSize').Current.Name -match '^([1-9]\d*) × ([1-9]\d*) px$') {
        [int]$Matches[1]; [int]$Matches[2]
    }
}

function Assert-Specimen([int]$run, [string]$previousGrid = '') {
    $layout = Wait-For "run $run with measured cells and a matching grid" {
        if ((Find-Control 'SpecimenRun').Current.Name -cne "Run $run") { return }
        $bounds = Panel-Bounds
        if (!$bounds -or $bounds.IsEmpty) { return }
        $cw, $ch = Get-CellSize
        if (!$cw) { return }
        $cols = [Math]::Floor([Math]::Round($bounds.Width) / $cw)
        $rows = [Math]::Floor([Math]::Round($bounds.Height) / $ch)
        $grid = (Find-Control 'GridSize').Current.Name
        if ($grid -eq "$cols × $rows" -and $grid -ne $previousGrid -and $cols -ge 11 -and $rows -ge 3) {
            [pscustomobject]@{ Bounds = $bounds; CellWidth = $cw; CellHeight = $ch; Grid = $grid }
        }
    }
    $expected = @{
        CursorPosition = '10, 2'
        ScreenModes = 'Primary · BracketedPaste, AutoRepeat · Kitty 0 · Hold off'
        RowPreview = 'Hello, 界!'
        ProtocolReplies = 'ESC[3;11R'
        UserInput = '0 bytes'
    }
    foreach ($id in $expected.Keys) {
        $value = (Find-Control $id).Current.Name
        if ($value -cne $expected[$id]) { throw "$id did not match the initial specimen." }
    }
    Write-Host "Run $run`: grid $($layout.Grid), cell $($layout.CellWidth) × $($layout.CellHeight) px, cursor $($expected.CursorPosition), $($expected.RowPreview), $($expected.ProtocolReplies)"
    return $layout
}

function Read-PanelPixels($bounds, [scriptblock]$sample) {
    WithPerMonitorDpi {
        # PW_RENDERFULLCONTENT captures the composed HWND, not a screen DC.
        $window = SaveWindowRect $hwnd
        $left = [int]($bounds.Left - $window.Left)
        $top = [int]($bounds.Top - $window.Top)
        $bitmap = [Drawing.Bitmap]::new($window.Width, $window.Height)
        try {
            $graphics = [Drawing.Graphics]::FromImage($bitmap)
            $dc = $graphics.GetHdc()
            try {
                Assert-ActiveWindow
                if (![PorchlightSmoke.PlaygroundWindow]::PrintWindow($hwnd, $dc, 2)) { throw 'PrintWindow failed.' }
            } finally { $graphics.ReleaseHdc($dc); $graphics.Dispose() }
            Assert-ActiveWindow
            & $sample
        } finally { $bitmap.Dispose() }
    }
}

function Assert-Pixels($layout) {
    $cw = $layout.CellWidth; $ch = $layout.CellHeight
    $null = Wait-For 'the RGB swatch, cyan text and white cursor in the terminal' {
        Read-PanelPixels $layout.Bounds {
            $swatch = $bitmap.GetPixel($left + $cw, $top + [int]($ch / 2)).ToArgb() -band 0xffffff
            $cursor = $bitmap.GetPixel($left + 10 * $cw, $top + 2 * $ch).ToArgb() -band 0xffffff
            $cyan = 0
            for ($y = 2 * $ch; $y -lt 3 * $ch; $y++) {
                for ($x = 0; $x -lt 5 * $cw; $x++) {
                    $p = $bitmap.GetPixel($left + $x, $top + $y)
                    if ($p.G -gt 130 -and $p.B -gt 120 -and $p.G -gt $p.R + 20 -and $p.B -gt $p.R + 15) { $cyan++ }
                }
            }
            Write-Verbose ('Swatch #{0:X6}, cursor #{1:X6}, cyan pixels {2}' -f $swatch,$cursor,$cyan)
            $swatch -eq 0x123456 -and $cursor -eq 0xffffff -and $cyan -gt 3
        }
    }
    Write-Host 'Live pixels passed: #123456 swatch, cyan text and cursor.'
}

function Assert-Unicode {
    Invoke-Button 'UnicodeSample'
    $null = Wait-For 'aligned Unicode columns, text and emoji hearts, and a wide block cursor' {
        if ((Find-Control 'CursorPosition').Current.Name -ne '2, 3' -or !(Get-PresentedRevision)) { return }
        $cw, $ch = Get-CellSize
        $panel = Panel-Bounds
        if (!$cw -or !$panel -or $panel.Width -lt 15 * $cw -or $panel.Height -lt 5 * $ch) { return }
        Read-PanelPixels $panel {
            function Cell([int]$col, [int]$row) {
                $pixels = [int[]]::new($cw * $ch)
                for ($y = 0; $y -lt $ch; $y++) {
                    for ($x = 0; $x -lt $cw; $x++) {
                        $pixels[$y * $cw + $x] = $bitmap.GetPixel($left + $col * $cw + $x, $top + $row * $ch + $y).ToArgb() -band 0xffffff
                    }
                }
                return ,$pixels
            }

            # Each | follows the sample naturally, without a cursor move to the expected column.
            $background = 0x0c0c0c
            $bar = Cell 6 0
            if (!($bar -ne $background).Count) { return $false }
            foreach ($row in 1..4) {
                if (![Linq.Enumerable]::SequenceEqual($bar, (Cell 6 $row))) { return $false }
                foreach ($col in 0, 5, 7) {
                    if (((Cell $col $row) -ne $background).Count) { return $false }
                }
            }
            foreach ($col in 1, 2, 3) {
                if (!((Cell $col 1) -ne $background).Count) { return $false }
            }
            if (((Cell 4 1) -ne $background).Count) { return $false }
            # Both hearts request green on black. ClearType fringes cannot add red or blue.
            $vs15 = Cell 1 2
            if ($vs15 -notcontains 0x000000 -or ($vs15 -gt 0x004000).Count -eq 0 -or
                $vs15.Where({ $_ -band 0xff00ff }).Count -or
                ((Cell 2 2) -ne $background).Count) { return $false }
            foreach ($col in 3, 4) {
                $vs16 = Cell $col 2
                if ($vs16 -notcontains 0x000000 -or
                    !$vs16.Where({ $ink = [Drawing.Color]::FromArgb($_); $ink.R -gt $ink.G + 64 }).Count) { return $false }
            }
            # Both cursor halves must match explicit white fill and contrast glyph ink below.
            foreach ($col in 1, 2) {
                $cursor = Cell $col 3
                if ($cursor -notcontains 0xffffff -or !($cursor -ne 0xffffff).Count -or
                    ![Linq.Enumerable]::SequenceEqual($cursor, (Cell $col 4))) { return $false }
            }
            if (((Cell 3 3) -ne $background).Count) { return $false }
            # The underline must continue through the stacked accent and both wide glyphs.
            $underline = [Array]::IndexOf((Cell 10 4), 0xff8000)
            if ($underline -lt 0) { return $false }
            foreach ($col in 9, 11, 12, 13, 14) {
                if ((Cell $col 4)[$underline] -ne 0xff8000) { return $false }
            }
            return $true
        }
    }
    Write-Host 'Unicode columns, VS15 foreground, VS16 color, clean neighbors, wide cursor and underline passed.'
}

function Assert-SelectionSample {
    # Drive only fixture controls. Real pointer gestures require an attended run.
    Invoke-Button 'SelectionSample'
    $null = Wait-For 'read-only selection history at the measured wrap margin' {
        if ((Find-Control 'GridSize').Current.Name -notmatch '^(\d+) × (\d+)$') { return }
        $columns = [int]$Matches[1]
        $first = (Find-Control 'FirstRow').Current.Name
        $first -cmatch '^start -+ soft$' -and $first.Length -eq $columns -and
            (Find-Control 'RowPreview').Current.Name -clike '0001  alpha  bravo*' -and
            (Find-Control 'ScrollInfo').Current.Name -match '^Scroll 0 / [1-9]' -and (Get-PresentedRevision)
    }
    if ((Find-Control 'HasSelection').Current.Name -cne 'Selection: no') { throw 'New sample already selected.' }
    foreach ($id in 'InspectSelection', 'ClearSelection', 'PasteSample') {
        $control = Find-Control $id
        if (!$control -or $control.Current.IsEnabled) { throw "Expected disabled $id on unselected read-only history." }
    }
    $full = Find-Control 'SelectionFullScreen'
    if (!$full.Current.IsEnabled) { throw 'Fullscreen edge check unavailable.' }
    Invoke-Button 'Release'
    $null = Wait-For 'edge check blocked during synchronized output' {
        (Find-Control 'ScreenModes').Current.Name -like '*Hold on' -and !$full.Current.IsEnabled
    }
    Invoke-Button 'Release'
    $null = Wait-For 'edge check available after release' {
        (Find-Control 'ScreenModes').Current.Name -like '*Hold off' -and $full.Current.IsEnabled -and (Get-PresentedRevision)
    }
    $range = (Find-Control 'TerminalScrollBar').GetCurrentPattern([RangeValuePattern]::Pattern)
    Invoke-Button 'VerticalSmallIncrease'
    $null = Wait-For 'continuation of softwrap on the next physical row' {
        (Find-Control 'FirstRow').Current.Name -ceq 'wrap end' -and $range.Current.Value -eq 1 -and
            (Find-Control 'ScrollInfo').Current.Name -like 'Scroll 1 / *' -and (Get-PresentedRevision)
    }
    Invoke-Button 'ScrollBottom'
    $null = Wait-For 'committed bottom of the 503-row selection specimen' {
        if ((Find-Control 'ScrollInfo').Current.Name -notmatch '^Scroll (\d+) / \1 · (\d+) visible$') { return }
        $offset = [int]$Matches[1]
        $offset + [int]$Matches[2] -eq 503 -and $range.Current.Value -eq $offset -and
            (Find-Control 'FirstRow').Current.Name -clike ('{0:D4}  alpha*' -f ($offset - 1)) -and (Get-PresentedRevision)
    }
    Write-Host 'Read-only selection specimen, wrapped word, selection controls and committed scroll range passed.'
}

function Assert-PrivateDiagnostics {
    # These fixtures never ask the OS to copy or open anything. Check unnamed
    # notices as well as counters, row previews and action statuses.
    if ((Find-Control 'CopyStatus').Current.Name -or (Find-Control 'LinkStatus').Current.Name) {
        throw 'Unexpected clipboard or link outcome.'
    }
    $textControls = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Text)
    foreach ($element in $root.FindAll('Descendants', $textControls)) {
        $name = $element.Current.Name
        if ($name -cne 'Porchlight Terminal Playground' -and
            $name -match 'Porchlight|UG9yY2hsaWdodCBPU0MgNTI=|\[201~|https?://|file:/|sample\.txt') {
            throw 'A clipboard sample or link target appeared in Playground diagnostics.'
        }
    }
}

function Assert-ClipboardAndLinks {
    Invoke-Button 'Osc8Sample'
    $null = Wait-For 'presented OSC 8 label and plain-text control' {
        (Find-Control 'FirstRow').Current.Name -ceq 'Example site  Ctrl+click to open' -and
            (Find-Control 'RowPreview').Current.Name -ceq 'Plain text: example.org' -and (Get-PresentedRevision)
    }
    foreach ($id in 'PasteSample', 'UnsafePasteSample') {
        $button = Find-Control $id
        if (!$button -or $button.Current.IsEnabled) { throw "Expected disabled $id on read-only links." }
    }
    Assert-PrivateDiagnostics

    # Exercise the two independent opt-ins only on inert, read-only output.
    # Restore both before opening a writable specimen. Never send w or c.
    function Get-Switch([string]$id) {
        $control = Find-Control $id
        if ($control.Current.ProcessId -ne $app.Id -or !$control.Current.IsEnabled -or $control.Current.IsOffscreen) {
            throw "Missing or unavailable Playground switch: $id"
        }
        $control.GetCurrentPattern([TogglePattern]::Pattern)
    }
    $copy = Get-Switch 'CopyOnSelection'
    $osc = Get-Switch 'AllowOsc52'
    if ($copy.Current.ToggleState -ne 'Off' -or $osc.Current.ToggleState -ne 'Off') {
        throw 'Clipboard options must default to off.'
    }
    function Toggle-Option($option, [ToggleState]$copyState, [ToggleState]$oscState) {
        Assert-ActiveWindow
        $option.Toggle()
        $null = Wait-For "copy on selection $copyState, OSC 52 $oscState" {
            $copy.Current.ToggleState -eq $copyState -and $osc.Current.ToggleState -eq $oscState
        }
        Assert-PrivateDiagnostics
    }
    Toggle-Option $copy On Off
    Toggle-Option $osc On On
    Toggle-Option $copy Off On
    Toggle-Option $osc Off Off

    Invoke-Button 'Osc52Sample'
    $null = Wait-For 'presented OSC 52 instructions with writable input and no traffic' {
        (Find-Control 'FirstRow').Current.Name -ceq 'OSC 52: press w to write the clipboard or c to clear it.' -and
            (Find-Control 'PasteSample').Current.IsEnabled -and (Find-Control 'UnsafePasteSample').Current.IsEnabled -and
            (Find-Control 'Traffic').Current.Name -ceq 'Keyboard 0 · Paste 0 · Replies 0' -and (Get-PresentedRevision)
    }
    Assert-PrivateDiagnostics
    Write-Host 'OSC 8 and OSC 52 specimens and independent default-off clipboard options passed.'
}

function Assert-KittyFrame([Collections.Generic.List[int]]$markerInk, [string]$step, [int]$rgb) {
    $null = Wait-For "Kitty $step with both markers" {
        if ((Find-Control 'FirstRow').Current.Name -cne 'BEFORE' -or
            (Find-Control 'CursorPosition').Current.Name -ne '0, 1') { return }
        $cw, $ch = Get-CellSize
        if (!$cw) { return }
        $panel = Panel-Bounds
        if (!$panel -or $panel.Width -lt 8 * $cw -or $panel.Height -lt 5 * $ch) { return }
        Read-PanelPixels $panel {
            # Check the image and the ink of every letter in BEFORE and AFTER in the same frame.
            for ($y = $ch + 1; $y -lt 4 * $ch - 1; $y++) {
                for ($x = 1; $x -lt 8 * $cw - 1; $x++) {
                    if (($bitmap.GetPixel($left + $x, $top + $y).ToArgb() -band 0xffffff) -ne $rgb) { return $false }
                }
            }
            $ink = [Collections.Generic.List[int]]::new()
            foreach ($row in 0, 4) {
                $letters = if ($row -eq 0) { 6 } else { 5 }
                for ($col = 0; $col -lt $letters; $col++) {
                    $before = $ink.Count
                    for ($y = $row * $ch; $y -lt ($row + 1) * $ch; $y++) {
                        for ($x = $col * $cw; $x -lt ($col + 1) * $cw; $x++) {
                            if ($bitmap.GetPixel($left + $x, $top + $y).G -gt 128) { $ink.Add($y * 8 * $cw + $x) }
                        }
                    }
                    if ($ink.Count - $before -lt 3) { return $false }
                }
            }
            # Compare both glyph masks to the first red frame, not just the amount of ink.
            if (!$markerInk.Count) { $markerInk.AddRange($ink) }
            return [Linq.Enumerable]::SequenceEqual($markerInk, $ink)
        }
    }
    Write-Verbose ('Kitty {0}: #{1:X6} between markers' -f $step, $rgb)
}

function Invoke-KittyStep($markerInk, [string]$button, [string]$step, [int]$rgb) {
    Invoke-Button $button
    Assert-KittyFrame $markerInk $step $rgb
}

function Get-PresentedRevision {
    if ((Find-Control 'Revisions').Current.Name -match '^State (\d+) · Presented \1 ·') {
        [uint64]$Matches[1]
    }
}

function Assert-Kitty {
    $markerInk = [Collections.Generic.List[int]]::new()
    Invoke-KittyStep $markerInk 'KittySample' 'direct PNG' 0xff0000
    Invoke-KittyStep $markerInk 'KittyClear' 'clear placements' 0x0c0c0c
    Invoke-KittyStep $markerInk 'KittyRedraw' 'redraw by ID' 0xff0000
    Invoke-KittyStep $markerInk 'KittySwitch' 'unknown ID in fresh view' 0x0c0c0c
    if ((Find-Control 'ProtocolReplies').Current.Name -notlike '*i=1;ENOENT*') { throw 'Fresh view did not reject ID 1.' }
    Invoke-KittyStep $markerInk 'KittyBlue' 'same ID in second view' 0x0000ff
    Invoke-KittyStep $markerInk 'KittySwitch' 'return to retained view' 0xff0000
    Invoke-KittyStep $markerInk 'KittyBlue' 'replacement' 0x0000ff
    Invoke-KittyStep $markerInk 'KittyDelete' 'delete data' 0x0c0c0c

    # Both frames are blank. The reply can arrive before the redraw reaches the panel.
    $deleted = Wait-For 'committed Kitty deletion' { Get-PresentedRevision }
    Invoke-Button 'KittyRedraw'
    $null = Wait-For 'presented redraw of deleted ID' {
        (Find-Control 'ProtocolReplies').Current.Name -like '*i=1;ENOENT*' -and (Get-PresentedRevision) -gt $deleted
    }
    Assert-KittyFrame $markerInk 'redraw after deletion' 0x0c0c0c
    Invoke-KittyStep $markerInk 'KittySwitch' 'independent second view after deletion' 0x0000ff
    Write-Host 'Kitty PNG placement, redraw, replacement, deletion and view isolation passed.'
}

function Get-InkHeight($panel) {
    Read-PanelPixels $panel {
        $rows = 0
        # The first four digits stay on row 0, even when soft wraps move underneath them.
        $cw, $ch = Get-CellSize
        for ($y = 0; $y -lt $ch; $y++) {
            for ($x = 0; $x -lt 4 * $cw; $x++) {
                if ($bitmap.GetPixel($left + $x, $top + $y).B -lt 150) { $rows++; break }
            }
        }
        $rows
    }
}

function Assert-Appearance {
    Invoke-Button 'AppearanceSample'
    $null = Wait-For 'numbered history' { (Find-Control 'FirstRow').Current.Name -like '0001*' }
    $panel = Panel-Bounds
    $initialCell = (Find-Control 'CellSize').Current.Name
    $initialGrid = (Find-Control 'GridSize').Current.Name
    $null = Wait-For 'dark indexed background' {
        Read-PanelPixels $panel { ($bitmap.GetPixel($left, $top).ToArgb() -band 0xffffff) -eq 0x1a4470 }
    }
    Invoke-Button 'Palette'
    $null = Wait-For 'recolored existing cells' {
        Read-PanelPixels $panel { ($bitmap.GetPixel($left, $top).ToArgb() -band 0xffffff) -eq 0xa6d2f8 }
    }
    $ink = Get-InkHeight $panel
    if (!$ink) { throw 'No numbered glyphs in the light specimen.' }
    Invoke-Button 'ChangeFont'
    $null = Wait-For 'font remeasurement and reflow' {
        (Find-Control 'CellSize').Current.Name -ne $initialCell -and (Find-Control 'GridSize').Current.Name -ne $initialGrid
    }
    Invoke-Button 'ScrollTop'
    $null = Wait-For 'preserved first line' { (Find-Control 'FirstRow').Current.Name -like '0001*' }
    $null = Wait-For 'larger glyph pixels' { (Get-InkHeight $panel) -gt $ink }
    $line = (Find-Control 'FirstRow').Current.Name
    Resize-PlaygroundWindow -100 0
    $null = Wait-For 'narrower soft-wrapped first line after resize' {
        $new = (Find-Control 'FirstRow').Current.Name
        $new -like '0001 wrapped*' -and $new.Length -lt $line.Length
    }
    $panel = Panel-Bounds
    Invoke-Button 'VerticalSmallIncrease'
    $null = Wait-For 'one physical row per arrow' { (Find-Control 'ScrollInfo').Current.Name -like 'Scroll 1 / *' }
    Invoke-Button 'VerticalSmallDecrease'
    $null = Wait-For 'first row after arrow up' { (Find-Control 'ScrollInfo').Current.Name -like 'Scroll 0 / *' }
    Invoke-Button 'Release'
    $null = Wait-For 'synchronized hold' { (Find-Control 'ScreenModes').Current.Name -like '*Hold on' }
    $range = (Find-Control 'TerminalScrollBar').GetCurrentPattern([RangeValuePattern]::Pattern)
    $expectedOffset = 2 * $range.Current.LargeChange + 2
    Invoke-Button 'VerticalLargeIncrease'
    Invoke-Button 'VerticalLargeIncrease'
    Invoke-Button 'VerticalSmallIncrease'
    Invoke-Button 'VerticalSmallIncrease'
    $null = Wait-For 'page request during hold' { (Find-Control 'FirstRow').Current.Name -notlike '0001*' }
    if ($range.Current.Value -ne 0) { throw 'Thumb moved ahead of the held frame.' }
    Invoke-Button 'Release'
    $null = Wait-For 'two pages plus two rows after release' {
        (Find-Control 'ScrollInfo').Current.Name -like "Scroll $expectedOffset / *" -and $range.Current.Value -eq $expectedOffset
    }
    Invoke-Button 'ChangeFont'
    $null = Wait-For 'missing font fallback' { (Find-Control 'Revisions').Current.Name -like '*Fallback' }
    Invoke-Button 'ToggleBar'
    $null = Wait-For 'collapsed scrollbar' { !(Find-Control 'TerminalScrollBar') }
    Invoke-Button 'ToggleBar'
    $null = Wait-For 'restored reserved column' { (Panel-Bounds).Width -eq $panel.Width }
    Invoke-Button 'ResetSpecimen'
    $replay = Assert-Specimen 4
    Invoke-Button 'Palette'
    $null = Wait-For 'first palette change after replay selects light' {
        Read-PanelPixels $replay.Bounds { ($bitmap.GetPixel($left + 3 * $replay.CellWidth, $top).ToArgb() -band 0xffffff) -eq 0xa6d2f8 }
    }
    Invoke-Button 'ChangeFont'
    $null = Wait-For 'first font change after replay selects Consolas' {
        (Find-Control 'CellSize').Current.Name -ne $initialCell -and (Find-Control 'Revisions').Current.Name -like '*Requested font'
    }
    Write-Host 'Appearance, reflow, preset replay and held scrollbar gestures passed.'
}

function Assert-Snapshot([bool]$cold) {
    $null = Wait-For 'partial prefix' { (Find-Control 'Phase').Current.Name -eq 'ReadingSnapshot' }
    Invoke-Button 'NextChunk'
    $null = Wait-For 'READY checkpoint' {
        (Find-Control 'Phase').Current.Name -eq 'Ready' -and (Find-Control 'ScrollInfo').Current.Name -eq 'Not presented'
    }
    Invoke-Button 'NextChunk'
    $null = Wait-For 'delayed history' {
        (Find-Control 'Phase').Current.Name -eq 'Ready' -and (Find-Control 'Progress').Current.Name -match '· [1-9]\d* restored rows'
    }
    if ((Find-Control 'ProtocolReplies').Current.Name -or (Find-Control 'ScrollInfo').Current.Name -ne 'Not presented') {
        throw 'Snapshot decode emitted a reply or presented prematurely.'
    }
    Invoke-Button 'NextChunk'
    $null = Wait-For 'FINISH plus ordered live markers and exactly one reply' {
        if ((Find-Control 'Phase').Current.Name -ne 'Live') { return }
        $row = (Find-Control 'FirstRow').Current.Name
        $reply = (Find-Control 'ProtocolReplies').Current.Name
        if ($cold) {
            $row -ceq '    ALT A B' -and $reply -ceq 'ESC[1;12R' -and
                (Find-Control 'ScreenModes').Current.Name -like 'Alternate*Hold on' -and
                (Find-Control 'ScrollInfo').Current.Name -eq 'Not presented'
        } else {
            $row -ceq 'READY  A B' -and $reply -ceq 'ESC[1;11R' -and (Find-Control 'ScrollInfo').Current.Name -like 'Scroll *'
        }
    }
}

function Read-Transition([string]$expected, [long]$notBefore = 0) {
    $line = $camera.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(10)).GetAwaiter().GetResult()
    Write-Verbose "WGC: $line"
    if ($line -notmatch "^$expected (\d+)" -or [long]$Matches[1] -lt $notBefore) {
        throw "Expected WGC transition '$expected' no earlier than $notBefore, got '$line'."
    }
}

function Invoke-Captured([string]$id, [string]$expected) {
    # SystemRelativeTime and QPC share the same monotonic origin (100 ns vs. counter ticks).
    $start = [long]([Diagnostics.Stopwatch]::GetTimestamp() * 1e7 / [Diagnostics.Stopwatch]::Frequency)
    Invoke-Button $id
    Read-Transition $expected $start
}

function Assert-ColdCapture($layout) {
    $dir = [IO.Directory]::CreateTempSubdirectory()
    $camera = $null
    try {
        & "$PSScriptRoot/fixture/Build-TerminalCapture.cmd" $dir.FullName
        if ($LASTEXITCODE) { throw 'WGC helper build failed.' }
        $view = (Find-Control 'TerminalViewport').Current.BoundingRectangle
        $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $dir.FullName 'TerminalCapture.exe'))
        $start.RedirectStandardInput = $start.RedirectStandardOutput = $true
        foreach ($value in @($hwnd, $app.Id, $view.Left, $view.Top, $view.Width, $view.Height,
                $layout.Bounds.Width, $layout.CellWidth, $layout.CellHeight)) {
            $start.ArgumentList.Add("$value")
        }
        Assert-ActiveWindow
        $camera = [Diagnostics.Process]::Start($start)
        Read-Transition 'baseline'
        Invoke-Captured 'Cold' 'waiting'
        Assert-Snapshot $true
        Invoke-Captured 'Release' 'alternate'
        $null = Wait-For 'non-scrollable alternate frame' {
            (Find-Control 'ScrollInfo').Current.Name -like 'Scroll 0 / 0 *' -and !(Find-Control 'TerminalScrollBar').Current.IsEnabled
        }
        Invoke-Captured 'ExitAlt' 'primary'
        $null = Wait-For 'preserved primary scroll range' {
            (Find-Control 'ScrollInfo').Current.Name -match '^Scroll (\d+) / (\d+)' -and
                $Matches[1] -eq $Matches[2] -and [int]$Matches[2] -ge 2100
        }
        Invoke-Captured 'ScrollTop' 'top'
        $null = Wait-For 'line 0001 at offset zero' {
            (Find-Control 'FirstRow').Current.Name -like '0001 wrapped*' -and
                (Find-Control 'ScrollInfo').Current.Name -like 'Scroll 0 / *' -and
                (Find-Control 'ProtocolReplies').Current.Name -ceq 'ESC[1;12R'
        }
        $camera.StandardInput.Close()
        Read-Transition 'stopped'
        if (!$camera.WaitForExit(5000) -or $camera.ExitCode) { throw 'Capture failed to exit cleanly.' }
        Write-Host 'WGC: waiting → synchronized alternate → primary → line 0001, including the matching thumb.'
    } finally {
        if ($camera) {
            if (!$camera.HasExited) { $camera.Kill(); $camera.WaitForExit() }
            $camera.Dispose()
        }
        Remove-Item -LiteralPath $dir.FullName -Recurse -Force
    }
}

function Send-ProbeKey([char]$key, [uint32]$message = 0x102, [long]$keyData = 1) {
    Assert-ActiveWindow
    $terminal = Find-Control 'TerminalViewport'
    if ($terminal.Current.ProcessId -ne $app.Id) { throw 'Missing terminal view.' }
    if (!$terminal.Current.HasKeyboardFocus) { $terminal.SetFocus() }
    $site = $root.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::ClassNameProperty, 'InputSiteWindowClass'))
    $child = [IntPtr]$site.Current.NativeWindowHandle
    foreach ($modifier in 0x10,0x11,0x12,0x5B,0x5C) {
        if ([PorchlightSmoke.PlaygroundWindow]::GetAsyncKeyState($modifier) -lt 0) { throw 'Release desktop modifiers.' }
    }
    # Default to a single WM_CHAR commit unless the probe needs key translation.
    [uint32]$owner = 0
    Assert-ActiveWindow
    if (!$terminal.Current.HasKeyboardFocus -or $site.Current.ProcessId -ne $app.Id -or
        [PorchlightSmoke.PlaygroundWindow]::FocusedWindow() -ne $child -or ![PorchlightSmoke.PlaygroundWindow]::IsChild($hwnd, $child) -or
        ![PorchlightSmoke.PlaygroundWindow]::GetWindowThreadProcessId($child, [ref]$owner) -or $owner -ne $app.Id -or
        ![PorchlightSmoke.PlaygroundWindow]::PostMessage($child, $message, [int]$key, $keyData)) {
        throw "Cannot address $key to the focused Playground input site."
    }
}

function Wait-Probe([string]$marker, [string]$traffic = '') {
    $null = Wait-For $marker {
        (Find-Control 'FirstRow').Current.Name -ceq $marker -and
            (!$traffic -or (Find-Control 'Traffic').Current.Name -ceq $traffic)
    }
    Write-Verbose "Probe: $marker"
}

function Get-ProbeGrid {
    # Probe descriptions are logged, including on timeout.
    $grid = (Find-Control 'GridSize').Current.Name
    if ($grid -notmatch '^[1-9][0-9]* × [1-9][0-9]*$') { throw 'Invalid Playground grid size.' }
    $grid
}

function Start-Probe([switch]$Descendant) {
    Invoke-Button 'StartProbe'
    $null = Wait-For 'probe startup' { (Find-Control 'FirstRow').Current.Name -like 'READY *' }
    $grid = Get-ProbeGrid
    # Packaged OpenConsole requests primary device attributes (ESC[?62;22c) on startup.
    Wait-Probe "READY $($grid.Replace(' × ', 'x'))" 'Keyboard 0 · Paste 0 · Replies 9'
    if (Find-Control 'InspectSelection') { throw 'Selection inspection exposed on a live ConPTY view.' }
    if ((Find-Control 'Progress').Current.Name -ne "ConPTY $grid · 0 resizes" -or
        (Find-Control 'Release').Current.IsEnabled -or (Find-Control 'Alternate').Current.IsEnabled) {
        throw 'Unexpected initial resize or specimen injection enabled.'
    }
    if ($Descendant) {
        Send-ProbeKey d
        $tree = Wait-For 'independent grandchild' {
            $row = (Find-Control 'FirstRow').Current.Name
            if ($row -cmatch '^TREE (\d+) (\d+) END$') { $row.Split(' ') }
        }
    }
    # Pin process identities while live, including the headless console host.
    $children = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($app.Id)")
    $consoleHosts = 'conhost.exe', 'OpenConsole.exe'
    $hosts = @($children | Where-Object Name -eq 'OpenConsole.exe')
    $roots = @($children | Where-Object Name -eq 'powershell.exe')
    if ($hosts.Count -ne 1 -or $roots.Count -ne 1) { throw 'Cannot identify the Playground console and probe.' }
    $rootId = $roots[0].ProcessId
    $members = @($hosts + $roots)
    if ($Descendant) {
        $child = Get-CimInstance Win32_Process -Filter "ParentProcessId=$rootId AND ProcessId=$($tree[2])"
        if ($rootId -ne $tree[1] -or $child.Name -ne 'powershell.exe') { throw 'Probe tree changed.' }
        $members += $child
        $members += @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($child.ProcessId)" |
            Where-Object Name -in $consoleHosts)
    }
    foreach ($member in $members) {
        $process = Get-Process -Id $member.ProcessId
        if (!$process.Handle -or $process.StartTime -lt $app.StartTime -or $process.HasExited) { throw 'Uncertain process identity.' }
        $process
    }
}

function Assert-Reaped($processes) {
    foreach ($process in $processes) {
        if (!$process.WaitForExit(5000)) { throw "Leaked $($process.ProcessName) PID $($process.Id)." }
        $process.Dispose()
    }
}

function Test-IdlePointerDiagnostics {
    (Find-Control 'PointerTraffic').Current.Name -ceq 'Pointer 0' -and
        (Find-Control 'CtrlWheelBubbles').Current.Name -ceq 'Ctrl+wheel bubbled: 0'
}

function Assert-MouseDiagnostics {
    # Inspect the fixtures and observer only. Routing and real wheel bubbling are attended.
    Invoke-Button 'MouseSample'
    Wait-Probe 'SGR 1002 + 1006  Example site' 'Keyboard 0 · Paste 0 · Replies 0'
    Assert-PrivateDiagnostics
    $null = Wait-For 'mouse specimen at the live bottom with idle pointer diagnostics' {
        (Find-Control 'ScreenModes').Current.Name -like 'Primary*MouseTracking*' -and
            (Find-Control 'ScrollInfo').Current.Name -match '^Scroll ([1-9]\d*) / \1 ' -and
            (Test-IdlePointerDiagnostics) -and (Find-Control 'Progress').Current.Name -ceq 'Last pointer: —'
    }
    Invoke-Button 'MouseHover'
    Wait-Probe 'SGR 1003 + 1006'
    Invoke-Button 'MouseScroll'
    Wait-Probe '1007 normal'
    $null = Wait-For 'alternate scroll without mouse tracking' {
        $modes = (Find-Control 'ScreenModes').Current.Name
        $modes -like 'Alternate*' -and $modes -notlike '*MouseTracking*' -and
            (Find-Control 'ScrollInfo').Current.Name -like 'Scroll 0 / 0 *'
    }
    Invoke-Button 'MouseAppScroll'
    Wait-Probe '1007 application'
    if ((Find-Control 'ScreenModes').Current.Name -notlike 'Alternate*ApplicationCursor*') { throw 'Missing DECCKM.' }
    Invoke-Button 'MouseScrollOff'
    Wait-Probe '1007 off'
    Invoke-Button 'StartMouseProbe'
    Wait-Probe 'SGR MOUSE READY' 'Keyboard 0 · Paste 0 · Replies 9'
    if ((Find-Control 'ScreenModes').Current.Name -notlike 'Primary*MouseTracking*' -or
        !(Test-IdlePointerDiagnostics) -or (Find-Control 'RowPreview').Current.Name -or
        (Find-Control 'InspectSelection')) { throw 'Unexpected mouse probe controls or traffic.' }
    Send-ProbeKey q
    Wait-Probe 'MOUSE DONE' 'Keyboard 1 · Paste 0 · Replies 9'
    $null = Wait-For 'clean mouse probe exit' { (Find-Control 'Progress').Current.Name -eq 'Exited 0' }
    Write-Host 'Mouse specimen, interactive probe, pointer counter and Ctrl+wheel observer affordances passed.'
}

function Assert-KeyboardProbe {
    Invoke-Button 'StartKeyboardProbe'
    foreach ($mode in 'WIN32','KITTY') {
        Wait-Probe "$mode READY"
        $modes = (Find-Control 'ScreenModes').Current.Name
        $flags = if ($mode -eq 'WIN32') { 0 } else { 10 }
        if ($modes -notlike "*Win32Input*Kitty $flags ·*") { throw "Unexpected $mode input modes." }
        Send-ProbeKey K 0x100 0x00250001
        Wait-Probe "$mode PRESS"
        if ($mode -eq 'WIN32') {
            # ConPTY can request focus reports before WinUI first focuses the view.
            $initial = (Find-Control 'FocusTraffic').Current.Name
            if ($initial -eq 'Focus 0') { $count = 0 }
            elseif ($initial -eq 'Focus 3' -and $modes -like '*FocusReporting*') { $count = 3 }
            else { throw 'Unexpected initial focus traffic.' }
        }
        Send-ProbeKey K 0x100 0x40250001 # previous-state bit: repeat
        Wait-Probe "$mode REPEAT"
        Send-ProbeKey K 0x101 0xC0250001L
    }
    # Each READY requires the previous physical release at the child. The
    # focus markers likewise require exact CSI O / CSI I at console stdin.
    Wait-Probe 'FOCUS READY'
    $traffic = (Find-Control 'Traffic').Current.Name
    if ($traffic -notmatch '^Keyboard [1-9]\d* · Paste 0 · Replies 9$') { throw 'Unexpected keyboard probe traffic.' }
    $focus = (Find-Control 'FocusTraffic').Current.Name
    if ($focus -ne "Focus $count") { throw "Focus changed during keyboard probe: expected Focus $count." }
    foreach ($step in @(@('ToggleHidden', 'HIDDEN', 'VISIBLE'), @('ToggleCover', 'COVERED', 'FOCUS DONE'))) {
        Invoke-Button $step[0]
        Wait-Probe $step[1] $traffic
        $count += 3
        $null = Wait-For 'one focus-out' { (Find-Control 'FocusTraffic').Current.Name -eq "Focus $count" }
        Invoke-Button $step[0]
        $terminal = Wait-For 'visible terminal' {
            $view = Find-Control 'TerminalViewport'
            if ($view -and $view.Current.ProcessId -eq $app.Id -and !$view.Current.IsOffscreen -and $view.Current.IsKeyboardFocusable) { $view }
        }
        Assert-ActiveWindow
        if (!$terminal.Current.HasKeyboardFocus) { $terminal.SetFocus() }
        Wait-Probe $step[2] $traffic
        $count += 3
        $null = Wait-For 'one focus-in' { (Find-Control 'FocusTraffic').Current.Name -eq "Focus $count" }
    }
    $null = Wait-For 'validated keyboard probe exit' { (Find-Control 'Progress').Current.Name -eq 'Exited 0' }
    Write-Host 'ConPTY Win32 and Kitty press/repeat/release, hide/show and cover/uncover focus reports passed.'
}

function Invoke-UnsafePaste([string]$action) {
    $before = (Find-Control 'Traffic').Current.Name
    $warning = [PropertyCondition]::new([AutomationElement]::NameProperty, 'This paste could run commands.')
    Invoke-Button 'UnsafePasteSample'
    $null = Wait-For 'generic paste warning and both choices' {
        $root.FindFirst('Descendants', $warning) -and (Find-Control 'PasteAnyway').Current.IsEnabled -and
            (Find-Control 'DismissPaste').Current.IsEnabled
    }
    Assert-PrivateDiagnostics
    if ((Find-Control 'Traffic').Current.Name -cne $before) { throw 'Input changed before a paste decision.' }
    Invoke-Button $action
    $null = Wait-For 'paste notice to close' {
        !$root.FindFirst('Descendants', $warning) -and !(Find-Control 'PasteAnyway') -and !(Find-Control 'DismissPaste')
    }
}

function Assert-LocalShell {
    $processes = Start-Probe
    # Let WinUI produce the character from WM_KEYDOWN (VK_K, scan 0x25). A direct
    # WM_CHAR would miss PreviewKeyDown suppressing the character.
    Send-ProbeKey K 0x100 0x00250001
    Wait-Probe 'KEY k' 'Keyboard 1 · Paste 0 · Replies 14'
    Send-ProbeKey K 0x101 0xC0250001L # WM_KEYUP after the character reached ConPTY
    Invoke-UnsafePaste 'DismissPaste'
    Wait-Probe 'KEY k' 'Keyboard 1 · Paste 0 · Replies 14'
    Assert-PrivateDiagnostics
    Invoke-Button 'PasteSample'
    Wait-Probe 'PASTE plain' 'Keyboard 1 · Paste 10 · Replies 14'
    Assert-PrivateDiagnostics
    Invoke-Button 'PasteSample'
    Wait-Probe 'PASTE bracketed' 'Keyboard 1 · Paste 32 · Replies 14'
    Assert-PrivateDiagnostics
    Invoke-UnsafePaste 'PasteAnyway'
    Wait-Probe 'PASTE approved' 'Keyboard 1 · Paste 40 · Replies 14'
    Assert-PrivateDiagnostics
    $grid = Get-ProbeGrid
    $history = (Find-Control 'ScrollInfo').Current.Name
    $cursor = (Find-Control 'CursorPosition').Current.Name
    Send-ProbeKey a
    Wait-Probe "ALT $($grid.Replace(' × ', 'x'))"
    $null = Wait-For 'alternate screen' {
        (Find-Control 'ScreenModes').Current.Name -like 'Alternate*' -and (Find-Control 'ScrollInfo').Current.Name -like 'Scroll 0 / 0 *'
    }
    Resize-PlaygroundWindow 90 0
    $larger = Wait-For 'ConPTY resize' {
        $size = Get-ProbeGrid
        if ($size -ne $grid -and (Find-Control 'Progress').Current.Name -like "ConPTY $size · *") { $size }
    }
    Send-ProbeKey r
    Wait-Probe "RESIZED $($larger.Replace(' × ', 'x'))"
    Send-ProbeKey b
    Wait-Probe 'PASTE approved'
    $null = Wait-For 'original primary, cursor and history' {
        (Find-Control 'ScreenModes').Current.Name -like 'Primary*' -and
            (Find-Control 'RowPreview').Current.Name -ceq 'PRIMARY sentinel' -and
            (Find-Control 'CursorPosition').Current.Name -eq $cursor -and (Find-Control 'ScrollInfo').Current.Name -eq $history
    }
    # OpenConsole may resynchronize its cursor on resize. The encoded CPR length depends on the grid.
    $traffic = (Find-Control 'Traffic').Current.Name
    if ($traffic -notmatch '^Keyboard 4 · Paste 40 · Replies (\d+)$' -or [int]$Matches[1] -lt 14) {
        throw 'Unexpected traffic after resize.'
    }
    Send-ProbeKey q
    Wait-Probe 'DONE' ($traffic -replace '^Keyboard 4', 'Keyboard 5')
    $null = Wait-For 'ended shell' {
        (Find-Control 'Phase').Current.Name -eq 'Ended' -and (Find-Control 'Progress').Current.Name -eq 'Exited 23'
    }
    if (Find-Control 'InspectSelection') { throw 'Selection inspection exposed on an exited ConPTY view.' }
    Assert-PrivateDiagnostics
    Assert-Reaped $processes
    Invoke-Button 'ScrollTop'
    Wait-Probe '0001 history'
    Invoke-Button 'ScrollBottom'
    Wait-Probe 'DONE'
    Write-Host 'ConPTY typing, automatic reply, plain/bracketed paste, dismissal and approval, TUI resize, primary return and scrollable exit passed.'

    $processes = Start-Probe
    Send-ProbeKey i
    Assert-KittyFrame ([Collections.Generic.List[int]]::new()) 'ConPTY size replies, query and PNG' 0xff0000
    Invoke-Button 'CloseShell'
    Assert-Reaped $processes

    $processes = Start-Probe -Descendant
    Invoke-Button 'CloseShell'
    $null = Wait-For 'specimen after pane close' { (Find-Control 'RowPreview').Current.Name -ceq 'Hello, 界!' }
    Assert-Reaped $processes
    Write-Host 'Pane teardown reaped probe, independent descendant and console host.'
}

$guardForeground = $false
$app = Start-Process -FilePath (Get-Item -LiteralPath $Exe).FullName -PassThru
try {
    $hwnd = Wait-For 'Playground window' {
        $app.Refresh()
        if ($app.MainWindowHandle -ne [IntPtr]::Zero) { $app.MainWindowHandle }
    }
    Assert-PlaygroundWindow
    $root = [AutomationElement]::FromHandle($hwnd)
    # Request activation only for the freshly launched, verified fixture. Never
    # reclaim focus if the user switches away during the run.
    Assert-PlaygroundWindow
    if ([PorchlightSmoke.PlaygroundWindow]::GetForegroundWindow() -ne $hwnd) {
        $target = Wait-For 'Playground activation target' { Find-Control 'ResetSpecimen' }
        Assert-PlaygroundWindow
        if ($target.Current.ProcessId -ne $app.Id) { throw 'Uncertain activation target.' }
        $target.SetFocus()
        Assert-PlaygroundWindow
        [void][PorchlightSmoke.PlaygroundWindow]::SetForegroundWindow($hwnd)
        $null = Wait-For 'Playground activation' {
            Assert-PlaygroundWindow
            [PorchlightSmoke.PlaygroundWindow]::GetForegroundWindow() -eq $hwnd
        } 30
    }
    $guardForeground = $true
    $layout = Assert-Specimen 1
    Assert-Pixels $layout
    Invoke-Button 'ResetSpecimen'
    $layout = Assert-Specimen 2
    Resize-PlaygroundWindow 100 60
    $layout = Assert-Specimen 2 $layout.Grid
    Assert-Pixels $layout
    Invoke-Button 'ToggleHidden'
    $null = Wait-For 'hidden view and an additional live reply' {
        $view = Find-Control 'TerminalViewport'
        (!$view -or $view.Current.IsOffscreen) -and
            (Find-Control 'ToggleHidden').Current.Name -ceq 'Show terminal' -and
            (Find-Control 'ProtocolReplies').Current.Name -ceq 'ESC[3;11RESC[3;11R'
    }
    Invoke-Button 'ResetSpecimen'
    $null = Wait-For 'fresh protocol reply while hidden' {
        (Find-Control 'SpecimenRun').Current.Name -ceq 'Run 3' -and
            (Find-Control 'ProtocolReplies').Current.Name -ceq 'ESC[3;11R' -and
            (Find-Control 'UserInput').Current.Name -ceq '0 bytes'
    }
    Invoke-Button 'ToggleHidden'
    $null = Wait-For 'visible view' { (Find-Control 'ToggleHidden').Current.Name -ceq 'Hide terminal' }
    $layout = Assert-Specimen 3
    Assert-Pixels $layout
    Assert-ColdCapture $layout
    Assert-Appearance
    Invoke-Button 'Incremental'
    Assert-Snapshot $false
    Assert-Unicode
    Assert-Kitty
    Assert-SelectionSample
    Assert-ClipboardAndLinks
    Assert-LocalShell
    Assert-KeyboardProbe
    Assert-MouseDiagnostics
    $processes = Start-Probe -Descendant
    Assert-ActiveWindow
    if (!$app.CloseMainWindow() -or !$app.WaitForExit(10000) -or $app.ExitCode -ne 0) {
        throw 'Playground did not exit cleanly.'
    }
    Assert-Reaped $processes
    Write-Host 'Playground exited cleanly with no remaining probe or console host.'
} finally {
    if (!$app.HasExited) { $app.Kill() }
    $app.Dispose()
}
