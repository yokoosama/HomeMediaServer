# API дашборда

Сервис Compose `updater` принимает запросы от Nginx. ASP.NET Core принимает запуск обновления и передаёт команды через каталог `.media-server-update`, смонтированный как `/queue`. Порт API доступен внутри Docker. Диагностика .NET отключена через `DOTNET_EnableDiagnostics=0`.

Задай `UPDATER_PASSWORD` в `.env` и выполни `docker compose --env-file .env.example --env-file .env up -d`. Если поле пустое, сервис генерирует пароль при первом запуске. Чтобы посмотреть его на сервере, выполни:

```sh
docker compose exec -T updater cat /queue/updater-password
```

Пароль используется для встроенных логов, экспорта, создания и восстановления [резервных копий Jellyfin](../jellyfin-backup.md). В [доверенном режиме](dashboard.md#доверенная-локальная-сеть) эти действия доступны с локального дашборда без пароля.
