# NoTFS roadmap

[План на русском](#план-на-русском) / [Technical plan and acceptance tests in Russian](docs/technical-plan.md) / [Release history](https://github.com/AkumaHacai/NoTelegram-file-sync/releases)

Windows 11 x64 and ARM64 / Updated 28 December 2026

## Available in 0.7.6

**[Stable 0.7.6](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.6)** / [Windows guide](README.md) / [Changes since 0.7.5](CHANGELOG.md) / [Test results](docs/status.md#076-release-checks)

- Connect a folder once. While NoTFS is running and signed in, it saves a new version when file contents change. Set a separate schedule for full encrypted backups in the same folder settings.
- Choose an existing Telegram topic, including General. Create new topics in Telegram. Review your synced versions of one folder before removing them from the chat. The operation leaves local files and encrypted backups in place.
- Open connected folders through File Explorer. NoTFS now retries if Windows briefly locks a shortcut. Ordinary sync preserves empty files and directories. The transfer queue shows warnings and the settings panel keeps your draft while you visit other dialogs.

**Follow-up for 0.7.6.** The 16 topic tests used simulated TDLib responses. A [live test in a private Telegram test group](docs/technical-plan.md#076) is still open for delivery to General and another topic, multipart recovery, permission changes and deletion limited to the selected folder. The Windows installation, Explorer and Cloud Files checks passed.

## Next milestones

[0.8](https://github.com/AkumaHacai/NoTelegram-file-sync/tree/codex/0.8-rc-checks) includes the restore fixes from the code review. [Download 0.9.0-pre.1 for x64 or ARM64](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.9.0-pre.1) to try the new restore workflow and optional background operation. The stable channel stays on **0.7.6**.

**ARM64 preview.** Installation and upgrades passed. The [Windows test desktop](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/runs/52278556227) rejected both the standard Windows icon and the NoTFS icon. NoTFS kept its window open. We still need to verify successful tray registration on another ARM64 desktop.

| Version | What changes for users | What we still need to verify |
| --- | --- | --- |
| [0.8](docs/technical-plan.md#08) | Check the key, available parts, traffic and free space before downloading backup volumes. Resume an interrupted restore and open its report from the transfer queue. | Restore with all three key locations on a clean Windows profile. Test low space across two drives and a real interruption. |
| [0.9](docs/technical-plan.md#09) | Opt in to Windows sign-in startup. Keep working with the window closed, pause from the tray or quit completely. | Check sleep, wake, loss of network and a second launch. Each overdue job should run once. Quitting must stop transfers. |
| [1.0](docs/technical-plan.md#10) | Install, upgrade, bring online files back to disk and disconnect a folder without help. | Repeat the full workflow on x64 and ARM64 with new users. Verify offline access and recovery. Document the signing and distribution decisions. |

## Planned work without a release date

- **[Upload only what changed](docs/technical-plan.md#передача-изменений).** Folder sync already tracks edits and sends a new version of a changed file. A scheduled encrypted backup still uploads a full snapshot. First, verify that reconnecting or rescanning sends no unchanged files. Then let encrypted snapshots reuse verified data and measure whether reusing parts helps with large files. Keep independent full backups available.
- **[NoTFS installer](docs/technical-plan.md#установщик-notfs).** Design a Windows setup window with the welcome screen’s folder animation. Show the real installation step, support reduced motion and offer recovery if an update fails. Keep MSI for unattended setup and ZIP for portable use.

## Separate experiments

- **Two PCs.** Define how conflicts, renames and deletions work. Retain both versions when two offline edits meet.
- **Databases.** The 0.7.6 tests restored a SQL Server LocalDB backup and verified the committed records. Repeat the [database import tests](docs/locked-files-validation.md) for other engines when export or recovery changes.

A mobile app, a separate drive letter and a media player are outside these Windows milestones. [Suggest a change](https://github.com/AkumaHacai/NoTelegram-file-sync/issues/new/choose) using invented file and chat names. Keep credentials, proxy links and private logs out of public reports.

## План на русском

**[Стабильная 0.7.6](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.6)** / [Руководство](README.ru.md) / [Изменения с 0.7.5](CHANGELOG.md) / [Проверки](docs/status.md#что-проверяли) / [Технический план](docs/technical-plan.md)

- Подключите папку один раз. Пока NoTFS открыт и вы вошли в аккаунт, приложение сохраняет версии изменённых файлов. В настройках этой же папки можно назначить расписание полной зашифрованной копии.
- Выберите существующую тему Telegram, включая General. Новые темы создаются в Telegram. Перед удалением одной папки из чата можно проверить список своих версий. Локальные файлы и зашифрованные копии сохранятся.
- В Проводнике есть ярлыки подключённых папок. Если Windows кратковременно блокирует ярлык, NoTFS повторяет попытку его создать. Синхронизация сохраняет пустые файлы и папки. В очереди видны предупреждения, а настройки помнят черновик при переходе в другие разделы.

**Что ещё проверить в 0.7.6.** В 16 тестах тем использовали имитацию ответов TDLib. Отдельно остаётся [проверка в закрытой группе тестовой сети Telegram](docs/technical-plan.md#076). Нужно подтвердить доставку в General и вторую тему, восстановление по частям, реакцию на потерю прав и удаление в пределах выбранной папки. Установка, Проводник и облачный режим проверены в Windows.

### Ближайшие этапы

В [0.8](https://github.com/AkumaHacai/NoTelegram-file-sync/tree/codex/0.8-rc-checks) исправили ошибки восстановления, найденные при ревью. В [0.9.0-pre.1 для x64 и ARM64](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.9.0-pre.1) можно попробовать новое восстановление и работу в фоне. Стабильная версия остаётся **0.7.6**.

**Предварительная версия для ARM64.** Установка и обновление прошли проверку. На [тестовом рабочем столе Windows](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/runs/52278556227) система отклонила и стандартный значок Windows, и значок NoTFS. Окно приложения осталось открытым. Успешную работу трея ещё нужно подтвердить на другом компьютере с ARM64.

| Версия | Что получит пользователь | Что осталось проверить |
| --- | --- | --- |
| [0.8](docs/technical-plan.md#08) | До скачивания томов проверить ключ, доступность частей, трафик и место на дисках. Продолжить прерванное восстановление и открыть отчёт из очереди. | Восстановить копии с тремя вариантами хранения ключа в чистом профиле Windows. Проверить нехватку места на двух дисках и реальный обрыв. |
| [0.9](docs/technical-plan.md#09) | Включить автозапуск при входе в Windows, закрыть окно без остановки заданий, поставить их на паузу в трее или полностью выйти. | Сон, пробуждение, потеря сети и повторный запуск. Каждое просроченное задание выполняется один раз. После выхода передачи прекращаются. |
| [1.0](docs/technical-plan.md#10) | Самостоятельно установить и обновить NoTFS, вернуть облачные файлы на диск и отключить папку. | Пройти весь путь с новыми пользователями на x64 и ARM64. Проверить работу без сети и восстановление. Зафиксировать решения по подписи и распространению. |

### В плане без привязки к версии

- **[Передача только изменений](docs/technical-plan.md#передача-изменений).** Синхронизация уже отслеживает правки и отправляет новую версию изменённого файла. Копия по расписанию пока полная. Сначала проверим, что при повторном подключении и пересканировании неизменённые файлы не отправляются заново. Затем добавим инкрементальные зашифрованные копии и измерим экономию от передачи отдельных частей крупных файлов. Возможность сделать независимую полную копию сохраним.
- **[Свой установщик NoTFS](docs/technical-plan.md#установщик-notfs).** Спроектируем окно в стиле приложения с анимацией папки с главного экрана. Оно покажет текущий этап установки и поможет вернуть рабочую версию при сбое. Анимацию можно будет отключить. Для автоматической установки останется MSI, для переносного запуска — ZIP.

### Отдельные исследования

- **Два ПК.** Согласовать правила конфликтов, переименований и удаления. При двух независимых правках без сети сохранить обе версии.
- **Базы данных.** В 0.7.6 проверили восстановление SQL Server LocalDB и целостность записей. При изменении экспорта или восстановления повторить [проверку импорта](docs/locked-files-validation.md) для остальных СУБД.

Мобильное приложение, отдельная буква диска и медиаплеер в эти этапы не входят. [Сообщить о проблеме или предложить функцию](https://github.com/AkumaHacai/NoTelegram-file-sync/issues/new/choose). Используйте вымышленные имена файлов и чатов. Не публикуйте данные входа, ссылки на прокси и личные журналы.
