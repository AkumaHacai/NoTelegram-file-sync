//! The checkpoint is the encrypted volume itself. No plaintext paths, keys or
//! passwords are needed to resume. Only a fully decoded volume is promoted
//! from the disposable upload/download scratch into the locked profile.
use super::*;
use crate::drive::cloud::single_link;
use std::time::{Duration, SystemTime};
use tfs_agent::{FileIdentity, file_identity};

const PREFIX: &str = "restore-part-";
const RETENTION: Duration = Duration::from_secs(7 * 24 * 60 * 60);

/// Best effort, under the exclusive profile lock. A busy or ambiguous file
/// stays in place. Never descend into subdirectories or open a remote part.
pub(in crate::drive) fn cleanup_cache(profile: &Path) {
    let Some(limit) = SystemTime::now().checked_sub(RETENTION) else {
        return;
    };
    let Ok(items) = fs::read_dir(profile) else {
        return;
    };
    for item in items.flatten() {
        let filename = item.file_name();
        let Some(label) = filename.to_str() else {
            continue;
        };
        let Some((scope, rest)) = label.strip_prefix(PREFIX).and_then(|s| s.split_once('-')) else {
            continue;
        };
        if scope.len() != 64
            || !scope
                .bytes()
                .all(|c| matches!(c, b'0'..=b'9' | b'a'..=b'f'))
        {
            continue;
        }
        let Some(index) = rest
            .split_once('-')
            .and_then(|(i, _)| i.parse::<usize>().ok())
            .filter(|&i| i < MAX_CATALOG)
        else {
            continue;
        };
        let Ok(md) = item.metadata() else { continue };
        if !md.is_file() || sync::unsafe_meta(&md) || !md.modified().is_ok_and(|t| t <= limit) {
            continue;
        }
        let path = item.path();
        let Ok(file) = guard_part(&path) else {
            continue;
        };
        let Ok(id) = file_identity(&file) else {
            continue;
        };
        if label == name(&format!("{PREFIX}{scope}-"), index, id)
            && single_link(&file).unwrap_or(false)
        {
            drop(file);
            let _ = tfs_agent::discard_part(&path, id, Some(limit));
        }
    }
}

// Keep the read lock for the entire check. A sharing violation (including
// a byte-range lock) says nothing about the integrity of the ciphertext.
fn guard_part(path: &Path) -> Result<File> {
    let (_, file) = files::available(files::guard(path).map(|file| ((), file)))?
        .context("Файл занят другой программой")?;
    Ok(file)
}

struct Receipt {
    path: PathBuf,
    id: FileIdentity,
}

impl Receipt {
    fn open(&self) -> Result<File> {
        let handle = guard_part(&self.path)?;
        let md = handle.metadata()?;
        ensure!(
            !sync::unsafe_meta(&md) && single_link(&handle)? && file_identity(&handle)? == self.id,
            "{CACHE_CHANGED}"
        );
        Ok(handle)
    }

    // Only the last write timestamp tracks use. Keep the read guard until
    // the update completes and never request permission to write content.
    fn renew(&self, guard: &File) -> Result<()> {
        #[cfg(windows)]
        let attributes = {
            use std::os::windows::fs::OpenOptionsExt;
            use windows_sys::Win32::Storage::FileSystem::*;
            let file = File::options()
                .access_mode(FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES)
                .share_mode(FILE_SHARE_READ)
                .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
                .open(&self.path)?;
            ensure!(
                file_identity(&file)? == self.id && single_link(&file)?,
                "{CACHE_CHANGED}"
            );
            file
        };
        #[cfg(not(windows))]
        let attributes = guard;
        ensure!(file_identity(guard)? == self.id, "{CACHE_CHANGED}");
        attributes.set_modified(SystemTime::now())?;
        Ok(())
    }

    fn remove(&self) -> Result<()> {
        match tfs_agent::discard_part(&self.path, self.id, None) {
            Err(error)
                if error
                    .downcast_ref::<std::io::Error>()
                    .is_some_and(|e| e.kind() == std::io::ErrorKind::NotFound) =>
            {
                Ok(())
            }
            result => result,
        }
    }
}

pub(super) struct Cache {
    prefix: String,
    parts: Vec<Option<Receipt>>,
    stale: Vec<Receipt>,
}

fn name(prefix: &str, index: usize, id: FileIdentity) -> String {
    let mut tag = blake3::Hasher::new();
    tag.update(&id.volume.to_le_bytes())
        .update(&id.id)
        .update(&id.created.to_le_bytes());
    format!("{prefix}{index}-{}.part", tag.finalize().to_hex())
}

impl Cache {
    pub fn inspect(
        profile: &Path,
        scope: &str,
        catalog: &Catalog,
        codec: &BackupCodec,
    ) -> Result<Self> {
        let prefix = format!("{PREFIX}{scope}-");
        let mut cache = Self {
            prefix,
            parts: (0..catalog.parts.len()).map(|_| None).collect(),
            stale: Vec::new(),
        };
        // A filename is a lookup hint, never a proof of valid contents.
        for item in fs::read_dir(profile)? {
            checkpoint()?;
            let item = item?;
            let filename = item.file_name();
            let Some(label) = filename.to_str() else {
                continue;
            };
            let Some(index) = label
                .strip_prefix(&cache.prefix)
                .and_then(|s| s.split_once('-'))
                .and_then(|(i, _)| i.parse::<usize>().ok())
                .filter(|&i| i < cache.parts.len())
            else {
                continue;
            };
            let path = item.path();
            let md = fs::symlink_metadata(&path)?;
            if !md.is_file() || sync::unsafe_meta(&md) {
                continue;
            }
            let handle = guard_part(&path)?;
            let id = file_identity(&handle)?;
            if label != name(&cache.prefix, index, id) || !single_link(&handle)? {
                continue;
            }
            ensure!(cache.parts[index].is_none(), "{CACHE_CHANGED}");
            cache.parts[index] = Some(Receipt { path, id });
        }
        if cache.parts.iter().any(Option::is_some) {
            cache.recheck(catalog, codec)?;
        }
        Ok(cache)
    }

    fn recheck(&mut self, catalog: &Catalog, codec: &BackupCodec) -> Result<()> {
        let mut records = catalog.entries.iter().flat_map(|entry| {
            entry
                .blocks
                .iter()
                .enumerate()
                .map(|(i, block)| (block, entry.block_size(i)))
        });
        let mut buf = Vec::new();
        for (i, part) in catalog.parts.iter().enumerate() {
            let slot = &mut self.parts[i];
            let mut reader = match slot {
                Some(saved) => {
                    let handle = saved.open()?;
                    (handle.metadata()?.len() == part.size).then(|| BufReader::new(handle))
                }
                None => None,
            };
            let mut left = part.size;
            while left > 0 {
                checkpoint()?;
                let (block, n) = records.next().context(INVALID)?;
                left = left.checked_sub(u64::from(block.stored)).context(INVALID)?;
                if let Some(input) = &mut reader
                    && let Err(error) = read_block(input, codec, block, n, &mut buf)
                {
                    // Retry a failed read without discarding a verified volume.
                    if error.is::<std::io::Error>() {
                        return Err(error.context(CACHE_CHANGED));
                    }
                    reader = None;
                }
            }
            if let Some(input) = reader {
                // Only renew after authenticating the entire volume.
                slot.as_ref().context(INVALID)?.renew(input.get_ref())?;
            } else if let Some(bad) = slot.take() {
                self.stale.push(bad);
            }
        }
        Ok(())
    }

    pub fn present(&self) -> Vec<bool> {
        self.parts.iter().map(Option::is_some).collect()
    }

    pub fn progress(&self, catalog: &Catalog) -> Progress {
        let mut result = Progress::default();
        for (part, receipt) in catalog.parts.iter().zip(&self.parts) {
            if receipt.is_some() {
                result.parts += 1;
                result.bytes += part.size;
            }
        }
        result
    }

    pub fn open(&self, index: usize, size: u64) -> Result<Option<File>> {
        let Some(receipt) = &self.parts[index] else {
            return Ok(None);
        };
        let handle = receipt.open()?;
        ensure!(handle.metadata()?.len() == size, "{CACHE_CHANGED}");
        Ok(Some(handle))
    }

    pub fn discard_invalid(&mut self) -> Result<()> {
        for receipt in self.stale.drain(..) {
            receipt.remove().context(CACHE_CHANGED)?;
        }
        Ok(())
    }

    pub fn save(&mut self, profile: &Path, index: usize, path: &Path, handle: File) -> Result<()> {
        ensure!(single_link(&handle)?, "{CACHE_CHANGED}");
        handle.sync_all().context(SPACE)?;
        let id = file_identity(&handle)?;
        // tempfile publishes with MoveFileExW. Pass extended Windows paths
        // even when SessionDir was opened with a short, ordinary spelling.
        let path = path.canonicalize()?;
        let target = profile.canonicalize()?.join(name(&self.prefix, index, id));
        drop(handle);
        tempfile::TempPath::try_from_path(path)?
            .persist_noclobber(&target)
            .map_err(|e| e.error)
            .context(CACHE_CHANGED)?;
        let receipt = Receipt { path: target, id };
        receipt.renew(&receipt.open()?)?;
        self.parts[index] = Some(receipt);
        Ok(())
    }

    pub fn retire(self, catalog: &Catalog) -> Progress {
        let mut pending = Progress::default();
        for (part, receipt) in catalog.parts.iter().zip(self.parts) {
            if let Some(saved) = receipt
                && saved.remove().is_err()
            {
                pending.parts += 1;
                // Never use the size of a possibly unrelated replacement.
                pending.bytes += part.size;
            }
        }
        pending
    }
}
