using namespace System.Windows.Automation
. "$PSScriptRoot/../fixture/SettingsWindow.ps1"
Add-Type -AssemblyName System.Drawing.Common
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class FontProofWindow {
    [DllImport("user32")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpi);
    [DllImport("user32")] public static extern bool SetWindowPos(IntPtr hwnd,IntPtr after,int x,int y,int w,int h,uint flags);
    [DllImport("user32")] static extern IntPtr WindowFromPoint(System.Drawing.Point point);
    [DllImport("user32")] static extern IntPtr GetAncestor(IntPtr hwnd,uint kind);
    public static bool Owns(IntPtr hwnd,int x,int y) => GetAncestor(WindowFromPoint(new System.Drawing.Point(x,y)),2)==hwnd;
}
'@ -ReferencedAssemblies System.Drawing.Primitives

# Compare one row of **fixture text**, not a picker chip, UIA font name or cached settings.
# Test each option independently and bracket all runs with the same rendered reference.
$marker = 'i=>j!=k->lWWW'
function FontPixels([int]$calt, [int]$wght) {
    $settingsFile = New-TemporaryFile
    try {
        @{profiles=@{defaults=@{font=@{face='Cascadia Code'; weight=400; size=22; features=@{calt=$calt}; axes=@{wght=$wght}}}}} |
            ConvertTo-Json -Depth 7 | Set-Content -LiteralPath $settingsFile -Encoding utf8
        $sample = @{}
        Invoke-SmokeFixture -FontArguments @("--wt-font=$($settingsFile.FullName)") -Test {
            if (!$state.activeAddress) { CommitTerminal $localWork t74 } # Browse startup has no active pane.
            $done = [Threading.Tasks.TaskCompletionSource[bool]]::new()
            $state.cursorProbe = @{address=$state.activeAddress;query="`e[?25l`e[2J`e[H`e[38;2;255;255;255;48;2;0;0;0m$marker";expected='';done=$done}
            $state.catalogEdit.SetResult('cursor-probe'); [void](WaitFor 'credit after specimen paint' { $done.Task.IsCompletedSuccessfully })
            $range = (WaitForTerminalText PaneHost $root $marker).DocumentRange.FindText($marker,$false,$false)
            if ($range.GetAttributeValue([TextPattern]::FontNameAttribute) -notlike '*Cascadia Code*') { throw 'Cascadia Code was not selected' }
            $rects = $range.GetBoundingRectangles(); if($rects.Count -ne 1){throw "Specimen rectangles: count=$($rects.Count), values=$($rects -join ';'), host=$((FindId PaneHost).Current.BoundingRectangle)"}; $r=$rects[0]
            $x=[int][Math]::Round($r.X); $y=[int][Math]::Round($r.Y); $width=[int][Math]::Round($r.Width); $height=[int][Math]::Round($r.Height)
            $dpi=[FontProofWindow]::SetThreadDpiAwarenessContext([intptr](-4))
            try {
                if(![FontProofWindow]::SetWindowPos($hwnd,[intptr](-1),0,0,0,0,0x13)){throw 'Cannot expose fixture'}
                $bitmap=[Drawing.Bitmap]::new($width,$height); $g=[Drawing.Graphics]::FromImage($bitmap)
                try {
                    [void](WaitFor 'three stable, nonblank glyph masks' {
                        if(![FontProofWindow]::Owns($hwnd,$x,$y) -or ![FontProofWindow]::Owns($hwnd,$x+$width-1,$y+$height-1)){throw 'Specimen covered by another window'}
                        $g.CopyFromScreen($x,$y,0,0,$bitmap.Size)
                        $mask=[byte[]]::new($width*$height); $ink=0
                        for($j=0;$j -lt $height;$j++){for($i=0;$i -lt $width;$i++){ if($bitmap.GetPixel($i,$j).R -gt 127){$mask[$j*$width+$i]=1;$ink++} }}
                        $hash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($mask))
                        if($sample.hash -ceq $hash){$sample.stable++}else{$sample.stable=1}
                        $sample.hash=$hash; $sample.ink=$ink; $sample.size="$width x $height"
                        $ink -gt 50 -and $ink -lt $mask.Length/2 -and $sample.stable -ge 3
                    })
                } finally { if($g){$g.Dispose()}; if($bitmap){$bitmap.Dispose()} }
            } finally { [void][FontProofWindow]::SetWindowPos($hwnd,[intptr](-2),0,0,0,0,0x13); [void][FontProofWindow]::SetThreadDpiAwarenessContext($dpi) }
        } | Out-Host
        Write-Host "calt=$calt wght=$wght geometry=$($sample.size) ink=$($sample.ink) hash=$($sample.hash)"
        return $sample
    } finally { Remove-Item -LiteralPath $settingsFile -Force }
}
$a=FontPixels 0 300; $feature=FontPixels 1 300; $axis=FontPixels 0 800; $again=FontPixels 0 300
if($again.hash -cne $a.hash -or $again.size -ne $a.size){throw 'Reference glyphs are not repeatable on this monitor'}
if($feature.size -ne $a.size -or $feature.hash -ceq $a.hash){throw 'calt did not independently change the rendered glyphs'}
if($axis.size -ne $a.size -or $axis.ink -le 1.10*$a.ink){throw 'Explicit wght axis did not independently increase glyph ink'}

# Verify IntenseIsBold via unobscured rendered glyph-ink comparison on SGR 1;36 text in Cascadia Code.
# Mocha's cyan and brightCyan are both #94E2D5 (R=148 > 127), so None <-> Bright isolates IntenseIsBright
# with zero ink change while None -> Bold and Bright -> Both isolate IntenseIsBold via measurable ink gain.
$intenseMarker = '0123456789WWW'
$intenseFontFile = New-TemporaryFile
try {
    @{profiles=@{defaults=@{font=@{face='Cascadia Code'; weight=400; size=22}}}} |
        ConvertTo-Json -Depth 7 | Set-Content -LiteralPath $intenseFontFile -Encoding utf8
    $samples = @{}
    Invoke-SmokeFixture -FontArguments @("--wt-font=$($intenseFontFile.FullName)") -Test {
        if (!$state.activeAddress) { CommitTerminal $localWork t74 }
        $done = [Threading.Tasks.TaskCompletionSource[bool]]::new()
        $state.cursorProbe = @{address=$state.activeAddress;query="`e[?25l`e[2J`e[H`e[1;36;48;2;0;0;0m$intenseMarker`e[m";expected='';done=$done}
        $state.catalogEdit.SetResult('cursor-probe'); [void](WaitFor 'credit after intense bold specimen paint' { $done.Task.IsCompletedSuccessfully })
        $live = WaitForTerminalText PaneHost $root $intenseMarker
        $originalPane = $live.DocumentRange.GetEnclosingElement()

        function MeasureIntenseInk([string]$mode) {
            $settings = OpenSettings
            SelectSettingsPage $settings Terminal
            [void](WaitForTerminalText TerminalPreviewSample $settings $previewLines)
            SelectIntenseTextStyle $settings $mode
            CloseSettings $settings
            if (!$originalPane.Equals($live.DocumentRange.GetEnclosingElement())) {
                throw "Switching Intense text style to $mode replaced the active TermControl"
            }
            $range = $live.DocumentRange.FindText($intenseMarker, $false, $false)
            if ($range.GetAttributeValue([TextPattern]::FontNameAttribute) -notlike '*Cascadia Code*') { throw 'Cascadia Code was not selected for intense bold check' }
            $rects = $range.GetBoundingRectangles(); if ($rects.Count -ne 1) { throw "Intense specimen rectangles: count=$($rects.Count)" }; $r = $rects[0]
            $x = [int][Math]::Round($r.X); $y = [int][Math]::Round($r.Y); $width = [int][Math]::Round($r.Width); $height = [int][Math]::Round($r.Height)
            $entry = @{ stable = 0 }
            $dpi = [FontProofWindow]::SetThreadDpiAwarenessContext([intptr](-4))
            try {
                if (![FontProofWindow]::SetWindowPos($hwnd, [intptr](-1), 0, 0, 0, 0, 0x13)) { throw 'Cannot expose fixture for intense bold check' }
                $bitmap = [Drawing.Bitmap]::new($width, $height); $g = [Drawing.Graphics]::FromImage($bitmap)
                try {
                    [void](WaitFor "three stable intense glyph masks for $mode" {
                        if (![FontProofWindow]::Owns($hwnd, $x, $y) -or ![FontProofWindow]::Owns($hwnd, $x + $width - 1, $y + $height - 1)) {
                            throw "Intense specimen covered by another window during $mode"
                        }
                        $g.CopyFromScreen($x, $y, 0, 0, $bitmap.Size)
                        $mask = [byte[]]::new($width * $height); $ink = 0
                        for ($j = 0; $j -lt $height; $j++) {
                            for ($i = 0; $i -lt $width; $i++) {
                                if ($bitmap.GetPixel($i, $j).G -gt 127) { $mask[$j * $width + $i] = 1; $ink++ }
                            }
                        }
                        $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($mask))
                        if ($entry.hash -ceq $hash) { $entry.stable++ } else { $entry.stable = 1 }
                        $entry.hash = $hash; $entry.ink = $ink; $entry.size = "$width x $height"
                        $ink -gt 50 -and $ink -lt $mask.Length / 2 -and $entry.stable -ge 3
                    })
                } finally { if ($g) { $g.Dispose() }; if ($bitmap) { $bitmap.Dispose() } }
            } finally {
                [void][FontProofWindow]::SetWindowPos($hwnd, [intptr](-2), 0, 0, 0, 0, 0x13)
                [void][FontProofWindow]::SetThreadDpiAwarenessContext($dpi)
            }
            Write-Host "intense=$mode geometry=$($entry.size) ink=$($entry.ink) hash=$($entry.hash)"
            return $entry
        }

        foreach ($mode in 'None','Bold','Bright','Both') {
            $samples[$mode] = MeasureIntenseInk $mode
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
