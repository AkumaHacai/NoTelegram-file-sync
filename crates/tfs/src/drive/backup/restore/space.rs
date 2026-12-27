//! Disk usage of a sequential restore. Each download briefly occupies both
//! TDLib's cache and the private copy. Publication renames the plaintext stage.
use super::*;
use tfs_agent::{FileIdentity, file_identity};

#[cfg(test)]
mod tests;

pub(super) struct Destination {
    pub path: PathBuf,
    parent: FileIdentity,
    cache: FileIdentity,
}

fn identity(path: &Path) -> Result<FileIdentity> {
    file_identity(&sync::pin(path)?)
}

impl Destination {
    pub fn select(dest: &Path, profile: &Path) -> Result<Self> {
        let path = files::selection(dest)?;
        ensure!(!path.try_exists()?, "Папка восстановления уже существует.");
        let parent = path.parent().context(INVALID)?;
        paths::check_folder(parent)?;
        Ok(Self {
            parent: identity(parent)?,
            cache: identity(profile)?,
            path,
        })
    }

    /// The desktop generates a fresh leaf on each retry. Bind cached ciphertext
    /// to the physical parent, and a particular confirmation to the full path.
    pub fn scope(&self, root: &DriveFile, catalog: &blake3::Hash) -> Result<String> {
        let id = |f: FileIdentity| (f.volume, f.id, f.created);
        let binding = serde_json::to_vec(&(
            "restore-v1",
            root.chat_id,
            root.id,
            &root.unique_id,
            catalog.as_bytes(),
            id(self.parent),
            id(self.cache),
        ))?;
        Ok(blake3::hash(&binding).to_string())
    }

    pub fn check(&self, profile: &Path) -> Result<()> {
        let now = Self::select(&self.path, profile).context(DESTINATION)?;
        ensure!(
            self.path == now.path && self.parent == now.parent && self.cache == now.cache,
            "{DESTINATION}"
        );
        Ok(())
    }

    pub fn space(&self, profile: &Path, need: Need) -> Result<Space> {
        let parent = self.path.parent().context(INVALID)?;
        let cache = Disk::read(profile, self.cache)?;
        let output = Disk::read(parent, self.parent)?;
        Ok(Space::new(cache, output, need))
    }
}

/// Additional space from this part onwards. Existing checkpoint bytes have
/// already reduced the reported free space. Do not reserve them twice.
#[derive(Clone, Copy, Default, Debug, PartialEq, Eq)]
pub(super) struct Need {
    pub transfer: u64,
    pub cache: u64,
    pub output: u64,
    pub combined: u64,
}

impl Need {
    // At a part boundary we first need two copies of the encrypted part,
    // then one encrypted copy plus its decoded output and the remaining peak.
    fn prepend(self, download: u64, plain: u64) -> Result<Self> {
        let add = |a: u64, b: u64| a.checked_add(b).context(INVALID);
        let transient = add(download, download)?;
        Ok(Self {
            transfer: add(download, self.transfer)?,
            cache: transient.max(add(download, self.cache)?),
            output: add(plain, self.output)?,
            combined: transient.max(add(download, add(plain, self.combined)?)?),
        })
    }

    pub fn after_download(self, next: Self) -> Result<Self> {
        // The current encrypted volume is already allocated. TDLib may have
        // kept its own copy. Measure actual free space before decoding.
        next.prepend(0, self.output.checked_sub(next.output).context(INVALID)?)
    }

    pub fn schedule(catalog: &Catalog, cached: &[bool], skip: bool) -> Result<Vec<Self>> {
        ensure!(cached.len() == catalog.parts.len(), "{INVALID}");
        let mut plan = vec![Self::default(); cached.len() + 1];
        let mut index = 0;
        let mut left = 0;
        for entry in &catalog.entries {
            let include = !skip || !restricted_path(&entry.path);
            for (record, block) in entry.blocks.iter().enumerate() {
                if left == 0 {
                    left = catalog.parts[index].size;
                    index += 1;
                }
                left -= u64::from(block.stored);
                if include {
                    plan[index - 1].output += entry.block_size(record);
                }
            }
        }
        for i in (0..cached.len()).rev() {
            let download = if cached[i] { 0 } else { catalog.parts[i].size };
            plan[i] = plan[i + 1].prepend(download, plan[i].output)?;
        }
        Ok(plan)
    }
}

struct Disk {
    volume: u64,
    name: String,
    free: u64,
}

impl Disk {
    fn read(path: &Path, id: FileIdentity) -> Result<Self> {
        #[cfg(windows)]
        let name = {
            use std::path::{Component, Prefix};
            match path.components().next() {
                Some(Component::Prefix(p)) => match p.kind() {
                    Prefix::Disk(disk) | Prefix::VerbatimDisk(disk) => {
                        format!("{}:", char::from(disk))
                    }
                    _ => anyhow::bail!(DESTINATION),
                },
                _ => anyhow::bail!(DESTINATION),
            }
        };
        #[cfg(unix)]
        let name = format!("dev-{}", id.volume);
        Ok(Self {
            volume: id.volume,
            name,
            free: tfs_agent::available_space(path)?,
        })
    }
}

#[derive(Serialize, Debug)]
pub(super) struct Usage {
    role: &'static str,
    disk: String,
    required: u64,
    available: u64,
    shortfall: u64,
}

#[derive(Serialize, Debug)]
pub(super) struct Space {
    pub ready: bool,
    pub disks: Vec<Usage>,
}

impl Space {
    fn new(cache: Disk, output: Disk, need: Need) -> Self {
        let usage = |role, disk: Disk, required: u64| Usage {
            role,
            disk: disk.name,
            required,
            available: disk.free,
            shortfall: required.saturating_sub(disk.free),
        };
        let disks = if cache.volume == output.volume {
            let free = cache.free.min(output.free);
            vec![usage("both", Disk { free, ..output }, need.combined)]
        } else {
            vec![
                usage("cache", cache, need.cache),
                usage("output", output, need.output),
            ]
        };
        Self {
            ready: disks.iter().all(|d| d.shortfall == 0),
            disks,
        }
    }

    pub fn require(self) -> Result<()> {
        if self.ready {
            return Ok(());
        }
        Err(anyhow::Error::new(Insufficient(self)))
    }
}

#[derive(Debug)]
pub(in crate::drive) struct Insufficient(pub(super) Space);
impl std::fmt::Display for Insufficient {
    fn fmt(&self, out: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        out.write_str(SPACE)
    }
}
impl std::error::Error for Insufficient {}
