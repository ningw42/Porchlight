using namespace System.Windows.Automation
. "$PSScriptRoot/../fixture/SettingsWindow.ps1"
. "$PSScriptRoot/../fixture/TerminalProbes.ps1"

# Compare one row of **fixture text**, not a picker chip, UIA font name or cached settings.
# Test each option independently and bracket all runs with the same rendered reference.
$marker = 'i=>j!=k->lWWW'
function FontPixels([int]$calt, [int]$wght) {
    $settingsFile = New-TemporaryFile
    try {
        @{profiles=@{defaults=@{font=@{face='Cascadia Code'; weight=400; size=22; features=@{calt=$calt}; axes=@{wght=$wght}}}}} |
            ConvertTo-Json -Depth 7 | Set-Content -LiteralPath $settingsFile -Encoding utf8
        $box = @{}
        Invoke-SmokeFixture -FontArguments @("--wt-font=$($settingsFile.FullName)") -Test {
            if (!$state.activeAddress) { CommitTerminal $localWork t74 } # Browse startup has no active pane.
            CursorProbe $state.activeAddress "`e[?25l`e[2J`e[H`e[38;2;255;255;255;48;2;0;0;0m$marker" '' 'credit after specimen paint'
            $range = (WaitForTerminalText PaneHost $root $marker).DocumentRange.FindText($marker, $false, $false)
            $box.sample = MeasureTextSpanInk $hwnd $range "calt=$calt wght=$wght" 'R'
        } | Out-Host
        $sample = $box.sample
        Write-Host "calt=$calt wght=$wght geometry=$($sample.size) ink=$($sample.ink) hash=$($sample.hash)"
        return $sample
    } finally { Remove-Item -LiteralPath $settingsFile -Force }
}
$a = FontPixels 0 300; $feature = FontPixels 1 300; $axis = FontPixels 0 800; $again = FontPixels 0 300
if ($again.hash -cne $a.hash -or $again.size -ne $a.size) { throw 'Reference glyphs are not repeatable on this monitor' }
if ($feature.size -ne $a.size -or $feature.hash -ceq $a.hash) { throw 'calt did not independently change the rendered glyphs' }
if ($axis.size -ne $a.size -or $axis.ink -le 1.10 * $a.ink) { throw 'Explicit wght axis did not independently increase glyph ink' }

# Verify IntenseIsBold via unobscured rendered glyph-ink comparison on SGR 1;36 text in Cascadia Code.
# Mocha's cyan and brightCyan are both #94E2D5 (G=226 > 127), so None <-> Bright isolates IntenseIsBright
# with zero ink change while None -> Bold and Bright -> Both isolate IntenseIsBold via measurable ink gain.
$intenseMarker = '0123456789WWW'
$intenseFontFile = New-TemporaryFile
try {
    @{profiles=@{defaults=@{font=@{face='Cascadia Code'; weight=400; size=22}}}} |
        ConvertTo-Json -Depth 7 | Set-Content -LiteralPath $intenseFontFile -Encoding utf8
    $samples = @{}
    Invoke-SmokeFixture -FontArguments @("--wt-font=$($intenseFontFile.FullName)") -Test {
        if (!$state.activeAddress) { CommitTerminal $localWork t74 }
        CursorProbe $state.activeAddress "`e[?25l`e[2J`e[H`e[1;36;48;2;0;0;0m$intenseMarker`e[m" '' 'credit after intense bold specimen paint'
        $initialLive = WaitForTerminalText PaneHost $root $intenseMarker
        $originalPane = $initialLive.DocumentRange.GetEnclosingElement()

        foreach ($mode in 'None','Bold','Bright','Both') {
            $settings = OpenSettings
            SelectSettingsPage $settings Terminal
            [void](WaitForTerminalText TerminalPreviewSample $settings $previewLines)
            SelectIntenseTextStyle $settings $mode
            CloseSettings $settings
            $currentLive = WaitForTerminalText PaneHost $root $intenseMarker
            if (!$originalPane.Equals($currentLive.DocumentRange.GetEnclosingElement())) {
                throw "Switching Intense text style to $mode replaced the active TermControl"
            }
            $range = $currentLive.DocumentRange.FindText($intenseMarker, $false, $false)
            $entry = MeasureTextSpanInk $hwnd $range "intense=$mode" 'G'
            Write-Host "intense=$mode geometry=$($entry.size) ink=$($entry.ink) hash=$($entry.hash)"
            $samples[$mode] = $entry
        }
    } | Out-Host
    if ($samples.None.size -ne $samples.Bold.size -or $samples.None.size -ne $samples.Bright.size -or $samples.None.size -ne $samples.Both.size) {
        throw 'Intense text style unexpectedly altered specimen cell geometry'
    }
    if ($samples.None.ink -ne $samples.Bright.ink -or $samples.None.hash -cne $samples.Bright.hash) {
        throw "Expected None ($($samples.None.ink)) and Bright ($($samples.Bright.ink)) to render identical non-bold glyph ink on Mocha cyan"
    }
    if ($samples.Bold.ink -le 1.10 * $samples.None.ink) {
        throw "Switching None -> Bold did not measurably increase SGR 1 glyph ink (None=$($samples.None.ink), Bold=$($samples.Bold.ink))"
    }
    if ($samples.Both.ink -le 1.10 * $samples.Bright.ink) {
        throw "Switching Bright -> Both did not measurably increase SGR 1 glyph ink (Bright=$($samples.Bright.ink), Both=$($samples.Both.ink))"
    }
    if ($samples.Bold.ink -ne $samples.Both.ink -or $samples.Bold.hash -cne $samples.Both.hash) {
        throw "Expected Bold ($($samples.Bold.ink)) and Both ($($samples.Both.ink)) to render identical bold glyph ink on Mocha cyan"
    }
} finally { Remove-Item -LiteralPath $intenseFontFile -Force }
