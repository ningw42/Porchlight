# The SidebarPixels suite supplies a wide, fully painted synthetic terminal.
param($Hwnd, $Frame, $Toggle, $State, [switch]$Instant, $Baseline)
$ErrorActionPreference = 'Stop'
$arm = if ($Instant) { 'Instant' } else { 'Animated' }
Add-Type -AssemblyName System.Drawing.Common,System.Windows.Forms
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class FixturePixels {
    [DllImport("user32")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("gdi32", CharSet=CharSet.Unicode)] static extern IntPtr CreateDC(string driver, string device, IntPtr output, IntPtr data);
    [DllImport("gdi32")] static extern int GetDeviceCaps(IntPtr dc, int index);
    [DllImport("gdi32")] static extern bool DeleteDC(IntPtr dc);
    public static int RefreshHz(string display) {
        var dc = CreateDC("DISPLAY", display, IntPtr.Zero, IntPtr.Zero);
        if (dc == IntPtr.Zero) return 0;
        try { return GetDeviceCaps(dc, 116); } finally { DeleteDC(dc); } // VREFRESH
    }
}
'@
$oldDpi = [FixturePixels]::SetThreadDpiAwarenessContext([intptr](-4)) # UIA returns physical screen coordinates.
try {
    if (![FixturePixels]::SetWindowPos($Hwnd, [intptr](-1), 0,0,0,0, 0x13)) { throw 'Cannot show fixture for pixel sampling' }
    $screen = [Windows.Forms.Screen]::FromHandle($Hwnd); $hz = [FixturePixels]::RefreshHz($screen.DeviceName)
    if ($hz -le 1) { throw 'Cannot measure a one-frame budget without the fixture display refresh rate' }
    $frameMs = 1000.0 / $hz
    # Capture adjacent scanlines in one frame: the blank end of the banner row for the
    # painted pane edge, and the next row for VT markers. Neither needs a right gutter.
    $grid = $State.roots[$State.activeAddress]
    $text = WaitForTerminalText PaneHost $Frame "Fixture $($State.activeAddress)"
    $banner = $text.DocumentRange.FindText('Fixture', $false, $false).GetBoundingRectangles()[0]
    $r = $Frame.Current.BoundingRectangle; $x = [int]$r.Left; $y = [int]$banner.Bottom - 1
    $rect = [Drawing.Rectangle]::new(0, 0, [int]$r.Width, 2)
    if (!$screen.Bounds.Contains([Drawing.Rectangle]::new([Drawing.Point]::new($x,$y), $rect.Size))) { throw 'Keep the fixture scanlines on one monitor' }
    $scanlines = [Drawing.Bitmap]::new($rect.Width, $rect.Height, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [Drawing.Graphics]::FromImage($scanlines); $pixels = [int[]]::new($rect.Width)
    # The geometry check allows 1 physical pixel of drift; the outermost pixel can be window chrome.
    $edgeX = $rect.Width - 2
    function Sample {
        # Sample only the topmost fixture; never save an image or inspect a user's terminal.
        $g.CopyFromScreen($x, $y, 0, 0, $rect.Size)
        $bits = $scanlines.LockBits($rect, [Drawing.Imaging.ImageLockMode]::ReadOnly, $scanlines.PixelFormat)
        try {
            $edgeColor = [Runtime.InteropServices.Marshal]::ReadInt32($bits.Scan0, 4 * $edgeX)
            [Runtime.InteropServices.Marshal]::Copy([IntPtr]::Add($bits.Scan0, $bits.Stride), $pixels, 0, $pixels.Length)
        }
        finally { $scanlines.UnlockBits($bits) }
        [pscustomobject]@{
            Left = [array]::IndexOf($pixels, [Drawing.Color]::Cyan.ToArgb()); Body = [array]::IndexOf($pixels, [Drawing.Color]::Magenta.ToArgb())
            Last = [Math]::Max([array]::LastIndexOf($pixels, [Drawing.Color]::Magenta.ToArgb()),
                [Math]::Max([array]::LastIndexOf($pixels, [Drawing.Color]::Yellow.ToArgb()), [array]::LastIndexOf($pixels, [Drawing.Color]::Lime.ToArgb())))
            Wide = [array]::IndexOf($pixels, [Drawing.Color]::Yellow.ToArgb()); Narrow = [array]::IndexOf($pixels, [Drawing.Color]::Lime.ToArgb())
            EdgeColor = $edgeColor
        }
    }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do { $wide = Sample } while (($wide.Left -lt 0 -or $wide.Wide -lt 0) -and $clock.ElapsedMilliseconds -lt 1000)
    if ($wide.Left -lt 0 -or $wide.Body -le $wide.Left -or $wide.Wide -le $wide.Body -or $wide.Last -le $wide.Wide) {
        throw 'Fixture colors are not visible before the sidebar pixel check'
    }
    $wideCols = $grid.columns; $cellWidth = ($wide.Body - $wide.Left) / 2
    if ([Math]::Abs(($wide.Last - $wide.Wide + 1) - 3 * $cellWidth) -gt 1) { throw 'Wide repaint marker is not at the trailing columns' }

    if (!$Instant) {
        # Keep the original expansion check: no remote repaint on shrink can hide a swap-chain flash.
        $Toggle.Toggle(); $clock.Restart(); $maxDrift = 0; $missing = 0
        do {
            $s = Sample
            if ($s.Left -lt 0 -or $s.Body - $s.Left -ne 2 * $cellWidth) { $missing++ }
            $maxDrift = [Math]::Max($maxDrift, [Math]::Abs($s.Last - $wide.Last))
        } while ($clock.ElapsedMilliseconds -lt 500)
        if ($missing -or $maxDrift -gt $cellWidth -or $s.Left -le $wide.Left) {
            throw "Expansion lost the leading cells in $missing samples; last painted column drifted up to $maxDrift px (cell: $cellWidth px)"
        }
        ToggleSidebarWithViewer # Back to wide, settled and repainted, as in the instant arm.
    }

    foreach ($delay in 0,40,80,160) {
        $State.repaintDelayMs = $delay; $sawSlide = $false
        $times = for ($i = 0; $i -le 10; $i++) {
            # Start every measurement with a visibly fresh narrow frame, not last trial's yellow marker.
            $resizes = $grid.resizeCount; $Toggle.Toggle(); $clock.Restart()
            do {
                $s = Sample
                $narrowReady = $s.Narrow -ge 0 -and [Math]::Abs($s.Narrow - $wide.Wide) -le $cellWidth -and $s.Wide -lt 0
            } while (!$narrowReady -and $clock.ElapsedMilliseconds -lt 2000)
            $narrowCols = $grid.columns; $left = $Frame.Current.BoundingRectangle.Left
            if (!$narrowReady -or $left -le $r.Left -or $narrowCols -ge $wideCols -or $grid.resizeCount -ne $resizes + 1) {
                throw "Expected one narrow repaint before collapse ($delay ms, trial $i); marker $($s.Narrow), cols $narrowCols, resizes $($grid.resizeCount - $resizes)"
            }
            $settled = $null; $clock.Restart(); $Toggle.Toggle() # Include dispatch and delivery of the resize in both arms.
            do {
                $s = Sample; $ms = $clock.Elapsed.TotalMilliseconds
                $bounds = $Frame.Current.BoundingRectangle
                if ($s.EdgeColor -ne $wide.EdgeColor) {
                    throw ('{0} collapse at ({1},{2}): expected #{3:X8}, actual #{4:X8}; right edge moved {5} px, last painted column at {6} ({7} ms repaint, trial {8})' -f
                        $arm,($x + $edgeX),$y,$wide.EdgeColor,$s.EdgeColor,($bounds.Right - $r.Right),$s.Last,$delay,$i)
                }
                if ([Math]::Abs($bounds.Right - $r.Right) -gt 1) { throw "$arm collapse moved the terminal area right edge: $r -> $bounds ($delay ms repaint, trial $i)" }
                if ($bounds.Left -gt $r.Left + 1 -and $bounds.Left -lt $left - 1) { $sawSlide = $true }
                if ($s.Wide -eq $wide.Wide -and $s.Last -eq $wide.Last) {
                    if ($null -eq $settled) { $settled = $ms }
                } else { $settled = $null } # A stale/blank right side before repaint is allowed. A later flash resets the clock.
            } while ($ms -lt 2000 -and ($ms -lt 350 -or $null -eq $settled -or $ms - $settled -lt 2 * $frameMs))
            if ($null -eq $settled -or $ms - $settled -lt 2 * $frameMs -or $bounds.Left -ne $r.Left -or
                $grid.columns -ne $wideCols -or $grid.resizeCount -ne $resizes + 2) {
                throw "Collapse did not settle at the original wide grid with one resize ($delay ms, trial $i)"
            }
            if ($settled -lt $delay) { throw "Counted a stale frame as repainted at $settled ms, before the $delay ms delay" }
            if ($i -gt 0) { $settled } # Discard a warm-up pair per delay; compare medians, not an isolated scheduling hiccup.
        }
        if ($sawSlide -eq $Instant.IsPresent) { throw "Expected distinct instant/animated arms (instant=$Instant, saw slide=$sawSlide). Enable Windows animation effects for the A/B." }
        $sorted = @($times | Sort-Object); $median = ($sorted[4] + $sorted[5]) / 2
        if ($Instant) {
            [pscustomobject]@{ Delay=$delay; Median=$median; Hz=$hz; Display=$screen.DeviceName; Cell=$cellWidth; Narrow=$narrowCols; Wide=$wideCols }
        } else {
            $ref = @($Baseline | Where-Object Delay -eq $delay)
            if ($ref.Count -ne 1 -or $ref[0].Hz -ne $hz -or $ref[0].Display -ne $screen.DeviceName -or $ref[0].Cell -ne $cellWidth -or
                $ref[0].Wide -ne $wideCols -or $ref[0].Narrow -ne $narrowCols) { throw "Incomparable instant reference for $delay ms repaint delay" }
            $delta = $median - $ref[0].Median
            $report = 'Collapse +{0} ms repaint: instant {1:n1} ms, animated {2:n1} ms (10-trial medians); delta {3:n1} ms, one frame {4:n1} ms' -f $delay,$ref[0].Median,$median,$delta,$frameMs
            if ($delta -gt $frameMs) { throw $report }; Write-Host $report
        }
    }
    # Negative control: expose the frame at the exact pixel used for the collapse check.
    ToggleSidebarWithViewer
    SelectSpace core-local Archive @{}
    $Toggle.Toggle()
    [void](WaitFor 'empty terminal area distinguishable from the painted pane edge' {
        if ($Frame.Current.BoundingRectangle -ne $r) { return }
        $empty = Sample
        $empty.Body -lt 0 -and $empty.EdgeColor -ne $wide.EdgeColor
    })
} finally {
    $State.repaintDelayMs = $null
    if ($g) { $g.Dispose() }; if ($scanlines) { $scanlines.Dispose() }
    [void][FixturePixels]::SetWindowPos($Hwnd, [intptr](-2), 0,0,0,0, 0x13)
    [void][FixturePixels]::SetThreadDpiAwarenessContext($oldDpi)
}
