---
name: hms-jellyfin
description: "Jellyfin в HomeMediaServer: библиотеки, сканирование и воспроизведение, автоматическая настройка и резервные копии."
---

# Jellyfin

- Открой `docs/services/jellyfin.md`, `src/Setup/Jellyfin.cs`, `src/Setup/JellyfinFields.cs` и `config/jellyfin`. Для настройки плагина сверяй отдельные команды в `docs/services/setup.md`.
- Если импорт прошёл, сопоставь файл на хосте с путём внутри Jellyfin: AppHost монтирует фильмы, сериалы и аниме отдельно под `/library`. Проверь папку библиотеки, завершение сканирования и отображение файла.
- При проблемах воспроизведения смотри тип воспроизведения и журнал соответствующей сессии. Для экспорта или восстановления сначала прочти `docs/jellyfin-backup.md` и `src/Updater/JellyfinMaintenance.cs`, чтобы проверить, что покрывает операция и какие данные затрагивает.
