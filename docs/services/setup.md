# Автоматическая настройка

`setup` — одноразовый контейнер с профилем `setup`. После запуска стека выполни из папки установки:

```sh
docker compose run --rm --no-deps -T setup
```

Compose передаёт значения из `.env`. В инструкции каждого сервиса есть назначение параметров.

| Этап | Что применяется |
| --- | --- |
| [qBittorrent](qbittorrent.md) | Пароль и пути загрузок при заданном `QBITTORRENT_PASSWORD`. |
| [Radarr](radarr.md) и [Sonarr](sonarr.md) | Корневые папки, а при заданном пароле qBittorrent также клиент загрузок, удаление обработанных раздач и синхронизация с Prowlarr. |
| [Jellyfin](jellyfin.md) и [Seerr](seerr.md) | Администратор и конфигурация Jellyfin при заданном `JELLYFIN_ADMIN_PASSWORD`, затем настройки связей Seerr. Для плагина Jellyfin Enhanced есть отдельная команда. |
| [Prowlarr](prowlarr.md) | RuTracker при заданных `RUTRACKER_USERNAME` и `RUTRACKER_PASSWORD`. |
| Radarr, Sonarr и Prowlarr | Форма входа при наличии итогового пароля из `ARR_ADMIN_PASSWORD` или `JELLYFIN_ADMIN_PASSWORD`. |

`config/jellyfin` монтируется в `/desired/jellyfin` только для чтения. Из томов Radarr, Sonarr, Prowlarr и Seerr контейнер читает конфигурацию для работы с API. Журнал записывается в том `setup-logs` и доступен в [Grafana](grafana.md) после удаления контейнера.
