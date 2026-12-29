$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$queue = Join-Path $root '.media-server-update'
$readyFile = Join-Path $queue 'status.json'
$requestFile = Join-Path $queue 'request'
$logFile = Join-Path $queue 'update.log'
$utf8 = New-Object System.Text.UTF8Encoding($false)
$env:GIT_TERMINAL_PROMPT = '0'
$env:GCM_INTERACTIVE = 'Never'

function Get-DashboardActions {
    'export'
    'backup'
    'restore'
    if ((Test-Path -LiteralPath (Join-Path $root '.git')) -and
        (Get-Command git -ErrorAction SilentlyContinue)) {
        'update'
    }
}

function Write-UpdateState($state, $message) {
    $backupPath = Join-Path $root '.jellyfin-backups'
    $backups = @(Get-ChildItem -LiteralPath $backupPath -File -Filter 'jellyfin-backup-*.zip' -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -cmatch '^jellyfin-backup-[0-9]{14}\.zip$' -and -not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) } |
        Sort-Object Name -Descending | Select-Object -ExpandProperty Name)
    $payload = @{
        state = $state
        message = $message
        actions = $actions
        backups = $backups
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

function Invoke-UpdateCommand($stage, $program, $arguments) {
    Write-UpdateState 'running' $stage
    $logName = Split-Path $logFile -Leaf
    "[$([DateTimeOffset]::Now)] $stage" | Out-File -LiteralPath $logFile -Encoding utf8 -Append
    $command = Get-Command $program -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $command) { throw "${stage}: $program не найден." }

    $previous = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        & $command.Source @arguments 2>&1 |
            ForEach-Object { $_.ToString() } |
            Out-File -LiteralPath $logFile -Encoding utf8 -Append
        $code = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previous
    }
    if ($code -ne 0) { throw "${stage}: код выхода $code. Подробности в .media-server-update/$logName." }
}

function Deploy-MediaUpdate {
    . (Join-Path $root 'scripts/MediaRelease.ps1')
    $source = Get-MediaReleaseSource $root
    if (-not $source) { throw 'GitHub release repository is not configured.' }
    $tag = Get-LatestMediaReleaseTag $source.repository
    if (-not $tag) { return 'Опубликованных стабильных релизов пока нет.' }

    $revision = Sync-MediaRelease $root $source.remote $tag
    if (-not $revision) { return "Текущая установка уже содержит релиз $tag." }
    $versionPath = Join-Path $queue 'public/version.json'
    if (Test-Path -LiteralPath $versionPath -PathType Leaf) {
        $installed = Get-Content -LiteralPath $versionPath -Raw | ConvertFrom-Json
        if ($installed.commit -eq $revision -and $installed.tag -eq $tag) {
            return "Релиз $tag уже установлен."
        }
    }

    Invoke-UpdateCommand 'Проверка конфигурации Compose' 'docker' @('compose', '--profile', 'setup', 'config', '-q')

    # Retain the host startup lock while launching the selected release.
    $launcher = Join-Path $root 'Start-MediaServer.ps1'
    Invoke-UpdateCommand 'Запуск и настройка контейнеров' 'powershell.exe' @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
                                            '-File', $launcher, '-Unattended', '-FromUpdater')
    # Reload the bind-mounted update API before recording a successful deployment.
    Invoke-UpdateCommand 'Перезапуск апдейтера' 'docker' @('compose', 'up', '-d', '--no-deps', '--force-recreate', 'updater')
    & (Join-Path $root 'scripts/Write-DeployedVersion.ps1')
    [IO.File]::WriteAllText((Join-Path $queue 'deployed-revision'), $revision, $utf8)
    return "Медиасервер применил релиз $tag."
}

function Export-JellyfinSettings {
    $launcher = Join-Path $root 'Start-MediaServer.ps1'
    Invoke-UpdateCommand 'Экспорт настроек Jellyfin' 'powershell.exe' @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
                                            '-File', $launcher, '-FromUpdater', '-ExportJellyfin')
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
    $actions = @(Get-DashboardActions)
    $versionPath = Join-Path $queue 'public/version.json'
    $deployedFile = Join-Path $queue 'deployed-revision'
    if ('update' -in $actions -and -not [IO.File]::Exists($versionPath) -and [IO.File]::Exists($deployedFile)) {
        $current = git rev-parse HEAD
        if ($LASTEXITCODE -eq 0 -and $current -eq [IO.File]::ReadAllText($deployedFile)) {
            & (Join-Path $root 'scripts/Write-DeployedVersion.ps1')
        }
    }

    $state = 'idle'
    $message = 'Готов к работе.'
    if ([IO.File]::Exists($requestFile)) {
        $state = 'failed'
        $message = 'Предыдущий запрос был прерван. Можно повторить.'
        [IO.File]::Delete($requestFile)
    }
    while ([IO.File]::GetLastWriteTimeUtc($PSCommandPath) -eq $watcherVersion) {
        $actions = @(Get-DashboardActions)
        Write-UpdateState $state $message
        if ([IO.File]::Exists($requestFile)) {
            $queuedRequest = [IO.File]::ReadAllText($requestFile)
            $action = $queuedRequest.Trim()
            $archive = $null
            if (-not $action) {
                # The previous API used an empty file for updates.
                if (([DateTime]::UtcNow - [IO.File]::GetLastWriteTimeUtc($requestFile)).TotalSeconds -lt 3) {
                    Start-Sleep -Seconds 1
                    continue
                }
                $action = 'update'
            }
            if ($action.StartsWith('{') -and -not $queuedRequest.EndsWith("`n") -and
                ([DateTime]::UtcNow - [IO.File]::GetLastWriteTimeUtc($requestFile)).TotalSeconds -lt 3) {
                Start-Sleep -Seconds 1
                continue
            }
            $startLock = $null
            try {
                if ($action.StartsWith('{')) {
                    if (-not $queuedRequest.EndsWith("`n")) { throw 'Incomplete restore request.' }
                    $restore = ConvertFrom-Json -InputObject $queuedRequest
                    if ($restore.action -cne 'restore' -or $restore.archive -cnotmatch '^jellyfin-backup-[0-9]{14}\.zip$') {
                        throw 'Invalid Jellyfin restore request.'
                    }
                    $action = 'restore'
                    $archive = $restore.archive
                }
                if ($action -cnotin $actions) { throw 'This dashboard action is unavailable.' }
                $logFile = Join-Path $queue "$action.log"
                try {
                    $lockPath = Join-Path $root '.media-server-start.lock'
                    $startLock = [IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None')
                }
                catch [IO.IOException] {
                    throw 'The launcher is already busy. Try again after startup finishes.'
                }
                [IO.File]::WriteAllText($logFile, "Started at $([DateTimeOffset]::Now)`n", $utf8)
                if ($action -eq 'export') {
                    Write-UpdateState 'running' 'Сохраняются настройки Jellyfin.'
                    Export-JellyfinSettings
                    $message = 'Настройки Jellyfin сохранены в config/jellyfin.'
                }
                elseif ($action -eq 'backup') {
                    Write-UpdateState 'running' 'Создаётся резервная копия Jellyfin.'
                    $launcher = Join-Path $root 'Start-MediaServer.ps1'
                    Invoke-UpdateCommand 'powershell.exe' @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
                                                            '-File', $launcher, '-FromUpdater', '-BackupJellyfin')
                    $message = 'Резервная копия Jellyfin сохранена в .jellyfin-backups.'
                }
                elseif ($action -eq 'restore') {
                    Write-UpdateState 'running' 'Jellyfin восстанавливается из архива.'
                    $launcher = Join-Path $root 'Start-MediaServer.ps1'
                    Invoke-UpdateCommand 'powershell.exe' @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
                                                            '-File', $launcher, '-FromUpdater', '-RestoreJellyfin', $archive)
                    $message = 'Jellyfin восстановлен и перезапущен. Войди с учётной записью из архива.'
                }
                else {
                    Write-UpdateState 'running' 'Проверяется последний стабильный релиз.'
                    $message = Deploy-MediaUpdate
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
