use super::*;
use std::fs::OpenOptions;

struct Fake {
    files: Vec<(DriveFile, Vec<u8>)>,
    indexed: usize,
    recent: bool,
    fail: bool,
    sends: usize,
    last_fresh: Option<bool>,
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
        sends: 0,
        last_fresh: None,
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
        let files = self
            .files
            .iter()
            .take(self.indexed)
            .filter(|(f, _)| before.is_none_or(|id| f.id <= id) && f.caption.contains(query))
            .map(|(f, _)| f.clone())
            .collect();
        Ok(DrivePage { files, next: None })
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
        let (_, data) = self.files.iter().find(|(f, _)| f == file).context(STALE)?;
        File::create_new(path)?.write_all(data)?;
        Ok(blake3::hash(data))
    }
    fn send(&mut self, path: &Path, caption: &str) -> Result<DriveFile> {
        self.sends += 1;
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
        Ok(next)
    }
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
    let latest = list(&mut drive, None)?;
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
            list(&mut drive, None)?["files"]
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
    let item = recovery_item(&doc, 55).unwrap();
    assert_eq!(item["tree"], "Test/sub/Тест.txt");
    assert_ne!(item["token"], recovery_item(&doc, 56).unwrap()["token"]);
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
        assert!(recovery_item(&unsafe_file, 55).is_none());
    }
    for path in [
        "Test/../Тест.txt",
        "Test/C:/Тест.txt",
        "Test/other.txt",
        "Test/CON/Тест.txt",
        "Test/desktop.ini/Тест.txt",
        "Test/bad.Appx/Тест.txt",
    ] {
        doc.caption = format!("#TFS1 {hash}\n{path}");
        assert!(recovery_item(&doc, 55).is_none());
    }
}
