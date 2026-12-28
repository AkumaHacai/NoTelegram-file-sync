//! Local job journal, source traversal and transactional restore for NoTFS.
use std::fs::{self, File};
use std::io;
use std::path::{Path, PathBuf};
use std::sync::mpsc::{self, Receiver};
use std::time::UNIX_EPOCH;

use anyhow::{Context, Result, bail, ensure};
use notify::{Config, EventKind, RecommendedWatcher, RecursiveMode, Watcher as _};

mod agent;
#[cfg(windows)]
mod cleanup;
#[cfg(windows)]
mod recovery;
pub use agent::{Agent, SessionDir};
#[cfg(windows)]
#[path = "windows.rs"]
mod os;
#[cfg(unix)]
#[path = "unix.rs"]
mod os;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Item {
    pub path: String,
    pub directory: bool,
    pub size: u64,
    pub modified_ns: Option<u64>,
}

fn validate_name(name: &str) -> Result<()> {
    ensure!(
        !name.is_empty() && !name.ends_with([' ', '.']) && name.encode_utf16().count() <= 255,
        "empty, ambiguous or oversized filename"
    );
    ensure!(
        !name
            .chars()
            .any(|c| c.is_control() || r#"<>:"/\|?*"#.contains(c)),
        "invalid filename character"
    );
    // Windows resolves device names even with an extension or a superscript digit.
    let stem = name
        .split('.')
        .next()
        .unwrap()
        .trim_end_matches(' ')
        .to_ascii_uppercase();
    let port = stem
        .strip_prefix("COM")
        .or_else(|| stem.strip_prefix("LPT"));
    ensure!(
        !matches!(
            stem.as_str(),
            "AUX" | "CON" | "PRN" | "NUL" | "CONIN$" | "CONOUT$" | "CLOCK$"
        ) && !port.is_some_and(|p| matches!(
            p,
            "0" | "1" | "2" | "3" | "4" | "5" | "6" | "7" | "8" | "9" | "¹" | "²" | "³"
        )),
        "reserved Windows device name"
    );
    Ok(())
}

pub fn validate_path(path: &str) -> Result<()> {
    ensure!(
        path.encode_utf16().count() < 32767,
        "oversized relative path"
    );
    for name in path.split('/') {
        validate_name(name)?;
    }
    Ok(())
}

fn modified(md: &fs::Metadata) -> Option<u64> {
    md.modified()
        .ok()?
        .duration_since(UNIX_EPOCH)
        .ok()?
        .as_nanos()
        .try_into()
        .ok()
}

pub fn scan(root: &Path) -> Result<Vec<Item>> {
    scan_excluding(root, &[])
}

pub fn scan_excluding(root: &Path, excluded: &[String]) -> Result<Vec<Item>> {
    for name in excluded {
        validate_path(name)?;
    }
    let base = os::Dir::open(root)?;
    let mut pending = vec![String::new()];
    let mut items = Vec::new();
    while let Some(prefix) = pending.pop() {
        let dir = base.child(Path::new(&prefix))?;
        for entry in fs::read_dir(dir.path())? {
            let entry = entry?;
            let name = entry
                .file_name()
                .into_string()
                .map_err(|_| anyhow::anyhow!("non-Unicode name"))?;
            let path = if prefix.is_empty() {
                name
            } else {
                format!("{prefix}/{name}")
            };
            validate_path(&path).with_context(|| format!("unsupported source path {path:?}"))?;
            if excluded.iter().any(|e| os::equal(e, &path)) {
                continue;
            }
            ensure!(
                items.len() < 200_000,
                "Превышен лимит 200 000 записей в снимке"
            );
            let md = entry.metadata()?;
            ensure!(!os::link(&md), "link or reparse point rejected: {path:?}");
            ensure!(
                md.is_dir() || md.is_file(),
                "unsupported file type: {path:?}"
            );
            if md.is_dir() {
                pending.push(path.clone());
            }
            items.push(Item {
                path,
                directory: md.is_dir(),
                size: if md.is_dir() { 0 } else { md.len() },
                modified_ns: if md.is_dir() { None } else { modified(&md) },
            });
        }
    }
    items.sort_unstable_by(|a, b| a.path.cmp(&b.path));
    Ok(items)
}

fn parent(path: &str) -> Result<(&Path, &str)> {
    validate_path(path)?;
    let (parent, name) = path.rsplit_once('/').unwrap_or(("", path));
    Ok((Path::new(parent), name))
}

pub fn open_source(root: &Path, item: &Item) -> Result<File> {
    ensure!(!item.directory, "expected file");
    let (parent, name) = parent(&item.path)?;
    let base = os::Dir::open(root)?;
    let file = base.child(parent)?.read(name)?;
    let md = file.metadata()?;
    ensure!(!os::link(&md) && md.is_file(), "expected a regular file");
    ensure!(
        md.len() == item.size && modified(&md) == item.modified_ns,
        "source changed since scan: {:?}",
        item.path
    );
    Ok(file)
}

pub fn available_space(path: &Path) -> Result<u64> {
    let dir = os::Dir::open(path)?;
    os::available(dir.path())
}

/// Stable across writes and same-volume renames. A path alone cannot identify
/// a directory selected before a network request or an interrupted download.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub struct FileIdentity {
    pub volume: u64,
    pub id: [u8; 16],
    pub created: u64,
}

pub fn file_identity(file: &File) -> Result<FileIdentity> {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        let info = recovery::file_id(file)?;
        ensure!(info.FileId.Identifier != [0; 16], "missing file identity");
        Ok(FileIdentity {
            volume: info.VolumeSerialNumber,
            id: info.FileId.Identifier,
            created: file.metadata()?.creation_time(),
        })
    }
    #[cfg(unix)]
    {
        use std::os::unix::fs::MetadataExt;
        let md = file.metadata()?;
        Ok(FileIdentity {
            volume: md.dev(),
            id: u128::from(md.ino()).to_le_bytes(),
            created: md
                .created()
                .ok()
                .and_then(|v| v.duration_since(UNIX_EPOCH).ok())
                .map_or(0, |v| v.as_nanos() as u64),
        })
    }
}

/// Discard one previously identified ciphertext file in the locked profile.
/// Never follow a replacement link or recursively clean a cache directory.
pub fn discard_part(
    path: &Path,
    expected: FileIdentity,
    expired_by: Option<std::time::SystemTime>,
) -> Result<()> {
    #[cfg(windows)]
    {
        recovery::discard_part(path, expected, expired_by)
    }
    #[cfg(unix)]
    {
        use std::os::unix::fs::MetadataExt;
        let md = fs::symlink_metadata(path)?;
        ensure!(
            md.is_file() && md.nlink() == 1 && file_identity(&File::open(path)?)? == expected,
            "cache identity changed"
        );
        if expired_by.is_none_or(|limit| md.modified().is_ok_and(|stamp| stamp <= limit)) {
            fs::remove_file(path)?;
        }
        Ok(())
    }
}

pub fn check_space(path: &Path, bytes: u64) -> Result<()> {
    let free = available_space(path)?;
    ensure!(
        free >= bytes,
        "Недостаточно места. Проверьте свободное место на диске с папкой и на системном диске."
    );
    Ok(())
}

/// The receiver is intentionally bounded. Every notification means "rescan",
/// including a backend overflow or error. Dropping this value stops observation.
pub struct Watcher {
    pub rx: Receiver<()>,
    _watcher: RecommendedWatcher,
}

pub fn watch(root: &Path) -> Result<Watcher> {
    let dir = os::Dir::open(root)?;
    let (tx, rx) = mpsc::sync_channel(1);
    let mut watcher = RecommendedWatcher::new(
        move |event: notify::Result<notify::Event>| {
            if !matches!(event, Ok(ref e) if matches!(e.kind, EventKind::Access(_))) {
                let _ = tx.try_send(());
            }
        },
        Config::default().with_follow_symlinks(false),
    )?;
    watcher.watch(dir.path(), RecursiveMode::Recursive)?;
    Ok(Watcher {
        rx,
        _watcher: watcher,
    })
}

/// Directory entries must be supplied before their children. Never reuse
/// pre-existing names, even if they look like another spelling of the same path.
pub struct Restore {
    // Drop directory handles before the cleanup guard, and keep the parent pinned.
    stage: os::Dir,
    cleanup: Option<tempfile::TempDir>,
    #[cfg(windows)]
    ticket: Option<recovery::Ticket>,
    dest: PathBuf,
    _parent: os::Dir,
}

impl Restore {
    /// Read the prepared files before publication, e.g. for an archive integrity check.
    pub fn staging_path(&self) -> &Path {
        self.stage.path()
    }

    pub fn new(dest: &Path) -> Result<Self> {
        #[cfg(windows)]
        cleanup::retry();
        let name = dest
            .file_name()
            .and_then(|n| n.to_str())
            .context("invalid destination")?;
        validate_name(name)?;
        let parent = os::Dir::open(dest.parent().context("missing parent")?)?;
        let dest = parent.path().join(name);
        match fs::symlink_metadata(&dest) {
            Err(e) if e.kind() == io::ErrorKind::NotFound => {}
            Err(e) => return Err(e.into()),
            Ok(_) => bail!("destination already exists"),
        }
        let cleanup = tempfile::Builder::new()
            .prefix(".tfs-restore-")
            .tempdir_in(parent.path())?;
        let stage = os::Dir::stage(cleanup.path())?;
        Ok(Self {
            stage,
            cleanup: Some(cleanup),
            #[cfg(windows)]
            ticket: None,
            dest,
            _parent: parent,
        })
    }

    /// Register the private stage before the first plaintext write. Keep
    /// recovery state under the same profile lock as the calling operation.
    pub fn tracked(dest: &Path, profile: &Path) -> Result<Self> {
        let work = Self::new(dest)?;
        #[cfg(windows)]
        {
            let mut work = work;
            work.ticket = Some(recovery::Ticket::start(profile, &work.stage, &work.dest)?);
            // From this point on, never recursively delete by pathname.
            if let Some(cleanup) = work.cleanup.take() {
                let _ = cleanup.keep();
            }
            Ok(work)
        }
        #[cfg(not(windows))]
        {
            let _ = profile;
            Ok(work)
        }
    }

    /// A failed transaction can leave plaintext waiting for an external
    /// reader. Inspect the profile without touching a stage or following links.
    pub fn cleanup_pending(profile: &Path) -> Result<bool> {
        #[cfg(windows)]
        for item in fs::read_dir(profile)? {
            if item?.file_name().to_str().is_some_and(recovery::is_ticket) {
                return Ok(true);
            }
        }
        #[cfg(unix)]
        let _ = profile;
        Ok(false)
    }

    /// Sweep only registered stages. A busy or ambiguous entry stays pending.
    pub fn recover_pending(profile: &Path) -> Result<()> {
        #[cfg(windows)]
        {
            cleanup::retry();
            recovery::recover(profile)
        }
        #[cfg(not(windows))]
        {
            let _ = profile;
            Ok(())
        }
    }

    pub fn mkdir(&self, path: &str) -> Result<()> {
        let (parent, name) = parent(path)?;
        let base = self.stage.child(parent)?;
        base.mkdir(name)?;
        #[cfg(windows)]
        if let Some(ticket) = &self.ticket {
            ticket.record(path, &os::pin(&base.path().join(name), 0)?)?;
        }
        Ok(())
    }

    pub fn create(&self, path: &str) -> Result<File> {
        let (parent, name) = parent(path)?;
        let file = self.stage.child(parent)?.create(name)?;
        #[cfg(windows)]
        if let Some(ticket) = &self.ticket {
            ticket.record(path, &file)?;
        }
        Ok(file)
    }

    pub fn commit(mut self) -> Result<()> {
        if let Err(error) = self.stage.publish(&self.dest) {
            #[cfg(windows)]
            if cleanup::defer(self) {
                return Err(error.context("Восстановление не завершено. Закройте программы, которые удерживают временные файлы. Часть данных может остаться во временной папке."));
            }
            return Err(error);
        }
        // The name is now free. Never let cleanup delete a replacement directory.
        if let Some(cleanup) = self.cleanup.take() {
            let _ = cleanup.keep();
        }
        #[cfg(windows)]
        if let Some(ticket) = self.ticket.take() {
            // A stale ticket can be retired next launch. Publication already succeeded.
            let _ = ticket.retire();
        }
        Ok(())
    }
}

#[cfg(windows)]
impl Drop for Restore {
    fn drop(&mut self) {
        if let Some(ticket) = self.ticket.take() {
            let _ = ticket.finish(self.stage.path(), self.stage.stage_handle());
        }
    }
}
