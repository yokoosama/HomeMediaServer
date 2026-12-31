# Radarr

Radarr ищет и импортирует фильмы. Открой [веб-интерфейс](http://localhost:7878) и проверь каталоги в **Settings → Media Management** и клиент в **Settings → Download Clients**.

| Параметр | Значение и назначение |
| --- | --- |
| `RADARR_PORT` | `7878`. Порт на хосте, привязка через `LAN_BIND_IP`. |
| `PUID`, `PGID`, `TZ` | Пользователь, группа и часовой пояс. См. [общие параметры](../installation.md#медиатека). |
| `ARR_ADMIN_USERNAME`, `ARR_ADMIN_PASSWORD` | Данные для первой настройки формы входа. Пустые значения берутся из `JELLYFIN_ADMIN_USER` и `JELLYFIN_ADMIN_PASSWORD`. При пустом итоговом пароле настройка входа пропускается. |
| `SEERR_RADARR_PROFILE` | Профиль качества для новых запросов из [Seerr](seerr.md). |
| `TV_VIDEO_FORMATS`, `TV_AUDIO_FORMATS` | [Предпочтения форматов для телевизора](setup.md#форматы-для-телевизора). |

Compose монтирует `MEDIA_ROOT` в `/data` и хранит настройки в томе `radarr-config` под `/config`. Setup добавляет корневые каталоги `/data/movies`. Если задан `QBITTORRENT_PASSWORD`, setup подключает клиент `qbittorrent:5080` с категорией `radarr` и регистрирует приложение в [Prowlarr](prowlarr.md) с полной синхронизацией.

Setup включает **Remove Completed** у активных подключений к qBittorrent внутри стека. Для удаления исходной раздачи после успешного импорта проверь **Completed Download Handling** и [условия остановки раздачи](qbittorrent.md). Импортированный файл остаётся в медиатеке.

В **Settings → Profiles** выбери допустимые качества и их порядок. **Upgrades Allowed** и **Upgrade Until** управляют заменой уже скачанных файлов. Профиль уже добавленных элементов меняется в Radarr. [Справка по настройкам](https://wiki.servarr.com/radarr/settings#quality-profiles)
