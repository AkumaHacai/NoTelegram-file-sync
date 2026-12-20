# NoTFS roadmap

[How to use NoTFS](README.md) · [Test results](docs/status.md) · [Release checklist](docs/release.md) · [План на русском](#план-на-русском)

## 0.7.3 baseline

Windows 11 users can [schedule sync and encrypted backups](README.md#schedule-sync-and-backups) separately and [test a Telegram proxy](README.md#connect-through-a-proxy) before sign-in. A [live x64 run](docs/status.md#live-telegram-test) verified that the two jobs share a queue, a missed sync runs once after restart and the restored bytes match. The maintainer also [checked recovery](docs/recovery-test.md#results) on a clean Windows profile with all three key locations.

## 0.7.4 pre-release

[Try 0.7.4](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.4) for [job history and retries](CHANGELOG.md#074--job-history-and-retries-pre-release). [Test results](docs/status.md) cover Windows process termination, large backups, live Telegram restores through one proxy and a simulated change of route. Switching between two independent live proxies and abrupt power loss are still open checks.

## Proposed priorities

Dates and scope depend on test results and [user reports](https://github.com/AkumaHacai/NoTelegram-file-sync/issues/new/choose). Describe a workflow using invented file and chat names. Keep credentials, proxy links and logs private.

| Milestone | What users should be able to do | How we will check it |
| --- | --- | --- |
| 0.7.4 · Job history and connection failures | See the last result, next run, skipped files and a useful reason for a delay. Retry an interrupted job without resending finished work. | Interrupt a transfer, stop the proxy and switch between two working routes. Restart NoTFS. Verify that no job or file is duplicated and the selected connection is respected. |
| 0.8 · Recovery checks | Inspect a saved backup for the required key and parts. Estimate free space and download size. Get a clear restore report. | Try a wrong password, a missing part, a full disk and an interrupted restore. Confirm that existing files stay intact. Repeat on a clean profile with each key location. |
| 0.9 · Background operation | Opt in to starting at Windows sign-in, see pending work in the tray, pause it and fully quit. | Check Windows startup, sleep, wake, loss of network and a second app launch. Exiting must stop transfers. Resume each overdue job once. |
| 1.0 readiness · Windows reliability | Install, upgrade and return all online files to local storage with clear guidance. | Test folder disconnection, offline access and recovery on x64 and ARM64. Have new users complete the flow without developer help. Evaluate publisher signing and verify the resulting packages. |

## Separate experiments

- **Two PCs.** Agree on conflict, rename and deletion rules before enabling two-way sync. Test two real clients editing the same file offline. Preserve both versions.
- **Database recovery.** Restore actual exports into disposable database instances and check committed data for every supported engine. Keep archive integrity and database usability as separate results.
- **Distribution.** Review Telegram API requirements, channel behaviour, package provenance, third-party notices and publisher signing for each wider rollout. Track decisions in the [release checklist](docs/release.md).

A mobile app, a separate drive letter and a media player are outside these Windows milestones.

## План на русском

В 0.7.3 есть расписание для каждой папки, отдельное время для зашифрованных копий и проверка прокси до входа. На Windows x64 [проверили через Telegram](docs/status.md#что-проверяли) два запуска в одну минуту, пропущенную синхронизацию после перезапуска и восстановление архива.

Сроки и состав следующих версий зависят от результатов испытаний и отзывов.

1. **[Предварительная версия 0.7.4](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.4).** [История заданий](docs/desktop.md#история-заданий-и-повторы) показывает последний результат, время повтора, пропуски и причину остановки. Проверили аварийное завершение процессов, большие копии и восстановление через Telegram. Смену прокси проверили на стенде. Остаются испытания с двумя независимыми прокси и отключением питания.
2. **0.8. Проверка копии перед восстановлением.** Показать, какой нужен ключ, все ли части доступны, сколько места и трафика потребуется. Проверить неверный пароль, потерянную часть, нехватку места и повтор после прерывания. Существующие файлы должны остаться целыми.
3. **0.9. Работа в фоне по выбору пользователя.** Автозапуск при входе в Windows, управление через трей, пауза и полный выход. После сна или перезапуска каждое пропущенное задание должно выполниться один раз.
4. **Готовность к 1.0.** Проверить весь путь от установки до скачивания и отключения папки на обеих архитектурах. Провести испытания с новыми пользователями и решить вопрос подписи издателя.

Отдельно проверим восстановление баз данных после экспорта. Для двусторонней синхронизации сначала нужны понятные правила конфликтов, переименований и удаления. В испытаниях с двумя ПК при одновременной правке должны сохраниться обе версии файла.
