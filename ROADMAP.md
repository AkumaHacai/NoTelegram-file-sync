# NoTFS roadmap

[How to use NoTFS](README.md) · [Test results](docs/status.md) · [Release checklist](docs/release.md) · [План на русском](#план-на-русском)

## Available in 0.7.5

[Download NoTFS 0.7.5](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.5) for Windows 11. [Restore selected folders](README.md#restore-folders-on-a-new-pc) as regular files or open them on demand. Pick a destination for both the files and temporary downloads. [Automatic connections](README.md#connect-through-a-proxy) can use direct access, the Windows proxy or a local TG WS Proxy.

Windows 11 users can [save file versions and schedule encrypted backups](README.md#file-versions-and-full-backups) and [test a Telegram proxy](README.md#connect-through-a-proxy) before sign-in. A [live x64 run](docs/status.md#live-telegram-test) verified that the two jobs share a queue, a missed sync runs once after restart and the restored bytes match. The maintainer also [checked recovery](docs/recovery-test.md#results) on a clean Windows profile with all three key locations.

[Windows and Telegram tests](docs/status.md) cover interrupted transfers, large backups, recovery and folder download settings. Switching between two independent live proxies and abrupt power loss are still open checks.

## Proposed priorities

Dates and scope depend on test results and [user reports](https://github.com/AkumaHacai/NoTelegram-file-sync/issues/new/choose). Describe a workflow using invented file and chat names. Keep credentials, proxy links and logs private.

| Milestone | What users should be able to do | How we will check it |
| --- | --- | --- |
| 0.8 · Recovery checks | Inspect a saved backup for the required key and parts. Estimate free space and download size. Get a clear restore report. | Try a wrong password, a missing part, a full disk and an interrupted restore. Confirm that existing files stay intact. Repeat on a clean profile with each key location. |
| 0.9 · Background operation | Opt in to starting at Windows sign-in, see pending work in the tray, pause it and fully quit. | Check Windows startup, sleep, wake, loss of network and a second app launch. Exiting must stop transfers. Resume each overdue job once. |
| 1.0 readiness · Windows reliability | Install, upgrade and return all online files to local storage with clear guidance. | Test folder disconnection, offline access and recovery on x64 and ARM64. Have new users complete the flow without developer help. Evaluate publisher signing and verify the resulting packages. |

## Separate experiments

- **Two PCs.** Agree on conflict, rename and deletion rules before enabling two-way sync. Test two real clients editing the same file offline. Preserve both versions.
- **Database recovery.** Restore actual exports into disposable database instances and check committed data for every supported engine. Keep archive integrity and database usability as separate results.
- **Distribution.** Review Telegram API requirements, channel behaviour, package provenance, third-party notices and publisher signing for each wider rollout. Track decisions in the [release checklist](docs/release.md).

A mobile app, a separate drive letter and a media player are outside these Windows milestones.

## План на русском

**В 0.7.5** можно [выбрать папки и диск для восстановления](docs/desktop.md#папки-из-telegram), скачать обычные файлы или открывать их по запросу. Временные файлы загрузки сохраняются в выбранной папке. В [настройках подключения](docs/desktop.md#прокси-telegram) появился автоматический выбор между прямым доступом, прокси Windows и TG WS Proxy. Виртуальный том NTFS проверен. Отключение физического накопителя во время передачи и ReFS остаются в плане проверок.

В [NoTFS 0.7.5](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.5) можно настроить расписание и прокси, посмотреть [историю заданий](docs/desktop.md#история-заданий-и-повторы) и повторить прерванную передачу. Папки по умолчанию работают на отправку. Приём из «Избранного» и показ документов в Проводнике включаются отдельно. [Результаты испытаний](docs/status.md#что-проверяли).

Сроки и состав следующих версий зависят от результатов испытаний и отзывов.

1. **0.8. Проверка копии перед восстановлением.** Показать, какой нужен ключ, все ли части доступны, сколько места и трафика потребуется. Проверить неверный пароль, потерянную часть, нехватку места и повтор после прерывания. Существующие файлы должны остаться целыми.
2. **0.9. Работа в фоне по выбору пользователя.** Автозапуск при входе в Windows, управление через трей, пауза и полный выход. После сна или перезапуска каждое пропущенное задание должно выполниться один раз.
3. **Готовность к 1.0.** Проверить весь путь от установки до скачивания и отключения папки на обеих архитектурах. Провести испытания с новыми пользователями и решить вопрос подписи издателя.

Отдельно проверим восстановление баз данных после экспорта. Для двусторонней синхронизации сначала нужны понятные правила конфликтов, переименований и удаления. В испытаниях с двумя ПК при одновременной правке должны сохраниться обе версии файла.
