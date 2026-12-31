# Домашний медиасервер

HomeMediaServer разворачивает домашнюю медиатеку через Docker Compose на Windows, Linux и macOS. Jellyfin показывает локальные фильмы, сериалы и аниме на телевизоре и телефоне. Seerr принимает запросы на добавление контента, а Radarr и Sonarr организуют поиск, загрузку и импорт файлов. Через дашборд можно открыть сервисы, обновить установку и сохранить резервную копию Jellyfin.

## Как это работает

```mermaid
flowchart LR
    User["Телефон или браузер"] -->|Запрос| Seerr
    Seerr -->|Фильмы| Radarr
    Seerr -->|Сериалы и аниме| Sonarr
    Radarr -->|Поиск| Prowlarr
    Sonarr -->|Поиск| Prowlarr
    Prowlarr -->|Запросы к трекерам| Indexers["Индексаторы"]
    Radarr -->|Задание| QB[qBittorrent]
    Sonarr -->|Задание| QB
    QB -->|Загрузка| Torrents["media/torrents"]
    Torrents -->|Импорт через Radarr или Sonarr| Library["Фильмы, сериалы и аниме"]
    Library --> Jellyfin
    Jellyfin -->|Просмотр| Screen["Телевизор или телефон"]
```

## Документация

- [Установка и доступ из домашней сети](docs/installation.md)
- [Справочник переменных `.env`](docs/environment.md)
- [Настройка сервисов и справочник параметров](docs/services/README.md)
- [Обновление и переход со старых версий](docs/updates.md)
- [Экспорт, резервные копии и восстановление Jellyfin](docs/jellyfin-backup.md)
- [Перенос медиатеки со старых путей](docs/migration.md)
- [Диагностика](docs/troubleshooting.md)
- [Разработка и выпуск релизов](docs/development.md)

Если читаешь README из релизного ZIP, открой [документацию на GitHub](https://github.com/yokoosama/HomeMediaServer/tree/main/docs).
