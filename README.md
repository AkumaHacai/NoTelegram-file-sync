![NoTFS](brand/github-banner.png)

**English** · [Русский](README.ru.md) · [فارسی](README.fa.md) · [简体中文](README.zh-CN.md)

# Open Telegram files in Windows File Explorer

NoTFS connects a folder on your PC to **Saved Messages**, a group you administer or a private channel you manage. Keep the originals on disk or let Windows fetch files when you open them. Before freeing space, NoTFS downloads each uploaded file again and compares it with the original.

**Windows 11 x64 and ARM64 · Alpha · Apache-2.0**

[Download MSI or ZIP](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/latest) · [Get started](#get-started) · [File versions](#download-an-earlier-version) · [Restore a backup](#restore-a-backup) · [What we tested](docs/status.md) · [Roadmap](ROADMAP.md)

> Start with copies of a few files. Keep an independent backup. NoTFS is an unofficial client that uses the Telegram API. Signing in grants it access to your account. **Only the Backups feature encrypts files before upload.** Chat members can read ordinary uploads, synced files and their relative paths.

![Choose Save disk space, select a folder, check the chat and confirm. Opening a file in Explorer downloads it.](brand/files-on-demand.gif)

*These demos use sample data in NoTFS 0.7.1. The 0.7.0 release still uses the name NotTelegram File Sync. Keep NoTFS running for downloads. Even a preview or a search indexer can trigger a full download.*

## Get started

1. **Install.** Choose x64 for Intel or AMD, ARM64 for Windows on Arm. The builds are unsigned. Compare the downloaded file’s SHA-256 with `SHA256SUMS.txt` from the same release. Run the MSI or extract the entire portable ZIP and open `TfsDesktop.exe`. No compiler is needed.
2. **Connect your account.** Get your [Telegram API ID and API hash](https://core.telegram.org/api/obtaining_api_id). Enter them in NoTFS, select **Log in to Telegram** and scan the QR code from Telegram on your phone under **Settings → Devices**. If prompted, enter your two-step verification password. Keep these details private.
3. **Try one file.** Select **Saved Messages → Upload** and send a copy of a text file. Search by name and press Enter. Choose **Download**, save to a different directory and compare the contents.
4. **Try a folder.** Choose **Connect folder**, select a small test folder and confirm the chat. **Compare with PC** shows differences without uploading. For a separate destination, use **+ → Create private chat**. Check the recipient before confirming any transfer.

**Need a proxy?** In the 0.7.3 development build, open **Settings → Proxy** before signing in or during a session. Choose the manual Windows proxy, SOCKS5, HTTP CONNECT or MTProto. **Paste link** fills in a Telegram proxy link. **Test** checks the route without signing in. Select **Apply** to save it.

**Missing a destination?** You must be a non-anonymous owner or administrator and send as yourself. A private channel also needs posting rights, message signatures and author profiles enabled. Chats with auto-delete or protected content are unavailable. [Details in Russian](docs/desktop.md#выбор-и-создание-чата)

Closing the window keeps the Telegram session. Choose **Log out** to end it and **Forget saved settings** to remove saved API parameters. You can also revoke the session in the official Telegram app under **Settings → Devices**. [Data and privacy](PRIVACY.md)

## Choose how to use a folder

| Goal | Command | What happens |
| --- | --- | --- |
| Keep originals | **Connect folder** | New and changed files go to Telegram while the app runs. Deletions do not propagate. |
| Free space on NTFS | **Save disk space → Choose folder… → Upload and free space** | Verified files stay visible in the same folder. Windows downloads the whole file on first read. |
| Undo a saved change | Right-click the document in NoTFS → **Version history** | **Download a copy** keeps your current file. **Restore** publishes the old contents as a new version. |
| Keep an encrypted snapshot | **Backups → Back up** | Select a local folder, review exclusions and create a one-time or scheduled backup. Originals stay on disk. |

**Scheduling in the 0.7.2 development build.** Open **Settings → Schedule** to set a local time for each folder. For example, sync documents at 09:30 on weekdays and create an encrypted backup every day at 21:00. Keep NoTFS open and signed in. If you miss several runs, each overdue job runs once when you return.

**Sync limits.** One active folder per chat. Groups and channels receive uploads only. Saved Messages can also fetch missing files from your own matching NoTFS folder. Existing local files are preserved. Folders without a schedule use the shared timer, set to one minute by default, and need reconnecting after you close the app. Scheduled folders and space-saving folders reconnect when you sign back in to the same account. Changes from another PC do not automatically appear in space-saving folders.

**Moving back to local storage.** To reclaim space again, choose **Cloud connected → Keep files online only… → Free up space**. Delete can lose unsent edits. To stop using on-demand files, choose **Cloud connected → Disconnect folder → Download and disconnect**. Wait for completion and open the local copies before uninstalling. Verification and rehydration use network traffic.

**Large files.** Direct uploads are limited to 1.99 GB, or 3.99 GB with Premium. Folder sync automatically splits larger files. Keep every `.tfschunk` and the `.tfsjoin` catalog in the original chat. NoTFS checks the parts and the reconstructed file.

## Download an earlier version

Right-click a versioned file in NoTFS and choose **Version history**. In the example, version 3 stays current while you save version 2 separately with **Download a copy**. Choose **Restore** only if you want to send the older contents to the chat as a new version.

![Open Version history for Itinerary.pdf, select version 2 and choose Download a copy.](brand/version-history.gif)

## Restore folders on a new PC

Sign in, choose **Restore folders** and select the chat, author and folders. Enable **Download everything to this PC** for offline access. Otherwise NoTFS downloads files as you open them. The restored folder is a separate copy. Edits there stay local. Recovery needs the original messages with their recorded paths. Empty directories are omitted.

Optional **Settings → Add to File Explorer** adds a sidebar entry and a **Sync with NoTFS** context menu command. Edits made in the sidebar’s document browser stay on your PC. Use the connected folder to send changes.

## Restore a backup

1. **Before backing up**, choose **Settings → Backup keys**. Each run creates a new key. Keep local `.tfskey` files separately. If you store a protected key in Telegram, keep the `.tfswrapped` message and save the backup password elsewhere.
2. Use **Backups → Back up** on a local folder without cloud placeholders. Review the destination, file count and skipped files. Select **Back up and send**. Keep the `.tfsbackup` catalog and every `.tfspart` in the original chat. Scheduled jobs require NoTFS to be open and signed in.
3. In the same account and chat, open **Backups**, select the snapshot and choose **Restore…**. Provide the key or backup password and select a parent directory. Verify the restored files in the newly created folder.

A missing part, key or chat can prevent recovery. The maintainer [restored backups from Telegram](docs/recovery-test.md#results) on a clean Windows profile with all three key locations. Test the entire process on disposable data first.

![Select a snapshot in Backups, choose Restore, enter the backup password and select a parent folder.](brand/restore-backup.gif)

*This example uses a protected key in Saved Messages. For a local key, select the matching .tfskey file instead. NoTFS restores into a new folder.*

## Updates and development

At startup NoTFS checks GitHub Releases. You choose whether to install an update. **Settings → Check for updates** also shows skipped releases. To stay portable, download a fresh ZIP. The built-in installer uses MSI.

The desktop app uses WinUI 3, Rust and TDLib. It is independent of Telegram. [Build from source](CONTRIBUTING.md#build-on-windows) · [Documentation](docs/README.md) · [Report a bug](https://github.com/AkumaHacai/NoTelegram-file-sync/issues/new/choose) · [Security](SECURITY.md) · [Apache-2.0](LICENSE) · [Third-party components](THIRD_PARTY_NOTICES.md)
