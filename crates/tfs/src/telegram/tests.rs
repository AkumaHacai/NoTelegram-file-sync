use super::*;
use crate::engine;
use std::fs;
use tempfile::{TempDir, tempdir};
use tfs_archive::{Entry, Manifest};

#[test]
fn refuse_an_unexpected_account() {
    assert!(require_account(7, 8).is_err());
}

#[derive(Default)]
struct MemoryChat {
    messages: Vec<(String, Vec<u8>)>,
    lose_ack: Option<usize>,
}

impl Mailbox for MemoryChat {
    fn send(&mut self, file: &Path) -> Result<i64> {
        let name = file.file_name().unwrap().to_str().unwrap();
        self.messages.push((name.to_owned(), fs::read(file)?));
        anyhow::ensure!(Some(self.messages.len()) != self.lose_ack, "ack lost");
        Ok(self.messages.len() as i64)
    }

    fn download(&mut self, id: i64, path: &Path) -> Result<()> {
        fs::write(path, &self.messages[id as usize - 1].1)?;
        Ok(())
    }
}

struct Vault {
    root: TempDir,
    archive: Archive,
    tag: String,
    key: PathBuf,
    chat: MemoryChat,
}

impl Vault {
    fn new() -> Result<Self> {
        let root = tempdir()?;
        let key = root.path().join("key");
        let repo = root.path().join("vault");
        tfs_archive::init(&repo, &key)?;
        let archive = Archive::open(&repo, &key)?;
        let tag = vault_tag(&key)?;
        let mut writer = archive.writer()?;
        let mut entries = Vec::new();
        for value in ["deleted", "private"] {
            let block = writer.put(value.as_bytes())?;
            entries.push(Entry {
                path: format!("{value}.txt"),
                directory: false,
                size: block.len,
                hash: block.hash.clone(),
                modified_ns: None,
                blocks: vec![block],
            });
        }
        let mut manifest = Manifest { entries };
        writer.commit(&manifest)?;
        manifest.entries.remove(0);
        archive.writer()?.commit(&manifest)?;
        Ok(Self {
            root,
            archive,
            tag,
            key,
            chat: MemoryChat::default(),
        })
    }

    fn history(&self) -> History {
        self.chat
            .messages
            .iter()
            .enumerate()
            .map(|(i, (name, _))| (name.clone(), i as i64 + 1))
            .collect()
    }

    fn push(&mut self, id: u64, confirm: bool) -> Result<usize> {
        let history = self.history();
        Transfer {
            profile: self.root.path(),
            mailbox: &mut self.chat,
            tag: &self.tag,
            account: 5,
            history: &history,
        }
        .push(&self.archive, id, confirm, false)
    }

    fn recover(&mut self, id: u64, base: &Path) -> Result<()> {
        let key = base.join("copy.key");
        fs::copy(&self.key, &key)?;
        let history = self.history();
        Transfer {
            profile: base,
            mailbox: &mut self.chat,
            tag: &self.tag,
            account: 5,
            history: &history,
        }
        .pull(&key, id, &base.join("archive"))
    }
}

#[test]
fn preview_does_not_send_anything() -> Result<()> {
    let mut v = Vault::new()?;
    v.push(1, false)?;
    assert!(v.chat.messages.is_empty());
    Ok(())
}

#[test]
fn upload_omits_deleted_records_and_restores_with_only_a_key() -> Result<()> {
    let mut v = Vault::new()?;
    let second = v.archive.load(2)?;
    let b = &second.entries[0].blocks[0];
    assert!(b.offset > 0);
    assert_eq!(v.push(2, true)?, 2);
    assert_eq!(v.chat.messages[0].1.len() as u64, b.stored_len);
    assert!(v.chat.messages[1].0.ends_with("-s-2.bin"));
    let key = fs::read(&v.key)?;
    for (name, data) in &v.chat.messages {
        assert!(!name.contains("private"));
        assert!(!data.windows(7).any(|s| s == b"private"));
        assert!(!data.windows(key.len()).any(|s| s == key));
    }
    let fresh = tempdir()?;
    v.recover(2, fresh.path())?;
    drop(v);
    let restored = Archive::open(
        &fresh.path().join("archive"),
        &fresh.path().join("copy.key"),
    )?;
    assert_eq!(restored.list()?, [2]);
    engine::read_snapshot(
        &restored,
        2,
        Some((&fresh.path().join("result"), fresh.path())),
        None,
    )?;
    assert_eq!(
        fs::read(fresh.path().join("result/private.txt"))?,
        b"private"
    );
    assert!(!fresh.path().join("result/deleted.txt").exists());
    Ok(())
}

#[test]
fn reconcile_interrupted_volume_and_root_before_resend() -> Result<()> {
    for lost in [1, 2] {
        let mut v = Vault::new()?;
        v.chat.lose_ack = Some(lost);
        assert!(v.push(1, true).is_err());
        assert_eq!(v.chat.messages.len(), lost);
        if lost == 1 {
            assert!(store::candidates(&v.tag, &v.history()).is_empty());
        }
        assert_eq!(v.push(1, true)?, 2 - lost);
        assert_eq!(v.push(1, true)?, 0);
        assert_eq!(store::candidates(&v.tag, &v.history()), [1]);
        assert_eq!(v.chat.messages.len(), 2);
    }
    Ok(())
}

#[test]
fn no_blind_resend_if_history_is_incomplete() -> Result<()> {
    let mut v = Vault::new()?;
    v.chat.lose_ack = Some(1);
    assert!(v.push(1, true).is_err());
    v.chat.messages.clear();
    assert!(v.push(1, true).is_err());
    assert!(v.chat.messages.is_empty());
    Ok(())
}

#[test]
fn corrupted_message_never_publishes_an_archive() -> Result<()> {
    for position in [0, 1] {
        let mut v = Vault::new()?;
        v.push(1, true)?;
        v.chat.messages[position].1[1] ^= 1;
        let fresh = tempdir()?;
        assert!(v.recover(1, fresh.path()).is_err());
        assert!(!fresh.path().join("archive").exists());
        assert!(v.push(1, true).is_err());
    }
    Ok(())
}

#[test]
fn deleted_document_does_not_break_unrelated_snapshot() -> Result<()> {
    let mut v = Vault::new()?;
    v.push(1, true)?;
    v.push(2, true)?;
    v.chat.messages.remove(0);
    assert!(v.recover(1, tempdir()?.path()).is_err());
    v.recover(2, tempdir()?.path())?;
    Ok(())
}
