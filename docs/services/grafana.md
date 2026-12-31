# Grafana

Открой [Grafana](http://127.0.0.1:3000) на сервере, войди как `admin` и поменяй начальный пароль. Порт привязан к localhost.

| Параметр | Значение и назначение |
| --- | --- |
| `GRAFANA_PORT` | `3000`. Порт на хосте. |
| `GRAFANA_ADMIN_PASSWORD` | Начальный пароль при создании базы Grafana. По умолчанию `admin`. Для уже инициализированного тома пароль меняется в Grafana. |
| `GF_USERS_ALLOW_SIGN_UP` | `false`. Самостоятельная регистрация отключена. |

Настройки хранятся в томе `grafana-data`. Источник [Loki](loki.md) создаётся из Compose как источник по умолчанию, недоступный для редактирования в интерфейсе. В **Explore → Loki** введи `{project="media-stack"}`. Для отдельного сервиса используй, например, `{project="media-stack", service_name="release-worker"}` или `{project="media-stack", service_name="setup"}`. Если у проекта другое имя, подставь его в фильтр.
