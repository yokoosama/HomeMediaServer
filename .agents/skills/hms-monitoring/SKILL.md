---
name: hms-monitoring
description: "Мониторинг HomeMediaServer: Grafana Explore, источник Loki, сбор Docker-логов и логов setup через Alloy."
---

# Grafana, Loki и Alloy

- Открой `src/Monitoring/compose.yml` и инструкции `docs/services/grafana.md`, `docs/services/loki.md`, `docs/services/alloy.md`. Provisioning Grafana также проверь в `src/AppHost/AppHost.cs`.
- В Grafana Explore выбери Loki и проверь поток по `{service_name="byparr"}`, заменив имя на нужное. Сверь диапазон времени, часовой пояс и метку `project`. При пустом дашборде проверь Explore с теми же условиями.
- Если потока нет, проследи путь от журнала контейнера через обнаружение проекта и Docker socket в Alloy до приёма Loki. Для одноразового setup отдельно проверь файлы журнала в томе setup и их сбор Alloy.
- При изменении фильтров проверь одно известное событие от источника до строки в интерфейсе. При изменении хранения сверь конфигурацию Loki и документацию.
