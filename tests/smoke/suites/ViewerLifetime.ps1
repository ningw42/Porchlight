# Count the terminal renderer's own threads, not unrelated WinUI or GPU worker threads.
Add-Type @'
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
public static class ViewerRendererThreads {
    [DllImport("kernel32")] static extern SafeWaitHandle OpenThread(uint access, bool inherit, int id);
    [DllImport("kernel32")] static extern int GetThreadDescription(SafeWaitHandle thread, out IntPtr name);
    [DllImport("kernel32")] static extern IntPtr LocalFree(IntPtr ptr);
    public static int Count(Process viewer) {
        viewer.Refresh();
        int count = 0;
        foreach (ProcessThread thread in viewer.Threads) {
            using (thread)
            using (var handle = OpenThread(0x0800, false, thread.Id)) { // THREAD_QUERY_LIMITED_INFORMATION
                if (handle.IsInvalid || GetThreadDescription(handle, out var name) < 0) continue;
                try { if (Marshal.PtrToStringUni(name) == "Rendering Output Thread") ++count; }
                finally { LocalFree(name); }
            }
        }
        return count;
    }
}
'@

function CheckViewerResources($switches) {
    # Release UIA text ranges in this test runner; do not make a client-held COM reference
    # look like a leak in the viewer. Never request a collection in the measured process.
    [GC]::Collect(); [GC]::WaitForPendingFinalizers()
    # The fixture has one visible pane, no Settings preview. Allow async native cleanup to settle.
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $renderers = [ViewerRendererThreads]::Count($viewer)
        if ($renderers -eq 1) { break }
        Start-Sleep -Milliseconds 100
    } while ($clock.Elapsed.TotalSeconds -lt 3 -and !$viewer.HasExited)
    $proc = Get-CimInstance Win32_PerfFormattedData_PerfProc_Process -Filter "IDProcess = $($viewer.Id)"
    $gpu = Get-CimInstance Win32_PerfFormattedData_GPUPerformanceCounters_GPUProcessMemory -ErrorAction SilentlyContinue |
        Where-Object Name -like "pid_$($viewer.Id)_*"
    $sample = [pscustomobject]@{ Switches=$switches; Renderers=$renderers; PrivateWorkingMiB=[math]::Round($proc.WorkingSetPrivate / 1MB, 1)
        DedicatedGpuMiB=if ($gpu) { [math]::Round(($gpu | Measure-Object DedicatedUsage -Sum).Sum / 1MB, 1) } }
    Write-Host ('switches={0} renderers={1} private-MiB={2} dedicated-GPU-MiB={3}' -f
        $sample.Switches,$sample.Renderers,$sample.PrivateWorkingMiB,$sample.DedicatedGpuMiB)
    if ($renderers -ne 1) { throw "Expected one live terminal renderer after $switches switches; found $renderers." }
    return $sample
}

Invoke-SmokeFixture -Test {
    if (!$state.activeAddress) { CommitTerminal $localWork t74 }
    [void](CheckViewerResources 0)
    $samples = @(); $switches = 0
    foreach ($batch in (@(2) + @(30) * $ViewerLifetimeBatches)) { # Warm both tabs, then compare equal batches.
        $repaints = for ($i = 0; $i -lt $batch; $i++) {
            $next = if ($state.activeAddress -ceq 't74') { 't76' } else { 't74' }
            $timer = [Diagnostics.Stopwatch]::StartNew()
            CommitTerminal $localWork $next # Wait for the correct terminal's output, not just its selected header.
            $timer.Elapsed.TotalMilliseconds
            $switches++
        }
        if ($batch -eq 30) {
            $sorted = @($repaints | Sort-Object); $median = ($sorted[14] + $sorted[15]) / 2
            Write-Host ('Switch-to-verified-repaint (including UIA polling): median={0:N0} ms, p95={1:N0} ms' -f $median,$sorted[28])
        }
        $samples += CheckViewerResources $switches
    }
    # Stopping threads alone can leave graphics devices alive. Flag sustained growth in BOTH
    # equal batches; a single high sample is normal before the driver/runtime releases resources.
    foreach ($metric in @{ PrivateWorkingMiB = 128; DedicatedGpuMiB = 256 }.GetEnumerator()) {
        $v = @($samples | ForEach-Object { $_.($metric.Key) })
        if ($v -contains $null) { continue } # This adapter doesn't report the GPU counter.
        if ($v[1] - $v[0] -gt $metric.Value -and $v[2] - $v[1] -gt $metric.Value) {
            throw "$($metric.Key) grew in both initial 30-switch batches: $($v[0..2] -join ' -> ')"
        }
        # For long soaks compare sustained levels, not a single driver-cache spike.
        if ($v.Count -ge 7 -and [Math]::Min($v[-1], $v[-2]) - [Math]::Max($v[1], $v[2]) -gt 2 * $metric.Value) {
            throw "$($metric.Key) did not settle in the long soak: $($v -join ' -> ')"
        }
    }
}
