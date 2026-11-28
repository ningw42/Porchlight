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
    $sample | Out-Host
    if ($renderers -ne 1) { throw "Expected one live terminal renderer after $switches switches; found $renderers." }
    return $sample
}

Invoke-SmokeFixture -Test {
    if (!$state.activeAddress) { CommitTerminal $localWork t74 }
    [void](CheckViewerResources 0)
    $samples = @(); $switches = 0
    foreach ($batch in 2,30,30) { # Warm both existing tabs before measuring two equal batches.
        for ($i = 0; $i -lt $batch; $i++) {
            $next = if ($state.activeAddress -ceq 't74') { 't76' } else { 't74' }
            CommitTerminal $localWork $next # Wait for the correct terminal's output, not just its selected header.
            $switches++
        }
        $samples += CheckViewerResources $switches
    }
    # Stopping threads alone can leave graphics devices alive. Flag sustained growth in BOTH
    # equal batches; a single high sample is normal before the driver/runtime releases resources.
    foreach ($metric in @{ PrivateWorkingMiB = 128; DedicatedGpuMiB = 256 }.GetEnumerator()) {
        $warm, $first, $last = $samples | ForEach-Object { $_.($metric.Key) }
        if ($null -ne $warm -and $null -ne $first -and $null -ne $last -and
            $first - $warm -gt $metric.Value -and $last - $first -gt $metric.Value) {
            throw "$($metric.Key) grew in both 30-switch batches: $warm -> $first -> $last"
        }
    }
}
