# NoTFS roadmap

[План на русском](#план-на-русском) · [Technical plan and acceptance tests in Russian](docs/technical-plan.md) · [Release history](https://github.com/AkumaHacai/NoTelegram-file-sync/releases)

Windows 11 x64 and ARM64 · Updated 27 December 2026

## Available in 0.7.6

**[Stable 0.7.6](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.6)** · [Windows guide](README.md) · [Changes since 0.7.5](CHANGELOG.md) · [Test results](docs/status.md#076-release-checks)

- Connect a folder once. While NoTFS is running and signed in, it saves a new version when file contents change. Set a separate schedule for full encrypted backups in the same folder settings.
- Choose an existing Telegram topic, including General. Create new topics in Telegram. Review your synced versions of one folder before removing them from the chat. The operation leaves local files and encrypted backups in place.
- Open connected folders through File Explorer. NoTFS now retries if Windows briefly locks a shortcut. Ordinary sync preserves empty files and directories. The transfer queue shows warnings and the settings panel keeps your draft while you visit other dialogs.

**Follow-up for 0.7.6.** The 16 topic tests used simulated TDLib responses. A [live test in a private Telegram test group](docs/technical-plan.md#076) is still open for delivery to General and another topic, multipart recovery, permission changes and deletion limited to the selected folder. The Windows installation, Explorer and Cloud Files checks passed.

## Next milestones

**0.8 is next.** The priority is to tell users whether a backup can be restored before downloading its volumes. Release dates depend on testing.

| Version | What changes for users | What we still need to verify |
| --- | --- | --- |
| [0.8](docs/technical-plan.md#08) | Check an encrypted backup before downloading its data. Show the key needed, missing parts, estimated traffic and disk space. Resume an interrupted restore safely. | Try a wrong key, a missing last part, a full disk and a restart. Verify the restored bytes and confirm that existing files are untouched. |
| [0.9](docs/technical-plan.md#09) | Opt in to Windows sign-in startup. Keep working with the window closed, pause from the tray or quit completely. | Check sleep, wake, loss of network and a second launch. Each overdue job should run once. Quitting must stop transfers. |
| [1.0](docs/technical-plan.md#10) | Install, upgrade, bring online files back to disk and disconnect a folder without help. | Repeat the full workflow on x64 and ARM64 with new users. Verify offline access and recovery. Document the signing and distribution decisions. |

## Separate experiments

- **Two PCs.** Define how conflicts, renames and deletions work. Retain both versions when two offline edits meet.
- **Incremental backups.** Measure upload savings and find out which snapshots remain recoverable if a shared part goes missing. Scheduled desktop backups currently create full snapshots.
- **Databases.** The 0.7.6 tests restored a SQL Server LocalDB backup and verified the committed records. Repeat the [database import tests](docs/locked-files-validation.md) for other engines when export or recovery changes.

A mobile app, a separate drive letter and a media player are outside these Windows milestones. [Suggest a change](https://github.com/AkumaHacai/NoTelegram-file-sync/issues/new/choose) using invented file and chat names. Keep credentials, proxy links and private logs out of public reports.

## План на русском

**[Стабильная 0.7.6](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.6)** · [Руководство](README.ru.md) · [Изменения с 0.7.5](CHANGELOG.md) · [Проверки](docs/status.md#что-проверяли) · [Технический план](docs/technical-plan.md)

- Подключите папку один раз. Пока NoTFS открыт и вы вошли в аккаунт, приложение сохраняет версии изменённых файлов. В настройках этой же папки можно назначить расписание полной зашифрованной копии.
- Выберите существующую тему Telegram, включая General. Новые темы создаются в Telegram. Перед удалением одной папки из чата можно проверить список своих версий. Локальные файлы и зашифрованные копии сохранятся.
- В Проводнике есть ярлыки подключённых папок. Если Windows кратковременно блокирует ярлык, NoTFS повторяет попытку его создать. Синхронизация сохраняет пустые файлы и папки. В очереди видны предупреждения, а настройки помнят черновик при переходе в другие разделы.

**Что ещё проверить в 0.7.6.** В 16 тестах тем использовали имитацию ответов TDLib. Отдельно остаётся [проверка в закрытой группе тестовой сети Telegram](docs/technical-plan.md#076). Нужно подтвердить доставку в General и вторую тему, восстановление по частям, реакцию на потерю прав и удаление в пределах выбранной папки. Установка, Проводник и облачный режим проверены в Windows.

### Ближайшие этапы

**Следующая версия — 0.8.** В приоритете проверка возможности восстановления до загрузки томов архива. Сроки зависят от результатов испытаний.

| Версия | Что получит пользователь | Что осталось проверить |
| --- | --- | --- |
| [0.8](docs/technical-plan.md#08) | До скачивания данных архива узнать, какой нужен ключ, все ли части доступны, сколько потребуется места и трафика. Продолжить восстановление после обрыва. | Неверный ключ, пропавшая последняя часть, заполненный диск и перезапуск. Сверить восстановленные данные и сохранность прежних файлов. |
| [0.9](docs/technical-plan.md#09) | Включить автозапуск при входе в Windows, закрыть окно без остановки заданий, поставить их на паузу в трее или полностью выйти. | Сон, пробуждение, потеря сети и повторный запуск. Каждое просроченное задание выполняется один раз. После выхода передачи прекращаются. |
| [1.0](docs/technical-plan.md#10) | Самостоятельно установить и обновить NoTFS, вернуть облачные файлы на диск и отключить папку. | Пройти весь путь с новыми пользователями на x64 и ARM64. Проверить работу без сети и восстановление. Зафиксировать решения по подписи и распространению. |

### Отдельные исследования

- **Два ПК.** Согласовать правила конфликтов, переименований и удаления. При двух независимых правках без сети сохранить обе версии.
- **Инкрементальные копии.** Измерить экономию трафика и проверить, какие снимки можно восстановить при потере общего блока. Сейчас каждая копия по расписанию в приложении полная.
- **Базы данных.** В 0.7.6 проверили восстановление SQL Server LocalDB и целостность записей. При изменении экспорта или восстановления повторить [проверку импорта](docs/locked-files-validation.md) для остальных СУБД.

Мобильное приложение, отдельная буква диска и медиаплеер в эти этапы не входят. [Сообщить о проблеме или предложить функцию](https://github.com/AkumaHacai/NoTelegram-file-sync/issues/new/choose). Используйте вымышленные имена файлов и чатов. Не публикуйте данные входа, ссылки на прокси и личные журналы.
