# Разработка

| Проект | Назначение |
| --- | --- |
| `src/AppHost` | Aspire-модель сервисов и генерация Compose. |
| `src/Server` | ASP.NET Core API дашборда. Проверяет пароль для обслуживания Jellyfin и передаёт команды через общую очередь. В Compose это сервис `updater`. |
| `src/Updater` | Проверяет стабильные релизы, скачивает ZIP, применяет Compose и выполняет операции обслуживания. В Compose это `release-worker`. |
| `src/Setup` | Настраивает медиасервисы по HTTP и экспортирует, копирует и восстанавливает настройки Jellyfin. В Compose это сервис `setup`. |
| `tests` | .NET-тесты для четырёх проектов и проверка запуска контейнеров API и обновлятора. |

Для запуска стека из клона сгенерируй Compose из корня репозитория. Понадобятся SDK .NET 10 и Docker Compose.

```sh
dotnet tool restore
dotnet aspire publish --output-path ./aspire-output --non-interactive --nologo
cp ./aspire-output/docker-compose.yaml ./docker-compose.yml
```

В PowerShell вместо `cp` можно использовать `Copy-Item`. После генерации следуй [инструкции установки](installation.md) со второго шага. Файл `docker-compose.yml` игнорируется Git. После изменений в AppHost повтори генерацию, если запускаешь стек из клона.

Для локальной проверки выполни `dotnet tool restore` и `dotnet test HomeMediaServer.slnx`. Тесты AppHost сами генерируют Compose во временной папке.

Установка использует готовый `docker-compose.yml`. Для запуска релиза на хосте нужны Docker и Compose. .NET работает внутри контейнеров.

## Публикация релиза

В GitHub открой **Actions → Release → Run workflow**, выбери `main` и укажи новый тег формата `v1.2.3`. После успешных тестов и сборок workflow опубликует GitHub Release для проверенного коммита.

CI на пул-реквесте и при push в `main` генерирует Compose из AppHost, запускает тесты и проверяет запуск контейнеров. Workflow Release публикует сборки Server, Setup и Updater для Linux amd64 и arm64 в одном пакете GHCR. Затем он заново генерирует Compose со ссылками на опубликованные digest, проверяет запуск образов и упаковывает Compose, конфигурацию и файлы, которые используются при запуске.

При первой публикации открой настройки пакета GHCR и сделай его публичным. Workflow проверяет чтение образов без входа в GHCR и публикует ZIP только после этой проверки. Если первый запуск остановился на проверке доступа, повтори его после смены видимости пакета.
