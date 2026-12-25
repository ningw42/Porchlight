using namespace System.Windows.Automation

# Sample a strip through Archive's text, above every edit. A settled screenshot misses the flash.
function ArchivePixels {
    $frame = CaptureRectGlyphMask $hwnd $band
    if (!$frame.Owned) { throw $frame.Reason }
    $frame
}

function CheckSpaceEdit($description, [scriptblock]$edit, [scriptblock]$applied) {
    $observation = [Diagnostics.Stopwatch]::new()
    & $edit
    [void](WaitFor $description {
        if ($baseline -and (ArchivePixels).Hash -ne $baseline.Hash) { throw "${description}: Archive flashed" }
        # Sample through the edit and for longer than the 450 ms transition after it appears.
        if (!$observation.IsRunning -and (& $applied)) { $observation.Start() }
        $observation.IsRunning -and (!$baseline -or $observation.ElapsedMilliseconds -ge 600)
    })
    foreach ($name in $unchangedRows.Keys) {
        if (!$unchangedRows[$name].Equals((SpaceItem core-local $name))) { throw "${description}: replaced $name" }
    }
    CheckScope core-local Work $localWork $startupTerminal
    if ($CheckFocus -and !$unchangedRows.Work.Current.HasKeyboardFocus) { throw "${description}: Work lost keyboard focus" }
}

function CheckSpaceRows {
    $unchangedRows = [ordered]@{}
    # --select can attach before the saved layout supplies all four rows.
    foreach ($name in 'Archive','Work','Personal','Tools') {
        $unchangedRows[$name] = WaitFor "initial Local / $name" { SpaceItem core-local $name }
    }
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    [void](WaitForWithDetail 'settled full-width 28 DIP rows with icon-aligned text' {
        param($capture)
        $header = (FindId MachineGroupHeader-core-local).Current.BoundingRectangle
        $top = $header.Bottom + 2 * $scale
        foreach ($row in $unchangedRows.Values) {
            $bounds = $row.Current.BoundingRectangle
            $text = $row.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Text))
            $capture.Last = "$($row.Current.Name): $bounds, expected top $top, text $($text.Current.BoundingRectangle), header $header"
            if ($bounds.Left -ne $header.Left -or $bounds.Right -ne $header.Right -or
                [Math]::Abs($bounds.Height - 28 * $scale) -gt 1 -or [Math]::Abs($bounds.Top - $top) -gt 1 -or
                !$text -or [Math]::Abs($text.Current.BoundingRectangle.Left - $header.Left - 24 * $scale) -gt 1) { return }
            $range = $text.GetCurrentPattern([TextPattern]::Pattern).DocumentRange
            $weight = if ($row.Current.Name -ceq 'Work') { 600 } else { 400 }
            if ($range.GetAttributeValue([TextPattern]::FontSizeAttribute) -ne 14 -or
                $range.GetAttributeValue([TextPattern]::FontWeightAttribute) -ne $weight) { throw "Wrong typography on $($row.Current.Name)" }
            $top = $bounds.Bottom + $scale
        }
        $next = (FindId MachineGroupHeader-core-extra).Current.BoundingRectangle
        $capture.Last = "Expected 10 DIP group gap after $bounds before $next"
        [Math]::Abs($next.Top - $bounds.Bottom - 10 * $scale) -le 1
    })
    Add-Type -AssemblyName PresentationFramework
    $baseline = $null
    if ([Windows.SystemParameters]::ClientAreaAnimation -and !(WindowsHighContrastEnabled)) {
        Start-Sleep -Seconds 1 # Let the initial entrance animation settle.
        $b = $unchangedRows.Archive.Current.BoundingRectangle
        $band = NewScreenRect $b.Left ($b.Top + $b.Height / 2 - 3) ($b.Width / 2) 6
        $baseline = ArchivePixels
        if (!$baseline.Ink -or $baseline.Ink -eq $baseline.MaskLength) { throw 'Archive label not visible' }
    }

    if ($CheckFocus) {
        $unchangedRows.Work.SetFocus()
        [void](WaitFor 'keyboard focus on Work' { $unchangedRows.Work.Current.HasKeyboardFocus })
    }

    CheckSpaceEdit 'add Local Draft' { SendCatalogEdit add-space } { SpaceItem core-local 'Local Draft' }
    CheckSpaceEdit 'prune tail' { SendCatalogEdit finish-terminal t81 } { !(SpaceItem core-local 'Local Draft') }
    $unchangedRows.Remove('Personal')
    CheckSpaceEdit 'prune middle' { SendCatalogEdit finish-terminal t75 } { !(SpaceItem core-local Personal) }
    $unchangedRows.Remove('Tools')
    CheckSpaceEdit 'rename Tools, update saved Work folder' { SendCatalogEdit update-folders } {
        (SpaceItem core-local 'Renamed Tools') -and !(SpaceItem core-local Tools)
    }
    if ($CheckFocus) {
        SendFixtureKey $root UpArrow
        CheckScope core-local Archive @{}
        if (!$unchangedRows.Archive.Current.HasKeyboardFocus) { throw 'Up arrow did not move focus to Archive' }
    }
}

# Use a solid backdrop so window activation can't change the sampled glyph edges.
$settingsFile = New-TemporaryFile
try {
    Set-Content -LiteralPath $settingsFile.FullName -Value '[appearance]', 'backdrop = "None"'
    Invoke-SmokeFixture -SettingsPath $settingsFile.FullName -BeforeConnect {
        ResizeFixtureInDips 920 680
        $state.supportsRun = $true
        $state.layouts = [hashtable]::Synchronized(@{})
    } -Test { WithTopMostOnScreen $hwnd { CheckSpaceRows } }
} finally { Remove-Item -LiteralPath $settingsFile.FullName }
