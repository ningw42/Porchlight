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
    $unchangedRows = @{}
    # --select can attach before the saved layout supplies all four rows.
    foreach ($name in 'Archive','Work','Personal','Tools') {
        $unchangedRows[$name] = WaitFor "initial Local / $name" { SpaceItem core-local $name }
    }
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
