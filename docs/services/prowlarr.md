# Prowlarr

Prowlarr управляет индексаторами и передаёт их Radarr и Sonarr. Открой [веб-интерфейс](http://localhost:9696), добавь индексатор в **Indexers → Add Indexer** и проверь его кнопкой **Test**.

| Параметр | Значение и назначение |
| --- | --- |
| `PROWLARR_PORT` | `9696`. Порт на хосте, привязка через `LAN_BIND_IP`. |
| `PUID`, `PGID`, `TZ` | Пользователь, группа и часовой пояс. См. [общие параметры](../installation.md#медиатека). |
| `ARR_ADMIN_USERNAME`, `ARR_ADMIN_PASSWORD` | Данные первой настройки формы входа. Пустые значения берутся из `JELLYFIN_ADMIN_USER` и `JELLYFIN_ADMIN_PASSWORD`. При пустом итоговом пароле настройка входа пропускается. |
| `RUTRACKER_USERNAME`, `RUTRACKER_PASSWORD` | Необязательные данные для автоматической настройки RuTracker.org. Заполни оба поля. |

Настройки хранятся в томе `prowlarr-config` под `/config`. Если задан `QBITTORRENT_PASSWORD`, setup добавляет приложения Radarr и Sonarr с внутренними адресами, ключами API и режимом `fullSync`. Индексатор появится в приложении, если поддерживает его категории.

С данными RuTracker [setup](setup.md) добавляет или обновляет индексатор и связывает его с прокси **Byparr (RuTracker)** через тег `rutracker-byparr`. Если у индексатора уже есть тег другого прокси, убери его перед повторной настройкой. При ошибке смотри **System → Logs**. Для ручной настройки прокси см. [Byparr](byparr.md) и [FlareSolverr](flaresolverr.md).
