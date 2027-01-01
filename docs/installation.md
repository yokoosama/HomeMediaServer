# Установка

На Windows и macOS запусти Docker Desktop. На Linux подойдёт Docker Engine с плагином Compose. Нужны Linux-контейнеры и Compose 2.23.1 или новее. Проверь доступность Docker командами `docker info` и `docker compose version`.

1. Скачай `HomeMediaServer-vX.Y.Z.zip` из [GitHub Releases](https://github.com/yokoosama/HomeMediaServer/releases) и распакуй в постоянную папку. Все команды выполняй из папки с `docker-compose.yml`. В ZIP уже есть проверенный `docker-compose.yml`. Для установки из Git-клона [сгенерируй его через Aspire](development.md), затем перейди к шагу 2.
2. Для новой установки создай рядом с Compose файл `.env` и запиши в него секреты и свои настройки. Заполни `JELLYFIN_ADMIN_PASSWORD` для автоматической настройки. Для загрузок через Seerr также задай `QBITTORRENT_PASSWORD`. Значения с символом `$` заключай в одинарные кавычки. На существующей установке сохрани действующий `.env` целиком.

   [`.env.example`](../.env.example) содержит базовые настройки и обновляется вместе с релизом. Compose читает его первым, затем `.env`. Любая строка из `.env`, включая пустое значение, перекрывает базовую. Если ключа в `.env` нет, используется базовое значение. Переменные окружения текущей оболочки имеют приоритет над обоими файлами. Если локальные настройки не нужны, создай пустой `.env` или убери из команд аргументы `--env-file .env`.
3. Подготовь каталоги [медиатеки](#медиатека) и запусти стек.

   ```sh
   docker compose --env-file .env.example --env-file .env up -d --wait
   docker compose ps
   ```

   На Windows с 8 ГБ ОЗУ можно запускать сервисы по одному из PowerShell. Скрипт сначала поднимает дашборд и его API, затем ждёт запуска каждого следующего сервиса и выдерживает паузу в пять секунд. Для сервисов с healthcheck он ждёт статуса healthy. Byparr запускается последним и может завершить инициализацию в фоне.

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\start.ps1
   ```

   Порядок запуска в скрипте:

   1. API обновления, дашборд и release-worker.
   2. Loki, Alloy и Grafana. Alloy также зависит от Loki в Compose.
   3. qBittorrent, FlareSolverr, Prowlarr, Radarr, Sonarr и Bazarr. Bazarr использует монтирование Sonarr и ждёт, пока его API ответит на `/ping`.
   4. Jellyfin и Seerr. Compose запускает Seerr после успешного healthcheck Jellyfin. Скрипт ждёт Seerr до пяти минут. Если API ещё недоступен, настройка остальных сервисов продолжается.
   5. Byparr. Его готовность нужна для поиска через подключённые к нему индексаторы.

   После запуска сервисов скрипт автоматически выполняет `setup` и запускает worker-refresh. Временный пароль qBittorrent берётся из журнала контейнера, если задан постоянный пароль.

   Для обычного запуска `.env.example` ограничивает число одновременных операций Compose до одной. Параметр `COMPOSE_PARALLEL_LIMIT` в `.env` может переопределить это значение.

   Релизный Compose загружает готовые образы из публичного GHCR для Linux amd64 и arm64. Установка из Git-клона по-прежнему собирает собственные сервисы локально.

4. Если запускал стек напрямую через Compose и нужно применить настройки вручную, для новой установки с qBittorrent посмотри временный пароль через `docker compose logs --tail 100 qbittorrent` и укажи его в `QBITTORRENT_INITIAL_PASSWORD`. Затем запусти настройку. После успешного запуска удали временный пароль из `.env`.

   ```sh
   docker compose --env-file .env.example --env-file .env run --rm --no-deps -T setup
   ```

5. Открой [дашборд](http://localhost:8080) на сервере и войди в Jellyfin. Если Jellyfin ещё не настроен, пройди его мастер, указав пути из таблицы ниже. Для запросов на загрузку войди в [Seerr](services/seerr.md) через Jellyfin и добавь [индексатор в Prowlarr](services/prowlarr.md).

## Медиатека

По умолчанию используется `MEDIA_ROOT=./media`. В релизном ZIP четыре пустых каталога уже есть. При установке из Git или при смене корня создай каталоги перед запуском. Для абсолютного пути используй прямые слеши, например `MEDIA_ROOT=D:/media`.

| Папка под `MEDIA_ROOT` | Путь в контейнерах |
| --- | --- |
| `movies` | Radarr — `/data/movies`, Jellyfin — `/library/movies` |
| `tvshows` | Sonarr — `/data/tvshows`, Jellyfin — `/library/tvshows` |
| `anime` | Sonarr — `/data/anime`, Jellyfin — `/library/anime` |
| `torrents` | qBittorrent, Radarr и Sonarr — `/data/torrents` |

| Общий параметр | Значение по умолчанию и назначение |
| --- | --- |
| `TZ` | `Europe/Ljubljana`. Часовой пояс Jellyfin, Seerr, qBittorrent, Radarr, Sonarr, Prowlarr и FlareSolverr. |
| `PUID`, `PGID` | `1000` и `1000`. UID и GID процессов qBittorrent, Radarr, Sonarr и Prowlarr. На Linux выдай этому пользователю и группе доступ к нужным каталогам. |
| `COMPOSE_PROJECT_NAME` | `media-stack`. Имя проекта, от которого зависят имена томов и фильтр логов. Сохрани имя при переносе существующей установки. |
| `DOCKER_SOCKET` | `/var/run/docker.sock`. Путь к сокету Docker для обновлятора и сбора логов. |

Базы сервисов хранятся в именованных томах Docker. При переезде сохрани тома, `.env`, медиатеку и локальные файлы `config/jellyfin`. Для установки со старыми путями см. [порядок переноса](migration.md).

## Доступ из домашней сети

После настройки учётных записей добавь в `.env` строку `JELLYFIN_BIND_IP=0.0.0.0` и выполни `docker compose --env-file .env.example --env-file .env up -d`. Это откроет Jellyfin и дашборд в сети. На Windows IPv4 сервера можно посмотреть командой `ipconfig`. В приложении ТВ введи, например, `http://192.168.1.50:8096`, подставив IP сервера и значение `JELLYFIN_PORT`.

Если нужны и веб-интерфейсы Seerr, qBittorrent, Radarr, Sonarr и Prowlarr, задай `LAN_BIND_IP=0.0.0.0`. По умолчанию он равен `127.0.0.1`. Для внешних ссылок в Seerr задай `PUBLIC_HOST` равным LAN IP или имени сервера. После правок выполни `docker compose --env-file .env.example --env-file .env up -d` и повтори запуск `setup`. Дашборд доступен по адресу вида `http://192.168.1.50:8080`.

Grafana по умолчанию использует ту же привязку, что и дашборд. Чтобы оставить веб-интерфейс логов доступным только на сервере, задай `GRAFANA_BIND_IP=127.0.0.1` и выполни `docker compose --env-file .env.example --env-file .env up -d`.

Если сервис недоступен, проверь [диагностику](troubleshooting.md).

Русские и английские субтитры автоматически ищет [Bazarr](services/bazarr.md) после штатного запуска `setup`.
