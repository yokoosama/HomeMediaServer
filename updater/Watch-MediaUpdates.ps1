$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$queue = Join-Path $root '.media-server-update'
$readyFile = Join-Path $queue 'status.json'
$requestFile = Join-Path $queue 'request'
$logFile = Join-Path $queue 'update.log'
$utf8 = New-Object System.Text.UTF8Encoding($false)
$env:GIT_TERMINAL_PROMPT = '0'
$env:GCM_INTERACTIVE = 'Never'

function Write-UpdateState($state, $message, $url) {
    $payload = @{
        state = $state
        message = $message
        url = $url
        actions = @('update', 'export')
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

function Invoke-UpdateCommand($program, $arguments, [switch]$Capture) {
    $previous = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        if ($Capture) {
            $lines = & $program @arguments 2>&1
            $code = $LASTEXITCODE
            $lines | Out-File -LiteralPath $logFile -Encoding utf8 -Append
            if ($code -eq 0) { return $lines }
        }
        else {
            & $program @arguments 2>&1 | Out-File -LiteralPath $logFile -Encoding utf8 -Append
            $code = $LASTEXITCODE
            if ($code -eq 0) { return }
        }
        throw "$program exited with code $code. See the latest log in .media-server-update."
    }
    finally {
        $ErrorActionPreference = $previous
    }
}

function Deploy-MediaUpdate {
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
        # The launcher refreshes the dashboard. Reload the bind-mounted update API as well.
        Invoke-UpdateCommand 'docker' @('compose', 'up', '-d', '--no-deps', '--force-recreate', 'updater')
        [IO.File]::WriteAllText($deployedFile, $revision, $utf8)
    }
    & (Join-Path $root 'scripts/Write-DeployedVersion.ps1')
    return $revision.Substring(0, 7)
}

function Export-JellyfinPullRequest {
    if (-not (Get-Command gh -ErrorAction SilentlyContinue)) {
        throw 'Install GitHub CLI and sign in with gh auth login before exporting.'
    }
    Invoke-UpdateCommand 'gh' @('auth', 'status', '--hostname', 'github.com')
    $remote = git remote get-url origin
    if ($LASTEXITCODE -ne 0) { throw 'Could not read the origin remote.' }
    $match = [regex]::Match($remote,
        '^(?:https://github[.]com/|git@github[.]com:|ssh://git@github[.]com/)(?<repo>[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+?)(?:[.]git)?/?$')
    if (-not $match.Success) { throw 'The origin remote must point to a repository on github.com.' }
    $repo = $match.Groups['repo'].Value
    Invoke-UpdateCommand 'git' @('fetch', 'origin', 'refs/heads/main:refs/remotes/origin/main')

    $suffix = [Guid]::NewGuid().ToString('N').Substring(0, 8)
    $branch = "export/jellyfin-settings-$(Get-Date -Format yyyyMMdd-HHmmss)-$suffix"
    $worktree = Join-Path ([IO.Path]::GetTempPath()) "media-server-export-$suffix"
    Invoke-UpdateCommand 'git' @('worktree', 'add', '-b', $branch, $worktree, 'origin/main')
    try {
        $launcher = Join-Path $root 'Start-MediaServer.ps1'
        $directory = Join-Path $worktree 'config/jellyfin'
        Invoke-UpdateCommand 'powershell.exe' @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
            '-File', $launcher, '-FromUpdater', '-ExportJellyfin', '-ExportDirectory', $directory)

        Invoke-UpdateCommand 'git' @('-C', $worktree, 'add', '--',
            'config/jellyfin/branding.json', 'config/jellyfin/custom.css', 'config/jellyfin/user.json')
        git -C $worktree diff --cached --quiet
        if ($LASTEXITCODE -eq 0) { return }
        if ($LASTEXITCODE -ne 1) { throw 'Could not compare the exported settings with main.' }

        $commitArgs = @('-C', $worktree)
        git -C $worktree var GIT_AUTHOR_IDENT 2>$null | Out-Null
        $authorReady = $LASTEXITCODE -eq 0
        git -C $worktree var GIT_COMMITTER_IDENT 2>$null | Out-Null
        if (-not $authorReady -or $LASTEXITCODE -ne 0) {
            $accountJson = gh api user --jq '{id,login}'
            if ($LASTEXITCODE -ne 0) { throw 'Could not read the GitHub account for the commit author.' }
            $account = $accountJson | ConvertFrom-Json
            $commitArgs += @('-c', "user.name=$($account.login)",
                             '-c', "user.email=$($account.id)+$($account.login)@users.noreply.github.com")
        }
        Invoke-UpdateCommand 'git' ($commitArgs + @('commit', '-m', 'Export Jellyfin preferences'))
        Invoke-UpdateCommand 'git' @('-C', $worktree, 'push', 'origin', "HEAD:refs/heads/$branch")
        $result = Invoke-UpdateCommand 'gh' @('pr', 'create', '--repo', $repo, '--base', 'main', '--head', $branch,
            '--draft', '--title', 'Export Jellyfin preferences', '--body',
            'Jellyfin appearance and portable user preferences exported from the media server dashboard.') -Capture
        $linkPattern = '^https://github[.]com/' + [regex]::Escape($repo) + '/pull/[0-9]+$'
        $url = $result | ForEach-Object { "$_".Trim() } | Where-Object { $_ -match $linkPattern } | Select-Object -Last 1
        if (-not $url) { throw 'GitHub CLI did not return a PR link. Check .media-server-update/export.log.' }
        return $url
    }
    finally {
        Invoke-UpdateCommand 'git' @('worktree', 'remove', '--force', $worktree)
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
    $message = 'Готов к обновлению или экспорту.'
    $url = $null
    if ([IO.File]::Exists($requestFile)) {
        $state = 'failed'
        $message = 'Предыдущий запрос был прерван. Можно повторить.'
        [IO.File]::Delete($requestFile)
    }
    while ([IO.File]::GetLastWriteTimeUtc($PSCommandPath) -eq $watcherVersion) {
        Write-UpdateState $state $message $url
        if ([IO.File]::Exists($requestFile)) {
            $action = [IO.File]::ReadAllText($requestFile).Trim()
            if (-not $action) {
                # The previous API used an empty file for updates.
                if (([DateTime]::UtcNow - [IO.File]::GetLastWriteTimeUtc($requestFile)).TotalSeconds -lt 3) {
                    Start-Sleep -Seconds 1
                    continue
                }
                $action = 'update'
            }
            $url = $null
            $startLock = $null
            $logName = if ($action -eq 'export') { 'export.log' } else { 'update.log' }
            $logFile = Join-Path $queue $logName
            try {
                if ($action -cnotin @('update', 'export')) { throw 'Unsupported dashboard request.' }
                try {
                    $lockPath = Join-Path $root '.media-server-start.lock'
                    $startLock = [IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None')
                }
                catch [IO.IOException] {
                    throw 'The launcher is already busy. Try again after startup finishes.'
                }
                [IO.File]::WriteAllText($logFile, "Started at $([DateTimeOffset]::Now)`n", $utf8)
                if ($action -eq 'export') {
                    Write-UpdateState 'running' 'Экспортируются настройки Jellyfin и создаётся черновик PR.'
                    $url = Export-JellyfinPullRequest
                    $message = if ($url) { 'Черновик PR создан.' } else { 'Настройки уже совпадают с main.' }
                }
                else {
                    Write-UpdateState 'running' 'Выполняется git pull и запуск Docker Compose.'
                    $revision = Deploy-MediaUpdate
                    $message = "Медиасервер применил коммит $revision."
                }
                $state = 'succeeded'
            }
            catch {
                $state = 'failed'
                $message = $_.Exception.Message
            }
            finally {
                if ($null -ne $startLock) { $startLock.Dispose() }
                [IO.File]::Delete($requestFile)
                Write-UpdateState $state $message $url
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
