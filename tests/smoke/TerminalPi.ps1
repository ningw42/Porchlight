#requires -Version 7.4
# Attended: run in the Playground's Local shell. Only Pi emits the image VT.
$ErrorActionPreference = 'Stop'
if ($env:TERM_PROGRAM -cne 'ghostty' -or $env:TERM -cne 'xterm-256color') { throw 'Expected the Playground shell identity.' }
if ($env:PI_IMAGE_PROTOCOL -and $env:PI_IMAGE_PROTOCOL -ne 'auto') { throw 'Remove the Pi image protocol override first.' }
$pi = (Get-Command pi -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$dir = [IO.Directory]::CreateTempSubdirectory('PorchlightPi-').FullName
Push-Location $dir
try {
    # Resume a synthetic read result without making a model request or opening the user's sessions.
    $agent = New-Item -ItemType Directory -Path (Join-Path $dir 'agent')
    @{ quietStartup = $true; terminal = @{ imageWidthCells = 16 } } | ConvertTo-Json | Set-Content ./agent/settings.json
    $session = Join-Path $dir 'image.jsonl'
    $time = [DateTimeOffset]::UtcNow
    @{ type = 'session'; version = 3; id = [guid]::NewGuid(); timestamp = $time.ToString('o'); cwd = $dir } |
        ConvertTo-Json -Compress | Set-Content $session
    $usage = @{ input = 0; output = 0; cacheRead = 0; cacheWrite = 0; totalTokens = 0 }
    $usage.cost = @{ input = 0; output = 0; cacheRead = 0; cacheWrite = 0; total = 0 }
    $assistant = @{ role = 'assistant'; api = 'anthropic-messages'; provider = 'anthropic'; model = 'claude-sonnet-4-5'; usage = $usage }
    $image = @{ type = 'image'; mimeType = 'image/png'; data = 'iVBORw0KGgoAAAANSUhEUgAAAEgAAAA2CAIAAADrp0ihAAAASUlEQVR42u3PAQkAAAjAsPcvrTVEBiuwpl5KTExMTExMTExMTExMTExMTExMTExMTExMTExMTExMTExMTExMTExMTExMTOxibAGSlyGyuCwovwAAAABJRU5ErkJggg==' }
    $call = @{ type = 'toolCall'; name = 'read'; id = 'call_m58'; arguments = @{ path = 'red.png' } }
    $messages = @(
        @{ role = 'user'; content = 'M58BEFORE' }
        ($assistant + @{ stopReason = 'toolUse'; content = @($call) })
        @{ role = 'toolResult'; toolName = 'read'; toolCallId = $call.id; isError = $false; content = @($image) }
        ($assistant + @{ stopReason = 'stop'; content = @(@{ type = 'text'; text = 'M58AFTER' }) })
    )
    $parent = $null
    foreach ($message in $messages) {
        $id = [guid]::NewGuid().ToString('N').Substring(0, 8)
        $message.timestamp = $time.ToUnixTimeMilliseconds()
        @{ type = 'message'; id = $id; parentId = $parent; timestamp = $time.ToString('o'); message = $message } |
            ConvertTo-Json -Compress -Depth 8 | Add-Content $session
        $parent = $id
    }
    & $pi --offline --agent-dir $agent.FullName --session $session --no-approve --no-extensions --no-mcp `
        --no-skills --no-prompt-templates --no-themes --no-context-files
    if ($LASTEXITCODE) { throw "Pi exited with code $LASTEXITCODE" }
} finally {
    Pop-Location
    Remove-Item -LiteralPath $dir -Recurse -Force
}
