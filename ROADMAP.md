# NoTFS roadmap

[План на русском](#план-на-русском) / [Technical plan and acceptance tests in Russian](docs/technical-plan.md) / [Release history](https://github.com/AkumaHacai/NoTelegram-file-sync/releases)

Windows 11 x64 and ARM64 / Updated 30 December 2026

## Available in 0.9.5

**[Stable 0.9.5](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.9.5)** includes the restore work from [0.8](docs/technical-plan.md#08). There is no separate 0.8 release.

- Open the [NoTFS installer](docs/technical-plan.md#установщик-notfs) to install or repair the app. Right-click the tray icon to check the queue and select the top row to open NoTFS.
- Resize the window with less lag in the file list when the chat pane opens or closes.
- Folder sync and cloud mode send large batches of changes automatically. An older pause needs one confirmation. Sync resumes interrupted checks for competing edits even after a temporary return to 0.9.2.
- Check your key, backup parts, download size and space on each drive before restoring. Resume in the same folder and open the report from Transfers. Verified temporary parts expire after seven days of inactivity and are cleaned up on startup.
- Choose [startup and background mode](docs/technical-plan.md#09) independently. Both are off by default. Pause, resume or quit from the notification area.
- Choose an existing Telegram topic, including General. See the [private forum checks](docs/status.md#090-pre2-forum-checks). Create new topics in Telegram.
- After a lost upload reply, NoTFS checks the chat for the previous version before sending a newer edit. If the first upload is still missing, you can approve a retry for that file.
- After a local rename, cloud edits keep the original Telegram filename and version history when Windows retains the placeholder identity. Restoring a version uses the same delivery checks.
- NoTFS retries unavailable cloud folders and unfinished File Explorer shortcuts. It keeps existing shortcuts to disconnected drives.

The [tray tests](docs/status.md#095-tray-and-setup) cover both architectures and restarting Explorer. If the tray is unavailable, the window stays accessible.

## Before 1.0

Check all three key locations on a clean profile, a real interruption across two drives, sleep and wake, network recovery and Windows sign-in. Repeat [setup, upgrade and offline recovery](docs/technical-plan.md#10) on both architectures.

## Planned work without a release date

- **[Upload only what changed](docs/technical-plan.md#передача-изменений).** Folder sync already tracks edits and sends a new version of a changed file. A scheduled encrypted backup still uploads a full snapshot. First, verify that reconnecting or rescanning sends no unchanged files. Then let encrypted snapshots reuse verified data and measure whether reusing parts helps with large files. Keep independent full backups available.
- **Setup animation.** Add optional folder animation to the existing installer. Respect the Windows motion setting and keep the current step readable with animation off.

## Separate experiments

- **Two PCs.** Define how conflicts, renames and deletions work. Retain both versions when two offline edits meet.
- **Databases.** The 0.7.6 tests restored a SQL Server LocalDB backup and verified the committed records. Repeat the [database import tests](docs/locked-files-validation.md) for other engines when export or recovery changes.

A mobile app, a separate drive letter and a media player are outside these Windows milestones. [Suggest a change](https://github.com/AkumaHacai/NoTelegram-file-sync/issues/new/choose) using invented file and chat names. Keep credentials, proxy links and private logs out of public reports.

## План на русском

**[Стабильная 0.9.5](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.9.5)** включает восстановление из [0.8](docs/technical-plan.md#08). Отдельного выпуска 0.8 нет.

- Запустите [установщик NoTFS](docs/technical-plan.md#установщик-notfs), чтобы установить или восстановить программу. Щёлкните правой кнопкой по значку в трее, чтобы увидеть очередь. Верхняя строка открывает окно NoTFS.
- При изменении размера окна список файлов плавнее следует за рамкой, в том числе при появлении и скрытии панели чатов.
- Синхронизация и режим облака отправляют большие серии правок автоматически. Для прежней паузы нужно одно подтверждение. Прерванная сверка версий продолжится даже после временного возврата к 0.9.2.
- До восстановления проверьте ключ, части копии, объём загрузки и место на каждом диске. Прерванное восстановление можно продолжить в той же папке. Откройте отчёт из очереди передач. После семи дней без использования NoTFS при запуске удалит временные части.
- Включите [автозапуск и работу в фоне](docs/technical-plan.md#09) по отдельности. По умолчанию обе настройки выключены. Из трея можно приостановить работу, продолжить её или выйти.
- Выберите существующую тему Telegram, включая General. Новые темы создаются в Telegram. [Как проверяли темы в закрытой группе](docs/status.md#090-pre2-forum-checks).
- Если подтверждение отправки потерялось, NoTFS проверит предыдущую версию в чате перед отправкой новых правок. Если файл не найден, можно разрешить повтор для него.
- Если при переименовании в Windows сохранился облачный идентификатор, правки остаются в истории документа под исходным именем. При восстановлении версии NoTFS также проверяет доставку.
- NoTFS повторно подключает временно недоступные облачные папки и завершает создание ярлыков в Проводнике. Ярлыки отключённых дисков сохраняются.

На x64 и ARM64 [проверили трей](docs/status.md#095-tray-and-setup) и возврат значка после перезапуска Проводника. Если значок недоступен, окно остаётся открытым.

### До 1.0

Проверим все три способа хранения ключа в новом профиле, прерывание восстановления с двумя дисками, сон и пробуждение, возврат сети и вход в Windows. Повторим [установку, обновление и возврат файлов на диск](docs/technical-plan.md#10) на обеих архитектурах.

### В плане без привязки к версии

- **[Передача только изменений](docs/technical-plan.md#передача-изменений).** Синхронизация уже отслеживает правки и отправляет новую версию изменённого файла. Копия по расписанию пока полная. Сначала проверим, что при повторном подключении и пересканировании неизменённые файлы не отправляются заново. Затем добавим инкрементальные зашифрованные копии и измерим экономию от передачи отдельных частей крупных файлов. Возможность сделать независимую полную копию сохраним.
- **Анимация установки.** Добавить анимацию папки из главного окна с учётом системной настройки Windows. Название этапа и ход установки должны оставаться видны и без анимации.

### Отдельные исследования

- **Два ПК.** Согласовать правила конфликтов, переименований и удаления. При двух независимых правках без сети сохранить обе версии.
- **Базы данных.** В 0.7.6 проверили восстановление SQL Server LocalDB и целостность записей. При изменении экспорта или восстановления повторить [проверку импорта](docs/locked-files-validation.md) для остальных СУБД.

Мобильное приложение, отдельная буква диска и медиаплеер в эти этапы не входят. [Сообщить о проблеме или предложить функцию](https://github.com/AkumaHacai/NoTelegram-file-sync/issues/new/choose). Используйте вымышленные имена файлов и чатов. Не публикуйте данные входа, ссылки на прокси и личные журналы.
