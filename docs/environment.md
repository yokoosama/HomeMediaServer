# Переменные окружения

Версионируемые значения хранятся в [`.env.example`](../.env.example). Свои значения и пароли записывай в локальный `.env`. В командах Compose указывай файлы в таком порядке, чтобы локальные настройки переопределяли значения релиза:

```sh
docker compose --env-file .env.example --env-file .env up -d
```

Если в пароле есть `$`, заключи значение в одинарные кавычки. Локальный `.env` не нужно добавлять в Git.

## Дашборд, сеть и порты

| Переменная | По умолчанию | Назначение |
| --- | --- | --- |
| `LAN_BIND_IP` | `127.0.0.1` | Адрес привязки основных сервисов. Для домашней сети укажи локальный IP сервера или `0.0.0.0`. |
| `JELLYFIN_BIND_IP` | `LAN_BIND_IP` | Адрес привязки Jellyfin и веб-дашборда. |
| `GRAFANA_BIND_IP` | `JELLYFIN_BIND_IP`, затем `LAN_BIND_IP` | Адрес привязки Grafana. |
| `BAZARR_BIND_IP` | `127.0.0.1` | Адрес привязки Bazarr. |
| `PUBLIC_HOST` | `localhost` | Имя хоста или IP для ссылок в Seerr. |
| `DASHBOARD_PORT` | `8080` | Порт веб-дашборда. |
| `DASHBOARD_TRUST_LAN` | `false` | При `true` любой пользователь с доступом к локальному дашборду может читать логи, экспортировать настройки, создавать и восстанавливать резервные копии Jellyfin без пароля. Подтверждение восстановления и вход в Grafana сохраняются. |
| `UPDATER_PASSWORD` | Генерируется при первом запуске защищённого режима | Пароль встроенных логов и обслуживания Jellyfin. При `DASHBOARD_TRUST_LAN=true` не используется. |
| `GRAFANA_PORT` | `3000` | Порт Grafana. |
| `GRAFANA_ADMIN_PASSWORD` | `admin` | Начальный пароль Grafana. Для существующего тома меняется через Grafana. |
| `JELLYFIN_PORT` | `8096` | Веб-порт Jellyfin. |
| `SEERR_PORT` | `5055` | Веб-порт Seerr. |
| `QBITTORRENT_PORT` | `5080` | Веб-порт qBittorrent. |
| `TORRENT_PORT` | `6881` | Входящий порт qBittorrent по TCP и UDP. |
| `RADARR_PORT` | `7878` | Веб-порт Radarr. |
| `SONARR_PORT` | `8989` | Веб-порт Sonarr. |
| `BAZARR_PORT` | `6767` | Веб-порт Bazarr. |
| `PROWLARR_PORT` | `9696` | Веб-порт Prowlarr. |

Чтобы переключить режим дашборда, установи `DASHBOARD_TRUST_LAN=true` или `false` в `.env` и примени настройки:

```sh
docker compose --env-file .env.example --env-file .env up -d updater
```

Включай доверенный режим только в сети, где ты доверяешь всем устройствам с доступом к дашборду. Убедись, что дашборд недоступен из интернета.

## Хранилище и часовой пояс

| Переменная | По умолчанию | Назначение |
| --- | --- | --- |
| `MEDIA_ROOT` | `./media` | Папка с каталогами `movies`, `tvshows`, `anime` и `torrents`. |
| `TZ` | `Europe/Ljubljana` | Часовой пояс контейнеров, которым передаётся параметр. |
| `PUID`, `PGID` | `1000`, `1000` | Идентификаторы пользователя и группы для образов LinuxServer. |

## Учётные данные и настройка сервисов

| Переменная | По умолчанию | Назначение |
| --- | --- | --- |
| `QBITTORRENT_USER` | `admin` | Пользователь qBittorrent. |
| `QBITTORRENT_PASSWORD` | Пусто | Постоянный пароль qBittorrent. Используется для настройки связей с сервисами и данных о загрузках на дашборде. |
| `QBITTORRENT_INITIAL_PASSWORD` | Пусто | Временный пароль qBittorrent, если установщик не может найти его в логах. |
| `JELLYFIN_ADMIN_USER` | `admin` | Пользователь для настройки Jellyfin и интеграций. |
| `JELLYFIN_ADMIN_PASSWORD` | Пусто | Пароль для настройки Jellyfin, подключения Seerr и операций обслуживания. |
| `ARR_ADMIN_USERNAME`, `ARR_ADMIN_PASSWORD` | Пусто | Учётные данные для Radarr, Sonarr и Prowlarr. При пустых значениях используются данные администратора Jellyfin. |
| `JELLYFIN_MOVIES_NAME` | `Movies` | Название библиотеки фильмов. |
| `JELLYFIN_TVSHOWS_NAME` | `TV Shows` | Название библиотеки сериалов. |
| `JELLYFIN_ANIME_NAME` | `Anime` | Название библиотеки аниме. |
| `SEERR_ADMIN_EMAIL` | Пусто | Адрес администратора Seerr для первоначальной настройки. |
| `SEERR_RADARR_PROFILE`, `SEERR_SONARR_PROFILE` | Пусто | Имена профилей Radarr и Sonarr для Seerr. Пустое значение выбирает профиль с наименьшим ID. |
| `SEERR_SONARR_ANIME_PROFILE` | Пусто | Имя профиля Sonarr для аниме. Если пусто, используется профиль сериалов. |
| `TV_VIDEO_FORMATS`, `TV_AUDIO_FORMATS` | Списки из [`.env.example`](../.env.example) | Форматы для профилей телевизора. Значения через запятую. Пустой список допустим. |
| `RUTRACKER_USERNAME`, `RUTRACKER_PASSWORD` | Пусто | Указываются вместе для добавления RuTracker через Byparr. |

## Дополнительные параметры Compose

| Переменная | По умолчанию | Назначение |
| --- | --- | --- |
| `DOCKER_SOCKET` | `/var/run/docker.sock` | Путь к сокету Docker для обновлятора и сбора логов. |
| `COMPOSE_PROJECT_NAME` | `media-stack` | Имя проекта Compose. От него зависят имена томов и выбор контейнеров для сбора логов. |
| `PORT` | `8191` | Локальный порт FlareSolverr. |
| `LOG_LEVEL`, `LOG_HTML`, `CAPTCHA_SOLVER` | `info`, `false`, `none` | Параметры FlareSolverr. |
