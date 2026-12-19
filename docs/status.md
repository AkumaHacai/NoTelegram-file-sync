# NoTFS alpha test results

**19 December 2026 UTC · 0.7.1 development build.** The previous packaged alpha is [v0.7.0](https://github.com/AkumaHacai/NoTelegram-file-sync/releases/tag/v0.7.0). Start with copies of test files. Keep an independent backup and recovery keys outside the source folder.

[Getting started](../README.md) · [Руководство для Windows](desktop.md) · [Проверки на русском](#что-проверяли) · [Release checklist](release.md)

## Coverage

[Commit 0b5457c](https://github.com/AkumaHacai/NoTelegram-file-sync/commit/0b5457c64e1781ad7b0c6b3735bb940f29f2f5c0) passed the [source checks](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/runs/50539557619) and the [Windows installer checks](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/runs/50539571779). The default CI run passed 202 Rust tests. Five more require local fixtures, a verified native library or extra disk and processing time. The extended run below covered four of those, with the database test executed separately.

| Test on the development build | Result | Scope |
| --- | --- | --- |
| Rust on Windows x64 | Formatting, Clippy and 206 tests passed | Locked dependencies, including the large backup and multipart tests. The database export fixture runs separately. |
| Desktop x64 | WinUI startup and offline adapter checks passed | Four interface languages and local test data. No sign-in. |
| NTFS and Cloud Files | Passed on Windows x64 | Read-back failure, a busy file, edits and restart, interrupted or corrupt downloads, timed eviction and nested copies using a test transport. |
| Local archive interoperability | Four files, 4,564,641,332 bytes and two volumes verified | The [independent decoder](../tools/check_format.py) read the x64 ZIP build’s archive. The restored SHA-256 values matched the original files. |
| SQL Server LocalDB | Recovered a valid committed ledger state with both rows and a total of 10,000 | Disposable database on the same machine, encrypted local round trip. |
| Windows packages | x64 and ARM64 built. Each MSI matched its ZIP across 471 files. | Local architecture, package contents, name, shortcut and license files. ARM64 was cross-compiled here. These packages are unsigned. |
| Hosted Windows x64 and ARM64 | ZIP startup, MSI upgrade from 0.7.0, removal, clean install and removal passed on both architectures | Each runner built packages from the same commit, loaded TDLib and tested WinUI startup without an account. No existing user profiles or Telegram sessions were used. |

The tests above do not establish that a backup can be recovered from Telegram after losing a PC. [The clean-profile test](recovery-test.md) still needs an authorized account. The on-demand feature also depends on access to the original messages and on NoTFS running. Before uninstalling, download and disconnect your folders.

## Earlier tests

- The [Telegram sync report](sync-validation.md) records 17 documents in a real group. Two were opened after freeing space, leaving 15 online only. A 7,344,226,304-byte image was reassembled from two parts with a matching SHA-256.
- The [earlier review](https://github.com/AkumaHacai/NoTelegram-file-sync/blob/v0.7.0/docs/status.md) reports a 26-file snapshot. It read from Telegram, then stored and restored the new archive **locally**. Paths, sizes, BLAKE3 and SHA-256 matched for all 26 files.
- [Locked files and database validation](locked-files-validation.md) covers earlier VSS and database trials. A fresh elevated VSS test was outside this run.

## Extended local checks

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

В сборке 0.7.1 на Windows x64 прошли 206 тестов Rust, запуск WinUI на четырёх языках, проверка адаптера, чтение и правка файлов на NTFS. Экспорт и восстановление проверены отдельно на временной базе SQL Server LocalDB. Для x64 и ARM64 собраны MSI и ZIP. В каждой паре совпало содержимое 471 файла. Локально ARM64 собирали на x64. На обеих архитектурах [в GitHub Actions](https://github.com/AkumaHacai/NoTelegram-file-sync/actions/runs/50539571779) проверили запуск из ZIP, переход с 0.7.0 через MSI, чистую установку и удаление. На тестовых машинах не входили в Telegram. Независимый декодер прочитал два тома локального архива из четырёх тестовых файлов. После восстановления исходные и полученные SHA-256 совпали.

Опыт с реальной группой, 17 документами и большим образом относится к [более ранним испытаниям](sync-validation.md). В опыте с 26 файлами новый архив восстанавливали с локального диска. [Восстановление из самого Telegram на чистом профиле](recovery-test.md) остаётся открытой проверкой для трёх вариантов хранения ключа. До её завершения храните отдельную копию данных.

[План развития](../ROADMAP.md) · [Все документы](README.md)
