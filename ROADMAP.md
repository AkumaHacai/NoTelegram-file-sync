# NoTFS roadmap

[How to use NoTFS](README.md) · [Test results](docs/status.md) · [Release checklist](docs/release.md) · [План на русском](#план-на-русском)

## Available in 0.7.4

[Download NoTFS 0.7.4](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.4) for Windows 11. [Job history](CHANGELOG.md#074--job-history-and-retries) shows when a failed transfer will retry. Recurring backups reuse confirmed parts. New connections and existing schedules upload changes by default. You can enable downloads for a matching folder in Saved Messages and separately choose whether its documents appear in File Explorer.

Windows 11 users can [schedule sync and encrypted backups](README.md#schedule-sync-and-backups) separately and [test a Telegram proxy](README.md#connect-through-a-proxy) before sign-in. A [live x64 run](docs/status.md#live-telegram-test) verified that the two jobs share a queue, a missed sync runs once after restart and the restored bytes match. The maintainer also [checked recovery](docs/recovery-test.md#results) on a clean Windows profile with all three key locations.

[Windows and Telegram tests](docs/status.md) cover interrupted transfers, large backups, recovery and folder download settings. Switching between two independent live proxies and abrupt power loss are still open checks.

## In development for 0.7.5

Pick folders and a destination on the receiving PC. Save regular files or open them on demand. Stage downloads in that destination, check free space and preserve local edits on retry. [Development checks](docs/status.md#075-development-checks) cover a live Telegram download and a separate Windows Cloud Files test. Before release, repeat the transfer on a second volume and check what happens if a removable drive disappears.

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

**В разработке для 0.7.5.** Выбор папок и места восстановления на втором ПК, обычные файлы или открытие по запросу, временные файлы в выбранной папке и повтор без перезаписи местных изменений. Перед выпуском нужна проверка на другом диске, в том числе при отключении накопителя.

В [NoTFS 0.7.4](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.4) можно настроить расписание и прокси, посмотреть [историю заданий](docs/desktop.md#история-заданий-и-повторы) и повторить прерванную передачу. Папки по умолчанию работают на отправку. Приём из «Избранного» и показ документов в Проводнике включаются отдельно. [Результаты испытаний](docs/status.md#что-проверяли).

Сроки и состав следующих версий зависят от результатов испытаний и отзывов.

1. **0.8. Проверка копии перед восстановлением.** Показать, какой нужен ключ, все ли части доступны, сколько места и трафика потребуется. Проверить неверный пароль, потерянную часть, нехватку места и повтор после прерывания. Существующие файлы должны остаться целыми.
2. **0.9. Работа в фоне по выбору пользователя.** Автозапуск при входе в Windows, управление через трей, пауза и полный выход. После сна или перезапуска каждое пропущенное задание должно выполниться один раз.
3. **Готовность к 1.0.** Проверить весь путь от установки до скачивания и отключения папки на обеих архитектурах. Провести испытания с новыми пользователями и решить вопрос подписи издателя.

Отдельно проверим восстановление баз данных после экспорта. Для двусторонней синхронизации сначала нужны понятные правила конфликтов, переименований и удаления. В испытаниях с двумя ПК при одновременной правке должны сохраниться обе версии файла.
