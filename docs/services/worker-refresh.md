# Пересборка обновлятора

`worker-refresh` следит за завершением запроса на обновление, собирает `release-worker` из установленных исходников и при необходимости заменяет контейнер. Если сборка временно не удалась, старый контейнер продолжает работать, а сервис повторяет попытку.

- `COMPOSE_PROJECT_NAME` (по умолчанию `media-stack`) передаётся как `MEDIA_COMPOSE_PROJECT`.
- `DOCKER_SOCKET` (по умолчанию `/var/run/docker.sock`) задаёт сокет для Compose.
- Папка установки доступна как `/installation`. Сервис запускает `src/Updater/refresh-worker.sh` из этой папки.

Для проверки выполни `docker compose logs worker-refresh`.
