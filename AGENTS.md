# HomeMediaServer

HomeMediaServer разворачивает медиастек через Docker Compose, сгенерированный из .NET Aspire AppHost. Windows-сервер с Docker Desktop и локальная машина разработки могут использовать разные Docker-контексты. Перед диагностикой установи, к какому экземпляру относились запрос и логи.

## Где вносить изменения

- Сервисы, порты, монтирования, переменные и образы медиастека описаны в `src/AppHost/AppHost.cs`. Workflow CI генерирует из AppHost файл Compose для релиза. Меняй исходное описание сервиса.
- `src/Setup` настраивает сервисы через API и читает их локальную конфигурацию. При добавлении параметра проверь связку `.env.example` → окружение setup в AppHost → код setup → документация сервиса.
- `src/Dashboard` и `src/Server` отвечают за дашборд и его API. `src/Updater` разворачивает релизы и выполняет операции обслуживания. Проверяй соответствие UI, API и рабочего процесса при изменении общей операции.
- `src/Monitoring` содержит Compose и конфигурацию Grafana, Loki и Alloy. Список сервисов и инструкции находятся в `docs/services/README.md`.
- Проектные скиллы лежат в `.agents/skills/<имя>/SKILL.md`. Для создания и правки скиллов используй [hms-skill-writer](.agents/skills/hms-skill-writer/SKILL.md).

## Скиллы по задачам

| Задача | Скиллы |
| --- | --- |
| Индексаторы и прокси | [Prowlarr](.agents/skills/hms-prowlarr/SKILL.md), [Byparr](.agents/skills/hms-byparr/SKILL.md), [FlareSolverr](.agents/skills/hms-flaresolverr/SKILL.md) |
| Поиск, загрузка и импорт | [Sonarr](.agents/skills/hms-sonarr/SKILL.md), [Radarr](.agents/skills/hms-radarr/SKILL.md), [qBittorrent](.agents/skills/hms-qbittorrent/SKILL.md) |
| Запросы, субтитры и воспроизведение | [Seerr](.agents/skills/hms-seerr/SKILL.md), [Bazarr](.agents/skills/hms-bazarr/SKILL.md), [Jellyfin](.agents/skills/hms-jellyfin/SKILL.md) |
| Дашборд и журналы | [Дашборд](.agents/skills/hms-dashboard/SKILL.md), [Grafana, Loki и Alloy](.agents/skills/hms-monitoring/SKILL.md) |
| Настройка, обновление и публикация | [Setup](.agents/skills/hms-setup/SKILL.md), [Релиз и обновление](.agents/skills/hms-release/SKILL.md) |

## Совместимость и диагностика

- Проверяй изменения setup и обновлятора на сценарии существующей установки и повторного запуска. Действующий сценарий обновления через дашборд должен применять новый стабильный релиз поверх предыдущего и сохранять пользовательский `.env`, конфигурацию в томах и медиатеку.
- Для проблем с запросом фильма или сериала сверяй этапы Seerr → Sonarr/Radarr → Prowlarr → qBittorrent → импорт → Jellyfin. Пустая очередь загрузок сама по себе не показывает, запускался ли поиск. Для ошибок Prowlarr начинай с **System → Events**, для контейнерных логов используй Grafana Explore с источником Loki. Названия меток и формат запроса сверяй с текущим конфигом Alloy.
- В публичных комментариях, документации и тестовых данных используй фиктивные токены, пароли и cookies.

## Проверки и релизы

- Для изменений в коде запускай `dotnet test HomeMediaServer.slnx` с SDK .NET 10. Для изменений AppHost, Docker или релизной упаковки сверяй команды генерации и проверки Compose с `.github/workflows/compose.yml`.
- Стабильный релиз публикует `.github/workflows/release.yml` через `workflow_dispatch` из `main` с версией вида `vX.Y.Z`. При публикации сверяй, что нужные изменения вошли в `main`, а после завершения workflow проверяй релиз и ZIP.
