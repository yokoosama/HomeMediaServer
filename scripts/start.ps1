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
        'updater', 'dashboard', 'release-worker', 'worker-refresh',
        # Log storage before collection and visualization.
        'loki', 'alloy', 'grafana',
        # Download client and indexers before the library managers.
        'qbittorrent', 'flaresolverr', 'prowlarr', 'radarr', 'sonarr', 'bazarr',
        # Playback before the request frontend.
        'jellyfin', 'jellyseerr'
    )
    $startupOrder = @($serviceOrder | Where-Object { $_ -in $services })
    $startupOrder += @($services | Where-Object { $_ -notin $serviceOrder -and $_ -notin @('setup', 'byparr') })
    $startupOrder += @($services | Where-Object { $_ -eq 'byparr' })

    for ($index = 0; $index -lt $startupOrder.Count; $index++) {
        $service = $startupOrder[$index]
        if ($index -gt 0) {
            Start-Sleep -Seconds $PauseSeconds
        }
        Write-Host "Starting $service"
        $wait = @()
        if ($service -ne 'byparr') {
            $wait = @('--wait', '--wait-timeout', '180')
        }
        docker @compose up -d @wait $service
        if ($LASTEXITCODE -ne 0) {
            throw "Could not start ${service}. See Docker Compose output above."
        }
    }
}
finally {
    Pop-Location
}
