# NoTFS changes

## 0.7.3 · Folder schedules and Telegram proxies

This Windows 11 alpha includes the work from the 0.7.1 and 0.7.2 development builds. The previous public version was [0.7.0](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.0).

### Schedule each folder

- In **Settings → Schedule**, set separate times for syncing changes and creating full encrypted backups. Choose every day or selected weekdays, check the next run and edit or remove a job. Existing hourly backup intervals and the shared sync timer still work.
- NoTFS uses the Windows clock. Scheduled folders reconnect when you sign back in to the same account. Each overdue job runs once after a break. Keep the app open and signed in. If two jobs are due together, the backup starts first. Manual sync leaves the next scheduled time unchanged.
- Removing a sync schedule disconnects the folder. Files on disk and in the chat stay in place. Keep the recovery key or password for each backup.

### Connect to Telegram

- Open **Settings → Proxy** before signing in or during a session. Direct connections are the default. Choose a manually configured Windows proxy, SOCKS5, HTTP CONNECT or MTProto. You can paste Telegram SOCKS5 and MTProto links and test a route without signing in.
- Changing the server or port clears the form’s credentials and cancels any test in progress. **Apply** saves the setting when transfers are idle. An unavailable proxy does not trigger a switch to direct access.
- Windows protects the saved choice separately for the production and test networks. **No proxy → Apply** clears it for the selected network. The [proxy setting](PRIVACY.md#telegram-proxy-settings-in-073) applies to the desktop app’s Telegram traffic. It leaves Telegram Desktop, Windows and GitHub update checks unchanged.

### Upgrading from 0.7.0

- Look for **NoTFS** in the window title, Start menu, File Explorer, MSI and Telegram device list. The profile location, link identifiers, message tags, archive formats and update address are unchanged. Sign-in explains which uploads are readable by chat members.
- The [four language guides](README.md) include new walkthroughs. Windows packages now include a component inventory and bundled license notices. Both MSI and ZIP are unsigned. Compare the download with `SHA256SUMS.txt` from the same release.
- Before going back to 0.7.0 or 0.7.1, change fixed-time backups to intervals or remove those jobs in 0.7.3. Older builds cannot load a backup journal containing calendar entries. Builds before 0.7.3 ignore the saved proxy and may connect directly.

### Что изменилось в 0.7.3

В **Настройки → Расписание** можно задать время синхронизации и время зашифрованной копии для каждой папки. При следующем входе в тот же аккаунт NoTFS выполнит каждое пропущенное задание один раз. В **Настройки → Прокси** можно проверить связь с Telegram до входа и выбрать ручной прокси Windows, SOCKS5, HTTP CONNECT или MTProto.

Приложение теперь называется **NoTFS**. Профиль и прежние архивы сохраняются. Перед откатом к 0.7.0 или 0.7.1 переведите копии с точным временем на интервалы в часах или удалите эти задания. У более ранних версий нет настройки прокси, и они могут подключаться напрямую.

[Schedule demo](README.md#schedule-sync-and-backups) · [Proxy demo](README.md#connect-through-a-proxy) · [Live Telegram test](docs/status.md#live-telegram-test) · [Инструкция для Windows](docs/desktop.md)

## Earlier alpha builds

| Build | Highlights |
| --- | --- |
| [0.7.0](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.0) | Retry busy files, inspect locks, handle interrupted sends and select file types for sync and backup. |
| [0.6.0](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.6.0) | Verify media sync, reconcile pending deliveries and review recent errors locally. |
| [0.5.0](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.5.0) | Schedule snapshots, use Windows volume snapshots and verify database exports. |
| [0.4.0](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.4.0) | Connect folders, control scan intervals and back up SQLite databases. |
| [0.3.1](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.3.1) | Maintenance update for Windows x64 and ARM64. |
| [0.3.0](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.3.0) | Check for updates on GitHub and recover earlier file versions. |
| [0.2.0](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.2.0) | Windows builds for x64 and ARM64 with Explorer integration, folder sync and encrypted backups. |

Before upgrading, keep an independent copy of important files and any recovery keys. [Windows guide](docs/desktop.md) · [Known limits](docs/status.md)
