# What NoTFS can access

NoTFS is an unofficial desktop client. It uses TDLib to connect to Telegram as the signed-in user. The session can act on your account. Choosing a folder in the app does not restrict the underlying session to that folder or to one chat.

## What leaves the PC

| Action | Destination and data |
| --- | --- |
| Sign in | TDLib uses the supplied application credentials and the Telegram sign-in flow. The session appears under **Devices** in Telegram. |
| Test or use a Telegram proxy | A [proxy operator](https://core.telegram.org/proxy) can observe your network address, connection times and traffic volume. SOCKS5 and HTTP proxies may receive credentials you entered for them. **Test** uses a separate TDLib client to contact a Telegram data center without opening your account. |
| Automatic connection selection | A direct HTTPS HEAD request goes to `telegram.org` without cookies, redirects or a proxy. The website can see your network address. If needed, NoTFS tests the configured Windows proxy and the local TG WS Proxy in parallel. Each route tested may observe the connection, even if another route wins. |
| Upload, sync or use files on demand | Telegram receives documents in the selected chat. Recipients with message access can read their contents and names. Sync includes relative paths and version or part information. Earlier versions can remain in the chat. |
| Choose a forum topic | NoTFS requests the topics of the selected group and checks the chosen topic before sending. Telegram receives the group and topic identifiers. |
| Delete a synced folder from a chat | NoTFS reads the available history of the chat and downloads small file catalogs, including catalogs in other topics, to protect shared parts. After confirmation it requests deletion of your selected messages for all participants. |
| Create a backup | NoTFS encrypts the archive and catalog locally. The chat still shows message times, sizes and the number of parts. Storing a password-protected key in Telegram adds a separate `.tfswrapped` document at the selected destination. |
| Open the feedback link | The link opens [@ReplyForMe_app](https://t.me/ReplyForMe_app) in Telegram or a browser. NoTFS attaches no messages, logs, files or account details. The bot receives what you choose to send in Telegram. |
| Check for updates | NoTFS queries the public GitHub Releases API when its window first appears after launch and on manual checks. A hidden start defers the first request. GitHub receives the network request, including the IP address and a user agent with the app version. The updater does not send Telegram credentials, folder paths or files. Installing downloads an MSI from GitHub after approval. |

The desktop client does not require an account with the project maintainers. Telegram and GitHub operate their own services under their respective [Telegram](https://telegram.org/privacy) and [GitHub](https://docs.github.com/en/site-policy/privacy-policies/github-general-privacy-statement) privacy policies.

## What stays on the PC

**File choices in 0.7.6.** NoTFS checks file names locally for possible secrets such as `.env` and private key files. Name matching can miss sensitive contents. Ordinary uploads make the selected files readable by Telegram and chat members. Encrypted backups protect their contents with the recovery key. Granting access to a library under an application directory permits reading only. New secret paths need separate approval.

If you ask NoTFS to remember a choice, `file-choices-<profile>.dpapi` stores the folder path and identity, destination chat, operation, dotfile preference, reviewed relative paths and approved subset. `application-sources-<profile>.dpapi` stores read approvals for application folders. These Windows-protected journals are scoped to one Telegram account and network and hold up to 128 choices each. The choices contain no file contents. The reset option in **Settings → File settings** clears remembered choices for future connections and backups. Edit an existing connection or schedule separately to revoke its file permissions. Previously sent messages remain in Telegram.

Folder sync defaults to upload only. NoTFS still queries Telegram metadata and can re-read a matching document to verify an uncertain delivery. If you enable downloads for a Saved Messages folder, NoTFS can also save older documents from that same NoTFS folder to disk. A separate setting controls whether File Explorer shows Saved Messages documents. The setting uses an account-specific profile identifier. A program reading a placeholder can cause a full download. Turning either setting off leaves existing local files in place.

NoTFS retains existing directory names to keep earlier installations working. A portable ZIP still uses the Windows user profile.

| Location | Contents |
| --- | --- |
| `%LOCALAPPDATA%\TFS-Desktop` | Settings, bookmarks, folder indexes, transfer state, scheduled jobs and recent sync errors. Some indexes are plain JSON and may include paths. The error journal can include a chat, a file name and the reason for a failure. |
| `%LOCALAPPDATA%\TFS-Desktop\api.dpapi` | API ID and hash only when you choose to remember them. Windows protects the file for your current user account. |
| `%LOCALAPPDATA%\TFS-Telegram` and `TFS-Telegram-Test` | Separate TDLib session and cache directories for production and test networks. |
| `%USERPROFILE%\Telegram File Sync` | The Explorer browser, recovery folders and local shortcuts. Shortcuts include the destination folder path. They appear in the navigation pane on first connection unless you previously disabled the pane. |
| `HKCU\Software\NoTFS\Explorer` | Per-user Explorer preferences and the application path. NoTFS registers enabled features in the current user's Classes and Explorer keys. The context menu and group document listing are separate choices. |
| `HKCU\Software\NoTFS` and `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` | The background preference and, only if enabled, a quoted path to NoTFS with the Windows sign-in switch. The desktop profile can also contain a session resume marker without credentials. |
| Separate paths you choose | Local backup keys, restored data and exported documents. The CLI has its own local journal in `%LOCALAPPDATA%\TFS-agent` by default. |

**Interrupted version checks.** A temporary `.review` file next to the sync index stores a hashed path key, message numbers and a fingerprint of the attempted edit or its receipt. It contains no file names or document contents. Version 0.9.2 ignores this file. When you return to 0.9.3 or later and sync the folder, NoTFS uses the record to check for competing edits. It clears completed checks after saving the index.

**Topics and removal in 0.7.6.** The Telegram profile keeps the group and topic ID pairs you used. Desktop schedules can include their display names. An interrupted deletion leaves a journal with the account, destination, selected root name, message IDs and metadata fingerprints. NoTFS reads the journal when you reopen the command and removes it after completion or when you choose to keep the remaining messages. A separate local marker prevents an old sync job from uploading the folder again. This applies to the current profile only.

**Folder recovery in 0.7.5.** The selected destination holds the restored files, the temporary TDLib download cache and the working copies used for assembly. Anyone who can read that folder may be able to read those bytes. Choose a private folder. NoTFS removes temporary copies on normal completion, cancellation or transfer failure. An abrupt shutdown or disconnected disk can leave temporary files there. The Telegram session database stays in its original profile. Windows user protection covers the last successful destination and on-demand folder bindings per account. On-demand indexes in the desktop profile contain names and relative paths in plain JSON.

Windows user protection is available to other programs running as that user. It protects saved API parameters and job journals, including any backup password you agreed to save for scheduled runs or retries. It does not encrypt your entire profile. Temporary files, cached downloads, database exports and files opened for preview can contain unencrypted data. An interruption may leave local copies behind.

In 0.7.3, **Settings → Schedule** lists scheduled sync and backup jobs. Each sync schedule stores the folder path and identity, destination chat, file selection, local time, weekdays and next run in a Windows-protected journal scoped to the Telegram account and network. Choosing a calendar schedule authorizes automatic reconnection after sign-in. An overdue job runs once when NoTFS is open and signed in again. Removing a sync schedule disconnects that folder and keeps the files.

### Job history in 0.7.4

NoTFS 0.7.4 keeps up to 150 runs in `job-history-<profile>.dpapi` under `%LOCALAPPDATA%\TFS-Desktop`. The journal is protected for the current Windows user and scoped to the signed-in Telegram account and network. It records folder or database names, chat titles, a job identifier, timing, outcome, retry count, transfer counts and up to eight examples of skipped relative paths with reasons. The separate sync error log has its own retention.

To keep this journal readable by 0.9.2, newer builds can also write `job-history-detail-<profile>.dpapi` with the same Windows protection. It stores a fingerprint of the main journal, identifiers of rate-limited sync runs and any records beyond the older limit. The file can hold the previous and current states while the main journal is being replaced. NoTFS uses details only when the fingerprint matches. If the file is damaged, the main journal remains available with its original retry times. A rate limit may then appear as a connection failure, and extra records may be unavailable.

An unfinished recurring folder backup may also retain an encrypted receipt. It includes a fingerprint of the job and its file list, message identifiers and checksums. Before a local key is written, the first receipt also binds its planned location to the job using a fingerprint. For a password-protected key, the receipt includes a copy of the wrapped key. Job history stores no plaintext key, password, proxy credentials or file contents. A retry can read messages and download a part from the selected destination to verify it. If you chose Saved Messages for the key, NoTFS checks that location for the wrapped key.

When another program locks an upload file, a marked `backup-stage-…` directory can remain under the local Telegram profile. NoTFS tries to clean it up at the next backup or sign-in.

An interrupted restore can leave verified encrypted volumes named `restore-part-…` in the same profile. NoTFS rechecks them before reuse and removes them after a successful restore. Each verified use renews the seven-day retention period. On the next opening of that profile after expiry, NoTFS removes only matching, inactive files. Locked, linked or unrecognized files may remain. This cleanup leaves the backup in Telegram intact. Continuing later downloads the missing volumes again.

On Windows, a restore uses a private `.tfs-restore-…` folder next to the destination. It may contain unencrypted files. Before writing file contents, NoTFS records the stage in the local profile. The `.tfs-restore-…dpapi` file contains a Windows user-protected header with the stage path, destination name, volume and directory identifiers and verification data, followed by fixed-size fingerprints of the entries. It contains no file contents or backup keys.

If a stage disappears from its original path, NoTFS checks for a completed restore or queries the original volume for the directory ID. It never uses this ID to delete a moved folder. Earlier records without this ID can stay pending if the original path is missing.

If the final rename fails, NoTFS retries cleanup for up to one minute while running. After a crash it checks registered stages when the same profile next opens. It checks paths and Windows file identities, skips links and refuses to delete unrecognized entries. Locked or changed files, a disconnected drive or a damaged record can leave data on disk. Existing folders from older builds without a record are never adopted for cleanup.

**Job history → Clear** removes finished records across all filters and discards obsolete companion data. It preserves pending retries and unanswered pauses. Use **Stop retries** before clearing to discard that run’s recovery data. Neither action removes Telegram messages, local keys or schedules. If the main journal cannot be opened or access to a required file is blocked, scheduled jobs pause. **Reset history** discards the profile's history and unfinished retries, retaining unanswered pauses from the last readable state.

### Telegram connection settings

**Automatic** is the default for a new production profile. Existing profiles keep their previous setting. In Automatic mode, a direct request is possible at sign-in, during a test or a live change, and on a scheduled retry. Choose a specific proxy before signing in if direct access is inappropriate. Fixed proxy choices never fall back to direct access.

**Paste link** reads clipboard text only when pressed and fills the form locally. It never follows the link. Treat proxy links as passwords. They can contain credentials and may remain in clipboard history.

**Apply** saves one connection choice per Windows user and Telegram network in `connection-production.dpapi` or `connection-test.dpapi` under `%LOCALAPPDATA%\TFS-Desktop`. The choice applies to any Telegram account signed in on that network under this Windows user. Manual settings include the endpoint and any proxy credentials. Windows mode stores the choice and reads the enabled manual proxy again at sign-in. NoTFS leaves Windows and Telegram Desktop settings alone. The GitHub updater and command-line client have separate connection behavior.

**TG WS Proxy** and **Automatic** store the mode alone. When needed, NoTFS reads [Flowseal’s local settings](https://github.com/Flowseal/tg-ws-proxy/blob/v1.12.0/utils/tray_common.py) from `%APPDATA%\TgWsProxy\config.json` or `TgWsProxy_data\config.json` beside a running portable copy. The detected MTProto connection is restricted to loopback. NoTFS never starts the proxy or reads Telegram Desktop’s configuration. Its update check and MSI download use the default HTTP settings separately. A Windows proxy can independently affect GitHub access.

TDLib also manages an entry in its local profile while the proxy is active. NoTFS removes its own entry on normal close and checks for entries left by an interrupted session at the next desktop sign-in. Logging out or forgetting API credentials keeps the proxy preference. To remove saved proxy credentials, open **Settings → Proxy**, select **No proxy** and press **Apply** for each network you used. This switches an active session to direct access.

## Stop using NoTFS

1. Stop scheduled jobs and let pending uploads finish. Keep an independent copy of anything important. Save backup keys and passwords outside the app profile.
2. For each on-demand folder, use **Cloud connected → Turn off cloud mode → Download and disconnect**. Check the files offline before removing the client or its data. Turn off the File Explorer navigation pane and context menu in **Settings → File Explorer…**.
3. Choose **Log out** and **Forget saved settings**. Check **Settings → Devices** in Telegram to revoke any remaining session. If account access is compromised, revoke the session immediately.
4. Review the saved messages and channels separately. Uninstalling the client does not delete messages in Telegram. Removing parts, catalogs or keys can make restoration impossible.

## Check the implementation

[Sign-in](crates/tfs-telegram/src/windows/auth.rs) · [API settings](desktop/SettingsStore.cs) · [Job and error journals](desktop/Cloud/WorkJournal.cs) · [Cloud index](desktop/Cloud/CloudFolder.cs) · [Backup](crates/tfs/src/drive/backup.rs) · [Updates](desktop/Updates.cs) · [Report a problem privately](SECURITY.md)
