//! A stable upload source. The live handle never crosses a Telegram request.
use super::{digest, timestamp, unsafe_meta};
use anyhow::{Context, Result, ensure};
use std::fs::{self, File, Metadata};
use std::io::{Read, Seek, Write};
use std::path::{Path, PathBuf};

pub(super) struct Upload {
    pub path: PathBuf,
    _dir: Option<Scratch>,
    _guard: Option<File>,
}

pub(super) struct Capture {
    pub meta: Metadata,
    pub hash: String,
    pub upload: Option<Upload>,
    pub(super) stamp: Option<(u32, u64, i64)>,
}

#[cfg(windows)]
pub(super) fn stamp(file: &File) -> Option<(u32, u64, i64)> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::{
        BY_HANDLE_FILE_INFORMATION, FILE_BASIC_INFO, FileBasicInfo, GetFileInformationByHandle,
        GetFileInformationByHandleEx,
    };
    let mut id = BY_HANDLE_FILE_INFORMATION::default();
    let mut info = FILE_BASIC_INFO::default();
    // SAFETY: both output buffers have the documented size and the file owns the live handle.
    unsafe {
        if GetFileInformationByHandle(file.as_raw_handle(), &mut id) == 0
            || GetFileInformationByHandleEx(
                file.as_raw_handle(),
                FileBasicInfo,
                (&raw mut info).cast(),
                std::mem::size_of_val(&info) as u32,
            ) == 0
            || info.ChangeTime <= 0
        {
            return None;
        }
    }
    Some((
        id.dwVolumeSerialNumber,
        (u64::from(id.nFileIndexHigh) << 32) | u64::from(id.nFileIndexLow),
        info.ChangeTime,
    ))
}
#[cfg(not(windows))]
pub(super) fn stamp(_: &File) -> Option<(u32, u64, i64)> {
    None
}

pub(super) fn same_source(file: &Path, capture: &Capture, expected: &str) -> Result<bool> {
    let Some((_, guard)) =
        super::files::available(super::files::checked_source(file).map(|f| ((), f)))?
    else {
        return Ok(false);
    };
    let meta = guard.metadata()?;
    if unsafe_meta(&meta)
        || !super::super::cloud::single_link(&guard)?
        || capture.meta.len() != meta.len()
        || timestamp(&meta) != timestamp(&capture.meta)
    {
        return Ok(false);
    }
    // NTFS change time also changes on a same-size save followed by a timestamp reset.
    if let Some(previous) = capture.stamp
        && let Some(current) = stamp(&guard)
    {
        return Ok(previous == current);
    }
    Ok(digest(guard)? == expected)
}

#[derive(Debug)]
pub(super) struct Space;
impl std::fmt::Display for Space {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("Недостаточно места для временной копии.")
    }
}

// None means no publication is allowed. Some("") denotes a new file.
pub(super) fn capture(
    file: &Path,
    mut source: File,
    profile: &Path,
    base: Option<&str>,
    changed: bool,
    limit: u64,
    buffer: &mut Vec<u8>,
) -> Result<Capture> {
    let meta = source.metadata()?;
    ensure!(
        !unsafe_meta(&meta)
            && meta.is_file()
            && meta.len() <= limit
            && super::super::cloud::single_link(&source)?,
        "Недопустимый файл"
    );
    let stamp = stamp(&source);
    let known = if base.is_none() || (!changed && base != Some("")) {
        Some(digest(source.try_clone()?)?)
    } else {
        None
    };
    if base.is_none() || base == known.as_deref() {
        return Ok(Capture {
            meta,
            hash: known.context("Нет контрольной суммы")?,
            upload: None,
            stamp,
        });
    }
    // One staged version at a time. Multipart transport also needs scratch space for a single part.
    let part_limit = (limit / 4096).max(tfs_telegram::FREE_LIMIT);
    let extra = if meta.len() > part_limit {
        part_limit
    } else {
        0
    };
    tfs_agent::check_space(profile, meta.len().saturating_add(extra)).context(Space)?;
    let dir = scratch(profile)?;
    let path = dir
        .path()
        .join(file.file_name().context("Нет имени файла")?);
    let mut out = File::create_new(&path)?;
    source.rewind()?;
    if buffer.is_empty() {
        buffer.resize(256 * 1024, 0);
    }
    let mut hash = blake3::Hasher::new();
    loop {
        tfs_telegram::transfer::check()?;
        let n = source.read(buffer)?;
        if n == 0 {
            break;
        }
        hash.update(&buffer[..n]);
        out.write_all(&buffer[..n])?;
    }
    ensure!(
        hash.count() == meta.len()
            && source.metadata()?.len() == meta.len()
            && stamp == self::stamp(&source),
        "Файл изменился при чтении"
    );
    let hash = hash.finalize().to_string();
    ensure!(
        known.is_none_or(|old| old == hash),
        "Файл изменился при чтении"
    );
    drop(out);
    Ok(Capture {
        meta,
        upload: (base != Some(&hash)).then_some(Upload {
            path,
            _dir: Some(dir),
            _guard: None,
        }),
        hash,
        stamp,
    })
}

const PREFIX: &str = "sync-stage-";
const BACKUP_PREFIX: &str = "backup-stage-";
pub(super) const MARKER: &str = ".notfs-stage";

pub(in crate::drive) struct Scratch {
    path: PathBuf,
    pin: Option<File>,
}

impl Scratch {
    pub(in crate::drive) fn path(&self) -> &Path {
        &self.path
    }

    pub(super) fn close(mut self) -> Result<()> {
        self.remove()
    }

    fn remove(&mut self) -> Result<()> {
        if let Some(pin) = self.pin.take() {
            remove_marked(&self.path, pin)?;
        }
        Ok(())
    }

    #[cfg(test)]
    pub(super) fn keep(mut self) -> PathBuf {
        self.pin.take();
        std::mem::take(&mut self.path)
    }
}

impl Drop for Scratch {
    fn drop(&mut self) {
        let _ = self.remove();
    }
}

pub(super) fn scratch(profile: &Path) -> Result<Scratch> {
    create_scratch(profile, PREFIX)
}

pub(in crate::drive) fn backup_scratch(profile: &Path) -> Result<Scratch> {
    // Backup requests are serialized under the session lock. A scanner can
    // outlive the previous request and leave its original upload path visible
    // to TDLib. Never sweep live sync/VSS stages, or trust that path as a read.
    let _ = cleanup_prefixes(profile, &[BACKUP_PREFIX]);
    create_scratch(profile, BACKUP_PREFIX)
}

fn create_scratch(profile: &Path, prefix: &str) -> Result<Scratch> {
    let dir = tempfile::Builder::new()
        .prefix(prefix)
        .rand_bytes(24)
        .tempdir_in(profile)?;
    let token = dir
        .path()
        .file_name()
        .and_then(|n| n.to_str())
        .context("Временная папка недоступна")?;
    File::create_new(dir.path().join(MARKER))?.write_all(token.as_bytes())?;
    let pin = super::pin(dir.path())?;
    Ok(Scratch {
        path: dir.keep(),
        pin: Some(pin),
    })
}

// Keep the ownership marker until the very last file is gone. An antivirus
// scanner can still have a handle open after the transfer has completed.
fn remove_marked(path: &Path, pin: File) -> Result<()> {
    for entry in fs::read_dir(path)? {
        let entry = entry?;
        if entry.file_name() == MARKER {
            continue;
        }
        if entry.file_type()?.is_dir() {
            fs::remove_dir_all(entry.path())?;
        } else {
            fs::remove_file(entry.path())?;
        }
    }
    fs::remove_file(path.join(MARKER))?;
    drop(pin);
    fs::remove_dir(path)?;
    Ok(())
}

// Called only after taking the exclusive SessionDir lock. Never follow a
// redirected directory or remove an unrelated entry with a similar name.
pub(crate) fn cleanup(profile: &Path) -> Result<()> {
    cleanup_prefixes(profile, &[PREFIX, BACKUP_PREFIX])
}

fn cleanup_prefixes(profile: &Path, prefixes: &[&str]) -> Result<()> {
    let mut pending = false;
    for entry in fs::read_dir(profile)? {
        let entry = entry?;
        let name = entry.file_name();
        let Some(token) = name.to_str() else { continue };
        if !prefixes.iter().any(|prefix| {
            token
                .strip_prefix(*prefix)
                .is_some_and(|s| s.len() == 24 && s.bytes().all(|c| c.is_ascii_alphanumeric()))
        }) {
            continue;
        }
        let path = entry.path();
        let Ok(pin) = super::pin(&path) else { continue };
        let marker = path.join(MARKER);
        if !fs::symlink_metadata(&marker)
            .is_ok_and(|m| m.is_file() && !unsafe_meta(&m) && m.len() == token.len() as u64)
            || fs::read(marker).ok().as_deref() != Some(token.as_bytes())
        {
            continue;
        }
        pending |= remove_marked(&path, pin).is_err();
    }
    ensure!(!pending, "Не удалось удалить временную копию.");
    Ok(())
}

// The selected VSS bytes are already private and stable. Keep their guard
// during upload instead of staging a second copy of this version.
pub(super) fn prepared(
    path: &Path,
    source: File,
    base: Option<&str>,
    limit: u64,
) -> Result<Capture> {
    let meta = source.metadata()?;
    ensure!(
        !unsafe_meta(&meta)
            && meta.is_file()
            && meta.len() <= limit
            && super::super::cloud::single_link(&source)?,
        "Недопустимый файл"
    );
    let hash = digest(source.try_clone()?)?;
    let upload = base.filter(|v| *v != hash).map(|_| Upload {
        path: path.to_owned(),
        _dir: None,
        _guard: Some(source),
    });
    Ok(Capture {
        meta,
        hash,
        upload,
        stamp: None,
    })
}
