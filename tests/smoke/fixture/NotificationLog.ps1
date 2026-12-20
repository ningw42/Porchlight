function Read-NotificationLog($path) {
    Get-Content -LiteralPath $path | ConvertFrom-Json | ForEach-Object {
        if ($_.PSObject.Properties.Name -match '^(address|title|machineId|localId)$' -or
            ($_ | ConvertTo-Json -Compress) -match 'ScopeJobs|private-|remote sibling|build logs') {
            throw 'A display address, backend ID component or private terminal text reached the notification log'
        }
        $_
    }
}
