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

// Call after resolve, before enumerating, importing or writing user-selected folders.
pub(crate) fn check_folder(path: &Path) -> Result<()> {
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
                    | "program files"
                    | "program files (x86)"
                    | "program files (arm)"
                    | "programdata"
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
        // A dedicated subfolder of the user's temporary folder is allowed.
        let temp = std::env::temp_dir().canonicalize().ok();
        let under_temp = temp
            .as_ref()
            .is_some_and(|p| path.starts_with(p) && path != p);
        ensure!(
            temp.as_deref() != Some(path) && (under_temp || !parts.iter().any(|s| s == "appdata")),
            "{BLOCKED}"
        );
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
            {
                ensure!(
                    if var == "USERPROFILE" {
                        !dir.starts_with(path)
                    } else {
                        !overlaps(path, &dir)
                    },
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
