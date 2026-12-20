# NoTFS changes

## Unreleased

### 0.7.3 development build

- Choose how NoTFS connects to Telegram from **Settings → Proxy** before sign-in or in an open session. Direct connections remain the default. The other options are the manual Windows proxy, SOCKS5, HTTP CONNECT and MTProto.
- Paste a Telegram SOCKS5 or MTProto link to fill in the form. Test a proxy without opening a Telegram session. Changing the server or port clears the credentials and cancels any check in progress.
- Windows protects saved connection settings separately for production and test networks. Selecting **No proxy → Apply** removes the saved choice for that network. Older versions ignore this setting and may connect directly.

### 0.7.2 development build

- Choose a local time and weekdays for each connected folder or encrypted backup in **Settings → Schedule**. View the next run, change the time or remove a job. Existing hourly backup intervals and the shared sync timer remain available.
- Folders with an explicit schedule reconnect after sign-in to the same account. Each missed job runs once after a break. A manual sync leaves the next scheduled time unchanged.
- Existing backup intervals carry over. Before returning to 0.7.1, switch fixed-time backups to intervals or remove those jobs in 0.7.2. The older app cannot load a backup journal containing calendar entries.

### 0.7.1 development build

- The Windows title, welcome screen, File Explorer entry, Start shortcut, MSI and Telegram device label now use **NoTFS**. Profile directories, link registration identifiers, message tags, archive formats and the update address stay compatible with existing installations.
- Sign-in text distinguishes ordinary file transfers from encrypted backups. The four getting-started guides now cover installation, recovery and how to disconnect a folder.
- Windows packages include a component inventory and bundled license notices. The packaging check verifies the product name and shortcut.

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
