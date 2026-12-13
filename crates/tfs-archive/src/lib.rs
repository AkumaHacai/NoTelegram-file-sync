//! Portable local TFS archive. The caller serializes writers and validates restore paths.
mod crypto;
#[cfg(windows)]
mod windows_key;

use std::fs::{self, File};
use std::io::{BufWriter, Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};

use anyhow::{Context, Result, bail, ensure};
use crypto::{Keys, OVERHEAD, Object, RecoveryKey, generate_key};
use serde::{Deserialize, Serialize};
use tempfile::NamedTempFile;

pub const BLOCK_SIZE: usize = 4 * 1024 * 1024;
const MAX_VOLUME: u64 = 256 * 1024 * 1024;
const MAX_MANIFEST: usize = 64 * 1024 * 1024;
const RECORD_OVERHEAD: u64 = OVERHEAD as u64 + 1; // encrypted codec byte
const RAW: u8 = 0;
const ZSTD: u8 = 1;

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Manifest {
    pub entries: Vec<Entry>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Entry {
    pub path: String,
    pub directory: bool,
    pub size: u64,
    pub hash: String,
    pub modified_ns: Option<u64>,
    pub blocks: Vec<BlockRef>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct BlockRef {
    pub hash: String,
    pub len: u64,
    pub volume: String,
    pub offset: u64,
    pub stored_len: u64,
}

fn hex(value: &str, len: usize) -> bool {
    value.len() == len
        && value
            .bytes()
            .all(|b| b.is_ascii_digit() || matches!(b, b'a'..=b'f'))
}

impl BlockRef {
    fn validate(&self) -> Result<()> {
        ensure!(
            hex(&self.volume, 32) && hex(&self.hash, 64),
            "неверный ID тома или хеш"
        );
        ensure!(
            (1..=BLOCK_SIZE as u64).contains(&self.len),
            "недопустимый размер блока"
        );
        ensure!(
            self.stored_len > RECORD_OVERHEAD
                && self.stored_len <= self.len + RECORD_OVERHEAD
                && self.offset <= MAX_VOLUME - self.stored_len,
            "недопустимые границы записи"
        );
        Ok(())
    }
}

impl Manifest {
    fn validate(&self) -> Result<()> {
        ensure!(
            self.entries.len() <= 200_000,
            "слишком много записей в снимке"
        );
        let mut refs = 0;
        for entry in &self.entries {
            if entry.directory {
                ensure!(
                    entry.size == 0
                        && entry.blocks.is_empty()
                        && (entry.hash.is_empty()
                            || entry.hash == blake3::hash(&[]).to_hex().as_str()),
                    "у каталога есть данные"
                );
                continue;
            }
            ensure!(hex(&entry.hash, 64), "неверный хеш файла");
            refs += entry.blocks.len();
            ensure!(refs <= 400_000, "слишком много ссылок в снимке");
            let mut size = 0;
            for block in &entry.blocks {
                block.validate()?;
                size += block.len; // <= 400,000 * BLOCK_SIZE
            }
            ensure!(
                size == entry.size,
                "размер файла не совпадает с суммой блоков"
            );
        }
        Ok(())
    }
}

// Do not first materialize a potentially multi-gigabyte JSON string to learn its size.
#[derive(Default)]
struct ManifestBuffer(Vec<u8>);

impl Write for ManifestBuffer {
    fn write(&mut self, data: &[u8]) -> std::io::Result<usize> {
        if data.len() > MAX_MANIFEST - self.0.len() {
            return Err(std::io::Error::other("манифест больше 64 МиБ"));
        }
        self.0.extend_from_slice(data);
        Ok(data.len())
    }

    fn flush(&mut self) -> std::io::Result<()> {
        Ok(())
    }
}

fn check_path(path: &Path, directory: bool) -> Result<u64> {
    let meta = fs::symlink_metadata(path)?;
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        ensure!(
            meta.file_attributes() & 0x400 == 0,
            "точка повторного анализа в архиве"
        );
    }
    ensure!(
        if directory {
            meta.is_dir()
        } else {
            meta.is_file()
        },
        "неверный тип объекта архива"
    );
    Ok(meta.len())
}

fn read_bounded(path: &Path, min: usize, max: usize) -> Result<Vec<u8>> {
    let size = check_path(path, false)?;
    ensure!(
        (min as u64..=max as u64).contains(&size),
        "недопустимый размер объекта"
    );
    let mut bytes = vec![0; size as usize];
    let mut file = File::open(path)?;
    file.read_exact(&mut bytes)?;
    ensure!(file.read(&mut [0])? == 0, "размер объекта изменился");
    Ok(bytes)
}

fn publish(file: NamedTempFile, path: &Path) -> Result<()> {
    file.as_file().sync_all()?;
    file.persist_noclobber(path).map_err(|e| e.error)?;
    #[cfg(unix)]
    File::open(
        path.parent()
            .context("нет родительского каталога")?
            .join("."),
    )?
    .sync_all()?;
    Ok(())
}

/// Create a new repository and a portable, unwrapped recovery key.
/// Store the key separately in a directory restricted to the owner.
pub fn init(repo: &Path, key: &Path) -> Result<()> {
    ensure!(!key.try_exists()?, "файл ключа уже существует");
    let recovery = generate_key()?;
    let keys = Keys::from_key(&recovery)?;
    let mut header = Vec::new();
    keys.seal(Object::Header, &mut header)?;

    let parent = key.parent().context("не указан файл ключа")?;
    let parent = if parent.as_os_str().is_empty() {
        Path::new(".")
    } else {
        parent
    };
    #[cfg(windows)]
    let mut secret = windows_key::create(parent)
        .context("не удалось ограничить доступ к ключу. Выберите закрытую папку на NTFS")?;
    #[cfg(not(windows))]
    let mut secret = NamedTempFile::new_in(parent)?;
    secret.write_all(&*recovery)?;
    fs::create_dir(repo).context("не удалось создать новый архив")?;
    fs::create_dir(repo.join("volumes"))?;
    fs::create_dir(repo.join("snapshots"))?;
    let mut file = NamedTempFile::new_in(repo)?;
    file.write_all(&header)?;
    publish(file, &repo.join("archive.tfs"))?;
    publish(secret, key).context("сбой записи ключа восстановления")?;
    Ok(())
}

pub struct Archive {
    root: PathBuf,
    keys: Keys,
}

fn load_recovery(key: &Path) -> Result<RecoveryKey> {
    let mut recovery = RecoveryKey::new([0; 88]);
    ensure!(check_path(key, false)? == 88, "неверная длина ключа");
    File::open(key)?.read_exact(&mut *recovery)?;
    Ok(recovery)
}

/// Opaque identifier shared by snapshots from a vault. Never export the key itself.
pub fn vault_tag(key: &Path) -> Result<String> {
    let recovery = load_recovery(key)?;
    Keys::from_key(&recovery)?;
    Ok(blake3::hash(&recovery[8..24]).to_hex()[..32].to_owned())
}

impl Archive {
    pub fn open(repo: &Path, key: &Path) -> Result<Self> {
        check_path(repo, true)?;
        check_path(&repo.join("volumes"), true)?;
        check_path(&repo.join("snapshots"), true)?;
        let recovery = load_recovery(key)?;
        let keys = Keys::from_key(&recovery)?;
        let mut header = read_bounded(&repo.join("archive.tfs"), OVERHEAD, OVERHEAD)?;
        keys.unseal(Object::Header, &mut header)?;
        Ok(Self {
            root: repo.to_owned(),
            keys,
        })
    }

    /// Enumerate snapshot filenames. Use load() to authenticate each snapshot.
    pub fn list(&self) -> Result<Vec<u64>> {
        let mut ids = Vec::new();
        for item in fs::read_dir(self.root.join("snapshots"))? {
            let item = item?;
            let path = item.path();
            if path.extension().is_none_or(|ext| ext != "tfs") {
                continue;
            }
            let stem = path
                .file_stem()
                .and_then(|s| s.to_str())
                .context("неверное имя снимка")?;
            let id: u64 = stem.parse().context("неверный номер снимка")?;
            ensure!(id > 0 && stem == format!("{id:020}"), "неверное имя снимка");
            check_path(&path, false)?;
            ids.push(id);
        }
        ids.sort_unstable();
        Ok(ids)
    }

    fn snapshot(&self, id: u64) -> PathBuf {
        self.root.join("snapshots").join(format!("{id:020}.tfs"))
    }

    pub fn load(&self, id: u64) -> Result<Manifest> {
        self.decode_manifest(id, self.snapshot_bytes(id)?)
    }

    fn snapshot_bytes(&self, id: u64) -> Result<Vec<u8>> {
        ensure!(id > 0, "неверный номер снимка");
        read_bounded(&self.snapshot(id), OVERHEAD, MAX_MANIFEST + OVERHEAD)
            .with_context(|| format!("невозможно прочитать снимок {id}"))
    }

    fn decode_manifest(&self, id: u64, mut bytes: Vec<u8>) -> Result<Manifest> {
        self.keys.unseal(Object::Snapshot(id), &mut bytes)?;
        let manifest: Manifest = serde_json::from_slice(&bytes)?;
        manifest.validate()?;
        Ok(manifest)
    }

    /// Return authenticated header and snapshot ciphertext from the same buffers
    /// that were checked. No directory enumeration or unrelated files go on the wire.
    pub fn export_root(&self, id: u64) -> Result<(Manifest, Vec<u8>)> {
        let mut root = read_bounded(&self.root.join("archive.tfs"), OVERHEAD, OVERHEAD)?;
        self.keys.unseal(Object::Header, &mut root.clone())?;
        let snapshot = self.snapshot_bytes(id)?;
        root.extend_from_slice(&snapshot);
        Ok((self.decode_manifest(id, snapshot)?, root))
    }

    pub fn read(&self, block: &BlockRef) -> Result<Vec<u8>> {
        self.decode_record(block, self.record_bytes(block)?)
    }

    /// Only transfer records that authenticate under this archive's key.
    pub fn export_record(&self, block: &BlockRef) -> Result<Vec<u8>> {
        let bytes = self.record_bytes(block)?;
        self.decode_record(block, bytes.clone())?;
        Ok(bytes)
    }

    fn record_bytes(&self, block: &BlockRef) -> Result<Vec<u8>> {
        block.validate()?;
        let path = self
            .root
            .join("volumes")
            .join(format!("{}.tfs", block.volume));
        let size =
            check_path(&path, false).with_context(|| format!("недоступен том {}", block.volume))?;
        ensure!(
            size <= MAX_VOLUME && block.offset + block.stored_len <= size,
            "нарушены границы тома"
        );
        let mut file = File::open(path)?;
        file.seek(SeekFrom::Start(block.offset))?;
        let mut bytes = vec![0; block.stored_len as usize];
        file.read_exact(&mut bytes)?;
        Ok(bytes)
    }

    fn decode_record(&self, block: &BlockRef, mut bytes: Vec<u8>) -> Result<Vec<u8>> {
        self.keys.unseal(Object::Block(block), &mut bytes)?;
        let data = match bytes.pop() {
            Some(RAW) => bytes,
            Some(ZSTD) => {
                let mut decoder = zstd::bulk::Decompressor::new()?;
                decoder.window_log_max(22)?;
                decoder.decompress(&bytes, block.len as usize)?
            }
            _ => bail!("неизвестный способ сжатия"),
        };
        ensure!(data.len() as u64 == block.len, "неверная длина блока");
        ensure!(
            blake3::hash(&data).to_hex().as_str() == block.hash,
            "неверный хеш блока"
        );
        Ok(data)
    }

    pub fn writer(&self) -> Result<Writer<'_>> {
        let id = self
            .list()?
            .last()
            .copied()
            .unwrap_or(0)
            .checked_add(1)
            .context("исчерпаны номера снимков")?;
        Ok(Writer {
            archive: self,
            id,
            compressor: zstd::bulk::Compressor::new(1)?,
            current: None,
            failed: false,
        })
    }
}

struct Volume {
    id: String,
    size: u64,
    file: BufWriter<NamedTempFile>,
}

pub struct Writer<'a> {
    archive: &'a Archive,
    id: u64,
    compressor: zstd::bulk::Compressor<'static>,
    current: Option<Volume>,
    failed: bool,
}

impl Writer<'_> {
    fn finish_volume(&mut self) -> Result<()> {
        if let Some(volume) = self.current.take() {
            let path = self
                .archive
                .root
                .join("volumes")
                .join(format!("{}.tfs", volume.id));
            let file = volume.file.into_inner().map_err(|e| e.into_error())?;
            publish(file, &path)?;
        }
        Ok(())
    }

    /// Abort the writer on any error, including partial disk writes.
    pub fn put(&mut self, data: &[u8]) -> Result<BlockRef> {
        ensure!(!self.failed, "запись прервана предыдущей ошибкой");
        let result = self.put_record(data, MAX_VOLUME);
        self.failed = result.is_err();
        result
    }

    fn put_record(&mut self, data: &[u8], limit: u64) -> Result<BlockRef> {
        ensure!(
            (1..=BLOCK_SIZE).contains(&data.len()),
            "недопустимая длина блока"
        );
        let mut payload = self.compressor.compress(data)?;
        if payload.len() < data.len() {
            payload.push(ZSTD);
        } else {
            payload.clear();
            payload.extend_from_slice(data);
            payload.push(RAW);
        }
        let stored_len = (payload.len() + OVERHEAD) as u64;
        if self
            .current
            .as_ref()
            .is_some_and(|v| v.size + stored_len > limit)
        {
            self.finish_volume()?;
        }
        if self.current.is_none() {
            let mut id = [0; 16];
            getrandom::fill(&mut id)?;
            let file = NamedTempFile::new_in(self.archive.root.join("volumes"))?;
            self.current = Some(Volume {
                id: format!("{:032x}", u128::from_be_bytes(id)),
                size: 0,
                file: BufWriter::with_capacity(128 * 1024, file),
            });
        }
        let volume = self.current.as_mut().expect("volume initialized");
        let block = BlockRef {
            hash: blake3::hash(data).to_hex().to_string(),
            len: data.len() as u64,
            volume: volume.id.clone(),
            offset: volume.size,
            stored_len,
        };
        self.archive
            .keys
            .seal(Object::Block(&block), &mut payload)?;
        volume.file.write_all(&payload)?;
        volume.size += stored_len;
        Ok(block)
    }

    /// The caller owns path safety and whole-file hashes, including reused blocks.
    pub fn commit(mut self, manifest: &Manifest) -> Result<u64> {
        ensure!(!self.failed, "запись прервана предыдущей ошибкой");
        manifest.validate()?;
        let mut buffer = ManifestBuffer::default();
        serde_json::to_writer(&mut buffer, manifest)?;
        let mut bytes = buffer.0;
        self.archive
            .keys
            .seal(Object::Snapshot(self.id), &mut bytes)?;
        self.finish_volume()?;
        let mut temp = NamedTempFile::new_in(self.archive.root.join("snapshots"))?;
        temp.write_all(&bytes)?;
        publish(temp, &self.archive.snapshot(self.id))?;
        Ok(self.id)
    }
}

#[test]
fn rolls_at_exact_ciphertext_boundary() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let repo = dir.path().join("repo");
    let key = dir.path().join("key");
    init(&repo, &key)?;
    let archive = Archive::open(&repo, &key)?;
    let mut writer = archive.writer()?;
    let limit = 2 * (RECORD_OVERHEAD + 1);
    let a = writer.put_record(b"a", limit)?;
    let b = writer.put_record(b"b", limit)?;
    let c = writer.put_record(b"c", limit)?;
    assert_eq!(a.volume, b.volume);
    assert_eq!(b.offset + b.stored_len, limit);
    assert_ne!(b.volume, c.volume);
    assert_eq!(c.offset, 0);
    writer.finish_volume()?;
    assert_eq!(archive.read(&a)?, b"a");
    assert_eq!(archive.read(&b)?, b"b");
    assert_eq!(archive.read(&c)?, b"c");
    assert!(archive.list()?.is_empty());
    Ok(())
}
