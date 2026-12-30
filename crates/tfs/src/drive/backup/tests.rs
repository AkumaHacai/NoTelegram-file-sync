use super::*;
use tempfile::tempdir;

mod restore08;
mod resume;
mod review;

#[derive(Default)]
struct Store {
    files: Vec<(DriveFile, Vec<u8>)>,
    fail_at: Option<usize>,
    throttle_at: Option<usize>,
}
impl Transport for Store {
    fn receipt(&mut self, saved: bool, name: &str, id: Option<i64>) -> Result<Option<DriveFile>> {
        Ok(self
            .files
            .iter()
            .find(|(f, _)| {
                f.chat_id == if saved { 0 } else { -15 }
                    && f.name == name
                    && id.is_none_or(|v| v == f.id)
            })
            .map(|(f, _)| f.clone()))
    }

    fn fetch_wrapped(
        &mut self,
        saved: bool,
        name: &str,
        hint: Option<i64>,
        dest: &Path,
    ) -> Result<()> {
        let chat = if saved { 0 } else { -15 };
        let (file, data) = self
            .files
            .iter()
            .find(|(f, _)| f.chat_id == chat && f.mine && f.name == name)
            .context("missing")?;
        assert_eq!(hint, Some(file.id));
        fs::write(dest, data)?;
        Ok(())
    }

    fn submit(
        &mut self,
        doc: &Upload<'_>,
        mark: &mut dyn FnMut(blake3::Hash) -> Result<()>,
    ) -> Result<DriveFile> {
        let path = doc.path;
        ensure!(self.fail_at != Some(self.files.len()), "offline");
        let data = fs::read(path)?;
        if let Some((_, bytes)) = doc.wrapped {
            assert_eq!(data, bytes);
        }
        mark(blake3::hash(&data))?;
        if self.throttle_at == Some(self.files.len()) {
            self.throttle_at = None;
            anyhow::bail!(tfs_telegram::SyncStop::retry_after(60));
        }
        let file = DriveFile {
            id: self.files.len() as i64 + 1,
            chat_id: if matches!(doc.wrapped, Some((true, _))) {
                0
            } else {
                -15
            },
            mine: true,
            name: path.file_name().unwrap().to_string_lossy().into_owned(),
            caption: doc.caption.into(),
            date: 1,
            size: data.len() as u64,
            unique_id: blake3::hash(&data).to_string(),
        };
        self.files.push((file.clone(), data));
        Ok(file)
    }
    fn info(&mut self, id: i64) -> Result<DriveFile> {
        Ok(self
            .files
            .get((id - 1) as usize)
            .context("missing")?
            .0
            .clone())
    }
    fn download(&mut self, file: &DriveFile, dest: &Path) -> Result<()> {
        let (current, data) = &self.files[(file.id - 1) as usize];
        ensure!(current == file);
        fs::write(dest, data)?;
        Ok(())
    }
}

fn job(root: &Path) -> Result<Job<'_>> {
    fs::create_dir(root)?;
    Ok(Job {
        rules: sync::Rules::BACKUP,
        live_sqlite: false,
        pre_skipped: 0,
        profile: root,
        chat: -15,
        account: 42,
        limit: (BLOCK_SIZE + BACKUP_OVERHEAD) as u64,
    })
}

fn cloud(saved: bool) -> key::Key {
    key::Key::Cloud {
        saved,
        password: zeroize::Zeroizing::new("backup test passphrase".into()),
    }
}

#[cfg(windows)]
#[test]
fn application_sources_back_up_but_cannot_receive_keys_or_restores() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let writer = job(&profile)?;
    let local = std::env::var_os("LOCALAPPDATA").unwrap();
    let fixture = tempfile::Builder::new()
        .prefix("NoTFS-appbackup-")
        .tempdir_in(local)?;
    let source = fixture.path().join("Packs");
    fs::create_dir(&source)?;
    fs::write(source.join("kick.wav"), b"sample")?;
    let plan = writer.preview(&source)?;
    let token = plan["token"].as_str().unwrap();
    let mut store = Store::default();
    let key = || key::Key::Local(dir.path().join("sample.tfskey"));
    let bad = fixture.path().join("bad.tfskey");
    assert!(
        writer
            .create(
                &mut store,
                &source,
                key::Key::Local(bad.clone()),
                token,
                &mut |_| Ok(())
            )
            .is_err()
    );
    assert!(!bad.exists() && store.files.is_empty());
    let (_, catalog) = writer.create(&mut store, &source, key(), token, &mut |_| Ok(()))?;
    let forbidden = fixture.path().join("restore");
    assert!(
        writer
            .restore(&mut store, &catalog, key(), &forbidden, None, &mut |_| Ok(
                ()
            ))
            .is_err()
    );
    assert!(!forbidden.exists());
    let dest = dir.path().join("restored");
    writer.restore(&mut store, &catalog, key(), &dest, None, &mut |_| Ok(()))?;
    assert_eq!(fs::read(dest.join("kick.wav"))?, b"sample");
    assert_eq!(fs::read_dir(source)?.count(), 1);
    Ok(())
}

#[test]
fn fresh_profile_restores_all_three_key_locations_without_source_or_cache() -> Result<()> {
    for (mode, in_saved_messages) in [
        ("local", None),
        ("saved", Some(true)),
        ("chat", Some(false)),
    ] {
        let recovery = tempdir()?;
        let file = recovery.path().join("offline.tfskey");
        let key = || in_saved_messages.map_or_else(|| key::Key::Local(file.clone()), cloud);
        let mut remote = Store::default();
        let original = tempdir()?;
        let profile = original.path().join("profile");
        let source = original.path().join("sample");
        fs::create_dir_all(source.join("nested"))?;
        fs::create_dir(source.join("empty"))?;
        fs::write(source.join("note.txt"), b"NoTFS sample\n")?;
        let bytes = (0..=255).collect::<Vec<u8>>();
        fs::write(source.join("nested/данные.bin"), &bytes)?;
        fs::write(source.join("nested/zero.txt"), [])?;
        let writer = job(&profile)?;
        let plan = writer.preview(&source)?;
        writer.create(
            &mut remote,
            &source,
            key(),
            plan["token"].as_str().unwrap(),
            &mut |_| Ok(()),
        )?;
        // Keep only the simulated messages and, for local mode, a separate key.
        original.close()?;
        assert!(!profile.exists() && !source.exists());
        assert_eq!(file.is_file(), mode == "local");
        let catalog = remote
            .files
            .iter()
            .find(|(f, _)| f.name.ends_with(".tfsbackup"))
            .context("missing catalog")?
            .0
            .clone();
        assert_eq!(key::displayed_mode(&catalog), mode);
        let fresh = recovery.path().join("fresh");
        let reader = job(&fresh)?;
        let dest = recovery.path().join("restored");
        let result = reader.restore(&mut remote, &catalog, key(), &dest, None, &mut |_| Ok(()))?;
        assert_eq!(result["files"], 3);
        assert_eq!(result["skipped"], 0);
        assert_eq!(fs::read(dest.join("note.txt"))?, b"NoTFS sample\n");
        assert_eq!(fs::read(dest.join("nested/данные.bin"))?, bytes);
        assert_eq!(fs::metadata(dest.join("nested/zero.txt"))?.len(), 0);
        assert_eq!(fs::read_dir(&dest)?.count(), 3);
        assert_eq!(fs::read_dir(dest.join("nested"))?.count(), 2);
        assert_eq!(fs::read_dir(dest.join("empty"))?.count(), 0);
        assert_eq!(fs::read_dir(&fresh)?.count(), 0);
    }
    Ok(())
}

#[test]
fn cloud_key_is_encrypted_before_upload_and_restores_without_local_key() -> Result<()> {
    for saved in [true, false] {
        let dir = tempdir()?;
        let profile = dir.path().join("profile");
        let job = job(&profile)?;
        let folder = dir.path().join("docs");
        fs::create_dir(&folder)?;
        fs::write(folder.join("input.txt"), b"content")?;
        let preview = job.preview(&folder)?;
        let mut store = Store::default();
        let (result, root) = job.create(
            &mut store,
            &folder,
            cloud(saved),
            preview["token"].as_str().unwrap(),
            &mut |_| Ok(()),
        )?;
        assert_eq!(store.files.len(), 3);
        assert_eq!(store.files[0].0.chat_id, job.chat);
        assert_eq!(root.chat_id, job.chat);
        assert_eq!(store.files.last().unwrap().0, root);
        assert_eq!(
            key::displayed_mode(&root),
            if saved { "saved" } else { "chat" }
        );
        let (key, data) = &store.files[1];
        let mode = if saved { "saved" } else { "chat" };
        assert_eq!(root.caption, format!("#TFSBackup1 {mode} {}", key.id));
        assert_eq!(key.chat_id, if saved { 0 } else { job.chat });
        assert_eq!(key.name, root.name.replace(".tfsbackup", ".tfswrapped"));
        assert!(data.starts_with(b"TFSWRP01"));
        assert_eq!(data.len(), 152);
        assert!(
            store
                .files
                .iter()
                .all(|(f, b)| !f.name.ends_with(".tfskey") && !b.starts_with(b"TFSKEY01"))
        );
        assert_eq!(fs::read_dir(&profile)?.count(), 0);
        let dest = dir.path().join("restore");
        assert!(
            job.restore(&mut store, &root, cloud(!saved), &dest, None, &mut |_| Ok(
                ()
            ))
            .is_err()
        );
        assert!(!dest.exists());
        let mut expected = result;
        expected["status"] = json!("restored");
        assert_eq!(
            job.restore(
                &mut store,
                &root,
                cloud(saved),
                &dest,
                None,
                &mut |_| Ok(())
            )?,
            expected
        );
        assert_eq!(fs::read(dest.join("input.txt"))?, b"content");
        assert_eq!(fs::read_dir(&profile)?.count(), 0);
        assert_eq!(fs::read_dir(dir.path())?.count(), 3);
    }
    Ok(())
}

#[test]
fn missing_key_confirmation_prevents_catalog_publication() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let job = job(&profile)?;
    let folder = dir.path().join("docs");
    fs::create_dir(&folder)?;
    fs::write(folder.join("input.txt"), b"content")?;
    let preview = job.preview(&folder)?;
    let mut store = Store {
        fail_at: Some(1),
        ..Default::default()
    };
    let error = job
        .create(
            &mut store,
            &folder,
            cloud(true),
            preview["token"].as_str().unwrap(),
            &mut |_| Ok(()),
        )
        .unwrap_err();
    assert!(!format!("{error:#}").contains("backup test passphrase"));
    assert_eq!(store.files.len(), 1);
    assert!(store.files[0].0.name.ends_with(".tfspart"));
    assert_eq!(fs::read_dir(&profile)?.count(), 0);
    let mut store = Store::default();
    let mut uploads = 0;
    let status = job.create(
        &mut store,
        &folder,
        cloud(true),
        preview["token"].as_str().unwrap(),
        &mut |event| {
            if event["stage"] == "upload" {
                uploads += 1;
            }
            ensure!(uploads < 3, "cancelled before catalog");
            Ok(())
        },
    );
    assert!(status.is_err());
    assert_eq!(store.files.len(), 2);
    assert!(store.files[1].0.name.ends_with(".tfswrapped"));
    assert_eq!(fs::read_dir(&profile)?.count(), 0);
    Ok(())
}

// The desktop integration test creates a fresh local server and imports this restored dump.
#[test]
#[ignore = "run via AdapterSmoke --database-test"]
fn database_export_roundtrip() -> Result<()> {
    let Some(dir) = std::env::var_os("TFS_DB_FIXTURE") else {
        return Ok(());
    };
    let dir = PathBuf::from(dir);
    ensure!(
        dir.starts_with(std::env::temp_dir())
            && dir
                .file_name()
                .unwrap()
                .to_string_lossy()
                .starts_with("NoTFS-db-")
    );
    let profile = dir.join("profile");
    let job = job(&profile)?;
    let source = dir.join("export");
    let dest = dir.join("restore");
    let plan = job.preview(&source)?;
    assert_eq!(plan["files"], 1);
    assert_eq!(plan["skipped"], 0);
    let mut store = Store::default();
    let (result, root) = job.create(
        &mut store,
        &source,
        cloud(true),
        plan["token"].as_str().unwrap(),
        &mut |_| Ok(()),
    )?;
    job.verify(&mut store, &root, cloud(true), &mut |_| Ok(()))?;
    let mut expected = result;
    expected["status"] = json!("restored");
    assert_eq!(
        job.restore(&mut store, &root, cloud(true), &dest, None, &mut |_| Ok(()))?,
        expected
    );
    let file = fs::read_dir(source)?.next().unwrap()?;
    assert_eq!(
        fs::read(dest.join(file.file_name()))?,
        fs::read(file.path())?
    );
    Ok(())
}

#[test]
fn boundaries_nested_empty_and_tamper() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let job = Job {
        pre_skipped: 2,
        ..job(&profile)?
    };
    let source = dir.path().join("docs");
    let key = dir
        .path()
        .join("Backup-1234567890abcdef1234567890abcdef.tfskey");
    let dest = dir.path().join("restored");
    fs::create_dir_all(source.join("01/empty"))?;
    fs::write(source.join("01/zero.txt"), [])?;
    fs::write(source.join("hidden.tfskey"), b"private")?;
    fs::write(source.join("02.pdf"), vec![77; BLOCK_SIZE])?;
    let mut random = vec![0; BLOCK_SIZE + 1];
    blake3::Hasher::new().finalize_xof().fill(&mut random);
    fs::write(source.join("01/测试.bin"), &random)?;
    let plan = job.preview(&source)?;
    assert_eq!(plan["files"], 3);
    assert_eq!(plan["skipped"], 1);
    let mut remote = Store::default();
    let mut events = vec![];
    let (result, _) = job.create(
        &mut remote,
        &source,
        key::Key::Local(key.clone()),
        plan["token"].as_str().unwrap(),
        &mut |e| {
            events.push(e);
            Ok(())
        },
    )?;
    assert_eq!(result["parts"], 2);
    assert_eq!(
        result["stored"],
        remote
            .files
            .iter()
            .map(|(_, data)| data.len())
            .sum::<usize>()
    );
    assert_eq!(remote.files[0].0.size, job.limit);
    assert!(remote.files[1].0.size < 1024);
    assert!(events.iter().any(|e| e["stage"] == "upload"));
    let root = remote.files.last().unwrap().0.clone();
    assert_eq!(result["catalog"], root.name);
    assert_eq!(
        key.with_extension("tfsbackup")
            .file_name()
            .unwrap()
            .to_str()
            .unwrap(),
        root.name
    );
    assert_eq!(fs::read_dir(&profile)?.count(), 0);
    let wrong = dir.path().join("wrong.tfskey");
    BackupCodec::create(&wrong)?;
    assert!(
        job.restore(
            &mut remote,
            &root,
            key::Key::Local(wrong.clone()),
            &dest,
            None,
            &mut |_| Ok(())
        )
        .is_err()
    );
    remote.files[1].1[17] ^= 1;
    assert!(
        job.restore(
            &mut remote,
            &root,
            key::Key::Local(key.clone()),
            &dest,
            None,
            &mut |_| Ok(())
        )
        .is_err()
    );
    assert!(!dest.exists());
    remote.files[1].1[17] ^= 1;
    let restored = job.restore(
        &mut remote,
        &root,
        key::Key::Local(key.clone()),
        &dest,
        None,
        &mut |_| Ok(()),
    )?;
    let mut expected = result;
    expected["status"] = json!("restoredWithSkips");
    expected["reused"] = json!({"parts":1,"bytes":remote.files[0].0.size});
    assert_eq!(restored, expected);
    assert_eq!(restored["skipped"], 3);
    assert_eq!(fs::read(dest.join("01/测试.bin"))?, random);
    assert!(dest.join("01/empty").is_dir());
    assert_eq!(dest.join("01/zero.txt").metadata()?.len(), 0);
    assert!(!dest.join("hidden.tfskey").exists());
    assert!(
        job.restore(
            &mut remote,
            &root,
            key::Key::Local(key.clone()),
            &dest,
            None,
            &mut |_| Ok(())
        )
        .is_err()
    );
    assert_eq!(fs::read_dir(&profile)?.count(), 0);
    Ok(())
}

#[test]
fn part_estimate_counts_overhead_and_never_splits_a_record() {
    let item = |size| Item {
        path: "data.bin".into(),
        directory: false,
        size,
        modified_ns: None,
    };
    let n = BLOCK_SIZE as u64;
    let overhead = BACKUP_OVERHEAD as u64;
    let limit = 2 * (n + overhead);
    assert_eq!(max_parts(&[item(0)], limit), 0);
    assert_eq!(max_parts(&[item(2 * n)], limit), 1);
    assert_eq!(max_parts(&[item(2 * n + 1)], limit), 2);
    assert_eq!(max_parts(&[item(n), item(n)], limit - 1), 2);
    for (bytes, free, premium) in [
        (1_000_000_000, 1, 1),
        (2_000_000_000, 2, 1),
        (4_000_000_000, 3, 2),
        (8_000_000_000, 5, 3),
    ] {
        assert_eq!(max_parts(&[item(bytes)], tfs_telegram::FREE_LIMIT), free);
        assert_eq!(max_parts(&[item(bytes)], PREMIUM_LIMIT), premium);
    }
}

#[test]
fn plan_changes_require_confirmation_before_creating_a_key_or_uploading() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let base = job(&profile)?;
    let folder = dir.path().join("docs");
    fs::create_dir(&folder)?;
    fs::write(folder.join("test.txt"), b"sample")?;
    let free = Job {
        limit: tfs_telegram::FREE_LIMIT,
        ..base.clone()
    };
    let premium = Job {
        limit: PREMIUM_LIMIT,
        ..base.clone()
    };
    let key = dir.path().join("key.tfskey");
    let mut store = Store::default();
    for (before, after) in [(&free, &premium), (&premium, &free)] {
        let plan = before.preview(&folder)?;
        let result = after.create(
            &mut store,
            &folder,
            key::Key::Local(key.clone()),
            plan["token"].as_str().unwrap(),
            &mut |_| Ok(()),
        );
        assert_eq!(result.unwrap_err().to_string(), CHANGED);
        assert!(!key.exists() && store.files.is_empty());
    }
    Ok(())
}

#[test]
fn stale_preview_wrong_chat_failed_send_and_key_location() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let job = job(&profile)?;
    let source = dir.path().join("docs");
    fs::create_dir(&source)?;
    let key = dir.path().join("new.tfskey");
    let original = source.join("test.zip");
    fs::write(&original, b"old")?;
    let plan = job.preview(&source)?;
    let token = plan["token"].as_str().unwrap();
    let mut remote = Store::default();
    assert!(
        job.create(
            &mut remote,
            &source,
            key::Key::Local(source.join("inside.tfskey")),
            token,
            &mut |_| Ok(())
        )
        .is_err()
    );
    let other = Job {
        chat: 0,
        ..job.clone()
    };
    assert!(
        other
            .create(
                &mut remote,
                &source,
                key::Key::Local(key.clone()),
                token,
                &mut |_| Ok(())
            )
            .is_err()
    );
    fs::write(&original, b"changed")?;
    assert!(
        job.create(
            &mut remote,
            &source,
            key::Key::Local(key.clone()),
            token,
            &mut |_| Ok(())
        )
        .is_err()
    );
    assert!(!key.exists() && remote.files.is_empty());
    let plan = job.preview(&source)?;
    let token = plan["token"].as_str().unwrap();
    remote.fail_at = Some(1);
    assert!(
        job.create(
            &mut remote,
            &source,
            key::Key::Local(key.clone()),
            token,
            &mut |_| Ok(())
        )
        .is_err()
    );
    assert!(key.exists());
    assert_eq!(remote.files.len(), 1);
    assert!(remote.files[0].0.name.ends_with(".tfspart"));
    assert_eq!(fs::read(&original)?, b"changed");
    assert_eq!(fs::read_dir(&profile)?.count(), 0);
    Ok(())
}

#[test]
fn encrypted_catalog_alone_preserves_empty_entries() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let job = job(&profile)?;
    let source = dir.path().join("docs");
    fs::create_dir_all(source.join("empty"))?;
    fs::write(source.join("zero.txt"), [])?;
    let key = dir.path().join("key.tfskey");
    let plan = job.preview(&source)?;
    assert_eq!(plan["maxParts"], 0);
    let mut store = Store::default();
    let (result, _) = job.create(
        &mut store,
        &source,
        key::Key::Local(key.clone()),
        plan["token"].as_str().unwrap(),
        &mut |_| Ok(()),
    )?;
    assert_eq!(result["parts"], 0);
    assert_eq!(store.files.len(), 1);
    let root = store.files[0].0.clone();
    let dest = dir.path().join("recovered");
    job.restore(
        &mut store,
        &root,
        key::Key::Local(key.clone()),
        &dest,
        None,
        &mut |_| Ok(()),
    )?;
    assert!(dest.join("empty").is_dir());
    assert_eq!(fs::metadata(dest.join("zero.txt"))?.len(), 0);
    Ok(())
}

#[test]
fn invalid_catalog_cannot_escape_or_cross_part_boundary() {
    let mut catalog = Catalog {
        version: 1,
        account: 3,
        chat: 0,
        tag: String::new(),
        skipped: 0,
        entries: vec![Entry {
            path: "../bad".into(),
            directory: false,
            size: 1,
            blocks: vec![Block {
                hash: "a".repeat(64),
                stored: 42,
            }],
        }],
        parts: vec![Part {
            id: 1,
            size: 42,
            uid: "x".into(),
        }],
    };
    assert!(catalog.validate().is_err());
    catalog.entries[0].path = "good.pdf".into();
    assert_eq!(catalog.validate().unwrap(), 1);
    catalog.parts[0].size = 41;
    assert!(catalog.validate().is_err());
}

#[test]
fn skipped_files_and_an_empty_subfolder_cannot_produce_a_false_success() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let job = job(&profile)?;
    let folder = dir.path().join("data");
    fs::create_dir_all(folder.join("empty"))?;
    fs::write(folder.join("private.tfskey"), b"ignored")?;
    assert!(job.preview(&folder).is_err());
    Ok(())
}

#[test]
fn missing_volume_never_publishes_partial_restore() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let job = job(&profile)?;
    let folder = dir.path().join("files");
    fs::create_dir(&folder)?;
    fs::write(folder.join("file.txt"), b"must not disappear")?;
    let token = job.preview(&folder)?;
    let key = dir.path().join("recovery.tfskey");
    let mut store = Store::default();
    let (_, catalog) = job.create(
        &mut store,
        &folder,
        key::Key::Local(key.clone()),
        token["token"].as_str().unwrap(),
        &mut |_| Ok(()),
    )?;
    store.files[0].0.id = 0;
    let dest = dir.path().join("restored");
    assert!(
        job.restore(
            &mut store,
            &catalog,
            key::Key::Local(key),
            &dest,
            None,
            &mut |_| Ok(())
        )
        .is_err()
    );
    assert!(!dest.exists());
    assert_eq!(fs::read(folder.join("file.txt"))?, b"must not disappear");
    Ok(())
}

#[test]
#[cfg(windows)]
fn busy_files_do_not_abort_or_leave_partial_entries() -> Result<()> {
    use std::os::windows::fs::OpenOptionsExt;
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let job = job(&profile)?;
    let folder = dir.path().join("work");
    fs::create_dir_all(folder.join("data"))?;
    fs::write(folder.join("readable.txt"), b"keep")?;
    fs::write(folder.join("data/exclusive.txt"), b"locked")?;
    fs::write(folder.join("range.bin"), vec![1; BLOCK_SIZE + 1])?;
    fs::write(folder.join("writer.txt"), b"writing")?;
    fs::write(folder.join("skip.tmp"), b"excluded")?;
    let _reader = File::open(folder.join("readable.txt"))?;
    let _exclusive = File::options()
        .read(true)
        .share_mode(0)
        .open(folder.join("data/exclusive.txt"))?;
    let preview = job.preview(&folder)?;
    let range = File::open(folder.join("range.bin"))?;
    range.lock()?;
    let mut writer = File::options()
        .append(true)
        .open(folder.join("writer.txt"))?;
    let mut store = Store::default();
    let key = || key::Key::Local(dir.path().join("test.tfskey"));
    let (result, root) = job.create(
        &mut store,
        &folder,
        key(),
        preview["token"].as_str().unwrap(),
        &mut |event| {
            if event["stage"] == "upload" {
                writer.write_all(b"more")?;
            }
            Ok(())
        },
    )?;
    assert_eq!(
        result["busy"],
        json!(["data/exclusive.txt", "range.bin", "writer.txt"])
    );
    assert_eq!(result["skipped"], 4);
    assert_eq!(result["files"], 1);
    assert_eq!(result["bytes"], 4);
    let dest = dir.path().join("restore");
    let restored = job.restore(&mut store, &root, key(), &dest, None, &mut |_| Ok(()))?;
    assert_eq!(restored["skipped"], 4);
    assert_eq!(fs::read(dest.join("readable.txt"))?, b"keep");
    for path in ["data/exclusive.txt", "range.bin", "writer.txt", "skip.tmp"] {
        assert!(!dest.join(path).exists());
    }
    drop((_exclusive, range, writer));
    let second_key = || key::Key::Local(dir.path().join("retry.tfskey"));
    let retry = job.preview(&folder)?;
    let (complete, second) = job.create(
        &mut store,
        &folder,
        second_key(),
        retry["token"].as_str().unwrap(),
        &mut |_| Ok(()),
    )?;
    assert_eq!(complete["files"], 4);
    assert_ne!(root.name, second.name);
    let dest2 = dir.path().join("retry");
    job.restore(&mut store, &second, second_key(), &dest2, None, &mut |_| {
        Ok(())
    })?;
    for path in [
        "data/exclusive.txt",
        "range.bin",
        "writer.txt",
        "readable.txt",
    ] {
        assert_eq!(fs::read(dest2.join(path))?, fs::read(folder.join(path))?);
    }
    assert!(!dest.join("writer.txt").exists());
    Ok(())
}

#[test]
#[cfg(windows)]
fn busy_only_does_not_create_a_key_or_publish_an_empty_backup() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let job = job(&profile)?;
    let folder = dir.path().join("work");
    fs::create_dir_all(folder.join("empty"))?;
    let writer = File::create(folder.join("busy.txt"))?;
    let preview = job.preview(&folder)?;
    let key = dir.path().join("test.tfskey");
    let mut store = Store::default();
    let result = job.create(
        &mut store,
        &folder,
        key::Key::Local(key.clone()),
        preview["token"].as_str().unwrap(),
        &mut |_| Ok(()),
    );
    assert!(
        result
            .unwrap_err()
            .to_string()
            .starts_with("Все файлы заняты")
    );
    assert!(store.files.is_empty() && !key.exists());
    drop(writer);
    let plan = job.preview(&folder)?;
    let (result, _) = job.create(
        &mut store,
        &folder,
        key::Key::Local(key),
        plan["token"].as_str().unwrap(),
        &mut |_| Ok(()),
    )?;
    assert_eq!(result["files"], 1);
    assert_eq!(result["skipped"], 0);
    Ok(())
}

#[test]
#[cfg(windows)]
fn busy_file_does_not_hide_changes_to_a_packed_file() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let job = job(&profile)?;
    let folder = dir.path().join("work");
    fs::create_dir(&folder)?;
    let _writer = File::create(folder.join("busy.txt"))?;
    let path = folder.join("saved.txt");
    fs::write(&path, b"one")?;
    let preview = job.preview(&folder)?;
    let mut store = Store::default();
    let result = job.create(
        &mut store,
        &folder,
        key::Key::Local(dir.path().join("test.tfskey")),
        preview["token"].as_str().unwrap(),
        &mut |event| {
            if event["stage"] == "upload" {
                fs::write(&path, b"changed")?;
            }
            Ok(())
        },
    );
    assert_eq!(result.unwrap_err().to_string(), CHANGED);
    assert!(
        store
            .files
            .iter()
            .all(|(file, _)| file.name.ends_with(".tfspart"))
    );
    Ok(())
}

#[test]
fn live_wal_backup_restores_commits_without_the_uncommitted_transaction() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let mut job = job(&profile)?;
    let folder = dir.path().join("documents");
    fs::create_dir_all(folder.join("data"))?;
    let path = folder.join("data/work.db");
    let db = rusqlite::Connection::open(&path)?;
    db.execute_batch("PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; CREATE TABLE items(value); INSERT INTO items VALUES(1);")?;
    assert!(job.preview(&folder).is_err());
    job.live_sqlite = true;
    let plan = job.preview(&folder)?;
    assert_eq!(plan["sqlite"], json!(["data/work.db"]));
    assert_eq!(plan["skipped"], 0);
    db.execute_batch(
        "INSERT INTO items VALUES(2); BEGIN IMMEDIATE; INSERT INTO items VALUES(99);",
    )?;
    let mut store = Store::default();
    let key = || key::Key::Local(dir.path().join("test.tfskey"));
    let (result, root) = job.create(
        &mut store,
        &folder,
        key(),
        plan["token"].as_str().unwrap(),
        &mut |event| {
            if event["stage"] == "upload" && !db.is_autocommit() {
                db.execute_batch("COMMIT;")?;
            }
            Ok(())
        },
    )?;
    assert_eq!(result["files"], 1);
    let dest = dir.path().join("restore");
    job.restore(&mut store, &root, key(), &dest, None, &mut |_| Ok(()))?;
    assert_eq!(fs::read_dir(dest.join("data"))?.count(), 1);
    let restored = rusqlite::Connection::open(dest.join("data/work.db"))?;
    assert_eq!(
        restored.query_row("PRAGMA integrity_check", [], |row| row.get::<_, String>(0))?,
        "ok"
    );
    assert_eq!(
        restored.query_row("SELECT sum(value) FROM items", [], |row| row
            .get::<_, i64>(0))?,
        3
    );
    assert_eq!(
        db.query_row("SELECT sum(value) FROM items", [], |row| row
            .get::<_, i64>(0))?,
        102
    );
    assert_eq!(fs::read_dir(profile)?.count(), 0);
    Ok(())
}

#[test]
fn verify_hot_wal_under_continuous_writes_and_detect_corruption() -> Result<()> {
    check_live_writes("WAL")
}

#[test]
#[cfg(windows)]
fn verify_hot_rollback_during_continuous_commits() -> Result<()> {
    check_live_writes("DELETE")
}

fn check_live_writes(mode: &str) -> Result<()> {
    use std::{sync::mpsc, thread, time::Duration};
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let mut job = job(&profile)?;
    job.live_sqlite = true;
    let folder = dir.path().join("work");
    fs::create_dir(&folder)?;
    let path = folder.join("ledger.sqlite");
    let source = rusqlite::Connection::open(&path)?;
    source.execute_batch(&format!(
        "PRAGMA journal_mode={mode}; PRAGMA wal_autocheckpoint=0;
        CREATE TABLE balances(id INTEGER PRIMARY KEY,n INTEGER);
        INSERT INTO balances VALUES(1,0),(2,1000000);
        CREATE TABLE padding(data BLOB); INSERT INTO padding VALUES(randomblob(8388608));",
    ))?;
    let (stop, waiting) = mpsc::channel::<()>();
    let (ready, started) = mpsc::sync_channel(0);
    let worker = thread::spawn(move || -> Result<()> {
        let writer = rusqlite::Connection::open(path)?;
        writer.execute_batch("PRAGMA wal_autocheckpoint=0; PRAGMA synchronous=NORMAL;")?;
        let mut commits = 0;
        while matches!(waiting.try_recv(), Err(mpsc::TryRecvError::Empty)) {
            writer.execute_batch("BEGIN IMMEDIATE; UPDATE balances SET n=n+1 WHERE id=1; UPDATE balances SET n=n-1 WHERE id=2; COMMIT;")?;
            commits += 1;
            if commits == 1 {
                ready.send(())?;
            }
            thread::sleep(Duration::from_millis(1));
        }
        Ok(())
    });
    started.recv_timeout(Duration::from_secs(10))?;
    let preview = job.preview(&folder)?;
    assert_eq!(preview["sqlite"], json!(["ledger.sqlite"]));
    let key = || key::Key::Local(dir.path().join("test.tfskey"));
    let mut store = Store::default();
    let (_, root) = job.create(
        &mut store,
        &folder,
        key(),
        preview["token"].as_str().unwrap(),
        &mut |_| Ok(()),
    )?;
    let mut events = 0;
    job.verify(&mut store, &root, key(), &mut |event| {
        assert_eq!(event["stage"], "verify");
        events += 1;
        Ok(())
    })?;
    assert!(events > 0);
    let dest = dir.path().join("restored");
    job.restore(&mut store, &root, key(), &dest, None, &mut |_| Ok(()))?;
    drop(stop);
    worker.join().unwrap()?;
    let restored = rusqlite::Connection::open(dest.join("ledger.sqlite"))?;
    let first = |db: &rusqlite::Connection| {
        db.query_row("SELECT n FROM balances WHERE id=1", [], |row| {
            row.get::<_, i64>(0)
        })
    };
    assert!(first(&restored)? > 0 && first(&restored)? < first(&source)?);
    assert_eq!(
        restored.query_row("SELECT sum(n) FROM balances", [], |row| row
            .get::<_, i64>(0))?,
        1000000
    );
    assert_eq!(
        restored.query_row("PRAGMA integrity_check", [], |row| row.get::<_, String>(0))?,
        "ok"
    );
    store.files[0].1[1] ^= 1;
    assert!(
        job.verify(&mut store, &root, key(), &mut |_| Ok(()))
            .is_err()
    );
    assert_eq!(fs::read_dir(profile)?.count(), 0);
    Ok(())
}

#[test]
fn verify_does_not_restore_scripts_or_accept_invalid_sqlite() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let job = job(&profile)?;
    let folder = dir.path().join("work");
    fs::create_dir(&folder)?;
    fs::write(folder.join("task.ps1"), "test only")?;
    for valid in [true, false] {
        if !valid {
            fs::write(folder.join("bad.db"), b"SQLite format 3\0broken")?;
        }
        let preview = job.preview(&folder)?;
        let mut store = Store::default();
        let key = || key::Key::Local(dir.path().join(format!("test-{valid}.tfskey")));
        let (_, root) = job.create(
            &mut store,
            &folder,
            key(),
            preview["token"].as_str().unwrap(),
            &mut |_| Ok(()),
        )?;
        assert_eq!(
            job.verify(&mut store, &root, key(), &mut |_| Ok(()))
                .is_ok(),
            valid
        );
        assert_eq!(fs::read_dir(&profile)?.count(), 0);
    }
    Ok(())
}

#[test]
fn backup_excludes_sqlite_with_journals_but_keeps_closed_databases() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let job = job(&profile)?;
    let folder = dir.path().join("work");
    fs::create_dir_all(folder.join("nested"))?;
    for path in [
        "main.db",
        "main.db-wal",
        "main.db-shm",
        "nested/log.sqlite",
        "nested/log.sqlite-journal",
        "main.sqlite3",
        "nested/main.db",
        "thumbs.db",
        "cookies.sqlite",
        "key4.db",
        "private.tfskey",
        "app.exe",
    ] {
        fs::write(folder.join(path), b"fixture")?;
    }
    let preview = job.preview(&folder)?;
    assert_eq!(preview["files"], 2);
    assert_eq!(preview["skipped"], 10);
    let excluded = preview["exclusions"].as_array().unwrap();
    for path in [
        "main.db",
        "main.db-wal",
        "main.db-shm",
        "nested/log.sqlite",
        "nested/log.sqlite-journal",
    ] {
        assert!(
            excluded
                .iter()
                .any(|e| e["path"] == path && e["reason"] == "database")
        );
    }
    let nested = folder.join("nested");
    fs::remove_file(nested.join("main.db"))?;
    assert!(
        job.preview(&nested)
            .unwrap_err()
            .to_string()
            .contains("База данных пропущена")
    );
    Ok(())
}

#[test]
fn backup_review_skip_and_consent_preserve_other_entries() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let job = job(&profile)?;
    let folder = dir.path().join("work");
    fs::create_dir(&folder)?;
    fs::write(folder.join("plain.txt"), b"normal file")?;
    fs::write(folder.join("sample.xll"), b"test fixture")?;
    fs::write(folder.join("journal.tmp"), b"test fixture")?;
    for name in [
        "notes.db",
        "cache.SQLITE",
        "tools.js",
        "build.PS1",
        "run.cmd",
        "test.bat",
    ] {
        assert!(!sync::allowed(name));
        fs::write(folder.join(name), name)?;
    }
    fs::create_dir(folder.join(".notes"))?;
    for i in 0..10 {
        fs::write(folder.join(".notes").join(format!("{i}.txt")), b"fixture")?;
    }
    let preview = job.preview(&folder)?;
    assert_eq!(preview["files"], 8);
    assert_eq!(preview["skipped"], 2);
    assert_eq!(
        preview["exclusions"],
        json!([
            {"path":".notes","directory":true,"reason":"service"},
            {"path":"journal.tmp","directory":false,"reason":"excluded"}
        ])
    );
    fs::rename(folder.join("journal.tmp"), folder.join("other.tmp"))?;
    assert_ne!(preview["token"], job.preview(&folder)?["token"]);
    fs::rename(folder.join("other.tmp"), folder.join("journal.tmp"))?;
    let mut store = Store::default();
    let key = dir.path().join("temp.tfskey");
    let key = || key::Key::Local(key.clone());
    let (_, root) = job.create(
        &mut store,
        &folder,
        key(),
        preview["token"].as_str().unwrap(),
        &mut |_| Ok(()),
    )?;
    let dest = dir.path().join("restore");
    let question = job.restore(&mut store, &root, key(), &dest, None, &mut |_| Ok(()))?;
    let restricted = ["sample.xll", "tools.js", "build.PS1", "run.cmd", "test.bat"];
    assert_eq!(
        question["restricted"].as_array().unwrap().len(),
        restricted.len()
    );
    for name in restricted {
        assert!(
            question["restricted"]
                .as_array()
                .unwrap()
                .contains(&json!(name))
        );
    }
    assert!(!dest.exists());
    for allow in [false, true] {
        let dest = dir.path().join(format!("restore-{allow}"));
        let answer = super::super::Decision {
            allow,
            token: question["token"].as_str().unwrap().to_owned(),
        };
        let result = job.restore(&mut store, &root, key(), &dest, Some(answer), &mut |_| {
            Ok(())
        })?;
        for name in restricted {
            assert_eq!(dest.join(name).exists(), allow);
            if allow {
                assert_eq!(fs::read(dest.join(name))?, fs::read(folder.join(name))?);
            }
        }
        for name in ["notes.db", "cache.SQLITE"] {
            assert_eq!(fs::read(dest.join(name))?, name.as_bytes());
        }
        assert_eq!(fs::read(dest.join("plain.txt"))?, b"normal file");
        assert_eq!(result["files"], if allow { 8 } else { 3 });
        assert_eq!(result["bytes"], if allow { 75 } else { 31 });
        if !allow {
            let paths = result["declinedPaths"].as_array().unwrap();
            assert_eq!(result["declined"], restricted.len());
            assert_eq!(paths.len(), restricted.len());
            assert!(restricted.iter().all(|name| paths.contains(&json!(name))));
            assert_eq!(result["status"], "restoredWithSkips");
        }
    }
    Ok(())
}

#[test]
fn optional_types_require_backup_consent_but_restore_after_rules_change() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let mut job = job(&profile)?;
    let folder = dir.path().join("input");
    let optional = [
        "setup.exe",
        ".gitignore",
        ".config/data.txt",
        "test.ps1",
        ".env.local",
    ];
    let never = [
        ".ssh/config",
        "session.session",
        "credentials.json",
        "key.tfskey",
        "run.lnk",
        "log.txt",
        "test.sqlite",
    ];
    for name in optional
        .iter()
        .chain(never.iter())
        .chain(["plain.bin"].iter())
    {
        let path = folder.join(name);
        fs::create_dir_all(path.parent().unwrap())?;
        fs::write(path, name)?;
    }
    job.rules = sync::Rules {
        databases: false,
        exclude: vec!["log.*".into()],
        ..sync::Rules::READ_BACKUP
    };
    let plan = job.preview(&folder)?;
    assert_eq!(plan["files"], 6, "{plan}");
    let key = dir.path().join("key.tfskey");
    let key = || key::Key::Local(key.clone());
    let mut store = Store::default();
    let token = plan["token"].as_str().unwrap();
    let mut other = job.clone();
    other.rules.exclude.push("no-matches".into());
    assert!(
        other
            .create(&mut store, &folder, key(), token, &mut |_| Ok(()))
            .is_err()
    );
    assert!(store.files.is_empty());
    let (_, catalog) = job.create(&mut store, &folder, key(), token, &mut |_| Ok(()))?;
    job.rules = sync::Rules::SYNC;
    let dest = dir.path().join("refuse");
    let prompt = job.restore(&mut store, &catalog, key(), &dest, None, &mut |_| Ok(()))?;
    assert!(!dest.exists());
    for name in optional {
        assert!(
            prompt["restricted"]
                .as_array()
                .unwrap()
                .contains(&json!(name))
        );
    }
    for allow in [false, true] {
        let path = if allow {
            dir.path().join("accept")
        } else {
            dest.clone()
        };
        let decision = super::super::Decision {
            allow,
            token: prompt["token"].as_str().unwrap().into(),
        };
        let r = job.restore(
            &mut store,
            &catalog,
            key(),
            &path,
            Some(decision),
            &mut |_| Ok(()),
        )?;
        assert_eq!(r["files"], if allow { 6 } else { 1 });
        for name in never {
            assert!(!path.join(name).exists(), "{name}");
        }
        for name in optional {
            assert_eq!(path.join(name).exists(), allow);
            if allow {
                assert_eq!(fs::read(path.join(name))?, name.as_bytes());
                #[cfg(windows)]
                assert!(
                    fs::read_to_string(path.join(format!("{name}:Zone.Identifier")))?
                        .contains("ZoneId=3")
                );
            }
        }
        assert_eq!(fs::read(path.join("plain.bin"))?, b"plain.bin");
    }
    Ok(())
}

#[test]
fn live_rollback_sqlite_restores_without_uncommitted_update_or_duplicate_sidecars() -> Result<()> {
    for mode in ["DELETE", "TRUNCATE", "PERSIST"] {
        let dir = tempdir()?;
        let profile = dir.path().join("profile");
        let mut job = job(&profile)?;
        let folder = dir.path().join("documents");
        fs::create_dir(&folder)?;
        let db_path = folder.join("ledger.sqlite3");
        let db = rusqlite::Connection::open(&db_path)?;
        db.execute_batch(&format!(
            "PRAGMA journal_mode={mode};
            CREATE TABLE balances(id INTEGER PRIMARY KEY,amount INTEGER);
            INSERT INTO balances VALUES(1,10),(2,90);
            BEGIN IMMEDIATE; UPDATE balances SET amount=999 WHERE id=1;"
        ))?;
        assert!(job.preview(&folder).is_err());
        job.live_sqlite = true;
        let preview = job.preview(&folder)?;
        assert_eq!(preview["sqlite"], json!(["ledger.sqlite3"]), "{mode}");
        let mut store = Store::default();
        let key = || key::Key::Local(dir.path().join("key.tfskey"));
        let (_, catalog) = job.create(
            &mut store,
            &folder,
            key(),
            preview["token"].as_str().unwrap(),
            &mut |e| {
                if e["stage"] == "upload" && !db.is_autocommit() {
                    db.execute_batch("COMMIT;")?;
                }
                Ok(())
            },
        )?;
        job.verify(&mut store, &catalog, key(), &mut |_| Ok(()))?;
        let dest = dir.path().join("restored");
        let result = job.restore(&mut store, &catalog, key(), &dest, None, &mut |_| Ok(()))?;
        assert_eq!(result["files"], 1);
        assert_eq!(fs::read_dir(&dest)?.count(), 1);
        let recovered = rusqlite::Connection::open(dest.join("ledger.sqlite3"))?;
        assert_eq!(
            recovered.query_row("PRAGMA integrity_check", [], |row| row.get::<_, String>(0))?,
            "ok"
        );
        let sum = |c: &rusqlite::Connection| {
            c.query_row("SELECT SUM(amount) FROM balances", [], |row| {
                row.get::<_, i64>(0)
            })
        };
        assert_eq!(sum(&recovered)?, 100);
        assert_eq!(sum(&db)?, 1089);
    }
    Ok(())
}

#[test]
#[cfg(windows)]
fn idle_open_sqlite_is_recognized_but_closed_database_bytes_are_preserved() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let mut job = job(&profile)?;
    job.live_sqlite = true;
    let folder = dir.path().join("docs");
    fs::create_dir(&folder)?;
    let path = folder.join("open.db");
    let db = rusqlite::Connection::open(&path)?;
    db.execute_batch("CREATE TABLE t(id INTEGER PRIMARY KEY);INSERT INTO t VALUES(71);")?;
    fs::write(folder.join("other.db"), b"unrelated format")?;
    assert_eq!(job.preview(&folder)?["sqlite"], json!(["open.db"]));
    let before = fs::read(&path)?;
    drop(db);
    assert_eq!(job.preview(&folder)?["sqlite"], json!([]));
    let mut store = Store::default();
    let key = || key::Key::Local(dir.path().join("key.tfskey"));
    let (_, catalog) = job.create(
        &mut store,
        &folder,
        key(),
        job.preview(&folder)?["token"].as_str().unwrap(),
        &mut |_| Ok(()),
    )?;
    let dest = dir.path().join("out");
    job.restore(&mut store, &catalog, key(), &dest, None, &mut |_| Ok(()))?;
    assert_eq!(fs::read(dest.join("open.db"))?, before);
    assert_eq!(fs::read(dest.join("other.db"))?, b"unrelated format");
    Ok(())
}

#[test]
fn backup_surfaces_server_database_and_respects_the_database_switch() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let mut job = job(&profile)?;
    let source = dir.path().join("example");
    fs::create_dir_all(source.join("data/base"))?;
    fs::write(source.join("data/base/135"), b"rows")?;
    fs::write(source.join("data/PG_VERSION"), b"17")?;
    fs::write(source.join("work.mdf"), b"data")?;
    fs::write(source.join("app.txt"), b"ok")?;
    let preview = job.preview(&source)?;
    assert_eq!(preview["server"], true);
    assert_eq!(preview["files"], 4);
    // A user filter on the marker cannot silently opt a raw data
    // directory into unattended backups.
    job.rules.exclude = vec!["pg_version".into(), "*.mdf".into()];
    assert_eq!(job.preview(&source)?["server"], true);
    job.rules.exclude.clear();
    job.rules.databases = false;
    let preview = job.preview(&source)?;
    assert_eq!(preview["files"], 1);
    assert_eq!(preview["server"], false);
    assert_eq!(preview["skipped"], 2);
    Ok(())
}

#[test]
fn sqlite_snapshot_waits_for_a_short_exclusive_commit() -> Result<()> {
    use std::time::Duration;

    let dir = tempdir()?;
    let root = dir.path().canonicalize()?;
    let path = root.join("ledger.db");
    let writer = rusqlite::Connection::open(&path)?;
    writer.execute_batch(
        "PRAGMA journal_mode=DELETE; CREATE TABLE ledger(n);
         BEGIN EXCLUSIVE; INSERT INTO ledger VALUES(42);",
    )?;
    let tmp = tempdir()?;
    // Keep the real SQLite lock until two attempts fail. Control the clock so
    // a busy runner cannot turn a short commit into a one-second timeout.
    let mut busy = 0;
    let snapshot = sqlite::snapshot_with_elapsed(&root, "ledger.db", tmp.path(), || {
        busy += 1;
        match busy {
            1 => Duration::from_millis(720),
            2 => {
                writer.execute_batch("COMMIT;").unwrap();
                Duration::from_millis(999)
            }
            _ => panic!("database still locked after commit"),
        }
    })?;
    assert_eq!(busy, 2);
    let mut file = snapshot.expect("a short commit must not skip the database");
    let restored = tmp.path().join("restored.db");
    std::io::copy(&mut file, &mut File::create(&restored)?)?;
    let copy = rusqlite::Connection::open(restored)?;
    assert_eq!(
        copy.query_row("SELECT n FROM ledger", [], |row| row.get::<_, i64>(0))?,
        42
    );
    Ok(())
}

#[test]
fn sqlite_exclusive_transaction_skips_one_file_then_restores_after_unlock() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let mut job = job(&profile)?;
    job.live_sqlite = true;
    let folder = dir.path().join("docs");
    fs::create_dir(&folder)?;
    let path = folder.join("locked.db");
    let db = rusqlite::Connection::open(&path)?;
    db.execute_batch("PRAGMA journal_mode=DELETE;CREATE TABLE t(id INTEGER PRIMARY KEY);INSERT INTO t VALUES(71);BEGIN EXCLUSIVE; INSERT INTO t VALUES(29);")?;
    fs::write(folder.join("readme.txt"), b"always")?;
    let mut store = Store::default();
    for pass in 0..2 {
        let key = || key::Key::Local(dir.path().join(format!("key{pass}.tfskey")));
        let plan = job.preview(&folder)?;
        let (result, catalog) = job.create(
            &mut store,
            &folder,
            key(),
            plan["token"].as_str().unwrap(),
            &mut |_| Ok(()),
        )?;
        let dest = dir.path().join(format!("out{pass}"));
        job.verify(&mut store, &catalog, key(), &mut |_| Ok(()))?;
        job.restore(&mut store, &catalog, key(), &dest, None, &mut |_| Ok(()))?;
        assert_eq!(fs::read(dest.join("readme.txt"))?, b"always");
        assert_eq!(fs::read_dir(&dest)?.count(), pass + 1);
        assert_eq!(result["files"], pass + 1);
        if pass == 0 {
            assert_eq!(result["busy"], json!(["locked.db"]));
            assert!(!dest.join("locked.db").try_exists()?);
            db.execute_batch("COMMIT;")?;
        } else {
            assert!(result["busy"].is_null());
            let recovered = rusqlite::Connection::open(dest.join("locked.db"))?;
            assert_eq!(
                recovered.query_row("PRAGMA integrity_check", [], |row| row.get::<_, String>(0))?,
                "ok"
            );
            assert_eq!(
                recovered.query_row("SELECT SUM(id) FROM t", [], |row| row.get::<_, i64>(0))?,
                100
            );
        }
    }
    Ok(())
}

#[test]
fn live_wal_with_nonstandard_name_is_one_complete_database() -> Result<()> {
    for name in ["index", "store.bin"] {
        let dir = tempdir()?;
        let profile = dir.path().join("profile");
        let mut job = job(&profile)?;
        let folder = dir.path().join("docs");
        fs::create_dir(&folder)?;
        let db = rusqlite::Connection::open(folder.join(name))?;
        db.execute_batch("PRAGMA journal_mode=WAL;PRAGMA wal_autocheckpoint=0; CREATE TABLE t(n); INSERT INTO t VALUES(71);")?;
        assert!(job.preview(&folder).is_err());
        job.live_sqlite = true;
        let preview = job.preview(&folder)?;
        assert_eq!(preview["sqlite"], json!([name]));
        assert_eq!(preview["files"], 1);
        let key = || key::Key::Local(dir.path().join("key.tfskey"));
        let mut store = Store::default();
        let (_, catalog) = job.create(
            &mut store,
            &folder,
            key(),
            preview["token"].as_str().unwrap(),
            &mut |_| Ok(()),
        )?;
        let dest = dir.path().join("out");
        job.verify(&mut store, &catalog, key(), &mut |_| Ok(()))?;
        job.restore(&mut store, &catalog, key(), &dest, None, &mut |_| Ok(()))?;
        assert_eq!(fs::read_dir(&dest)?.count(), 1);
        let recovered = rusqlite::Connection::open(dest.join(name))?;
        assert_eq!(
            recovered.query_row("SELECT n FROM t", [], |row| row.get::<_, i64>(0))?,
            71
        );
        assert_eq!(
            recovered.query_row("PRAGMA integrity_check", [], |row| row.get::<_, String>(0))?,
            "ok"
        );
    }
    Ok(())
}

#[test]
fn sqlite_refuses_linked_journal_without_publishing_a_catalog() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let mut job = job(&profile)?;
    job.live_sqlite = true;
    let folder = dir.path().join("docs");
    fs::create_dir(&folder)?;
    let path = folder.join("ledger.db");
    let db = rusqlite::Connection::open(&path)?;
    db.execute_batch(
        "PRAGMA journal_mode=DELETE;CREATE TABLE account(n);INSERT INTO account VALUES(31);",
    )?;
    let outside = dir.path().join("other.bin");
    fs::write(&outside, b"unrelated private data")?;
    fs::hard_link(&outside, folder.join("ledger.db-journal"))?;
    let mut store = Store::default();
    let preview = job.preview(&folder)?;
    assert_eq!(preview["sqlite"], json!(["ledger.db"]));
    let key = dir.path().join("key.tfskey");
    assert!(
        job.create(
            &mut store,
            &folder,
            key::Key::Local(key.clone()),
            preview["token"].as_str().unwrap(),
            &mut |_| Ok(())
        )
        .is_err()
    );
    assert!(store.files.is_empty() && !key.try_exists()?);
    assert_eq!(fs::read(outside)?, b"unrelated private data");
    Ok(())
}

#[test]
fn legacy_archives_still_validate_under_stricter_scan_preferences() {
    let mut catalog = Catalog {
        version: 1,
        account: 3,
        chat: 0,
        tag: String::new(),
        skipped: 0,
        entries: Vec::new(),
        parts: Vec::new(),
    };
    for (name, directory) in [
        ("gcloud", true),
        ("gcloud/profile.txt", false),
        ("local.env", false),
        ("_netrc", false),
        ("cache.db3", true),
        ("cache.db3/old.js", false),
        ("data.sqlite3", true),
        ("work.s3db-wal", false),
        ("access.accdb", true),
    ] {
        catalog.entries.push(Entry {
            path: name.into(),
            directory,
            size: 0,
            blocks: vec![],
        });
        assert_eq!(catalog.validate().unwrap_or(u64::MAX), 0, "{name}");
    }
    for name in [
        ".env",
        ".git",
        "../local.env",
        "secrets.json",
        "run.exe",
        "identity.tfskey",
        "name:stream.env",
        "a.dll",
        "dir.ps1",
    ] {
        catalog.entries.push(Entry {
            path: name.into(),
            directory: true,
            size: 0,
            blocks: vec![],
        });
        assert!(catalog.validate().is_err(), "{name}");
        catalog.entries.pop();
    }
}

#[test]
#[cfg(windows)]
fn declining_open_sqlite_snapshots_keeps_closed_databases_in_the_backup() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let mut job = job(&profile)?;
    let folder = dir.path().join("docs");
    fs::create_dir(&folder)?;
    let open = rusqlite::Connection::open(folder.join("idle.db"))?;
    open.execute_batch(
        "PRAGMA journal_mode=DELETE;CREATE TABLE account(n);INSERT INTO account VALUES(31);",
    )?;
    let wal = rusqlite::Connection::open(folder.join("active.sqlite"))?;
    wal.execute_batch("PRAGMA journal_mode=WAL;CREATE TABLE t(n);INSERT INTO t VALUES(41);")?;
    let closed = folder.join("closed.sqlite3");
    rusqlite::Connection::open(&closed)?
        .execute_batch("CREATE TABLE t(n);INSERT INTO t VALUES(51);")?;
    job.live_sqlite = true;
    let probe = job.preview(&folder)?;
    assert_eq!(probe["sqlite"], json!(["active.sqlite", "idle.db"]));
    job.live_sqlite = false;
    let preview = job.preview(&folder)?;
    assert_eq!(preview["files"], 1);
    let mut store = Store::default();
    let key = || key::Key::Local(dir.path().join("test.tfskey"));
    let (_, catalog) = job.create(
        &mut store,
        &folder,
        key(),
        preview["token"].as_str().unwrap(),
        &mut |_| Ok(()),
    )?;
    let dest = dir.path().join("restored");
    let result = job.restore(&mut store, &catalog, key(), &dest, None, &mut |_| Ok(()))?;
    assert_eq!(result["files"], 1);
    assert_eq!(fs::read_dir(&dest)?.count(), 1);
    assert_eq!(fs::read(&closed)?, fs::read(dest.join("closed.sqlite3"))?);
    Ok(())
}
