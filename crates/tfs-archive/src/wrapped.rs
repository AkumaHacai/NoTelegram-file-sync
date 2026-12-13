//! TFSWRP01 || salt (16) || nonce (24) || encrypted TFSKEY01 (88) || tag (16).
//! The exact public filename is authenticated. No clear recovery key file exists.
use anyhow::{Result, anyhow, ensure};
use argon2::{Algorithm, Argon2, Block, Params, Version};
use chacha20poly1305::{AeadInPlace, KeyInit, XChaCha20Poly1305};
use zeroize::Zeroizing;

use super::{BackupCodec, Keys, RecoveryKey, generate_key, recovery_tag};

const MAGIC: &[u8; 8] = b"TFSWRP01";
pub const WRAPPED_KEY_SIZE: usize = 8 + 16 + 24 + 88 + 16;

fn cipher(passphrase: &str, salt: &[u8]) -> Result<XChaCha20Poly1305> {
    ensure!(
        (12..=256).contains(&passphrase.chars().count()),
        "invalid passphrase length"
    );
    // RFC 9106, section 4, second recommended profile. Never read costs from
    // an unauthenticated document. Wipe both workspace and derived key on exit.
    let params = Params::new(65_536, 3, 4, Some(32)).expect("fixed Argon2 parameters");
    let mut memory = Zeroizing::new(vec![Block::default(); params.block_count()]);
    let mut output = Zeroizing::new([0u8; 32]);
    Argon2::new(Algorithm::Argon2id, Version::V0x13, params)
        .hash_password_into_with_memory(passphrase.as_bytes(), salt, &mut *output, &mut memory[..])
        .map_err(|_| anyhow!("key derivation failed"))?;
    Ok(XChaCha20Poly1305::new((&*output).into()))
}

fn filename(recovery: &RecoveryKey) -> String {
    format!("Backup-{}.tfswrapped", recovery_tag(recovery))
}

impl BackupCodec {
    /// Return the in-memory codec, public file name and encrypted key envelope.
    pub fn create_wrapped(passphrase: &str) -> Result<(Self, String, Vec<u8>)> {
        let mut recovery = generate_key()?;
        let codec = Self::new(Keys::from_key(&recovery)?)?;
        let name = filename(&recovery);
        let mut salt = [0; 16];
        let mut nonce = [0; 24];
        getrandom::fill(&mut salt)?;
        getrandom::fill(&mut nonce)?;
        let tag = cipher(passphrase, &salt)?
            .encrypt_in_place_detached((&nonce).into(), name.as_bytes(), &mut *recovery)
            .map_err(|_| anyhow!("key encryption failed"))?;
        let mut bytes = Vec::with_capacity(WRAPPED_KEY_SIZE);
        bytes.extend_from_slice(MAGIC);
        bytes.extend_from_slice(&salt);
        bytes.extend_from_slice(&nonce);
        bytes.extend_from_slice(&*recovery);
        bytes.extend_from_slice(&tag);
        Ok((codec, name, bytes))
    }

    /// Authenticate the exact key envelope before deriving data and metadata keys.
    pub fn open_wrapped(name: &str, bytes: &[u8], passphrase: &str) -> Result<Self> {
        ensure!(
            bytes.len() == WRAPPED_KEY_SIZE && bytes.starts_with(MAGIC),
            "invalid key envelope"
        );
        let mut recovery = RecoveryKey::new([0; 88]);
        recovery.copy_from_slice(&bytes[48..136]);
        cipher(passphrase, &bytes[8..24])?
            .decrypt_in_place_detached(
                (&bytes[24..48]).into(),
                name.as_bytes(),
                &mut *recovery,
                (&bytes[136..]).into(),
            )
            .map_err(|_| anyhow!("key authentication failed"))?;
        ensure!(name == filename(&recovery), "unexpected key filename");
        Self::new(Keys::from_key(&recovery)?)
    }
}
