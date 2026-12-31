---
name: hms-byparr
description: "Byparr в HomeMediaServer: состояние прокси, старт контейнера, браузерные таймауты и связь с Prowlarr."
---

# Byparr

- Сверь контейнер в `src/AppHost/AppHost.cs` и `docs/services/byparr.md`. Prowlarr обращается к `http://byparr:8191` внутри Docker, а setup привязывает отдельный тег `rutracker-byparr`.
- При отказе соединения сопоставь события Prowlarr со стартом и остановкой Byparr. Для журнала используй Grafana Explore, `{service_name="byparr"}`, или `docker compose logs byparr` на хосте. Сверяй время событий.
- Различай недоступность порта, таймаут запроса после его приёма Byparr и завершение контейнера. Если подозреваешь нехватку памяти, проверь состояние контейнера, ресурсы хоста и настройки общей памяти и tmpfs в AppHost.
