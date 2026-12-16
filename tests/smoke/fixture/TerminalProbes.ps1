# Send VT from the fake gateway and wait for render credit and the exact terminal reply.
function StartCursorProbe($address, $query, $expected) {
    $done = [Threading.Tasks.TaskCompletionSource[bool]]::new()
    $state.cursorProbe = @{ address=$address; query=$query; expected=$expected; done=$done }
    $state.catalogEdit.SetResult('cursor-probe')
    return $done.Task
}
function CursorProbe($address, $query, $expected, $description) {
    $done = StartCursorProbe $address $query $expected
    [void](WaitFor "$address $description" { $done.IsCompletedSuccessfully })
}
function CheckLiveCursor($address, [ValidateSet('Blinking','Steady')]$blink, [ValidateSet('Bar','Underscore')]$shape, [switch]$programBlinks) {
    $mode = if ($blink -eq 'Blinking') { 1 } else { 2 }
    $style = @{ Bar=5; Underscore=3 }[$shape] + ($mode - 1)
    # Query the program's actual DEC blink mode (1=set, 2=reset) and DECSCUSR style.
    $query = "`e[?12`$p`eP`$q q`e\"
    if ($programBlinks) { $query = "`e[?12h" + $query }
    CursorProbe $address $query "`e[?12;$mode`$y`eP1`$r$style q`e\" "to report a $blink $shape cursor"
}
function CheckColor($address, $slot, [ValidatePattern('^#[0-9A-Fa-f]{6}$')][string]$color, $description, $prefix = '') {
    # Query the renderer, not its settings object. OSC replies use repeated bytes (16 bits per channel).
    $rgb = $color.ToLowerInvariant() -replace '^#(..)(..)(..)$', '$1$1/$2$2/$3$3'
    CursorProbe $address "$prefix`e]$slot;?`a" "`e]$slot;rgb:$rgb`e\" $description
}
function CheckProgramColor($address) {
    CheckColor $address '4;1' '#123456' 'to retain the program-defined ANSI red'
}
function CheckProgramColors($address) {
    CheckColor $address '4;1' '#123456' 'to retain program-defined ANSI red (OSC 4;1)'
    CheckColor $address '10' '#abcdef' 'to retain program-defined foreground (OSC 10)'
    CheckColor $address '11' '#112233' 'to retain program-defined background (OSC 11)'
    CheckColor $address '12' '#445566' 'to retain program-defined cursor color (OSC 12)'
    CheckColor $address '17' '#778899' 'to retain program-defined selection color (OSC 17)'
}
