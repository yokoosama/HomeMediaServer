# Домашний медиасервер

HomeMediaServer разворачивает домашнюю медиатеку через Docker Compose на Windows, Linux и macOS. На телевизоре открой **Jellyfin**, чтобы смотреть фильмы, сериалы и аниме. Если нужного фильма или сериала ещё нет, отправь запрос через **Seerr** с телефона. Дашборд открывай для проверки загрузок, обновлений и резервных копий.

## Как это работает

```mermaid
flowchart LR
    TV["Телевизор"] -->|Просмотр| Jellyfin
    Phone["Телефон или браузер"] -->|Запрос на добавление| Seerr
    Seerr -->|Фильмы| Radarr
    Seerr -->|Сериалы и аниме| Sonarr
    Radarr -->|Поиск| Prowlarr
    Sonarr -->|Поиск| Prowlarr
    Radarr -->|Задание| QB[qBittorrent]
    Sonarr -->|Задание| QB
    QB -->|Файлы для импорта| Library["Медиатека · импорт через Radarr / Sonarr"]
    Library -->|Сканирование| Jellyfin
    Admin["Обслуживание"] --> Dashboard["Дашборд"]
```

[Подключить телевизор к Jellyfin](docs/installation.md#доступ-из-домашней-сети)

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
