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
