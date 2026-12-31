# Loki

Loki хранит логи, которые отправляет [Alloy](alloy.md). Читай их через [Grafana](grafana.md). Конфигурация встроена в [Compose мониторинга](../../src/Monitoring/compose.yml).

- HTTP на порту `3100` доступен в сети Docker `logs`. Авторизация отключена.
- Данные хранятся в томе `loki-data` под `/loki`, с локальным файловым хранилищем и индексом TSDB v13 с периодом 24 часа.
- Включено удаление по сроку хранения. `retention_period` и `reject_old_samples_max_age` равны `336h` (14 суток).

Отдельных переменных `.env` для Loki нет. Состояние можно проверить командой `docker compose logs loki`.
