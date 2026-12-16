. "$PSScriptRoot/../fixture/ViewerRendererThreads.ps1"

function CheckViewerResources($switches, $expected) {
    # Release UIA text ranges in this test runner; do not make a client-held COM reference
    # look like a leak in the viewer. Never request a collection in the measured process.
    [GC]::Collect(); [GC]::WaitForPendingFinalizers()
    # The fixture has one visible pane, no Settings preview. Allow async native cleanup to settle.
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $renderers = [ViewerRendererThreads]::Count($viewer)
        if ($renderers -eq $expected) { break }
        Start-Sleep -Milliseconds 100
    } while ($clock.Elapsed.TotalSeconds -lt 3 -and !$viewer.HasExited)
    $proc = Get-CimInstance Win32_PerfFormattedData_PerfProc_Process -Filter "IDProcess = $($viewer.Id)"
    $gpu = Get-CimInstance Win32_PerfFormattedData_GPUPerformanceCounters_GPUProcessMemory -ErrorAction SilentlyContinue |
        Where-Object Name -like "pid_$($viewer.Id)_*"
    $sample = [pscustomobject]@{ Switches=$switches; Renderers=$renderers; PrivateWorkingMiB=[math]::Round($proc.WorkingSetPrivate / 1MB, 1)
        DedicatedGpuMiB=if ($gpu) { [math]::Round(($gpu | Measure-Object DedicatedUsage -Sum).Sum / 1MB, 1) } }
    Write-Host ('switches={0} renderers={1} private-MiB={2} dedicated-GPU-MiB={3}' -f
        $sample.Switches,$sample.Renderers,$sample.PrivateWorkingMiB,$sample.DedicatedGpuMiB)
    if ($renderers -ne $expected -or $state.roots.Count -ne $expected) { throw "Expected $expected live terminal renderers after $switches switches; found $renderers." }
    return $sample
}

function CheckRendererReleased($single, $pair) {
    $after = CheckViewerResources $pair.Switches 1
    # Integrated adapters can report zero dedicated bytes throughout. On discrete
    # adapters allow for delayed driver cleanup and caches, but not a retained swap chain.
    $increment = $pair.DedicatedGpuMiB - $single.DedicatedGpuMiB
    if ($null -eq $single.DedicatedGpuMiB -or $increment -le 0) {
        Write-Host 'No measurable dedicated GPU increment; verified renderer and channel release only.'
        return
    }
    $limit = $pair.DedicatedGpuMiB - $increment / 2
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($null -eq $after.DedicatedGpuMiB -or $after.DedicatedGpuMiB -gt $limit) {
        if ($clock.Elapsed.TotalSeconds -ge 5) { throw "Expected dedicated GPU usage to drop below $limit MiB after eviction" }
        Start-Sleep -Milliseconds 300
        $after = CheckViewerResources $pair.Switches 1
    }
}

Invoke-SmokeFixture -Test {
    if (!$state.activeAddress) {
        [void](CheckViewerResources 0 0)
        CommitTerminal $localWork t74
    }
    $single = CheckViewerResources 0 1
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
        $samples += CheckViewerResources $switches 2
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
    $hidden = if ($state.activeAddress -ceq 't74') { 't76' } else { 't74' }
    SendCatalogEdit stream-end,finish-terminal $hidden @{reason='exited'; exit_code=0}
    $localWork.Remove($hidden)
    CheckScope core-local Work $localWork $state.activeAddress
    CheckRendererReleased $single $samples[-1]
}

$Startup = 'Browse'
Invoke-SmokeFixture -BeforeConnect { ActivateFixtureWindow } -Test {
    [void](CheckViewerResources 0 0)
    CommitTerminal $localWork t74
    $single = CheckViewerResources 0 1
    CommitTerminal $localWork t76
    CheckTerminalFocus t76
    $pair = CheckViewerResources 1 2
    SendCatalogEdit stream-end,finish-terminal t76 @{reason='exited'; exit_code=0}
    $localWork.Remove('t76')
    CheckScope core-local Work $localWork t74
    CheckTerminalFocus t74
    CheckRendererReleased $single $pair
}

$Startup = 'Default'
Invoke-SmokeFixture -BeforeConnect {
    $state.layouts = [hashtable]::Synchronized(@{})
} -Test {
    $single = CheckViewerResources 0 1
    SelectSpace core-local Personal $personal t75
    $pair = CheckViewerResources 1 2
    # No stream CLOSE or kill confirmation. Pruning Personal must retire its view.
    SendCatalogEdit finish-terminal t75
    CheckRemovedSpace core-local Personal sp2
    CheckRendererReleased $single $pair
    if (!$state.roots.t74) { throw 'Pruning Personal evicted the retained Work terminal' }
}
