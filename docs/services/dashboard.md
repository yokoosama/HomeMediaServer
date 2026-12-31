# Дашборд

Открой [дашборд](http://localhost:8080) на сервере. Он показывает версию установки, даёт ссылки на веб-интерфейсы и отправляет команды обновления и обслуживания Jellyfin в [API](updater.md).

- `DASHBOARD_PORT` — внешний порт, по умолчанию `8080`. Nginx слушает порт `80` в контейнере.
- `JELLYFIN_BIND_IP` задаёт привязку. По умолчанию используется `LAN_BIND_IP` (`127.0.0.1`).
- Ссылка **Логи** ведёт в [Grafana](grafana.md) на порт `GRAFANA_PORT` (по умолчанию `3000`).
- `JELLYFIN_PORT`, `SEERR_PORT`, `QBITTORRENT_PORT`, `RADARR_PORT`, `SONARR_PORT` и `PROWLARR_PORT` подставляются в ссылки. Имя хоста берётся из адреса дашборда.

Compose монтирует [HTML-шаблон](../../dashboard/index.html.template), [конфигурацию Nginx](../../dashboard/default.conf) и файлы версии из `.media-server-update/public` только для чтения. После изменения портов примени конфигурацию через `docker compose up -d`.
