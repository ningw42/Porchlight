using namespace System.Windows.Automation

. "$PSScriptRoot/../fixture/ViewerRendererThreads.ps1"

function WaitForViews($expected) {
    [void](WaitFor "$expected terminal attachments and renderer threads" {
        $attachments = $state.roots.Count
        if ($state.auxiliary.activeAddress) { $attachments++ }
        $attachments -eq $expected -and [ViewerRendererThreads]::Count($viewer) -eq $expected
    })
}

function GpuMiB($gpu, $counter) {
    [math]::Round(($gpu | Measure-Object $counter -Sum).Sum / 1MB, 1)
}

function CheckViewerResources($switches, $expected) {
    # Release UIA text ranges in this test runner; do not make a client-held COM reference
    # look like a leak in the viewer. Never request a collection in the measured process.
    [GC]::Collect(); [GC]::WaitForPendingFinalizers()
    WaitForViews $expected
    $proc = Get-CimInstance Win32_PerfFormattedData_PerfProc_Process -Filter "IDProcess = $($viewer.Id)"
    # These counters are byte gauges; read them directly rather than waiting for a formatted refresh.
    $gpu = Get-CimInstance Win32_PerfRawData_GPUPerformanceCounters_GPUProcessMemory -Filter "Name LIKE 'pid[_]$($viewer.Id)[_]%'"
    if ($expected -and !$gpu) { throw "No GPU memory counters for viewer $($viewer.Id)" }
    $sample = [pscustomobject]@{ Switches=$switches; Renderers=$expected; PrivateWorkingMiB=[math]::Round($proc.WorkingSetPrivate / 1MB, 1)
        DedicatedGpuMiB=GpuMiB $gpu DedicatedUsage
        SharedGpuMiB=GpuMiB $gpu SharedUsage
        CommittedGpuMiB=GpuMiB $gpu TotalCommitted }
    Write-Host ('switches={0} renderers={1} private-MiB={2} GPU-MiB: dedicated={3} shared={4} committed={5}' -f
        $sample.Switches,$sample.Renderers,$sample.PrivateWorkingMiB,$sample.DedicatedGpuMiB,$sample.SharedGpuMiB,$sample.CommittedGpuMiB)
    return $sample
}

function CheckRendererReleased($single, $pair, $switches = $pair.Switches, $remaining = $single) {
    # Always check a dedicated allocation, even if shared usage grew more. Integrated
    # adapters can report zero dedicated bytes throughout, so check shared usage there.
    $usage = if ($pair.DedicatedGpuMiB -gt $single.DedicatedGpuMiB) { 'DedicatedGpuMiB' } else { 'SharedGpuMiB' }
    # Allow half a view's allocation for caches above the expected one- or two-view baseline.
    $limits = @{}
    foreach ($metric in 'CommittedGpuMiB',$usage) {
        $increment = $pair.$metric - $single.$metric
        if ($increment -gt 0) { $limits[$metric] = $remaining.$metric + $increment / 2 }
    }
    if (!$limits.Count) { throw 'No measurable GPU memory increment for the second view' }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $after = CheckViewerResources $switches $remaining.Renderers
        $high = $limits.Keys | Where-Object { $after.$_ -gt $limits[$_] }
        if (!$high) { return }
        Start-Sleep -Milliseconds 300
    } while ($clock.Elapsed.TotalSeconds -lt 5)
    throw "GPU memory did not recover after view retirement: $($high -join ', ') (limits: $($limits | ConvertTo-Json -Compress))"
}

function ExitWorkSibling {
    SendCatalogEdit stream-end,finish-terminal t76 @{reason='exited'; exit_code=0}
    $localWork.Remove('t76')
    CheckScope core-local Work $localWork t74
    CheckTerminalFocus t74
}

Invoke-SmokeFixture -BeforeConnect { ActivateFixtureWindow } -Test {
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
            if ($batch -eq 2) { CheckTerminalFocus $next }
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
    foreach ($metric in @{ PrivateWorkingMiB = 128; DedicatedGpuMiB = 256; SharedGpuMiB = 256; CommittedGpuMiB = 256 }.GetEnumerator()) {
        $v = @($samples | ForEach-Object { $_.($metric.Key) })
        if ($v[1] - $v[0] -gt $metric.Value -and $v[2] - $v[1] -gt $metric.Value) {
            throw "$($metric.Key) grew in both initial 30-switch batches: $($v[0..2] -join ' -> ')"
        }
        # For long soaks compare sustained levels, not a single driver-cache spike.
        if ($v.Count -ge 7 -and [Math]::Min($v[-1], $v[-2]) - [Math]::Max($v[1], $v[2]) -gt 2 * $metric.Value) {
            throw "$($metric.Key) did not settle in the long soak: $($v -join ' -> ')"
        }
    }
    # Keep t74 (whose cwd names the Work space) even when -Startup Select began on t76.
    if ($state.activeAddress -ceq 't76') { CommitTerminal $localWork t74; $switches++ }
    ExitWorkSibling
    CheckRendererReleased $single $samples[-1] $switches
}

$Startup = 'Browse'
Invoke-SmokeFixture -BeforeConnect { ActivateFixtureWindow } -Test {
    [void](CheckViewerResources 0 0)
    CommitTerminal $localWork t74
    $single = CheckViewerResources 0 1
    CommitTerminal $localWork t76
    CheckTerminalFocus t76
    $pair = CheckViewerResources 1 2
    # Keep the original one/two-view calibration: a growing baseline would mask retained controls.
    $switches = 1
    foreach ($batch in 1..$ViewerLifetimeBatches) {
        foreach ($cycle in 1..8) {
            CommitTerminal $localWork t74
            CheckTerminalFocus t74
            [void](WaitFor 'hidden t76 focus-out' { !$state.roots.t76.focusedAddress })
            SendCatalogEdit stream-end t76 @{reason='holder_lost'}
            WaitForViews 1
            $switches++
            if ($cycle -eq 8) { CheckRendererReleased $single $pair $switches }
            CommitTerminal $localWork t76
            CheckTerminalFocus t76
            $switches++
        }
    }
    ExitWorkSibling
    CheckRendererReleased $single $pair $switches
}

function CheckCardFocus($address) {
    # The outgoing renderer can still expose a UIA peer while its text range is retiring.
    [void](WaitFor "card attachment on $address" { $state.auxiliary.activeAddress -ceq $address })
    $pane = (WaitForTerminalText BackstageCard $root "Fixture $address").DocumentRange.GetEnclosingElement()
    [void](WaitFor "focused Backstage card on $address" {
        $pane.Current.HasKeyboardFocus -and $state.auxiliary.focusedAddress -ceq $address -and !$state.focusedAddress
    })
}

$Startup = 'Default'
Invoke-SmokeFixture -BeforeConnect {
    ActivateFixtureWindow
    $state.extraTargets = @{
        t85 = @{address='t85'; name='Review'; state='live'; parent='t74'}
        t86 = @{address='t86'; name='Trace'; state='live'; parent='t85'}
    }
    $state.auxiliary = [hashtable]::Synchronized(@{nextTerminal='t86'; resizeCount=0})
} -Test {
    $single = CheckViewerResources 0 1
    (Pattern SpaceBackstage ([InvokePattern]::Pattern)).Invoke()
    [void](WaitFor 'Backstage picker' { (FindId BackstageSearch).Current.HasKeyboardFocus })
    SendFixtureKey $root DownArrow
    SendFixtureKey $root Enter
    CheckCardFocus t86
    $pair = CheckViewerResources 1 2

    # Reuse the same host for the parent card, then retire the replacement as well.
    $state.auxiliary.expectDetach = $true
    $state.auxiliary.nextTerminal = 't85'
    (Pattern Crumb-session/core-local/t85 ([InvokePattern]::Pattern)).Invoke()
    CheckCardFocus t85
    CheckRendererReleased $single $pair 2 -Remaining $pair

    $state.auxiliary.expectDetach = $true
    (Pattern DismissBackstage ([InvokePattern]::Pattern)).Invoke()
    CheckTerminalFocus t74
    CheckRendererReleased $single $pair 3
}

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
