# NoTFS test results

**30 December 2026 UTC / Windows 11** / [NoTFS 0.9.7](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.9.7) / [Regular channel](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/latest) / [Changes](../CHANGELOG.md). Use disposable files for a first test. Keep an independent backup and recovery keys outside the source folder.

[Getting started](../README.md) / [Руководство для Windows](desktop.md) / [Проверки на русском](#что-проверяли) / [Release checklist](release.md)

## 0.9.7 per-user upgrades

The Windows installer workflow checks direct upgrades from 0.9.4 and the preceding stable release on x64 and ARM64. The [guard log check](../tools/setup-tests/Test-UpgradeGuardLog.ps1) rejects extraction beside the MSI module, even when the runner can write there. The busy-file tests still require a failed upgrade to preserve both the previous installation and the process that owns the file.

## 0.9.6 in-app updates

[Setup tests](../tools/setup/Test-SetupUI.ps1) render the first update screen in four languages and three palettes. [Message tests](../tools/setup-tests/SetupMessages.cs) cover motion preferences, progress, repeated load events and automatic dismissal. The [Windows test](../tools/setup-tests/Test-MsiWindow.ps1) uses the existing updater command with an installed copy, looks for a progress window with no buttons, waits for exit without clicking and checks the result.

## 0.9.5 tray and setup

The [Windows checks after pre.1](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/runs/52738451848) tested repair of a damaged library, screen reader notifications and rollback at three points during file copying. The [passive update checks](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/runs/52742557458) kept the application holding a file open alive, then retried the upgrade after the file was released. The tests included migrating an x64 install to ARM64.

On both architectures the [Explorer checks](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/runs/52743123243) opened the tray menu with a pointer before and after restarting Explorer. These runs used the corrected preview on disposable Windows desktops. See the [stable release](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.9.5) for checks of the exact downloadable packages.

## 0.9.5-pre.1 tray and setup

The [installer checks](../.github/workflows/installer.yml) exercise both architectures on disposable Windows runners. The [full UI test](../tools/setup-tests/Test-MsiWindow.ps1) drives the MSI with Windows UI Automation. It waits for a real file copy during upgrades from 0.9.3 and 0.9.4, cancels and checks that the original client still starts. It also checks a second build with the same MSI version, repair, files in use and downgrade refusal. Canceling at the busy prompt must leave the running application alone. Silent and passive installs are separate cases.

The [tray tests](../desktop/TrayMenuChecks.cs) use the actual WinUI window and the Win32 fallback menu. The [native probe](../tools/tray-probe.cpp) tries a stock Windows icon before installation. If the system rejects both icons, testing the menu alone cannot establish that the notification area works. When Windows registers the icon, the test log distinguishes a right click in Explorer from a simulated callback. See the [preview release](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.9.5-pre.1) for results by architecture.

## 0.9.4 window resizing

On Windows x64 at 100% scaling with animations enabled, we compared two instrumented builds using the same 50 synthetic documents. During 140 width changes within one layout, per-row column setup ran 7,140 times on 0.9.3 and zero times with the fix. With 12 rows visible, the list prepared 18 rows instead of 50. When switching layouts, the file list was offset in 9 of 156 sampled frames before the fix and 0 of 156 after it.

These are local measurements. Very fast dragging can still expose the background briefly. The [automated window checks](../desktop/AdaptiveLayoutChecks.cs) exercise the real WinUI window, including repeated transitions between layouts. See the [release notes](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.9.4) for installer checks on each architecture.

## 0.9.3 Windows checks

Two x64 test processes used the 0.9.3 sync engine and the source of the [0.9.2 tag](https://github.com/AkumaHacai/NoTelegram-file-sync/tree/v0.9.2) with a shared temporary profile and simulated Telegram responses. A second device edited a document before the first upload arrived. The sender lost the reply. In both Saved Messages and a group, 0.9.2 either rewrote the index or completed the sync before 0.9.3 resumed. Each case and both controls without a rollback reported one conflict on return and none on the next pass. Both versions stayed intact. No additional upload or download occurred.

On Windows, holding the sync index or the review file open without delete sharing for 100 ms no longer interrupted a completed upload. See the [release notes](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.9.3) for installer checks and limitations.

## 0.9.3-pre.1 preview

The [reviewed code](https://github.com/AkumaHacai/NoTelegram-file-sync/commit/f8e818fd5b8fc79afb65ab2514bb042fc7d730b5) passed 396 Rust tests on both [x64](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/runs/52529216984) and [ARM64](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/runs/52529216195). Five opt-in tests were skipped. The x64 SQLite writer test passed on a rerun. The hosted ARM64 desktop rejected even a stock Windows tray icon before installation. The app stayed accessible when registration failed.

On x64, separate processes ran the old and new sync code against the same temporary profile and a simulated Telegram chat. After a confirmed upload and an interrupted history check, 0.9.2 rewrote the index. The next sync in the new version reported the concurrent edit once without uploading or downloading the file again. See the [preview release](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.9.3-pre.1) for the final package checks.

## 0.9.2 Windows checks

The x64 suite covered 371 Rust tests, 51 adapter checks and 77 background checks. Disposable NTFS roots covered offline renames, old-name collisions, restart, busy files, version restore and eviction. A batch of 20 edits kept the original lengths and timestamps. NoTFS paused it before the first upload. Windows UI Automation invoked both Cancel and Send again in the offline test window.

A separate test client used TG WS and a private Telegram group with one member. It interrupted one operation before upload and withheld the reply to another after delivery. Cloud and ordinary folder sync both checked the chat before retrying. An outdated confirmation could not send changed bytes. Restoring a version appended one message after approval or recovered the earlier delivery. All nine synthetic documents were downloaded, compared and removed. A new connection confirmed that no documents remained.

The faults were injected in the test client. These checks do not simulate a physical power cut or guarantee that Telegram will never deliver a message after a retry.

## 0.9.1 Windows checks

The x64 release suite passed 369 Rust tests. Fake Telegram histories cover a delivered upload with a lost response, an interrupted local checkpoint, a later edit, missing or conflicting receipts and explicit consent for one retry. These tests use no private chats.

Windows 11 x64 tests used disposable Cloud Files roots on NTFS. They covered reading an online-only file while the provider reports an outage, reading again after reconnect, renaming a file and editing it in place, a locked import and an explicit retry. The Shell tests covered slow shortcut publication, disconnected drives and a replacement directory at the same path. The earlier ARM64 tray limitation still needs a successful check on an interactive ARM64 desktop.

## 0.9.0 Windows checks

The 0.9.0 source includes the 0.8 restore branch. On Windows x64 the Rust release suite passed 364 tests. The isolated Explorer suite passed 32 consecutive runs after fixes for locked shortcuts, missing metadata and trailing directory separators. A separate read-only check opened the installed 0.7.6 namespace and verified seven shell commands before the upgrade.

The [pre.3 upgrade run](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/runs/52366648980) covered 0.7.6, 0.8.0-pre.3 and 0.9.0-pre.2. The ARM64 runner rejected a stock notification icon even before installing NoTFS. The window stayed accessible when adding the icon failed. A successful round trip via the notification area on ARM64 is still unconfirmed.

## 0.9.0-pre.2 forum checks

On 28 December 2026 a private Telegram forum was tested through TG WS. General and two topics with the same name received one synthetic document each. A fourth, closed topic rejected an upload. Two separate folders were synchronized to the first of the matching topics.

The first candidate missed the file in General. With an empty query and the document filter, Telegram returned no messages. A request for the same topic without that filter returned the document and a service message. After the fix, the client showed the five expected files in their respective topics and restored them byte for byte. The closed topic stayed empty. Regression tests also cover text-only pages, cursor progression, other authors and neighboring topics.

## 0.7.6 release checks

**[Stable 0.7.6](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.6) · 27 December 2026.** The release went ahead with the [live Telegram test](technical-plan.md#076) deferred. The Test DC client received no reply before QR sign-in. No account was authorized and no messages were sent or deleted. Test topic delivery and removal with disposable data before relying on them.

### 0.7.6 candidate checks

The [tested candidate](https://github.com/AkumaHacai/NoTelegram-file-sync/commit/8d88e1dc9774fe90e70ca1c88d4325b827848da7) and the release use the same application and installer code. [CI](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/runs/52159446606) passed the standard Rust suite, WinUI startup and the offline desktop tests. The [installer run](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/runs/52159447434) matched the SHA-256 of every one of the 471 files in the portable ZIP against a clean installation and upgrades from 0.7.5 and 0.7.6-pre.4 on both architectures. See the [release notes](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.6) for the final packages and checksums.

| Check | Result | Evidence |
| --- | --- | --- |
| General and another topic | Passed with simulated TDLib responses | 16 tests cover explicit General ID 1, missing or mismatched receipts, changed access, scoped removal and multipart recovery. After reopening the saved topic index, two files with the same name were rebuilt from separate parts and matched their respective inputs. |
| Live Telegram | Unverified | Send and restore the same filenames, sync parts and scheduled backup volumes. Inspect the messages in a second client. Check permission loss and interrupted removal without affecting another topic, author, archive or local file. |
| Explorer on Windows x64 | Fixed and retested | Holding a shortcut open without delete sharing reproduced an access error during publication. A bounded retry checks ownership and leaves an occupied destination alone. Eight consecutive runs passed all 40 adapter checks. |
| Cloud Files on NTFS | Passed | 21 native checks with local synthetic content. The pinned file remained readable with the provider disconnected. Another file was evicted and read back after reconnecting. |
| Windows packages | Passed on x64 and ARM64 | The [x64](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/runs/52159447434/job/161288688246) and [ARM64](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/runs/52159447434/job/161288688528) runners checked ZIP startup, MSI install, upgrades and removal. A second process recreated a missing shortcut and the Windows Shell opened it through the registered namespace. |
| UI and local recovery | Passed on Windows 11 Home x64, build 26300 | WinUI checked four languages in both themes. A separate instrumented build passed 11 Russian WinApp scenarios per theme. An archive over 8 GiB restored from five parts and from three parts at the two size limits. SQL Server LocalDB restored a committed transaction with both rows and the expected total. |

At [2a1b652](https://github.com/AkumaHacai/NoTelegram-file-sync/commit/2a1b6526f9ab898b87e0c1f5f88856dbd0636b9a), [CI](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/runs/52158366971) passed after the new test switched to fixed-size array chunks to satisfy Clippy. The standard Rust suite passed 316 tests. All five opt-in tests passed separately on x64. The independent archive reader verified four files across two volumes, including a file over 4 GiB. All 30 additional Explorer runs passed.

The [x64 and ARM64 upgrades](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/runs/52158367905) preserved the selected recovery location and NTFS identity, the 0.7.5 timed schedule and the pre.4 General binding with a pause for bulk edits. The [installer workflow](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/workflows/installer.yml?query=branch%3Acodex%2F0.7.6-rc-checks) now logs package SHA-256 values and compares each ZIP file with its installed copy on clean installs and both upgrade paths.

## 0.7.6-pre.4 preview checks

The local Windows x64 run passed 315 Rust tests, formatting and Clippy. Five opt-in Rust tests were skipped. The desktop adapter suite, nested copy check and recovery fixture passed. The update tests cover the transition from pre.4 to stable 0.7.6.

The WinUI startup test checks all four languages in both themes, including button alignment, accessible settings controls, the feedback link, the API ID range and the explanation of which credentials are active. It also delays a search response while clearing the query, with and without another operation in progress. The settings test checks that opening file settings and joining a pending update check preserve the draft. Cancel leaves the saved choices unchanged.

A separate instrumented x64 build ran on a private Windows desktop. Microsoft WinApp CLI checked 11 scenarios in Russian with both light and dark main windows. In the dark run the CLI toggled tips, opened file settings, invoked the child dialog’s Cancel button and verified the pending value before cancelling the parent. The test used synthetic files and no Telegram account.

The [installer workflow](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/workflows/installer.yml) checks x64 and ARM64, including replacement of pre.3 and upgrade from stable 0.7.5 with synthetic profiles. Live Telegram transfers and account registration were outside these checks.

## 0.7.6-pre.3 preview checks

The local Windows x64 release run passed 315 Rust tests. Five opt-in tests were skipped. Formatting, Clippy, the offline desktop adapter suite, nested copies and the recovery fixture with an empty file and directory passed. The stable update check also covers a client displaying 0.7.6-pre.3.

The WinUI smoke checks cover the sign-in URL, separate API ID and API Hash validation, screen reader help text, the [offline CIS guide](telegram-sign-in.ru.md), and returning to the first help page. The queue checks cover idle, running, cancellation, failure, warning, mixed activity and clearing completed entries. All four locales ran in light and dark themes. A separate local capture exercised the help and back buttons in the running app with synthetic input and no Telegram session.

The [installer workflow](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/workflows/installer.yml) checks x64 and ARM64, including replacement of pre.2 and upgrade from the previous stable release with synthetic profiles. The checks do not establish availability of my.telegram.org in any country or test real account registration. No live Telegram transfers, WARP or zapret tests were performed for this preview.

## 0.7.6-pre.2 preview checks

The local Windows x64 release run passed 315 Rust tests. Five opt-in tests were skipped. The desktop suite used temporary folders and protected test journals. It covered both transient failure responses, the retry sequence with periodic scans off, edits during recovery, cancellation, editor lock files, a mass-edit pause across a journal reload, invalid and duplicate connections, and the transition from preview to stable. The retry test advanced the journal through the 1, 5 and 15 minute intervals without waiting in real time. Nested copies and the recovery sample passed.

All 15 forum tests used simulated TDLib responses. General requires an explicit receipt for topic 1 in the selected group. A missing or mismatched topic cannot confirm a send. The pinned TDLib source maps [a known forum's default topic](https://github.com/tdlib/td/blob/f10611ee1f03f91ddae8185483a1ccfd3d664668/td/telegram/MessageTopic.cpp#L52-L56) to [General, ID 1](https://github.com/tdlib/td/blob/f10611ee1f03f91ddae8185483a1ccfd3d664668/td/telegram/ForumTopicId.h#L36-L38). Test DC sign-in did not complete. Live General receipts, multipart delivery and scoped removal remain unverified. No production account was used.

See the [build checks](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/workflows/ci.yml) and [Windows installer checks](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/workflows/installer.yml) for x64 and ARM64. The pre.2 candidate workflow tests replacement of pre.1 and upgrade from the previous stable release with synthetic profiles.

## 0.7.6-pre.1 preview checks

On Windows x64 the local release build passed 311 Rust tests. Five opt-in tests were skipped. The offline desktop suite covered real file saves and atomic replacement, per-folder settings, topic selection and retries, deletion previews, recovery of empty files and directories, Explorer shortcuts and menu commands. A separate nested copy test verified file contents. WinUI startup and layout checks covered all four languages and both themes.

These tests use temporary files and simulated Telegram responses. They do not establish live message delivery or deletion, Cloud Files registration or a real VSS snapshot. See the [build checks](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/workflows/ci.yml) and [x64 and ARM64 installer checks](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/workflows/installer.yml) for the release commit.

## 0.7.5 release checks

The x64 candidate passed 264 Rust tests. Five opt-in tests were skipped. Formatting, Clippy, the desktop adapter, nested copies, sample recovery and WinUI layouts in four languages and two themes passed. [Windows installer checks](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/workflows/installer.yml) report installation, profile upgrades and removal separately.

### Automatic connection and update checks

On Windows 11 x64, direct HTTPS to `telegram.org` timed out. The configured Windows proxy did not return a Telegram response. TDLib reached Telegram through Flowseal TG WS Proxy 1.12.0. Automatic selection chose that local profile. NoTFS signed in with the existing session and verified the connection again on retry. With a simulated successful website result and real blocked direct transport, TDLib rejected the direct route and the session switched back to TG WS Proxy. The test used separate preferences and did not send messages or run any sync jobs.

The updater found the then-current 0.7.4 release while discovery was still running. A test client with an earlier version downloaded the 70,059,519-byte x64 MSI from GitHub, confirmed the SHA-256 and Windows source mark, and discarded the file without installation. A repeated manual check after selection and cancellation returned the same release. The installed 0.7.4 app also reported that it was current. The saved Telegram connection and process-wide HTTP proxy were unchanged.

Offline tests cover missing and malformed settings, loopback restrictions, automatic selection, cancelling losing probes, a blocked website, protection of fixed routes, rollback and stopping before a second interactive sign-in. Switching between two independent working proxies and a new Telegram account remain untested.

### Folder recovery on a second volume

On 21 December 2026 a Windows 11 x64 build restored one 524,337-byte test document from Telegram via TG WS Proxy, both as an ordinary file and through Windows Cloud Files. The selected location was a separate NTFS volume D backed by a temporary VHDX file on C. Both SHA-256 values matched the reference. Each run recorded 14 TDLib cache events on D and zero in the normal profile cache on C. File assembly and the on-demand temporary file were on D. The second ordinary restore skipped the verified document. Temporary files, the test registration and the virtual disk were removed.

The Windows Cloud Files test used local fixtures. It registered a temporary NTFS folder, opened one placeholder, checked that a sibling stayed offline, kept a local edit after reconnecting and rejected a different directory identity. It also checked the old recovery layout and removed the test registrations and folders. Run just this Windows test with `dotnet run --project desktop/tests/AdapterSmoke.csproj -c Release -- --recovery-native`.

Offline tests cover interrupted downloads, partial file cleanup, insufficient space, destination replacement, simultaneous local edits, multipart integrity, cancellation and repeated selection. The VHDX verifies the selected volume and paths. A second physical drive, ReFS and unplugging a disk during a download still need hardware checks.

## 0.7.4 release checks

The final application sources passed 254 standard Rust tests on Windows x64, with five opt-in tests skipped. Formatting, Clippy, the desktop adapter and the directory copy checks passed. The earlier preview used the same version number. The checks below distinguish the last round of fixes from the earlier interruption tests.

### Saved Messages and recovery checks

On Windows x64 the packaged CLI and TDLib used an existing Telegram account through TG WS Proxy. The test restored two local-key backups and downloaded one matching sync fixture from three test groups. All three SHA-256 values matched the original samples. A separate build counted TDLib requests. The explicit restores made five download calls and released five temporary cache files. The login thumbnail was measured separately.

- A new empty folder stayed empty on the first manual and background runs. After 60 and 120 seconds a test timer repeated the normal sync call and refreshed the listing. There were no document download requests or changes in the folder or the TDLib file cache. The test used the desktop adapter, independently of the WinUI timer.
- With downloads enabled for a unique folder name, unrelated attachments stayed in Telegram. With downloads off, a same-name remote folder stayed remote. A synthetic local file with the same name and different bytes triggered a conflict on manual, background and single-file retries. No transfer was attempted. The name-collision test used a separate index and a guard that would block a transfer after counting it.
- An interrupted local-key backup wrote no key before its first durable checkpoint was acknowledged. A restart reused the recorded key. The test stopped before submitting new documents. Recovery cleanup tests covered a missing parent directory and a renamed parent replaced at the original path.
- Windows installer checks use disposable profiles on x64 and ARM64. See the [installer runs](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/workflows/installer.yml) for the candidate and published packages. Explorer hydration, sudden power loss and a second independent live proxy are outside this run.

### Interruption and compatibility tests

| Area | How it was checked |
| --- | --- |
| Restart cleanup | A parent process terminated the restore worker during extraction and after a blocked rename. The next session removed the original files after the lock cleared. A replaced folder, junction, added hard link, unrelated file, truncated ticket and completed restore were all left intact. |
| Process termination during backup | A disposable store and the Windows job journal exercised 42 stops across three key locations. After 31 stops, a manual retry completed the backup and restored the expected SHA-256. In 11 stops the process died after saving the intent but before sending. With no proof of delivery the retry stopped safely. No duplicate documents appeared. |
| Profile compatibility | The packaged 0.7.3 library wrote a synthetic Windows profile. The 0.7.4 reader recovered the proxy, file filters, sync and backup calendars. The installer workflow repeats the test with the installed libraries on upgrades from 0.7.3 or later. |
| Interrupted sync | A simulated timeout after acceptance left one document in the test store. Two later scans reported zero new uploads. |
| Recurring folder backups | Lost replies for parts, wrapped keys and catalogs were simulated for all three key locations. Recovery reused confirmed parts. A multipart restore matched the original bytes. A missing reply, changed file with the same size and timestamp, corrupted part or rejected journal write could not trigger a blind resend. |
| Job history | Windows protected the journal separately per profile. Tests covered restart, cancellation, stale retries, three delays, the 150-record limit, clearing and recovery from an unreadable journal. |
| Windows file locks | A reader held a restored file open for 70 ms. The final rename succeeded after release. A competing destination stayed intact. A brief journal lock delayed the acknowledgement. A longer lock stopped the write and preserved the last confirmed state. |
| Desktop to Rust | A local test harness used the real JSON pipe with an in-memory Telegram store. All 110 runs passed, including 11 with a forced 100 ms journal lock. Each run lost a reply for one of two parts, the wrapped key or the catalog, reopened the journal and restored the original SHA-256. Each local-key backup had three distinct documents and each wrapped-key backup had four. |
| Scheduler and UI | A WinUI test build used synthetic replies and a disposable profile. A tied backup ran first, retry kept the next time, changing the schedule stopped the old retry and double-clicking queued one run. The history dialog opened in all four languages. |
| Connection recovery | Simulated TDLib clients switched between SOCKS5 and HTTP after a failed attempt. The selected route survived restart. An invalid or missing saved proxy did not silently enable direct traffic. |
| Large receipts | A local Rust and Windows test used a 4 MiB payload limit per part and real DPAPI writes. Snapshots of 448, 449 and 450 parts all restored with matching SHA-256. A lost final acknowledgement at 450 parts recovered the catalog without a duplicate. The 449-part receipt used 34,915 of 184,320 bytes. |
| Large files | A synthetic 8,594,128,935-byte backup crossed the standard and Premium part limits. Each test dropped confirmation of the second part and resumed. The standard plan produced five parts and the Premium plan three. Both restored with matching BLAKE3 after removing the synthetic originals. |
| Schedule and receipt recovery | Failed schedule edits and deletions preserved the rule, retry time and receipt. When Windows allowed the new rule but blocked the history update, the new schedule could not run the old job. Applying an unchanged schedule resumed the original job. |
| Sync timer | Restoring an ordinary sync folder after sign-in reactivated its retry timer. Four ordinary ticks created no jobs. The retry timer then completed the original run once. |

### Live Telegram recovery on 0.7.4

The x64 test clients used the packaged `tfs.exe` and TDLib with an existing Telegram session. Three groups received disposable test files. The schedules and connection preferences were isolated. A local relay interrupted only the test process on its way to TG WS Proxy. Both backups used local keys.

| Test | Result |
| --- | --- |
| Long outage before the first send | The upload stopped after 60.02 seconds without progress. The test edited the source and restarted into an instrumented WinUI build. The normal timer resumed the same job after 65.4 seconds. The edited file restored correctly. The following tick added no job and the next regular time stayed unchanged. |
| Lost receipts | The test failed the local write after Telegram accepted the part and again after the catalog. NoTFS rejected a locked upload source as proof of delivery. After release it cleaned the old temporary directory, checked the part and recovered the catalog in a new process. |
| Short outage during sync | A 12-second interruption produced one document. Another process found zero uploads, downloads, skips or conflicts on the next sync. |

A new process restored both backups and downloaded the synced document. All three SHA-256 digests matched. The listings showed two parts, two catalogs and one synced document across the three test groups, with no duplicate test documents. The temporary rules and connection preferences were removed. Switching between two independent live proxies, sudden power loss and a multi-gigabyte Telegram upload remain untested.

## Live Telegram test

On 20 December 2026 a Windows 11 x64 PC used an existing Telegram session and a local MTProto profile from [TG WS Proxy 1.12.0](https://github.com/Flowseal/tg-ws-proxy/releases/tag/v1.12.0). The no-login check received a Telegram response in 852 ms. The time covers one connectivity check.

A test harness around the WinUI scheduler used the packaged 0.7.3 `tfs.exe` and TDLib libraries from source revision `b1fae6d`. The harness isolated the schedules and connection preference. The three groups received only synthetic test data.

| Job | What happened | Read-back |
| --- | --- | --- |
| Weekly sync | Started in the selected minute after the backup finished. One TXT uploaded. | One download, SHA-256 matched. |
| Daily encrypted backup | Both jobs were due in the same minute. The backup went first. One part and one catalog appeared. Built-in verification passed. | A separate restore used the local key and a new subfolder. One TXT restored, SHA-256 matched. |
| Missed daily sync | NoTFS was closed at the scheduled time. It reopened with the saved proxy, reconnected and caught up once. | One download, SHA-256 matched. No extra job during a further 62 seconds. |

All three files contained 73 bytes each. A second check of the destination listings found no duplicates. The first restore attempt passed an existing destination directory to the adapter. The test was corrected to supply a new child path, as the normal folder picker does. The same catalog and key worked without another upload. All three test schedules and the temporary connection preference were removed.

Earlier direct and local Windows proxy attempts timed out before Telegram returned the profile. The live test covers one MTProto route and one account on x64. Changing between two working proxies, a fresh sign-in and live transfers over HTTP CONNECT or SOCKS5 were outside this run.

## Telegram connections in 0.7.3

- On Windows x64, the bundled TDLib reached a local listener for HTTP CONNECT, SOCKS5 and MTProto. The checks verified the HTTP and SOCKS5 greetings, cancelled each probe and confirmed that accepting a TCP connection alone did not pass the Telegram check. The listener forwarded no data.
- The desktop checks covered Windows proxy parsing, Telegram links, credential clearing, cancellation after editing an address, separate protected settings for both Telegram networks, and rollback after a failed change or write. The form passed the WinUI checks in four languages and both themes.
- Rust formatting and Clippy passed. The normal release suite passed 212 tests. All five additional tests passed separately, including a backup over 8 GiB, the pinned TDLib build and a temporary SQL Server LocalDB round trip.
- The x64 ZIP passed all eight startup checks for each of the proxy and schedule controls across four languages and two themes. For each architecture, all 471 files matched between the candidate MSI and ZIP. [Windows installer runs](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/workflows/installer.yml) report native startup, upgrade, clean installation and removal separately.

## Scheduling in 0.7.2

Local checks on Windows x64 used temporary folders and a simulated Telegram connection. No account was used to send files.

- The calendar tests covered weekdays, midnight, clock changes, missed runs, busy files, saved filters and account separation. An offline run checked that overdue jobs ran one at a time, a manual sync kept its next scheduled time, and replacing a folder stopped the job before transfer.
- WinUI started from the x64 ZIP in all four languages and both themes. In a separate test, one folder received both schedules without an immediate upload. Saving a password required explicit consent. Editing an existing sync, changing a 24-hour backup to a fixed daily time, cancelling deletion and confirming deletion all passed.
- Rust formatting and Clippy passed. The standard Rust suite passed 203 tests and skipped five that require extra fixtures or resources.
- The unsigned ZIP and MSI matched across 471 files for each architecture. ARM64 was cross-compiled. That run covered packaging only. The [live 0.7.3 test](#live-telegram-test) covered the scheduler with Telegram.

## Coverage

The following extended results are for **0.7.1**.

[Source checks](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/workflows/ci.yml) and [Windows installer checks](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/workflows/installer.yml) run on GitHub Actions. Five Rust tests require local fixtures, a verified native library or extra disk and processing time. The extended run below covered four of those, with the database test executed separately.

| Test on the development build | Result | Scope |
| --- | --- | --- |
| Rust on Windows x64 | Formatting, Clippy and 207 tests passed | Locked dependencies, including the large backup and multipart tests. The database export fixture runs separately. |
| Desktop x64 | WinUI startup and offline adapter checks passed | Four interface languages and local test data. No sign-in. |
| NTFS and Cloud Files | Passed on Windows x64 | Read-back failure, a busy file, edits and restart, interrupted or corrupt downloads, timed eviction and nested copies using a test transport. |
| Local archive interoperability | Four files, 4,564,641,332 bytes and two volumes verified | The [independent decoder](../tools/check_format.py) read the x64 ZIP build’s archive. The restored SHA-256 values matched the original files. |
| Recovery with a new application profile | All three key locations passed the [offline regression](recovery-test.md#results) | Simulated messages, original test profile and source removed before restore. The test verifies three files and an empty directory. |
| Restore dialog | All three key options were selectable in the Windows demo | The local option requested a key file. The two Telegram options requested a password. Restore stayed disabled with required fields missing. |
| SQL Server LocalDB | Recovered a valid committed ledger state with both rows and a total of 10,000 | Disposable database on the same machine, encrypted local round trip. |
| Windows packages | x64 and ARM64 built. Each MSI matched its ZIP across 471 files. | Local architecture, package contents, name, shortcut and license files. ARM64 was cross-compiled here. These packages are unsigned. |
| Hosted Windows x64 and ARM64 | ZIP startup, MSI upgrade from 0.7.0, removal, clean install and removal passed on both architectures | Each runner built packages from the same commit, loaded TDLib and tested WinUI startup without an account. No existing user profiles or Telegram sessions were used. |

**Live recovery.** The maintainer [reported successful restores](recovery-test.md#results) on a clean Windows profile from a real Telegram chat, using a local key, a protected key in Saved Messages and a protected key in the backup chat. The exact build and CPU were not recorded for this manual test. Live failure cases remain a separate check.

**Files on demand** still require access to the original messages and a running copy of NoTFS. Download and disconnect the folder before uninstalling.

## Earlier tests

- The [Telegram sync report](sync-validation.md) records 17 documents in a real group. Two were opened after freeing space, leaving 15 online only. A 7,344,226,304-byte image was reassembled from two parts with a matching SHA-256.
- The [earlier review](https://github.com/AkumaHacai/NoTelegram-file-sync/blob/v0.7.0/docs/status.md) reports a 26-file snapshot. It read from Telegram, then stored and restored the new archive **locally**. Paths, sizes, BLAKE3 and SHA-256 matched for all 26 files.
- [Locked files and database validation](locked-files-validation.md) covers earlier VSS and database trials. A fresh elevated VSS test was outside this run.

## Extended local checks

After building the [Windows desktop app](../CONTRIBUTING.md#build-on-windows) on x64, test the proxy transports with a local listener and no account. Run from the repository root. The following commands copy the built client and its verified library into a separate test directory.

```powershell
$output = Join-Path $PWD ("target/proxy-test-" + [guid]::NewGuid())
dotnet build desktop/tests/AdapterSmoke.csproj -c Release -o $output
Copy-Item -LiteralPath desktop/out/tfs.exe -Destination $output
Copy-Item -LiteralPath desktop/out/tdlib -Destination $output -Recurse
& "$output/AdapterSmoke.exe" --proxy-loopback
```

With permission to contact Telegram and `telegram.org`, run `& "$output/AdapterSmoke.exe" --proxy-live` separately. It checks direct HTTPS, the configured Windows proxy and the local TG WS profile without signing in. The default tests never run these network probes.

Use a Windows 11 x64 test machine with NTFS and at least 21 GiB free on the temporary volume. Allow additional room for the toolchain and build output. Start from the [build instructions](../CONTRIBUTING.md#build-on-windows). The following tests need no Telegram account. The cloud test creates temporary Windows Cloud Files registrations.

```powershell
$env:TFS_TDJSON = (Resolve-Path .\target\tdlib\tdjson.dll).Path
cargo test --locked --workspace --release -- --include-ignored --skip database_export_roundtrip
dotnet run --project desktop/tests/AdapterSmoke.csproj -c Release -- --cloud-native
dotnet run --project desktop/tests/AdapterSmoke.csproj -c Release -- --copy-tree
```

To repeat the independent archive check, use a separate Python 3.11+ environment with the blake3, PyNaCl and zstandard packages. Run `python tools/check_format.py --large --binary .\desktop\out\tfs.exe`. To verify a portable build, pass the path to its extracted `tfs.exe`. The test only uses synthetic files. It checks the local archive format, independently of the Telegram transport.

Run the database fixture separately on a test PC with SQL Server LocalDB, the matching SQL Server command-line tools and `SqlLocalDB.exe` on PATH. The [adapter](../desktop/tests/DatabaseTest.cs) creates its own instance and passes a fixture directory to the Rust test. Supply the path to the Microsoft SQL Server `SQLCMD.exe` tool.

```powershell
dotnet run --project desktop/tests/AdapterSmoke.csproj -c Release -- --database-test (Get-Command SQLCMD.exe).Source
```

## Что проверяли

**[Версия 0.9.7](#097-per-user-upgrades).** Проверяем обновление с 0.9.4 без промежуточной установки. Перед заменой файлов установщик проверяет, свободны ли они. При занятом файле предыдущая версия должна остаться на месте.

**[Версия 0.9.6](#096-in-app-updates).** Проверяем запуск после одного подтверждения в NoTFS. Установщик показывает прогресс и закрывается сам. Для ручного запуска MSI сохраняются кнопки установки и восстановления.

**[Версия 0.9.5](#095-tray-and-setup).** После pre.1 на x64 и ARM64 проверили восстановление повреждённой библиотеки, отмену обновления в начале, середине и конце копирования и повторную установку после освобождения занятого файла. Меню открыли правой кнопкой мыши до и после перезапуска Проводника. Проверки проводили на временных рабочих столах Windows. Ссылки на проверки готовых пакетов есть в [описании выпуска](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.9.5).

**[Версия 0.9.4](#094-window-resizing).** На Windows x64 с масштабом 100% и включённой анимацией сравнили две сборки на 50 вымышленных документах. При смене ширины списка смещение было видно на 9 из 156 кадров в 0.9.3. После исправления его не увидели ни на одном из 156 кадров. При очень быстром растягивании окна на мгновение может быть виден фон.

**[Версия 0.9.3](#093-windows-checks).** Проверили потерю ответа при одновременной правке на двух устройствах. Временный профиль открывали по очереди в коде 0.9.3 и 0.9.2. В шести сценариях для группы и «Избранного» предупреждение появилось ровно один раз. Обе версии файла сохранились. Повторных передач не было. Ответы Telegram имитировал локальный тест. Отдельно проверили краткую блокировку индекса и журнала в Windows.

В ветке 0.9.3-pre.1 проверили возврат через 0.9.2 на тестовых данных. После обрыва и перезаписи индекса новая версия один раз показала предупреждение о параллельной правке. Подтверждённый файл повторно не отправлялся. Результаты проверок установщиков и ограничения указаны в [описании предварительного выпуска](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.9.3-pre.1).

**[Версия 0.9.2](#092-windows-checks).** В закрытой группе через TG WS проверены переименование, отмена правки, повтор отправки и восстановление версии. Тестовый клиент прерывал отправку до передачи данных или пропускал ответ после доставки. Все девять тестовых документов сверены и удалены. В Windows проверены обе кнопки повтора и возврат папки по прежнему пути. Физическое отключение диска и питания не проводилось.

**[Версия 0.9.1](#091-windows-checks).** На Windows 11 x64 прошли 369 тестов Rust. Отправки с потерей ответа и повторную правку проверяли на имитации Telegram. На временных папках NTFS проверили чтение через Проводник после отключения сети в тестовом провайдере, повторное подключение, переименование и повтор для занятого файла. В тестах ярлыков проверили блокировку, отключение диска и замену папки.

**[Версия 0.7.6](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.6).** На [проверенном кандидате](#076-candidate-checks) прошли 316 обычных и 5 дополнительных тестов Rust. Исправлен сбой создания ярлыка при краткой блокировке файла. На x64 и ARM64 проверены установка, обновления с 0.7.5 и pre.4, сверка с ZIP и удаление. В 16 тестах тем ответы Telegram имитировали. [Проверка доставки, восстановления и границ удаления в тестовой группе](technical-plan.md#076) отложена. Её результат в число пройденных проверок не входит.

В [0.7.6-pre.4](#076-pre4-preview-checks) проверили настройки на четырёх языках в светлой и тёмной темах. WinApp подтвердил, что после закрытия «Работы с файлами» черновик остаётся в настройках, а «Отмена» сохраняет прежние значения. Отдельно проверили очистку поиска до получения ответа, в том числе во время другой операции. Для этих проверок использовали тестовые данные без входа в Telegram.

**Версия 0.7.5.** На Windows 11 x64 провели [проверку автоподбора и обновлений](#automatic-connection-and-update-checks). Напрямую сайт не ответил, системный прокси не получил ответ Telegram. NoTFS выбрал TG WS Proxy, подключился к сохранённому аккаунту и повторно проверил связь. Во время поиска с GitHub загрузили и проверили установщик 0.7.4 без запуска.

Восстановили тестовый файл на виртуальный диск D двумя способами. Обе копии совпали с исходником по SHA-256. Временные файлы и кэш загрузки находились на D. Ранее подключённые снимки 0.7.4 проверили на локальных данных. [Условия проверки и ограничения](#folder-recovery-on-a-second-volume).

**Версия 0.7.4.** На локальном стенде проверили 42 аварийные остановки во время бэкапа. В 31 случае SHA-256 восстановленного файла совпал с исходным. В остальных 11 после записи намерения отправить документ процесс завершился до отправки. Приложение сохранило квитанцию и остановило повтор до подтверждения доставки. Проверили очистку после завершения процесса, три места хранения ключа, копии из 448–450 частей и архив больше 8 ГиБ с обоими лимитами Telegram.

Для финальной версии на x64 дополнительно проверили «Избранное» через TG WS Proxy. При подключении пустой папки и повторах через 60 и 120 секунд приложение не запрашивало содержимое документов. Состав и размер файлового кэша TDLib не изменились. Совпадение имени файла при разных данных привело к конфликту без перезаписи. Две резервные копии и один контрольный файл из трёх групп восстановлены с совпадением SHA-256. [Условия проверки](#saved-messages-and-recovery-checks).

В трёх группах Telegram проверили обрывы связи, потерю квитанций и повтор после перезапуска. Таймер WinUI продолжил прерванную копию через 65,4 секунды. В новом процессе восстановили две копии и скачали файл синхронизации. Все три SHA‑256 совпали. В группах осталось пять тестовых документов без дублей. В сети использовали один TG WS Proxy, смену маршрута проверили на стенде. [Подробности проверки](#live-telegram-recovery-on-074)

В **0.7.3** проверили пять способов подключения и вставку ссылок Telegram. На Windows x64 TDLib установила соединение с локальным стендом по HTTP CONNECT, SOCKS5 и MTProto. Стенд не пересылал данные. Проверили отмену, очистку полей при смене адреса, хранение настроек и возврат к прежнему подключению при ошибке. Прошли 212 основных и пять дополнительных тестов Rust.

**Проверка с Telegram на Windows 11 x64.** При прямом подключении и через локальный прокси Windows клиент не дождался ответа. Через локальный MTProto-профиль TG WS Proxy 1.12.0 Telegram ответил за 852 мс. В сохранённой сессии проверили работу штатного планировщика через тестовую сборку WinUI с отдельными журналами заданий и с транспортом из ZIP 0.7.3.

На одну минуту назначили ежедневную зашифрованную копию и синхронизацию по дням недели. Первой прошла копия со встроенной проверкой. Её отдельно восстановили с локальным ключом в новую подпапку. Вторую синхронизацию назначили на время, когда приложение было закрыто. При повторном запуске сохранился прокси, пропущенное задание выполнилось один раз. За следующие 62 секунды повторов не было. Из трёх групп вернули два скачанных TXT и один восстановленный TXT. Для всех трёх файлов по 73 байта SHA-256 совпали. Работу с двумя доступными прокси в одной сессии и передачу через SOCKS5 и HTTP CONNECT в реальном аккаунте не проверяли.

В **0.7.2** на Windows x64 проверили расписания на тестовых папках без входа в Telegram. После простоя каждое задание выполнилось один раз, ручной запуск не сдвинул расписание, а подменённую папку приложение отказалось подключать. Проверили редактирование времени, отмену и удаление задания. Приложение запустилось из ZIP на четырёх языках в обеих темах. Прошли 203 теста Rust, ещё пять требуют отдельных условий.

Для одной папки создали оба задания без немедленной отправки. Проверили, что для сохранения пароля нужно согласие, а после обновления можно прочитать журнал с интервалами из 0.7.1.

Для каждой архитектуры сверили по 471 файлу из MSI и ZIP. Все контрольные суммы совпали. ARM64 собрали на x64. В этом прогоне 0.7.2 проверяли содержимое пакетов. Передачу через Telegram проверили позднее в 0.7.3.

В сборке 0.7.1 на Windows x64 прошли 207 тестов Rust, запуск WinUI на четырёх языках, проверка адаптера, чтение и правка файлов на NTFS. Экспорт и восстановление проверены отдельно на временной базе SQL Server LocalDB. Для x64 и ARM64 собраны MSI и ZIP. В каждой паре совпало содержимое 471 файла. Локально ARM64 собирали на x64. На обеих архитектурах [в GitHub Actions](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/workflows/installer.yml) проверили запуск из ZIP, переход с 0.7.0 через MSI, чистую установку и удаление. На тестовых машинах не входили в Telegram. Независимый декодер прочитал два тома локального архива из четырёх тестовых файлов. После восстановления исходные и полученные SHA-256 совпали.

Автор проекта [подтвердил восстановление из Telegram на чистом профиле Windows](recovery-test.md#results) во всех трёх вариантах. Ключ находился на ПК, в «Избранном» или в чате с копией. Для этой ручной проверки нет привязки к конкретной сборке или архитектуре. Сценарии с ошибками в реальном чате пока требуют отдельной проверки.

В автоматическом тесте использовалось тестовое хранилище сообщений. Перед восстановлением удалялись исходная папка и временный профиль, в котором создавалась копия. Во всех трёх случаях вернулись три файла и пустая папка. В деморежиме интерфейса также проверен выбор ключа и блокировка кнопки восстановления до заполнения обязательных полей.

Опыт с реальной группой, 17 документами и большим образом относится к [более ранним испытаниям](sync-validation.md). В опыте с 26 файлами новый архив восстанавливали с локального диска. Храните отдельную копию данных.

[План развития](../ROADMAP.md) · [Все документы](README.md)
