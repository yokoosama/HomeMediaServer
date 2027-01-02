# Jellyfin

Jellyfin индексирует локальные файлы и воспроизводит их на телевизоре, телефоне и в браузере. Открой [веб-интерфейс](http://localhost:8096) и проверь, что библиотеки появились после запуска [setup](setup.md).

| Параметр | Значение и назначение |
| --- | --- |
| `JELLYFIN_PORT` | `8096`. Порт HTTP на хосте. |
| `JELLYFIN_BIND_IP` | По умолчанию берётся из `LAN_BIND_IP` (`127.0.0.1`). Также управляет привязкой дашборда, UDP-обнаружения на 7359 и порта HTTPS 8920. |
| `JELLYFIN_ADMIN_USER`, `JELLYFIN_ADMIN_PASSWORD` | Логин по умолчанию `admin`, пароль пустой. При заданном пароле setup создаёт первого администратора или входит под существующим. Эти данные также используются Seerr и операциями обслуживания. |
| `JELLYFIN_MOVIES_NAME` | `Movies` для `/library/movies`. |
| `JELLYFIN_TVSHOWS_NAME` | `TV Shows` для `/library/tvshows`. |
| `JELLYFIN_ANIME_NAME` | `Anime` для `/library/anime`. |

Имена применяются при создании библиотек. Существующие библиотеки setup ищет по пути. Каталоги медиатеки смонтированы только для чтения. Настройки и база хранятся в томе `jellyfin-config` под `/config`, данные сервера — в `/config/data`. При инициализации setup разрешает удалённый доступ в Jellyfin и отключает автоматический проброс портов.

## Файлы конфигурации

- [`branding.json`](../../config/jellyfin/branding.json) задаёт текст входа (`LoginDisclaimer`) и заставку (`SplashscreenEnabled`).
- [`custom.css`](../../config/jellyfin/custom.css) задаёт стили Jellyfin Web. Пустой файл очищает ранее применённый CSS.
- [`user.json`](../../config/jellyfin/user.json) задаёт настройки администратора, включая автовоспроизведение, дорожки, субтитры и предпочтения веб-интерфейса.
- `libraries.json` и `server.json` создаются при [экспорте](../jellyfin-backup.md). Они задают параметры библиотек и сервера.

После правок повтори запуск [setup](setup.md).

## Поиск через Jellyfin Enhanced

Эта настройка добавляет результаты Seerr в поиск Jellyfin Web. При просмотре через приложение Jellyfin на телевизоре новые фильмы и сериалы можно запрашивать через [Seerr на телефоне](seerr.md).

Сначала свяжи [Seerr](seerr.md) с этим Jellyfin. [`enhanced.json`](../../config/jellyfin/enhanced.json) задаёт репозиторий плагина (`repositoryUrl`), включает интеграцию и результаты поиска (`JellyseerrEnabled`, `JellyseerrShowSearchResults`) и указывает внутренний адрес `JellyseerrUrls=http://jellyseerr:5055`. Ключ берётся из настроек Seerr.

```sh
docker compose --env-file .env.example --env-file .env run --rm --no-deps -T setup setup-jellyfin-enhanced
```

Если команда завершилась кодом 10, плагину нужен перезапуск. Выполни:

```sh
docker compose restart jellyfin
docker compose --env-file .env.example --env-file .env run --rm --no-deps -T setup configure-jellyfin-enhanced
```

При обновлении с дашборда эти шаги выполняет обновлятор, если задан пароль администратора Jellyfin. После завершения обнови страницу Jellyfin и поищи фильм за пределами медиатеки. Для отправки запроса у связанного пользователя Seerr должно быть право **Request**.
