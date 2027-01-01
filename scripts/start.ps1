param(
    [ValidateRange(0, 60)]
    [int]$PauseSeconds = 5
)

$ErrorActionPreference = 'Stop'
Push-Location (Join-Path $PSScriptRoot '..')
try {
    $compose = @('compose', '--parallel', '1', '--env-file', '.env.example')
    if (Test-Path -LiteralPath '.env' -PathType Leaf) {
        $compose += @('--env-file', '.env')
    }

    $services = @(docker @compose config --services)
    if ($LASTEXITCODE -ne 0) {
        throw 'Docker Compose could not read the installation configuration.'
    }

    $serviceOrder = @(
        # Management and release updates.
        'updater', 'dashboard', 'release-worker',
        # Log storage before collection and visualization.
        'loki', 'alloy', 'grafana',
        # Download client and indexers before the library managers.
        'qbittorrent', 'flaresolverr', 'prowlarr', 'radarr', 'sonarr', 'bazarr',
        # Playback before the request frontend.
        'jellyfin', 'jellyseerr'
    )
    $startupOrder = @($serviceOrder | Where-Object { $_ -in $services })
    $startupOrder += @($services | Where-Object { $_ -notin $serviceOrder -and $_ -notin @('setup', 'byparr', 'worker-refresh') })
    $startupOrder += @($services | Where-Object { $_ -eq 'byparr' })

    for ($index = 0; $index -lt $startupOrder.Count; $index++) {
        $service = $startupOrder[$index]
        if ($index -gt 0) {
            Start-Sleep -Seconds $PauseSeconds
        }
        Write-Host "Starting $service"
        $wait = @()
        if ($service -ne 'byparr') {
            $timeoutSeconds = if ($service -eq 'jellyseerr') { '300' } else { '180' }
            $wait = @('--wait', '--wait-timeout', $timeoutSeconds)
        }
        docker @compose up -d @wait $service
        if ($LASTEXITCODE -ne 0) {
            if ($service -eq 'jellyseerr') {
                Write-Warning 'Seerr did not report readiness. Setup will continue with the other services.'
            }
            else {
                throw "Could not start ${service}. See Docker Compose output above."
            }
        }
    }

    Write-Host 'Configuring HomeMediaServer'
    docker @compose exec -T release-worker dotnet /app/HomeMediaServer.Updater.dll --configure
    $setupExitCode = $LASTEXITCODE
    docker @compose up -d worker-refresh
    if ($setupExitCode -ne 0) {
        throw 'Automatic setup failed. See the output above.'
    }
    if ($LASTEXITCODE -ne 0) {
        throw 'Could not start worker-refresh. See Docker Compose output above.'
    }
}
finally {
    Pop-Location
}
