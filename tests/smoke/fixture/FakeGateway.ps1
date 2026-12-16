param($pipe, $state)
$ErrorActionPreference = 'Stop'
$utf8 = [Text.Encoding]::UTF8
function Reply($id, $result) {
    ,$utf8.GetBytes((@{ jsonrpc='2.0'; id=$id; result=$result } | ConvertTo-Json -Depth 20 -Compress))
}
function WriteFrame([uint32]$channel, [byte]$kind, [byte[]]$bytes) {
    $writer.Write($channel); $writer.Write($kind); $writer.Write($bytes.Length); $writer.Write($bytes)
}
function PaintCells($rows, [bool]$wide = $false) {
    # Keep row one for the banner. Cyan marks the leading cells, magenta the body. Only a
    # fresh wide repaint can put yellow at the trailing marker; a narrow repaint uses green.
    $ink = if ($wide) { "255;255;0" } else { "0;255;0" }
    $row = "`e[48;2;0;255;255m  `e[48;2;255;0;255m`e[K`e[$($state.columns-2)G`e[48;2;${ink}m  "
    $fill = (2..$rows | ForEach-Object { "`e[$($_);1H$row" }) -join ''
    WriteFrame $active 0 ($utf8.GetBytes("$fill`e[0m`e[H"))
}
function WriteEvent($e) {
    $script:eventSeq++
    $e.seq = $script:eventSeq
    $event = @{ method='event'; params=$e } | ConvertTo-Json -Depth 8 -Compress
    WriteFrame $eventChannel 0 ($utf8.GetBytes("$event`n"))
}
function EndStream($route, $end) {
    if ($auxiliary -and $state.auxiliary.activeAddress -ceq $route) {
        WriteFrame $auxiliary 2 ($utf8.GetBytes(($end | ConvertTo-Json -Compress)))
        $script:auxiliary = 0; $state.auxiliary.activeAddress = $null
        return
    }
    if (!$active -or $state.activeAddress -cne $route -or $holdingClose) { throw "No attached stream for $route" }
    WriteFrame $active 2 ($utf8.GetBytes(($end | ConvertTo-Json -Compress)))
    $script:active = 0; $state.activeAddress = $null
}
# One signal for the authorized terminal.kill; the suite chooses their order.
function SendClose($step) {
    if (!$kill) { throw "No terminal.kill for close step '$step'" }
    switch ($step) {
        'finished' { $targets.Remove($kill.route); WriteEvent @{ type='finished'; terminal=$kill.address; data=@{reason='killed'} } }
        'stream' {
            # Only if the viewer still holds the killed program's stream.
            if ($kill.channel -and $kill.channel -eq $active -and !$holdingClose) {
                EndStream $kill.route @{reason='killed'}
            }
        }
        'accept' { WriteFrame 0 0 (Reply $kill.id @{ address=$kill.address; state='finished'; reason='killed' }) }
        'refuse' {
            $refusal = @{ jsonrpc='2.0'; id=$kill.id; error=@{code=-32000; message='fixture refusal'} } | ConvertTo-Json -Compress
            WriteFrame 0 0 ($utf8.GetBytes($refusal))
        }
        default { throw "Unexpected close step: $step" }
    }
}
function PublishCreated($route, $record) {
    if ($targets.ContainsKey($route)) { throw "Fixture address already in use: $route" }
    $targets[$route] = $record
    WriteEvent @{ type='created'; terminal=$record.address; data=$record }
}
$createdSpaces = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$script:eventSeq = 79; $eventChannel = 9; $nextChannel = 41
$layouts = $state.layouts ?? @{}
$layouts['core-local'] = @{ version=1; value=@{ schema=1; spaces=@(
    @{ id='sp3'; folder='/Archive'; terminals=@('t70') }
    @{ id='sp1'; folder=$HOME; terminals=@('t74') }
    @{ id='sp2'; folder='/Personal'; terminals=@() }
    @{ id='sp4'; folder='/Tools'; terminals=@('t77','t78') }
    if ($state.measureTabs) { foreach ($g in 1,2) { @{ id="bench-$g"; folder="/bench-$g"; terminals=@() } } }
) } }
if ($state.duplicatePlacement) { $layouts['core-local'].value.spaces[2].terminals += 't74' }
$layouts['core-studio'] = @{ version=1; value=@{ schema=1; spaces=@(@{ id='sp1'; folder='/work/Work'; terminals=@('t74') }) } }
$layouts['core-dialing'] = @{ version=1; value=@{ schema=1; spaces=@(@{ id='sp1'; folder='/Saved on dialing'; terminals=@('t70') }) } }
$targets = @{
    t74 = @{ address='t74'; state='live'; argv=@('pwsh.exe'); cwd='C:\fixture\launch'; foreground=@{cwd='C:\fixture\Work\src'} }
    t75 = @{ address='t75'; title='π - ScopeJobs'; status=@{app='pi'}; state='live'; labels=@{'porchlight.space'='sp2'} }
    t76 = @{ address='t76'; name='work sibling'; state='live'; labels=@{'porchlight.space'='sp1'} }
    t77 = @{ address='t77'; name='build logs'; state='live' }
    t78 = @{ address='t78'; name='test logs'; state='live' }
    'core-studio/t74' = @{ address='studio/t74'; name='remote twin'; state='live' }
    'core-studio/t76' = @{ address='studio/t76'; name='remote sibling'; state='live'; labels=@{'porchlight.space'='sp1'} }
}
if ($state.extraTargets) { foreach ($route in $state.extraTargets.Keys) { $targets[$route] = $state.extraTargets[$route] } }
foreach ($group in 1,2) { for ($i = 0; $i -lt $state.measureTabs; ++$i) {
    $id = 't{0}{1:d2}' -f $group,$i
    $targets[$id] = @{ address=$id; name="Tab $i"; state='live'; labels=@{'porchlight.space'="bench-$group"} }
} }
$pipe.WaitForConnection()
$reader = [IO.BinaryReader]::new($pipe, $utf8, $true)
$writer = [IO.BinaryWriter]::new($pipe, $utf8, $true)
$line = [Collections.Generic.List[byte]]::new()
while (($b = $reader.ReadByte()) -ne 10) {
    if ($line.Count -ge 4096) { throw 'Oversized hello' }; $line.Add($b)
}
$hello = $utf8.GetString($line.ToArray()) | ConvertFrom-Json
if ($hello.method -cne 'hello' -or !$hello.params.framed) { throw 'Expected framed hello' }
$methods = @('machine.list','events.subscribe','terminal.attach','terminal.kill','doc.get','machine.exec')
if ($state.supportsRun) { $methods += 'terminal.run' }
if ($state.layouts) { $methods += 'doc.set','terminal.get' }
if ($state.supportsLabel) { $methods += 'terminal.label' }
$writer.Write([byte[]](Reply $hello.id @{ core=@{ id='core-local'; name='fixture-hostname' }; version='smoke'; generation=1
    framed=$true; methods=$methods; features=@() }))
$writer.Write([byte]10)
$header = [byte[]]::new(9); $active = 0; $holdingClose = $null; $subscribed = $false
:messages while ($true) {
    # Keep reading while withholding the old channel's empty CLOSE. Sleeping in the peer
    # and blindly echoing CLOSE would let a pipelined attach sit unread and pass the test.
    $read = $pipe.ReadAsync($header, 0, $header.Length)
    if ($holdingClose -and !$read.Wait([Math]::Max(0, 500 - [int]$holdingClose.ElapsedMilliseconds))) {
        WriteFrame $active 2 ([byte[]]@())
        $active = 0; $state.activeAddress = $null; $holdingClose = $null
    }
    # A test command can arrive on an idle pipe. Keep the same outstanding read and a single writer.
    while ([Threading.Tasks.Task]::WhenAny($state.catalogEdit.Task, $read).GetAwaiter().GetResult() -ne $read) {
        $edit = $state.catalogEdit.Task.Result
        $exitSignal = $state.exitSignal; $state.exitSignal = $null
        # Snapshot the event before allowing the next command to replace its payload.
        $agentEvent = $state.agentEvent
        $state.catalogEdit = [Threading.Tasks.TaskCompletionSource[string]]::new()
        switch ($edit) {
            { $_ -in 'confirm-create','confirm-after-navigation' } {
                if (!$run -or $state.nextTerminal -or $state.expectDetach) { throw 'No isolated create to confirm' }
                # No CLOSE or attach is authorized by a late confirmation after navigation.
                if ($edit -eq 'confirm-create') { $state.nextTerminal = $run.route }
                if ($run.ackFirst) { PublishCreated $run.route $createdTerminal }
                else { WriteFrame 0 0 $runReply }
                $run = $null
            }
            { $_ -like 'close-*' } { SendClose $_.Substring(6) }
            'release-probe' {
                WriteFrame 0 0 $heldProbeReply
                $heldProbeReply = $null
            }
            'refuse-attach' {
                if (!$heldAttachReply) { throw 'No held attachment to refuse' }
                $refusal = @{ jsonrpc='2.0'; id=$heldAttachId; error=@{code=-32000; message='fixture refusal'} } | ConvertTo-Json -Compress
                WriteFrame 0 0 ($utf8.GetBytes($refusal))
                if ($heldChannel -eq $active) { $active = 0 } else { $auxiliary = 0 }
                $heldView.activeAddress = $null; $heldAttachReply = $null
            }
            'grant-attach' {
                WriteFrame 0 0 $heldAttachReply
                $heldAttachReply = $null
                WriteFrame $heldChannel 0 ($utf8.GetBytes("Fixture $($heldView.activeAddress)`r`n"))
            }
            'ack-auxiliary' {
                if (!$state.auxiliary.awaitingAck) { throw 'Expected a pending auxiliary CLOSE' }
                WriteFrame $auxiliary 2 ([byte[]]@())
                $auxiliary = 0; $state.auxiliary.activeAddress = $null; $state.auxiliary.awaitingAck = $false
            }
            'disconnect' {
                $state.disconnected = $true
                $pipe.Disconnect()
                return
            }
            'release-seen' {
                WriteFrame 0 0 $heldSeenReply
                $heldSeenReply = $null
            }
            'background-turn' {
                foreach ($phase in 'working','idle') { WriteEvent @{ type='status'; terminal='studio/t76'; data=@{status=@{app='pi'; state=$phase}} } }
                WriteEvent @{ type='turn'; terminal='studio/t76'; data=@{turn=8} }
            }
            'agent-vanished' {
                $targets.Remove('core-studio/t76')
                WriteEvent @{ type='removed'; terminal='studio/t76' }
            }
            'agent-event' { WriteEvent $agentEvent }
            'agent-resumed' {
                WriteEvent @{ type='status'; terminal='t77'; data=@{status=@{app='codex'; state='working'}} }
            }
            { $_ -in 'update-folders','move-t76' } {
                # Simulate another window editing the saved layout.
                $local = $layouts['core-local']
                $work = $local.value.spaces | Where-Object id -CEQ sp1
                $tools = $local.value.spaces | Where-Object id -CEQ sp4
                if ($edit -eq 'update-folders') {
                    # Work has a live cwd; Tools takes its name from the saved folder.
                    $work.folder = '/Saved Work'
                    $tools.folder = '/Renamed Tools'
                } else {
                    # The document wins over the moved tab's original label.
                    $work.terminals = @($work.terminals | Where-Object { $_ -cne 't76' })
                    $tools.terminals += 't76'
                }
                $local.version++
                WriteEvent @{ type='doc'; data=@{name='porchlight'} }
            }
            'cursor-probe' {
                $probeChannel = if ($state.cursorProbe.address -ceq $state.activeAddress) { $active }
                    elseif ($state.cursorProbe.address -ceq $state.auxiliary.activeAddress) { $auxiliary }
                if (!$probeChannel -or $probe) { throw 'No matching attachment for cursor probe' }
                $probe = $state.cursorProbe; $remainingReply = $probe.expected
                $bytes = $utf8.GetBytes($probe.query); $probeCredit = $bytes.Length
                WriteFrame $probeChannel 0 $bytes
            }
            'retitle' {
                $targets.t75.title = 'π - Porchlight'
                WriteEvent @{ type='title'; terminal='t75'; data=@{title=$targets.t75.title} }
            }
            'add-space' {
                PublishCreated t81 @{ address='t81'; state='live'; cwd='C:/fixture/Local Draft'; labels=@{'porchlight.space'='sp5'} }
            }
            'insert' {
                if ($state.activeAddress -cne 't74') { throw 'Expected the local twin during catalog insertion' }
                # A label-only sibling sorts after the saved tabs.
                $targets.t73 = @{ address='t73'; name='new sibling'; state='live'; labels=@{'porchlight.space'='sp1'} }
                WriteEvent @{ type='created'; terminal='t73'; data=$targets.t73 }
                $targets.t74.foreground = @{argv=@('C:\tools\lazygit.exe'); cwd='C:\fixture\Work\src'}
                WriteEvent @{ type='foreground'; terminal='t74'; data=$targets.t74.foreground }
            }
            'stream-end' { EndStream $exitSignal.route $exitSignal.end }
            'finish-terminal' {
                $record = $targets[$exitSignal.route]
                if (!$record) { throw "No live fixture terminal: $($exitSignal.route)" }
                $targets.Remove($exitSignal.route)
                WriteEvent @{ type='finished'; terminal=$record.address }
            }
            'exit-t75' {
                EndStream t75 @{reason='exited'; exit_code=0}
                $targets.Remove('t75')
                WriteEvent @{ type='finished'; terminal='t75'; data=@{reason='exited'; exit_code=0} }
            }
            'finish-hidden' {
                if ($state.activeAddress -cne 'core-studio/t76') { throw 'Expected the remote t76 while local t76 finishes' }
                $targets.Remove('t76')
                WriteEvent @{ type='finished'; terminal='t76' }
                $targets.t74.foreground = @{argv=@('pwsh.exe'); cwd='C:\fixture\Work\src'}
                WriteEvent @{ type='foreground'; terminal='t74'; data=$targets.t74.foreground }
                $layouts['core-studio'].value.spaces[0].folder = '/work/Renamed Work'
                $layouts['core-studio'].version++
                WriteEvent @{ type='doc'; machine='studio'; data=@{name='porchlight'} }
            }
            default { throw "Unexpected fixture command: $edit" }
        }
    }
    $got = $read.GetAwaiter().GetResult()
    if (!$got) { if ($state.closing -and !$active -and !$auxiliary) { return }; throw "Unexpected disconnect (active channel: $active)" }
    $pipe.ReadExactly($header, $got, $header.Length - $got)
    $channel = [BitConverter]::ToUInt32($header, 0); $kind = $header[4]; $n = [BitConverter]::ToUInt32($header, 5)
    if ($n -gt 4096) { throw "Oversized fixture frame ($n bytes)" }
    $body = $reader.ReadBytes([int]$n); if ($body.Length -ne $n) { throw 'Truncated fixture frame' }

    if ($channel -ne 0) {
        if ($channel -eq $eventChannel -and $subscribed -and $kind -eq 1 -and $n -eq 4) { continue } # event credit
        $view = if ($channel -eq $active) { $state } elseif ($channel -eq $auxiliary) { $state.auxiliary }
            else { throw "Unexpected stream channel $channel (active: $active, kind: $kind)" }
        switch ($kind) {
            0 {
                # No automatic-input capability advertised. Only an expected probe reply or one-shot exact byte input is legal DATA.
                if ($n -and $remainingReply -and $channel -eq $probeChannel) {
                    $part = $utf8.GetString($body)
                    if ($remainingReply.StartsWith($part, [StringComparison]::Ordinal)) {
                        $remainingReply = $remainingReply.Substring($part.Length)
                        break
                    }
                }
                if ($null -ne $view.expectInputByte -and $n -eq 1 -and $body.Length -eq 1 -and $body[0] -eq [byte]$view.expectInputByte) {
                    $view.expectInputByte = $null
                } else {
                    throw "Unexpected terminal DATA on channel $channel ($n bytes)"
                }
            }
            1 {
                if ($n -ne 4) { throw 'Invalid terminal credit' }
                if ($probe -and $channel -eq $probeChannel -and [BitConverter]::ToUInt32($body, 0) -eq $probeCredit) { $probeCredit = 0 }
            }
            2 {
                if ($channel -eq $auxiliary) {
                    if ($n -or !($state.closing -or $view.expectDetach)) { throw 'Unexpected auxiliary CLOSE' }
                    $view.expectDetach = $false
                    if ($view.holdClose) { $view.holdClose = $false; $view.awaitingAck = $true; break }
                    WriteFrame $channel 2 ([byte[]]@())
                    $auxiliary = 0; $view.activeAddress = $null
                    break
                }
                if ($n -or $holdingClose) { throw "Expected one empty CLOSE on channel $active" }
                if ($state.endOnDetach) {
                    $signal = $state.endOnDetach; $state.endOnDetach = $null
                    EndStream $signal.route $signal.end
                } elseif ($state.closing -or $state.expectDetach) {
                    WriteFrame $active 2 ([byte[]]@())
                    $active = 0; $state.activeAddress = $null; $state.expectDetach = $false
                } elseif ($state.nextTerminal) { $holdingClose = [Diagnostics.Stopwatch]::StartNew() }
                else { throw "Unrequested CLOSE on channel $active" }
            }
            3 {
                if ($n -ne 4) { throw 'Invalid terminal resize' }
                $previous = $view.columns
                $view.columns = [BitConverter]::ToUInt16($body, 0)
                $view.rows = [BitConverter]::ToUInt16($body, 2)
                $view.resizeCount++
                $wide = $view.columns -gt $previous
                # On shrink, null leaves renderer flashes exposed; zero requests an immediate fixture repaint.
                if ($view.paintCells -and ($wide -or $null -ne $state.repaintDelayMs)) {
                    if ($wide -and $state.repaintDelayMs) { [Threading.Thread]::Sleep([int]$state.repaintDelayMs) }
                    PaintCells $state.rows $wide
                }
            }
            4 {
                if ($n -ne 1 -or $body[0] -gt 1) { throw 'Invalid terminal focus' }
                $view.focusedAddress = if ($body[0]) { $view.activeAddress }
            }
            default { throw "Unexpected frame kind $kind on channel $channel" }
        }
        # Credit follows synchronous render, even for an unfinished CSI with no reply of its own.
        if ($probe -and !$probeCredit -and !$remainingReply) { $probe.done.SetResult($true); $probe = $null }
        continue
    }
    if ($kind -ne 0) { throw "Unexpected RPC frame kind $kind" }
    $request = $utf8.GetString($body) | ConvertFrom-Json
    if ($state.switchesOnly -and $request.method -cne 'terminal.attach') { throw "Unexpected benchmark RPC: $($request.method)" }
    switch -CaseSensitive ($request.method) {
        'machine.list' {
            if ($listed -and (!$subscribed -or !$expectMachinePoll)) { throw 'Unexpected machine.list without a connecting route' }
            $listed = $true
            $machines = @(
                @{ id='core-studio'; name='studio'; state='connected' }
                @{ id='core-extra'; name='extra'; state='needs_login' }
            )
            if ($state.extraMachines) { $machines += $state.extraMachines }
            $expectMachinePoll = 'connecting' -cin $machines.state
            $result = @{ machines=$machines }
        }
        'events.subscribe' {
            if (!$listed -or $subscribed) { throw 'Expected one subscription after the initial machine.list' }; $subscribed = $true
            $result = @{ channel=$eventChannel; seq=$script:eventSeq; terminals=@($targets.Values) }
        }
        'terminal.attach' {
            $address = $request.params.terminal
            $view = if (!$auxiliary -and $state.auxiliary.nextTerminal -ceq $address) { $state.auxiliary }
                elseif (!$active) { $state }
                else { throw "Attach to $address before empty CLOSE acknowledgement on channel $active" }
            if (!$subscribed -or !$view.nextTerminal -or $address -cne $view.nextTerminal -or !$targets.ContainsKey($address)) {
                throw "Unexpected terminal.attach: $address (authorized selection: '$($view.nextTerminal)')"
            }
            $granted = $nextChannel++
            if ($view -eq $state) { $active = $granted } else { $auxiliary = $granted }
            $view.activeAddress = $address; $view.nextTerminal = $null
            $view.columns = $request.params.cols; $view.rows = $request.params.rows
            $result = @{ channel=$granted; terminal=$targets[$address] }
            if ($view.holdAttach) {
                $heldAttachId = $request.id; $heldChannel = $granted; $heldView = $view
                $heldAttachReply = Reply $request.id $result
                $view.holdAttach = $false
                continue messages
            }
        }
        'terminal.run' {
            if (!$state.supportsRun -or !$state.expectRun -or $run) { throw 'Unexpected or duplicate terminal.run' }
            $run = $state.expectRun; $state.expectRun = $null
            $p = $request.params; $keys = $p.PSObject.Properties.Name
            if ('argv' -in $keys -or 'line' -in $keys -or $p.keep -isnot [bool] -or !$p.keep -or
                $p.no_parent -isnot [bool] -or !$p.no_parent) { throw 'Expected a kept, parentless default shell' }
            if (($run.on -and $p.on -cne $run.on) -or (!$run.on -and 'on' -in $keys)) { throw "Unexpected shell route: '$($p.on)'" }
            if (($p.labels.PSObject.Properties.Name -join ',') -cne 'porchlight.space') { throw 'Expected only a space label' }
            $space = $p.labels.'porchlight.space'
            if ($run.space) {
                if ($space -cne $run.space) { throw "Expected tab in '$($run.space)', got '$space'" }
            } elseif ($space -isnot [string] -or $space -cnotmatch '^sp[0-9a-f]{32}\z' -or !$createdSpaces.Add($space)) {
                throw "Expected a fresh space ID, got '$space'"
            }
            $createdTerminal = @{ address=$run.address; state='live'; name='fixture shell'; cwd=$run.cwd; labels=$p.labels }
            $runReply = Reply $request.id @{ address=$run.address }
            if ($run.ackFirst) {
                WriteFrame 0 0 $runReply
                # Independent studio creation in the same space, NOT the address in the acknowledgement.
                PublishCreated 'core-studio/t83' @{ address='studio/t83'; state='live'; name='other shell'; labels=@{'porchlight.space'=$space} }
            } else { PublishCreated $run.route $createdTerminal }
            $state.runSpace = $space
            continue messages # The suite releases the other half after observing the intermediate UI.
        }
        'terminal.label' {
            $seen = $state.expectSeen; $p = $request.params
            if ('where' -in $p.PSObject.Properties.Name -or ($p.labels.PSObject.Properties.Name -join ',') -cne 'porchlight.seen') { throw 'Expected only a seen label' }
            if (!$seen -or $p.terminal -cne $seen.route -or $p.labels.'porchlight.seen' -cne $seen.turn) { throw "Unexpected seen label: $($p.terminal) / $($p.labels.'porchlight.seen')" }
            $state.expectSeen = $null
            $result = @{}
            if ($seen.hold) {
                $heldSeenReply = Reply $request.id $result
                continue messages # The test checks the local roster before releasing the reply.
            }
        }
        'terminal.kill' {
            # One shot, exact route. Send the listed signals now; the suite releases the rest.
            $route = $request.params.terminal; $expected = $state.expectedClose
            if (!$expected -or $route -cne $expected.route -or !$targets.ContainsKey($route)) { throw "Unexpected terminal.kill: $route" }
            $state.expectedClose = $null
            $kill = @{ route=$route; address=$targets[$route].address; id=$request.id
                channel=$(if ($state.activeAddress -ceq $route) { $active } else { 0 }) }
            foreach ($step in $expected.now) { SendClose $step }
            continue messages
        }
        'terminal.get' {
            $address = $request.params.terminal
            if (!$state.layouts -or $address -cnotmatch '^(core-(studio|dialing)/)?t[1-9][0-9]*$') { throw "Unexpected terminal.get: $address" }
            $result = if ($address -in 't70','core-dialing/t70' -or $address -ceq $state.recovering) { @{ state='finished'; reason='holder_lost'; keep=$true } }
                elseif ($targets.ContainsKey($address)) { $targets[$address] }
                else { @{ state='finished'; reason='killed' } }
            if ($state.holdProbe -ceq $address) {
                $heldProbeReply = Reply $request.id $result
                $state.holdProbe = $null
                continue messages
            }
        }
        'doc.set' {
            $p = $request.params; $machine = $p.on ?? 'core-local'
            if (!$state.layouts -or $p.name -cne 'porchlight' -or $p.value.schema -ne 1 -or $p.version -ne $layouts[$machine].version) {
                throw "Unexpected layout write for $machine at version $($p.version)"
            }
            $layouts[$machine] = @{ version=$p.version+1; value=$p.value }
            $result = @{ version=$p.version+1 }
        }
        'doc.get' {
            if ($request.params.name -cne 'porchlight') { throw 'Unexpected document request' }
            $machine = $request.params.on ?? 'core-local'
            if ($machine -ceq 'core-dialing' -and !($machines | Where-Object { $_.id -ceq 'core-dialing' -and $_.state -ceq 'connected' })) {
                throw 'Layout read before route connected'
            }
            $result = $layouts[$machine]
            if (!$result) { throw 'Unexpected document target' }
            if ($state.withholdLayout -ceq $machine) {
                $state.layoutWithheld = $true
                continue messages
            }
            if ($state.delayLocalLayout -and !$request.params.on) {
                # The selected descendant has no discoverable origin until this reply.
                Start-Sleep -Milliseconds 3500
                $state.delayLocalLayout = $false
            }
            if ($state.deferLocalLayout -and !$request.params.on) {
                # The initial snapshot must be usable even when this optional reply is late.
                $state.deferLocalLayout = $false; $deferredLayout = Reply $request.id $result
                continue messages
            }
        }
        'machine.exec' {
            # Reply with metadata only. Never execute the requested program in the fixture.
            $p = $request.params
            $top = switch -CaseSensitive ($p.argv[2]) {
                'C:\fixture\Work\src' { if ($null -eq $p.on) { 'C:/fixture/Work' } }
                { $_ -cin 'C:/fixture/Local Draft','C:/fixture/second pane','C:/fixture/Next','C:/fixture/Last' } {
                    if ($state.supportsRun -and $null -eq $p.on) { $_ }
                }
                '/work/Studio Draft' { if ($state.supportsRun -and $p.on -ceq 'core-studio') { $_ } }
            }
            $git = [string[]]@('git','-C',$p.argv[2],'rev-parse','--show-toplevel','--abbrev-ref','HEAD')
            if (!$top -or 'line' -in $p.PSObject.Properties.Name -or ![Linq.Enumerable]::SequenceEqual[object]($p.argv, $git)) {
                throw 'Unexpected checkout query'
            }
            $stdout = [Convert]::ToBase64String($utf8.GetBytes("$top`nmain`n"))
            $result = @{ code=0; timed_out=$false; truncated=$false; stdout=$stdout; stderr=''; ms=1 }
        }
        default { throw "Unexpected RPC: $($request.method)" }
    }
    WriteFrame 0 0 (Reply $request.id $result)
    if ($request.method -ceq 'terminal.attach') {
        WriteFrame $granted 0 ($utf8.GetBytes("Fixture $address`r`n"))
        if ($view.paintCells) { PaintCells $request.params.rows }
        if ($deferredLayout) { WriteFrame 0 0 $deferredLayout; $deferredLayout = $null }
    }
}
