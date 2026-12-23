![NoTFS](brand/github-banner.png)

**English** · [Русский](README.ru.md) · [فارسی](README.fa.md) · [简体中文](README.zh-CN.md)

# Sync Windows folders and back them up to Telegram

NoTFS connects a folder on your PC to **Saved Messages**, a group you administer or a private channel you manage. Sync changes on weekdays, make an encrypted backup every evening or open files on demand in File Explorer.

NoTFS uses **ServerLess Telegram**. Sync and backups use the Telegram API without a separate NoTFS server.

[Send feedback on Telegram — @ReplyForMe_app](https://t.me/ReplyForMe_app)

**Windows 11 x64 and ARM64 · NoTFS 0.7.5 · Apache-2.0**

[Download MSI or ZIP](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/latest) · [Get started](#get-started) · [Schedule](#schedule-sync-and-backups) · [Proxy](#connect-through-a-proxy) · [Restore a backup](#restore-a-backup) · [Test results](docs/status.md) · [Roadmap](ROADMAP.md)

**[What’s new in 0.7.5](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.5)** · Restore selected folders to a drive you choose. Temporary downloads use the same location. NoTFS can also find a working Telegram connection automatically.

[MSI x64](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/download/v0.7.5/NoTFS-0.7.5-win-x64.msi) · [MSI ARM64](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/download/v0.7.5/NoTFS-0.7.5-win-arm64.msi) · [ZIP x64](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/download/v0.7.5/NoTFS-0.7.5-win-x64.zip) · [ZIP ARM64](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/download/v0.7.5/NoTFS-0.7.5-win-arm64.zip) · [SHA-256](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/download/v0.7.5/SHA256SUMS.txt)

> Start with copies of a few files. Keep an independent backup. NoTFS is an unofficial client that uses the Telegram API. Signing in grants it access to your account. **Only the Backups feature encrypts files before upload.** Chat members can read ordinary uploads, synced files and their relative paths.

![Restore Photos to a selected folder. The space estimate includes temporary data.](brand/restore-folders.png)

## Get started

1. **Install.** Choose x64 for Intel or AMD, ARM64 for Windows on Arm. The builds are unsigned. Compare the downloaded file’s SHA-256 with `SHA256SUMS.txt` from the same release. Run the MSI or extract the entire portable ZIP and open `TfsDesktop.exe`. No compiler is needed.
2. **Connect your account.** Get your [Telegram API ID and API hash](https://core.telegram.org/api/obtaining_api_id). Select **Log in to Telegram**, enter both values and choose **Continue login**. If you need a [proxy](#connect-through-a-proxy), set it up first. On your phone, open Telegram → **Settings → Devices**, scan the QR code and enter your two-step verification password if prompted. Keep these details private.
3. **Try one file.** Select **Saved Messages → Upload** and send a copy of a text file. Search by name and press Enter. Choose **Download**, save to a different directory and compare the contents.
4. **Try a folder.** Choose **Connect folder**, select a small test folder and confirm the chat. **Compare with PC** shows differences without uploading. For a separate destination, use **+ → Create private chat**. Check the recipient before confirming any transfer.

**Missing a destination?** You must be a non-anonymous owner or administrator and send as yourself. A private channel also needs posting rights, message signatures and author profiles enabled. Chats with auto-delete or protected content are unavailable. [Details in Russian](docs/desktop.md#выбор-и-создание-чата)

Closing the window keeps the Telegram session. Choose **Log out** to end it and **Forget saved settings** to remove saved API parameters. You can also revoke the session in the official Telegram app under **Settings → Devices**. [Data and privacy](PRIVACY.md)

## Schedule sync and backups

Open **Settings → Schedule**. To use the same folder for both jobs, add it twice.

| Job | Example for Documents | Result |
| --- | --- | --- |
| **Add folder sync** | **Selected weekdays** · Mon–Fri at 09:30 | Upload new and changed files. |
| **Add backup** | **Every day** at 21:00 | Create a full encrypted snapshot with its own recovery key. |

Choose the folder and destination, check the next run in Windows local time and select **Schedule**. To change the time, select the job and choose **Edit → Apply**. Running a manual sync leaves the next scheduled time unchanged.

Keep NoTFS open and signed in. After sleep or a restart, each overdue job runs once when you return to the same account. Jobs run one at a time. If both are due together, the backup goes first. Removing a sync job disconnects its folder and leaves the files in place.

![Set Documents to sync Monday through Friday at 09:30 and keep its encrypted daily backup at 21:00.](brand/folder-schedule.gif)

Open **Settings → Schedule → Job history** to see why a run stopped, which files were skipped and when the next attempt is due. Select **Retry** to check an interrupted sync or recurring folder backup. [How retries work](CHANGELOG.md#074--job-history-and-retries)

After a minute without progress, NoTFS stops the transfer attempt. Temporary connection failures can trigger three retries with delays of 1, 5 and 15 minutes. Keep NoTFS open. If you quit during a transfer, sign in again and select **Retry**.

![After a network failure, open Job history, check the retry time and retry the backup. NoTFS verifies the completed archive.](brand/job-history.gif)

## Connect through a proxy

Open **Settings → Proxy → Automatic** before signing in or during a session. Choose **Test** to see a suggested connection, then **Apply**. New profiles use Automatic. Upgrading keeps your previous choice.

NoTFS checks `telegram.org` directly. If needed, it tries the enabled manual Windows proxy and a running [TG WS Proxy by Flowseal](https://github.com/Flowseal/tg-ws-proxy) in parallel. Telegram must respond through the selected connection at sign-in. NoTFS checks again on scheduled retries.

![Automatic connection test with a sample TG WS Proxy response.](brand/auto-proxy.png)

**Need a fixed route?** Select **TG WS Proxy** to use its local profile without copying a secret. You can also choose **No proxy**, **Windows proxy**, SOCKS5, HTTP CONNECT or MTProto. A fixed proxy will never fall back to direct access. Keep local proxies running.

**Manual setup**

1. Enter the server and port or use **Paste link** for a Telegram SOCKS5 or MTProto link. Treat the link as a secret.
2. Select **Test** to check for a response from Telegram without signing in. Once active transfers finish, choose **Apply**.

![Open Proxy before sign-in, paste an example MTProto link, test the connection and apply it.](brand/telegram-proxy.gif)

Windows protects the saved settings for your user account. NoTFS leaves Telegram Desktop and Windows network settings unchanged. [How connection data is stored](PRIVACY.md#telegram-connection-settings)

## Choose how to use a folder

| Goal | Command | What happens |
| --- | --- | --- |
| Keep originals | **Connect folder** | New and changed files go to Telegram while the app runs. Deletions do not propagate. |
| Free space on NTFS | **Save disk space → Choose folder… → Upload and free space** | Verified files stay visible in the same folder. Windows downloads the whole file on first read. |
| Undo a saved change | Right-click the document in NoTFS → **Version history** | **Download a copy** keeps your current file. **Restore** publishes the old contents as a new version. |
| Keep an encrypted snapshot | **Backups → Back up** | Select a local folder, review exclusions and create a one-time or scheduled backup. Originals stay on disk. |

![Choose Save disk space, select a folder, check the chat and confirm. Opening a file in Explorer downloads it.](brand/files-on-demand.gif)

*NoTFS downloads each uploaded file again and compares it with the original before freeing space. Keep the app running for on-demand downloads. A preview or a search indexer can trigger a full download.*

**Does Connect folder download the whole chat?** No. The default is **Upload only**. NoTFS can display a list of documents from the whole chat. To receive files, select **Download this folder’s files from Saved Messages** when connecting or under **Settings → File settings → Folder sync**. This can fetch older and new documents from your own NoTFS folder of the same name. Ordinary chat attachments are skipped. Existing local files are preserved. NoTFS checks free space before downloading a batch. If a send confirmation is missing, it may temporarily fetch the matching file to verify delivery.

**Sync limits.** One active folder per chat. Groups, channels and schedules from older builds start in upload-only mode. Only Saved Messages supports downloads through folder sync. Folders without a schedule use the shared timer, set to one minute by default, and need reconnecting after you close the app. Scheduled folders and space-saving folders reconnect when you sign back in to the same account. Changes from another PC do not automatically appear in space-saving folders.

**Free up space or disconnect.** To reclaim space again, choose **Cloud connected → Keep files online only… → Free up space**. Delete can lose unsent edits. To stop using on-demand files, choose **Cloud connected → Disconnect folder → Download and disconnect**. Wait for completion and open the local copies before uninstalling. Verification and rehydration use network traffic.

**Large files.** Direct uploads are limited to 1.99 GB, or 3.99 GB with Premium. Folder sync automatically splits larger files. Keep every `.tfschunk` and the `.tfsjoin` catalog in the original chat. NoTFS checks the parts and the reconstructed file.

## Download an earlier version

Right-click a versioned file in NoTFS and choose **Version history**. In the example, version 3 stays current while you save version 2 separately with **Download a copy**. Choose **Restore** only if you want to send the older contents to the chat as a new version.

![Open Version history for Itinerary.pdf, select version 2 and choose Download a copy.](brand/version-history.gif)

## Restore folders on a new PC

Sign in, choose **Restore folders** and select the chat and author. Recovery needs the original messages with their recorded paths. Empty directories are omitted. Edits to the restored copy stay local.

Select the folders you want and click **Choose folder…**. For example, restoring Photos to `D:\Transfer` creates `D:\Transfer\Photos`. **Download to this PC** saves regular files. Temporary files and the Telegram download cache use the selected folder too. If interrupted, repeat the selection to skip verified copies and keep local edits. For on-demand downloads, choose **Open on demand** on NTFS.

Folders already connected in 0.7.4 stay in their original locations.

Optional **Settings → Add to File Explorer** adds a sidebar entry and a **Sync with NoTFS** context menu command. Edits made in the sidebar’s document browser stay on your PC. Use the connected folder to send changes.

To browse Saved Messages in Explorer, separately enable **Show Saved Messages documents in File Explorer** under Folder sync. It is off by default. Icons show logical file sizes. Any app that reads a file can trigger a full download. Turning the option off keeps local copies.

## Restore a backup

1. **Before backing up**, choose **Settings → Backup keys**. Each run creates a new key. Keep local `.tfskey` files separately. If you store a protected key in Telegram, keep the `.tfswrapped` message and save the backup password elsewhere.
2. Use **Backups → Back up** on a local folder without cloud placeholders. Review the destination, file count and skipped files. Select **Back up and send**. Keep the `.tfsbackup` catalog and every `.tfspart` in the original chat. Scheduled jobs require NoTFS to be open and signed in.
3. In the same account and chat, open **Backups**, select the snapshot and choose **Restore…**. Provide the key or backup password and select a parent directory. Verify the restored files in the newly created folder.

A missing part, key or chat can prevent recovery. The maintainer [restored backups from Telegram](docs/recovery-test.md#results) on a clean Windows profile with all three key locations. Test the entire process on disposable data first.

Select **Verify recovery after upload** to download and check the archive again. For a full recovery test, restore it into a new folder and compare the files. [Live Windows x64 test](docs/status.md#live-telegram-test)

Recurring backups save a checkpoint before writing a local key. A retry reuses the key and checks previously sent parts. Large backups now use smaller receipts. After an interrupted restore, NoTFS checks temporary files at the next sign-in and leaves anything it cannot identify in place.

![Select a snapshot in Backups, choose Restore, enter the backup password and select a parent folder.](brand/restore-backup.gif)

*This example uses a protected key in Saved Messages. For a local key, select the matching .tfskey file instead. NoTFS restores into a new folder.*

## Updates and development

**Updating to 0.7.5.** Choose **Settings → Check for updates** in 0.7.4, including the preview. GitHub checks and installer downloads use their own HTTP client with the system defaults. Selecting TG WS Proxy changes Telegram traffic only.

**Upgrading from 0.7.0?** Look for NoTFS in the Start menu. This is the new name for NotTelegram File Sync. Your existing profile, earlier backups and interval-based jobs carry over. Before going back to 0.7.0 or 0.7.1, switch calendar backups to hourly intervals or remove those jobs in 0.7.3. Those older versions cannot read a backup schedule containing fixed times and may connect directly.

At startup NoTFS checks GitHub Releases. You choose whether to install an update. **Settings → Check for updates** also shows skipped releases. To stay portable, download a fresh ZIP. The built-in installer uses MSI.

The desktop app uses WinUI 3, Rust and TDLib. It is independent of Telegram. [Build from source](CONTRIBUTING.md#build-on-windows) · [Documentation](docs/README.md) · [Report a bug](https://github.com/AkumaHacai/NoTelegram-file-sync/issues/new/choose) · [Security](SECURITY.md) · [Apache-2.0](LICENSE) · [Third-party components](THIRD_PARTY_NOTICES.md)
