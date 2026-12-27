//! The checkpoint is the encrypted volume itself. No plaintext paths, keys or
//! passwords are needed to resume. Only a fully decoded volume is promoted
//! from the disposable upload/download scratch into the locked profile.
use super::*;
use crate::drive::cloud::single_link;
use tfs_agent::{FileIdentity, file_identity};

const PREFIX: &str = "restore-part-";

struct Receipt {
    path: PathBuf,
    id: FileIdentity,
}

impl Receipt {
    fn open(&self, size: u64) -> Result<File> {
        let handle = files::guard(&self.path)?;
        let md = handle.metadata()?;
        ensure!(
            !sync::unsafe_meta(&md)
                && md.len() == size
                && single_link(&handle)?
                && file_identity(&handle)? == self.id,
            "{CACHE_CHANGED}"
        );
        Ok(handle)
    }

    fn remove(&self) -> Result<()> {
        tfs_agent::discard_part(&self.path, self.id)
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
            let handle = files::guard(&path)?;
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
            let mut reader = slot
                .as_ref()
                .and_then(|saved| saved.open(part.size).ok())
                .map(BufReader::new);
            let mut left = part.size;
            while left > 0 {
                checkpoint()?;
                let (block, n) = records.next().context(INVALID)?;
                left = left.checked_sub(u64::from(block.stored)).context(INVALID)?;
                if let Some(input) = &mut reader
                    && read_block(input, codec, block, n, &mut buf).is_err()
                {
                    reader = None;
                }
            }
            if reader.is_none()
                && let Some(bad) = slot.take()
            {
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
        self.parts[index]
            .as_ref()
            .map(|r| r.open(size))
            .transpose()
            .context(CACHE_CHANGED)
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
        ensure!(
            file_identity(&files::guard(&target)?)? == id,
            "{CACHE_CHANGED}"
        );
        self.parts[index] = Some(Receipt { path: target, id });
        Ok(())
    }

    pub fn retire(self) -> Progress {
        let mut pending = Progress::default();
        for saved in self.parts.into_iter().flatten() {
            if saved.remove().is_err() {
                pending.parts += 1;
                pending.bytes += fs::symlink_metadata(&saved.path).map_or(0, |md| md.len());
            }
        }
        pending
    }
}
