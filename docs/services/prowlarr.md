# Prowlarr

Prowlarr управляет индексаторами и передаёт их Radarr и Sonarr. Открой [веб-интерфейс](http://localhost:9696), добавь индексатор в **Indexers → Add Indexer** и проверь его кнопкой **Test**.

| Параметр | Значение и назначение |
| --- | --- |
| `PROWLARR_PORT` | `9696`. Порт на хосте, привязка через `LAN_BIND_IP`. |
| `PUID`, `PGID`, `TZ` | Пользователь, группа и часовой пояс. См. [общие параметры](../installation.md#медиатека). |
| `ARR_ADMIN_USERNAME`, `ARR_ADMIN_PASSWORD` | Данные первой настройки формы входа. Пустые значения берутся из `JELLYFIN_ADMIN_USER` и `JELLYFIN_ADMIN_PASSWORD`. При пустом итоговом пароле настройка входа пропускается. |
| `RUTRACKER_USERNAME`, `RUTRACKER_PASSWORD` | Необязательные данные для автоматической настройки RuTracker.org. Заполни оба поля. |

Настройки хранятся в томе `prowlarr-config` под `/config`. Если задан `QBITTORRENT_PASSWORD`, setup добавляет приложения Radarr и Sonarr с внутренними адресами, ключами API и режимом `fullSync`. Индексатор появится в приложении, если поддерживает его категории.

[Setup](setup.md) добавляет публичные индексаторы автоматически. Для остальных заполни обе переменные из таблицы в `.env`. FlareSolverr и Byparr используют одну учётную запись RuTracker. Для Anime by Belka нужен cookie и User-Agent сессии, в которой получен cookie.

| Индексатор | Приоритет при создании | Данные для настройки | Тег прокси |
| --- | ---: | --- | --- |
| RuTracker.org через Byparr | 25 | `RUTRACKER_USERNAME`, `RUTRACKER_PASSWORD` | `rutracker-byparr` |
| RuTracker.org через FlareSolverr | 35 | `RUTRACKER_USERNAME`, `RUTRACKER_PASSWORD` | `rutracker-flaresolverr` |
| NoNaMe Club | 40 | Публичный | |
| DXP | 41 | `DXP_USERNAME`, `DXP_PASSWORD` | |
| RuTor | 41 | Публичный | |
| AnimeLayer | 42 | `ANIMELAYER_USERNAME`, `ANIMELAYER_PASSWORD` | |
| NewStudio | 42 | Публичный | |
| Anime by Belka | 43 | `ANIMEBYBELKA_COOKIE`, `ANIMEBYBELKA_USER_AGENT` | |
| MegaPeer | 43 | Публичный | |
| Kinozal | 44 | `KINOZAL_USERNAME`, `KINOZAL_PASSWORD` | |
| Nyaa.si | 45 | Публичный | |
| AniDub | 46 | `ANIDUB_USERNAME`, `ANIDUB_PASSWORD` | |

Prowlarr использует приоритет при выборе между равноценными результатами. Поиск может обращаться к нескольким включённым индексаторам одновременно. Если Prowlarr отклоняет индексатор при настройке, setup пишет причину и переходит к следующему. Для диагностики открой **System → Events**.
