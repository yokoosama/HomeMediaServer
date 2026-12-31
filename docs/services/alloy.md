# Alloy

Alloy читает stdout/stderr контейнеров через Docker API и отправляет записи в [Loki](loki.md). Конфигурация встроена в [Compose мониторинга](../../src/Monitoring/compose.yml).

- `DOCKER_SOCKET` задаёт путь к сокету на хосте. По умолчанию используется `/var/run/docker.sock`.
- `COMPOSE_PROJECT_NAME` передаётся как `MEDIA_COMPOSE_PROJECT`. Alloy ищет контейнеры этого проекта каждые 10 секунд и ставит метки `project` и `service_name`.
- Логи `setup` подбираются из `/setup-logs/*.jsonl` каждые 5 секунд. Том доступен только для чтения. Служебный stdout экспорта и имя архива резервной копии остаются в выводе соответствующей команды.
- Позиции чтения и состояние сохраняются в томе `alloy-data`. Записи отправляются на `http://loki:3100/loki/api/v1/push` через сеть `logs`.

Если записи не появились в Grafana, проверь `docker compose logs alloy loki` и имя проекта в запросе.
