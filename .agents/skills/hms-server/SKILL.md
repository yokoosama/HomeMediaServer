---
name: hms-server
description: Управлять домашним Ubuntu-сервером HomeMediaServer по SSH. Использовать для диагностики CPU, памяти, дисков, монтирования HDD, Docker, ротации логов, Portainer и доступности сервисов после обслуживания.
---

# Управление сервером HomeMediaServer

## Подключение

- С Mac используй SSH-алиас `homemediaserver` из `~/.ssh/config`. Вход по ключу настроен. Проверь, что ответил нужный сервер, прежде чем менять контейнеры или файлы.
- Для действий через Docker достаточно обычного SSH. Команды Ubuntu, которым нужен `sudo`, требуют интерактивного ввода пароля владельцем. Ключи, пароли, токены и полный вывод `.env` не включай в отчёты.
- Установка лежит в `~/HomeMediaServer`, проект Compose называется `media-stack`. Это отдельная установка на Ubuntu со своим Docker Engine.

```bash
ssh -o BatchMode=yes -o StrictHostKeyChecking=yes homemediaserver \
  'hostname; findmnt -no SOURCE,FSTYPE,OPTIONS /srv/media-disk; df -h / /srv/media-disk; free -h'
```

## Ресурсы

| Ресурс | Конфигурация |
| --- | --- |
| ОС | Ubuntu Server 26.04.1 LTS, x86-64 |
| Процессор | Intel Core i5-4570, 4 ядра, 4 потока, базовая частота 3,20 ГГц |
| Память | 8 ГБ ОЗУ, Ubuntu видит около 7,1 GiB. Swap 4 GiB |
| Системный SSD | Goodram SSDPR-CX400-128, 119,2 GiB. Корневой раздел ext4, здесь находятся Docker и установка |
| HDD медиатеки | WD WD10EZEX, 1 ТБ (931,5 GiB), NTFS. Монтируется в `/srv/media-disk` по UUID из `/etc/fstab` |
| Графика | Встроенная Intel и NVIDIA GeForce GTX 750 Ti. Доступность аппаратного транскодирования в Jellyfin проверяй отдельно |

Свободное место, память и версии Docker проверяй на сервере. Имена устройств `/dev/sdX` могут меняться между загрузками.

## Работа со стеком

- Выполняй команды из `~/HomeMediaServer`. Перед запуском стека проверь, что HDD уже смонтирован на запись и `MEDIA_ROOT` указывает на `/srv/media-disk/DeM0N/Media/media`. Если NTFS подключилась только для чтения, сначала проверь причину монтирования. Сохранённые архивы Docker-томов находятся в `~/HMS-volume-backup`.
- Для последовательного запуска после установки используй `bash scripts/start.sh`. При загрузке Ubuntu Docker поднимает контейнеры с политикой `unless-stopped`. Перед обслуживанием диска проверь, что HDD настроен на монтирование по UUID из `/etc/fstab`.
- Для диагностики используй `docker compose --env-file .env.example --env-file .env ps` и `docker compose --env-file .env.example --env-file .env logs --tail 100 <сервис>`. За составом стека обращайся к [списку сервисов](../../../docs/services/README.md) и [AppHost](../../../src/AppHost/AppHost.cs).
- Дашборд отвечает на порту 8080, Jellyfin на 8096, Portainer на 9443 по HTTPS. Portainer работает отдельно в контейнере `portainer` с томом `portainer_data`. HomeMediaServer обновляй кнопкой на дашборде по [инструкции обновления](../../../docs/updates.md).
- После перезапуска или обновления проверь состояние Compose, открытие дашборда и Jellyfin. При изменениях монтирования проверь чтение хотя бы одного файла из каждой библиотеки Jellyfin по инструкции [hms-jellyfin](../hms-jellyfin/SKILL.md).

## Диск и журналы

- Различай свободное место на SSD и HDD через `df -h / /srv/media-disk`. Для оценки места, занятого образами, контейнерами, томами и кэшем, используй `docker system df -v`. Docker-тома содержат базы и настройки, поэтому перед удалением сверяй назначение каждого тома.
- Сгенерированный Compose задаёт для HomeMediaServer драйвер `json-file` и параметры `max-size=10m`, `max-file=3`. На этом сервере такой же лимит установлен по умолчанию в `/etc/docker/daemon.json`. У Portainer драйвер `local` со встроенной ротацией. После изменений проверяй фактические параметры через `docker inspect --format '{{json .HostConfig.LogConfig}}' <контейнер>`. Чтобы применить новые значения к существующему контейнеру, его нужно пересоздать с сохранением томов.
