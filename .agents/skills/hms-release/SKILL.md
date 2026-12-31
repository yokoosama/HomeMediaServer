---
name: hms-release
description: "Релизы HomeMediaServer: проверка main, запуск стабильного workflow, ZIP и диагностика обновления существующей установки."
---

# Релиз и обновление

- Для публикации открой `.github/workflows/release.yml` и `.github/workflows/compose.yml`. Сверь нужные изменения с `origin/main` и убедись, что тег свободен. Запусти Release на `main` с версией `vX.Y.Z`, дождись завершения и проверь, что релиз опубликован и содержит ZIP.
- Для обновления существующей установки начни с `docs/updates.md`. API принимает запрос, `release-worker` разворачивает архив, а `worker-refresh` пересобирает worker после завершения. Сопоставь статус запроса с логами нужного контейнера.
- При изменении формата ZIP или развёртывания проверь контракт текущего и предыдущего worker. Основные точки — `src/Updater/ReleaseArchive.cs`, `src/Updater/ReleaseTransaction.cs`, `src/Updater/ComposeDeployment.cs` и `src/Updater/refresh-worker.sh`. Проверь сохранение настроек и томов, а также штатный запуск setup после установки.
