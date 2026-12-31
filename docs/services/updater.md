# API дашборда

Сервис Compose `updater` принимает запросы от Nginx. ASP.NET Core проверяет пароль и передаёт команды через каталог `.media-server-update`, смонтированный как `/queue`. Порт API доступен внутри Docker. Диагностика .NET отключена через `DOTNET_EnableDiagnostics=0`.

Задай `UPDATER_PASSWORD` в `.env` и выполни `docker compose --env-file .env.example --env-file .env up -d`. Если поле пустое, сервис генерирует пароль при первом запуске. Чтобы посмотреть его на сервере, выполни:

```sh
docker compose exec -T updater cat /queue/updater-password
```

Этот пароль используется для [обновления](../updates.md), экспорта, создания и восстановления [резервных копий Jellyfin](../jellyfin-backup.md).
