# NoTFS changes

## 0.9.7 for Windows 11

- Fixed an upgrade failure on standard Windows accounts. In 0.9.5 and 0.9.6, the installer could exit with error 1603 before copying any files. The check for files in use now runs without requiring write access to the Windows Installer cache.
- If NoTFS still shows 0.9.4 after an update, choose **Settings → Check for updates** and install 0.9.7 directly. You can keep the installed version and your settings.

## 0.9.6 for Windows 11

- After you confirm an update in NoTFS, the installer goes straight to the current step and progress. It closes automatically. Running an MSI manually still shows Install or Repair.
- The folder from the home screen moves during installation and updates. It stays still when Windows animations are off or a contrast theme is active.

Wait for transfers to finish, then choose **Settings → Check for updates**. Quit NoTFS from the tray before starting an MSI manually. Extract the portable ZIP into a new folder.

## 0.9.5 for Windows 11

- Right-click the tray icon to check the queue, open NoTFS from the top row, pause or resume jobs and quit. NoTFS recovers the icon after Explorer restarts and can fall back to the Windows menu.
- Open the MSI for guided setup and repair. The installer reports progress, asks before canceling and announces prompts and results to screen readers. Repair replaces damaged files even when their version has not changed.
- When a file is busy, setup lets you close the application yourself. An unattended update can stop safely without closing an editor or restarting Windows.
- The chat pane stays visible when the window expands during a transition. Backups retry brief SQLite locks.

Wait for transfers to finish before upgrading from 0.9.4 or 0.9.5-pre.1. Quit from the tray before running the MSI manually. Extract the portable ZIP into a new folder. Packages are unsigned. Check the [release checksums](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/download/v0.9.5/SHA256SUMS.txt) and [test results](docs/status.md#095-tray-and-setup).

## 0.9.5-pre.1 for Windows 11 (test build)

- Right-click the tray icon to see the queue and connection status. The top row opens NoTFS. Use the other two commands to pause or resume jobs and quit. If the custom menu cannot open, the Windows menu is still available.
- The MSI has a new setup window for interactive installs and repairs. It warns if the installed NoTFS client is running, asks before canceling a running install and reports progress for each stage. Canceling an upgrade during copying lets Windows roll back to the previous client.
- The chat list stays open when a narrow window expands while its overlay is closing. A backup can retry a short SQLite lock before reporting a busy database.

The automatic updater stays on the stable channel. For this preview, wait for transfers to finish and quit from the tray. Install the matching MSI or extract the ZIP into a new folder. Keep an independent backup and your recovery keys. The packages are unsigned. Compare the SHA-256 of your download with `SHA256SUMS.txt` on the [preview page](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.9.5-pre.1). See [test coverage and limits](docs/status.md#095-pre1-tray-and-setup).

## 0.9.4 for Windows 11

- The file list follows the window more closely as you drag an edge. NoTFS prepares fewer rows outside the visible area and stops reconfiguring every row on each change of width.
- The chat pane stays aligned when you switch between wide and compact layouts. Opening it from the menu still uses the normal Windows animation.
- The window background follows the active theme while WinUI draws the next frame. Very fast dragging can still briefly reveal the background.
- Upgrade from 0.9.3 using the MSI for your architecture or extract the ZIP into a new folder. Sync settings, file versions and recovery keys are unchanged. See the [test results](docs/status.md#094-window-resizing) and [release notes](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.9.4) for checksums and test coverage.

## 0.9.3 for Windows 11

- Folder sync and cloud mode upload 20 or more edits without pausing. Each changed file keeps its previous versions in Telegram. A folder already paused in 0.9.2 needs one confirmation.
- When Telegram accepts an edit but the reply is lost, folder sync checks for another version between the original and the upload. This works even if 0.9.2 has since rewritten the index or verified delivery. An unfinished check cannot authorize a resend.
- A short lock on the index or the review file no longer interrupts a completed upload. If the check cannot be saved before a send, the file stays on the PC for the next attempt.
- Cloud upload warnings appear in the tray and chat list. For ordinary sync, check the window and job history. See the [rollback limits](docs/desktop.md#история-заданий-и-повторы) and [release notes](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.9.3).

## 0.9.3-pre.1 for Windows 11 (test build)

- Folder sync and cloud mode upload large batches of edits automatically. Each changed document keeps its previous versions in Telegram. A folder paused by a previous release still needs one confirmation. Clearing the job history, a missing chat or a failed save does not remove that pause.
- The tray and chat list flag unconfirmed cloud edits and new files even while another chat is open. Open the affected chat to check delivery before approving any retry. The mark clears if the file is deleted.
- A Telegram rate limit no longer disconnects a synced folder. NoTFS keeps the remaining edits and checks the folder again later. Cloud mode stops sending edits and new files at a limit or an outage and waits longer after each failure.
- In cloud mode, if the first copy of an approved resend arrives late, it stays in the version history and does not replace the current version on this computer. Later edits and restores of that file continue.
- Turning off cloud mode waits for the current file instead of the whole batch. An interrupted version restore finishes at the next check. Frequent autosaves delay a cloud version by up to five minutes.
- Sync checks the selected chat or topic back to the start of the batch. An interrupted check resumes without uploading confirmed versions again, even if you used 0.9.2 in between.
- A locked or damaged retry record affects only the matching document. Both file lists keep its last confirmed version when available.
- Version 0.9.2 can read scheduled sync retries and a full job history after a downgrade. See the [rollback limits](docs/desktop.md#история-заданий-и-повторы).

Install this preview manually on Windows 11 x64 or ARM64. Start with a test folder and keep an independent copy of the files and recovery keys. A successful tray icon registration on the hosted ARM64 desktop remains unconfirmed. The [release notes](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.9.3-pre.1) include the installer checks and limitations.

## 0.9.2 for Windows 11

- Cloud edits follow a renamed or moved Windows placeholder inside the same folder. Telegram keeps the original filename and version history. A rename alone sends nothing. Refreshing the folder no longer recreates an online-only file at its old path.
- When the old name is occupied by another document, the upload stops and both local files are preserved. The bulk edit check covers moved files even if an editor keeps the old size and date.
- Retrying a version restore checks Telegram for the previous delivery. An unconfirmed upload requires approval for one retry. Check the chat first because a delayed delivery can still create a duplicate.
- The installer tests keep checking upgrades from earlier previews across consecutive patch releases.

## 0.9.1 for Windows 11

- Cloud mode recovers the previous upload after a lost reply or a shutdown between the Telegram acknowledgement and the local update. The next edit builds on the verified version. A leftover lock file no longer blocks all cloud folders.
- When a full check cannot find an upload, you can approve one retry for one file in sync or cloud mode. Check the chat first. A late delivery can lead to a duplicate.
- Background mode retries unavailable folders and shows the problem in the tray. NoTFS warns when a renamed cloud file still points to its old path. An online-only file fails promptly when NoTFS knows the network is down.
- File Explorer retries unfinished shortcuts and preserves known shortcuts to disconnected drives. Upgrade checks now exercise Explorer for both previous previews.
- A busy-file prompt survives a timer tick. Download, file history, sync hints and disk-space errors use clearer wording.

## 0.9.0 for Windows 11

- Includes the 0.8 restore work. Check backup parts, key access and space on each drive before downloading. Resume in the same folder and review skipped files in Transfers. Startup cleanup removes unused temporary parts after seven days.
- Windows sign-in startup and background mode are independent opt-ins. Pause from the tray, resume or quit. A failed tray registration keeps the window accessible.
- A locked file or a failed chat refresh no longer discards other pending changes. Restore reports distinguish connection failures from damaged data.
- Search Telegram topics and distinguish duplicate names. General and closed topics were checked in a private forum.
- File Explorer updates the other folders even when a shortcut is locked. It preserves locked entries, skips incomplete shortcuts and handles trailing directory separators.
- Windows 11 x64 and ARM64 packages are unsigned. On the hosted ARM64 test desktop even a standard tray icon failed before installation. Opening NoTFS from the tray on another ARM64 desktop remains to be verified.

## 0.9.0-pre.3 for Windows 11 (test build)

- A retry after a chat list or permission failure keeps pending edits in other folders. A real network wake still requests a full check.
- Cancelling a folder prompt takes effect even if focus moves during dismissal. Hiding an unanswered prompt defers it. Neither action authorizes an upload.
- The restore report distinguishes a confirmed cache count from the last successful check. If Telegram is unavailable, expand **Last check** to see the older count.
- Search a group's topics by name or number. Closed topics can be viewed but cannot receive files. Filtering clears the selection.
- In compact windows, use **More actions** for folder comparison and refresh. Ctrl+F opens search, Esc closes it and F5 refreshes the list. A plus after the count means more files may load.
- Cloud mode and chat connection dialogs keep the main effects visible and put the rest under **Details**. Key storage hints are shorter. The sign-in screen uses a static folder icon.

## 0.9.0-pre.2 for Windows 11

This preview includes the shared restore work from the 0.8 branch. The current stable release is [0.7.6](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.6).

- Resize the window and use Ctrl+F to search. In compact mode the menu next to the chat title opens the chat list. Settings now has separate tabs for preferences and additional tools.
- Review which restore parts were confirmed before an interruption. If Telegram is unavailable, retry the check. A local read problem and a damaged backup have different messages.
- General now lists uploaded documents even when Telegram returns no results for a document-only filter. The request keeps the selected topic, and the client checks each message before showing a file.
- Keep scheduled work due when a destination is temporarily unavailable. The app checks the selected group or topic, including General, and Saved Messages before starting the job.
- Reconcile cloud writes after a lost response. An ambiguous send stays pending until the server result is known. Repeated idle checks preserve useful entries in job history.
- Keep other jobs running while a file needs a decision. A pending question takes priority in the tray. Quit NoTFS and sign out of Telegram are separate actions.
- Windows Installer now orders previews within the same release. The upgrade tests compare installed files with the portable package and verify a synthetic profile.

## 0.9.0-pre.1 for Windows 11

[Preview branch](https://github.com/AkumaHacai/NoTelegram-file-sync/tree/codex/0.9-background) / [Windows guide in Russian](docs/desktop.md) / [Test plan](docs/technical-plan.md#09)

- Check an encrypted backup before downloading its volumes. Choose the destination, supply the key and check which parts are available, how much data to download and how much space each drive needs. Keep your original key file or access to the key message and its password.
- To resume, select the same backup and parent folder. NoTFS reuses verified data when available. Open the restore report in Transfers to review the result and skipped files. Clearing completed transfers or exiting discards the reports.
- Starting at Windows sign-in and staying in the notification area after closing the window are independent choices. Both start off. Pause defers new work. Full exit stops transfers. Download online-only files before disconnecting a folder.
- A later chat refresh can reconnect a saved folder after a partial response. A manually cancelled transfer stays cancelled on exit. File Explorer commands stay in the current Windows session.
- After an interrupted restore, verified encrypted volumes expire after seven days of inactivity. Cleanup runs when the profile next opens. Source exclusions stay in a completed restore report without marking the restore as incomplete.
- A locked file can wait in the background while other folders run. The tray flags deferred decisions and paused folders. Automatic sign-in retries temporary connection failures. Scheduled work checks the exact destination even when the chat list is incomplete.
- Hidden startup delays the update check until the window opens. The notification icon can return after an Explorer restart. A second launch explains when NoTFS is closing or is already open in another Windows session.
- The welcome screen puts [Telegram feedback](https://t.me/ReplyForMe_app) in the top right and omits the routine credentials status. First-use help and the test network warning remain visible when relevant.

Exit all copies before installing the matching x64 or ARM64 MSI, or extract the ZIP into an empty directory. Disable Windows startup before moving or uninstalling that copy. These preview packages are unsigned. Compare each file with `SHA256SUMS.txt` and keep independent backups. Stable updates stay on 0.7.6. See the candidate and published installer checks in [Actions](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/workflows/installer.yml). Physical sleep, a new Windows session, all key locations on a clean profile and live topic routing still need manual verification.

## 0.7.6 · File versions, Telegram topics and folder management

[Windows 11 stable release](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.6) · [Test results](docs/status.md#076-release-checks) · [Changes since 0.7.5](https://github.com/AkumaHacai/NoTelegram-file-sync/compare/v0.7.5...v0.7.6)

- Connect a folder through **+** and keep NoTFS running and signed in. File changes create versions automatically. Use the same folder settings to schedule a full encrypted backup. Existing timed sync jobs keep their schedules.
- A failed save leaves a folder check pending. Large batches of edits pause for review. Regular sync preserves empty files and directories. Update both PCs to use the new metadata.
- Choose an existing group topic, including General. Review and remove your synced versions of a single folder for everyone in a chat. Disconnect other devices syncing that folder first. Local files and encrypted backups stay in place.
- File Explorer shows connected folders and optional menu commands. NoTFS retries when a temporary read lock prevents it from creating a shortcut.
- Sign-in help is available offline. The transfer queue shows warnings. Clearing a search restores the full list and child dialogs preserve pending settings.

**Upgrade.** In 0.7.5 and 0.7.6-pre.2 through pre.4, use **Settings → Check for updates**. On pre.1, finish transfers, close NoTFS and install the matching MSI manually. For portable use, extract the ZIP to a fresh folder. Windows packages are unsigned. Compare the SHA-256 with the published checksum list. The backup format is unchanged. Keep your recovery keys and an independent copy of important files.

**Limits of testing.** The x64 and ARM64 installation and upgrade checks passed. The 16 topic tests used simulated TDLib responses. Live delivery, multipart recovery, permission changes and scoped deletion in a Telegram test group remain unverified.

## 0.7.6-pre.4 · Settings and file search

[Windows 11 preview](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.6-pre.4) · [Test coverage](docs/status.md#076-pre4-preview-checks) · [Changes since pre.3](https://github.com/AkumaHacai/NoTelegram-file-sync/compare/v0.7.6-pre.3...v0.7.6-pre.4)

- Settings commands now line up in two columns. **Apply** is highlighted and the [Telegram feedback bot](https://t.me/ReplyForMe_app) has its own link below the buttons.
- Language, tips and key storage choices stay in the settings panel when you return from a child dialog. **Apply** saves these choices and **Cancel** discards them. If a startup update check is still running, a manual check waits for its result.
- Clearing file search restores the unfiltered list even if a previous request finishes late or another operation is busy.
- The sign-in form shows the valid API ID range. When both environment variables and Windows settings exist, it explains which credentials are in use and what the remove button clears.

Close NoTFS and install the matching MSI manually or unpack the ZIP in an empty folder. Windows packages are unsigned. Check the SHA-256, keep independent copies and retain your recovery keys. The backup format is unchanged. This preview was tested with synthetic data without a live Telegram session.

## 0.7.6-pre.3 · Sign-in help and transfer warnings

[Windows 11 preview](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.6-pre.3) · [Test coverage](docs/status.md#076-pre3-preview-checks) · [Changes since pre.2](https://github.com/AkumaHacai/NoTelegram-file-sync/compare/v0.7.6-pre.2...v0.7.6-pre.3)

- Open Telegram’s official application page from the sign-in form. **Sign-in help** includes an offline [guide for CIS users](docs/telegram-sign-in.ru.md) covering site access, API ID creation and connection settings in NoTFS.
- Invalid API ID and API Hash formats now show separate messages. Focus moves to the first field that needs attention before any Telegram connection starts.
- Failed transfers and warnings remain visible on the queue button while their entries are in the queue. An active transfer count can appear alongside the warning. The sync status has more room next to progress.
- After hiding a chat, use chat search to restore it. The “+” menu still adds or downloads folders.

Close NoTFS and install the matching MSI manually or unpack the ZIP in an empty folder. Windows packages are unsigned. Verify the SHA-256, keep independent copies and retain your recovery keys. This preview keeps the existing backup format. Actual API ID issuance and live Telegram forum transfers were outside the offline tests.

## 0.7.6-pre.2 · Recovering interrupted saves

[Windows 11 preview](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.6-pre.2) · [Test coverage](docs/status.md#076-pre2-preview-checks) · [Changes since pre.1](https://github.com/AkumaHacai/NoTelegram-file-sync/compare/v0.7.6-pre.1...v0.7.6-pre.2)

- A network failure during a save leaves a full folder check pending, even with periodic scans off. The check waits for scheduled retries and keeps edits made during recovery.
- Office and LibreOffice owner files and Vim swap files no longer trigger skipped-file warnings. Deleting or renaming a directory clears queued changes under its old path.
- When 20 or more known files change together, sync pauses. Use **Review and resume** to check the folder and approve the changes without reconnecting it.
- A damaged connection no longer disables unrelated folders. NoTFS skips conflicting records for the same destination and shows a warning in **My folders**.
- The update check now recognizes a stable release with the same numeric version as the installed preview. The app includes a [Telegram feedback link](https://t.me/ReplyForMe_app).

Install pre.2 manually. Close NoTFS and run the MSI for your architecture or extract the ZIP to an empty folder. Both packages are unsigned. Verify the SHA-256 and keep independent backups. Live delivery and removal in forum topics still need testing.

## 0.7.6-pre.1 · File versions, Telegram topics and folder controls

[Download the Windows 11 preview](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.6-pre.1) · [Test coverage](docs/status.md#076-pre1-preview-checks) · [Changes since 0.7.5](https://github.com/AkumaHacai/NoTelegram-file-sync/compare/v0.7.5...v0.7.6-pre.1)

- **Save changes automatically.** Once connected, a folder uploads new versions when its files change. Rapid saves can be grouped. Right-click a file to see its version history. Keep NoTFS running and signed in. Existing timed sync jobs keep their schedule until you switch them to version tracking.
- **Manage one folder at a time.** Use **+** to connect or recover a folder. You can schedule a full encrypted backup from the folder settings and opt into reconnecting at sign-in. Review permissions for application libraries, sensitive files and the selected chat before sending.
- **Choose a Telegram topic.** Select an existing topic for uploads, backups and recovery. NoTFS keeps the topic when retrying a job. Create new topics in Telegram.
- **Remove one folder from a chat.** Review the affected messages before confirming. This deletes your synced versions of the selected folder for everyone in the chat. Local files and encrypted backups stay in place. Disconnect other devices syncing this folder first.
- **Recover empty entries.** Ordinary sync now preserves empty files and directories. Use this version on both PCs. Older builds can show stale contents after a file is cleared.
- **Find active transfers and connected folders.** The app shows transfer progress and distinguishes partial listings. File Explorer offers shortcuts and context menu commands. Settings group folder controls and cloud mode separately.

The Windows x64 and ARM64 packages are unsigned. Compare the SHA-256 of your download with `SHA256SUMS.txt`. Close NoTFS before running the MSI or extract the portable ZIP to a fresh folder. Install this preview manually. A later stable build with the same numeric version also requires manual installation. Start with disposable files and a separate chat. Keep independent copies and recovery keys. Read the [privacy notes](PRIVACY.md) before signing in.

## 0.7.5 · Folder recovery and automatic connections

[Download 0.7.5 for Windows 11](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.5) · [Test results](docs/status.md#075-release-checks)

- **Settings → Proxy → Automatic** checks direct access to `telegram.org`, then tries the configured Windows proxy and [TG WS Proxy by Flowseal](https://github.com/Flowseal/tg-ws-proxy) when needed. TDLib confirms the actual connection. New production profiles default to Automatic. Upgrades keep the previous choice.
- **TG WS Proxy** also works as a fixed local connection without pasting the secret. NoTFS reads the current port and secret when connecting. Fixed proxy choices do not switch to a direct connection. [Connection privacy](PRIVACY.md#telegram-connection-settings)
- The GitHub updater continues to use its own HTTP client. A Telegram connectivity check or cancellation does not change Windows settings or cancel the update.

- **Restore folders** lets you choose an author, individual folders and a local destination. The dialog shows the selected size, estimated space for a new copy and free space. It remembers the last successful destination per account and checks its identity before reuse.
- **Download to this PC** saves regular files on NTFS or ReFS. A repeat run skips matching files and reports conflicts without overwriting local edits. The interrupted file starts over.
- **Open on demand** uses a separate NTFS folder inside the selected destination. Snapshots connected by 0.7.4 keep their original locations.
- Both modes stage the Telegram download cache and file assembly in the selected folder. Login data, settings and indexes stay in the Windows profile. [Recovery guide in Russian](docs/desktop.md#папки-из-telegram)

Install over 0.7.4 using **Settings → Check for updates** or the matching MSI. For portable use, extract to a fresh folder. The packages are unsigned. Compare the SHA-256 values with `SHA256SUMS.txt`. Before returning to 0.7.4, disconnect new on-demand folders and select a connection method that 0.7.4 understands. Keep the original messages and an independent copy.

## 0.7.4 · Job history and retries

[Download 0.7.4 for Windows 11](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.4) · [Test results](docs/status.md) · [Changes since 0.7.3](https://github.com/AkumaHacai/NoTelegram-file-sync/compare/v0.7.3...v0.7.4)

**Upgrading.** The app offers this release to 0.7.3 users. If you installed the 0.7.4 preview, close NoTFS and run the final MSI manually or extract the new ZIP to a fresh folder. Both builds report 0.7.4. The Windows packages are unsigned. Compare the SHA-256 of your download with the checksum list on the release page.

- **Connect folder** now defaults to upload only, including schedules saved before this change. Enable downloads for a specific Saved Messages folder when connecting it or in **Settings → File settings → Folder sync**. The first download check includes older files. NoTFS checks available space for the batch before downloading.
- Showing Saved Messages documents in File Explorer requires a separate opt-in for the current account. Turning it off keeps existing files. The separate TFS Cloud option asks before connecting the entire chat.
- A stopped recurring backup waits for a durable checkpoint before writing a local recovery key. Recovery can continue across that checkpoint without creating a second key.
- Restore cleanup on Windows now distinguishes a deleted stage from a moved one with a replacement parent. Only the original verified stage can be removed. Uncertain cases keep the warning.

- Open **Settings → Schedule → Job history** or use the history button in the transfer queue. Select a job to see its last result, next run, counts, up to eight skipped items and the reason it stopped.
- A temporary connection failure or an uncertain delivery can trigger up to three retries. NoTFS waits 1, 5 and 15 minutes after successive failures. **Retry** starts a check sooner. **Stop retries** leaves the next scheduled run in place. Changing the schedule cancels old retries.
- Monitored transfers stop after a minute without byte progress. When you resume a folder after signing in, its pending retries start again. Even a long list of skipped files can no longer hide a missing delivery confirmation.
- Sync checks the file journal. Recurring backups reuse the key and check each part in Telegram. If the connection drops before the first send, the retry can include edits to the same folder. After a possible send, NoTFS checks the existing document before continuing. It never blindly resends a part.
- Compact receipts keep large backups within the existing journal limit. NoTFS can read older receipts. A failed schedule edit or deletion preserves the previous rule and its recovery data.
- Retries use the connection selected in Settings. Applying the same proxy again reconnects it. A Telegram rate limit stops automatic retries. If a backup has a receipt, you can retry it manually when the limit expires.
- NoTFS retries brief Windows file locks and leaves existing restore destinations intact. On the next sign-in, it checks for temporary files left by an interrupted restore. If a file is still open or its identity changed, cleanup leaves it in place.
- Keep NoTFS open and signed in. A run interrupted by closing the app requires an explicit retry. A later regular run takes precedence over an old retry for the same job. One-off backups, database exports and temporary snapshots need a new manual operation or their next scheduled run.

### Что нового в 0.7.4

**Подключение папки.** По умолчанию NoTFS отправляет изменения с ПК в Telegram. Это правило действует и для старых расписаний. Чтобы получить файлы одноимённой папки, включите **Скачивать файлы этой папки из «Избранного»** при подключении или в разделе **Настройки → Работа с файлами → Синхронизация папок**. Приложение учитывает старые документы и проверяет свободное место перед загрузкой. Показ документов «Избранного» в Проводнике включается отдельно для каждого аккаунта.

**Сохранность данных.** При регулярном бэкапе NoTFS сначала сохраняет квитанцию, затем записывает локальный ключ. Повтор после сбоя использует этот же ключ. При очистке после прерванного восстановления NoTFS проверяет, что нашёл именно созданную им временную папку. Если папку переместили или заменили, приложение сохранит предупреждение.

**Установка.** Если у вас предварительная 0.7.4, закройте NoTFS и запустите финальный MSI вручную или распакуйте ZIP в новую папку. Оба выпуска имеют один номер, поэтому встроенная проверка пропустит обновление.

Откройте **Настройки → Расписание → История заданий** или нажмите значок истории в очереди. Если передача оборвалась, проверьте причину и время повтора. При временной потере связи NoTFS делает до трёх попыток с паузами в 1, 5 и 15 минут. Можно нажать **Повторить** сразу или **Завершить повторы**, сохранив расписание.

Если за минуту передача не продвинулась, NoTFS останавливает попытку. После входа и возобновления синхронизации снова работает таймер повторов. Чтобы восстановить соединение через тот же прокси, нажмите **Применить** в его настройках.

Регулярный бэкап использует прежний ключ. При обрыве до первой отправки в копию попадут свежие правки. Если документ мог попасть в Telegram, NoTFS сначала сверит его. Подтверждённые части теперь занимают меньше места в журнале. Старые квитанции читаются, а неудачное изменение или удаление расписания сохраняет прежнюю квитанцию.

При краткой блокировке журнала или папки восстановления NoTFS повторит локальную операцию. Если приложение закрылось во время восстановления, при следующем входе оно проверит, какие временные файлы создало само, и повторит очистку. Существующая папка назначения останется нетронутой. [Инструкция для Windows](docs/desktop.md#история-заданий-и-повторы) · [Хранение данных](PRIVACY.md#job-history-in-074)

## 0.7.3 · Folder schedules and Telegram proxies

This Windows 11 alpha includes the work from the 0.7.1 and 0.7.2 development builds. The previous public version was [0.7.0](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.0).

### Schedule each folder

- In **Settings → Schedule**, set separate times for syncing changes and creating full encrypted backups. Choose every day or selected weekdays, check the next run and edit or remove a job. Existing hourly backup intervals and the shared sync timer still work.
- NoTFS uses the Windows clock. Scheduled folders reconnect when you sign back in to the same account. Each overdue job runs once after a break. Keep the app open and signed in. If two jobs are due together, the backup starts first. Manual sync leaves the next scheduled time unchanged.
- Removing a sync schedule disconnects the folder. Files on disk and in the chat stay in place. Keep the recovery key or password for each backup.

### Connect to Telegram

- Open **Settings → Proxy** before signing in or during a session. Direct connections are the default. Choose a manually configured Windows proxy, SOCKS5, HTTP CONNECT or MTProto. You can paste Telegram SOCKS5 and MTProto links and test a route without signing in.
- Changing the server or port clears the form’s credentials and cancels any test in progress. **Apply** saves the setting when transfers are idle. An unavailable proxy does not trigger a switch to direct access.
- Windows protects the saved choice separately for the production and test networks. **No proxy → Apply** clears it for the selected network. The [proxy setting](PRIVACY.md#telegram-connection-settings) applies to the desktop app’s Telegram traffic. It leaves Telegram Desktop, Windows and GitHub update checks unchanged.

### Upgrading from 0.7.0

- Look for **NoTFS** in the window title, Start menu, File Explorer, MSI and Telegram device list. The profile location, link identifiers, message tags, archive formats and update address are unchanged. Sign-in explains which uploads are readable by chat members.
- The [four language guides](README.md) include new walkthroughs. Windows packages now include a component inventory and bundled license notices. Both MSI and ZIP are unsigned. Compare the download with `SHA256SUMS.txt` from the same release.
- Before going back to 0.7.0 or 0.7.1, change fixed-time backups to intervals or remove those jobs in 0.7.3. Older builds cannot load a backup journal containing calendar entries. Builds before 0.7.3 ignore the saved proxy and may connect directly.

### Что изменилось в 0.7.3

В **Настройки → Расписание** можно задать время синхронизации и время зашифрованной копии для каждой папки. При следующем входе в тот же аккаунт NoTFS выполнит каждое пропущенное задание один раз. В **Настройки → Прокси** можно проверить связь с Telegram до входа и выбрать ручной прокси Windows, SOCKS5, HTTP CONNECT или MTProto.

Приложение теперь называется **NoTFS**. Профиль и прежние архивы сохраняются. Перед откатом к 0.7.0 или 0.7.1 переведите копии с точным временем на интервалы в часах или удалите эти задания. У более ранних версий нет настройки прокси, и они могут подключаться напрямую.

[Folder settings](README.md#file-versions-and-full-backups) · [Proxy demo](README.md#connect-through-a-proxy) · [Live Telegram test](docs/status.md#live-telegram-test) · [Инструкция для Windows](docs/desktop.md)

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
