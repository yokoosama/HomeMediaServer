$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$queue = Join-Path $root '.media-server-update'
$readyFile = Join-Path $queue 'status.json'
$requestFile = Join-Path $queue 'request'
$logFile = Join-Path $queue 'update.log'
$utf8 = New-Object System.Text.UTF8Encoding($false)
$env:GIT_TERMINAL_PROMPT = '0'
$env:GCM_INTERACTIVE = 'Never'

function Write-UpdateState($state, $message) {
    $payload = @{
        state = $state
        message = $message
        heartbeat = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    } | ConvertTo-Json -Compress
    $temporary = "$readyFile.tmp"
    [IO.File]::WriteAllText($temporary, $payload, $utf8)
    if ([IO.File]::Exists($readyFile)) {
        [IO.File]::Replace($temporary, $readyFile, [NullString]::Value)
    }
    else {
        [IO.File]::Move($temporary, $readyFile)
    }
}

function Invoke-UpdateCommand($program, $arguments) {
    $previous = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        & $program @arguments 2>&1 | Out-File -LiteralPath $logFile -Encoding utf8 -Append
        if ($LASTEXITCODE -ne 0) { throw "$program exited with code $LASTEXITCODE. See .media-server-update/update.log." }
    }
    finally {
        $ErrorActionPreference = $previous
    }
}

function Deploy-MediaUpdate {
    $startLock = $null
    try {
        $lockPath = Join-Path $root '.media-server-start.lock'
        try {
            $startLock = [IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None')
        }
        catch [IO.IOException] {
            throw 'The launcher is already busy. Try again after startup finishes.'
        }

        $changes = git status --porcelain
        if ($LASTEXITCODE -ne 0) { throw 'Git could not read this working tree.' }
        if ($changes) { throw 'Working tree has local changes. Commit them before updating.' }

        Invoke-UpdateCommand 'git' @('pull', '--ff-only')
        $revision = git rev-parse HEAD
        if ($LASTEXITCODE -ne 0) { throw 'Git could not read the updated revision.' }
        Invoke-UpdateCommand 'docker' @('compose', '--profile', 'setup', 'config', '-q')

        # Use the newly pulled launcher while retaining the host startup lock.
        $launcher = Join-Path $root 'Start-MediaServer.ps1'
        Invoke-UpdateCommand 'powershell.exe' @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
                                                '-File', $launcher, '-Unattended', '-FromUpdater')
        $deployedFile = Join-Path $queue 'deployed-revision'
        if (-not [IO.File]::Exists($deployedFile) -or [IO.File]::ReadAllText($deployedFile) -ne $revision) {
            # Refresh bind-mounted files even after a pull whose previous deployment failed.
            Invoke-UpdateCommand 'docker' @('compose', 'up', '-d', '--no-deps', '--force-recreate', 'dashboard', 'updater')
            [IO.File]::WriteAllText($deployedFile, $revision, $utf8)
        }
        & (Join-Path $root 'scripts/Write-DeployedVersion.ps1')
        return $revision.Substring(0, 7)
    }
    finally {
        if ($null -ne $startLock) { $startLock.Dispose() }
    }
}

Push-Location $root
$watcherLock = $null
$watcherVersion = [IO.File]::GetLastWriteTimeUtc($PSCommandPath)
try {
    try {
        $watcherLock = [IO.File]::Open((Join-Path $queue 'watcher.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
    }
    catch [IO.IOException] {
        if (($_.Exception.GetBaseException().HResult -band 0xffff) -ne 32) { throw }
        return
    }

    # The previous worker can deploy this change before reloading its own script.
    $versionPath = Join-Path $queue 'public/version.json'
    $deployedFile = Join-Path $queue 'deployed-revision'
    if (-not [IO.File]::Exists($versionPath) -and [IO.File]::Exists($deployedFile)) {
        $current = git rev-parse HEAD
        if ($LASTEXITCODE -eq 0 -and $current -eq [IO.File]::ReadAllText($deployedFile)) {
            & (Join-Path $root 'scripts/Write-DeployedVersion.ps1')
        }
    }

    $state = 'idle'
    $message = 'Готов к обновлению.'
    if ([IO.File]::Exists($requestFile)) {
        $state = 'failed'
        $message = 'Предыдущий запрос был прерван. Можно повторить обновление.'
        [IO.File]::Delete($requestFile)
    }
    while ([IO.File]::GetLastWriteTimeUtc($PSCommandPath) -eq $watcherVersion) {
        Write-UpdateState $state $message
        if ([IO.File]::Exists($requestFile)) {
            Write-UpdateState 'running' 'Выполняется git pull и запуск Docker Compose.'
            [IO.File]::WriteAllText($logFile, "Update started at $([DateTimeOffset]::Now)`n", $utf8)
            try {
                $revision = Deploy-MediaUpdate
                $state = 'succeeded'
                $message = "Медиасервер применил коммит $revision."
            }
            catch {
                $state = 'failed'
                $message = $_.Exception.Message
            }
            finally {
                [IO.File]::Delete($requestFile)
                Write-UpdateState $state $message
            }
        }
        Start-Sleep -Seconds 3
    }
}
finally {
    if ($null -ne $watcherLock) { $watcherLock.Dispose() }
    Pop-Location
}

# Reload the host worker itself after Git replaces its script.
if (Test-Path -LiteralPath $PSCommandPath) {
    Start-Process powershell.exe -WindowStyle Hidden -ArgumentList "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$PSCommandPath`""
}
