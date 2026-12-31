# Сервисы

Порты, монтирования и параметры медиастека заданы в [AppHost](../../src/AppHost/AppHost.cs), который генерирует Compose. Мониторинг описан в [отдельном файле Compose](../../src/Monitoring/compose.yml). Настройки через API применяет [setup](setup.md). Общие параметры `MEDIA_ROOT`, `TZ`, `PUID`, `PGID`, `LAN_BIND_IP`, `COMPOSE_PROJECT_NAME` и `DOCKER_SOCKET` описаны в [инструкции по установке](../installation.md).

| Сервис Compose | Инструкция |
| --- | --- |
| `jellyfin` | [Jellyfin](jellyfin.md) |
| `jellyseerr` | [Seerr](seerr.md) |
| `radarr` | [Radarr](radarr.md) |
| `sonarr` | [Sonarr](sonarr.md) |
| `bazarr` | [Bazarr и синхронизация субтитров](bazarr.md) |
| `prowlarr` | [Prowlarr](prowlarr.md) |
| `qbittorrent` | [qBittorrent](qbittorrent.md) |
| `flaresolverr` | [FlareSolverr](flaresolverr.md) |
| `byparr` | [Byparr](byparr.md) |
| `dashboard` | [Дашборд](dashboard.md) |
| `updater` | [API дашборда](updater.md) |
| `release-worker` | [Обновление и обслуживание](release-worker.md) |
| `worker-refresh` | [Пересборка обновлятора](worker-refresh.md) |
| `setup` | [Автоматическая настройка](setup.md) |
| `grafana` | [Grafana](grafana.md) |
| `loki` | [Loki](loki.md) |
| `alloy` | [Alloy](alloy.md) |
