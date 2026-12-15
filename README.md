![NotTelegram File Sync — unofficial file manager for Telegram](brand/github-banner.png)

[English](README.md) · [Русский](README.ru.md) · [فارسی](README.fa.md) · [简体中文](README.zh-CN.md)

# Telegram file sync and encrypted backups for Windows

**NotTelegram File Sync (NoTFS)** connects a Windows folder to Telegram Saved Messages, a group you administer or a private channel you own or administer with posting rights. Browse documents, keep local copies, or let File Explorer fetch a file when you open it. NoTFS is an independent desktop client built with Rust, TDLib and WinUI 3.

**Windows 11 x64 and ARM64 · Alpha · Apache-2.0**

[Download the installer or portable ZIP](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/latest). Choose x64 for Intel or AMD and ARM64 for Windows on Arm. The builds are unsigned. Compare the SHA-256 hash with `SHA256SUMS.txt` before running the MSI or extracting the entire ZIP. Launch **NotTelegram File Sync** from Start or run `TfsDesktop.exe` from the extracted folder.

Starting with 0.3.0, NoTFS checks public GitHub releases at startup. Choose **Install**, **Open on GitHub**, **Skip this version** or **Later**. **Settings → Check for updates** also shows skipped releases. To stay portable, download the ZIP manually. The Install button uses the MSI.

[Get started](#get-started) · [Restore a backup](#restore-a-backup) · [Test results](docs/status.md) · [Russian user guide](docs/desktop.md)

> Start with copies of a few files. Keep an independent backup. Ordinary uploads, sync and files on demand expose contents and relative paths to the destination chat. Only **Backups** encrypts the snapshot before upload.

## Which mode do I need?

| What you want | Choose | What happens on your PC |
|---|---|---|
| Send or retrieve a document | **Upload** or **Download** | You choose the files. **Open** gives you a temporary copy. |
| Keep a folder on disk and send changes | **Connect folder** | Originals stay put. New or edited files go to Telegram while the app runs. |
| Recover an earlier file version | Right-click → **Version history** | Shadow Backup lets you download a copy or restore it as the latest version. Earlier versions stay in the chat. |
| Reclaim space on an NTFS drive | **Save disk space** | Verified files become placeholders in the same folder. Windows downloads each whole file on first read. |
| Recover a folder as it was today | **Backups → Back up** | NoTFS creates a compressed, encrypted snapshot on request. Originals stay put. |

![Files on demand workflow. Upload Notes.txt, read it back for verification, open it in Explorer, then save an edit as a new version.](brand/files-on-demand.gif)

*Illustrated workflow with sample data. Opening a file can also mean a preview or an indexer reading it.*

## Build from source

Install the .NET 10 SDK, Rust with the MSVC toolchain and Visual Studio C++ Build Tools with the Windows SDK. Close any running copy before rebuilding. The first build downloads dependencies and verifies the pinned TDLib package.

```powershell
git clone https://github.com/AkumaHacai/NoTelegram-file-sync.git
cd NoTelegram-file-sync
.\desktop\build.ps1
.\desktop\out\TfsDesktop.exe
```

Keep the entire `desktop/out` folder together. The interface supports English, Russian, Persian and Simplified Chinese.

1. Get your own [Telegram API ID and API hash](https://core.telegram.org/api/obtaining_api_id). Enter them in the app. Sign in by scanning the QR code in Telegram on your phone. Enter your Telegram two-step verification password if prompted. This creates a session with access to your account.
2. Start in **Saved Messages** or use **+** to choose a chat. **Create private chat** makes a private group or channel for the folder with no invitations or auto-delete. NoTFS sends files through your account after confirmation.
3. Try **Upload** with a text file. Search by name and press **Enter** to search the chat. Download a copy and compare it with the original. The list shows documents, including files sent as documents.
4. Select **Connect folder**, choose a folder on your PC, then pick Saved Messages, an eligible chat or a new private chat. Confirm the path and destination. **Compare with PC** next to the chat title shows differences without sending files. Optional Explorer integration is under **Settings → Add to File Explorer**. Right-click a folder and select **Show more options → Sync with NoTFS**.

### Keep local copies or free up space

**Sync** checks the folder every minute while active. Groups and channels receive uploads only. Saved Messages can also restore missing files from your own matching NoTFS folder. Existing files are not overwritten. Deletions do not propagate. Restart ordinary sync after closing the app.

Connect one active folder per chat. For a second folder, select **Connect folder** again and choose another chat. Telegram shows a single feed per chat. When reconnecting on another PC, only continue a matching folder’s history if it belongs to the same project.

**Save disk space → Choose folder… → Upload and free space** takes over the selected folder and its subfolders. The app reads back uploads before releasing local contents. New files follow the same process. Saving an edit creates a new Telegram version. Use **Cloud connected → Free up space** to release verified copies again. **Delete** can lose unsent changes.

Keep NoTFS running for downloads and uploads. The selected folder reconnects when you reopen the app with the same account. This is not a two-way mirror across PCs. A separate TFS Cloud folder is also available for browsing uploads.

### What happens to a large file?

A single direct upload is limited to 1.99 GB, or 3.99 GB with Premium. Folder sync splits larger files automatically. Keep every part and the `.tfsjoin` catalog in Telegram. NoTFS shows one file and verifies it on reassembly. Sync sends the original bytes. Backup uses Zstandard compression when it helps, so the two sizes can differ substantially.

## Restore folders on a new PC

With Explorer integration enabled, open **NotTelegram File Sync → chat name**. Double-click your documents to download and open them in their default apps while NoTFS is running. Edits here stay local. Use a connected cloud folder to upload edits.

Sign in, open **Restore folders**, choose the current chat or **Choose another chat…**, select the author and click **Restore**. Files download when opened while NoTFS is running. Select **Download everything to this PC** for offline access.

Group members can recover a separate copy from messages they can access. Local edits stay private. Restore again for newer versions. The tree comes from sync message paths, so empty directories and uploads without paths cannot be inferred.

## Restore a backup

1. Before your first backup, choose **Settings → Backup keys**. Save the default `.tfskey` separately from the source folder. If you choose Saved Messages or the backup chat, keep both the `.tfswrapped` message and the separate backup password.
2. Choose **Backups → Back up**. Check the destination, file count, size and skipped items. Select **Back up and send**. Keep the `.tfsbackup` catalog and **all** `.tfspart` messages in the original chat.
3. In the same Telegram account and chat, open **Backups**, select the snapshot and click **Restore…**. Provide your key or backup password and select a parent folder. Check the files in the newly created folder before relying on the backup.

A lost key or missing part can prevent recovery. Backups accept local folders only. NoTFS rejects cloud roots, their subfolders and folders containing cloud files before packing. You can connect one folder per chat. When disconnecting, choose whether to download online-only files. Without a download, reconnect to open those files.

## Development

[Validation log (RU)](docs/sync-validation.md) · [Architecture (RU)](docs/drive.md) · [Local archive CLI (RU)](docs/archive-cli.md) · [License](LICENSE)

```powershell
cargo fmt --all -- --check
cargo clippy --locked --workspace --all-targets -- -D warnings
cargo test --locked --workspace --release
dotnet run --project desktop/tests/AdapterSmoke.csproj -c Release
```

The [status report](docs/status.md) separates local tests from Telegram trials, including the large-file and NTFS checks. Third-party dependencies retain their own licenses. NoTFS is unaffiliated with Telegram.
