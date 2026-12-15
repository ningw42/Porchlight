function EnsureScreenPixelHelpers {
    if ('PorchlightSmoke.ScreenPixels' -as [type]) { return }
    Add-Type -AssemblyName System.Drawing.Common,System.Windows.Forms
    Add-Type -Namespace PorchlightSmoke -Name ScreenPixels -MemberDefinition @'
[StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
[StructLayout(LayoutKind.Sequential)] public struct NativePoint { public int X, Y; }
[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
public struct MonitorInfoEx {
    public int Size;
    public Rect Monitor;
    public Rect Work;
    public uint Flags;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
}
public delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref Rect lprcMonitor, IntPtr dwData);

[DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
[DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
[DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hwnd, out Rect rect);
[DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr hwnd, ref NativePoint point);
[DllImport("user32.dll")] public static extern bool IsZoomed(IntPtr hwnd);
[DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
[DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfoEx info);
[DllImport("user32.dll")] public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);
[DllImport("shcore.dll")] public static extern int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);
[DllImport("user32.dll")] public static extern bool GetCursorPos(out System.Drawing.Point point);
[DllImport("user32.dll")] public static extern IntPtr WindowFromPhysicalPoint(System.Drawing.Point point);
[DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
[DllImport("user32.dll")] public static extern bool ScreenToClient(IntPtr hwnd, ref NativePoint point);
[DllImport("dwmapi.dll", PreserveSig = false)] public static extern void DwmFlush();

public static System.Collections.Generic.List<IntPtr> EnumerateMonitorHandles() {
    var list = new System.Collections.Generic.List<IntPtr>();
    EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr hdc, ref Rect rc, IntPtr data) => {
        list.Add(hMon);
        return true;
    }, IntPtr.Zero);
    return list;
}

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
    [pscustomobject]@{ X = $x; Y = $y; Left = $x; Top = $y; Right = $x + $w; Bottom = $y + $h; Width = $w; Height = $h }
}

function ConvertNativeRect($rect) {
    NewScreenRect $rect.Left $rect.Top ($rect.Right - $rect.Left) ($rect.Bottom - $rect.Top)
}

function ReadMonitorDetails([IntPtr]$hMonitor) {
    $info = New-Object PorchlightSmoke.ScreenPixels+MonitorInfoEx
    $info.Size = [Runtime.InteropServices.Marshal]::SizeOf($info)
    if (![PorchlightSmoke.ScreenPixels]::GetMonitorInfoW($hMonitor, [ref]$info)) {
        throw "Could not read monitor info for $hMonitor"
    }
    $dpiX = 0u; $dpiY = 0u
    if ([PorchlightSmoke.ScreenPixels]::GetDpiForMonitor($hMonitor, 0, [ref]$dpiX, [ref]$dpiY) -ne 0) {
        throw "Could not read monitor DPI for $($info.DeviceName)"
    }
    [pscustomobject]@{
        Handle = $hMonitor
        DeviceName = $info.DeviceName
        IsPrimary = ($info.Flags -band 1) -ne 0
        Dpi = [int]$dpiY
        ScalePct = [int][Math]::Round($dpiY * 100.0 / 96.0)
        Bounds = ConvertNativeRect $info.Monitor
        WorkArea = ConvertNativeRect $info.Work
    }
}

function GetDesktopMonitors {
    WithPerMonitorDpi {
        foreach ($hMon in [PorchlightSmoke.ScreenPixels]::EnumerateMonitorHandles()) {
            ReadMonitorDetails $hMon
        }
    }
}

function GetWindowFrameGeometry([IntPtr]$targetHwnd) {
    WithPerMonitorDpi {
        $winRect = New-Object PorchlightSmoke.ScreenPixels+Rect
        $clientSize = New-Object PorchlightSmoke.ScreenPixels+Rect
        $origin = New-Object PorchlightSmoke.ScreenPixels+NativePoint
        if (![PorchlightSmoke.ScreenPixels]::GetWindowRect($targetHwnd, [ref]$winRect) -or
            ![PorchlightSmoke.ScreenPixels]::GetClientRect($targetHwnd, [ref]$clientSize) -or
            ![PorchlightSmoke.ScreenPixels]::ClientToScreen($targetHwnd, [ref]$origin)) {
            throw "Could not read physical window/client bounds for $targetHwnd"
        }
        $window = ConvertNativeRect $winRect
        $client = NewScreenRect $origin.X $origin.Y $clientSize.Right $clientSize.Bottom
        $hMon = [PorchlightSmoke.ScreenPixels]::MonitorFromWindow($targetHwnd, 2)
        $mon = ReadMonitorDetails $hMon
        $winDpi = [int][PorchlightChrome]::GetDpiForWindow($targetHwnd)
        [pscustomobject]@{
            IsZoomed = [PorchlightSmoke.ScreenPixels]::IsZoomed($targetHwnd)
            WindowDpi = $winDpi
            MonitorDevice = $mon.DeviceName
            MonitorPrimary = $mon.IsPrimary
            MonitorDpi = $mon.Dpi
            MonitorScalePct = $mon.ScalePct
            WorkArea = $mon.WorkArea
            Window = $window
            Client = $client
            Insets = [pscustomobject]@{
                Left = $client.Left - $window.Left
                Top = $client.Top - $window.Top
                Right = $window.Right - $client.Right
                Bottom = $window.Bottom - $client.Bottom
            }
            TopGap = $client.Top - $mon.WorkArea.Top
            HeightDelta = $client.Height - $mon.WorkArea.Height
        }
    }
}

function FormatWindowFrameGeometry($geo) {
    "monitor=$($geo.MonitorDevice)($($geo.MonitorScalePct)%/$($geo.MonitorDpi)dpi,primary=$($geo.MonitorPrimary)) " +
    "winDpi=$($geo.WindowDpi) zoomed=$($geo.IsZoomed) " +
    "work=($($geo.WorkArea.Left),$($geo.WorkArea.Top),$($geo.WorkArea.Width)x$($geo.WorkArea.Height)) " +
    "window=($($geo.Window.Left),$($geo.Window.Top),$($geo.Window.Width)x$($geo.Window.Height)) " +
    "client=($($geo.Client.Left),$($geo.Client.Top),$($geo.Client.Width)x$($geo.Client.Height)) " +
    "insets=($($geo.Insets.Left),$($geo.Insets.Top),$($geo.Insets.Right),$($geo.Insets.Bottom)) " +
    "topGap=$($geo.TopGap) heightDelta=$($geo.HeightDelta)"
}

function AssertRestoredExtendedFrame([IntPtr]$targetHwnd, [int]$expectedDpi, $expectedGeo, [string]$stageLabel, [scriptblock]$CheckChrome) {
    $capture = @{ Last = '<none>' }
    try {
        return WaitFor "$stageLabel geometry at $expectedDpi DPI" {
            $geo = GetWindowFrameGeometry $targetHwnd
            $capture.Last = FormatWindowFrameGeometry $geo
            if ($geo.IsZoomed -or $geo.WindowDpi -ne $expectedDpi -or $geo.MonitorDpi -ne $expectedDpi) { return }
            if (![PorchlightChrome]::HasMaximizeBox($targetHwnd)) { return }
            if ($geo.Client.Top -ne $geo.Window.Top -or $geo.Insets.Left -le 0 -or $geo.Insets.Right -le 0 -or $geo.Insets.Bottom -le 0) { return }
            if ($expectedGeo -and ($geo.Window.Left -ne $expectedGeo.Window.Left -or $geo.Window.Top -ne $expectedGeo.Window.Top -or
                $geo.Window.Width -ne $expectedGeo.Window.Width -or $geo.Window.Height -ne $expectedGeo.Window.Height -or
                $geo.Client.Left -ne $expectedGeo.Client.Left -or $geo.Client.Top -ne $expectedGeo.Client.Top -or
                $geo.Client.Width -ne $expectedGeo.Client.Width -or $geo.Client.Height -ne $expectedGeo.Client.Height)) { return }
            if (!(& $CheckChrome)) { return }
            $geo
        }
    } catch {
        throw "$($_.Exception.Message) [$($capture.Last)]"
    }
}

function MoveRestoredWindowToMonitor([IntPtr]$targetHwnd, $monitor) {
    WithPerMonitorDpi {
        $geo = GetWindowFrameGeometry $targetHwnd
        $x = $monitor.WorkArea.Left + [Math]::Max(0, [int](($monitor.WorkArea.Width - $geo.Window.Width) / 2))
        $y = $monitor.WorkArea.Top + [Math]::Max(0, [int](($monitor.WorkArea.Height - $geo.Window.Height) / 2))
        # SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE: let WM_DPICHANGED scale the restored frame naturally.
        if (![PorchlightSmoke.ScreenPixels]::SetWindowPos($targetHwnd, [IntPtr]::Zero, $x, $y, 0, 0, 0x0015)) {
            throw "Could not move restored window to $($monitor.DeviceName)"
        }
    }
    WaitFor "window moved to $($monitor.DeviceName) ($($monitor.Dpi) DPI)" {
        $geo = GetWindowFrameGeometry $targetHwnd
        if (!$geo.IsZoomed -and $geo.MonitorDevice -ceq $monitor.DeviceName -and $geo.WindowDpi -eq $monitor.Dpi) { $geo }
    }
}

function SetRestoredWindowBounds([IntPtr]$targetHwnd, $bounds, [int]$expectedDpi) {
    WithPerMonitorDpi {
        # Move to the target monitor first so WM_DPICHANGED settles before applying exact physical bounds.
        if (![PorchlightSmoke.ScreenPixels]::SetWindowPos(
            $targetHwnd, [IntPtr]::Zero, $bounds.Left, $bounds.Top, 0, 0, 0x0015)) {
            throw 'Could not move window back to target monitor'
        }
    }
    [void](WaitFor "window DPI $expectedDpi before restoring exact bounds" {
        [int][PorchlightChrome]::GetDpiForWindow($targetHwnd) -eq $expectedDpi
    })
    WithPerMonitorDpi {
        if (![PorchlightSmoke.ScreenPixels]::SetWindowPos(
            $targetHwnd, [IntPtr]::Zero, $bounds.Left, $bounds.Top, $bounds.Width, $bounds.Height, 0x0014)) {
            throw 'Could not restore window bounds'
        }
    }
    WaitFor "restored window bounds ($($bounds.Left),$($bounds.Top),$($bounds.Width)x$($bounds.Height)) at $expectedDpi DPI" {
        $geo = GetWindowFrameGeometry $targetHwnd
        if (!$geo.IsZoomed -and $geo.WindowDpi -eq $expectedDpi -and
            $geo.Window.Left -eq $bounds.Left -and $geo.Window.Top -eq $bounds.Top -and
            $geo.Window.Width -eq $bounds.Width -and $geo.Window.Height -eq $bounds.Height) { $geo }
    }
}

function AssertMaximizedTopRowContinuous([IntPtr]$targetHwnd, [int]$spanLeft, [int]$spanRight, [int]$workTop, [string]$label) {
    EnsureScreenPixelHelpers
    if ([Windows.Forms.SystemInformation]::HighContrast) {
        Write-Host "Skipping $label top-row pixel continuity check: Windows High Contrast is active."
        return
    }
    $sampleW = [Math]::Min(32, $spanRight - $spanLeft)
    if ($sampleW -lt 8) { throw "Title-bar drag span too narrow for $label top-row sample ($spanLeft..$spanRight)" }
    $sampleX = $spanLeft
    WithPerMonitorDpi {
        $pt = [Drawing.Point]::Empty
        if ([PorchlightSmoke.ScreenPixels]::GetCursorPos([ref]$pt) -and
            $pt.Y -ge $workTop - 2 -and $pt.Y -le $workTop + 16 -and
            $pt.X -ge $sampleX - 4 -and $pt.X -le $sampleX + $sampleW + 4) {
            $altX = $spanRight - $sampleW
            if ($pt.X -lt $altX - 4 -or $pt.X -gt $altX + $sampleW + 4) { $sampleX = $altX }
        }
        if (![PorchlightSmoke.ScreenPixels]::SetWindowPos($targetHwnd, [intptr](-1), 0, 0, 0, 0, 0x0013)) {
            throw "Could not bring maximized window topmost for $label"
        }
    }
    $last = $null
    try {
        [void](WaitFor "$label top 2px row continuous with title-bar surface" {
            [PorchlightSmoke.ScreenPixels]::DwmFlush()
            $topRect = NewScreenRect $sampleX $workTop $sampleW 2
            $innerRect = NewScreenRect $sampleX ($workTop + 6) $sampleW 4
            $captureLuma = {
                param($rect)
                Invoke-OwnedScreenCapture $rect {
                    $occ = [IntPtr]::Zero; $bx = 0; $by = 0
                    if (![PorchlightSmoke.ScreenPixels]::VerifyRectAllPixelsOwned(
                        $targetHwnd, $rect.X, $rect.Y, $rect.Width, $rect.Height, [ref]$occ, [ref]$bx, [ref]$by)) {
                        "at ($bx,$by) by HWND $occ (expected $targetHwnd)"
                    }
                } {
                    param($bmp)
                    $bits = $bmp.LockBits([Drawing.Rectangle]::new(0, 0, $rect.Width, $rect.Height), [Drawing.Imaging.ImageLockMode]::ReadOnly, $bmp.PixelFormat)
                    $pixels = [int[]]::new($rect.Width * $rect.Height)
                    try { [Runtime.InteropServices.Marshal]::Copy($bits.Scan0, $pixels, 0, $pixels.Length) }
                    finally { $bmp.UnlockBits($bits) }
                    $med = 0.0; $min = 0.0; $max = 0.0
                    [PorchlightSmoke.ScreenPixels]::SummarizeLuma($pixels, [ref]$med, [ref]$min, [ref]$max)
                    [pscustomobject]@{ Owned = $true; Median = [Math]::Round($med, 1); Min = [Math]::Round($min, 1); Max = [Math]::Round($max, 1); Rect = $rect }
                }
            }
            $topSample = & $captureLuma $topRect
            $innerSample = & $captureLuma $innerRect
            $last = [pscustomobject]@{ Top = $topSample; Inner = $innerSample }
            $topSample.Owned -and $innerSample.Owned -and [Math]::Abs($topSample.Median - $innerSample.Median) -le 6.0
        })
    } catch {
        $detail = if ($last) { $last | ConvertTo-Json -Compress -Depth 4 } else { '<none>' }
        throw "$($_.Exception.Message) [last sample: $detail]"
    } finally {
        WithPerMonitorDpi {
            [void][PorchlightSmoke.ScreenPixels]::SetWindowPos($targetHwnd, [intptr](-2), 0, 0, 0, 0, 0x0013)
        }
    }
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
