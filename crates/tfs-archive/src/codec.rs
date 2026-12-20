use std::{borrow::Cow, path::Path, sync::Mutex};

use anyhow::{Context, Result, anyhow, bail, ensure};
use zstd::bulk::{Compressor, Decompressor};

use super::{
    BLOCK_SIZE, Keys, MAX_MANIFEST, OVERHEAD, Object, RecoveryKey, generate_key, hex,
    load_recovery, publish, recovery_tag, write_key,
};

const RAW: u8 = 0;
const ZSTD: u8 = 1;

/// Maximum extra bytes per block, including the encrypted codec byte.
pub const BACKUP_OVERHEAD: usize = OVERHEAD + 1;
/// Exact number of bytes added by catalog encryption.
pub const BACKUP_CATALOG_OVERHEAD: usize = OVERHEAD;

pub(super) fn pack(
    compressor: &mut Compressor<'_>,
    data: &[u8],
    payload: &mut Vec<u8>,
) -> Result<()> {
    ensure!(
        (1..=BLOCK_SIZE).contains(&data.len()),
        "недопустимая длина блока"
    );
    payload.clear();
    payload.try_reserve(
        zstd::zstd_safe::compress_bound(data.len()).max(data.len() + BACKUP_OVERHEAD),
    )?;
    compressor.compress_to_buffer(data, payload)?;
    if payload.len() < data.len() {
        payload.push(ZSTD);
    } else {
        payload.clear();
        payload.extend_from_slice(data);
        payload.push(RAW);
    }
    Ok(())
}

// Both callers authenticate the payload and bound len before decoding.
pub(super) fn unpack(mut bytes: Vec<u8>, hash: &str, len: usize) -> Result<Vec<u8>> {
    let data = match bytes.pop() {
        Some(RAW) => bytes,
        Some(ZSTD) => {
            let mut decoder = Decompressor::new()?;
            decoder.window_log_max(22)?;
            decoder.decompress(&bytes, len)?
        }
        _ => bail!("неизвестный способ сжатия"),
    };
    ensure!(data.len() == len, "неверная длина блока");
    ensure!(
        blake3::hash(&data).to_hex().as_str() == hash,
        "неверный хеш блока"
    );
    Ok(data)
}

/// Process independent records without a local repository. Store each plaintext
/// length and lowercase BLAKE3 digest inside the authenticated catalog.
pub struct BackupCodec {
    keys: Keys,
    compressor: Mutex<Compressor<'static>>,
}

fn check_extension(key: &Path) -> Result<()> {
    ensure!(
        key.extension()
            .is_some_and(|s| s.eq_ignore_ascii_case("tfskey")),
        "Выберите файл ключа с расширением .tfskey"
    );
    Ok(())
}

/// A local key kept only in zeroizing memory until its owner confirms the
/// checkpoint. Dropping it leaves neither a final key nor a temporary file.
#[must_use]
pub struct PendingKey {
    path: std::path::PathBuf,
    recovery: RecoveryKey,
}

impl PendingKey {
    pub fn tag(&self) -> String {
        recovery_tag(&self.recovery)
    }

    pub fn persist(self) -> Result<()> {
        let secret = write_key(&self.path, &self.recovery)?;
        publish(secret, &self.path).context("сбой записи ключа восстановления")
    }
}

impl BackupCodec {
    pub(super) fn new(keys: Keys) -> Result<Self> {
        Ok(Self {
            keys,
            compressor: Mutex::new(Compressor::new(1)?),
        })
    }

    /// Atomically create a new unwrapped recovery key. Never send it with the backup.
    pub fn create(key: &Path) -> Result<Self> {
        let (codec, pending) = Self::prepare(key)?;
        pending.persist()?;
        Ok(codec)
    }

    /// Prepare a key for a resumable backup. Persist it before sending any bytes.
    pub fn prepare(key: &Path) -> Result<(Self, PendingKey)> {
        check_extension(key)?;
        ensure!(!key.try_exists()?, "файл ключа уже существует");
        let recovery = generate_key()?;
        let codec = Self::new(Keys::from_key(&recovery)?)?;
        Ok((
            codec,
            PendingKey {
                path: key.to_owned(),
                recovery,
            },
        ))
    }

    /// Validate the key file. Authenticating the catalog establishes that it matches.
    pub fn open(key: &Path) -> Result<Self> {
        check_extension(key)?;
        Self::new(Keys::from_key(&load_recovery(key)?)?)
    }

    /// Compress and seal a single nonempty block of at most 4 MiB.
    pub fn encode(&self, data: &[u8]) -> Result<Vec<u8>> {
        let mut payload = Vec::new();
        self.encode_into(data, &mut payload)?;
        Ok(payload)
    }

    /// Reuse the output allocation when streaming consecutive backup blocks.
    pub fn encode_into(&self, data: &[u8], payload: &mut Vec<u8>) -> Result<()> {
        {
            let mut compressor = self
                .compressor
                .lock()
                .map_err(|_| anyhow!("сжатие недоступно"))?;
            pack(&mut compressor, data, payload)?;
        }
        self.keys
            .seal(Object::BackupBlock(data.len() as u32), payload)
    }

    /// Authenticate before decompressing, then verify length and BLAKE3.
    pub fn decode<'a>(
        &self,
        ciphertext: impl Into<Cow<'a, [u8]>>,
        hash: &str,
        len: u32,
    ) -> Result<Vec<u8>> {
        let ciphertext = ciphertext.into();
        let size = len as usize;
        ensure!(hex(hash, 64), "неверный хеш блока");
        ensure!(
            (1..=BLOCK_SIZE).contains(&size)
                && ciphertext.len() > BACKUP_OVERHEAD
                && ciphertext.len() <= size + BACKUP_OVERHEAD,
            "недопустимая длина блока"
        );
        let mut payload = ciphertext.into_owned();
        self.keys.unseal(Object::BackupBlock(len), &mut payload)?;
        unpack(payload, hash, size)
    }

    /// Seal opaque catalog bytes, limited to 64 MiB before encryption.
    pub fn seal_catalog(&self, bytes: &[u8]) -> Result<Vec<u8>> {
        ensure!(bytes.len() <= MAX_MANIFEST, "каталог больше 64 МиБ");
        let mut catalog = Vec::with_capacity(bytes.len() + OVERHEAD);
        catalog.extend_from_slice(bytes);
        self.keys.seal(Object::BackupCatalog, &mut catalog)?;
        Ok(catalog)
    }

    /// Return authenticated bytes. The caller validates their schema and paths.
    pub fn open_catalog(&self, bytes: &[u8]) -> Result<Vec<u8>> {
        ensure!(
            (OVERHEAD..=MAX_MANIFEST + OVERHEAD).contains(&bytes.len()),
            "недопустимая длина каталога"
        );
        let mut catalog = bytes.to_vec();
        self.keys.unseal(Object::BackupCatalog, &mut catalog)?;
        Ok(catalog)
    }
}
