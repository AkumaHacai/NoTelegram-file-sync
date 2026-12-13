use std::{fs, path::Path};

use anyhow::Result;
use tempfile::tempdir;
use tfs_archive::{Archive, BLOCK_SIZE, BlockRef, Entry, Manifest, init};

fn entry(path: &str, block: BlockRef) -> Entry {
    Entry {
        path: path.into(),
        directory: false,
        size: block.len,
        hash: block.hash.clone(),
        modified_ns: Some(123),
        blocks: vec![block],
    }
}

fn volume(repo: &Path, block: &BlockRef) -> std::path::PathBuf {
    repo.join("volumes").join(format!("{}.tfs", block.volume))
}

#[test]
fn independent_pynacl_vector() -> Result<()> {
    let vector: serde_json::Value = serde_json::from_str(include_str!("v1.json"))?;
    let decode = |key: &str| {
        let hex = vector[key].as_str().unwrap();
        (0..hex.len())
            .step_by(2)
            .map(|i| u8::from_str_radix(&hex[i..i + 2], 16).unwrap())
            .collect::<Vec<_>>()
    };
    let dir = tempdir()?;
    let repo = dir.path().join("repo");
    let key = dir.path().join("key");
    fs::create_dir_all(repo.join("snapshots"))?;
    fs::create_dir(repo.join("volumes"))?;
    let id = vector["volume"].as_str().unwrap();
    fs::write(&key, decode("key"))?;
    fs::write(repo.join("archive.tfs"), decode("header"))?;
    fs::write(
        repo.join("volumes").join(format!("{id}.tfs")),
        decode("records"),
    )?;
    fs::write(
        repo.join("snapshots/00000000000000000001.tfs"),
        decode("snapshot"),
    )?;
    let archive = Archive::open(&repo, &key)?;
    let manifest = archive.load(1)?;
    assert_eq!(archive.read(&manifest.entries[0].blocks[0])?, b"abc");
    assert_eq!(manifest.entries[1].path, "тест");
    assert_eq!(
        archive.read(&manifest.entries[1].blocks[0])?,
        vec![b'z'; 4096]
    );
    Ok(())
}

#[test]
fn portable_two_versions_and_independent_records() -> Result<()> {
    let dir = tempdir()?;
    let repo = dir.path().join("repo");
    let key = dir.path().join("key");
    init(&repo, &key)?;
    let archive = Archive::open(&repo, &key)?;
    let mut writer = archive.writer()?;
    let plain = b"private-raw-bytes";
    let first = writer.put(plain)?;
    let last = writer.put(&vec![4; BLOCK_SIZE])?;
    assert_eq!(first.volume, last.volume);
    assert!(last.stored_len < 1024);
    let private = "секретная заметка.txt";
    let manifest = Manifest {
        entries: vec![entry(private, first.clone()), entry("2", last.clone())],
    };
    assert_eq!(writer.commit(&manifest)?, 1);
    let path = volume(&repo, &first);
    let mut bytes = fs::read(&path)?;
    assert!(!bytes.windows(plain.len()).any(|s| s == plain));
    let encoded = fs::read(repo.join("snapshots/00000000000000000001.tfs"))?;
    assert!(
        !encoded
            .windows(private.len())
            .any(|s| s == private.as_bytes())
    );
    assert_eq!(archive.writer()?.commit(&manifest)?, 2);
    assert_eq!(fs::read(&path)?, bytes);
    drop(archive);
    let moved = dir.path().join("moved");
    fs::rename(&repo, &moved)?;
    let archive = Archive::open(&moved, &key)?;
    assert_eq!(archive.list()?, [1, 2]);
    for id in archive.list()? {
        let snapshot = archive.load(id)?;
        assert_eq!(snapshot.entries[0].path, private);
        assert_eq!(archive.read(&snapshot.entries[0].blocks[0])?, plain);
    }
    let path = volume(&moved, &last);
    bytes[0] ^= 1;
    fs::write(&path, &bytes)?;
    assert!(archive.read(&first).is_err());
    assert_eq!(archive.read(&last)?, vec![4; BLOCK_SIZE]);
    fs::write(&path, &bytes[..bytes.len() - 1])?;
    assert!(archive.read(&last).is_err());
    fs::remove_file(path)?;
    assert!(archive.read(&last).is_err());
    Ok(())
}

#[test]
fn wrong_keys_and_renamed_manifests_are_rejected() -> Result<()> {
    let dir = tempdir()?;
    let repo = dir.path().join("repo");
    let key = dir.path().join("key");
    let other = dir.path().join("other_key");
    init(&repo, &key)?;
    init(&dir.path().join("other"), &other)?;
    assert!(Archive::open(&repo, &other).is_err());
    assert!(init(&repo, &dir.path().join("unused")).is_err());
    assert!(init(&dir.path().join("unused"), &key).is_err());
    assert!(!dir.path().join("unused").exists());
    let archive = Archive::open(&repo, &key)?;
    let empty = Manifest { entries: vec![] };
    let concurrent = archive.writer()?;
    archive.writer()?.commit(&empty)?;
    assert!(concurrent.commit(&empty).is_err());
    let first = repo.join("snapshots/00000000000000000001.tfs");
    let second = repo.join("snapshots/00000000000000000002.tfs");
    fs::copy(&first, &second)?;
    assert!(archive.load(2).is_err());
    let mut encoded = fs::read(&first)?;
    encoded[0] ^= 1;
    fs::write(first, encoded)?;
    assert!(archive.load(1).is_err());
    let mut damaged = fs::read(&key)?;
    damaged[32] ^= 1;
    fs::write(&key, damaged)?;
    assert!(Archive::open(&repo, &key).is_err());
    Ok(())
}

#[test]
fn invalid_sizes_and_unpublished_writer() -> Result<()> {
    let dir = tempdir()?;
    let repo = dir.path().join("repo");
    let key = dir.path().join("key");
    init(&repo, &key)?;
    let archive = Archive::open(&repo, &key)?;
    let mut failed = archive.writer()?;
    assert!(failed.put(&[]).is_err());
    assert!(failed.commit(&Manifest { entries: vec![] }).is_err());
    assert!(archive.writer()?.put(&vec![0; BLOCK_SIZE + 1]).is_err());
    let mut block = archive.writer()?.put(b"unsaved")?;
    assert!(!volume(&repo, &block).exists());
    assert!(archive.list()?.is_empty());
    block.offset = u64::MAX;
    assert!(archive.read(&block).is_err());
    let manifest = Manifest {
        entries: vec![entry("file", block.clone())],
    };
    assert!(archive.writer()?.commit(&manifest).is_err());
    block.offset = 0;
    block.stored_len = u64::MAX;
    assert!(archive.read(&block).is_err());
    block.volume = "../invalid".into();
    block.stored_len = 48;
    assert!(archive.read(&block).is_err());
    assert!(archive.list()?.is_empty());
    Ok(())
}
