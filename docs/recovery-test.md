# Restore an encrypted backup on a clean Windows profile

**The maintainer confirmed successful recovery from Telegram for all three key locations on a clean Windows profile.** See the [results and limits](#results). Use the procedure below to repeat the test on a specific build when the original PC and its local state are unavailable.

Use two Windows profiles or two test PCs, an authorized test account and a private test group that you control. Use separate disposable snapshots. Keep the original data and never use a real backup for failure tests. Avoid confidential data, production chats and folders registered for files on demand.

## Prepare the source

1. On PC A, record the NoTFS build, Windows build, CPU architecture and installation type. Check the package against the release checksum. Log in and select the test group. Confirm the recipient.
2. Run the following in PowerShell 7.2+ from the same source revision as the app. It creates a new temporary directory. The script runs locally and never contacts Telegram.

```powershell
$sample = .\tools\check-recovery.ps1 -CreateSample
.\tools\check-recovery.ps1 -Verify $sample
$sample
```

The directory contains `note.txt`, `nested/данные.bin`, `nested/zero.txt` and an empty directory named `empty`. The sample includes a zero-byte file and a non-ASCII path. Keep the source on PC A.

## Test each key location

Before each new backup choose **Settings → Backup keys**. Use **Backups → Back up** on the sample directory. Include all file types and no exclusions. Confirm the group and select **Back up and send**. Wait for completion. In the official Telegram client check that the catalog and parts arrived in the intended chat.

| Setting | Bring to PC B | Required messages |
| --- | --- | --- |
| On this PC | The corresponding `.tfskey` via separate secure storage | Catalog and all parts in the group |
| Saved Messages | The backup password, held separately | Catalog and parts in the group, `.tfswrapped` in Saved Messages |
| Backup chat | The backup password, held separately | Catalog, parts and `.tfswrapped` in the group |

1. On PC B, start each case with a clean Windows profile or a fresh VM snapshot. Install the same build. Do not copy the application profile, cache, database, Telegram session or source files from PC A.
2. Sign in to the same Telegram account. Open the group and **Backups**. Confirm that the snapshot appears from the chat history. Select **Restore…**, choose a new empty parent directory, then select the key source and supply the matching key file or password. Select **Check**. Expand **Disk space** and verify the **Drive**, **Required** and **Free** columns before selecting **Restore**.
3. Locate the restored directory that directly contains `note.txt`. Run the same script from a separate checkout on PC B. Replace the example path. The verifier derives the expected SHA-256 values from the fixture in the script.

```powershell
.\tools\check-recovery.ps1 -Verify 'C:\Test\restored-sample'
```

A pass requires matching paths, lengths, SHA-256 values and both directories, with no extra entries. Repeat on each supported CPU before claiming coverage. A successful upload alone does not count.

## Failure cases

- Use a disposable fixture with insufficient space on both the cache and destination drives. Check that each row shows the amount needed on that drive. Change the destination to a drive with enough free space. Only the cache warning should remain, with no change-folder action. On a shared volume expect one combined requirement. Use simulated free-space readings to avoid filling a real disk.
- Try a different sample's key and a deliberately wrong backup password. Each attempt must fail without overwriting existing files or reporting a complete restore. Retry with the correct recovery material in another fresh directory.
- Simulate an unavailable part using a disposable test transport or a separate test snapshot with a missing part. Never remove a message from a backup you need. Record whether the failure was simulated or observed in Telegram.
- Interrupt connectivity during a restore, then retry after reconnecting. Record any partial output. Treat the operation as incomplete until the verifier passes.
- After the tests, sign out on both test profiles and review active sessions in Telegram. Do not include account details, paths, identifiers, passwords, keys, screenshots of login or raw logs in a report.

## Results

The maintainer reported the live results on 19 December 2026 UTC. The live test used a fresh Windows profile. The exact build, CPU, fixture hashes and results for the failure cases above were not recorded. These results cover the three successful restores.

| Key location | Telegram, maintainer report | Offline regression |
| --- | --- | --- |
| On this PC | Restored with the separate key file | Passed |
| Saved Messages | Restored with the protected key in Saved Messages | Passed |
| Backup chat | Restored with the protected key in the original chat | Passed |

The [automated test](../crates/tfs/src/drive/backup/tests.rs) creates a snapshot, removes its temporary source and writer profile, then opens the catalog from a simulated message store with an empty reader profile. It checks paths, file contents, a zero-byte file and an empty directory for each key location. No Windows account or Telegram session is created. Run this from the repository root.

```powershell
cargo test --locked --release -p tfs --bin tfs -- drive::backup::tests::fresh_profile_restores_all_three_key_locations_without_source_or_cache --exact
```

For the next live test record the commit, OS build, CPU, package type, key location, fixture verification and result of each failure case separately. [Related tests](status.md)

## Как пройти проверку по-русски

Автор проекта подтвердил восстановление из реального чата Telegram на чистом профиле Windows с ключом на ПК, в «Избранном» и в чате с копией. Для каждого варианта дополнительно прошёл автоматический тест с имитацией хранилища. Сведения о версии и архитектуре для ручной проверки, а также о поведении при сбоях в Telegram пока не зафиксированы.

Создайте тестовые файлы первой командой на ПК A и выберите папку, путь к которой выведет скрипт. В **Настройки → Ключи копий** по очереди выберите **На компьютере**, **Избранное** и **Чат с копией**. В каждом случае создайте новый снимок в своей тестовой группе. Передавайте на ПК Б только отдельный ключ или пароль. Для каждой проверки нужен чистый профиль Windows без кэша и сессии с ПК A.

На ПК Б войдите в тот же аккаунт и откройте **Резервные копии → Восстановить…** в том же чате. Выберите папку назначения, укажите ключ или введите пароль и нажмите **Проверить**. Раскройте **Место на дисках**, сверьте столбцы **Диск**, **Нужно** и **Свободно**, затем нажмите **Восстановить**.

Проверьте папку с `note.txt` командой `-Verify`. Откройте **Передачи → Отчёт** и сверьте число файлов и размер с результатом на диске. При отдельном прогоне с пропусками раскройте **Не восстановлено** и сравните имена с выбранными пропусками. Прервите ещё одно восстановление после первой части. Сверьте число сохранённых частей, очистите очередь и повторно проверьте ту же копию с той же родительской папкой. Должна появиться кнопка **Продолжить**.

В протоколе испытаний отметьте результат сверки, поведение с неверным ключом и паролем, при недоступной части и обрыве связи. Не включайте в него реальные пути, ключи или данные чата. См. [руководство](desktop.md#backup-и-восстановление) и [сводку проверок](status.md).
