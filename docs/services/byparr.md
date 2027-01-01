# Byparr

Прокси с интерфейсом FlareSolverr. Запускается вместе со стеком. Для ручного подключения в Prowlarr выбери **Settings → Indexers → Indexer Proxies**, создай прокси типа **FlareSolverr** с адресом `http://byparr:8191`, привяжи к индексатору через тег и запусти **Test**.

Для [RuTracker](prowlarr.md) setup задаёт адрес прокси и тег `rutracker-byparr` автоматически. Compose выделяет контейнеру `1gb` общей памяти и монтирует `/tmp` как tmpfs размером `1G` с режимом `1777` и разрешением на запуск файлов. Порт доступен внутри Docker. Отдельных переменных `.env` для Byparr нет. Логи доступны через `docker compose logs byparr`.

Docker проверяет доступность HTTP-сервера Byparr. Перед настройкой RuTracker `setup` отдельно проверяет готовность браузера через `/health`.
