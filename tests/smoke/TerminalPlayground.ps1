#requires -Version 7.4
using namespace System.Windows.Automation
param([Parameter(Mandatory)][string]$Exe)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
. "$PSScriptRoot/fixture/ScreenPixels.ps1"
if (!('PorchlightSmoke.PlaygroundWindow' -as [type])) {
    Add-Type -Namespace PorchlightSmoke -Name PlaygroundWindow -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);
'@
}

function Find-Control([string]$id) {
    $root.FindFirst('Descendants', [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, $id))
}

function Wait-For([string]$description, [scriptblock]$probe) {
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    do {
        if ($app.HasExited) { throw "Playground exited early: $($app.ExitCode)" }
        $result = & $probe
        if ($result) { return $result }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out waiting for $description"
}

function Invoke-Button([string]$id) {
    (Find-Control $id).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
}

function Assert-Specimen([int]$run, [string]$previousGrid = '') {
    $layout = Wait-For "run $run with measured cells and a matching grid" {
        if ((Find-Control 'SpecimenRun').Current.Name -cne "Run $run") { return }
        $bounds = (Find-Control 'TerminalViewport').Current.BoundingRectangle
        if (!$bounds -or $bounds.IsEmpty) { return }
        if ((Find-Control 'CellSize').Current.Name -notmatch '^([1-9]\d*) × ([1-9]\d*) px$') { return }
        $cw = [int]$Matches[1]; $ch = [int]$Matches[2]
        $cols = [Math]::Floor([Math]::Round($bounds.Width) / $cw)
        $rows = [Math]::Floor([Math]::Round($bounds.Height) / $ch)
        $grid = (Find-Control 'GridSize').Current.Name
        if ($grid -eq "$cols × $rows" -and $grid -ne $previousGrid -and $cols -ge 11 -and $rows -ge 3) {
            [pscustomobject]@{ Bounds = $bounds; CellWidth = $cw; CellHeight = $ch; Grid = $grid }
        }
    }
    $expected = @{
        CursorPosition = '10, 2'
        ScreenModes = 'Primary · BracketedPaste · Kitty 0 · Hold off'
        RowPreview = 'Hello, 界!'
        ProtocolReplies = 'ESC[3;11R'
        UserInput = '0 bytes'
    }
    foreach ($id in $expected.Keys) {
        $value = (Find-Control $id).Current.Name
        if ($value -cne $expected[$id]) { throw "$id`: expected '$($expected[$id])', got '$value'" }
    }
    Write-Host "Run $run`: grid $($layout.Grid), cell $($layout.CellWidth) × $($layout.CellHeight) px, cursor $($expected.CursorPosition), $($expected.RowPreview), $($expected.ProtocolReplies)"
    return $layout
}

function Assert-Pixels($layout) {
    $cw = $layout.CellWidth; $ch = $layout.CellHeight
    $null = Wait-For 'the RGB swatch, cyan text and white cursor in the terminal' {
        WithPerMonitorDpi {
            # PW_RENDERFULLCONTENT captures the live, composed HWND (not a screen DC or an offscreen target).
            $window = SaveWindowRect $hwnd
            $left = [int]($layout.Bounds.Left - $window.Left)
            $top = [int]($layout.Bounds.Top - $window.Top)
            $bitmap = [Drawing.Bitmap]::new($window.Width, $window.Height)
            try {
                $graphics = [Drawing.Graphics]::FromImage($bitmap)
                $dc = $graphics.GetHdc()
                try {
                    if (![PorchlightSmoke.PlaygroundWindow]::PrintWindow($hwnd, $dc, 2)) { throw 'PrintWindow failed.' }
                } finally { $graphics.ReleaseHdc($dc); $graphics.Dispose() }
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
            } finally { $bitmap.Dispose() }
        }
    }
    Write-Host 'Live pixels passed: #123456 swatch, cyan text and cursor.'
}

$app = Start-Process -FilePath (Get-Item -LiteralPath $Exe).FullName -PassThru
try {
    $hwnd = Wait-For 'Playground window' {
        $app.Refresh()
        if ($app.MainWindowHandle -ne [IntPtr]::Zero) { $app.MainWindowHandle }
    }
    $root = [AutomationElement]::FromHandle($hwnd)
    $layout = Assert-Specimen 1
    Assert-Pixels $layout
    Invoke-Button 'ResetSpecimen'
    $layout = Assert-Specimen 2
    $window = SaveWindowRect $hwnd
    WithPerMonitorDpi {
        if (![PorchlightSmoke.ScreenPixels]::SetWindowPos($hwnd, 0, 0, 0, ($window.Width + 100), ($window.Height + 60), 0x0006)) {
            throw 'Could not resize the Playground.'
        }
    }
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
    if (!$app.CloseMainWindow() -or !$app.WaitForExit(10000) -or $app.ExitCode -ne 0) {
        throw 'Playground did not exit cleanly.'
    }
    Write-Host 'Playground exited cleanly.'
} finally {
    if (!$app.HasExited) { $app.Kill() }
    $app.Dispose()
}
