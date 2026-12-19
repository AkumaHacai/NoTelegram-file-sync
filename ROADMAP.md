# NoTFS roadmap

NoTFS is an alpha for Windows 11. The priority is to make it easy to check that a file can be read back and to return a connected folder to local storage. [Current behaviour](README.md) · [Test evidence](docs/status.md) · [Release checklist](docs/release.md)

## Before the first public build

- [x] **Recover without the original PC.** The maintainer [confirmed recovery from Telegram](docs/recovery-test.md#results) on a clean Windows profile with a local key, a protected key in Saved Messages and a protected key in the backup chat.
- [ ] **Check recovery failures.** Record the results of a wrong password, a missing part and an interrupted restore in a disposable live test. Verify that a retry leaves existing files intact.
- [ ] **Check the first run with other people.** Test installation, login, a three-file folder, opening one file in Explorer, downloading a previous version and returning all files to the PC. Record where help was needed.
- [ ] **Review the distribution.** Check API requirements, channel behaviour, package provenance and third-party notices. Disclose unsigned alpha builds and evaluate publisher signing before broader distribution. Verify download and update access separately when the project becomes public.
- [ ] **Verify interruption handling on real devices.** Test low disk space, a network break during read-back and restart with unsent edits. Document what stays on the PC in each case.

## Next areas to explore

| Need | First useful result |
| --- | --- |
| Understand storage costs | Show expected network traffic, local staging space and skipped files before a large operation. |
| Check a backup | Give a clear recovery report covering missing objects, required keys, exclusions and the actual restored data. |
| Use more than one PC | Define conflict, rename and deletion rules and test two real clients before offering two-way sync. |
| Protect working databases | Repeat end-to-end export and import checks for each supported database and document what a successful verification guarantees. |

There are no fixed delivery dates for these features. A separate drive letter, a mobile app and a media player are outside the current Windows release. [Suggest a workflow](https://github.com/AkumaHacai/NoTelegram-file-sync/issues/new/choose) with a concrete example and your constraints.

## Ближайшие задачи

Автор проекта проверил восстановление из Telegram на чистом профиле со всеми тремя вариантами хранения ключа. Дальше проверим весь путь от установки до отключения папки и поведение при неверном пароле, потере части архива, обрыве связи или нехватке места. Отдельно проверим условия распространения и происхождение сборок. Двусторонняя синхронизация требует согласованных правил конфликтов и тестов на двух ПК. [Как помочь](CONTRIBUTING.md)
