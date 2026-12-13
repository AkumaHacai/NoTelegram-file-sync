# Telegram File Sync

[English](README.md) · [Русский](README.ru.md) · [فارسی](README.fa.md)

Telegram File Sync (TFS) is a Windows file manager prototype for Telegram Saved Messages. It uses a Rust core, TDLib and a native WinUI 3 interface.

The app is designed to upload files as ordinary Telegram documents, list them, open a temporary copy and save them to a folder. The original filenames are preserved. No local archive or recovery key is needed for this workflow.

**Status:** Local tests and the desktop build pass. Telegram login and file transfers have not yet been tested against Telegram's servers. Keep an independent copy of important files.

## Build and run

You need Windows 11 x64, .NET SDK 10, Rust and MSVC build tools. The first build needs internet access to obtain dependencies, including a pinned TDLib package.

```powershell
.\desktop\build.ps1
.\desktop\out\TfsDesktop.exe
```

The output is in `desktop/out`. Copy the whole folder when moving the build.

To sign in, create your own [Telegram API ID and API hash](https://core.telegram.org/api/obtaining_api_id), enter them in the app and scan the QR code with Telegram on your phone. The app also asks for your two-step verification password if required.

The application interface is currently in Russian.

## Files and privacy

- Upload individual files with the picker or by dragging them into the window. Confirm the list before sending.
- Open supported file types as a temporary read-only copy. Save a file to a folder to edit it, then upload the edited file separately.
- Search applies to the pages already loaded. The document list does not include photos or videos sent as media messages.
- TFS currently limits each upload to 1.99 GB for a regular account or 3.99 GB for Premium. Folder uploads, automatic syncing and Explorer integration are planned.

Documents are stored in Telegram's cloud. TFS does not add encryption or compression in this mode. Telegram can access file names and contents, and the Telegram session has access to the account. Temporary files may remain after a crash.

For implementation details, see the [desktop guide](docs/desktop.md), [drive design and test plan](docs/drive.md) and [separate encrypted archive CLI](docs/archive-cli.md). These documents are currently in Russian.

## Tests

```powershell
cargo fmt --all -- --check
cargo clippy --locked --workspace --all-targets -- -D warnings
cargo test --locked --workspace --release
```

The build script also runs offline checks for the desktop window and its protocol.

## License

The TFS project is licensed under [Apache License 2.0](LICENSE). Third-party dependencies and bundled skills retain their own licenses.
