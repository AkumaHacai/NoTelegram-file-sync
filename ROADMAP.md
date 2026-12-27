# NoTFS roadmap

[План на русском](#план-на-русском) · [Technical plan and acceptance tests in Russian](docs/technical-plan.md) · [Release history](https://github.com/AkumaHacai/NoTelegram-file-sync/releases)

Windows 11 x64 and ARM64 · Updated 27 December 2026

## Available in 0.7.5

**[Stable 0.7.5](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.5)** lets you choose which folders to restore, where to put temporary downloads and whether to download files now or open them on demand. You can schedule sync and encrypted backups separately. Automatic connection selection can try direct access, the Windows proxy and a local TG WS Proxy. [Stable guide](https://github.com/AkumaHacai/NoTelegram-file-sync/blob/v0.7.5/README.md) · [Test results](docs/status.md#075-release-checks)

## 0.7.6 preview

**[0.7.6-pre.4](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.6-pre.4)** is a manual install. Close NoTFS first. Windows packages are unsigned. Keep independent copies of important data and recovery keys.

- Connect a folder once. NoTFS saves versions as files change while the app is running and signed in. Schedule full encrypted backups in the same folder settings.
- Choose an existing Telegram topic, including General. Create new topics in Telegram. Review and remove your synced versions of one folder from a chat. Local files and encrypted backups stay in place.
- Use Explorer shortcuts and commands, recover empty files and folders through regular sync, see transfer warnings and return to unsaved settings after opening another dialog.

[Preview guide](https://github.com/AkumaHacai/NoTelegram-file-sync/blob/v0.7.6-pre.4/README.md) · [Changes since 0.7.5](https://github.com/AkumaHacai/NoTelegram-file-sync/blob/v0.7.6-pre.4/CHANGELOG.md) · [What the preview tests cover](https://github.com/AkumaHacai/NoTelegram-file-sync/blob/v0.7.6-pre.4/docs/status.md#076-pre4-preview-checks)

## Proposed priorities

The next release depends on the checks below. These are goals without fixed dates.

| Version | What changes for users | What we still need to verify |
| --- | --- | --- |
| [0.7.6](docs/technical-plan.md#076) | Bring the preview features into the stable channel. | In a real test group, verify General and a second topic, every part of a large file, recovery and deletion limited to the selected folder. Repeat Explorer and cloud checks on a clean profile. |
| [0.8](docs/technical-plan.md#08) | Check an encrypted backup before downloading its data. Show the key needed, missing parts, estimated traffic and disk space. Resume an interrupted restore safely. | Try a wrong key, a missing last part, a full disk and a restart. Verify the restored bytes and confirm that existing files are untouched. |
| [0.9](docs/technical-plan.md#09) | Opt in to Windows sign-in startup. Keep working with the window closed, pause from the tray or quit completely. | Check sleep, wake, loss of network and a second launch. Each overdue job should run once. Quitting must stop transfers. |
| [1.0](docs/technical-plan.md#10) | Install, upgrade, bring online files back to disk and disconnect a folder without help. | Repeat the full workflow on x64 and ARM64 with new users. Verify offline access and recovery. Document the signing and distribution decisions. |

## Separate experiments

- **Two PCs.** Define how conflicts, renames and deletions work. Retain both versions when two offline edits meet.
- **Incremental backups.** Measure upload savings and find out which snapshots remain recoverable if a shared part goes missing. Scheduled desktop backups currently create full snapshots.
- **Databases.** [Earlier local tests](docs/locked-files-validation.md) imported real exports into disposable databases. Repeat them on the release candidate and check the restored records.

A mobile app, a separate drive letter and a media player are outside these Windows milestones. [Suggest a change](https://github.com/AkumaHacai/NoTelegram-file-sync/issues/new/choose) using invented file and chat names. Keep credentials, proxy links and private logs out of public reports.

## План на русском

**[Стабильная 0.7.5](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.5)** позволяет выбрать папки и диск для восстановления, скачать файлы сразу или открывать их по запросу. Синхронизацию и зашифрованные копии можно запускать по отдельным расписаниям. Доступен автоматический выбор подключения. [Руководство 0.7.5](https://github.com/AkumaHacai/NoTelegram-file-sync/blob/v0.7.5/README.ru.md) · [Результаты проверок](docs/status.md#что-проверяли)

**[Предварительная 0.7.6-pre.4](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.6-pre.4)** устанавливается вручную после закрытия NoTFS. Пакеты без цифровой подписи. Храните отдельные копии важных данных и ключи восстановления.

- Пока NoTFS открыт и вы вошли в аккаунт, приложение сохраняет версии изменённых файлов. Расписание полной зашифрованной копии настраивается у той же папки.
- Можно выбрать существующую тему Telegram, включая General. Новые темы создаются в Telegram. Перед удалением одной папки из чата видно, какие ваши сообщения исчезнут. Локальные файлы и зашифрованные копии сохранятся.
- В Проводнике есть ярлыки и команды NoTFS. Обычная синхронизация сохраняет пустые файлы и папки. В окне видны ошибки передач, а настройки помнят черновик при переходе в другие разделы.

[Руководство pre.4](https://github.com/AkumaHacai/NoTelegram-file-sync/blob/v0.7.6-pre.4/README.ru.md) · [Изменения с 0.7.5](https://github.com/AkumaHacai/NoTelegram-file-sync/blob/v0.7.6-pre.4/CHANGELOG.md) · [Технический план и тесты по версиям](docs/technical-plan.md)

### Ближайшие этапы

Сроки зависят от результатов испытаний. Каждый номер версии ведёт к задачам и условиям выпуска.

| Версия | Что получит пользователь | Что осталось проверить |
| --- | --- | --- |
| [0.7.6](docs/technical-plan.md#076) | Возможности предварительной сборки в стабильном канале. | В тестовой группе Telegram проверить General и вторую тему, все части большого файла, восстановление и удаление только выбранной папки. На чистом профиле повторить сценарии Проводника и облака. |
| [0.8](docs/technical-plan.md#08) | До скачивания данных архива узнать, какой нужен ключ, все ли части доступны, сколько потребуется места и трафика. Продолжить восстановление после обрыва. | Неверный ключ, пропавшая последняя часть, заполненный диск и перезапуск. Сверить восстановленные данные и сохранность прежних файлов. |
| [0.9](docs/technical-plan.md#09) | Включить автозапуск при входе в Windows, закрыть окно без остановки заданий, поставить их на паузу в трее или полностью выйти. | Сон, пробуждение, потеря сети и повторный запуск. Каждое просроченное задание выполняется один раз. После выхода передачи прекращаются. |
| [1.0](docs/technical-plan.md#10) | Самостоятельно установить и обновить NoTFS, вернуть облачные файлы на диск и отключить папку. | Пройти весь путь с новыми пользователями на x64 и ARM64. Проверить работу без сети и восстановление. Зафиксировать решения по подписи и распространению. |

### Отдельные исследования

- **Два ПК.** Согласовать правила конфликтов, переименований и удаления. При двух независимых правках без сети сохранить обе версии.
- **Инкрементальные копии.** Измерить экономию трафика и проверить, какие снимки можно восстановить при потере общего блока. Сейчас каждая копия по расписанию в приложении полная.
- **Базы данных.** [На локальном стенде](docs/locked-files-validation.md) уже проверяли импорт реальных экспортов во временные базы. На кандидате в выпуск нужно повторить импорт и сверить записи.

Мобильное приложение, отдельная буква диска и медиаплеер в эти этапы не входят. [Сообщить о проблеме или предложить функцию](https://github.com/AkumaHacai/NoTelegram-file-sync/issues/new/choose). Используйте вымышленные имена файлов и чатов. Не публикуйте данные входа, ссылки на прокси и личные журналы.
