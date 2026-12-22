use crate::{Cli, Command};
use anyhow::{Context, Result, ensure};
use std::{
    fs,
    path::{Path, PathBuf},
};

/// Resolve existing parents even for not-yet-created output directories.
pub(crate) fn resolve(path: &Path) -> Result<PathBuf> {
    let path = std::path::absolute(path)?;
    // Avoid following a junction (including a dangling one) before the scanner
    // can reject it. Check the original spelling, not just the canonical path.
    #[cfg(windows)]
    ensure!(
        matches!(path.components().next(),Some(std::path::Component::Prefix(p))
        if matches!(p.kind(),std::path::Prefix::Disk(_) | std::path::Prefix::VerbatimDisk(_))),
        "Требуется путь на локальном диске"
    );
    let mut existing = true;
    for ancestor in path.ancestors() {
        match fs::symlink_metadata(ancestor) {
            Ok(meta) => {
                #[cfg(windows)]
                let link = std::os::windows::fs::MetadataExt::file_attributes(&meta) & 0x400 != 0;
                #[cfg(not(windows))]
                let link = meta.is_symlink();
                ensure!(!link, "Ссылки и точки повторного анализа не поддерживаются");
            }
            Err(error) if error.kind() == std::io::ErrorKind::NotFound && ancestor == path => {
                existing = false
            }
            Err(error) => return Err(error).context("Проверьте родительскую папку"),
        }
    }
    if existing {
        return Ok(fs::canonicalize(path)?);
    }
    let base = path
        .parent()
        .context("Укажите родительскую папку")?
        .canonicalize()
        .context("Родительская папка должна существовать")?;
    let name = path.file_name().context("Требуется имя")?;
    #[cfg(windows)]
    tfs_agent::validate_path(name.to_str().context("Некорректное имя")?)?;
    Ok(base.join(name))
}

pub(crate) fn overlaps(a: &Path, b: &Path) -> bool {
    #[cfg(windows)]
    let (a, b) = (
        PathBuf::from(a.to_string_lossy().to_uppercase()),
        PathBuf::from(b.to_string_lossy().to_uppercase()),
    );
    a.starts_with(b.as_os_str()) || b.starts_with(a.as_os_str())
}

// Keep writes, restores, keys, cloud roots and unattended CLI commands strict.
pub(crate) fn check_folder(path: &Path) -> Result<()> {
    check_access(path, false)
}

// Only for a read-only source after resolution and explicit desktop consent.
pub(crate) fn check_source(path: &Path) -> Result<()> {
    check_access(path, true)
}

fn check_access(path: &Path, allow_application: bool) -> Result<()> {
    #[cfg(not(windows))]
    let _ = allow_application;
    const BLOCKED: &str = "Выберите отдельную папку с документами. Корни дисков, системные папки и профили приложений недоступны.";
    ensure!(path.parent().is_some(), "{BLOCKED}");
    for ancestor in path.ancestors().filter_map(Path::file_name) {
        let name = ancestor.to_string_lossy().to_ascii_lowercase();
        ensure!(
            !matches!(
                name.as_str(),
                ".ssh"
                    | ".gnupg"
                    | ".aws"
                    | ".azure"
                    | ".git"
                    | ".env"
                    | ".config"
                    | ".codex"
                    | "tdata"
                    | "tdlib-prod"
                    | "tdlib-test"
                    | "tfs-agent"
                    | "tfs-desktop"
                    | "tfs-telegram"
                    | "tfs-telegram-test"
                    | ".kube"
                    | ".password-store"
            ),
            "{BLOCKED}"
        );
    }
    #[cfg(windows)]
    {
        let parts: Vec<_> = path
            .components()
            .filter_map(|c| match c {
                std::path::Component::Normal(s) => Some(s.to_string_lossy().to_ascii_lowercase()),
                _ => None,
            })
            .collect();
        let first = parts.first().context(BLOCKED)?.as_str();
        ensure!(
            !matches!(
                first,
                "windows"
                    | "windows.old"
                    | "$windows.~bt"
                    | "$windows.~ws"
                    | "$winreagent"
                    | "config.msi"
                    | "perflogs"
                    | "boot"
                    | "efi"
                    | "recovery"
                    | "$recycle.bin"
                    | "system volume information"
                    | "documents and settings"
            ) && (first != "users" || parts.len() > 2 && parts[1] != "default"),
            "{BLOCKED}"
        );
        if matches!(
            first,
            "program files" | "program files (x86)" | "program files (arm)" | "programdata"
        ) {
            ensure!(allow_application && parts.len() > 1, "{BLOCKED}");
        }
        // A dedicated subfolder of the user's temporary folder is allowed.
        let temp = std::env::temp_dir().canonicalize().ok();
        let under_temp = temp
            .as_ref()
            .is_some_and(|p| path.starts_with(p) && path != p);
        ensure!(temp.as_deref() != Some(path), "{BLOCKED}");
        if !under_temp && let Some(data) = parts.iter().rposition(|s| s == "appdata") {
            let below = &parts[data + 1..];
            ensure!(
                allow_application
                    && !below.is_empty()
                    && !(below.len() == 1
                        && matches!(below[0].as_str(), "roaming" | "local" | "locallow")),
                "{BLOCKED}"
            );
        }
        for var in [
            "SystemRoot",
            "ProgramFiles",
            "ProgramFiles(x86)",
            "ProgramW6432",
            "PROGRAMDATA",
            "APPDATA",
            "LOCALAPPDATA",
            "USERPROFILE",
        ] {
            if var == "LOCALAPPDATA" && under_temp {
                continue;
            }
            if let Some(dir) =
                std::env::var_os(var).and_then(|p| PathBuf::from(p).canonicalize().ok())
                && overlaps(path, &dir)
            {
                // A parent of a protected directory cannot be selected as
                // a shortcut to backing up an entire profile or system tree.
                let child = path.components().count() > dir.components().count();
                ensure!(
                    child && (var == "USERPROFILE" || allow_application && var != "SystemRoot"),
                    "{BLOCKED}"
                );
            }
        }
    }
    Ok(())
}

pub fn prepare(cli: &mut Cli) -> Result<PathBuf> {
    let state = match &cli.state {
        Some(path) => path.clone(),
        None => PathBuf::from(
            std::env::var_os(if cfg!(windows) {
                "LOCALAPPDATA"
            } else {
                "HOME"
            })
            .context("Задайте --state")?,
        )
        .join("TFS-agent"),
    };
    cli.repo = resolve(&cli.repo)?;
    cli.key = resolve(&cli.key)?;
    let state = resolve(&state)?;
    let mut paths = vec![&cli.repo, &cli.key, &state];
    match &mut cli.command {
        Command::Backup(src) | Command::Watch(src) => {
            src.source = resolve(&src.source)?;
            check_folder(&src.source)?;
            ensure!(src.source.is_dir(), "Источник должен быть папкой");
            paths.push(&src.source);
            for path in &src.excluded {
                tfs_agent::validate_path(path)?;
            }
        }
        Command::Restore { dest, only, .. } => {
            *dest = resolve(dest)?;
            check_folder(dest)?;
            ensure!(
                !dest.try_exists()?,
                "Для восстановления укажите новую папку"
            );
            paths.push(dest);
            if let Some(path) = only {
                tfs_agent::validate_path(path)?;
            }
        }
        _ => {}
    }
    for (i, p) in paths.iter().enumerate() {
        crate::telegram::exclude_sessions(p)?;
        ensure!(
            !paths[..i].iter().any(|q| overlaps(p, q)),
            "Архив, ключ, журнал и папка данных должны находиться по отдельным непересекающимся путям"
        );
    }
    Ok(state)
}

#[cfg(windows)]
#[test]
fn application_sources_never_grant_write_access() -> Result<()> {
    let drive = Path::new(r"C:\");
    for name in [
        r"Program Files\Image-Line\FL Studio 21\Data\Patches\Packs",
        r"pRoGrAm FiLeS (X86)\Vendor\Library",
        r"Program Files (Arm)\Samples",
        r"ProgramData\Vendor\Presets",
        r"Users\Alice\AppData\Roaming\Vendor\Presets",
        r"Users\Alice\AppData\LocalLow\Vendor\Samples",
    ] {
        let path = drive.join(name);
        check_source(&path)?;
        assert!(check_folder(&path).is_err(), "{name}");
    }
    for name in [
        "",
        "Windows",
        r"Windows\System32",
        "Program Files",
        "ProgramData",
        "Users",
        r"Users\Alice",
        r"Users\Alice\AppData\Roaming",
        r"Users\Alice\AppData\Local",
        r"Program Files\App\.ssh\private",
        r"ProgramData\Vendor\tdata",
        r"Users\Alice\AppData\Local\TFS-Desktop\internal",
        r"Boot\BCD",
    ] {
        assert!(check_source(&drive.join(name)).is_err(), "{name}");
    }
    check_folder(&drive.join("Samples"))?;
    check_source(&drive.join(r"Users\Alice\Documents\Packs"))?;
    Ok(())
}

#[test]
fn disjoint_siblings() {
    assert!(overlaps(Path::new("x/y"), Path::new("x")));
    assert!(!overlaps(Path::new("x"), Path::new("xy")));
}

#[cfg(windows)]
#[test]
fn selected_folders_exclude_system_and_profile_roots() -> Result<()> {
    let windows = PathBuf::from(std::env::var_os("SystemRoot").unwrap()).canonicalize()?;
    let drive = windows.ancestors().last().unwrap();
    for folder in [
        drive.to_owned(),
        windows.clone(),
        windows.join("System32"),
        drive.join(r"pRoGrAm FiLeS\app"),
        drive.join(r"Users\Alice"),
        drive.join(r"Users\Alice\AppData\Roaming"),
        drive.join(r"Recovery\tools"),
        drive.join(r"work\.ssh\private"),
        drive.join(r"$Recycle.Bin\files"),
        std::env::temp_dir().canonicalize()?,
    ] {
        assert!(check_folder(&folder).is_err(), "{}", folder.display());
    }
    let temp = tempfile::tempdir()?;
    check_folder(&resolve(temp.path())?)?;
    check_folder(&drive.join(r"Users\Alice\Documents"))?;
    check_folder(&drive.join(r"Windows 11\Documents"))?;
    check_folder(&drive.join(r"Program Files Backup"))?;
    Ok(())
}
