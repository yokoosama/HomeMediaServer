---
name: hms-flaresolverr
description: "FlareSolverr в HomeMediaServer: подключение резервного индексатора, проверка доступности и разбор ошибок прокси."
---

# FlareSolverr

- Сверь `docs/services/flaresolverr.md`, `docs/services/prowlarr.md` и соответствующий сервис в `src/AppHost/AppHost.cs`. Внутренний адрес для Prowlarr — `http://flaresolverr:8191`. При диагностике резервного RuTracker проверь тег `rutracker-flaresolverr` и отдельную запись индексатора.
- Проверяй отдельно запись прокси и индексатор, который ссылается на неё. Сопоставь событие Prowlarr с журналом `{service_name="flaresolverr"}` или `docker compose logs flaresolverr`. Укажи, на каком этапе ошибка воспроизводится: подключение к прокси или обработка запроса.
