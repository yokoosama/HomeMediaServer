# FlareSolverr

Дополнительный прокси для индексаторов Prowlarr. В **Settings → Indexers → Indexer Proxies** добавь прокси типа **FlareSolverr**, укажи `http://flaresolverr:8191` и задай тег. Назначь этот тег индексатору и запусти **Test**. Для [Byparr](byparr.md) используй отдельный тег.

| Параметр | Значение и назначение |
| --- | --- |
| `PORT` | `8191`. Порт на хосте, привязка к `127.0.0.1`. |
| `LOG_LEVEL` | `info`. Уровень логирования. |
| `LOG_HTML` | `false`. Вывод HTML в лог. |
| `CAPTCHA_SOLVER` | `none`. Выбор обработчика CAPTCHA. |
| `TZ` | `Europe/Ljubljana`. Часовой пояс. |

Прокси запускается вместе со стеком. Логи доступны через `docker compose logs flaresolverr`.
