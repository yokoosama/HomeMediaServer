param([switch]$Unattended, [switch]$ExportJellyfin, [switch]$FromUpdater, [switch]$BackupJellyfin, [string]$RestoreJellyfin)

$ErrorActionPreference = 'Stop'
$autoTvMarker = '# Enable Jellyfin on the LAN after successful setup.'
$utf8 = New-Object System.Text.UTF8Encoding($false)

function New-SetupPassword {
    $generator = [Security.Cryptography.RandomNumberGenerator]::Create()
    try {
        $bytes = New-Object byte[] 18
        $generator.GetBytes($bytes)
        return [BitConverter]::ToString($bytes).Replace('-', '').ToLowerInvariant()
    }
    finally {
        $generator.Dispose()
    }
}

function Get-HomeNetworkAddress {
    try {
        $interfaces = [System.Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces()
        foreach ($interface in $interfaces) {
            if ($interface.OperationalStatus -ne 'Up') { continue }

            $properties = $interface.GetIPProperties()
            $gateway = $properties.GatewayAddresses | Where-Object {
                $_.Address.AddressFamily -eq 'InterNetwork' -and -not $_.Address.Equals([System.Net.IPAddress]::Any)
            }
            if (-not $gateway) { continue }

            foreach ($unicast in $properties.UnicastAddresses) {
                $address = $unicast.Address.IPAddressToString
                if ($address -match '^(10\.|192\.168\.|172\.(1[6-9]|2[0-9]|3[01])\.)') {
                    return $address
                }
            }
        }
    }
    catch [System.Net.NetworkInformation.NetworkInformationException] {
        Write-Warning 'Windows could not enumerate network addresses. See README for manual TV connection.'
    }
}

if (-not (Get-Command docker -ErrorAction SilentlyContinue)) {
    throw 'Install Docker Desktop, then run this launcher again.'
}

Push-Location $PSScriptRoot
$startLock = $null
try {
    if (-not $FromUpdater) {
        try {
            $lockPath = Join-Path $PSScriptRoot '.media-server-start.lock'
            $startLock = [IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None')
        }
        catch [IO.IOException] {
            # Windows sharing violation: another launcher owns the file handle.
            if (($_.Exception.GetBaseException().HResult -band 0xffff) -ne 32) { throw }
            Write-Host 'Media server startup is already running.'
            return
        }
    }

    $dockerDeadline = (Get-Date).AddSeconds(120)
    do {
        $dockerOs = docker info --format '{{.OSType}}' 2>$null
        if ($LASTEXITCODE -eq 0) { break }
        if (-not $Unattended -or (Get-Date) -ge $dockerDeadline) { break }
        Start-Sleep -Seconds 3
    } while ($true)

    if ($LASTEXITCODE -ne 0 -or $dockerOs -ne 'linux') {
        throw 'Start Docker Desktop in Linux containers mode, then run this launcher again.'
    }

    $envPath = Join-Path $PSScriptRoot '.env'
    if ($RestoreJellyfin) {
        if (-not (Test-Path -LiteralPath $envPath)) {
            throw 'Restore requires an existing .env and a running Jellyfin server.'
        }
        if ($RestoreJellyfin -cnotmatch '^jellyfin-backup-[0-9]{14}\.zip$') {
            throw 'Invalid Jellyfin backup archive name.'
        }
        $backupPath = Join-Path $PSScriptRoot '.jellyfin-backups'
        $source = Get-Item -LiteralPath (Join-Path $backupPath $RestoreJellyfin)
        if ($source.PSIsContainer -or ($source.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Select a local Jellyfin backup ZIP.'
        }
        $container = docker compose ps -q jellyfin
        if ($LASTEXITCODE -ne 0 -or -not $container) { throw 'Jellyfin is not running.' }

        $backupDir = '/config/data/data/backups'
        $temporary = "$backupDir/$RestoreJellyfin.$([Guid]::NewGuid().ToString('N')).partial"
        docker compose exec -T jellyfin mkdir -p $backupDir
        if ($LASTEXITCODE -ne 0) { throw 'Could not create the backup directory in Jellyfin.' }
        try {
            docker compose cp $source.FullName "jellyfin:${temporary}"
            if ($LASTEXITCODE -ne 0) { throw 'Could not copy the archive to Jellyfin.' }
            docker compose exec -T jellyfin mv -f $temporary "$backupDir/$RestoreJellyfin"
            if ($LASTEXITCODE -ne 0) { throw 'Could not place the archive in the Jellyfin backup directory.' }
        }
        finally {
            docker compose exec -T jellyfin rm -f $temporary
        }
        $requestedAt = [DateTimeOffset]::UtcNow.ToString('o')
        docker compose run --rm --no-deps -T setup python /setup.py restore-jellyfin $RestoreJellyfin
        if ($LASTEXITCODE -ne 0) { throw 'Jellyfin did not accept the restore request.' }

        $deadline = (Get-Date).AddMinutes(15)
        do {
            $restoreLog = docker logs --since $requestedAt $container
            if ($LASTEXITCODE -eq 0 -and ($restoreLog -join "`n") -match
                '(?s)Restored Jellyfin system from .*?Main: Startup complete') {
                return
            }
            Start-Sleep -Seconds 3
        } while ((Get-Date) -lt $deadline)
        throw 'Jellyfin accepted the archive but did not confirm a successful restore and startup. Check the Jellyfin container logs.'
    }
    if ($BackupJellyfin) {
        if (-not (Test-Path -LiteralPath $envPath)) {
            throw 'Backup requires an existing .env and a running Jellyfin server.'
        }
        $target = Join-Path $PSScriptRoot '.jellyfin-backups'
        [IO.Directory]::CreateDirectory($target) | Out-Null
        $result = docker compose run --rm --no-deps -T setup python /setup.py backup-jellyfin
        if ($LASTEXITCODE -ne 0) { throw 'Could not create Jellyfin backup.' }
        $archive = ($result -join "`n").Trim()
        if ($archive -cnotmatch '^/config/data/(?:data/)?backups/jellyfin-backup-[0-9]{14}\.zip$') {
            throw 'Jellyfin returned an unexpected backup archive path.'
        }
        $destination = Join-Path $target ([IO.Path]::GetFileName($archive))
        $temporary = "$destination.$([Guid]::NewGuid().ToString('N')).partial"
        try {
            docker compose cp "jellyfin:${archive}" $temporary
            if ($LASTEXITCODE -ne 0) { throw 'Could not copy Jellyfin backup to the host.' }
            [IO.File]::Move($temporary, $destination)
        }
        finally {
            [IO.File]::Delete($temporary)
        }
        Write-Host "Jellyfin backup saved to $destination"
        return
    }
    if ($ExportJellyfin) {
        if (-not (Test-Path -LiteralPath $envPath)) {
            throw 'Export requires an existing .env and a running Jellyfin server.'
        }
        $snapshotJson = docker compose run --rm --no-deps -T setup python /setup.py export-jellyfin
        if ($LASTEXITCODE -ne 0) { throw 'Could not export Jellyfin preferences.' }
        $snapshot = ($snapshotJson -join "`n") | ConvertFrom-Json
        $target = Join-Path $PSScriptRoot 'config/jellyfin'
        [IO.Directory]::CreateDirectory($target) | Out-Null
        $branding = $snapshot.branding | ConvertTo-Json -Depth 10
        $preferences = $snapshot.user | ConvertTo-Json -Depth 10
        [IO.File]::WriteAllText((Join-Path $target 'branding.json'), ($branding + "`n"), $utf8)
        [IO.File]::WriteAllText((Join-Path $target 'custom.css'), [string]$snapshot.css, $utf8)
        [IO.File]::WriteAllText((Join-Path $target 'user.json'), ($preferences + "`n"), $utf8)
        $libraries = $snapshot.libraries | ConvertTo-Json -Depth 20
        [IO.File]::WriteAllText((Join-Path $target 'libraries.json'), ($libraries + "`n"), $utf8)
        $server = $snapshot.server | ConvertTo-Json -Depth 30
        [IO.File]::WriteAllText((Join-Path $target 'server.json'), ($server + "`n"), $utf8)
        Write-Host "Exported Jellyfin preferences to $target"
        return
    }
    if (-not (Test-Path -LiteralPath $envPath)) {
        $mediaRoot = 'D:/dem0n/media'
        if (-not (Test-Path -LiteralPath 'D:/' -PathType Container)) {
            $mediaRoot = './media'
        }
        $template = [IO.File]::ReadAllText((Join-Path $PSScriptRoot '.env.example'))
        $template = $template.Replace('MEDIA_ROOT=D:/dem0n/media', "MEDIA_ROOT='$mediaRoot'")
        $template = $template.Replace('QBITTORRENT_PASSWORD=', ('QBITTORRENT_PASSWORD=' + (New-SetupPassword)))
        $template = $template.Replace('JELLYFIN_ADMIN_PASSWORD=', ('JELLYFIN_ADMIN_PASSWORD=' + (New-SetupPassword)))
        [IO.File]::WriteAllText($envPath, ($template.TrimEnd() + "`n`n$autoTvMarker`n"), $utf8)
        Write-Host "Created .env with generated passwords. Media folder: $mediaRoot"
    }

    $config = docker compose config --format json | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0) { throw 'Could not read Compose configuration.' }

    $mediaRoot = ($config.services.radarr.volumes | Where-Object { $_.target -eq '/data' }).source
    foreach ($folder in 'movies', 'anime', 'tvshows', 'torrents') {
        $path = Join-Path $mediaRoot $folder
        if (-not (Test-Path -LiteralPath $path -PathType Container)) {
            New-Item -ItemType Directory -Path $path -Force | Out-Null
        }
    }

    $versionDirectory = Join-Path $PSScriptRoot '.media-server-update/public'
    [IO.Directory]::CreateDirectory($versionDirectory) | Out-Null
    $dashboardStamp = Join-Path $PSScriptRoot '.media-server-update/dashboard-files'
    $dashboardFiles = @(
        (Join-Path $PSScriptRoot 'dashboard/index.html.template')
        (Join-Path $PSScriptRoot 'dashboard/default.conf')
    )
    $dashboardFingerprint = (Get-FileHash -LiteralPath $dashboardFiles).Hash -join ':'
    if (-not [IO.File]::Exists($dashboardStamp) -or [IO.File]::ReadAllText($dashboardStamp) -ne $dashboardFingerprint) {
        $runningDashboard = docker compose ps --status running -q dashboard
        if ($LASTEXITCODE -ne 0) { throw 'Could not check the dashboard container.' }
        if ($runningDashboard) {
            docker compose up -d --force-recreate --no-deps dashboard
            if ($LASTEXITCODE -ne 0) { throw 'Could not refresh the dashboard.' }
        }
    }

    $coreServices = @($config.services.PSObject.Properties.Name | Where-Object { $_ -notin @('jellyseerr', 'byparr', 'setup') })
    docker compose up -d --wait --wait-timeout 180 @coreServices
    if ($LASTEXITCODE -ne 0) {
        $composeExitCode = $LASTEXITCODE
        docker compose ps --all
        throw "Docker Compose exited with code $composeExitCode. See the Docker error and service statuses above."
    }

    [IO.File]::WriteAllText($dashboardStamp, $dashboardFingerprint, $utf8)

    if (-not $FromUpdater) {
        $queue = Join-Path $PSScriptRoot '.media-server-update'
        [IO.Directory]::CreateDirectory($queue) | Out-Null
        $updateConfig = docker compose --profile updater config --format json | ConvertFrom-Json
        if ($LASTEXITCODE -eq 0) {
            if (-not $updateConfig.services.updater.environment.UPDATER_PASSWORD) {
                $passwordLine = "UPDATER_PASSWORD=$(New-SetupPassword)"
                $contents = [IO.File]::ReadAllText($envPath)
                if ($contents -match '(?m)^UPDATER_PASSWORD=.*$') {
                    $contents = $contents -replace '(?m)^UPDATER_PASSWORD=.*$', $passwordLine
                }
                else {
                    $contents = $contents.TrimEnd() + "`n`n$passwordLine`n"
                }
                [IO.File]::WriteAllText($envPath, $contents, $utf8)
            }
            docker compose up -d --no-deps updater
            if ($LASTEXITCODE -eq 0) {
                $watcher = Join-Path $PSScriptRoot 'updater/Watch-MediaUpdates.ps1'
                Start-Process powershell.exe -WindowStyle Hidden -ArgumentList "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$watcher`""
            }
            else {
                Write-Warning 'Dashboard updater could not start.'
            }
        }
        else {
            Write-Warning 'Could not read dashboard updater configuration.'
        }
    }

    docker compose up -d --no-deps jellyseerr
    if ($LASTEXITCODE -ne 0) {
        Write-Warning 'Seerr could not start. Jellyfin and the other media services can still run.'
    }

    docker compose up -d --no-deps byparr
    if ($LASTEXITCODE -ne 0) {
        Write-Warning 'Byparr could not start. Jellyfin and the other media services can still run.'
    }

    $setupConfig = docker compose --profile setup config --format json | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0) { throw 'Could not read setup configuration.' }
    $setupEnv = $setupConfig.services.setup.environment
    if ($setupEnv.QBITTORRENT_PASSWORD -or $setupEnv.JELLYFIN_ADMIN_PASSWORD -or
        $setupEnv.ARR_ADMIN_PASSWORD -or $setupEnv.RUTRACKER_USERNAME -or $setupEnv.RUTRACKER_PASSWORD) {
        $previousPassword = $env:QBITTORRENT_INITIAL_PASSWORD
        try {
            $initialPassword = $setupEnv.QBITTORRENT_INITIAL_PASSWORD
            if ($setupEnv.QBITTORRENT_PASSWORD -and
                (-not $initialPassword -or $initialPassword -ceq $setupEnv.QBITTORRENT_PASSWORD)) {
                $logs = docker compose logs --no-color qbittorrent
                $temporaryPasswords = [regex]::Matches(($logs -join "`n"), 'temporary password is provided for this session:\s*(\S+)')
                if ($temporaryPasswords.Count -gt 0) {
                    $env:QBITTORRENT_INITIAL_PASSWORD = $temporaryPasswords[$temporaryPasswords.Count - 1].Groups[1].Value
                }
            }
            docker compose run --rm --no-deps setup
            if ($LASTEXITCODE -ne 0) { throw 'Integration setup failed. The media services are still running.' }
            if ($setupEnv.JELLYFIN_ADMIN_PASSWORD) {
                docker compose run --rm --no-deps -T setup python -u /setup.py setup-jellyfin-enhanced
                if ($LASTEXITCODE -eq 10) {
                    docker compose restart jellyfin
                    if ($LASTEXITCODE -eq 0) {
                        docker compose run --rm --no-deps -T setup python -u /setup.py configure-jellyfin-enhanced
                    }
                }
                if ($LASTEXITCODE -ne 0) {
                    Write-Warning 'Jellyfin Enhanced setup did not complete. Check the message above.'
                }
            }
        }
        finally {
            $env:QBITTORRENT_INITIAL_PASSWORD = $previousPassword
        }
    }
    else {
        Write-Host 'Set QBITTORRENT_PASSWORD and JELLYFIN_ADMIN_PASSWORD in .env to enable automatic setup.'
    }

    $lanAddress = Get-HomeNetworkAddress
    $envContents = [IO.File]::ReadAllText($envPath)
    if ($lanAddress -and $setupEnv.JELLYFIN_ADMIN_PASSWORD -and $envContents.Contains($autoTvMarker)) {
        $previousBindIp = $env:JELLYFIN_BIND_IP
        try {
            $env:JELLYFIN_BIND_IP = '0.0.0.0'
            docker compose up -d --no-deps jellyfin dashboard
            if ($LASTEXITCODE -ne 0) { throw 'Could not publish Jellyfin and the dashboard on the local network.' }
        }
        finally {
            $env:JELLYFIN_BIND_IP = $previousBindIp
        }
        $updated = $envContents.Replace($autoTvMarker, 'JELLYFIN_BIND_IP=0.0.0.0')
        [IO.File]::WriteAllText($envPath, $updated, $utf8)
        $config = docker compose config --format json | ConvertFrom-Json
        if ($LASTEXITCODE -ne 0) { throw 'Could not read Compose configuration.' }
    }

    if (-not $FromUpdater) {
        & (Join-Path $PSScriptRoot 'scripts/Write-DeployedVersion.ps1')
    }

    $dashboardPort = $config.services.dashboard.ports[0].published
    $jellyfinPort = $config.services.jellyfin.ports | Where-Object { $_.target -eq 8096 }
    Write-Host "Dashboard: http://localhost:$dashboardPort"
    if ($lanAddress -and $jellyfinPort.host_ip -in @('0.0.0.0', $lanAddress)) {
        Write-Host ('Jellyfin on TV: http://{0}:{1}' -f $lanAddress, $jellyfinPort.published)
        Write-Host ('Dashboard on LAN: http://{0}:{1}' -f $lanAddress, $dashboardPort)
        Write-Host ("Jellyfin username: {0}. Password: JELLYFIN_ADMIN_PASSWORD in .env" -f $setupEnv.JELLYFIN_ADMIN_USER)
    }
    elseif (-not $lanAddress) {
        Write-Host 'No private IPv4 address with a default gateway found. See README for manual TV connection.'
    }
}
finally {
    if ($null -ne $startLock) { $startLock.Dispose() }
    Pop-Location
}
