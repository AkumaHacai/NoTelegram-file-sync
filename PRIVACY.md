# What NoTFS can access

NoTFS is an unofficial desktop client. It uses TDLib to connect to Telegram as the signed-in user. The session can act on your account. Choosing a folder in the app does not restrict the underlying session to that folder or to one chat.

## What leaves the PC

| Action | Destination and data |
| --- | --- |
| Sign in | TDLib uses the supplied application credentials and the Telegram sign-in flow. The session appears under **Devices** in Telegram. |
| Test or use a Telegram proxy (0.7.3 development build) | A [proxy operator](https://core.telegram.org/proxy) can observe your network address, connection times and traffic volume. SOCKS5 and HTTP proxies may receive credentials you entered for them. **Test** uses a separate TDLib client to contact a Telegram data center without opening your account. |
| Upload, sync or use files on demand | Telegram receives documents in the selected chat. Recipients with message access can read their contents and names. Sync includes relative paths and version or part information. Earlier versions can remain in the chat. |
| Create a backup | NoTFS encrypts the archive and catalog locally. The chat still shows message times, sizes and the number of parts. Storing a password-protected key in Telegram adds a separate `.tfswrapped` document at the selected destination. |
| Check for updates | NoTFS queries the public GitHub Releases API at startup and on manual checks. GitHub receives the network request, including the IP address and a user agent with the app version. The updater does not send Telegram credentials, folder paths or files. Installing downloads an MSI from GitHub after approval. |

The desktop client does not require an account with the project maintainers. Telegram and GitHub operate their own services under their respective [Telegram](https://telegram.org/privacy) and [GitHub](https://docs.github.com/en/site-policy/privacy-policies/github-general-privacy-statement) privacy policies.

## What stays on the PC

NoTFS retains existing directory names to keep earlier installations working. A portable ZIP still uses the Windows user profile.

| Location | Contents |
| --- | --- |
| `%LOCALAPPDATA%\TFS-Desktop` | Settings, bookmarks, folder indexes, transfer state, scheduled jobs and recent sync errors. Some indexes are plain JSON and may include paths. The error journal can include a chat, a file name and the reason for a failure. |
| `%LOCALAPPDATA%\TFS-Desktop\api.dpapi` | API ID and hash only when you choose to remember them. Windows protects the file for your current user account. |
| `%LOCALAPPDATA%\TFS-Telegram` and `TFS-Telegram-Test` | Separate TDLib session and cache directories for production and test networks. |
| `%USERPROFILE%\Telegram File Sync` | The Explorer browser and separate recovery folders. Connected folders can also be elsewhere on NTFS. |
| Separate paths you choose | Local backup keys, restored data and exported documents. The CLI has its own local journal in `%LOCALAPPDATA%\TFS-agent` by default. |

Windows user protection is available to other programs running as that user. It protects saved API parameters and job journals, including any backup password you agreed to save for scheduled runs or retries. It does not encrypt your entire profile. Temporary files, cached downloads, database exports and files opened for preview can contain unencrypted data. An interruption may leave local copies behind.

In the 0.7.2 development build, **Settings → Schedule** lists scheduled sync and backup jobs. Each sync schedule stores the folder path and identity, destination chat, file selection, local time, weekdays and next run in a Windows-protected journal scoped to the Telegram account and network. Choosing a calendar schedule authorizes automatic reconnection after sign-in. An overdue job runs once when NoTFS is open and signed in again. Removing a sync schedule disconnects that folder and keeps the files.

### Telegram proxy settings in 0.7.3

The desktop app starts in direct mode. **Paste link** reads clipboard text only when pressed and fills the form locally. It never follows the link. Treat proxy links as passwords. They can contain credentials and may remain in clipboard history.

**Apply** saves one connection choice per Windows user and Telegram network in `connection-production.dpapi` or `connection-test.dpapi` under `%LOCALAPPDATA%\TFS-Desktop`. The choice applies to any Telegram account signed in on that network under this Windows user. Manual settings include the endpoint and any proxy credentials. Windows mode stores the choice and reads the enabled manual proxy again at sign-in. NoTFS leaves Windows and Telegram Desktop settings alone. The GitHub updater and command-line client have separate connection behavior.

TDLib also manages an entry in its local profile while the proxy is active. NoTFS removes its own entry on normal close and checks for entries left by an interrupted session at the next desktop sign-in. Logging out or forgetting API credentials keeps the proxy preference. To clear it, open **Settings → Proxy**, select **No proxy** and press **Apply** for each network you used. This switches an active session to direct access.

## Stop using NoTFS

1. Stop scheduled jobs and let pending uploads finish. Keep an independent copy of anything important. Save backup keys and passwords outside the app profile.
2. For each on-demand folder, use **Cloud connected → Disconnect folder → Download and disconnect**. Check the files offline before removing the client or its data. Disable Explorer integration in Settings.
3. Choose **Log out** and **Forget saved settings**. Check **Settings → Devices** in Telegram to revoke any remaining session. If account access is compromised, revoke the session immediately.
4. Review the saved messages and channels separately. Uninstalling the client does not delete messages in Telegram. Removing parts, catalogs or keys can make restoration impossible.

## Check the implementation

[Sign-in](crates/tfs-telegram/src/windows/auth.rs) · [API settings](desktop/SettingsStore.cs) · [Job and error journals](desktop/Cloud/WorkJournal.cs) · [Cloud index](desktop/Cloud/CloudFolder.cs) · [Backup](crates/tfs/src/drive/backup.rs) · [Updates](desktop/Updates.cs) · [Report a problem privately](SECURITY.md)
