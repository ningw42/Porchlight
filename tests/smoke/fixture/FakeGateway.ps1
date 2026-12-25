param($pipe, $state)
$ErrorActionPreference = 'Stop'
$utf8 = [Text.Encoding]::UTF8
function Reply($id, $result) {
    ,$utf8.GetBytes((@{ jsonrpc='2.0'; id=$id; result=$result } | ConvertTo-Json -Depth 20 -Compress))
}
function Refuse($id) {
    $refusal = @{ jsonrpc='2.0'; id=$id; error=@{code=-32000; message='fixture refusal'} } | ConvertTo-Json -Compress
    WriteFrame 0 0 ($utf8.GetBytes($refusal))
}
function WriteFrame([uint32]$channel, [byte]$kind, [byte[]]$bytes) {
    $writer.Write($channel); $writer.Write($kind); $writer.Write($bytes.Length); $writer.Write($bytes)
}
function DisplayColors($display, $fields) {
    $colors = $display.fg, $display.bg, $display.cursor -join ' '
    if (@($display.PSObject.Properties).Count -ne $fields -or $colors -cnotmatch '^#[0-9a-f]{6}( #[0-9a-f]{6}){2}\z') {
        throw "Expected complete lowercase fg, bg and cursor colors in a $fields-field display"
    }
    $colors
}
function SetViewerDisplay($view, $display, [switch]$Attach) {
    $colors = DisplayColors $display 4
    $cell = $display.cell
    if ($cell -isnot [array] -or $cell.Count -ne 2 -or $cell[0] -isnot [long] -or $cell[1] -isnot [long] -or
        $cell[0] -le 0 -or $cell[1] -le 0) { throw 'Expected positive integer cell pixels [width, height]' }
    $pixels = $cell -join 'x'
    if ($Attach) { $view.factsCount = 0 }
    elseif ($colors -ceq $view.colors -and $pixels -ceq $view.cell) { throw 'Duplicate FACTS' }
    else { $view.factsCount++ }
    $view.colors = $colors
    $view.cell = $pixels
}
function PaintCells($view, [bool]$wide = $false) {
    # Keep row one for the banner. Cyan marks the leading cells, magenta the body. Only a
    # fresh wide repaint can put yellow at the trailing marker; a narrow repaint uses green.
    $ink = if ($wide) { "255;255;0" } else { "0;255;0" }
    $row = "`e[48;2;0;255;255m  `e[48;2;255;0;255m`e[K`e[$($view.columns-2)G`e[48;2;${ink}m  "
    $fill = (2..$view.rows | ForEach-Object { "`e[$($_);1H$row" }) -join ''
    WriteFrame $view.channel 0 ($utf8.GetBytes("$fill`e[0m`e[H"))
}
function WriteEvent($e) {
    # Subsequent rename records and missed snapshots include the latest agent state.
    if ($e.type -in 'status','turn','labels') {
        foreach ($target in $targets.Values) {
            if ($target.address -ceq $e.terminal) { $target[$e.type] = $e.data[$e.type] }
        }
    }
    $script:eventSeq++
    $e.seq = $script:eventSeq
    $event = @{ method='event'; params=$e } | ConvertTo-Json -Depth 8 -Compress
    WriteFrame $eventChannel 0 ($utf8.GetBytes("$event`n"))
}
function ReleaseRoot($view) {
    $channels.Remove($view.channel)
    $state.roots.Remove($view.activeAddress)
    if ($state.activeAddress -ceq $view.activeAddress) { $state.activeAddress = $null }
    if ($state.focusedAddress -ceq $view.activeAddress) { $state.focusedAddress = $null }
}
function EndStream($route, $end) {
    $body = $utf8.GetBytes(($end | ConvertTo-Json -Compress))
    if ($auxiliary -and $state.auxiliary.activeAddress -ceq $route) {
        WriteFrame $auxiliary 2 $body
        $script:auxiliary = 0; $state.auxiliary.activeAddress = $null
        return
    }
    $rootView = $state.roots[$route]
    if (!$rootView) { throw "No attached stream for $route" }
    WriteFrame $rootView.channel 2 $body
    ReleaseRoot $rootView
}
# One signal for the authorized terminal.kill; the suite chooses their order.
function SendClose($step) {
    if (!$kill) { throw "No terminal.kill for close step '$step'" }
    switch ($step) {
        'finished' { $targets.Remove($kill.route); WriteEvent @{ type='finished'; terminal=$kill.address; data=@{reason='killed'} } }
        'stream' {
            # Only if the viewer still holds the killed program's stream.
            if ($kill.channel -and $kill.channel -eq $state.roots[$kill.route].channel) {
                EndStream $kill.route @{reason='killed'}
            }
        }
        'accept' { WriteFrame 0 0 (Reply $kill.id @{ address=$kill.address; state='finished'; reason='killed' }) }
        'refuse' {
            Refuse $kill.id
        }
        default { throw "Unexpected close step: $step" }
    }
}
function PublishCreated($route, $record) {
    if ($targets.ContainsKey($route)) { throw "Fixture address already in use: $route" }
    $targets[$route] = $record
    WriteEvent @{ type='created'; terminal=$record.address; data=$record }
}
# The gateway owns one mutable directory. Mutate it before publishing any mirror events;
# routes and open channels stay keyed by core ID, never by a renamed wire alias.
$machines = @{
    'core-studio' = @{ id='core-studio'; name='studio'; state='connected' }
    'core-extra' = @{ id='core-extra'; name='extra'; state='needs_login' }
}
foreach ($machine in $state.extraMachines) { $machines.Add($machine.id, $machine) }
function SendMissed {
    $script:eventSeq++
    $snapshot = @{ seq=$script:eventSeq; documents_missed=$true; terminals=@($targets.Values) }
    $line = @{ method='missed'; params=$snapshot } | ConvertTo-Json -Depth 12 -Compress
    WriteFrame $eventChannel 0 ($utf8.GetBytes("$line`n"))
}
# Capture the origin at attach time: an ancestor may exit or be renamed before a drop.
function GetOriginRoute($route) {
    $visited = [Collections.Generic.HashSet[string]]::new()
    while ($parent = $targets[$route].parent) {
        if (!$visited.Add($route)) { throw "Cycle in fixture lineage at $route" }
        $route = $parent
        if ($parent.Contains('/')) {
            $prefix, $localId = $parent.Split('/')
            if ($prefix -in 'core-local','fixture-hostname') { $route = $localId }
            else {
                $owner = $machines.Values | Where-Object { $_.name -ceq $prefix -or $_.id -ceq $prefix }
                if (!$owner) { throw "Unknown fixture parent: $parent" }
                $route = "$($owner.id)/$localId"
            }
        }
    }
    $route
}
function EditMachine($operation, $change) {
    $id = $change.id
    $machine = $machines[$id]
    if (!$subscribed -or !$id -or ($operation -in 'add','rename' -and !$change.name)) { throw "Invalid machine edit: $operation $id" }
    if (!$machine -and $operation -ne 'add') { throw "Unknown fixture machine: $id" }
    $routes = @($targets.Keys | Where-Object { $_.StartsWith("$id/", [StringComparison]::Ordinal) })
    if ($operation -in 'drop','remove') {
        foreach ($route in $routes) {
            if ($state.roots[$route]) { $state.roots[$route].expectDetach = $true }
        }
        if ($auxiliary -and ($state.auxiliary.activeAddress -cin $routes -or $auxiliaryOrigin.StartsWith("$id/", [StringComparison]::Ordinal))) {
            $state.auxiliary.expectDetach = $true
        }
    }
    switch ($operation) {
        'drop' { $machine.state = $change.status ?? 'unreachable' } # Silent; mirrors survive.
        'reconnect' {
            $machine.state = 'connected'
            SendMissed
        }
        'add' {
            $machines.Add($id, @{ id=$id; name=$change.name; state=($change.status ?? 'connected') })
            $layouts[$id] = $change.layout ?? @{ version=0; value=$null }
            foreach ($record in $change.terminals) {
                $local = $record.address.Split('/')[-1]
                $record.address = "$($change.name)/$local"
                $targets.Add("$id/$local", $record)
            }
            if ($machines[$id].state -ceq 'connected') { SendMissed }
        }
        'remove' {
            $machines.Remove($id)
            $layouts.Remove($id)
            foreach ($route in $routes) {
                $address = $targets[$route].address
                $targets.Remove($route)
                WriteEvent @{ type='removed'; terminal=$address }
            }
        }
        'rename' {
            $old = $machine.name
            $machine.name = $change.name
            foreach ($record in $targets.Values) {
                if ($record.parent -and $record.parent.StartsWith("$old/", [StringComparison]::Ordinal)) {
                    $record.parent = $machine.name + $record.parent.Substring($old.Length)
                }
            }
            foreach ($route in $routes) {
                $record = $targets[$route]
                $address = $record.address
                $record.address = $machine.name + $route.Substring($id.Length)
                WriteEvent @{ type='removed'; terminal=$address }
                WriteEvent @{ type='created'; terminal=$record.address; data=$record }
            }
        }
    }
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
if ($state.unsupportedStudioLayout) { $layouts['core-studio'].value.schema = 2 }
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
$methods = @('machine.list','machine.connect','events.subscribe','terminal.attach','doc.get','machine.exec')
if (!$state.noKill) { $methods += 'terminal.kill' }
if ($state.supportsRun) { $methods += 'terminal.run' }
if ($state.layouts) { $methods += 'doc.set','terminal.get' }
if ($state.supportsLabel) { $methods += 'terminal.label' }
$writer.Write([byte[]](Reply $hello.id @{ core=@{ id='core-local'; name='fixture-hostname' }; version='smoke'; generation=1
    framed=$true; methods=$methods; features=@(if ($state.automaticInput) { 'automatic_input' }) }))
$writer.Write([byte]10)
$header = [byte[]]::new(9); $channels = @{}; $subscribed = $false
:messages while ($true) {
    $read = $pipe.ReadAsync($header, 0, $header.Length)
    # A test command can arrive on an idle pipe. Keep the same outstanding read and a single writer.
    while ([Threading.Tasks.Task]::WhenAny($state.catalogEdit.Task, $read).GetAwaiter().GetResult() -ne $read) {
        $edit = $state.catalogEdit.Task.Result
        $exitSignal = $state.exitSignal; $state.exitSignal = $null
        # Snapshot the event before allowing the next command to replace its payload.
        $agentEvent = $state.agentEvent
        $machineEdit = $state.machineEdit
        $state.catalogEdit = [Threading.Tasks.TaskCompletionSource[string]]::new()
        switch ($edit) {
            'machine' { EditMachine $machineEdit.operation $machineEdit }
            { $_ -in 'accept-reconnect','connect-retry','refuse-reconnect' } {
                if (!$retry) { throw 'No pending machine.connect' }
                if ($edit -eq 'connect-retry') { $retry.machine.state = 'connected' }
                if ($edit -eq 'refuse-reconnect') { Refuse $retry.id }
                else { WriteFrame 0 0 (Reply $retry.id $retry.machine) }
                $retry = $null
            }
            { $_ -in 'confirm-create','confirm-after-navigation' } {
                if (!$run -or $state.nextTerminal) { throw 'No isolated create to confirm' }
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
                Refuse $heldAttachId
                if ($heldChannel -eq $auxiliary) { $auxiliary = 0 } else { ReleaseRoot $heldView }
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
                $address = $targets['core-studio/t76'].address
                foreach ($phase in 'working','idle') { WriteEvent @{ type='status'; terminal=$address; data=@{status=@{app='pi'; state=$phase}} } }
                WriteEvent @{ type='turn'; terminal=$address; data=@{turn=8} }
            }
            'agent-vanished' {
                $address = $targets['core-studio/t76'].address
                $targets.Remove('core-studio/t76')
                WriteEvent @{ type='removed'; terminal=$address }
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
                $probeChannel = if ($state.cursorProbe.address -ceq $state.auxiliary.activeAddress) { $auxiliary }
                    else { $state.roots[$state.cursorProbe.address].channel }
                if (!$probeChannel -or $probe) { throw 'No matching attachment for cursor probe' }
                $probe = $state.cursorProbe; $remainingReply = $probe.expected
                $bytes = $probe.query
                if ($bytes -isnot [byte[]]) { $bytes = $utf8.GetBytes($bytes) }
                $probeCredit = $bytes.Length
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
                WriteEvent @{ type='doc'; machine=$machines['core-studio'].name; data=@{name='porchlight'} }
            }
            default { throw "Unexpected fixture command: $edit" }
        }
    }
    $got = $read.GetAwaiter().GetResult()
    if (!$got) { if ($state.closing -and !$channels.Count -and !$auxiliary) { return }; throw "Unexpected disconnect ($($channels.Count) Roots)" }
    $pipe.ReadExactly($header, $got, $header.Length - $got)
    $channel = [BitConverter]::ToUInt32($header, 0); $kind = $header[4]; $n = [BitConverter]::ToUInt32($header, 5)
    if ($n -gt 4096) { throw "Oversized fixture frame ($n bytes)" }
    $body = $reader.ReadBytes([int]$n); if ($body.Length -ne $n) { throw 'Truncated fixture frame' }

    if ($channel -ne 0) {
        if ($channel -eq $eventChannel -and $subscribed -and $kind -eq 1 -and $n -eq 4) { continue } # event credit
        $view = if ($channel -eq $auxiliary) { $state.auxiliary } else { $channels[[int]$channel] }
        if (!$view) { throw "Unexpected stream channel $channel (kind: $kind)" }
        switch ($kind) {
            { $_ -in 0,6 } {
                # With automatic replies negotiated, ordinary DATA must be a human keystroke.
                if (($kind -eq 6) -ne ($state.automaticInput -and $remainingReply -and $channel -eq $probeChannel)) {
                    throw "Wrong input classification on channel $channel"
                }
                if ($n -and $remainingReply -and $channel -eq $probeChannel) {
                    $part = $utf8.GetString($body)
                    if ($remainingReply.StartsWith($part, [StringComparison]::Ordinal)) {
                        $remainingReply = $remainingReply.Substring($part.Length)
                        break
                    }
                }
                if ($view.expectInputBytes -and [Linq.Enumerable]::SequenceEqual[byte]($body, $view.expectInputBytes)) {
                    $view.expectInputBytes = $null
                } elseif ($null -ne $view.expectInputByte -and $n -eq 1 -and $body.Length -eq 1 -and $body[0] -eq [byte]$view.expectInputByte) {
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
                $route = $view.activeAddress
                if ($n -or (!$state.closing -and !$view.expectDetach -and $targets.ContainsKey($route))) { throw "Unexpected CLOSE on $route" }
                if ($state.endOnDetach.route -ceq $route) {
                    EndStream $route $state.endOnDetach.end; $state.endOnDetach = $null
                } else {
                    WriteFrame $channel 2 ([byte[]]@())
                    ReleaseRoot $view
                }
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
                    PaintCells $view $wide
                }
            }
            4 {
                if ($n -ne 1 -or $body[0] -gt 1) { throw 'Invalid terminal focus' }
                $view.focusedAddress = if ($body[0]) { $view.activeAddress }
                if ($channel -ne $auxiliary -and ($body[0] -or $state.focusedAddress -ceq $view.activeAddress)) {
                    $state.focusedAddress = $view.focusedAddress
                }
            }
            5 {
                SetViewerDisplay $view ($utf8.GetString($body) | ConvertFrom-Json)
            }
            default { throw "Unexpected frame kind $kind on channel $channel" }
        }
        # Credit follows synchronous render, even for an unfinished CSI with no reply of its own.
        if ($probe -and !$probeCredit -and !$remainingReply) { $probe.done.SetResult($true); $probe = $null }
        continue
    }
    if ($kind -ne 0) { throw "Unexpected RPC frame kind $kind" }
    $request = $utf8.GetString($body) | ConvertFrom-Json
    if ($state.switchesOnly -and $request.method -cnotin 'terminal.attach','machine.list') { throw "Unexpected benchmark RPC: $($request.method)" }
    switch -CaseSensitive ($request.method) {
        'machine.list' {
            if ($listed -and !$subscribed) { throw 'Duplicate startup machine.list' }
            if ($state.switchesOnly) {
                $switchPolls++
                if ($switchPolls -gt [math]::Ceiling($state.switchesOnly.Elapsed.TotalSeconds / 10) + 1) {
                    throw "Excessive machine.list during warm switches: $switchPolls"
                }
            }
            $listed = $true
            $result = @{ machines=@($machines.Values) }
            $available = @($machines.Values | Where-Object state -CEQ connected | ForEach-Object id)
        }
        'machine.connect' {
            $expected = $state.expectReconnect
            $remote = $machines[$expected.id]
            if (!$subscribed -or $retry -or !$remote -or $remote.state -in 'connected','connecting' -or
                ($request.params.PSObject.Properties.Name -join ',') -cne 'machine' -or $request.params.machine -cne $remote.name) {
                throw "Unexpected machine.connect: $($request.params.machine)"
            }
            $retry = @{ id=$request.id; machine=$remote }
            if ($expected.dial) { $remote.state = 'connecting' }
            $state.expectReconnect = $null
            continue messages # Let listings and terminal traffic through while the request is pending.
        }
        'events.subscribe' {
            if (!$listed -or $subscribed) { throw 'Expected one subscription after the initial machine.list' }; $subscribed = $true
            $result = @{ channel=$eventChannel; seq=$script:eventSeq; terminals=@($targets.Values) }
        }
        'terminal.attach' {
            $address = $request.params.terminal
            $slot = if (!$auxiliary -and $state.auxiliary.nextTerminal -ceq $address) { $state.auxiliary } else { $state }
            if (!$subscribed -or $slot.nextTerminal -cne $address -or !$targets.ContainsKey($address) -or $state.roots.ContainsKey($address)) {
                throw "Unexpected terminal.attach: $address (authorized selection: '$($slot.nextTerminal)')"
            }
            $granted = $nextChannel++
            if ($slot -eq $state) {
                $view = [hashtable]::Synchronized(@{channel=$granted; activeAddress=$address; resizeCount=0; paintCells=$state.paintCells})
                $channels[$granted] = $state.roots[$address] = $view
            } else {
                $auxiliaryOrigin = GetOriginRoute $address
                $auxiliary = $granted; $view = $slot; $view.activeAddress = $address
            }
            $slot.nextTerminal = $null
            SetViewerDisplay $view $request.params.display -Attach
            $view.columns = $request.params.cols; $view.rows = $request.params.rows
            $result = @{ channel=$granted; terminal=$targets[$address]; automatic_input=[bool]$state.automaticInput }
            if ($slot.holdAttach) {
                $heldAttachId = $request.id; $heldChannel = $granted; $heldView = $view
                $heldAttachReply = Reply $request.id $result
                $slot.holdAttach = $false
                continue messages
            }
        }
        'terminal.run' {
            if (!$state.supportsRun -or !$state.expectRun -or $run) { throw 'Unexpected or duplicate terminal.run' }
            $run = $state.expectRun; $state.expectRun = $null
            $state.runColors = DisplayColors $request.params.display 3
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
                channel=$state.roots[$route].channel }
            foreach ($step in $expected.now) { SendClose $step }
            continue messages
        }
        'terminal.get' {
            $address = $request.params.terminal
            if (!$state.layouts -or $address -cnotmatch '^(?:([^/]+)/)?t[1-9][0-9]*$' -or ($Matches[1] -and !$machines[$Matches[1]])) {
                throw "Unexpected terminal.get: $address"
            }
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
            if ($machine -cne 'core-local') {
                if ($machine -cnotin $available) { throw 'Layout read before route connected' }
                # A missed snapshot can invalidate documents before a silent drop is discovered.
                if ($machines[$machine].state -cne 'connected') { Refuse $request.id; continue messages }
            }
            if (!$layouts[$machine]) { $layouts[$machine] = @{ version=0; value=$null } }
            $result = $layouts[$machine]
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
        if ($view.paintCells) { PaintCells $view }
        if ($deferredLayout) { WriteFrame 0 0 $deferredLayout; $deferredLayout = $null }
    }
}
