use anyhow::{Result, anyhow, ensure};
use chacha20poly1305::{AeadInPlace, KeyInit, XChaCha20Poly1305, XNonce};
use hkdf::Hkdf;
use sha2::Sha256;
use zeroize::Zeroizing;

use super::BlockRef;

const MAGIC: &[u8; 8] = b"TFSKEY01";
const VERSION: &[u8; 8] = b"TFSARC01";
pub(crate) const OVERHEAD: usize = 24 + 16; // nonce and tag
pub(crate) type RecoveryKey = Zeroizing<[u8; 88]>;

pub(crate) fn generate_key() -> Result<RecoveryKey> {
    let mut key = RecoveryKey::new([0; 88]);
    key[..8].copy_from_slice(MAGIC);
    getrandom::fill(&mut key[8..56])?;
    let check = blake3::hash(&key[..56]);
    key[56..].copy_from_slice(check.as_bytes());
    Ok(key)
}

pub(crate) struct Keys {
    id: [u8; 16],
    data: XChaCha20Poly1305,
    meta: XChaCha20Poly1305,
}

pub(crate) enum Object<'a> {
    Header,
    Snapshot(u64),
    Block(&'a BlockRef),
    BackupBlock(u32),
    BackupCatalog,
}

impl Keys {
    pub fn from_key(key: &RecoveryKey) -> Result<Self> {
        ensure!(key.starts_with(MAGIC), "неизвестный формат ключа");
        ensure!(
            blake3::hash(&key[..56]).as_bytes() == &key[56..],
            "повреждён ключ восстановления"
        );
        let id = key[8..24].try_into()?;
        let hkdf = Hkdf::<Sha256>::new(Some(&key[8..24]), &key[24..56]);
        let derive = |info| {
            let mut raw = Zeroizing::new([0_u8; 32]);
            hkdf.expand(info, &mut *raw).expect("fixed HKDF length");
            XChaCha20Poly1305::new((&*raw).into())
        };
        Ok(Self {
            id,
            data: derive(b"TFSARC01/data"),
            meta: derive(b"TFSARC01/meta"),
        })
    }

    fn context(&self, object: Object<'_>) -> (&XChaCha20Poly1305, Vec<u8>) {
        let mut aad = Vec::with_capacity(137);
        aad.extend_from_slice(VERSION);
        aad.extend_from_slice(&self.id);
        let cipher = match object {
            Object::Header => {
                aad.push(b'H');
                &self.meta
            }
            Object::Snapshot(id) => {
                aad.push(b'S');
                aad.extend_from_slice(&id.to_le_bytes());
                &self.meta
            }
            Object::Block(block) => {
                aad.push(b'B');
                aad.extend_from_slice(block.volume.as_bytes());
                aad.extend_from_slice(&block.offset.to_le_bytes());
                aad.extend_from_slice(&block.len.to_le_bytes());
                aad.extend_from_slice(block.hash.as_bytes());
                &self.data
            }
            Object::BackupBlock(len) => {
                aad.push(b'D');
                aad.extend_from_slice(&len.to_le_bytes());
                &self.data
            }
            Object::BackupCatalog => {
                aad.push(b'C');
                &self.meta
            }
        };
        (cipher, aad)
    }

    // Both operations keep a single buffer for the payload. The nonce follows the tag.
    pub fn seal(&self, object: Object<'_>, data: &mut Vec<u8>) -> Result<()> {
        let (cipher, aad) = self.context(object);
        let mut nonce = XNonce::default();
        getrandom::fill(&mut nonce)?;
        cipher
            .encrypt_in_place(&nonce, &aad, data)
            .map_err(|_| anyhow!("ошибка шифрования"))?;
        data.extend_from_slice(&nonce);
        Ok(())
    }

    pub fn unseal(&self, object: Object<'_>, data: &mut Vec<u8>) -> Result<()> {
        ensure!(data.len() >= OVERHEAD, "запись усечена");
        let end = data.len() - 24;
        let nonce = XNonce::clone_from_slice(&data[end..]);
        data.truncate(end);
        let (cipher, aad) = self.context(object);
        cipher
            .decrypt_in_place(&nonce, &aad, data)
            .map_err(|_| anyhow!("неверный ключ или повреждение архива"))
    }
}
