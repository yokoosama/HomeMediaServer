# Диагностика

| Симптом | Что проверить |
| --- | --- |
| Дашборд выглядит как в прошлой версии | Выполни `docker compose --env-file .env.example --env-file .env up -d` из текущей установки, затем перезагрузи страницу. Для разовой проверки можно выполнить `docker compose --env-file .env.example --env-file .env up -d --force-recreate --no-deps dashboard`. |
| Дашборд не открывается | Выполни `docker compose ps` и проверь статус `dashboard` и значение `DASHBOARD_PORT` в `.env`. |
| Скрипт сообщает об ошибке входа в qBittorrent | Для старого сервера проверь действующий пароль. На чистом сервере выполни `docker compose logs --tail 100 qbittorrent` и укажи в этом поле временный пароль из последней строки про пароль. Удали временный пароль из `.env` после успешной настройки. |
| Jellyfin не видит файлы | Проверь `MEDIA_ROOT`, нужную папку на диске и наличие библиотеки в Jellyfin. Обнови библиотеку через панель Jellyfin. |
| С телефона открывается только `localhost` или имя контейнера | Проверь `PUBLIC_HOST` и повторно запусти [setup](services/setup.md) после изменения. Открывай дашборд по LAN IP сервера. |
| Из локальной сети порт недоступен | Проверь `JELLYFIN_BIND_IP` или `LAN_BIND_IP`, IPv4 сервера, настройки брандмауэра и что оба устройства находятся в одной локальной сети. |

Состояние и последние сообщения конкретного сервиса:

```powershell
docker compose ps
docker compose logs --tail 100 jellyfin jellyseerr
```

Для нескольких сервисов перечисли их имена в одной команде, например `docker compose logs --tail 100 worker-refresh release-worker`.
