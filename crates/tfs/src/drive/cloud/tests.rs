use super::*;
use std::fs::{self, OpenOptions};

struct Fake {
    files: Vec<(DriveFile, Vec<u8>)>,
    indexed: usize,
    recent: bool,
    fail: bool,
    lose_reply: bool,
    refused: bool,
    fail_before_send: bool,
    sends: usize,
    last_fresh: Option<bool>,
    last_upload: Option<PathBuf>,
}

fn original() -> DriveFile {
    DriveFile {
        id: 1,
        chat_id: -7,
        name: "Тест.txt".into(),
        size: 3,
        date: 123,
        mine: true,
        caption: String::new(),
        unique_id: "remote-one".into(),
    }
}

fn fake() -> Fake {
    Fake {
        files: vec![(original(), b"one".to_vec())],
        indexed: 1,
        recent: true,
        fail: false,
        lose_reply: false,
        refused: false,
        fail_before_send: false,
        sends: 0,
        last_fresh: None,
        last_upload: None,
    }
}

impl Drive for Fake {
    fn account(&self) -> i64 {
        42
    }
    fn chat(&self) -> i64 {
        -7
    }
    fn page(&mut self, before: Option<i64>, query: &str) -> Result<DrivePage> {
        let mut files = self
            .files
            .iter()
            .take(self.indexed)
            .rev()
            .filter(|(f, _)| before.is_none_or(|id| f.id <= id) && f.caption.contains(query))
            .map(|(f, _)| f.clone());
        Ok(DrivePage {
            files: files.by_ref().take(2).collect(),
            next: files.next().map(|f| f.id),
        })
    }
    fn recent(&mut self) -> Result<Vec<DriveFile>> {
        Ok(if self.recent {
            self.files.iter().map(|(f, _)| f.clone()).collect()
        } else {
            Vec::new()
        })
    }
    fn info(&mut self, id: i64) -> Result<DriveFile> {
        self.files
            .iter()
            .find(|(f, _)| f.id == id)
            .map(|(f, _)| f.clone())
            .context(STALE)
    }
    fn fetch(&mut self, file: &DriveFile, path: &Path, fresh: bool) -> Result<blake3::Hash> {
        self.last_fresh = Some(fresh);
        if fresh && file.id == self.files.len() as i64 {
            ensure!(
                !self.last_upload.as_ref().is_some_and(|p| p.exists()),
                "TDLib still sees the upload source"
            );
        }
        let (_, data) = self.files.iter().find(|(f, _)| f == file).context(STALE)?;
        File::create_new(path)?.write_all(data)?;
        Ok(blake3::hash(data))
    }
    fn send(
        &mut self,
        path: &Path,
        caption: &str,
        checkpoint: &mut dyn FnMut() -> Result<()>,
    ) -> Result<DriveFile> {
        ensure!(!self.fail_before_send, "preliminary upload failed");
        checkpoint()?;
        self.sends += 1;
        if self.refused {
            anyhow::bail!(tfs_telegram::SyncStop::write_forbidden());
        }
        self.last_upload = Some(path.to_owned());
        ensure!(!self.fail, "simulated timeout");
        let data = fs::read(path)?;
        let next = DriveFile {
            id: self.files.len() as i64 + 1,
            name: path.file_name().unwrap().to_str().unwrap().into(),
            unique_id: blake3::hash(&data).to_string(),
            size: data.len() as u64,
            caption: caption.to_owned(),
            ..original()
        };
        self.files.push((next.clone(), data));
        ensure!(!self.lose_reply, "simulated lost reply after accepting");
        Ok(next)
    }
}

#[test]
fn late_history_receipt_is_reused_instead_of_resending() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let root = dir.path();
    let mut drive = fake();
    let mut ws = Workspace::default();
    let staged = stage(&mut ws, &mut drive, root)?;
    let sent = ws.put(&mut drive, root, 1, "remote-one", &staged)?.1;
    ws.release(&staged)?;
    drop(ws);
    let head = (sent.id, sent.unique_id.as_str());
    let old = (1, "remote-one");
    drive.lose_reply = true;
    assert!(restore_version(&mut drive, root, head, old, None, false, None).is_err());
    assert_eq!(drive.sends, 2);
    assert_eq!(drive.files.len(), 3);
    drive.lose_reply = false;
    let Restore::Published(recovered) =
        restore_version(&mut drive, root, head, old, None, false, None)?
    else {
        panic!("expected a receipt")
    };
    assert_eq!(recovered.id, 3);
    assert_eq!(drive.sends, 2);
    Ok(())
}

#[test]
fn restore_requires_specific_consent_and_rechecks_late_delivery() -> Result<()> {
    for case in ["retry", "refused", "other", "late", "corrupt"] {
        let dir = tempfile::tempdir()?;
        let root = dir.path();
        let mut drive = fake();
        let mut ws = Workspace::default();
        let staged = stage(&mut ws, &mut drive, root)?;
        let sent = ws.put(&mut drive, root, 1, "remote-one", &staged)?.1;
        ws.release(&staged)?;
        let head = (sent.id, sent.unique_id.as_str());
        let old = (1, "remote-one");
        drive.fail = !matches!(case, "other" | "late" | "corrupt");
        drive.lose_reply = !drive.fail;
        drive.recent = false;
        let attempt = |drive: &mut Fake, consent: Option<&str>| {
            restore_version(drive, root, head, old, None, false, consent)
        };
        assert!(attempt(&mut drive, None).is_err());
        drive.fail = false;
        drive.lose_reply = false;
        let Restore::Unconfirmed(ticket) = attempt(&mut drive, None)? else {
            panic!("missing consent request");
        };
        assert!(matches!(attempt(&mut drive, None)?, Restore::Unconfirmed(t) if t==ticket));
        assert!(attempt(&mut drive, Some("wrong")).is_err());
        // A ticket cannot authorize a different snapshot.
        drive.files[0].1 = b"bad".to_vec();
        assert!(attempt(&mut drive, Some(&ticket)).is_err());
        drive.files[0].1 = b"one".to_vec();
        assert_eq!(drive.sends, 2);
        drive.recent = true;
        match case {
            "other" => {
                drive.files[2].0.caption = drive.files[2].0.caption.replace(
                    &blake3::hash(b"one").to_string(),
                    &blake3::hash(b"two").to_string(),
                );
                drive.files[2].1 = b"two".to_vec();
            }
            "corrupt" => drive.files[2].1 = b"bad".to_vec(),
            "refused" => drive.refused = true,
            _ => {}
        }
        let result = attempt(&mut drive, Some(&ticket));
        if matches!(case, "retry" | "late") {
            assert!(matches!(result?, Restore::Published(file) if file.id==3));
            assert_eq!(drive.files[2].1, b"one");
            assert!(!pending(&drive, root, 1, 3)?);
        } else {
            assert!(result.is_err());
            assert!(pending(&drive, root, 1, 2)?);
        }
        assert_eq!(
            drive.sends,
            if matches!(case, "retry" | "refused") {
                3
            } else {
                2
            }
        );
    }
    Ok(())
}

#[test]
fn history_is_scoped_paginated_and_restores_by_appending() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let mut drive = fake();
    let hash = blake3::hash(b"one");
    let tree = "Test/nested/Тест.txt";
    drive.files[0].0.caption = format!("#TFS1 {hash}\n{tree}");
    for (id, tag) in [(2, "Test/other/Тест.txt"), (3, tree), (4, tree), (5, tree)] {
        let file = DriveFile {
            id,
            mine: id != 3,
            chat_id: if id == 4 { -8 } else { -7 },
            unique_id: format!("uid{id}"),
            caption: format!("#TFS1 {}\n{tag}", blake3::hash(b"two")),
            ..original()
        };
        drive.files.push((file, b"two".to_vec()));
    }
    drive.recent = false;
    drive.indexed = 5;
    let list = history(&mut drive, 5, "uid5")?;
    assert_eq!(list["files"].as_array().unwrap().len(), 2);
    assert_eq!(list["files"][0]["id"], 5);
    assert_eq!(list["files"][1]["id"], 1);
    let head = (5, "uid5");
    let old = (1, "remote-one");
    for wrong in [(2, "uid2"), (3, "uid3"), (4, "uid4"), (1, "changed"), head] {
        assert!(restore_version(&mut drive, dir.path(), head, wrong, None, false, None).is_err());
    }
    drive.files[0].1 = b"bad".to_vec();
    assert!(restore_version(&mut drive, dir.path(), head, old, None, false, None).is_err());
    drive.files[0].1 = b"one".to_vec();
    assert_eq!(drive.sends, 0);
    let before = drive.files.clone();
    let Restore::Published(sent) =
        restore_version(&mut drive, dir.path(), head, old, None, false, None)?
    else {
        panic!("expected a receipt")
    };
    assert_eq!(sent.id, 6);
    assert_eq!(drive.files[..5], before);
    assert_eq!(drive.files[5].1, b"one");
    assert_eq!(drive.last_fresh, Some(true));
    drive.recent = true;
    assert_eq!(history(&mut drive, 1, "remote-one")?["files"][0]["id"], 6);
    assert!(restore_version(&mut drive, dir.path(), head, old, None, false, None).is_err());
    assert!(
        restore_version(
            &mut drive,
            dir.path(),
            (6, &sent.unique_id),
            old,
            None,
            false,
            None,
        )
        .is_err()
    );
    assert_eq!(drive.sends, 1);
    assert_eq!(fs::read_dir(dir.path())?.count(), 1);
    Ok(())
}

#[test]
fn restricted_history_needs_consent_before_any_download_or_send() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let mut drive = fake();
    let file = &mut drive.files[0].0;
    file.name = "setup.AppX".into();
    file.caption = format!("#TFS1 {}\nTest/setup.AppX", blake3::hash(b"one"));
    let next = DriveFile {
        id: 2,
        unique_id: "second".into(),
        caption: format!("#TFS1 {}\nTest/setup.AppX", blake3::hash(b"two")),
        ..file.clone()
    };
    drive.files.push((next, b"two".to_vec()));
    let head = (2, "second");
    let old = (1, "remote-one");
    assert!(restore_version(&mut drive, dir.path(), head, old, None, false, None).is_err());
    assert_eq!(drive.last_fresh, None);
    assert_eq!(drive.sends, 0);
    assert!(
        matches!(restore_version(&mut drive, dir.path(), head, old, None, true, None)?, Restore::Published(file) if file.id==3)
    );
    Ok(())
}

#[test]
fn standalone_history_does_not_merge_equal_names_or_accept_a_broken_parent() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let mut drive = fake();
    drive.files.push((
        DriveFile {
            id: 2,
            unique_id: "different".into(),
            ..original()
        },
        b"abc".to_vec(),
    ));
    let mut ws = Workspace::default();
    let path = stage(&mut ws, &mut drive, dir.path())?;
    let (_, sent) = ws.put(&mut drive, dir.path(), 1, "remote-one", &path)?;
    ws.release(&path)?;
    let head = (sent.id, sent.unique_id.as_str());
    let old = (1, "remote-one");
    assert_eq!(
        history(&mut drive, head.0, head.1)?["files"]
            .as_array()
            .unwrap()
            .len(),
        2
    );
    assert!(
        restore_version(
            &mut drive,
            dir.path(),
            head,
            (2, "different"),
            None,
            false,
            None
        )
        .is_err()
    );
    drive.files[0].0.unique_id = "changed".into();
    assert!(
        restore_version(
            &mut drive,
            dir.path(),
            head,
            (1, "changed"),
            None,
            false,
            None
        )
        .is_err()
    );
    drive.files[0].0.unique_id = old.1.into();
    let Restore::Published(sent) =
        restore_version(&mut drive, dir.path(), head, old, None, false, None)?
    else {
        panic!("expected a receipt")
    };
    assert_eq!(sent.id, 4);
    assert_eq!(revision(&sent, -7).unwrap().parent, 3);
    assert_eq!(drive.files[3].1, b"one");
    Ok(())
}

fn stage(ws: &mut Workspace, drive: &mut Fake, root: &Path) -> Result<PathBuf> {
    let response = ws.stage(drive, root, 1, "remote-one")?;
    let path = PathBuf::from(response["path"].as_str().unwrap());
    assert!(!path.try_exists()?);
    assert_eq!(path.file_name().unwrap(), "Тест.txt");
    let mut output = OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(&path)?;
    output.write_all(b"new content")?;
    drop(output);
    assert!(path.canonicalize()?.starts_with(root.canonicalize()?));
    Ok(path)
}

#[test]
fn edited_document_keeps_its_original_nested_path() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let mut drive = fake();
    let tree = "Test/Images/Win 11/Тест.txt";
    drive.files[0].0.caption = format!("#TFS1 {}\n{tree}", blake3::hash(b"one"));
    let mut ws = Workspace::default();
    let path = stage(&mut ws, &mut drive, dir.path())?;
    let (_, mut sent) = ws.put(&mut drive, dir.path(), 1, "remote-one", &path)?;
    assert_eq!(sync::tree_path(&sent), Some(tree));
    assert!(revision(&sent, -7).is_some());
    sent.caption = sent.caption.replace("Images", "..");
    assert!(revision(&sent, -7).is_none());
    Ok(())
}

fn damaged_series(profile: &Path) -> Result<(Fake, PathBuf)> {
    let mut drive = fake();
    let mut ws = Workspace::default();
    let stage = stage(&mut ws, &mut drive, profile)?;
    let (_, confirmed) = ws.put(&mut drive, profile, 1, "remote-one", &stage)?;
    ws.release(&stage)?;
    drive.files.push((
        DriveFile {
            id: 3,
            name: "unrelated.txt".into(),
            unique_id: "unrelated".into(),
            ..original()
        },
        b"two".to_vec(),
    ));
    drive.files.push((
        DriveFile {
            id: 4,
            unique_id: "late".into(),
            ..confirmed
        },
        b"new content".to_vec(),
    ));
    let path = head_path(&paths::resolve(profile)?, &drive, 1);
    Ok((drive, Resent::path(&path)))
}

fn check_isolated(drive: &mut Fake, profile: &Path) -> Result<()> {
    let resolved = paths::resolve(profile)?;
    let catalog: Vec<_> = drive
        .files
        .iter()
        .filter(|(file, _)| visible(drive, &resolved, file))
        .map(|(file, _)| file.id)
        .collect();
    assert_eq!(catalog, [2, 3]);
    assert!(pending(drive, profile, 1, 2).is_err());
    assert!(!pending(drive, profile, 3, 3)?);
    // Both the recent history and paginated catalog should retain only the
    // confirmed tip and the unrelated file. A late retry must not take over.
    let ids = |page: &Value| {
        page["files"]
            .as_array()
            .unwrap()
            .iter()
            .map(|f| f["id"].as_i64().unwrap())
            .collect::<Vec<_>>()
    };
    drive.indexed = 1;
    assert_eq!(ids(&list(drive, profile, None)?), [3, 2]);
    drive.indexed = drive.files.len();
    let page = list(drive, profile, None)?;
    assert_eq!(ids(&page), [3]);
    assert_eq!(page["next"], 2);
    assert_eq!(ids(&list(drive, profile, Some(2))?), [2]);
    let mut ws = Workspace::default();
    let version = drive.files[1].0.unique_id.clone();
    let staged = ws.stage(drive, profile, 2, &version)?;
    let path = PathBuf::from(staged["path"].as_str().unwrap());
    fs::write(&path, b"unsent local edit")?;
    assert!(ws.put(drive, profile, 2, &version, &path).is_err());
    assert_eq!(fs::read(&path)?, b"unsent local edit");
    assert_eq!(drive.sends, 1);
    ws.release(&path)?;
    Ok(())
}

#[test]
fn malformed_retry_record_only_holds_back_its_own_series() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let (mut drive, note) = damaged_series(dir.path())?;
    for data in [vec![17], vec![], vec![0; 33]] {
        fs::write(&note, &data)?;
        check_isolated(&mut drive, dir.path())?;
        assert_eq!(fs::read(&note)?, data);
    }
    // Without a trustworthy head, don't substitute the older root either.
    fs::write(note.with_extension("head"), [0])?;
    assert_eq!(list(&mut drive, dir.path(), Some(2))?["files"], json!([]));
    Ok(())
}

#[cfg(windows)]
#[test]
fn locked_retry_record_recovers_without_restarting() -> Result<()> {
    use std::os::windows::fs::OpenOptionsExt;
    let dir = tempfile::tempdir()?;
    let (mut drive, note) = damaged_series(dir.path())?;
    fs::write(&note, [9; 32])?;
    let locked = OpenOptions::new().read(true).share_mode(0).open(&note)?;
    check_isolated(&mut drive, dir.path())?;
    drop(locked);
    assert_eq!(list(&mut drive, dir.path(), None)?["files"][0]["id"], 4);
    Ok(())
}

#[test]
fn private_download_version_upload_and_history_survive_reopening() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let profile = dir.path();
    let mut drive = fake();
    let mut ws = Workspace::default();
    let path = stage(&mut ws, &mut drive, profile)?;
    let (result, sent) = ws.put(&mut drive, profile, 1, "remote-one", &path)?;
    assert_eq!(sent.name, "Тест.txt");
    assert_eq!(result["digest"], blake3::hash(b"new content").to_string());
    assert_eq!(drive.files[0], (original(), b"one".to_vec()));
    assert_eq!(result["file"]["root"], 1);
    assert_eq!(result["file"]["parent"], 1);
    assert!(ws.put(&mut drive, profile, 1, "remote-one", &path).is_err());
    ws.release(&path)?;
    assert!(!path.exists());
    drop(ws);
    let mut ws = Workspace::default();
    let latest = list(&mut drive, profile, None)?;
    assert_eq!(latest["files"][0], result["file"]);
    assert_eq!(latest["files"][1]["parent"], 0);
    let download = ws.get(&mut drive, profile, sent.id, &sent.unique_id, true)?;
    assert_eq!(drive.last_fresh, Some(true));
    let path = PathBuf::from(download["path"].as_str().unwrap());
    assert_eq!(fs::read(&path)?, b"new content");
    assert_eq!(download["digest"], result["digest"]);
    assert!(
        ws.put(&mut drive, profile, sent.id, &sent.unique_id, &path)
            .is_err()
    );
    ws.release(&path)?;
    assert!(!path.exists());
    drive.recent = false;
    let stale = stage(&mut ws, &mut drive, profile)?;
    assert!(
        ws.put(&mut drive, profile, 1, "remote-one", &stale)
            .is_err()
    );
    assert_eq!(drive.sends, 1);
    drop(ws);
    assert!(!stale.exists());
    Ok(())
}

#[test]
fn rejects_stale_identity_foreign_chat_protected_names_and_undeclared_paths() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let profile = dir.path();
    let mut drive = fake();
    let mut ws = Workspace::default();
    assert!(ws.get(&mut drive, profile, 1, "stale", false).is_err());
    assert!(ws.stage(&mut drive, profile, 1, "stale").is_err());
    let other = profile.join("other.txt");
    fs::write(&other, b"other")?;
    assert!(
        ws.put(&mut drive, profile, 1, "remote-one", &other)
            .is_err()
    );
    assert!(ws.release(&other).is_err());
    assert_eq!(fs::read(&other)?, b"other");
    for bad in [
        DriveFile {
            mine: false,
            ..original()
        },
        DriveFile {
            chat_id: -9,
            ..original()
        },
        DriveFile {
            name: "../escape.txt".into(),
            ..original()
        },
        DriveFile {
            name: "Backup-xyz.tfsbackup".into(),
            ..original()
        },
        DriveFile {
            name: "Backup-xyz.TFSPART".into(),
            ..original()
        },
        DriveFile {
            name: "secret.tfskey".into(),
            ..original()
        },
        DriveFile {
            name: "linked.tfslink".into(),
            ..original()
        },
        DriveFile {
            caption: "#TFSVersion1_42 100 0 0".into(),
            ..original()
        },
    ] {
        drive.files[0].0 = bad;
        assert!(
            list(&mut drive, profile, None)?["files"]
                .as_array()
                .unwrap()
                .is_empty()
        );
        assert!(ws.get(&mut drive, profile, 1, "remote-one", false).is_err());
    }
    assert_eq!(drive.sends, 0);
    Ok(())
}

#[test]
fn rejects_hard_links_keys_and_racing_updates_and_never_resends_on_timeout() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let profile = dir.path();
    let mut drive = fake();
    let mut ws = Workspace::default();
    let path = stage(&mut ws, &mut drive, profile)?;
    let other = profile.join("link.txt");
    fs::hard_link(&path, &other)?;
    assert!(ws.put(&mut drive, profile, 1, "remote-one", &path).is_err());
    fs::remove_file(&other)?;
    fs::write(&path, b"TFSKEY01private")?;
    assert!(ws.put(&mut drive, profile, 1, "remote-one", &path).is_err());
    fs::write(&path, b"new")?;
    let external = DriveFile {
        id: 2,
        unique_id: "remote-two".into(),
        caption: format!(
            "{PREFIX}1 1 {} {}",
            blake3::hash(b"remote-one"),
            blake3::hash(b"two")
        ),
        ..original()
    };
    drive.files.push((external, b"bad".to_vec()));
    assert!(ws.get(&mut drive, profile, 2, "remote-two", false).is_err());
    assert_eq!(drive.last_fresh, Some(false));
    assert!(ws.put(&mut drive, profile, 1, "remote-one", &path).is_err());
    drive.recent = false;
    drive.indexed = 2;
    assert!(ws.put(&mut drive, profile, 1, "remote-one", &path).is_err());
    assert_eq!(drive.sends, 0);
    drive.files.pop();
    drive.fail = true;
    assert!(ws.put(&mut drive, profile, 1, "remote-one", &path).is_err());
    drive.fail = false;
    assert!(ws.put(&mut drive, profile, 1, "remote-one", &path).is_err());
    assert_eq!(drive.sends, 1);
    assert_eq!(fs::read(path)?, b"new");
    Ok(())
}

#[test]
fn original_sync_hash_mismatch_does_not_expose_a_bad_download() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let mut drive = fake();
    drive.files[0].0.caption = format!("#TFS1 {}\nTest/Тест.txt", blake3::hash(b"two"));
    let mut ws = Workspace::default();
    assert!(
        ws.get(&mut drive, dir.path(), 1, "remote-one", false)
            .is_err()
    );
    assert!(ws.leases.is_empty());
    assert_eq!(fs::read_dir(dir.path())?.count(), 0);
    Ok(())
}

#[test]
fn catalog_only_projects_eligible_documents_in_current_chat() {
    let mut file = original();
    assert_eq!(catalog_entry(&file, -7)["version"], file.unique_id);
    assert_eq!(catalog_entry(&file, -8), display(&file));
    file.mine = false;
    assert_eq!(catalog_entry(&file, -7), display(&file));
}

#[test]
fn shared_tree_is_read_only_scoped_and_path_checked() {
    let mut doc = original();
    doc.mine = false;
    let hash = blake3::hash(b"one");
    doc.caption = format!("#TFS1 {hash}\nTest/sub/{}", doc.name);
    let item = recovery_item(&doc, 55, false).unwrap();
    assert_eq!(item["tree"], "Test/sub/Тест.txt");
    assert_ne!(
        item["token"],
        recovery_item(&doc, 56, false).unwrap()["token"]
    );
    assert!(sync::tree_path(&doc).is_none());
    assert!(revision(&doc, -7).is_none());
    for name in [
        "script.wsf",
        "test.jse",
        "test.msix",
        "document.chm",
        "setup.MSIXBUNDLE",
        "setup.AppX",
        "view.settingcontent-ms",
        "code.xll",
    ] {
        let unsafe_file = DriveFile {
            name: name.into(),
            caption: format!("#TFS1 {hash}\nTest/{name}"),
            ..doc.clone()
        };
        assert!(recovery_item(&unsafe_file, 55, false).is_none());
        assert_eq!(
            recovery_item(&unsafe_file, 55, true).is_some(),
            sync::Rules::READ_SYNC.sync_path(name)
        );
    }
    for path in [
        "Test/../Тест.txt",
        "Test/C:/Тест.txt",
        "Test/other.txt",
        "Test/CON/Тест.txt",
        "Test/desktop.ini/Тест.txt",
    ] {
        doc.caption = format!("#TFS1 {hash}\n{path}");
        assert!(recovery_item(&doc, 55, true).is_none());
    }
    doc.caption = format!("#TFS1 {hash}\nTest/bad.Appx/Тест.txt");
    assert!(recovery_item(&doc, 55, false).is_none());
    assert!(recovery_item(&doc, 55, true).is_some());
}

#[test]
fn shadow_write_rejects_newer_sync_message_for_the_same_path() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let mut drive = fake();
    let tree = "Test/Images/Тест.txt";
    drive.files[0].0.caption = format!("#TFS1 {}\n{tree}", blake3::hash(b"one"));
    let mut ws = Workspace::default();
    let path = stage(&mut ws, &mut drive, dir.path())?;
    let other = DriveFile {
        id: 2,
        unique_id: "remote-two".into(),
        caption: format!("#TFS1 {}\n{tree}", blake3::hash(b"two")),
        ..original()
    };
    drive.files.push((other, b"two".to_vec()));
    drive.indexed = 2;
    drive.recent = false;
    assert_eq!(history(&mut drive, 1, "remote-one")?["files"][0]["id"], 2);
    let result = ws.put(&mut drive, dir.path(), 1, "remote-one", &path);
    assert!(
        result.is_err(),
        "write from v1 allowed despite visible v2, sends {}",
        drive.sends
    );
    Ok(())
}

#[test]
fn renamed_sqlite_cannot_replace_a_cloud_document() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let mut drive = fake();
    let mut ws = Workspace::default();
    let path = stage(&mut ws, &mut drive, dir.path())?;
    fs::write(&path, b"SQLite format 3\0protected content")?;
    assert!(
        ws.put(&mut drive, dir.path(), 1, "remote-one", &path)
            .is_err()
    );
    assert_eq!(drive.sends, 0);
    assert_eq!(fs::read(&path)?, b"SQLite format 3\0protected content");
    Ok(())
}

#[test]
fn lost_cloud_reply_is_reconciled_without_reposting_after_restart() -> Result<()> {
    for case in [
        "immediate",
        "delayed",
        "indexed",
        "edited",
        "replaced",
        "competing",
        "foreign",
        "body",
    ] {
        let dir = tempfile::tempdir()?;
        let root = dir.path();
        let mut drive = fake();
        drive.lose_reply = true;
        let mut ws = Workspace::default();
        let staged = stage(&mut ws, &mut drive, root)?;
        assert!(ws.put(&mut drive, root, 1, "remote-one", &staged).is_err());
        assert_eq!(fs::read(&staged)?, b"new content");
        ws.release(&staged)?;
        drop(ws);
        assert_eq!(drive.files.len(), 2);

        drive.lose_reply = false;
        match case {
            "delayed" => {
                drive.recent = false;
            }
            "indexed" => {
                drive.recent = false;
                drive.indexed = 2;
            }
            "replaced" => drive.files[1].0.caption.push_str("bad"),
            "foreign" => drive.files[1].0.mine = false,
            "body" => drive.files[1].1[1] ^= 1,
            "competing" => {
                let mut other = drive.files[1].clone();
                other.0.id += 1;
                drive.files.push(other);
            }
            _ => {}
        }
        let mut ws = Workspace::default();
        let staged = stage(&mut ws, &mut drive, root)?;
        if case == "edited" {
            fs::write(&staged, b"later edit!")?;
        }
        let result = ws.submit(&mut drive, root, 1, "remote-one", &staged, None);
        ws.release(&staged)?;
        assert_eq!(drive.sends, 1, "{case}");
        if matches!(case, "immediate" | "indexed" | "edited") {
            let (reply, file) = result?;
            assert_eq!(file, Some(drive.files[1].0.clone()));
            assert_eq!(reply["earlier"], case == "edited");
            assert_eq!(drive.last_fresh, Some(true));
        } else {
            if case == "delayed" {
                let (reply, file) = result?;
                assert!(file.is_none());
                assert!(reply["unconfirmed"].is_string());
            } else {
                assert!(result.is_err(), "{case}");
            }
        }
        if case == "delayed" {
            drive.recent = true;
            let staged = stage(&mut ws, &mut drive, root)?;
            assert_eq!(ws.put(&mut drive, root, 1, "remote-one", &staged)?.1.id, 2);
            ws.release(&staged)?;
            assert_eq!(drive.sends, 1);
        }
    }
    Ok(())
}

#[test]
#[cfg(windows)]
fn abandoned_writer_marker_does_not_stop_later_cloud_edits() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let root = dir.path();
    let mut drive = fake();
    let mut ws = Workspace::default();
    let path = stage(&mut ws, &mut drive, root)?;
    let lock = root.join("cloud-write.lock");
    File::create(&lock)?;
    let sent = ws.put(&mut drive, root, 1, "remote-one", &path)?.1;
    assert_eq!(sent.id, 2);
    assert_eq!(drive.sends, 1);
    Ok(())
}

#[test]
fn second_edit_after_lost_reply_uses_the_verified_first_edit_as_parent() -> Result<()> {
    replay_after_interruption(true)
}

#[test]
fn second_edit_after_confirmed_send_before_desktop_checkpoint_keeps_both_versions() -> Result<()> {
    replay_after_interruption(false)
}

fn replay_after_interruption(lost_reply: bool) -> Result<()> {
    let dir = tempfile::tempdir()?;
    let root = dir.path();
    let mut drive = fake();
    drive.lose_reply = lost_reply;
    let mut ws = Workspace::default();
    let path = stage(&mut ws, &mut drive, root)?;
    let result = ws.put(&mut drive, root, 1, "remote-one", &path);
    if lost_reply {
        assert!(result.is_err());
    } else {
        assert_eq!(result?.1.id, 2);
    }
    ws.release(&path)?;
    drop(ws);
    drive.lose_reply = false;
    let mut ws = Workspace::default();
    let path = stage(&mut ws, &mut drive, root)?;
    fs::write(&path, b"my new revision")?;
    let (response, base) = ws.submit(&mut drive, root, 1, "remote-one", &path, None)?;
    assert_eq!(response["earlier"], true);
    let base = base.unwrap();
    assert_eq!(base.id, 2);
    assert!(pending(&drive, root, 1, 1)?);
    assert!(!pending(&drive, root, 42, 42)?);
    assert_eq!(drive.sends, 1);
    ws.release(&path)?;
    // Restart at the boundary between the recovered document and the new write.
    drop(ws);
    let mut ws = Workspace::default();
    let value = ws.stage(&mut drive, root, base.id, &base.unique_id)?;
    let path = PathBuf::from(value["path"].as_str().unwrap());
    fs::write(&path, b"my new revision")?;
    let sent = ws.put(&mut drive, root, base.id, &base.unique_id, &path)?.1;
    assert_eq!(sent.id, 3);
    assert_eq!(revision(&sent, drive.chat()).unwrap().parent, 2);
    assert_eq!(drive.sends, 2);
    assert_eq!(drive.files[1].1, b"new content");
    assert_eq!(drive.files[2].1, b"my new revision");
    assert!(!pending(&drive, root, 1, sent.id)?);
    assert!(pending(&drive, root, 1, base.id)?);
    Ok(())
}

#[test]
fn timeout_without_visible_delivery_never_resends_on_a_new_lease() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let mut drive = fake();
    drive.fail = true;
    for _ in 0..3 {
        let mut ws = Workspace::default();
        let stage = stage(&mut ws, &mut drive, dir.path())?;
        assert!(
            ws.put(&mut drive, dir.path(), 1, "remote-one", &stage)
                .is_err()
        );
        ws.release(&stage)?;
        drive.fail = false;
        assert_eq!(drive.sends, 1);
    }
    Ok(())
}

#[test]
fn explicit_cloud_resend_is_bound_to_attempt_and_new_bytes_and_rechecks_delivery() -> Result<()> {
    for case in ["retry", "edit", "stale", "late", "refused"] {
        let dir = tempfile::tempdir()?;
        let root = dir.path();
        let mut drive = fake();
        drive.fail = case != "late";
        drive.lose_reply = case == "late";
        drive.recent = false;
        let mut ws = Workspace::default();
        let path = stage(&mut ws, &mut drive, root)?;
        assert!(ws.put(&mut drive, root, 1, "remote-one", &path).is_err());
        ws.release(&path)?;
        drive.fail = false;
        drive.lose_reply = false;
        let path = stage(&mut ws, &mut drive, root)?;
        fs::write(&path, b"next revision")?;
        let (reply, file) = ws.submit(&mut drive, root, 1, "remote-one", &path, None)?;
        assert!(file.is_none());
        let ticket = reply["unconfirmed"].as_str().unwrap();
        ws.release(&path)?;
        assert_eq!(drive.sends, 1);
        let path = stage(&mut ws, &mut drive, root)?;
        fs::write(
            &path,
            if case == "edit" {
                b"more revision"
            } else {
                b"next revision"
            },
        )?;
        drive.recent = true;
        drive.refused = case == "refused";
        let result = ws.submit(
            &mut drive,
            root,
            1,
            "remote-one",
            &path,
            Some(if case == "stale" { "invalid" } else { ticket }),
        );
        ws.release(&path)?;
        match case {
            "retry" => {
                assert_eq!(result?.1.unwrap().id, 2);
                assert_eq!(drive.sends, 2);
                assert_eq!(drive.files[1].1, b"next revision");
            }
            "late" => {
                let (reply, file) = result?;
                assert_eq!(reply["earlier"], true);
                assert_eq!(file.unwrap().id, 2);
                assert_eq!(drive.sends, 1);
            }
            _ => {
                assert!(result.is_err());
                let path = stage(&mut ws, &mut drive, root)?;
                let (reply, file) = ws.submit(&mut drive, root, 1, "remote-one", &path, None)?;
                assert!(file.is_none() && reply["unconfirmed"].is_string());
                assert_eq!(drive.sends, if case == "refused" { 2 } else { 1 });
            }
        }
    }
    Ok(())
}

#[test]
fn a_late_duplicate_after_an_approved_resend_stays_in_history() -> Result<()> {
    // The replaced attempt can hold the same or different bytes and can appear
    // before or after the approved one. Only our own attempt is excused.
    for (same, late_id, rival) in [
        (false, 2, false),
        (true, 2, false),
        (false, 4, false),
        (false, 2, true),
    ] {
        let dir = tempfile::tempdir()?;
        let root = dir.path();
        let mut drive = fake();
        drive.fail = true;
        let mut ws = Workspace::default();
        let path = stage(&mut ws, &mut drive, root)?;
        assert!(ws.put(&mut drive, root, 1, "remote-one", &path).is_err());
        ws.release(&path)?;
        drive.fail = false;
        let unrelated = DriveFile {
            id: 2,
            name: "other.txt".into(),
            unique_id: "other".into(),
            ..original()
        };
        drive.files.push((unrelated, b"abc".to_vec()));
        let mut attempt = |drive: &mut Fake, consent: Option<&str>| -> Result<_> {
            let path = stage(&mut ws, drive, root)?;
            if !same {
                fs::write(&path, b"next revision")?;
            }
            let result = ws.submit(drive, root, 1, "remote-one", &path, consent);
            ws.release(&path)?;
            result
        };
        let (reply, _) = attempt(&mut drive, None)?;
        let ticket = reply["unconfirmed"].as_str().unwrap().to_owned();
        let sent = attempt(&mut drive, Some(&ticket))?.1.unwrap();
        assert_eq!((sent.id, drive.sends), (3, 2));

        let bytes = if rival {
            b"from laptop"
        } else {
            b"new content"
        };
        let late = DriveFile {
            id: late_id,
            unique_id: "late".into(),
            size: 11,
            caption: format!(
                "{PREFIX}1 1 {} {}",
                blake3::hash(b"remote-one"),
                blake3::hash(bytes)
            ),
            ..original()
        };
        let late = (late, bytes.to_vec());
        if late_id == 2 {
            drive.files[1] = late;
        } else {
            drive.files.push(late);
        }
        drive.indexed = drive.files.len();
        // Explorer and the file list still offer the approved version.
        let page = list(&mut drive, root, None)?;
        let files = page["files"].as_array().unwrap();
        assert_eq!(files[0]["id"], sent.id);
        assert_eq!(files.iter().any(|f| f["version"] == "late"), rival);
        // Reload the replaced attempts from disk, as after a restart.
        let mut ws = Workspace::default();
        let value = ws.stage(&mut drive, root, sent.id, &sent.unique_id)?;
        let path = PathBuf::from(value["path"].as_str().unwrap());
        fs::write(&path, b"third revision")?;
        let result = ws.put(&mut drive, root, sent.id, &sent.unique_id, &path);
        ws.release(&path)?;
        if rival {
            assert!(result.is_err(), "another device's version was hidden");
            assert_eq!(drive.sends, 2);
            continue;
        }
        let third = result?.1;
        assert_eq!(revision(&third, -7).unwrap().parent, sent.id);
        assert_eq!(drive.sends, 3);
        for bytes in [&b"one"[..], b"new content", b"third revision"] {
            assert!(drive.files.iter().any(|(_, data)| data == bytes));
        }
        let versions = history(&mut drive, third.id, &third.unique_id)?;
        assert_eq!(versions["files"].as_array().unwrap().len(), 4);
        let Restore::Published(restored) = restore_version(
            &mut drive,
            root,
            (third.id, &third.unique_id),
            (late_id, "late"),
            None,
            false,
            None,
        )?
        else {
            panic!("expected a receipt")
        };
        assert_eq!(revision(&restored, -7).unwrap().parent, third.id);
        assert_eq!(drive.files.last().unwrap().1, b"new content");
    }
    Ok(())
}

#[test]
fn both_copies_of_a_lost_and_approved_send_settle_without_a_third() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let root = dir.path();
    let mut drive = fake();
    let mut ws = Workspace::default();
    let mut attempt = |drive: &mut Fake, consent: Option<&str>| -> Result<_> {
        let path = stage(&mut ws, drive, root)?;
        let result = ws.submit(drive, root, 1, "remote-one", &path, consent);
        ws.release(&path)?;
        result
    };
    // Telegram accepts both sends. Neither reply arrives, search lags behind.
    drive.lose_reply = true;
    drive.recent = false;
    assert!(attempt(&mut drive, None).is_err());
    let (reply, _) = attempt(&mut drive, None)?;
    let ticket = reply["unconfirmed"].as_str().unwrap().to_owned();
    assert!(attempt(&mut drive, Some(&ticket)).is_err());
    assert_eq!((drive.sends, drive.files.len()), (2, 3));
    drive.lose_reply = false;
    drive.recent = true;
    drive.indexed = 3;
    let (reply, found) = attempt(&mut drive, None)?;
    assert!(reply["unconfirmed"].is_null());
    assert_eq!(found.unwrap().id, 3);
    assert_eq!(drive.sends, 2);
    Ok(())
}

#[test]
fn rejected_cloud_write_or_failed_preupload_can_be_retried() -> Result<()> {
    for refused in [true, false] {
        let dir = tempfile::tempdir()?;
        let root = dir.path();
        let mut drive = fake();
        drive.refused = refused;
        drive.fail_before_send = !refused;
        let mut ws = Workspace::default();
        let path = stage(&mut ws, &mut drive, root)?;
        assert!(ws.put(&mut drive, root, 1, "remote-one", &path).is_err());
        ws.release(&path)?;
        assert_eq!(drive.files.len(), 1);
        drive.refused = false;
        drive.fail_before_send = false;
        let path = stage(&mut ws, &mut drive, root)?;
        let sent = ws.put(&mut drive, root, 1, "remote-one", &path)?.1;
        assert_eq!(sent.id, 2);
        ws.release(&path)?;
        // A crash between Rust's successful return and the desktop journal.
        let mut ws = Workspace::default();
        let path = stage(&mut ws, &mut drive, root)?;
        assert_eq!(ws.put(&mut drive, root, 1, "remote-one", &path)?.1, sent);
        assert_eq!(drive.files.len(), 2);
        ws.release(&path)?;
    }
    Ok(())
}
