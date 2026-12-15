use std::fs;

use anyhow::Result;
use tempfile::tempdir;
use tfs_archive::{BACKUP_CATALOG_OVERHEAD, BACKUP_OVERHEAD, BLOCK_SIZE, BackupCodec};

#[test]
fn wrapped_keys_require_the_right_password_filename_and_intact_bytes() -> Result<()> {
    let passphrase = "🌍".repeat(12);
    let (writer, name, mut bytes) = BackupCodec::create_wrapped(&passphrase)?;
    assert_eq!(bytes.len(), tfs_archive::WRAPPED_KEY_SIZE);
    assert!(bytes.starts_with(b"TFSWRP01"));
    assert!(!bytes.windows(8).any(|s| s == b"TFSKEY01"));
    let catalog = writer.seal_catalog(b"catalog")?;
    let reader = BackupCodec::open_wrapped(&name, &bytes, &passphrase)?;
    assert_eq!(reader.open_catalog(&catalog)?, b"catalog");
    assert!(BackupCodec::open_wrapped("other.tfswrapped", &bytes, &passphrase).is_err());
    assert!(BackupCodec::open_wrapped(&name, &bytes, "wrong phrase").is_err());
    assert!(BackupCodec::open_wrapped(&name, &bytes[..151], &passphrase).is_err());
    bytes[70] ^= 1;
    assert!(BackupCodec::open_wrapped(&name, &bytes, &passphrase).is_err());
    Ok(())
}

fn hash(bytes: &[u8]) -> String {
    blake3::hash(bytes).to_hex().to_string()
}

#[test]
fn new_key_is_exclusive_portable_and_does_not_create_a_repository() -> Result<()> {
    let dir = tempdir()?;
    let key = dir.path().join("копия.TFSKEY");
    let bad = dir.path().join("copy.txt");
    assert!(BackupCodec::create(&bad).is_err());
    assert!(BackupCodec::open(&key).is_err());
    let codec = BackupCodec::create(&key)?;
    let original = fs::read(&key)?;
    assert_eq!(original.len(), 88);
    assert!(BackupCodec::create(&key).is_err());
    assert_eq!(fs::read(&key)?, original);
    assert_eq!(fs::read_dir(dir.path())?.count(), 1);
    let catalog = codec.seal_catalog(b"\0\xffopaque")?;
    drop(codec);
    let moved = dir.path().join("moved.tfskey");
    fs::rename(&key, &moved)?;
    assert_eq!(
        BackupCodec::open(&moved)?.open_catalog(&catalog)?,
        b"\0\xffopaque"
    );
    let mut damaged = original;
    damaged[25] ^= 1;
    fs::write(&moved, damaged)?;
    assert!(BackupCodec::open(&moved).is_err());
    Ok(())
}

#[test]
fn raw_and_full_compressed_blocks_are_independently_decodable() -> Result<()> {
    let dir = tempdir()?;
    let key = dir.path().join("backup.tfskey");
    let codec = BackupCodec::create(&key)?;
    let raw = codec.encode(b"x")?;
    assert_eq!(raw.len(), 1 + BACKUP_OVERHEAD);
    assert_ne!(raw, codec.encode(b"x")?);
    let data = vec![7; BLOCK_SIZE];
    let compressed = codec.encode(&data)?;
    assert!(compressed.len() < 1024);
    let reader = BackupCodec::open(&key)?;
    assert_eq!(
        reader.decode(&compressed, &hash(&data), BLOCK_SIZE as u32)?,
        data
    );
    assert_eq!(reader.decode(&raw, &hash(b"x"), 1)?, b"x");
    Ok(())
}

#[test]
fn streaming_blocks_reuse_storage_without_stale_bytes() -> Result<()> {
    let dir = tempdir()?;
    let codec = BackupCodec::create(&dir.path().join("backup.tfskey"))?;
    let mut block = Vec::new();
    codec.encode_into(&vec![7; BLOCK_SIZE], &mut block)?;
    let allocation = block.as_ptr();
    codec.encode_into(b"x", &mut block)?;
    assert_eq!(block.len(), BACKUP_OVERHEAD + 1);
    assert_eq!(allocation, block.as_ptr());
    let data = codec.decode(block, &hash(b"x"), 1)?;
    assert_eq!(data.as_ptr(), allocation);
    assert_eq!(data, b"x");
    Ok(())
}

#[test]
fn rejects_forgery_wrong_key_bad_references_and_cross_domain_objects() -> Result<()> {
    let dir = tempdir()?;
    let codec = BackupCodec::create(&dir.path().join("one.tfskey"))?;
    let other = BackupCodec::create(&dir.path().join("two.tfskey"))?;
    let block = codec.encode(b"x")?;
    // Same cleartext as a raw block, including its codec byte.
    let catalog = codec.seal_catalog(b"x\0")?;
    let digest = hash(b"x");
    assert_eq!(catalog.len(), 2 + BACKUP_CATALOG_OVERHEAD);
    assert_ne!(catalog, codec.seal_catalog(b"x\0")?);
    assert!(codec.open_catalog(&block).is_err());
    assert!(codec.decode(&catalog, &digest, 1).is_err());
    assert!(other.open_catalog(&catalog).is_err());
    assert!(other.decode(&block, &digest, 1).is_err());
    assert!(codec.decode(&block, &hash(b"y"), 1).is_err());
    assert!(codec.decode(&block, &digest.to_uppercase(), 1).is_err());
    for len in [0, 2, u32::MAX] {
        assert!(codec.decode(&block, &digest, len).is_err());
    }
    for i in [0, 2, block.len() - 1] {
        let mut damaged = block.clone();
        damaged[i] ^= 1;
        assert!(codec.decode(&damaged, &digest, 1).is_err());
        let mut damaged = catalog.clone();
        damaged[i] ^= 1;
        assert!(codec.open_catalog(&damaged).is_err());
    }
    Ok(())
}

#[test]
fn enforces_input_bounds_before_copying_or_decoding() -> Result<()> {
    let dir = tempdir()?;
    let codec = BackupCodec::create(&dir.path().join("backup.tfskey"))?;
    let oversized = vec![0; 64 * 1024 * 1024 + BACKUP_CATALOG_OVERHEAD + 1];
    assert!(codec.encode(&[]).is_err());
    assert!(codec.encode(&oversized[..BLOCK_SIZE + 1]).is_err());
    assert!(codec.decode(&oversized, &hash(b"x"), 1).is_err());
    assert!(
        codec
            .decode(&oversized[..BACKUP_OVERHEAD], &hash(b"x"), 1)
            .is_err()
    );
    assert!(
        codec
            .seal_catalog(&oversized[..64 * 1024 * 1024 + 1])
            .is_err()
    );
    assert!(codec.open_catalog(&oversized).is_err());
    assert!(
        codec
            .open_catalog(&oversized[..BACKUP_CATALOG_OVERHEAD - 1])
            .is_err()
    );
    assert!(codec.open_catalog(&codec.seal_catalog(&[])?)?.is_empty());
    Ok(())
}
