# Contributing to NoTFS

Reports from Windows users, corrections to the guides, translations and code changes are welcome. English and Russian are both fine. Start with the [roadmap](ROADMAP.md) and [code of conduct](CODE_OF_CONDUCT.md).

## Try a small task

- **Test an installation.** Extract the whole ZIP on Windows 11. Report the architecture and the first unclear step. Reaching the sign-in screen needs no Telegram account.
- **Check a translation.** Compare a button with its description in the corresponding README. The files in `desktop/*Labels.txt` and `desktop/Translations.txt` use Russian, English, Persian and Simplified Chinese in that order. Keep the four fields, placeholders such as `{0}` and escaped line breaks. Check Persian layout from right to left.
- **Add a regression test.** Reproduce a file operation with temporary data in the [adapter suite](desktop/tests/Program.cs) or [Rust sync tests](crates/tfs/src/drive/sync/tests.rs). Include the behaviour you expect after an interruption.

[Open an issue](https://github.com/AkumaHacai/NoTelegram-file-sync/issues/new/choose) with your NoTFS version, Windows build and architecture, installation type and steps using invented names. For a feature request, describe the result you need and what should happen to the local file and its chat copy. Discuss changes to the archive format, deletion rules, access or network behaviour before writing a large patch.

**Keep account details private.** Never attach credentials, QR images, keys, real chat IDs, session directories or complete logs. Follow [SECURITY.md](SECURITY.md) for sensitive reports.

## Build on Windows

Use Windows 11, PowerShell, Git, the .NET 10 SDK, stable Rust with MSVC, Visual Studio C++ Build Tools, and the Windows SDK with 10.0.26100 support. The following example targets x64. Close a running copy before rebuilding the same output directory.

```powershell
git clone https://github.com/AkumaHacai/NoTelegram-file-sync.git
cd NoTelegram-file-sync
rustup component add rustfmt clippy
.\desktop\build.ps1 -Arch x64
```

The build verifies a pinned native TDLib package and its DLLs, builds the Rust CLI, restores locked NuGet dependencies and builds the WinUI app. The first run needs internet access. On the target architecture it runs a startup test and offline adapter checks. To open the app manually run `.\desktop\out\TfsDesktop.exe`. Keep the whole directory together.

For ARM64 install the matching MSVC and SDK libraries and run `rustup target add aarch64-pc-windows-msvc`, then `.\desktop\build.ps1 -Arch arm64`. Output goes to `desktop/out-arm64`. A cross-build needs separate execution on the target architecture. [Windows packaging](docs/release.md)

## Check a change

In WinUI, separate related fields with spacing, alignment or distinct rows. Avoid separator dots in text and drawn shapes. Give every table column a visible heading. Check long labels in both themes and all four languages.

Run from the repository root. The docs checker needs Python 3.10 or later and the standard library. The normal test suite uses local fixtures. It does not need Telegram credentials.

```powershell
python tools/check_docs.py
cargo fmt --all -- --check
cargo clippy --locked --workspace --all-targets --all-features -- -D warnings
cargo test --locked --workspace --release
dotnet run --project desktop/tests/AdapterSmoke.csproj -c Release
```

For changes to files on demand, use a Windows 11 test machine with NTFS and run `dotnet run --project desktop/tests/AdapterSmoke.csproj -c Release -- --cloud-native`. This test creates temporary Windows Cloud Files registrations. [Extended checks and limits](docs/status.md) cover the large-file, database and recovery cases. Do not use personal folders or live chats in CI.

## Send a pull request

Create a branch from `main` in your fork or authorized clone. Keep unrelated changes separate. Explain what you changed, how to reproduce the result and which checks you ran. Include the impact on existing profiles, restoration and supported languages where relevant. Check `git diff --cached` before committing. Exclude build outputs and private test data.

The project uses the [Apache License 2.0](LICENSE). Keep required copyright and license notices when adding third-party code.

## Как помочь по-русски

Можно начать с проверки установки, правки инструкции или перевода. Для отчёта достаточно версии NoTFS, архитектуры, версии Windows и шагов на вымышленных файлах. Описание и обсуждение можно вести на русском. Ошибки, связанные с раскрытием данных, сообщайте [приватно](SECURITY.md). См. [руководство для Windows](docs/desktop.md) и [протоколы проверок](docs/status.md).
