function EnsureScreenPixelHelpers {
    if ('PorchlightSmoke.ScreenPixels' -as [type]) { return }
    Add-Type -AssemblyName System.Drawing.Common,System.Windows.Forms
    Add-Type -Namespace PorchlightSmoke -Name ScreenPixels -MemberDefinition @'
[StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
[StructLayout(LayoutKind.Sequential)] public struct NativePoint { public int X, Y; }

[DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
[DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
[DllImport("user32.dll")] public static extern bool GetCursorPos(out System.Drawing.Point point);
[DllImport("user32.dll")] public static extern IntPtr WindowFromPhysicalPoint(System.Drawing.Point point);
[DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
[DllImport("user32.dll")] public static extern bool ScreenToClient(IntPtr hwnd, ref NativePoint point);
[DllImport("dwmapi.dll", PreserveSig = false)] public static extern void DwmFlush();

static bool CheckPointOwned(IntPtr ownerHwnd, int px, int py, out IntPtr occluder, out int badX, out int badY) {
    var root = GetAncestor(WindowFromPhysicalPoint(new System.Drawing.Point(px, py)), 2);
    if (root != ownerHwnd) { occluder = root; badX = px; badY = py; return false; }
    occluder = IntPtr.Zero; badX = 0; badY = 0;
    return true;
}

public static bool VerifyScanlinesOwned(IntPtr ownerHwnd, int x, int y, int[] ys, int xStart, int xEnd, int refX, out IntPtr occluder, out int badX, out int badY) {
    foreach (int py in ys) {
        if (refX >= 0 && !CheckPointOwned(ownerHwnd, x + refX, y + py, out occluder, out badX, out badY)) return false;
        for (int px = xStart; px < xEnd; px++) {
            if (!CheckPointOwned(ownerHwnd, x + px, y + py, out occluder, out badX, out badY)) return false;
        }
    }
    occluder = IntPtr.Zero; badX = 0; badY = 0;
    return true;
}

public static bool VerifyRectAllPixelsOwned(IntPtr ownerHwnd, int x, int y, int w, int h, out IntPtr occluder, out int badX, out int badY) {
    for (int dy = 0; dy < h; dy++) {
        int py = y + dy;
        for (int dx = 0; dx < w; dx++) {
            if (!CheckPointOwned(ownerHwnd, x + dx, py, out occluder, out badX, out badY)) return false;
        }
    }
    occluder = IntPtr.Zero; badX = 0; badY = 0;
    return true;
}

[DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
[DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
[DllImport("gdi32.dll")] static extern int GetPixel(IntPtr dc, int x, int y);

// Sample through UIA's blocking Select call, not just after it returns. Never store a screen image.
public static System.Threading.Tasks.Task<int> WatchSwitch(IntPtr owner, int x, int y, int from, int to) {
    var started = new System.Threading.Tasks.TaskCompletionSource<bool>();
    var watch = System.Threading.Tasks.Task.Run(() => {
        var dpi = SetThreadDpiAwarenessContext((IntPtr)(-4));
        var dc = GetDC(IntPtr.Zero);
        try {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            int samples = 0, settled = 0;
            while (clock.ElapsedMilliseconds < 3000) {
                if (!CheckPointOwned(owner, x, y, out _, out _, out _)) throw new InvalidOperationException("Pane occluded");
                int bgr = GetPixel(dc, x, y);
                if (!CheckPointOwned(owner, x, y, out _, out _, out _)) throw new InvalidOperationException("Pane occluded");
                int rgb = (bgr & 255) << 16 | (bgr & 0xff00) | (bgr >> 16 & 255);
                if (samples == 0 && rgb != from) continue; // Let the cold paint settle before selecting.
                if (rgb == to) ++settled;
                else if (rgb != from || settled > 0) throw new InvalidOperationException($"Unexpected frame #{rgb:X6} switching #{from:X6} to #{to:X6}");
                ++samples;
                started.TrySetResult(true);
                if (settled >= 5) return samples;
            }
            throw new TimeoutException($"Missing switch #{from:X6} to #{to:X6} ({samples} samples)");
        } finally { started.TrySetResult(false); ReleaseDC(IntPtr.Zero, dc); SetThreadDpiAwarenessContext(dpi); }
    });
    if (!started.Task.Result) watch.GetAwaiter().GetResult();
    return watch;
}

public static void SummarizeLuma(int[] pixels, out double median, out double min, out double max) {
    var luma = new double[pixels.Length];
    for (int i = 0; i < pixels.Length; i++) {
        int argb = pixels[i];
        int r = (argb >> 16) & 0xFF;
        int g = (argb >> 8) & 0xFF;
        int b = argb & 0xFF;
        luma[i] = 0.2126 * r + 0.7152 * g + 0.0722 * b;
    }
    Array.Sort(luma);
    min = luma[0];
    max = luma[luma.Length - 1];
    median = luma[luma.Length / 2];
}
'@
}

function NewScreenRect([int]$x, [int]$y, [int]$w, [int]$h) {
    EnsureScreenPixelHelpers
    [Drawing.Rectangle]::new($x, $y, $w, $h)
}

function WaitForHover($bounds, $description) {
    EnsureScreenPixelHelpers
    Write-Host "Hover $description without clicking."
    [void](WaitFor "pointer over $description" {
        $pt = [Drawing.Point]::Empty
        [PorchlightSmoke.ScreenPixels]::GetCursorPos([ref]$pt) -and $bounds.Contains($pt.X, $pt.Y)
    })
}

function WithPerMonitorDpi([scriptblock]$Action) {
    EnsureScreenPixelHelpers
    $oldDpi = [PorchlightSmoke.ScreenPixels]::SetThreadDpiAwarenessContext([intptr](-4))
    try { & $Action }
    finally { [void][PorchlightSmoke.ScreenPixels]::SetThreadDpiAwarenessContext($oldDpi) }
}

function SaveWindowRect([IntPtr]$targetHwnd) {
    WithPerMonitorDpi {
        $rect = New-Object PorchlightSmoke.ScreenPixels+Rect
        if (![PorchlightSmoke.ScreenPixels]::GetWindowRect($targetHwnd, [ref]$rect)) {
            throw 'Could not read window bounds'
        }
        NewScreenRect $rect.Left $rect.Top ($rect.Right - $rect.Left) ($rect.Bottom - $rect.Top)
    }
}

function RestoreWindowNotTopMost([IntPtr]$targetHwnd, [Parameter(Mandatory)]$originalRect) {
    WithPerMonitorDpi {
        [void][PorchlightSmoke.ScreenPixels]::SetWindowPos(
            $targetHwnd, [intptr](-2),
            [int][Math]::Round($originalRect.X), [int][Math]::Round($originalRect.Y),
            [int][Math]::Round($originalRect.Width), [int][Math]::Round($originalRect.Height),
            0x0010)
    }
}

# Pre/post HWND ownership verification around a transient in-memory CopyFromScreen (never saved to disk).
function Invoke-OwnedScreenCapture([Parameter(Mandatory)]$rect, [Parameter(Mandatory)][scriptblock]$VerifyOwned, [Parameter(Mandatory)][scriptblock]$Analyze) {
    WithPerMonitorDpi {
        $reason = & $VerifyOwned
        if ($reason) {
            return [pscustomobject]@{ Owned = $false; Reason = "occluded before capture $reason"; Rect = $rect }
        }
        $bmp = [Drawing.Bitmap]::new($rect.Width, $rect.Height, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $g = [Drawing.Graphics]::FromImage($bmp)
        try {
            $g.CopyFromScreen($rect.X, $rect.Y, 0, 0, [Drawing.Size]::new($rect.Width, $rect.Height))
            $reason = & $VerifyOwned
            if ($reason) {
                return [pscustomobject]@{ Owned = $false; Reason = "occluded during capture $reason"; Rect = $rect }
            }
            & $Analyze $bmp
        } finally { $g.Dispose(); $bmp.Dispose() }
    }
}

function CaptureRectGlyphMask([IntPtr]$ownerHwnd, [Parameter(Mandatory)]$rect, [ValidateSet('R','G')][string]$channel = 'R') {
    Invoke-OwnedScreenCapture $rect {
        $occ = [IntPtr]::Zero; $bx = 0; $by = 0
        if (![PorchlightSmoke.ScreenPixels]::VerifyRectAllPixelsOwned(
            $ownerHwnd, $rect.X, $rect.Y, $rect.Width, $rect.Height, [ref]$occ, [ref]$bx, [ref]$by)) {
            "at ($bx,$by) by HWND $occ (expected $ownerHwnd)"
        }
    } {
        param($bmp)
        $w = $rect.Width; $h = $rect.Height
        $mask = [byte[]]::new($w * $h); $ink = 0
        for ($j = 0; $j -lt $h; $j++) {
            for ($i = 0; $i -lt $w; $i++) {
                $px = $bmp.GetPixel($i, $j)
                $val = if ($channel -eq 'G') { $px.G } else { $px.R }
                if ($val -gt 127) { $mask[$j * $w + $i] = 1; $ink++ }
            }
        }
        [pscustomobject]@{
            Owned = $true
            Reason = ''
            Ink = $ink
            MaskLength = $mask.Length
            Hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($mask))
            Size = "$w x $h"
            Rect = $rect
        }
    }
}
