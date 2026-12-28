![NoTFS](brand/github-banner.png)

**English** / [Русский](README.ru.md) / [فارسی](README.fa.md) / [简体中文](README.zh-CN.md)

# Sync Windows folders and back them up to Telegram

NoTFS connects a folder on your PC to **Saved Messages**, a group you administer or a private channel you manage. It saves versions when your files change, runs scheduled encrypted backups and downloads cloud files when you open them in File Explorer.

[Telegram feedback bot](https://t.me/ReplyForMe_app)

**Windows 11 x64 and ARM64 / NoTFS 0.9.2 / Apache-2.0**

**[What's new in 0.9.2](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.9.2)**

Rename a cloud file locally and keep editing it. If the Windows file identity stays the same, NoTFS adds your edits to the original document in Telegram. Restoring a version now checks for an earlier delivery before offering to send it again.

[Download MSI or ZIP](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/latest) / [Get started](#get-started) / [Schedule](#file-versions-and-full-backups) / [Proxy](#connect-through-a-proxy) / [Restore a backup](#restore-a-backup) / [Test results](docs/status.md) / [Roadmap](ROADMAP.md) / [Sign-in guide for CIS users in Russian](docs/telegram-sign-in.ru.md)

[MSI x64](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/download/v0.9.2/NoTFS-0.9.2-win-x64.msi) / [MSI ARM64](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/download/v0.9.2/NoTFS-0.9.2-win-arm64.msi) / [ZIP x64](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/download/v0.9.2/NoTFS-0.9.2-win-x64.zip) / [ZIP ARM64](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/download/v0.9.2/NoTFS-0.9.2-win-arm64.zip) / [SHA-256](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/download/v0.9.2/SHA256SUMS.txt)

> Start with copies of a few files. Keep an independent backup. NoTFS is an unofficial client that uses the Telegram API. Signing in grants it access to your account. **Only the Backups feature encrypts files before upload.** Chat members can read ordinary uploads, synced files and their relative paths.

![Restore Photos to a selected folder. The space estimate includes temporary data.](brand/restore-folders.png)

## Get started

1. **Install.** Choose x64 for Intel or AMD, ARM64 for Windows on Arm. The builds are unsigned. Compare the downloaded file’s SHA-256 with `SHA256SUMS.txt` from the same release. Run the MSI or extract the entire portable ZIP and open `TfsDesktop.exe`. No compiler is needed.
2. **Connect your account.** Get your [Telegram API ID and API hash](https://core.telegram.org/api/obtaining_api_id). Select **Log in to Telegram**, enter both values and choose **Continue login**. If you need a [proxy](#connect-through-a-proxy), set it up first. On your phone, open Telegram → **Settings → Devices**, scan the QR code and enter your two-step verification password if prompted. Keep these details private.
3. **Try one file.** Select **Saved Messages → Send** and send a copy of a text file. Search by name and press Enter. Choose **Download**, save to a different directory and compare the contents.
4. **Try a folder.** Choose **+ → Add folder** next to Chats, select a small test folder and confirm the destination. **Compare with PC** shows differences without uploading. The search icon lets you find a chat or choose **Create private chat**.

**Missing a destination?** You must be a non-anonymous owner or administrator and send as yourself. A private channel also needs posting rights, message signatures and author profiles enabled. Chats with auto-delete or protected content are unavailable. [Details in Russian](docs/desktop.md#выбор-и-создание-чата)

Closing the window keeps the Telegram session. Choose **Log out** to end it and **Forget saved settings** to remove saved API parameters. You can also revoke the session in the official Telegram app under **Settings → Devices**. [Data and privacy](PRIVACY.md)

Under **Settings → General**, turn on **Start when I sign in to Windows** or **Keep running after closing the window**. Both are off by default. From the tray you can reopen NoTFS, pause jobs or quit. Our ARM64 test desktop rejected even the standard Windows icon. If the tray is unavailable, NoTFS keeps the window accessible.

**Groups with topics.** Create the topic in Telegram. Select **Topics** in NoTFS and choose a destination explicitly, including General. Search by name or number. Closed topics remain available for browsing and recovery. [Live forum results](docs/status.md#090-pre2-forum-checks).

**Delete one folder.** Right-click the chat or a synced file, choose **Delete folder from chat** and review the folder and versions. After confirmation your messages for that folder disappear for everyone in the chat. Local files and encrypted backups stay in place.

## File versions and full backups

NoTFS uploads the folder once, then watches for saves. A change to the contents creates a new version. Several rapid writes from an editor can produce one version. Right-click a file and open **Version history** to see earlier versions.

For a full encrypted backup, open **Sync → Folder settings → Set up full backup**. The folder, chat and topic are already selected. Choose the time, for example 21:00 every day, choose where to keep the key and select **Schedule**. Turning off that schedule keeps file sync and existing backups.

Keep NoTFS running and signed in. Select **Reconnect when I sign in to NoTFS** to resume watching at sign-in. Missed backups run once when you return. Older timed sync jobs keep their schedule until you enable **Save versions when files change** in the folder settings.

Open **Settings → My folders → Job history** to see why a run stopped, which files were skipped and when the next attempt is due. Select **Retry** to check an interrupted sync or recurring folder backup. [How retries work](CHANGELOG.md#074--job-history-and-retries)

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

NoTFS uses **ServerLess Telegram**. Sync and backups use the Telegram API without a separate NoTFS server.

| Goal | Command | What happens |
| --- | --- | --- |
| Keep originals | **+ → Add folder** | New and changed files go to Telegram while the app runs. Deletions do not propagate. |
| Free space on NTFS | **Cloud mode → Choose folder… → Upload and free space** | Verified files stay visible in the same folder. Windows downloads the whole file on first read. |
| Undo a saved change | Right-click the document in NoTFS → **Version history** | **Download a copy** keeps your current file. **Restore** publishes the old contents as a new version. |
| Keep an encrypted snapshot | **Backups → Back up** | Select a local folder, review exclusions and create a one-time or scheduled backup. Originals stay on disk. |

![Choose Cloud mode, select a folder, check the chat and confirm. Opening a file in Explorer downloads it.](brand/files-on-demand.gif)

*NoTFS downloads each uploaded file again and compares it with the original before freeing space. Keep the app running for on-demand downloads. A preview or a search indexer can trigger a full download.*

**Does Add folder download the whole chat?** No. The default is **Upload only**. NoTFS can display a list of documents from the whole chat. To receive files, select **Download this folder’s files from Saved Messages** when connecting or under **Settings → File settings → Sync**. This can fetch older and new documents from your own NoTFS folder of the same name. Ordinary chat attachments are skipped. Existing local files are preserved. NoTFS checks free space before downloading a batch. If a send confirmation is missing, it may temporarily fetch the matching file to verify delivery.

**Sync limits.** Each regular chat or individual topic supports one active folder. Group and channel sync only uploads files. NoTFS also checks for missed changes every minute by default. Cloud mode does not automatically pull edits made on another PC.

**Free up space or disconnect.** To reclaim space again, choose **Cloud connected → Free up space on this PC… → Free up space**. Delete can lose unsent edits. To stop using on-demand files, choose **Cloud connected → Turn off cloud mode → Download and disconnect**. Wait for completion and open the local copies before uninstalling. Verification and rehydration use network traffic.

**Large files.** Direct uploads are limited to 1.99 GB, or 3.99 GB with Premium. Folder sync automatically splits larger files. Keep every `.tfschunk` and the `.tfsjoin` catalog in the original chat. NoTFS checks the parts and the reconstructed file.

## Download an earlier version

Right-click a versioned file in NoTFS and choose **Version history**. In the example, version 3 stays current while you save version 2 separately with **Download a copy**. Choose **Restore** only if you want to send the older contents to the chat as a new version.

![Open Version history for Itinerary.pdf, select version 2 and choose Download a copy.](brand/version-history.gif)

## Restore folders on a new PC

Sign in, choose **+ → Download folder from Telegram** and select the chat and author. Recovery needs the original messages with their recorded paths. Regular sync records empty files and directories. Update NoTFS on both computers before restoring them. Older versions can show the previous contents of a file that has since been cleared. Edits to the restored copy stay local.

Select the folders you want and click **Choose folder…**. For example, restoring Photos to `D:\Transfer` creates `D:\Transfer\Photos`. **Download to this PC** saves regular files. Temporary files and the Telegram download cache use the selected folder too. If interrupted, repeat the selection to skip verified copies and keep local edits. For on-demand downloads, choose **Open on demand** on NTFS.

Folders already connected in 0.7.4 stay in their original locations.

Connecting a folder adds a shortcut under NoTFS in the File Explorer navigation pane. Editing through a shortcut changes the original files. In **Settings → File Explorer…**, you can hide the sidebar entry, show group and channel documents or enable the context menu. In Windows 11, choose **Show more options → NoTFS** to send a file, sync a folder or create a backup. Edits in the document browser stay on your PC.

To browse Saved Messages in Explorer, separately enable **Show Saved Messages documents in File Explorer** under Folder sync. It is off by default. Icons show logical file sizes. Any app that reads a file can trigger a full download. Turning the option off keeps local copies.

## Restore a backup

1. **Before backing up**, choose **Settings → General → Keys for new backups**. Each run creates a new key. Keep local `.tfskey` files separately. If you store a protected key in Telegram, keep the `.tfswrapped` message and save the backup password elsewhere.
2. Use **Backups → Back up** on a local folder without cloud placeholders. Review the destination, file count and skipped files. Select **Back up and send**. Keep the `.tfsbackup` catalog and every `.tfspart` in the original chat. Scheduled jobs require NoTFS to be running and signed in.
3. In the same chat and topic, open **Backups**, select the snapshot and choose **Restore…**. Pick a destination folder and provide the key or password. Check the download size and space on each drive. Select **Restore** and verify the files in the new folder.

A missing part, key or chat can prevent recovery. The maintainer [restored backups from Telegram](docs/recovery-test.md#results) on a clean Windows profile with all three key locations. Test the entire process on disposable data first.

Select **Verify recovery after upload** to download and check the archive again. For a full recovery test, restore it into a new folder and compare the files. [Live Windows x64 test](docs/status.md#live-telegram-test)

If the connection drops, select the same backup and destination again. NoTFS rechecks the saved parts before offering **Resume**. Open the report from the transfer queue. At startup NoTFS removes temporary encrypted parts unused for seven days. The backup stays in Telegram.

![Select a snapshot in Backups, choose Restore, enter the backup password and select a parent folder.](brand/restore-backup.gif)

*This example uses a protected key in Saved Messages. For a local key, select the matching .tfskey file instead. NoTFS restores into a new folder.*

## Updates and development

**Updating to 0.9.2.** Wait for transfers to finish, then choose **Settings → Check for updates**. Quit NoTFS, including the tray instance, before running an MSI manually. Updates use the system HTTP connection. TG WS Proxy is for Telegram.

Extract the portable ZIP to a new directory. Disable startup in the old copy before moving it. To switch the app used by Explorer commands, open Explorer settings in the desired copy of NoTFS and choose **Apply**.

**Upgrading from 0.7.0?** Look for NoTFS in the Start menu. This is the new name for NotTelegram File Sync. Your existing profile, earlier backups and interval-based jobs carry over. Before going back to 0.7.0 or 0.7.1, switch calendar backups to hourly intervals or remove those jobs in 0.7.3. Those older versions cannot read a backup schedule containing fixed times and may connect directly.

NoTFS checks GitHub Releases the first time its window opens after launch. A hidden start defers this check. You choose whether to install an update. **Settings → Check for updates** also shows skipped releases. To stay portable, download a fresh ZIP. The built-in installer uses MSI.

The desktop app uses WinUI 3, Rust and TDLib. It is independent of Telegram. [Build from source](CONTRIBUTING.md#build-on-windows) / [Documentation](docs/README.md) / [Report a bug](https://github.com/AkumaHacai/NoTelegram-file-sync/issues/new/choose) / [Security](SECURITY.md) / [Apache-2.0](LICENSE) / [Third-party components](THIRD_PARTY_NOTICES.md)
