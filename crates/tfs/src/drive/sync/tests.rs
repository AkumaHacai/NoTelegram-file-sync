use super::*;
use tempfile::TempDir;

mod review;
mod rollback;

#[derive(Default)]
struct Fake {
    downloads: usize,
    group_pages: usize,
    recent_reads: usize,
    rival_on_send: bool,
    // Another device publishes this path when the chat has this many messages.
    rival: Option<(usize, String)>,
    traffic: usize,
    unindexed: BTreeSet<i64>,
    first_page: Option<usize>,
    history_reads: usize,
    interrupt_history: Option<usize>,
    stale_history: Option<usize>,
    stuck_history: bool,
    messages: Vec<(DriveFile, Vec<u8>)>,
    chat: i64,
    pages: usize,
    lost: bool,
    timeout_at: Option<i64>,
    write_forbidden: bool,
    throttle_at: Option<usize>,
    throttle_verification: bool,
    verifications: usize,
    cancel: bool,
    reject: bool,
    edit_on_send: Option<PathBuf>,
    offline: bool,
}

impl Fake {
    fn throttled() -> tfs_telegram::SyncStop {
        tfs_telegram::SyncStop::retry_after(60)
    }

    fn add(&mut self, relative: &str, data: &[u8]) {
        let hash = blake3::hash(data).to_hex().to_string();
        let file = DriveFile {
            id: self.messages.len() as i64 + 1,
            chat_id: self.chat,
            mine: true,
            name: relative.rsplit('/').next().unwrap().into(),
            caption: caption("Работа", relative, &hash),
            date: 1,
            unique_id: hash,
            size: data.len() as u64,
        };
        self.messages.push((file, data.to_vec()));
    }
}

impl Drive for Fake {
    fn history(&mut self, chat: i64, before: Option<i64>) -> Result<(DrivePage, usize)> {
        assert_eq!(chat, self.chat);
        self.recent_reads += usize::from(before.is_none());
        self.history_reads += 1;
        if self.interrupt_history == Some(self.history_reads) {
            anyhow::bail!(tfs_telegram::transfer::Cancelled);
        }
        if self.stale_history == Some(self.history_reads) {
            return Ok((
                DrivePage {
                    files: Vec::new(),
                    next: None,
                },
                0,
            ));
        }
        let mut next = None;
        let mut files = Vec::new();
        let mut scanned = 0;
        for (file, _) in self
            .messages
            .iter()
            .rev()
            .filter(|(file, _)| before.is_none_or(|id| file.id < id))
            .take(if before.is_none() {
                self.first_page.unwrap_or(50)
            } else {
                50
            })
        {
            next = Some(file.id);
            scanned += 1;
            if file.mine && file.caption != "#TFSPart1" {
                files.push(file.clone());
            }
        }
        if self.stuck_history {
            next = before.or(next);
        }
        Ok((DrivePage { files, next }, scanned))
    }

    fn group_page(&mut self, before: Option<i64>) -> Result<DrivePage> {
        self.group_pages += 1;
        let mut files = self
            .messages
            .iter()
            .rev()
            .map(|(f, _)| f)
            .filter(|f| !self.unindexed.contains(&f.id))
            .filter(|f| f.chat_id == self.chat && f.mine && before.is_none_or(|id| f.id <= id));
        Ok(DrivePage {
            files: files.by_ref().take(2).cloned().collect(),
            next: files.next().map(|f| f.id),
        })
    }
    fn missing(&mut self, ids: &[i64]) -> Result<BTreeSet<i64>> {
        ensure!(!self.offline, "network failure");
        Ok(ids
            .iter()
            .copied()
            .filter(|id| !self.messages.iter().any(|(f, _)| f.id == *id))
            .collect())
    }
    fn page(&mut self, before: Option<i64>) -> Result<DrivePage> {
        assert_eq!(self.chat, 0, "group history must not be read");
        self.pages += 1;
        let mut files = self
            .messages
            .iter()
            .rev()
            .filter(|(file, _)| before.is_none_or(|cursor| file.id <= cursor))
            .filter(|(file, _)| !self.unindexed.contains(&file.id))
            .map(|(file, _)| file.clone());
        Ok(DrivePage {
            files: files.by_ref().take(2).collect(),
            next: files.next().map(|f| f.id),
        })
    }

    fn send(
        &mut self,
        path: &Path,
        caption: &str,
        checkpoint: &mut dyn FnMut() -> Result<()>,
    ) -> Result<DriveFile> {
        if std::mem::take(&mut self.reject) {
            anyhow::bail!("staging failed");
        }
        checkpoint()?;
        if std::mem::take(&mut self.write_forbidden) {
            anyhow::bail!(tfs_telegram::SyncStop::write_forbidden());
        }
        if self.throttle_at == Some(self.messages.len()) {
            self.throttle_at = None;
            anyhow::bail!(Self::throttled());
        }
        if let Some(original) = self.edit_on_send.take() {
            assert_ne!(original, path, "sent from the live path");
            let modified = original.metadata()?.modified()?;
            fs::write(&original, b"version B")?;
            File::options()
                .write(true)
                .open(original)?
                .set_modified(modified)?;
        }
        if self.cancel {
            anyhow::bail!(tfs_telegram::transfer::Cancelled);
        }
        let (label, relative) = caption.split_once('\n').unwrap().1.split_once('/').unwrap();
        if self.rival_on_send {
            self.add(relative, b"concurrent edit");
        }
        if let Some((at, path)) = self.rival.clone()
            && at == self.messages.len()
        {
            self.add(&path, b"concurrent edit");
            for i in 0..self.traffic {
                self.add("part", b"unrelated");
                let noise = &mut self.messages.last_mut().unwrap().0;
                noise.mine = i % 2 == 0;
                noise.caption = "#TFSPart1".into();
            }
        }
        self.add(relative, &fs::read(path)?);
        let sent = &mut self.messages.last_mut().unwrap().0;
        sent.caption = super::caption(label, relative, &sent.unique_id);
        assert_eq!(sent.caption, caption);
        if self.timeout_at == Some(sent.id) {
            self.timeout_at = None;
            anyhow::bail!(tfs_telegram::SyncStop::timeout());
        }
        ensure!(!std::mem::take(&mut self.lost), "lost acknowledgement");
        Ok(sent.clone())
    }

    fn verify(&mut self, file: &DriveFile) -> Result<()> {
        self.verifications += 1;
        if std::mem::take(&mut self.throttle_verification) {
            anyhow::bail!(Self::throttled());
        }
        let (_, data) = self.messages.iter().find(|(f, _)| f == file).unwrap();
        ensure!(
            file.caption
                .lines()
                .next()
                .unwrap()
                .ends_with(&blake3::hash(data).to_string()),
            "hash mismatch"
        );
        Ok(())
    }

    fn download(&mut self, file: &DriveFile, dest: &Path) -> Result<blake3::Hash> {
        self.downloads += 1;
        let (expected, bytes) = &self.messages[file.id as usize - 1];
        assert_eq!(file, expected);
        fs::write(dest, bytes)?;
        Ok(blake3::hash(bytes))
    }
}

fn folder() -> Result<(TempDir, PathBuf, PathBuf)> {
    let temp = tempfile::tempdir()?;
    let profile = temp.path().join("profile");
    let root = temp.path().join("Работа");
    fs::create_dir(&profile)?;
    fs::create_dir(&root)?;
    Ok((temp, profile, root))
}

#[cfg(windows)]
#[test]
fn application_sources_require_explicit_consent_and_can_only_upload() -> Result<()> {
    let (_temp, profile, _) = folder()?;
    let local = std::env::var_os("LOCALAPPDATA").unwrap();
    let fixture = tempfile::Builder::new()
        .prefix("NoTFS-appdata-")
        .tempdir_in(local)?;
    let root = fixture.path().join("Работа");
    fs::create_dir(&root)?;
    fs::write(root.join("kick.wav"), b"sample")?;
    let ordinary: Request = serde_json::from_value(json!({"chat":0, "folder":root}))?;
    assert!(ordinary.folder.resolve().is_err());
    let request: Request =
        serde_json::from_value(json!({"chat":0, "folder":{"confirmed_read_only":root}}))?;
    let approved = request.folder.resolve()?;
    assert_eq!(approved, root.canonicalize()?);
    assert!(writable_root(&root, &profile, 41).is_err());
    assert!(import_root(&root, &profile, 41).is_err());
    let mut drive = Fake::default();
    drive.add("old.txt", b"unrelated file");
    assert!(run(&mut drive, &profile, 41, 0, &root, 100).is_err());
    let result = run_progress(
        &mut drive,
        &profile,
        41,
        0,
        &approved,
        Policy {
            resend: None,
            receive: false,
            snapshot: None,
            rules: &Rules::SYNC,
            retry: None,
            limit: 100,
            repair: true,
            approval: None,
            imports: None,
        },
        &mut |_| Ok(()),
    )?;
    assert_eq!(result["uploaded"], 1);
    assert_eq!(drive.downloads, 0);
    assert_eq!(fs::read_dir(&root)?.count(), 1);
    assert_eq!(fs::read(root.join("kick.wav"))?, b"sample");
    Ok(())
}

#[test]
fn saved_requires_opt_in_even_for_repair_and_can_receive_older_pages_later() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let request: Request = serde_json::from_value(json!({"chat":0, "folder":root, "repair":true}))?;
    assert!(!request.receive);
    let mut drive = Fake::default();
    drive.add("old/readme.txt", b"first page in time");
    drive.add("plain.pdf", b"personal");
    drive.messages[1].0.caption.clear();
    drive.add("other.txt", b"other folder");
    drive.messages[2].0.caption = caption("Other", "other.txt", &drive.messages[2].0.unique_id);
    drive.add("not-mine.txt", b"foreign");
    drive.messages[3].0.mine = false;
    drive.add("recent.txt", b"last page in time");
    drive.add("sample.xll", b"ask first");
    let check = |drive: &mut Fake, receive, repair, approval: Option<&str>| {
        run_progress(
            drive,
            &profile,
            41,
            0,
            &root,
            Policy {
                resend: None,
                receive,
                snapshot: None,
                rules: &Rules::SYNC,
                retry: None,
                limit: 100,
                repair,
                approval,
                imports: None,
            },
            &mut |_| Ok(()),
        )
    };
    // A truly empty root is now a publishable directory. An excluded-only
    // folder still must not start a search or send a marker.
    fs::write(root.join("desktop.ini"), b"private")?;
    let empty = check(&mut drive, request.receive, request.repair, None)?;
    assert_eq!(empty["uploaded"], 0);
    fs::remove_file(root.join("desktop.ini"))?;
    assert_eq!(
        (drive.pages, drive.recent_reads, drive.downloads),
        (0, 0, 0)
    );
    assert_eq!(empty["downloaded"], 0);
    assert_eq!(fs::read_dir(&root)?.count(), 0);
    fs::write(root.join("local.txt"), b"keep")?;
    assert_eq!(check(&mut drive, false, true, None)?["uploaded"], 1);
    let scheduled = check(&mut drive, false, false, None)?;
    assert_eq!(scheduled["downloaded"], 0);
    assert!(scheduled.get("restricted").is_none());
    // Verify the outgoing receipt, never any of the six remote-only documents.
    assert_eq!((drive.downloads, drive.verifications), (0, 1));
    assert_eq!(fs::read_dir(&root)?.count(), 1);
    let received = check(&mut drive, true, false, None)?;
    assert_eq!(received["downloaded"], 2);
    assert_eq!(
        fs::read(root.join("old/readme.txt"))?,
        b"first page in time"
    );
    assert_eq!(fs::read(root.join("recent.txt"))?, b"last page in time");
    assert_eq!(fs::read_dir(&root)?.count(), 3);
    let prompt = check(&mut drive, true, true, None)?;
    let token = prompt["token"].as_str().unwrap();
    drive.add("new.txt", b"do not receive");
    let disabled = check(&mut drive, false, true, Some(token))?;
    assert!(disabled.get("token").is_none());
    assert_eq!(drive.downloads, 2);
    assert!(!root.join("sample.xll").exists() && !root.join("new.txt").exists());
    assert_eq!(fs::read(root.join("recent.txt"))?, b"last page in time");
    Ok(())
}

#[test]
fn incoming_batch_checks_all_sizes_before_writing_and_retries_when_space_returns() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake::default();
    let free = tfs_agent::available_space(&root)?;
    for file in ["a.txt", "b.txt", "c.txt"] {
        drive.add(file, b"data");
        // A metadata-only simulation. Each file would fit on its own.
        drive.messages.last_mut().unwrap().0.size = free / 2;
    }
    let blocked = run(&mut drive, &profile, 41, 0, &root, u64::MAX)?;
    assert_eq!(blocked["downloaded"], 0);
    assert_eq!(blocked["skipped"], 3);
    assert_eq!(blocked["issues"][0]["reason"], "space");
    assert_eq!(drive.downloads, 0);
    assert_eq!(fs::read_dir(&root)?.count(), 0);
    for (doc, data) in &mut drive.messages {
        doc.size = data.len() as u64;
    }
    let resumed = run(&mut drive, &profile, 41, 0, &root, u64::MAX)?;
    assert_eq!(resumed["downloaded"], 3);
    assert_eq!(fs::read(root.join("a.txt"))?, b"data");
    Ok(())
}

#[test]
fn outbound_only_reconciles_a_lost_receipt_without_downloading_other_paths() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake {
        lost: true,
        ..Default::default()
    };
    drive.add("remote.txt", b"other");
    fs::write(root.join("local.txt"), b"mine")?;
    let send = |drive: &mut Fake| {
        run_progress(
            drive,
            &profile,
            41,
            0,
            &root,
            Policy {
                resend: None,
                receive: false,
                snapshot: None,
                rules: &Rules::SYNC,
                retry: None,
                limit: 100,
                repair: false,
                approval: None,
                imports: None,
            },
            &mut |_| Ok(()),
        )
    };
    assert_eq!(send(&mut drive)?["issues"][0]["reason"], "pending");
    assert_eq!(send(&mut drive)?["uploaded"], 0);
    assert_eq!(
        (drive.messages.len(), drive.downloads, drive.verifications),
        (2, 0, 1)
    );
    assert!(!root.join("remote.txt").exists());
    Ok(())
}

#[test]
fn folder_history_is_scoped_by_account_chat_and_root() -> Result<()> {
    let (temp, profile, root) = folder()?;
    let mut drive = Fake {
        chat: -7,
        ..Default::default()
    };
    let other = temp.path().join("Личное");
    let duplicate = temp.path().join("Другое").join("Работа");
    fs::create_dir(&other)?;
    fs::create_dir_all(&duplicate)?;
    fs::write(root.join("plan.txt"), b"first")?;
    fs::write(duplicate.join("plan.txt"), b"second")?;
    assert_eq!(
        folder_status(&mut drive, &profile, 41, -7, &root)?["state"],
        "new"
    );
    run(&mut drive, &profile, 41, -7, &root, 100)?;
    assert_eq!(
        folder_status(&mut drive, &profile, 41, -7, &root)?["state"],
        "known"
    );
    assert_eq!(
        folder_status(&mut drive, &profile, 41, -7, &duplicate)?["state"],
        "conflict"
    );
    assert!(run(&mut drive, &profile, 41, -7, &duplicate, 100).is_err());
    assert_eq!(drive.messages.len(), 1);
    assert_eq!(fs::read(duplicate.join("plan.txt"))?, b"second");
    assert_eq!(
        folder_status(&mut drive, &profile, 41, -7, &other)?["state"],
        "shared"
    );
    fs::write(other.join("plan.txt"), b"third")?;
    fs::write(other.join("notes.txt"), b"extra")?;
    run(&mut drive, &profile, 41, -7, &other, 100)?;
    assert_eq!(tree_path(&drive.messages[0].0), Some("Работа/plan.txt"));
    assert!(
        drive
            .messages
            .iter()
            .any(|(f, _)| tree_path(f) == Some("Личное/plan.txt"))
    );
    let new_profile = temp.path().join("new");
    fs::create_dir(&new_profile)?;
    assert_eq!(
        folder_status(&mut drive, &new_profile, 41, -7, &duplicate)?["state"],
        "existing"
    );
    let lower = temp.path().join("Копия").join("работа");
    fs::create_dir_all(&lower)?;
    assert_eq!(
        folder_status(&mut drive, &new_profile, 41, -7, &lower)?["state"],
        "conflict"
    );
    drive.messages.iter_mut().for_each(|(f, _)| f.mine = false);
    assert_eq!(
        folder_status(&mut drive, &profile, 42, -7, &duplicate)?["state"],
        "new"
    );
    drive.chat = -8;
    assert_eq!(
        folder_status(&mut drive, &profile, 41, -8, &duplicate)?["state"],
        "new"
    );
    assert_eq!(
        run(&mut drive, &profile, 41, -8, &duplicate, 100)?["uploaded"],
        1
    );
    Ok(())
}

#[test]
fn saved_does_not_download_another_local_folders_files() -> Result<()> {
    let (temp, profile, root) = folder()?;
    let mut drive = Fake::default();
    fs::write(root.join("private.txt"), b"private")?;
    run(&mut drive, &profile, 41, 0, &root, 100)?;
    let other = temp.path().join("Other").join("Работа");
    fs::create_dir_all(&other)?;
    assert!(run(&mut drive, &profile, 41, 0, &other, 100).is_err());
    assert!(fs::read_dir(other)?.next().is_none());
    assert_eq!(drive.messages.len(), 1);
    Ok(())
}

#[test]
fn restore_requires_unchanged_local_bytes_and_advances_sync_index() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake::default();
    let local = root.join("example.txt");
    fs::write(&local, b"current")?;
    run(&mut drive, &profile, 41, 0, &root, 100)?;
    let current = drive.messages[0].0.clone();
    let hash = blake3::hash(b"old");
    let previous = blake3::hash(current.unique_id.as_bytes());
    let sent = DriveFile {
        id: 2,
        size: 3,
        unique_id: "restored".into(),
        caption: format!("#TFSVersion1_1 1 {previous} {hash}\nРабота/example.txt"),
        ..current.clone()
    };
    let stage = profile.join("old.txt");
    fs::write(&stage, b"old")?;
    fs::write(&local, b"unsaved")?;
    assert!(
        restore_version(
            Some(&root),
            &profile,
            41,
            &current,
            &stage,
            hash,
            || panic!("published")
        )
        .is_err()
    );
    assert_eq!(fs::read(&local)?, b"unsaved");
    fs::write(&local, b"current")?;
    let waiting = restore_version(Some(&root), &profile, 41, &current, &stage, hash, || {
        Ok(Restore::Unconfirmed("consent".into()))
    })?;
    assert!(matches!(waiting, Restore::Unconfirmed(_)));
    assert_eq!(fs::read(&local)?, b"current");
    assert!(
        restore_version(Some(&root), &profile, 41, &current, &stage, hash, || {
            fs::write(&local, b"racing editor")?;
            Ok(Restore::Published(sent.clone()))
        })
        .is_err()
    );
    assert_eq!(fs::read(&local)?, b"racing editor");
    fs::write(&local, b"current")?;
    restore_version(Some(&root), &profile, 41, &current, &stage, hash, || {
        Ok(Restore::Published(sent.clone()))
    })?;
    assert_eq!(fs::read(&local)?, b"old");
    drive.messages.push((sent, b"old".to_vec()));
    let result = run(&mut drive, &profile, 41, 0, &root, 100)?;
    assert_eq!(result["uploaded"], 0);
    assert_eq!(result["conflicts"], 0);
    let (_second, profile, root) = folder()?;
    run(&mut drive, &profile, 42, 0, &root, 100)?;
    assert_eq!(fs::read(root.join("example.txt"))?, b"old");
    Ok(())
}

#[test]
fn automatic_batches_keep_each_document_recoverable() -> Result<()> {
    for (chat, count) in [(0, 19), (-7, 20), (0, 21), (-7, 65)] {
        let (_temp, profile, root) = folder()?;
        let mut drive = Fake {
            chat,
            ..Default::default()
        };
        for i in 0..count {
            fs::write(root.join(format!("{i}.txt")), format!("before {i}"))?;
        }
        let sync = |drive: &mut Fake| run(drive, &profile, 41, chat, &root, 100);
        assert_eq!(sync(&mut drive)?["uploaded"], count);
        let originals = drive.messages.clone();
        for i in 0..count {
            fs::write(
                root.join(format!("{i}.txt")),
                format!("updated content {i}"),
            )?;
        }
        assert_eq!(sync(&mut drive)?["uploaded"], count);
        assert_eq!(sync(&mut drive)?["uploaded"], 0);
        assert_eq!(drive.messages.len(), count * 2);
        assert_eq!(drive.messages[..count], originals);
        for (old, _) in &originals {
            let current = drive.messages[count..]
                .iter()
                .find(|(f, _)| f.name == old.name)
                .unwrap()
                .0
                .clone();
            let history = super::super::cloud::history(
                &mut SavedVersions(&mut drive),
                current.id,
                &current.unique_id,
            )?;
            let versions = history["files"].as_array().unwrap();
            assert_eq!(versions.len(), 2);
            assert_eq!(versions[0]["id"], current.id);
            assert_eq!(versions[1]["id"], old.id);
        }
        assert_eq!(drive.downloads, 0);
        // Restore a single document from the batch. It becomes a third version.
        let (old, bytes) = &originals[count / 2];
        let current = drive.messages[count..]
            .iter()
            .find(|(f, _)| f.name == old.name)
            .unwrap()
            .0
            .clone();
        let Restore::Published(recovered) = super::super::cloud::restore_version(
            &mut SavedVersions(&mut drive),
            &profile,
            (current.id, &current.unique_id),
            (old.id, &old.unique_id),
            Some(&root),
            false,
            None,
        )?
        else {
            panic!("Expected a verified restore")
        };
        assert_eq!(fs::read(root.join(&old.name))?, *bytes);
        let result = sync(&mut drive)?;
        assert_eq!(result["uploaded"], 0);
        assert_eq!(result["conflicts"], 0);
        assert_eq!(drive.messages.len(), count * 2 + 1);
        assert_eq!(drive.messages.last().unwrap().1, *bytes);
        assert_eq!(drive.messages[current.id as usize - 1].0, current);
        let history = super::super::cloud::history(
            &mut SavedVersions(&mut drive),
            recovered.id,
            &recovered.unique_id,
        )?;
        let versions = history["files"].as_array().unwrap();
        assert_eq!(versions.len(), 3);
        assert_eq!(versions[1]["id"], current.id);
        assert_eq!(versions[2]["id"], old.id);
    }
    Ok(())
}

#[test]
fn nested_folder_versions_restore_clean_without_feedback_or_clobber() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake::default();
    let local = root.join("Вложение").join("скан.pdf");
    fs::create_dir(root.join("Вложение"))?;
    fs::write(&local, b"0123456789")?;
    assert_eq!(run(&mut drive, &profile, 41, 0, &root, 100)?["uploaded"], 1);
    assert_eq!(run(&mut drive, &profile, 41, 0, &root, 100)?["uploaded"], 0);
    fs::write(&local, b"updated")?;
    assert_eq!(run(&mut drive, &profile, 41, 0, &root, 100)?["uploaded"], 1);
    drive.add("Вложение/скан.pdf", b"remote-edit");
    for _ in 0..2 {
        assert_eq!(
            run(&mut drive, &profile, 41, 0, &root, 100)?["conflicts"],
            1
        );
        assert_eq!(fs::read(&local)?, b"updated");
    }
    let (_second, fresh, empty) = folder()?;
    drive.pages = 0;
    assert_eq!(
        run(&mut drive, &fresh, 41, 0, &empty, 100)?["downloaded"],
        1
    );
    assert_eq!(drive.pages, 2);
    let restored = empty.join("Вложение").join("скан.pdf");
    assert_eq!(fs::read(&restored)?, b"remote-edit");
    drive.pages = 0;
    assert_eq!(
        run(&mut drive, &fresh, 41, 0, &empty, 100)?,
        json!({
            "ok":true,"uploaded":0,"downloaded":0,"conflicts":0,"skipped":0
        })
    );
    assert_eq!(drive.pages, 1);
    fs::remove_file(&restored)?;
    assert_eq!(
        run(&mut drive, &fresh, 41, 0, &empty, 100)?["downloaded"],
        0
    );
    assert!(!restored.exists());
    assert_eq!(drive.messages.len(), 3);
    Ok(())
}

#[test]
fn ignores_untagged_and_unsafe_input_and_validates_bytes_before_publication() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake::default();
    for name in [
        ".env",
        "file.tfskey",
        "backup.TFSWRAPPED",
        "shortcut.tfslink",
        "cache.key",
        "письмо.tmp",
        "empty",
        "renamed.pdf",
    ] {
        let body = match name {
            "empty" => "",
            "renamed.pdf" => "TFSKEY01abc",
            _ => "ignore",
        };
        fs::write(root.join(name), body)?;
    }
    fs::create_dir(root.join(".git"))?;
    fs::write(root.join(".git").join("secret"), b"private")?;
    for name in [
        "../outside",
        "CON.txt",
        "a:stream",
        ".ssh/file",
        "file.exe",
        "x\\y.txt",
    ] {
        drive.add(name, b"unknown");
    }
    drive.add("unrelated.pdf", b"abc");
    drive.messages.last_mut().unwrap().0.caption.clear();
    drive.add("other.txt", b"abc");
    drive.messages.last_mut().unwrap().0.chat_id = -12;
    drive.add("other-folder.txt", b"abc");
    drive.messages.last_mut().unwrap().0.caption =
        caption("Другая", "other-folder.txt", &"a".repeat(64));
    let stats = run(&mut drive, &profile, 41, 0, &root, 100)?;
    assert_eq!(stats["skipped"], 8);
    assert_eq!(stats["uploaded"], 1);
    assert_eq!(stats["downloaded"], 0);
    drive.add("bad.txt", b"abc");
    drive.messages.last_mut().unwrap().1 = b"xyz".to_vec();
    drive.add("valid.txt", b"data");
    let result = run(&mut drive, &profile, 41, 0, &root, 100)?;
    assert!(
        result["issues"]
            .as_array()
            .unwrap()
            .iter()
            .any(|issue| issue["relative"] == "bad.txt" && issue["reason"] == "download")
    );
    assert_eq!(fs::read(root.join("valid.txt"))?, b"data");
    assert!(!root.join("bad.txt").exists());
    assert!(!root.parent().unwrap().join("outside").exists());
    Ok(())
}

#[test]
fn group_push_is_scoped_and_uncertain_sends_are_not_repeated() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake {
        chat: -77,
        lost: true,
        ..Default::default()
    };
    fs::write(root.join("secret-name.txt"), b"document")?;
    assert_eq!(
        run(&mut drive, &profile, 41, -77, &root, 100)?["issues"][0]["reason"],
        "pending"
    );
    drive.lost = false;
    assert_eq!(
        run(&mut drive, &profile, 41, -77, &root, 100)?["conflicts"],
        0
    );
    assert_eq!(drive.messages.len(), 1);
    drive.messages[0].0.mine = false; // the other account is not the author
    assert_eq!(
        run(&mut drive, &profile, 42, -77, &root, 100)?["uploaded"],
        1
    );
    assert_eq!(
        run(&mut drive, &profile, 42, -77, &root, 100)?["uploaded"],
        0
    );
    drive.chat = -88;
    assert_eq!(
        run(&mut drive, &profile, 42, -88, &root, 100)?["uploaded"],
        1
    );
    assert_eq!(drive.pages, 0);
    for entry in fs::read_dir(&profile)? {
        assert!(!fs::read_to_string(entry?.path())?.contains("secret-name"));
    }
    Ok(())
}

#[test]
fn initial_collision_and_unsafe_selection_are_blocked() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake::default();
    fs::write(root.join("plan.txt"), b"local")?;
    drive.add("plan.txt", b"remote");
    let result = run(&mut drive, &profile, 41, 0, &root, 100)?;
    assert_eq!(result["conflicts"], 1);
    assert_eq!(result["uploaded"], 0);
    assert_eq!(result["downloaded"], 0);
    assert_eq!(fs::read(root.join("plan.txt"))?, b"local");
    assert!(run(&mut drive, &profile, 41, 0, root.parent().unwrap(), 100).is_err());
    fs::write(root.join("plan.txt"), b"remote")?;
    assert_eq!(
        run(&mut drive, &profile, 41, 0, &root, 100)?["conflicts"],
        0
    );
    assert_eq!(drive.messages.len(), 1);
    Ok(())
}

#[test]
fn interrupted_send_is_recovered_by_caption_and_corrupt_index_fails_closed() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake {
        lost: true,
        ..Default::default()
    };
    fs::write(root.join("a.txt"), b"file")?;
    assert_eq!(run(&mut drive, &profile, 41, 0, &root, 100)?["skipped"], 1);
    let log = index_path(&profile, 41, 0, &paths::resolve(&root)?)?.with_extension("log");
    fs::OpenOptions::new()
        .append(true)
        .open(&log)?
        .write_all(b"partial write")?;
    drive.lost = false;
    let report = run(&mut drive, &profile, 41, 0, &root, 100)?;
    assert_eq!(report["conflicts"], 0);
    assert_eq!(drive.messages.len(), 1);
    assert_eq!(fs::metadata(&log)?.len(), 0);
    fs::write(log.with_extension("json"), b"not an index")?;
    fs::write(root.join("b.txt"), b"new file")?;
    assert!(run(&mut drive, &profile, 41, 0, &root, 100).is_err());
    assert_eq!(drive.messages.len(), 1);
    Ok(())
}

#[cfg(windows)]
#[test]
fn cached_pass_does_not_open_an_unchanged_file() -> Result<()> {
    use std::os::windows::fs::OpenOptionsExt;
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake::default();
    let path = root.join("locked.txt");
    fs::write(&path, b"local")?;
    assert_eq!(run(&mut drive, &profile, 41, 0, &root, 100)?["uploaded"], 1);
    let lock = fs::OpenOptions::new()
        .read(true)
        .share_mode(0)
        .open(&path)?;
    assert_eq!(run(&mut drive, &profile, 41, 0, &root, 100)?["skipped"], 0);
    drive.add("locked.txt", b"remote");
    assert_eq!(run(&mut drive, &profile, 41, 0, &root, 100)?["skipped"], 1);
    drop(lock);
    drive.add("unrelated-1.txt", b"a");
    drive.add("unrelated-2.txt", b"b");
    assert_eq!(
        run(&mut drive, &profile, 41, 0, &root, 100)?["conflicts"],
        1
    );
    assert_eq!(fs::read(path)?, b"local");
    Ok(())
}

#[test]
fn temporary_files_and_live_database_parts_are_not_plain_chat_documents() {
    assert!(backup_allowed("legacy.lock", true, false));
    assert!(!backup_allowed("private.db", true, false));
    for name in [
        "lock.lck",
        "book.laccdb",
        "movie.partial",
        "main.sqlite3",
        "main.db-WAL",
        "main.sqlite3-shm",
        "main.db3-journal",
        "main.mdf",
        "main.ldf",
        "main.ibd",
        "text.swp",
    ] {
        assert!(!allowed(name), "{name}");
    }
    for name in [
        "text.docx",
        "photos.zip",
        "records.csv",
        "movie.mkv",
        "export.sql",
        "work.psd",
        "my-journal",
    ] {
        assert!(allowed(name), "{name}");
    }
}

#[test]
#[cfg(windows)]
fn busy_files_are_reported_and_retried_without_duplicate_uploads() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake::default();
    let busy = root.join("editing.docx");
    let range = root.join("locked.txt");
    fs::write(&busy, b"saved")?;
    fs::write(&range, b"lock")?;
    fs::write(root.join("other.txt"), b"keep")?;
    fs::write(root.join("temp.part"), b"skip")?;
    let writer = File::options().write(true).open(busy)?;
    let reader = File::open(range)?;
    reader.lock()?;
    let first = run(&mut drive, &profile, 41, 0, &root, 100)?;
    assert_eq!(first["uploaded"], 1);
    assert_eq!(first["skipped"], 3);
    let paths = first["busy"].as_array().unwrap();
    assert_eq!(paths.len(), 2);
    assert!(paths.contains(&json!("editing.docx")) && paths.contains(&json!("locked.txt")));
    drop((writer, reader));
    drive.add("incoming.txt", b"remote");
    let one = run_progress(
        &mut drive,
        &profile,
        41,
        0,
        &root,
        Policy {
            resend: None,
            receive: true,
            snapshot: None,
            rules: &Rules::SYNC,
            retry: Some(&["editing.docx".into()]),
            limit: 100,
            repair: false,
            approval: None,
            imports: None,
        },
        &mut |_| Ok(()),
    )?;
    assert_eq!(one["uploaded"], 1);
    assert_eq!(one["skipped"], 0, "an unrelated .part must not be scanned");
    assert_eq!(one["downloaded"], 0);
    assert!(!root.join("incoming.txt").exists());
    assert_eq!(drive.messages.last().unwrap().0.name, "editing.docx");
    let next = run(&mut drive, &profile, 41, 0, &root, 100)?;
    assert_eq!(next["uploaded"], 1);
    assert_eq!(next["downloaded"], 1);
    assert!(next.get("busy").is_none());
    assert_eq!(run(&mut drive, &profile, 41, 0, &root, 100)?["uploaded"], 0);
    assert_eq!(drive.messages.len(), 4);
    Ok(())
}

#[test]
fn group_repairs_only_confirmed_missing_messages_and_skips_manual_copies() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut fake = Fake {
        chat: -7,
        ..Default::default()
    };
    for n in 0..14 {
        fs::write(root.join(format!("{n}.txt")), b"sample")?;
    }
    let reconcile = |drive: &mut Fake| {
        run_progress(
            drive,
            &profile,
            41,
            -7,
            &root,
            Policy {
                resend: None,
                receive: true,
                snapshot: None,
                rules: &Rules::SYNC,
                retry: None,
                limit: 100,
                repair: true,
                approval: None,
                imports: None,
            },
            &mut |_| Ok(()),
        )
    };
    assert_eq!(reconcile(&mut fake)?["uploaded"], 14);
    fake.messages.clear();
    fake.offline = true;
    assert!(reconcile(&mut fake).is_err());
    assert!(fake.messages.is_empty());
    fake.offline = false;
    assert_eq!(reconcile(&mut fake)?["uploaded"], 14);
    assert_eq!(reconcile(&mut fake)?["uploaded"], 0);
    fake.add("manual.txt", b"123");
    fake.messages.last_mut().unwrap().0.caption.clear();
    fs::write(root.join("manual.txt"), b"123")?;
    let result = reconcile(&mut fake)?;
    assert_eq!(result["conflicts"], 1);
    assert_eq!(result["uploaded"], 0);
    assert_eq!(fake.messages.len(), 15);
    Ok(())
}

#[test]
fn group_existing_uploads_are_adopted_without_downloading_other_members_files() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut fake = Fake {
        chat: -7,
        ..Default::default()
    };
    fake.add("file.txt", b"same");
    fake.add("else.txt", b"skip");
    fs::write(root.join("file.txt"), b"same")?;
    let result = run(&mut fake, &profile, 41, -7, &root, 100)?;
    assert_eq!(result["uploaded"], 0);
    assert_eq!(result["downloaded"], 0);
    assert!(!root.join("else.txt").exists());
    Ok(())
}

#[test]
fn file_over_logical_ceiling_is_skipped() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut fake = Fake {
        chat: -7,
        ..Default::default()
    };
    fs::write(root.join("exact.bin"), [1; 100])?;
    fs::write(root.join("large.bin"), [1; 101])?;
    let result = run(&mut fake, &profile, 41, -7, &root, 100)?;
    assert_eq!(result["uploaded"], 1);
    assert_eq!(result["skipped"], 1);
    assert_eq!(
        result["issues"][0],
        json!({"relative":"large.bin","reason":"size"})
    );
    assert_eq!(fake.messages[0].0.name, "exact.bin");
    assert_eq!(fs::metadata(root.join("large.bin"))?.len(), 101);
    assert_eq!(run(&mut fake, &profile, 41, -7, &root, 101)?["uploaded"], 1);
    Ok(())
}

#[test]
fn comparison_distinguishes_prior_sync_from_a_verified_message() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut fake = Fake {
        chat: -7,
        ..Default::default()
    };
    fs::write(root.join("test.txt"), b"abcd")?;
    run(&mut fake, &profile, 41, -7, &root, 100)?;
    let result = compare(
        (&Rules::SYNC, None),
        &profile,
        41,
        -7,
        &root,
        std::iter::empty(),
        |_| None,
    )?;
    let index = Index::load(&index_path(&profile, 41, -7, &paths::resolve(&root)?)?)?;
    assert!(index.last_audit > 0);
    assert_eq!(result["lastAudit"], index.last_audit);
    assert_eq!(result["entries"][0]["state"], "indexed");
    assert_eq!(result["entries"][0]["message"], 0);
    Ok(())
}

#[test]
fn compare_requires_own_chat_and_digest_and_reports_changed_bytes() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut fake = Fake {
        chat: -7,
        ..Default::default()
    };
    fake.add("test.txt", b"1234");
    let file = &fake.messages[0].0;
    let path = root.join("test.txt");
    fs::write(&path, b"1234")?;
    let status = |chat: i64, file: &DriveFile| -> Result<Value> {
        Ok(compare(
            (&Rules::SYNC, None),
            &profile,
            41,
            chat,
            &root,
            std::iter::once(file),
            |_| None,
        )?["entries"][0]["state"]
            .clone())
    };
    assert_eq!(status(-7, file)?, "synced");
    assert_eq!(status(-8, file)?, "local");
    fs::write(&path, b"1235")?;
    assert_eq!(status(-7, file)?, "changed");
    let mut other = file.clone();
    other.caption.clear();
    assert_eq!(status(-7, &other)?, "similar");
    other.mine = false;
    assert_eq!(status(-7, &other)?, "local");
    Ok(())
}

#[test]
fn cloud_batch_reuses_journal_and_never_pulls_unrelated_messages() -> Result<()> {
    for chat in [0, -7] {
        let (_temp, profile, root) = folder()?;
        let mut drive = Fake {
            chat,
            ..Default::default()
        };
        drive.add("elsewhere.txt", b"remote");
        fs::create_dir(root.join("sub"))?;
        fs::write(root.join("sub/new.txt"), b"new")?;
        fs::write(root.join("tracked.txt"), b"editor replacement")?;
        fs::write(root.join("unsafe.tmp"), b"temp")?;
        fs::write(root.join("secret.txt"), b"TFSKEY01private")?;
        fs::hard_link(root.join("tracked.txt"), root.join("link.txt"))?;
        let mut batch: BTreeMap<_, _> = [
            "sub/new.txt",
            "unsafe.tmp",
            "secret.txt",
            "link.txt",
            "../outside",
        ]
        .into_iter()
        .map(|name| (name.to_owned(), 0))
        .collect();
        for expected in [1, 0] {
            let result = run_progress(
                &mut drive,
                &profile,
                41,
                chat,
                &root,
                Policy {
                    resend: None,
                    receive: true,
                    snapshot: None,
                    rules: &Rules::SYNC,
                    retry: None,
                    limit: 100,
                    repair: true,
                    approval: None,
                    imports: Some(&mut batch),
                },
                &mut |_| Ok(()),
            )?;
            assert_eq!(result["uploaded"], expected);
            assert_eq!(batch["sub/new.txt"], 2);
            assert_eq!(batch.values().filter(|v| **v > 0).count(), 1);
            assert!(!root.join("elsewhere.txt").exists());
            assert_eq!(drive.messages.len(), 2);
        }
    }
    Ok(())
}

#[test]
fn an_interrupted_import_reports_the_outage_and_keeps_confirmed_files() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake {
        chat: -7,
        ..Default::default()
    };
    let mut names = ["a.txt", "b.txt", "c.txt"].map(str::to_owned);
    names.sort_by_key(|name| key(name));
    for name in &names {
        fs::write(root.join(name), name)?;
    }
    let mut first = BTreeMap::from([(names[0].clone(), 0)]);
    manual_retry(&mut drive, &profile, &root, None, Some(&mut first))?;
    // Telegram accepts the second file, then the connection drops.
    drive.timeout_at = Some(2);
    let mut batch: BTreeMap<_, _> = names.iter().map(|name| (name.clone(), 0)).collect();
    let result = manual_retry(&mut drive, &profile, &root, None, Some(&mut batch))?;
    assert_eq!(drive.messages.len(), 2);
    let known = drive.messages[0].0.clone();
    let mut seen = std::collections::HashMap::new();
    let mut reply = |info: &dyn Fn(i64) -> Result<DriveFile>| {
        import_reply(("Работа", -7), batch.clone(), &result, &mut seen, info)
    };
    let kept = reply(&|_| Ok(known.clone()))?;
    assert_eq!(kept["retryConnection"], true);
    assert_eq!(kept["files"].as_array().unwrap().len(), 1);
    assert_eq!(kept["files"][0]["relative"], names[0]);
    assert_eq!(kept["issues"][0]["relative"], names[1]);
    assert_eq!(kept["issues"][0]["reason"], "pending");
    // A lookup timeout still returns the uncertain delivery.
    let offline = reply(&|_| Err(tfs_telegram::SyncStop::timeout().into()))?;
    assert_eq!(offline["retryConnection"], true);
    assert_eq!(offline["files"], json!([]));
    assert_eq!(offline["issues"], kept["issues"]);
    assert!(reply(&|_| Err(Fake::throttled().into())).is_err());
    // The next pass sends only the file that was never attempted.
    for _ in 0..2 {
        let next = manual_retry(&mut drive, &profile, &root, None, Some(&mut batch))?;
        assert!(next.get("retryConnection").is_none());
        assert!(batch.values().all(|id| *id > 0));
        assert_eq!(drive.messages.len(), 3);
    }
    Ok(())
}

#[test]
fn cloud_recovers_nested_ambiguous_receipts_and_distinguishes_same_basename() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake {
        chat: -7,
        lost: true,
        ..Default::default()
    };
    let mut paths = BTreeMap::new();
    for dir in ["Образы/Windows 11/Документы", "Другое/Документы"] {
        let path = format!("{dir}/Что делать если Secure Boot препятствует загрузке.txt");
        fs::create_dir_all(root.join(dir))?;
        fs::write(root.join(&path), dir)?;
        paths.insert(path, 0);
    }
    let run = |drive: &mut Fake, paths: &mut BTreeMap<String, i64>| {
        run_progress(
            drive,
            &profile,
            41,
            -7,
            &root,
            Policy {
                resend: None,
                receive: true,
                snapshot: None,
                rules: &Rules::SYNC,
                retry: None,
                limit: 1000,
                repair: true,
                approval: None,
                imports: Some(paths),
            },
            &mut |_| Ok(()),
        )
    };
    assert_eq!(run(&mut drive, &mut paths)?["uploaded"], 1);
    drive.lost = false;
    assert_eq!(run(&mut drive, &mut paths)?["uploaded"], 0);
    assert_eq!(run(&mut drive, &mut paths)?["uploaded"], 0);
    for (path, id) in paths {
        let remote = &drive.messages[usize::try_from(id - 1)?].0;
        assert_eq!(tree_path(remote), Some(format!("Работа/{path}").as_str()));
    }
    assert_eq!(drive.messages.len(), 2);
    Ok(())
}

#[test]
fn saved_restricted_requires_the_same_revision_and_explicit_consent() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake::default();
    drive.add("sample.xll", b"fixture");
    drive.add("safe.txt", b"safe");
    let result = run(&mut drive, &profile, 41, 0, &root, 100)?;
    assert_eq!(result["downloaded"], 1);
    assert!(!root.join("sample.xll").exists());
    let check = |drive: &mut Fake, approval: Option<&str>| {
        run_progress(
            drive,
            &profile,
            41,
            0,
            &root,
            Policy {
                resend: None,
                receive: true,
                snapshot: None,
                rules: &Rules::SYNC,
                retry: None,
                limit: 100,
                repair: true,
                imports: None,
                approval,
            },
            &mut |_| Ok(()),
        )
    };
    let first = check(&mut drive, None)?;
    assert_eq!(first["restricted"], json!(["sample.xll"]));
    #[cfg(windows)]
    let lock = {
        use std::os::windows::fs::OpenOptionsExt;
        File::options()
            .read(true)
            .share_mode(0)
            .open(root.join("safe.txt"))?
    };
    drive.add("sample.xll", b"changed");
    let second = check(&mut drive, first["token"].as_str())?;
    assert!(!root.join("sample.xll").exists());
    let saved = check(&mut drive, second["token"].as_str())?;
    assert_eq!(saved["downloaded"], 1);
    assert_eq!(saved["skipped"], 0, "approval re-read an unchanged file");
    #[cfg(windows)]
    drop(lock);
    assert_eq!(fs::read(root.join("sample.xll"))?, b"changed");
    assert_eq!(fs::read(root.join("safe.txt"))?, b"safe");
    Ok(())
}

#[test]
fn manual_recheck_hashes_equal_size_and_timestamp() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake {
        chat: -7,
        ..Default::default()
    };
    let path = root.join("plan.txt");
    fs::write(&path, b"ABC")?;
    let before = fs::metadata(&path)?.modified()?;
    run(&mut drive, &profile, 41, -7, &root, 100)?;
    fs::write(&path, b"XYZ")?;
    File::options()
        .write(true)
        .open(&path)?
        .set_modified(before)?;
    assert_eq!(fs::metadata(&path)?.modified()?, before);
    let result = run_progress(
        &mut drive,
        &profile,
        41,
        -7,
        &root,
        Policy {
            resend: None,
            receive: true,
            snapshot: None,
            rules: &Rules::SYNC,
            retry: None,
            limit: 100,
            repair: true,
            approval: None,
            imports: None,
        },
        &mut |_| Ok(()),
    )?;
    assert_eq!(result["uploaded"], 1);
    assert_eq!(drive.messages.last().unwrap().1, b"XYZ");
    Ok(())
}
#[test]
fn background_group_edit_refuses_newer_message() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut group = Fake {
        chat: -7,
        ..Default::default()
    };
    let path = root.join("article.txt");
    fs::write(&path, b"base")?;
    run_progress(
        &mut group,
        &profile,
        41,
        -7,
        &root,
        Policy {
            resend: None,
            receive: true,
            snapshot: None,
            rules: &Rules::SYNC,
            retry: None,
            limit: 100,
            repair: true,
            approval: None,
            imports: None,
        },
        &mut |_| Ok(()),
    )?;
    let reads = (group.group_pages, group.recent_reads);
    #[cfg(windows)]
    let lock = {
        use std::os::windows::fs::OpenOptionsExt;
        fs::OpenOptions::new()
            .read(true)
            .share_mode(0)
            .open(&path)?
    };
    for _ in 0..3 {
        let steady = run(&mut group, &profile, 41, -7, &root, 100)?;
        assert_eq!(steady["uploaded"], 0);
        assert_eq!(steady["skipped"], 0);
    }
    #[cfg(windows)]
    drop(lock);
    assert_eq!(
        reads,
        (group.group_pages, group.recent_reads),
        "idle scan queried group"
    );
    group.add("article.txt", b"other PC");
    fs::write(&path, b"my PC")?;
    let result = run(&mut group, &profile, 41, -7, &root, 100)?;
    assert_eq!(result["conflicts"], 1);
    assert_eq!(fs::read(path)?, b"my PC");
    assert_eq!(
        group.messages.len(),
        2,
        "stale sync wins over remote change: {result}"
    );
    Ok(())
}

#[test]
fn group_audit_rechecks_the_history_of_a_returning_file() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut group = Fake {
        chat: -7,
        ..Default::default()
    };
    let a = root.join("a.txt");
    let b = root.join("b.txt");
    fs::write(&a, b"old")?;
    run(&mut group, &profile, 41, -7, &root, 100)?;
    fs::remove_file(&a)?;
    group.add("a.txt", b"from another PC");
    for _ in 0..4 {
        group.add("other.txt", b"unrelated");
    }
    fs::write(&b, b"base")?;
    run(&mut group, &profile, 41, -7, &root, 100)?;
    let pages = group.group_pages;
    fs::write(&b, b"new base")?;
    let result = run(&mut group, &profile, 41, -7, &root, 100)?;
    assert_eq!(result["uploaded"], 1);
    assert_eq!(group.group_pages - pages, 1, "read past the edited file");
    fs::write(&a, b"restored locally")?;
    let result = run(&mut group, &profile, 41, -7, &root, 100)?;
    assert_eq!(result["conflicts"], 1, "{result}");
    assert_eq!(result["uploaded"], 0);
    assert_eq!(fs::read(&a)?, b"restored locally");
    Ok(())
}

#[test]
fn group_race_during_send_is_reported_without_retry() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut group = Fake {
        chat: -7,
        ..Default::default()
    };
    let path = root.join("report.txt");
    fs::write(&path, b"base")?;
    run(&mut group, &profile, 41, -7, &root, 100)?;
    fs::write(&path, b"our edit")?;
    group.rival_on_send = true;
    let result = run(&mut group, &profile, 41, -7, &root, 100)?;
    assert_eq!(result["conflicts"], 1);
    assert_eq!(group.messages.len(), 3);
    assert_eq!(group.messages[1].1, b"concurrent edit");
    assert_eq!(group.messages[2].1, b"our edit");
    assert_eq!(
        run(&mut group, &profile, 41, -7, &root, 100)?["uploaded"],
        0
    );
    Ok(())
}

#[test]
fn a_large_batch_reports_a_rival_before_it_leaves_recent_history() -> Result<()> {
    // The rival edits a file we have just sent, or one still waiting its turn.
    for (position, uploaded) in [(0, 65), (64, 64)] {
        let (_temp, profile, root) = folder()?;
        let mut group = Fake {
            chat: -7,
            ..Default::default()
        };
        let mut names: Vec<_> = (0..65).map(|i| format!("{i}.txt")).collect();
        for name in &names {
            fs::write(root.join(name), b"base")?;
        }
        run(&mut group, &profile, 41, -7, &root, 100)?;
        for name in &names {
            fs::write(root.join(name), b"our edit")?;
        }
        names.sort_by_key(|name| key(name));
        let contested = &names[position];
        group.rival = Some((65, contested.clone()));
        let result = run(&mut group, &profile, 41, -7, &root, 100)?;
        assert_eq!(result["conflicts"], 1, "{result}");
        assert_eq!(result["uploaded"], uploaded);
        assert_eq!(group.messages.len(), 66 + uploaded);
        let versions: Vec<_> = group
            .messages
            .iter()
            .filter(|(f, _)| f.name == *contested)
            .map(|(_, bytes)| bytes.as_slice())
            .collect();
        let expected: &[&[u8]] = &[b"base", b"concurrent edit", b"our edit"];
        assert_eq!(versions, expected[..if position == 0 { 3 } else { 2 }]);
        assert_eq!(fs::read(root.join(contested))?, b"our edit");
        assert_eq!(
            run(&mut group, &profile, 41, -7, &root, 100)?["uploaded"],
            0
        );
    }
    Ok(())
}

#[test]
fn rival_check_uses_physical_history_across_busy_and_filtered_pages() -> Result<()> {
    for (chat, traffic, contested) in [
        (-7, 0, 0),
        (-7, 9, 0),
        (-7, 10, 0),
        (-7, 11, 0),
        (-7, 161, 0),
        (-7, 161, 64),
        (0, 161, 0),
    ] {
        let (_temp, profile, root) = folder()?;
        let mut drive = Fake {
            chat,
            ..Default::default()
        };
        let mut names: Vec<_> = (0..65).map(|i| format!("{i:02}.txt")).collect();
        names.sort_by_key(|name| key(name));
        for name in &names {
            fs::write(root.join(name), b"base")?;
        }
        run(&mut drive, &profile, 41, chat, &root, 100)?;
        for name in &names {
            fs::write(root.join(name), b"our edit")?;
        }
        drive.rival = Some((65, names[contested].clone()));
        drive.traffic = traffic;
        drive.history_reads = 0;
        let result = run(&mut drive, &profile, 41, chat, &root, 100)?;
        assert_eq!(
            result["conflicts"], 1,
            "chat={chat} traffic={traffic} {result}"
        );
        let expected = if contested == 0 { 65 } else { 64 };
        assert_eq!(result["uploaded"], expected);
        assert_eq!(drive.messages.len(), 66 + traffic + expected);
        assert_eq!(fs::read(root.join(&names[contested]))?, b"our edit");
        assert_eq!(
            run(&mut drive, &profile, 41, chat, &root, 100)?["uploaded"],
            0
        );
    }
    Ok(())
}

#[test]
fn short_history_and_delayed_search_do_not_hide_another_devices_edit() -> Result<()> {
    for chat in [-7, 0] {
        for (page, traffic, sent) in [(1, 1, 1), (20, 30, 1), (100, 1, 0), (100, 130, 1)] {
            let (_temp, profile, root) = folder()?;
            let mut drive = Fake {
                chat,
                first_page: Some(page),
                ..Default::default()
            };
            fs::write(root.join("a"), b"base")?;
            run(&mut drive, &profile, 41, chat, &root, 100)?;
            drive.add("a", b"other device");
            drive.unindexed.insert(2);
            for _ in 0..traffic {
                drive.add("part", b"unrelated");
                let noise = &mut drive.messages.last_mut().unwrap().0;
                noise.caption = "#TFSPart1".into();
                drive.unindexed.insert(noise.id);
            }
            fs::write(root.join("a"), b"our edit")?;
            let changed = run(&mut drive, &profile, 41, chat, &root, 100)?;
            assert_eq!(changed["conflicts"], 1, "chat={chat} page={page} {changed}");
            assert_eq!(changed["uploaded"], sent);
            assert_eq!(fs::read(root.join("a"))?, b"our edit");
            assert_eq!(drive.messages[1].1, b"other device");
            drive.unindexed.clear();
            let next = run(&mut drive, &profile, 41, chat, &root, 100)?;
            assert_eq!(next["uploaded"], 0);
            assert_eq!(drive.messages.len(), traffic + 2 + sent);
        }
    }
    Ok(())
}

// 0.9.2 replays the send log, then rewrites its index without fields
// introduced after that release. It never opens the independent review.
fn rewrite_as_092(path: &Path) -> Result<()> {
    let mut index = Index::load(path)?;
    Journal::recover(path, &mut index)?;
    for item in index.records.values_mut() {
        item.review_from = None;
        item.review_base = None;
    }
    index.store(path)
}

fn interrupted_review(chat: i64) -> Result<(TempDir, PathBuf, PathBuf, Fake, PathBuf)> {
    let (temp, profile, root) = folder()?;
    let mut drive = Fake {
        chat,
        ..Default::default()
    };
    fs::write(root.join("a"), b"base")?;
    run(&mut drive, &profile, 41, chat, &root, 100)?;
    drive.add("a", b"other device");
    drive.unindexed.insert(2);
    drive.add("unrelated", b"another folder");
    drive.messages.last_mut().unwrap().0.caption.clear();
    drive.first_page = Some(1);
    drive.history_reads = 0;
    drive.interrupt_history = Some(2);
    fs::write(root.join("a"), b"our edit")?;
    assert!(run(&mut drive, &profile, 41, chat, &root, 100).is_err());
    assert_eq!(drive.messages.len(), 4);
    drive.interrupt_history = None;
    let path = index_path(&profile, 41, chat, &paths::resolve(&root)?)?;
    Ok((temp, profile, root, drive, path))
}

#[test]
fn legacy_rewrite_preserves_interrupted_review_exactly_once() -> Result<()> {
    for chat in [-7, 0] {
        let (_temp, profile, root, mut drive, path) = interrupted_review(chat)?;
        rewrite_as_092(&path)?;
        drive.unindexed.clear();
        let recovered = run(&mut drive, &profile, 41, chat, &root, 100)?;
        assert_eq!(recovered["conflicts"], 1, "chat={chat}");
        assert_eq!(recovered["uploaded"], 0);
        assert!(!path.with_extension("review").exists());
        rewrite_as_092(&path)?;
        let steady = run(&mut drive, &profile, 41, chat, &root, 100)?;
        assert_eq!(steady["conflicts"], 0);
        assert_eq!(steady["uploaded"], 0);
        assert_eq!(drive.messages.len(), 4);
        assert_eq!(drive.downloads, 0);
        assert_eq!(drive.messages[1].1, b"other device");
        assert_eq!(fs::read(root.join("a"))?, b"our edit");
    }
    Ok(())
}

#[test]
fn legacy_rewrite_during_second_interruption_keeps_the_file_base() -> Result<()> {
    let (_temp, profile, root, mut drive, path) = interrupted_review(-7)?;
    rewrite_as_092(&path)?;
    drive.history_reads = 0;
    drive.interrupt_history = Some(2);
    assert!(run(&mut drive, &profile, 41, -7, &root, 100).is_err());
    rewrite_as_092(&path)?;
    drive.interrupt_history = None;
    let result = run(&mut drive, &profile, 41, -7, &root, 100)?;
    assert_eq!(result["conflicts"], 1);
    assert_eq!(result["uploaded"], 0);
    assert_eq!(drive.messages.len(), 4);
    Ok(())
}

#[test]
fn legacy_review_does_not_follow_an_explicit_version_restore() -> Result<()> {
    let (_temp, profile, root, mut drive, path) = interrupted_review(0)?;
    let current = drive.messages.last().unwrap().0.clone();
    let stage = profile.join("old.txt");
    fs::write(&stage, b"base")?;
    let hash = blake3::hash(b"base");
    let previous = blake3::hash(current.unique_id.as_bytes());
    let restored = DriveFile {
        id: 5,
        size: 4,
        unique_id: "restored".into(),
        caption: format!("#TFSVersion1_4 4 {previous} {hash}\nРабота/a"),
        ..current.clone()
    };
    restore_version(Some(&root), &profile, 41, &current, &stage, hash, || {
        Ok(Restore::Published(restored.clone()))
    })?;
    drive.messages.push((restored, b"base".to_vec()));
    let index = Index::load(&path)?;
    let record = &index.records[&key("a")];
    assert_eq!(record.id, 5);
    assert!(record.review_from.is_none() && record.review_base.is_none());
    let result = run(&mut drive, &profile, 41, 0, &root, 100)?;
    assert_eq!(result["conflicts"], 0);
    assert_eq!(result["uploaded"], 0);
    assert_eq!(fs::read(root.join("a"))?, b"base");
    assert!(!path.with_extension("review").exists());
    Ok(())
}

#[test]
fn legacy_review_write_failure_before_submission_never_sends() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake::default();
    fs::write(root.join("a"), b"base")?;
    run(&mut drive, &profile, 41, 0, &root, 100)?;
    fs::write(root.join("a"), b"own edit")?;
    let path = index_path(&profile, 41, 0, &paths::resolve(&root)?)?;
    let file = path.with_extension("review");
    let result = run_progress(
        &mut drive,
        &profile,
        41,
        0,
        &root,
        Policy {
            receive: true,
            snapshot: None,
            rules: &Rules::SYNC,
            limit: 100,
            repair: false,
            retry: None,
            approval: None,
            resend: None,
            imports: None,
        },
        &mut |event| {
            if event["stage"] == "sending" {
                // Simulate another writer claiming the path after the scan.
                fs::write(&file, b"busy")?;
            }
            Ok(())
        },
    );
    assert!(result.is_err());
    assert_eq!(fs::read(&file)?, b"busy");
    assert_eq!(drive.messages.len(), 1);
    assert_eq!(Index::load(&path)?.records[&key("a")].id, 1);
    fs::remove_file(&file)?;
    let retry = run(&mut drive, &profile, 41, 0, &root, 100)?;
    assert_eq!(retry["uploaded"], 1);
    assert_eq!(drive.messages.len(), 2);
    assert!(!file.exists());
    Ok(())
}

#[test]
fn legacy_review_write_failure_keeps_the_verified_send_receipt() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake::default();
    fs::write(root.join("a"), b"base")?;
    run(&mut drive, &profile, 41, 0, &root, 100)?;
    let path = index_path(&profile, 41, 0, &paths::resolve(&root)?)?;
    let file = path.with_extension("review");
    let mut index = Index::load(&path)?;
    let mut journal = Journal::recover(&path, &mut index)?;
    let mut reviews = reviews::Reviews::recover(&path, &mut index)?;
    fs::write(root.join("a"), b"own edit")?;
    drive.add("a", b"own edit");
    let (doc, _) = &drive.messages[1];
    let record = index.records.get_mut(&key("a")).unwrap();
    record.id = doc.id;
    record.size = doc.size;
    record.local.clone_from(&doc.unique_id);
    record.remote.clone_from(&doc.unique_id);
    record.review_from = Some(1);
    // The companion fails after Telegram confirmed delivery. A restart
    // must find the receipt in the main send log despite that error.
    fs::write(&file, b"busy")?;
    assert!(journal.verified(&mut reviews, &key("a"), record).is_err());
    drop(journal);
    drop(reviews);
    assert_eq!(fs::read(&file)?, b"busy");
    fs::remove_file(&file)?;
    let mut index = Index::load(&path)?;
    Journal::recover(&path, &mut index)?;
    assert_eq!(index.records[&key("a")].id, 2);
    assert_eq!(index.records[&key("a")].review_from, Some(1));
    let retry = run(&mut drive, &profile, 41, 0, &root, 100)?;
    assert_eq!(retry["conflicts"], 0);
    assert_eq!(retry["uploaded"], 0);
    assert_eq!(drive.messages.len(), 2);
    assert!(!file.exists());
    Ok(())
}

#[test]
fn legacy_review_repairs_just_the_missing_file_boundary() -> Result<()> {
    let (_temp, profile, root, mut drive, path) = interrupted_review(-7)?;
    let mut index = Index::load(&path)?;
    Journal::recover(&path, &mut index)?;
    // An intermediate build understood only the chat watermark.
    let receipt = index.records.get_mut(&key("a")).unwrap();
    assert_eq!(receipt.review_from, Some(3));
    assert_eq!(receipt.review_base.take(), Some(1));
    index.store(&path)?;
    let result = run(&mut drive, &profile, 41, -7, &root, 100)?;
    assert_eq!(result["conflicts"], 1);
    assert_eq!(result["uploaded"], 0);
    assert_eq!(drive.messages.len(), 4);
    Ok(())
}

#[cfg(windows)]
#[test]
fn legacy_review_locked_by_another_process_can_be_retried() -> Result<()> {
    use std::os::windows::fs::OpenOptionsExt;
    let (_temp, profile, root, mut drive, path) = interrupted_review(-7)?;
    rewrite_as_092(&path)?;
    let file = path.with_extension("review");
    let saved = fs::read(&file)?;
    let lock = File::options().read(true).share_mode(0).open(&file)?;
    assert!(run(&mut drive, &profile, 41, -7, &root, 100).is_err());
    drop(lock);
    assert_eq!(fs::read(&file)?, saved);
    let result = run(&mut drive, &profile, 41, -7, &root, 100)?;
    assert_eq!(result["conflicts"], 1);
    assert_eq!(result["uploaded"], 0);
    assert_eq!(drive.messages.len(), 4);
    assert!(!file.exists());
    Ok(())
}

#[test]
fn legacy_review_ignores_stale_receipts_and_other_scopes() -> Result<()> {
    let (_temp, profile, root, _drive, path) = interrupted_review(-7)?;
    rewrite_as_092(&path)?;
    let saved = fs::read(path.with_extension("review"))?;
    let root = paths::resolve(&root)?;
    for (account, chat) in [(42, -7), (41, -9), (41, 0)] {
        let other = index_path(&profile, account, chat, &root)?;
        fs::write(other.with_extension("review"), &saved)?;
        let mut index = Index::load(&path)?;
        reviews::Reviews::recover(&other, &mut index)?;
        assert!(index.records[&key("a")].review_from.is_none());
        assert!(!other.with_extension("review").exists());
    }
    for change in ["message", "content", "unconfirmed", "missing"] {
        fs::write(path.with_extension("review"), &saved)?;
        let mut index = Index::load(&path)?;
        let record = index.records.get_mut(&key("a")).unwrap();
        match change {
            "message" => record.id += 1,
            "content" => {
                record.local = key("other bytes");
                record.remote.clone_from(&record.local);
            }
            "unconfirmed" => record.id = 0,
            _ => index.records.clear(),
        }
        let before = serde_json::to_vec(&index)?;
        reviews::Reviews::recover(&path, &mut index)?;
        assert_eq!(serde_json::to_vec(&index)?, before, "{change}");
        assert!(!path.with_extension("review").exists());
    }
    Ok(())
}

#[test]
fn legacy_review_survives_torn_tail_and_damaged_neighbor() -> Result<()> {
    let (_temp, profile, root, mut drive, path) = interrupted_review(0)?;
    rewrite_as_092(&path)?;
    let file = path.with_extension("review");
    let checks = fs::read_to_string(&file)?;
    let line = format!("{}\n", checks.lines().last().unwrap()).into_bytes();
    let mut broken: Value = serde_json::from_slice(&line)?;
    assert_eq!(broken["from"], 3);
    broken["base"] = json!(2);
    // A corrupted boundary would mask the concurrent edit if trusted.
    let mut data = serde_json::to_vec(&broken)?;
    data.extend_from_slice(b"\ninvalid\n");
    data.extend_from_slice(&line);
    data.extend_from_slice(&line[..line.len() / 2]);
    fs::write(&file, data)?;
    let result = run(&mut drive, &profile, 41, 0, &root, 100)?;
    assert_eq!(result["conflicts"], 1);
    assert_eq!(result["uploaded"], 0);
    assert_eq!(drive.messages.len(), 4);
    assert!(!file.exists());
    Ok(())
}

#[test]
fn legacy_review_covers_partial_batch_without_claiming_unconfirmed_send() -> Result<()> {
    for lost_reply in [false, true] {
        let (_temp, profile, root) = folder()?;
        let mut drive = Fake {
            chat: -7,
            ..Default::default()
        };
        let path = index_path(&profile, 41, -7, &paths::resolve(&root)?)?;
        let review = path.with_extension("review");
        for name in ["a", "b", "c"] {
            fs::write(root.join(name), b"base")?;
        }
        run(&mut drive, &profile, 41, -7, &root, 100)?;
        assert!(!review.exists());
        for name in ["a", "b", "c"] {
            fs::write(root.join(name), b"edited")?;
        }
        let first = ["a", "b", "c"]
            .into_iter()
            .min_by_key(|name| key(name))
            .unwrap();
        drive.rival = Some((3, first.into()));
        if lost_reply {
            drive.timeout_at = Some(7); // accepted, but no receipt
            let interrupted = run(&mut drive, &profile, 41, -7, &root, 100)?;
            assert_eq!(interrupted["retryConnection"], true);
            assert_eq!(interrupted["unconfirmed"], true);
        } else {
            drive.throttle_at = Some(6); // explicit rejection
            assert!(run(&mut drive, &profile, 41, -7, &root, 100).is_err());
        }
        let rows: Vec<Value> = fs::read_to_string(&review)?
            .lines()
            .map(serde_json::from_str)
            .collect::<Result<_, _>>()?;
        assert_eq!(rows.iter().filter(|row| row["from"] != 0).count(), 2);
        // A timeout compacts the batch to two receipts and one unresolved
        // attempt. An explicit rejection rolls back only the third intent.
        let intents: Vec<_> = rows.iter().filter(|row| row["from"] == 0).collect();
        assert_eq!(intents.len(), if lost_reply { 1 } else { 2 });
        for intent in intents {
            let confirmed = rows
                .iter()
                .any(|r| r["from"] != 0 && r["key"] == intent["key"]);
            assert_ne!(confirmed, lost_reply);
        }
        rewrite_as_092(&path)?;
        let retained = drive.messages.clone();
        let result = run(&mut drive, &profile, 41, -7, &root, 100)?;
        assert_eq!(result["conflicts"], 1);
        assert_eq!(result["uploaded"], if lost_reply { 0 } else { 1 });
        assert_eq!(drive.messages.len(), 7);
        assert_eq!(drive.messages[..retained.len()], retained);
        assert_eq!(drive.downloads, 0);
        assert!(!review.exists());
        assert_eq!(
            run(&mut drive, &profile, 41, -7, &root, 100)?["uploaded"],
            0
        );
    }
    Ok(())
}

#[test]
fn short_history_rechecks_the_file_base_after_an_interrupted_send() -> Result<()> {
    for chat in [-7, 0] {
        let (_temp, profile, root, mut drive, path) = interrupted_review(chat)?;
        // An interrupted build from before the companion was introduced
        // has only the fields in its existing send log.
        fs::remove_file(path.with_extension("review"))?;
        let next = run(&mut drive, &profile, 41, chat, &root, 100)?;
        assert_eq!(next["conflicts"], 1, "chat={chat} {next}");
        assert_eq!(next["uploaded"], 0);
        assert_eq!(drive.messages.len(), 4);
        assert_eq!(fs::read(root.join("a"))?, b"our edit");
    }
    Ok(())
}

#[test]
fn short_history_stops_after_a_bounded_window_of_filtered_messages() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake {
        chat: -7,
        first_page: Some(1),
        ..Default::default()
    };
    fs::write(root.join("a"), b"base")?;
    run(&mut drive, &profile, 41, -7, &root, 100)?;
    for _ in 0..2500 {
        drive.add("hidden", b"unrelated");
        drive.messages.last_mut().unwrap().0.mine = false;
    }
    drive.history_reads = 0;
    fs::write(root.join("a"), b"our edit")?;
    let result = run(&mut drive, &profile, 41, -7, &root, 100)?;
    assert_eq!(result["conflicts"], 0);
    assert_eq!(result["uploaded"], 1);
    // One preliminary page, the send, then two filtered pages of 50.
    assert_eq!(drive.history_reads, 4);
    Ok(())
}

#[cfg(windows)]
#[test]
fn short_lock_does_not_fail_a_finished_sync() -> Result<()> {
    use std::os::windows::fs::OpenOptionsExt;
    for extension in ["json", "review"] {
        let (_temp, profile, root) = folder()?;
        let mut drive = Fake {
            chat: -7,
            ..Default::default()
        };
        fs::write(root.join("a"), b"base")?;
        run(&mut drive, &profile, 41, -7, &root, 100)?;
        fs::write(root.join("a"), b"our edit")?;
        let path = index_path(&profile, 41, -7, &paths::resolve(&root)?)?;
        let file = path.with_extension(extension);
        let mut release = None;
        let result = run_progress(
            &mut drive,
            &profile,
            41,
            -7,
            &root,
            Policy {
                receive: false,
                snapshot: None,
                rules: &Rules::SYNC,
                limit: 100,
                repair: false,
                retry: None,
                approval: None,
                resend: None,
                imports: None,
            },
            &mut |event| {
                if event["stage"] == "sent" {
                    // Share reading and writing, but not deletion or rename.
                    let lock = File::options().read(true).share_mode(3).open(&file)?;
                    release = Some(std::thread::spawn(move || {
                        std::thread::sleep(std::time::Duration::from_millis(100));
                        drop(lock);
                    }));
                }
                Ok(())
            },
        );
        release.unwrap().join().unwrap();
        assert_eq!(result?["uploaded"], 1, "{extension}");
        assert!(!path.with_extension("review").exists());
    }
    Ok(())
}

#[test]
fn lost_reply_still_reports_a_concurrent_edit_once() -> Result<()> {
    for chat in [-7, 0] {
        for (rival, edited) in [(true, false), (true, true), (false, false), (false, true)] {
            let (_temp, profile, root) = folder()?;
            let mut drive = Fake {
                chat,
                ..Default::default()
            };
            fs::write(root.join("a"), b"base")?;
            run(&mut drive, &profile, 41, chat, &root, 100)?;
            fs::write(root.join("a"), b"our edit")?;
            drive.rival = rival.then(|| (1, "a".into()));
            let sent = if rival { 3 } else { 2 };
            drive.timeout_at = Some(sent);
            let lost = run(&mut drive, &profile, 41, chat, &root, 100)?;
            assert_eq!(lost["unconfirmed"], true);
            if edited {
                fs::write(root.join("a"), b"next edit")?;
            }
            // An interrupted check keeps the base for the next attempt.
            drive.history_reads = 0;
            drive.stale_history = Some(2);
            assert!(run(&mut drive, &profile, 41, chat, &root, 100).is_err());
            assert_eq!(drive.messages.len() as i64, sent);
            drive.stale_history = None;
            for (conflicts, uploaded) in [(u64::from(rival), u64::from(edited)), (0, 0)] {
                let result = run(&mut drive, &profile, 41, chat, &root, 100)?;
                assert_eq!(result["conflicts"], conflicts, "chat={chat} {result}");
                assert_eq!(result["uploaded"], uploaded, "chat={chat} {result}");
            }
            assert_eq!(drive.messages.len() as i64, sent + i64::from(edited));
        }
    }
    Ok(())
}

#[test]
fn interrupted_or_stuck_history_resumes_without_republishing() -> Result<()> {
    // The first page may already contain our send. A later empty response
    // can still hide a competitor behind text or file parts.
    for (interrupt, stuck, stale) in [
        (Some(3), false, None),
        (None, true, None),
        (None, false, Some(3)),
        (None, false, Some(4)),
    ] {
        let (_temp, profile, root) = folder()?;
        let mut drive = Fake {
            chat: -7,
            ..Default::default()
        };
        fs::write(root.join("a"), b"base")?;
        run(&mut drive, &profile, 41, -7, &root, 100)?;
        fs::write(root.join("a"), b"our edit")?;
        drive.traffic = 130;
        drive.rival = Some((1, "a".into()));
        drive.history_reads = 0;
        drive.interrupt_history = interrupt;
        drive.stuck_history = stuck;
        drive.stale_history = stale;
        let error = run(&mut drive, &profile, 41, -7, &root, 100).unwrap_err();
        if stale.is_some() {
            assert!(tfs_telegram::SyncStop::is_transient(&error));
        }
        assert_eq!(drive.history_reads, stale.unwrap_or(3));
        assert_eq!(drive.messages.len(), 133);
        drive.stuck_history = false;
        drive.interrupt_history = None;
        drive.stale_history = None;
        drive.history_reads = 0;
        if stale == Some(4) {
            // The oldest message really can disappear between two passes.
            assert_eq!(drive.messages.remove(0).0.id, 1);
        }
        let remaining = drive.messages.len();
        let recovered = run(&mut drive, &profile, 41, -7, &root, 100)?;
        assert_eq!(recovered["uploaded"], 0);
        assert_eq!(recovered["conflicts"], 1);
        assert_eq!(drive.messages.len(), remaining);
        assert_eq!(fs::read(root.join("a"))?, b"our edit");
        drive.history_reads = 0;
        let settled = run(&mut drive, &profile, 41, -7, &root, 100)?;
        assert_eq!(settled["uploaded"], 0);
        assert_eq!(drive.history_reads, 0);
    }
    Ok(())
}

#[test]
fn stale_history_mid_batch_leaves_confirmed_files_for_verification_only() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut group = Fake {
        chat: -7,
        ..Default::default()
    };
    for i in 0..65 {
        fs::write(root.join(format!("{i}.txt")), b"base")?;
    }
    run(&mut group, &profile, 41, -7, &root, 100)?;
    for i in 0..65 {
        fs::write(root.join(format!("{i}.txt")), b"our edit")?;
    }
    let first = (0..65)
        .map(|i| format!("{i}.txt"))
        .min_by_key(|name| key(name))
        .unwrap();
    group.rival = Some((65, first));
    group.traffic = 130;
    group.history_reads = 0;
    group.stale_history = Some(2);
    let error = run(&mut group, &profile, 41, -7, &root, 100).unwrap_err();
    assert!(tfs_telegram::SyncStop::is_transient(&error));
    assert_eq!(group.messages.len(), 65 + 1 + 130 + RIVAL_CHECK);
    group.stale_history = None;
    let recovered = run(&mut group, &profile, 41, -7, &root, 100)?;
    assert_eq!(recovered["uploaded"], 65 - RIVAL_CHECK);
    assert_eq!(recovered["conflicts"], 1);
    assert_eq!(group.messages.len(), 65 + 1 + 130 + 65);
    Ok(())
}

#[test]
fn history_check_does_not_revisit_old_conversation() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut group = Fake {
        chat: -7,
        ..Default::default()
    };
    fs::write(root.join("a"), b"base")?;
    run(&mut group, &profile, 41, -7, &root, 100)?;
    for _ in 0..2500 {
        group.add("other.txt", b"unrelated");
        group.messages.last_mut().unwrap().0.mine = false;
    }
    group.history_reads = 0;
    fs::write(root.join("a"), b"our edit")?;
    let result = run(&mut group, &profile, 41, -7, &root, 100)?;
    assert_eq!(result["uploaded"], 1);
    assert_eq!(result["conflicts"], 0);
    assert!(
        group.history_reads <= 3,
        "scanned {} pages",
        group.history_reads
    );
    Ok(())
}

#[test]
fn a_rate_limit_inside_a_large_batch_leaves_only_the_unsent_files() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut group = Fake {
        chat: -7,
        ..Default::default()
    };
    for i in 0..25 {
        fs::write(root.join(format!("{i}.txt")), b"base")?;
    }
    run(&mut group, &profile, 41, -7, &root, 100)?;
    for i in 0..25 {
        fs::write(root.join(format!("{i}.txt")), b"edited text")?;
    }
    group.throttle_at = Some(34);
    let stop = run(&mut group, &profile, 41, -7, &root, 100).unwrap_err();
    assert!(tfs_telegram::SyncStop::refused_submission(&stop));
    assert_eq!(group.messages.len(), 34);
    for expected in [16, 0] {
        assert_eq!(
            run(&mut group, &profile, 41, -7, &root, 100)?["uploaded"],
            expected
        );
    }
    assert_eq!(group.messages.len(), 50);
    Ok(())
}

#[test]
fn media_receipt_loss_does_not_stop_folder_or_duplicate_after_restart() -> Result<()> {
    for chat in [0, -7] {
        let (_temp, profile, root) = folder()?;
        let mut drive = Fake {
            chat,
            lost: true,
            ..Default::default()
        };
        for name in ["film.mp4", "still.jpg", "track.mp3", "notes.txt"] {
            fs::write(root.join(name), name)?;
        }
        let first = run(&mut drive, &profile, 41, chat, &root, 100)?;
        assert_eq!(first["uploaded"], 3);
        assert_eq!(first["skipped"], 1);
        assert_eq!(first["issues"][0]["relative"], drive.messages[0].0.name);
        let original = drive.messages[0].1.clone();
        drive.messages[0].1[0] ^= 1;
        let failed = run(&mut drive, &profile, 41, chat, &root, 100)?;
        assert_eq!(failed["issues"][0]["reason"], "verify");
        assert_eq!(failed["uploaded"], 0);
        drive.messages[0].1 = original;
        let recovered = run(&mut drive, &profile, 41, chat, &root, 100)?;
        assert_eq!(recovered["skipped"], 0);
        assert_eq!(recovered["conflicts"], 0);
        let checks = drive.verifications;
        assert_eq!(
            run(&mut drive, &profile, 41, chat, &root, 100)?["uploaded"],
            0
        );
        assert_eq!(drive.verifications, checks);
        assert_eq!(drive.messages.len(), 4);
    }
    Ok(())
}

#[test]
fn a_full_warning_sample_still_requests_reconciliation() {
    let mut stats = Stats::default();
    for i in 0..64 {
        stats.issue(&format!("{i}.txt"), "read");
    }
    stats.issue("uncertain.txt", "pending");
    stats.issue("another.txt", "send");
    assert!(stats.unconfirmed);
    assert_eq!((stats.skipped, stats.issues.len()), (66, 64));
    assert!(
        stats
            .issues
            .iter()
            .any(|issue| issue["reason"] == "pending")
    );
}

#[test]
fn restored_write_access_allows_exactly_one_retry() -> Result<()> {
    for chat in [-7, 0] {
        let (_temp, profile, root) = folder()?;
        let mut drive = Fake {
            chat,
            write_forbidden: true,
            ..Default::default()
        };
        fs::write(root.join("plan.txt"), b"ABC")?;
        let refusal = run(&mut drive, &profile, 41, chat, &root, 100).unwrap_err();
        assert!(tfs_telegram::SyncStop::refused_submission(&refusal));
        assert!(drive.messages.is_empty());
        for uploaded in [1, 0] {
            assert_eq!(
                run(&mut drive, &profile, 41, chat, &root, 100)?["uploaded"],
                uploaded
            );
            assert_eq!(drive.messages.len(), 1);
        }
    }
    Ok(())
}

#[test]
fn refusing_a_send_rolls_back_only_the_last_intent() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake {
        chat: -7,
        throttle_at: Some(1),
        ..Default::default()
    };
    fs::write(root.join("a.txt"), b"a")?;
    fs::write(root.join("b.txt"), b"b")?;
    let stop = run(&mut drive, &profile, 41, -7, &root, 100).unwrap_err();
    assert!(
        stop.downcast_ref::<tfs_telegram::SyncStop>()
            .unwrap()
            .throttled
    );
    assert_eq!(drive.messages.len(), 1);
    let retry = run(&mut drive, &profile, 41, -7, &root, 100)?;
    assert_eq!(retry["uploaded"], 1);
    assert_eq!(drive.messages.len(), 2);
    assert_ne!(drive.messages[0].0.name, drive.messages[1].0.name);
    Ok(())
}

#[test]
fn a_limit_during_verification_does_not_authorize_another_send() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake {
        chat: -7,
        throttle_verification: true,
        ..Default::default()
    };
    fs::write(root.join("a.txt"), b"sample")?;
    let stop = run(&mut drive, &profile, 41, -7, &root, 100).unwrap_err();
    assert!(
        stop.downcast_ref::<tfs_telegram::SyncStop>()
            .unwrap()
            .throttled
    );
    assert_eq!(drive.messages.len(), 1);
    drive.messages.clear(); // search has not indexed the delivery yet
    let retry = run(&mut drive, &profile, 41, -7, &root, 100)?;
    assert_eq!(retry["issues"][0]["reason"], "pending");
    assert!(drive.messages.is_empty());
    Ok(())
}

#[test]
fn a_disconnected_batch_stops_at_the_first_missing_reply() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake {
        chat: -7,
        timeout_at: Some(1),
        ..Default::default()
    };
    for file in ["a.txt", "b.txt", "c.txt"] {
        fs::write(root.join(file), file)?;
    }
    let first = run(&mut drive, &profile, 41, -7, &root, 100)?;
    assert_eq!(first["retryConnection"], true);
    assert_eq!(drive.messages.len(), 1);
    assert_eq!(drive.recent_reads, 1, "initial group audit only");
    let retry = run(&mut drive, &profile, 41, -7, &root, 100)?;
    assert_eq!(retry["uploaded"], 2);
    assert_eq!(drive.messages.len(), 3);
    Ok(())
}

#[test]
fn timeout_after_upload_records_a_retry_and_reconciles_without_resending() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake {
        chat: -7,
        timeout_at: Some(1),
        ..Default::default()
    };
    fs::write(root.join("a.jpg"), b"abc")?;
    let first = run(&mut drive, &profile, 41, -7, &root, 100)?;
    assert_eq!(first["retryConnection"], true);
    assert_eq!(first["issues"][0]["reason"], "pending");
    assert_eq!(first["unconfirmed"], true);
    assert_eq!(drive.messages.len(), 1);
    for _ in 0..2 {
        let next = run(&mut drive, &profile, 41, -7, &root, 100)?;
        assert!(next.get("retryConnection").is_none());
        assert_eq!(next["uploaded"], 0);
        assert_eq!(next["skipped"], 0);
        assert_eq!(drive.messages.len(), 1);
    }
    Ok(())
}

fn manual_retry(
    drive: &mut Fake,
    profile: &Path,
    root: &Path,
    resend: Option<&Resend>,
    imports: Option<&mut BTreeMap<String, i64>>,
) -> Result<Value> {
    let chat = drive.chat;
    run_progress(
        drive,
        profile,
        41,
        chat,
        root,
        Policy {
            receive: false,
            snapshot: None,
            rules: &Rules::SYNC,
            limit: 100,
            repair: true,
            retry: None,
            approval: None,
            resend,
            imports,
        },
        &mut |_| Ok(()),
    )
}

#[test]
fn retry_missing_receipt_requires_manual_confirmation_and_is_scoped() -> Result<()> {
    for chat in [0, -7] {
        for case in [
            "retry", "edit", "other", "late", "rival", "stale", "refused", "previous", "import",
        ] {
            let (_temp, profile, root) = folder()?;
            let mut drive = Fake {
                chat,
                ..Default::default()
            };
            let name = "a.txt";
            let path = root.join(name);
            if case == "previous" {
                fs::write(&path, b"previous")?;
                run(&mut drive, &profile, 41, chat, &root, 100)?;
            }
            drive.lost = true;
            fs::write(&path, b"first")?;
            let first = run(&mut drive, &profile, 41, chat, &root, 100)?;
            assert_eq!(first["issues"][0]["reason"], "pending");
            assert!(first["issues"][0]["ticket"].is_null());
            let receipt = drive.messages.pop().unwrap();
            fs::write(&path, b"second")?;
            let start = drive.messages.len();
            let automatic = run(&mut drive, &profile, 41, chat, &root, 100)?;
            assert_eq!(automatic["unconfirmed"], true);
            assert!(automatic["issues"][0]["ticket"].is_null());
            let mut batch = BTreeMap::from([(name.to_owned(), 0)]);
            let first = manual_retry(
                &mut drive,
                &profile,
                &root,
                None,
                (case == "import").then_some(&mut batch),
            )?;
            assert_eq!(first["uploaded"], 0);
            let mut choice = Resend {
                relative: name.into(),
                ticket: first["issues"][0]["ticket"]
                    .as_str()
                    .context("missing prompt")?
                    .to_owned(),
            };
            assert_eq!(choice.ticket.len(), 64);
            assert_eq!(drive.messages.len(), start);
            fs::write(root.join("b.txt"), b"unrelated file")?;
            match case {
                "other" => choice.relative = "b.txt".into(),
                "edit" => fs::write(&path, b"third!")?,
                "late" => drive.messages.push(receipt),
                "rival" => drive.add(name, b"rival"),
                "stale" => choice.ticket = "a".repeat(64),
                "refused" => drive.write_forbidden = true,
                _ => {}
            }
            let result = manual_retry(
                &mut drive,
                &profile,
                &root,
                Some(&choice),
                (case == "import").then_some(&mut batch),
            );
            match case {
                "other" | "edit" | "stale" | "refused" => {
                    assert!(result.is_err() || result?["uploaded"] == 0, "{case}");
                    assert_eq!(drive.messages.len(), start);
                    let retry = manual_retry(&mut drive, &profile, &root, None, None)?;
                    assert_eq!(retry["unconfirmed"], true);
                    assert!(drive.messages.iter().all(|(f, _)| f.name != "a.txt"));
                }
                "rival" => {
                    assert_eq!(result?["unconfirmed"], true);
                    assert_eq!(drive.messages.len(), 1);
                }
                _ => {
                    assert_eq!(result?["uploaded"], 1, "{case}");
                    assert_eq!(
                        drive.messages.len(),
                        start + 1 + usize::from(case == "late")
                    );
                    assert!(drive.messages.iter().all(|(f, _)| f.name == name));
                    assert_eq!(drive.messages.last().unwrap().1, b"second");
                    assert!(
                        manual_retry(&mut drive, &profile, &root, Some(&choice), None).is_err()
                    );
                    if case == "import" {
                        assert!(batch[name] > 0);
                    }
                }
            }
        }
    }
    Ok(())
}

#[test]
fn pending_edit_cannot_repost_while_history_is_empty() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake {
        chat: -7,
        lost: true,
        ..Default::default()
    };
    fs::write(root.join("a.jpg"), b"abc")?;
    run(&mut drive, &profile, 41, -7, &root, 100)?;
    drive.messages.clear();
    fs::write(root.join("a.jpg"), b"edited")?;
    let next = run(&mut drive, &profile, 41, -7, &root, 100)?;
    assert_eq!(next["issues"][0]["reason"], "pending");
    assert!(drive.messages.is_empty());
    Ok(())
}

#[test]
fn staging_failure_retries_only_unsent_file_and_cancel_keeps_checkpoint() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake {
        chat: -7,
        reject: true,
        ..Default::default()
    };
    fs::write(root.join("a.jpg"), b"abc")?;
    fs::write(root.join("b.mp4"), b"xyz")?;
    let first = run(&mut drive, &profile, 41, -7, &root, 100)?;
    assert_eq!(first["issues"][0]["reason"], "send");
    assert_eq!(first["uploaded"], 1);
    let second = run(&mut drive, &profile, 41, -7, &root, 100)?;
    assert_eq!(second["uploaded"], 1);
    assert_ne!(drive.messages[0].0.name, drive.messages[1].0.name);
    fs::write(root.join("c.mp4"), b"ccc")?;
    drive.cancel = true;
    assert!(
        run(&mut drive, &profile, 41, -7, &root, 100)
            .unwrap_err()
            .is::<tfs_telegram::transfer::Cancelled>()
    );
    drive.cancel = false;
    assert_eq!(
        run(&mut drive, &profile, 41, -7, &root, 100)?["issues"][0]["reason"],
        "pending"
    );
    assert_eq!(drive.messages.len(), 2);
    Ok(())
}

#[test]
fn prior_journal_with_pending_media_and_torn_tail_recovers_without_resending() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake {
        chat: -7,
        ..Default::default()
    };
    let name = "sub/still.jpg";
    fs::create_dir(root.join("sub"))?;
    fs::write(root.join(name), b"abc")?;
    drive.add(name, b"abc");
    let path = index_path(&profile, 41, -7, &paths::resolve(&root)?)?;
    let mut log = Journal::recover(&path, &mut Index::default())?;
    log.save(
        &key(name),
        &Record {
            review_from: None,
            review_base: None,
            stamp: None,
            id: 0,
            local: blake3::hash(b"abc").to_string(),
            remote: String::new(),
            size: 3,
            modified: None,
        },
    )?;
    drop(log);
    fs::OpenOptions::new()
        .append(true)
        .open(path.with_extension("log"))?
        .write_all(b"partial")?;
    let result = run(&mut drive, &profile, 41, -7, &root, 100)?;
    assert_eq!(result["uploaded"], 0);
    assert_eq!(drive.verifications, 1);
    assert_eq!(Index::load(&path)?.records[&key(name)].id, 1);
    assert_eq!(drive.messages.len(), 1);
    Ok(())
}

#[test]
fn recompressed_photo_in_history_is_not_adopted_or_reposted() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake {
        chat: -7,
        ..Default::default()
    };
    fs::write(root.join("still.jpg"), b"abc")?;
    drive.add("still.jpg", b"abc");
    drive.messages[0].0.size = 2;
    let first = run(&mut drive, &profile, 41, -7, &root, 100)?;
    assert_eq!(first["issues"][0]["reason"], "verify");
    assert_eq!(drive.verifications, 0);
    let status = compare(
        (&Rules::SYNC, None),
        &profile,
        41,
        -7,
        &root,
        std::iter::once(&drive.messages[0].0),
        |_| None,
    )?;
    assert_eq!(status["entries"][0]["state"], "unknown");
    drive.messages.clear();
    assert_eq!(
        run(&mut drive, &profile, 41, -7, &root, 100)?["uploaded"],
        0
    );
    assert!(drive.messages.is_empty());
    assert_eq!(fs::read(root.join("still.jpg"))?, b"abc");
    Ok(())
}

#[test]
fn pending_edit_publishes_next_version_once_after_verified_delivery() -> Result<()> {
    for chat in [0, -7] {
        let (_temp, profile, root) = folder()?;
        let mut drive = Fake {
            chat,
            lost: true,
            ..Default::default()
        };
        let path = root.join("document.txt");
        fs::write(&path, b"version A")?;
        let first = run(&mut drive, &profile, 41, chat, &root, 100)?;
        assert_eq!(first["issues"][0]["reason"], "pending");
        // Even a same-length edit with the old timestamp is a new revision.
        let time = path.metadata()?.modified()?;
        fs::write(&path, b"version B")?;
        File::options()
            .write(true)
            .open(&path)?
            .set_modified(time)?;
        let second = run(&mut drive, &profile, 41, chat, &root, 100)?;
        assert_eq!(second["conflicts"], 0);
        assert_eq!(second["uploaded"], 1);
        assert_eq!(
            run(&mut drive, &profile, 41, chat, &root, 100)?["uploaded"],
            0
        );
        assert_eq!(drive.messages.len(), 2);
        assert_eq!(drive.messages[0].1, b"version A");
        assert_eq!(drive.messages[1].1, b"version B");
        assert_eq!(fs::read(path)?, b"version B");
    }
    Ok(())
}

#[test]
fn pending_edit_waits_if_bytes_changed_or_another_device_has_advanced() -> Result<()> {
    for rival in [false, true] {
        let (_temp, profile, root) = folder()?;
        let mut drive = Fake {
            chat: -7,
            lost: true,
            ..Default::default()
        };
        let path = root.join("document.txt");
        fs::write(&path, b"A")?;
        run(&mut drive, &profile, 41, -7, &root, 100)?;
        fs::write(&path, b"BB")?;
        if rival {
            drive.add("document.txt", b"C");
        } else {
            drive.messages[0].1[0] ^= 1;
        }
        for _ in 0..2 {
            let result = run(&mut drive, &profile, 41, -7, &root, 100)?;
            assert_eq!(result["uploaded"], 0);
            assert_eq!(result["skipped"], 1);
        }
        assert_eq!(drive.messages.len(), 1 + usize::from(rival));
        assert_eq!(fs::read(path)?, b"BB");
    }
    Ok(())
}

#[test]
fn editor_can_save_during_transfer_and_the_new_bytes_are_revisited() -> Result<()> {
    for chat in [0, -7] {
        let (_temp, profile, root) = folder()?;
        let path = root.join("document.txt");
        fs::write(&path, b"version A")?;
        let mut drive = Fake {
            chat,
            edit_on_send: Some(path.clone()),
            ..Default::default()
        };
        let result = run(&mut drive, &profile, 41, chat, &root, 100)?;
        assert_eq!(result["uploaded"], 1);
        assert_eq!(result["revisit"], json!(["document.txt"]));
        assert_eq!(drive.messages[0].1, b"version A");
        assert_eq!(fs::read(path)?, b"version B");
        assert_eq!(
            run(&mut drive, &profile, 41, chat, &root, 100)?["uploaded"],
            1
        );
        assert_eq!(drive.messages[1].1, b"version B");
        assert_eq!(
            run(&mut drive, &profile, 41, chat, &root, 100)?["uploaded"],
            0
        );
        assert_eq!(drive.messages.len(), 2);
        assert!(fs::read_dir(&profile)?.all(|e| !e.unwrap().path().is_dir()));
    }
    Ok(())
}

// Feed the exact documents posted by sync to the same history reader used by
// the desktop. Reading history must not fetch file bodies or send anything.
struct SavedVersions<'a>(&'a mut Fake);

impl super::super::cloud::Drive for SavedVersions<'_> {
    fn account(&self) -> i64 {
        41
    }
    fn chat(&self) -> i64 {
        self.0.chat
    }
    fn page(&mut self, before: Option<i64>, query: &str) -> Result<DrivePage> {
        assert!(query.is_empty());
        self.0.group_page(before)
    }
    fn recent(&mut self) -> Result<Vec<DriveFile>> {
        // These recovery tests deliberately rely on the paged catalog alone.
        Ok(Vec::new())
    }
    fn info(&mut self, id: i64) -> Result<DriveFile> {
        Ok(self.0.messages[(id - 1) as usize].0.clone())
    }
    fn fetch(&mut self, file: &DriveFile, dest: &Path, _: bool) -> Result<blake3::Hash> {
        self.0.download(file, dest)
    }
    fn send(
        &mut self,
        path: &Path,
        caption: &str,
        checkpoint: &mut dyn FnMut() -> Result<()>,
    ) -> Result<DriveFile> {
        checkpoint()?;
        let (_, tree) = caption.split_once('\n').unwrap();
        self.0
            .add(tree.split_once('/').unwrap().1, &fs::read(path)?);
        let (sent, _) = self.0.messages.last_mut().unwrap();
        sent.caption = caption.into();
        Ok(sent.clone())
    }
}

#[test]
fn saved_edits_only_publish_changed_paths_and_keep_each_version() -> Result<()> {
    for chat in [0, -7] {
        let (_temp, profile, root) = folder()?;
        let mut drive = Fake {
            chat,
            ..Default::default()
        };
        let report = root.join("docs/report.txt");
        fs::create_dir(root.join("docs"))?;
        fs::write(&report, b"saved A")?;
        fs::write(root.join("report.txt"), b"unrelated file")?;
        let stamp = report.metadata()?.modified()?;
        assert_eq!(
            run(&mut drive, &profile, 41, chat, &root, 100)?["uploaded"],
            2
        );
        // Only the path named by a save event is eligible for this pass.
        fs::write(root.join("report.txt"), b"still editing")?;
        let saved = ["docs/report.txt".to_owned()];
        let change = |drive: &mut Fake| {
            run_progress(
                drive,
                &profile,
                41,
                chat,
                &root,
                Policy {
                    resend: None,
                    receive: false,
                    retry: Some(&saved),
                    rules: &Rules::SYNC,
                    repair: false,
                    approval: None,
                    snapshot: None,
                    imports: None,
                    limit: 100,
                },
                &mut |_| Ok(()),
            )
        };
        for bytes in [b"saved B", b"saved C", b"saved A"] {
            fs::write(&report, bytes)?;
            File::options()
                .write(true)
                .open(&report)?
                .set_modified(stamp)?;
            assert_eq!(change(&mut drive)?["uploaded"], 1);
            assert_eq!(change(&mut drive)?["uploaded"], 0);
            assert_eq!(&drive.messages.last().unwrap().1, bytes);
        }
        assert_eq!(drive.messages.len(), 5);
        let last = drive.messages.last().unwrap().0.clone();
        let reply =
            super::super::cloud::history(&mut SavedVersions(&mut drive), last.id, &last.unique_id)?;
        let versions: Vec<_> = reply["files"]
            .as_array()
            .unwrap()
            .iter()
            .map(|v| {
                drive.messages[(v["id"].as_u64().unwrap() - 1) as usize]
                    .1
                    .as_slice()
            })
            .collect();
        assert_eq!(versions, [b"saved A", b"saved C", b"saved B", b"saved A"]);
        assert_eq!(drive.downloads, 0);
        // The safety sweep catches a missed event without repeating the saves.
        assert_eq!(
            run(&mut drive, &profile, 41, chat, &root, 100)?["uploaded"],
            1
        );
        assert_eq!(drive.messages.last().unwrap().1, b"still editing");
    }
    Ok(())
}

#[test]
fn targeted_retry_isolated_from_missing_blocked_and_ambiguous_names() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake::default();
    fs::create_dir(root.join("sub"))?;
    fs::write(root.join("sub/good.txt"), b"keep")?;
    fs::write(root.join("other.txt"), b"later")?;
    fs::write(root.join("sub/.env"), b"secret")?;
    let names = [
        "gone.txt",
        "sub/good.txt",
        "sub/good.txt",
        "../other.txt",
        "sub/.env",
        "sub//good.txt",
        "absent/child.txt",
    ]
    .map(str::to_string);
    for expected in [1, 0] {
        let reply = run_progress(
            &mut drive,
            &profile,
            41,
            0,
            &root,
            Policy {
                resend: None,
                receive: true,
                snapshot: None,
                rules: &Rules::SYNC,
                retry: Some(&names),
                limit: 100,
                repair: false,
                approval: None,
                imports: None,
            },
            &mut |_| Ok(()),
        )?;
        assert_eq!(reply["uploaded"], expected);
        assert_eq!(reply["skipped"], 5);
        let issues = reply["issues"].as_array().unwrap();
        assert_eq!(
            issues.iter().filter(|v| v["reason"] == "missing").count(),
            2
        );
        assert_eq!(issues.iter().filter(|v| v["reason"] == "rules").count(), 3);
    }
    assert_eq!(drive.messages.len(), 1);
    assert_eq!(drive.messages[0].0.name, "good.txt");
    Ok(())
}

#[test]
fn selective_sync_filters_apply_to_full_retry_and_incoming_files() -> Result<()> {
    for chat in [0, -7] {
        let (_temp, profile, root) = folder()?;
        let mut drive = Fake {
            chat,
            ..Default::default()
        };
        let wanted = [
            ".config/inner.txt",
            "build.Ps1",
            "app.js",
            "setup.EXE",
            ".gitignore",
        ];
        let excluded = [
            "cache/ignore.txt",
            "a.Log",
            "test.db",
            "test.db-wal",
            "secret.session",
            "cookies.sqlite",
            ".env",
            ".env.dev",
            ".ssh/config",
            ".git/config",
            "id_ed25519",
            "desktop.ini",
            "bad.lnk",
            "secret.tfskey",
            "folder/tmp01.tmpdata",
            "документы/пароль.txt",
        ];
        for name in wanted.iter().chain(excluded.iter()) {
            let path = root.join(name);
            fs::create_dir_all(path.parent().unwrap())?;
            fs::write(path, name)?;
        }
        let rules = Rules {
            exclude: vec![
                "cache".into(),
                "*.log".into(),
                "tmp*.*data".into(),
                "ПАРОЛЬ.*".to_lowercase(),
            ],
            ..Rules::READ_SYNC
        };
        let sync =
            |drive: &mut Fake, rules: &Rules, retry: Option<&[String]>, approval: Option<&str>| {
                run_progress(
                    drive,
                    &profile,
                    41,
                    chat,
                    &root,
                    Policy {
                        resend: None,
                        receive: true,
                        snapshot: None,
                        rules,
                        retry,
                        limit: 1000,
                        repair: retry.is_none(),
                        approval,
                        imports: None,
                    },
                    &mut |_| Ok(()),
                )
            };
        let first = sync(&mut drive, &rules, None, None)?;
        assert_eq!(first["uploaded"], wanted.len(), "{first}");
        assert_eq!(first["skipped"], excluded.len());
        assert_eq!(first["excludedCount"], excluded.len());
        assert!(
            first["exclusions"]
                .as_array()
                .unwrap()
                .iter()
                .any(|e| e["reason"] == "mask")
        );
        let names = drive
            .messages
            .iter()
            .map(|(f, _)| tree_path(f).unwrap().split_once('/').unwrap().1)
            .collect::<BTreeSet<_>>();
        assert_eq!(names, BTreeSet::from(wanted));
        assert_eq!(sync(&mut drive, &rules, None, None)?["uploaded"], 0);
        let retry = excluded.map(str::to_string);
        assert_eq!(sync(&mut drive, &rules, Some(&retry), None)?["uploaded"], 0);
        assert_eq!(drive.messages.len(), wanted.len());
        assert!(sync(&mut drive, &Rules::READ_BACKUP, None, None).is_err());
        if chat == 0 {
            drive.add("from-chat.exe", b"fixture");
            drive.add("from-chat.log", b"masked");
            drive.add("new.js", b"script");
            drive.add(".env", b"pass");
            drive.add(".config/incoming.txt", b"hidden");
            assert_eq!(sync(&mut drive, &Rules::SYNC, None, None)?["downloaded"], 1);
            assert!(!root.join("from-chat.exe").exists());
            let prompt = sync(&mut drive, &rules, None, None)?;
            assert_eq!(prompt["restricted"].as_array().unwrap().len(), 3);
            assert_eq!(prompt["downloaded"], 0);
            let accepted = sync(&mut drive, &rules, None, prompt["token"].as_str())?;
            assert_eq!(
                accepted["downloaded"],
                3,
                "{accepted} {:?} {:?}",
                root.join(".config/incoming.txt").exists(),
                root.join("from-chat.exe").exists()
            );
            assert_eq!(fs::read(root.join("from-chat.exe"))?, b"fixture");
            assert_eq!(fs::read(root.join(".env"))?, b".env");
            assert_eq!(sync(&mut drive, &rules, None, None)?["uploaded"], 0);
        }
    }
    Ok(())
}

#[test]
fn sync_exclusion_preview_is_bounded_and_rules_are_validated_once() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    fs::create_dir(root.join("cache"))?;
    for i in 0..250 {
        fs::write(root.join(format!("omit-{i}.log")), b"log")?;
    }
    fs::write(root.join("cache/ignore.txt"), b"ignore")?;
    fs::write(root.join("keep.txt"), b"keep")?;
    let request: Request = serde_json::from_value(json!({"chat":0,"folder":root,"rules":{
        "Scripts":false,"Programs":false,"DotNames":false,"EnvironmentFiles":false,
        "Databases":false,"Exclude":["*OmiT-*.LOG","Cache"]}}))?;
    let mut drive = Fake::default();
    let result = run_progress(
        &mut drive,
        &profile,
        41,
        0,
        &root,
        Policy {
            resend: None,
            receive: true,
            snapshot: None,
            rules: &request.rules,
            retry: None,
            imports: None,
            approval: None,
            limit: 100,
            repair: true,
        },
        &mut |_| Ok(()),
    )?;
    assert_eq!(result["uploaded"], 1);
    assert_eq!(result["excludedCount"], 251);
    assert_eq!(result["exclusions"].as_array().unwrap().len(), 200);
    for mask in ["../escape", "some/path", "C:/root", "bad\nname"] {
        assert!(
            Rules {
                exclude: vec![mask.into()],
                ..Rules::SYNC
            }
            .validate(false)
            .is_err()
        );
    }
    Ok(())
}

#[test]
#[cfg(windows)]
fn confirmed_empty_snapshot_requires_an_empty_locked_source() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let name = "draft.txt";
    let path = root.join(name);
    let mut drive = Fake::default();
    fs::write(&path, b"old version")?;
    run(&mut drive, &profile, 41, 0, &root, 100)?;
    for empty in [false, true] {
        if empty {
            fs::write(&path, [])?;
        }
        let lock = File::options().write(true).open(&path)?;
        let batch = Shadow::prepare(&profile, 41, 0, &root, Rules::SYNC, vec![name.into()])?;
        let proof = batch.description();
        let stage = Path::new(proof["marker"].as_str().unwrap())
            .parent()
            .unwrap();
        fs::write(stage.join(name), [])?;
        let result = batch.publish(&mut drive, &profile, 41, 0, 100, &mut |_| Ok(()));
        if empty {
            assert_eq!(proof["bytes"], 0);
            assert_eq!(result?["uploaded"], 1);
            assert!(drive.messages.last().unwrap().1.is_empty());
        } else {
            assert!(result.is_err());
            assert_eq!(drive.messages.len(), 1);
        }
        batch.close()?;
        drop(lock);
    }
    assert_eq!(run(&mut drive, &profile, 41, 0, &root, 100)?["uploaded"], 0);
    assert_eq!(drive.messages.len(), 2);
    Ok(())
}

#[test]
#[cfg(windows)]
fn shadow_upload_uses_live_journal_and_never_replaces_the_original() -> Result<()> {
    for chat in [0, -7] {
        let (_temp, profile, root) = folder()?;
        let mut drive = Fake {
            chat,
            ..Default::default()
        };
        fs::create_dir(root.join("sub"))?;
        let original = root.join("sub/doc.txt");
        let stable = root.join("book.docx");
        fs::write(&original, b"version A")?;
        fs::write(&stable, b"unchanged")?;
        let mut writer = File::options().write(true).open(&original)?;
        let other = File::options().write(true).open(&stable)?;
        let first = run(&mut drive, &profile, 41, chat, &root, 100)?;
        assert_eq!(first["busy"].as_array().unwrap().len(), 2);
        let names = [
            "sub/doc.txt",
            "book.docx",
            "sub/doc.txt",
            "../escape",
            "key.tfskey",
            "live.db",
            "bad.exe",
            "unrelated.txt",
            ".env",
        ]
        .map(str::to_string);
        fs::write(root.join("unrelated.txt"), b"later")?;
        assert!(Shadow::prepare(&profile, 51, chat, &root, Rules::SYNC, names.to_vec()).is_err());
        for attempt in 0..2 {
            let batch = Shadow::prepare(&profile, 41, chat, &root, Rules::SYNC, names.to_vec())?;
            let proof = batch.description();
            assert_eq!(proof["paths"], json!(["sub/doc.txt", "book.docx"]));
            let scratch = Path::new(proof["marker"].as_str().unwrap())
                .parent()
                .unwrap();
            fs::create_dir(scratch.join("sub"))?;
            fs::write(scratch.join("sub/doc.txt"), b"version A")?;
            fs::write(scratch.join("book.docx"), b"unchanged")?;
            fs::write(scratch.join("unrelated.txt"), b"no")?;
            assert!(
                batch
                    .publish(&mut drive, &profile, 41, chat - 1, 100, &mut |_| Ok(()))
                    .is_err()
            );
            drive.lost = attempt == 0;
            let response = batch.publish(&mut drive, &profile, 41, chat, 100, &mut |_| Ok(()))?;
            assert!(response.get("revisit").is_none());
            assert_eq!(drive.messages.len(), 2, "{response}");
            assert!(
                drive
                    .messages
                    .iter()
                    .all(|(m, _)| m.caption.contains("\nРабота/"))
            );
            batch.close()?;
            assert!(!scratch.exists());
        }
        writer.write_all(b"version B")?;
        drop((writer, other));
        assert_eq!(fs::read(&original)?, b"version B");
        let next = run(&mut drive, &profile, 41, chat, &root, 100)?;
        assert_eq!(next["uploaded"], 2, "{next}");
        assert_eq!(
            run(&mut drive, &profile, 41, chat, &root, 100)?["uploaded"],
            0
        );
        assert_eq!(drive.messages.len(), 4);
        for bytes in [
            b"version A".as_slice(),
            b"version B",
            b"unchanged",
            b"later",
        ] {
            assert_eq!(drive.messages.iter().filter(|(_, b)| b == bytes).count(), 1);
        }
    }
    Ok(())
}

#[test]
fn abandoned_staging_cleanup_is_limited_to_private_marked_folders() -> Result<()> {
    let (_temp, profile, _root) = folder()?;
    let abandoned = staging::scratch(&profile)?.keep();
    fs::write(abandoned.join("old.txt"), b"temporary")?;
    let unrelated = profile.join("sync-stage-123456789012345678901234");
    fs::create_dir(&unrelated)?;
    fs::write(unrelated.join(".notfs-stage"), b"unrelated")?;
    fs::write(unrelated.join("keep.txt"), b"keep")?;
    staging::cleanup(&profile)?;
    assert!(!abandoned.exists());
    assert_eq!(fs::read(unrelated.join("keep.txt"))?, b"keep");
    Ok(())
}

#[test]
fn watcher_batch_ignores_office_and_editor_files_but_sends_the_saved_document() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake::default();
    fs::write(root.join("doc.docx"), b"v1")?;
    run(&mut drive, &profile, 41, 0, &root, 100)?;
    let service = [
        "~$doc.docx",
        ".~lock.doc.docx#",
        ".doc.docx.swp",
        "temp.SWP",
        "$scratch",
        ".hidden/item.txt",
        EMPTY_DIR,
    ];
    for relative in service {
        let path = root.join(relative);
        fs::create_dir_all(path.parent().unwrap())?;
        fs::write(path, b"temporary")?;
    }
    let mut paths = service.map(String::from).to_vec();
    for edit in [false, true] {
        if edit {
            fs::write(root.join("doc.docx"), b"new version")?;
            paths.push("doc.docx".into());
        }
        let batch = run_progress(
            &mut drive,
            &profile,
            41,
            0,
            &root,
            Policy {
                resend: None,
                receive: false,
                snapshot: None,
                rules: &Rules::SYNC,
                retry: Some(&paths),
                imports: None,
                approval: None,
                limit: 100,
                repair: false,
            },
            &mut |_| Ok(()),
        )?;
        assert_eq!(batch["skipped"], 0, "{batch}");
        assert!(batch.get("issues").is_none());
        assert_eq!(batch["uploaded"], u64::from(edit));
    }
    assert_eq!(drive.messages.len(), 2);
    assert!(
        drive
            .messages
            .iter()
            .all(|(file, _)| file.name == "doc.docx")
    );
    Ok(())
}

#[test]
fn periodic_scan_skips_editor_artifacts_without_hiding_real_exclusions() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake::default();
    for name in [
        "~$doc.docx",
        ".~lock.doc.odt#",
        ".doc.swp",
        "temp.SWP",
        "doc.docx",
    ] {
        fs::write(root.join(name), b"local")?;
    }
    let first = run(&mut drive, &profile, 41, 0, &root, 100)?;
    assert_eq!(first["uploaded"], 1);
    assert_eq!(first["skipped"], 0, "{first}");
    fs::write(root.join("private.db"), b"local")?;
    let again = run(&mut drive, &profile, 41, 0, &root, 100)?;
    assert_eq!(again["uploaded"], 0);
    assert_eq!(again["skipped"], 1);
    assert_eq!(again["exclusions"][0]["path"], "private.db");
    Ok(())
}

#[test]
fn watcher_honors_dot_names_and_keeps_real_rule_and_read_errors() -> Result<()> {
    let (_temp, _profile, root) = folder()?;
    let mut stats = Stats::default();
    let names = [
        ".gitignore",
        ".~lock.docs.odt#",
        ".doc.swp",
        ".env",
        "private.db",
        "gone.txt",
    ];
    for name in &names[..5] {
        fs::write(root.join(name), b"local")?;
    }
    let found = retry_items(
        &Rules::READ_SYNC,
        &root,
        &names.map(String::from),
        &mut stats,
    )?;
    assert_eq!(
        found
            .values()
            .map(|item| item.relative.as_str())
            .collect::<Vec<_>>(),
        [".gitignore"]
    );
    assert_eq!(stats.skipped, 3);
    assert_eq!(
        stats.issues,
        [
            json!({"relative":".env","reason":"rules"}),
            json!({"relative":"private.db","reason":"rules"}),
            json!({"relative":"gone.txt","reason":"missing"}),
        ]
    );
    Ok(())
}

#[test]
fn server_files_are_never_plain_chat_documents_even_on_targeted_retry() -> Result<()> {
    for marker in ["PG_VERSION", "ibdata1", "aria_log_control"] {
        let (_temp, profile, root) = folder()?;
        let mut drive = Fake::default();
        fs::create_dir_all(root.join("data/base"))?;
        fs::write(root.join("data/base/184"), b"private rows")?;
        fs::write(root.join("data/another"), b"secret")?;
        fs::write(root.join("data").join(marker), b"marker")?;
        fs::write(root.join("doc.txt"), b"ok")?;
        let regular = run(&mut drive, &profile, 41, 0, &root, 100)?;
        assert_eq!(regular["uploaded"], 1, "{marker}");
        assert_eq!(regular["exclusions"][0]["reason"], "server");
        let retry = run_progress(
            &mut drive,
            &profile,
            41,
            0,
            &root,
            Policy {
                resend: None,
                receive: true,
                snapshot: None,
                rules: &Rules::SYNC,
                retry: Some(&["data/base/184".into()]),
                imports: None,
                approval: None,
                limit: 100,
                repair: false,
            },
            &mut |_| Ok(()),
        )?;
        assert_eq!(retry["uploaded"], 0);
        assert!(import_path(&root, "data/base/184").is_err());
        assert_eq!(drive.messages.len(), 1);
    }
    Ok(())
}

#[test]
fn renamed_sqlite_is_blocked_before_any_automatic_upload() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake::default();
    let db = rusqlite::Connection::open(root.join("data.bin"))?;
    db.execute_batch("CREATE TABLE secrets(text);INSERT INTO secrets VALUES('no plain chat');")?;
    drop(db);
    fs::write(root.join("doc.txt"), b"ok")?;
    let regular = run(&mut drive, &profile, 41, 0, &root, 100000)?;
    assert_eq!(regular["uploaded"], 1);
    assert_eq!(
        regular["issues"],
        json!([{"relative":"data.bin","reason":"databaseType"}])
    );
    assert_eq!(drive.messages.len(), 1);
    assert_eq!(drive.messages[0].0.name, "doc.txt");
    Ok(())
}

#[test]
fn sqlite_sidecars_of_unknown_extensions_never_enter_a_chat() -> Result<()> {
    for mode in ["WAL", "DELETE"] {
        let (_temp, profile, root) = folder()?;
        let mut drive = Fake::default();
        let db = rusqlite::Connection::open(root.join("private.bin"))?;
        db.execute_batch(&format!("PRAGMA journal_mode={mode};CREATE TABLE t(n); INSERT INTO t VALUES(71);BEGIN IMMEDIATE; INSERT INTO t VALUES(29);"))?;
        fs::write(root.join("my-journal"), b"ordinary text")?;
        let result = run(&mut drive, &profile, 41, 0, &root, 1_000_000)?;
        assert_eq!(result["uploaded"], 1, "{mode}");
        assert_eq!(drive.messages[0].0.name, "my-journal");
        // Crash leftovers are readable without the original process holding
        // a lock. Never let a delayed retry publish a raw WAL or journal.
        let names = if mode == "WAL" {
            vec!["private.bin-wal", "private.bin-shm"]
        } else {
            vec!["private.bin-journal"]
        };
        drop(db);
        for name in &names {
            fs::write(root.join(name), b"private pages")?;
        }
        let result = run(&mut drive, &profile, 41, 0, &root, 1_000_000)?;
        assert_eq!(result["uploaded"], 0, "{mode}");
        let mut stats = Stats::default();
        let paths = names
            .iter()
            .map(|name| name.to_string())
            .collect::<Vec<_>>();
        assert!(retry_items(&Rules::SYNC, &root, &paths, &mut stats)?.is_empty());
        assert_eq!(drive.messages.len(), 1);
    }
    Ok(())
}

#[test]
fn targeted_comparison_only_touches_the_requested_files() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake::default();
    fs::create_dir(root.join("docs"))?;
    fs::write(root.join("docs/current.txt"), b"current")?;
    drive.add("docs/current.txt", b"current");
    fs::write(root.join("another.txt"), b"other")?;
    drive.add("another.txt", b"other");
    drive.messages[1].0.caption.clear();
    let check = |paths: &[String]| {
        compare(
            (&Rules::SYNC, Some(paths)),
            &profile,
            41,
            0,
            &root,
            drive.messages.iter().map(|(f, _)| f),
            |_| panic!("receipt for unrelated file"),
        )
    };
    let result = check(&[
        "docs/current.txt".into(),
        "../unsafe".into(),
        "missing.txt".into(),
    ])?;
    assert_eq!(result["entries"].as_array().unwrap().len(), 1);
    assert_eq!(result["entries"][0]["relative"], "docs/current.txt");
    assert_eq!(result["entries"][0]["state"], "synced");
    assert_eq!(result["skipped"], 2);
    assert!(check(&[]).is_err());
    assert!(check(&vec!["another.txt".into(); 65]).is_err());
    Ok(())
}

#[test]
#[cfg(windows)]
fn backup_retry_reclaims_its_released_part_without_touching_a_live_sync() -> Result<()> {
    use std::os::windows::fs::OpenOptionsExt;
    let (_temp, profile, _root) = folder()?;
    let sync = staging::scratch(&profile)?;
    let unrelated = profile.join("backup-stage-123456789012345678901234");
    fs::create_dir(&unrelated)?;
    fs::write(unrelated.join(staging::MARKER), b"unrelated")?;
    let tmp = backup_scratch(&profile)?;
    let file = tmp.path().join("test.tfspart");
    fs::write(&file, b"encrypted")?;
    let lock = File::options().read(true).share_mode(0).open(&file)?;
    drop(tmp);
    drop(backup_scratch(&profile)?);
    assert!(file.exists() && file.parent().unwrap().join(staging::MARKER).is_file());
    drop(lock);
    drop(backup_scratch(&profile)?);
    assert!(!file.parent().unwrap().exists());
    assert!(sync.path().join(staging::MARKER).exists());
    assert_eq!(fs::read(unrelated.join(staging::MARKER))?, b"unrelated");
    Ok(())
}

#[test]
#[cfg(windows)]
fn abandoned_locked_stage_can_be_cleaned_on_next_login() -> Result<()> {
    use std::os::windows::fs::OpenOptionsExt;
    let (_temp, profile, _root) = folder()?;
    let stuck = staging::scratch(&profile)?.keep();
    let data = stuck.join("open.txt");
    fs::write(&data, b"private version")?;
    let lock = File::options().read(true).share_mode(0).open(&data)?;
    let free = staging::scratch(&profile)?.keep();
    fs::write(free.join("other.txt"), b"temporary")?;
    assert!(staging::cleanup(&profile).is_err());
    assert!(stuck.join(staging::MARKER).is_file() && !free.exists());
    drop(lock);
    staging::cleanup(&profile)?;
    assert!(!stuck.exists());
    Ok(())
}

#[test]
#[cfg(windows)]
fn a_waiting_edit_is_rehashed_after_unlock_even_if_size_and_time_match() -> Result<()> {
    use std::os::windows::fs::OpenOptionsExt;
    for chat in [0, -7] {
        for other in [None, Some(b"version B"), Some(b"version C")] {
            let (_temp, profile, root) = folder()?;
            let mut drive = Fake {
                chat,
                ..Fake::default()
            };
            let original = root.join("report.txt");
            fs::write(&original, b"version A")?;
            let stamp = original.metadata()?.modified()?;
            run(&mut drive, &profile, 41, chat, &root, 100)?;
            let writer = File::options().write(true).share_mode(0).open(&original)?;
            let retry = ["report.txt".to_owned()];
            let check = |drive: &mut Fake, manual: bool| {
                run_progress(
                    drive,
                    &profile,
                    41,
                    chat,
                    &root,
                    Policy {
                        resend: None,
                        receive: true,
                        rules: &Rules::SYNC,
                        retry: (!manual).then_some(&retry),
                        repair: manual,
                        approval: None,
                        snapshot: None,
                        imports: None,
                        limit: 100,
                    },
                    &mut |_| Ok(()),
                )
            };
            assert_eq!(check(&mut drive, true)?["busy"], json!(retry));
            (&writer).write_all(b"version B")?;
            writer.set_modified(stamp)?;
            drop(writer);
            assert_eq!(fs::metadata(&original)?.modified()?, stamp);
            if let Some(bytes) = other {
                drive.add("report.txt", bytes);
            }
            let next = check(&mut drive, false)?;
            assert_eq!(
                next["uploaded"],
                u64::from(other.is_none()),
                "{chat} {other:?}"
            );
            assert_eq!(next["conflicts"], u64::from(other == Some(b"version C")));
            assert_eq!(check(&mut drive, false)?["uploaded"], 0);
            assert_eq!(drive.messages.len(), 2);
            assert_eq!(fs::read(&original)?, b"version B");
        }
    }
    Ok(())
}

#[test]
fn retry_after_crash_mid_batch_does_not_duplicate_prior_documents() -> Result<()> {
    for chat in [0, -7] {
        let (_temp, profile, root) = folder()?;
        let mut drive = Fake {
            chat,
            lost: true,
            ..Fake::default()
        };
        let mut names = Vec::new();
        for n in 0..64 {
            let video = n % 2 == 0;
            let name = format!(
                "Проект {}/{}@17-12-2026_12-16-42.{}",
                n / 8,
                n % 8,
                if video { "mp4" } else { "jpg" }
            );
            let path = root.join(&name);
            fs::create_dir_all(path.parent().unwrap())?;
            fs::write(path, format!("content {n}"))?;
            names.push(name);
        }
        let rules = Rules::SYNC;
        let batch = || Policy {
            resend: None,
            receive: true,
            rules: &rules,
            retry: Some(&names),
            repair: false,
            approval: None,
            snapshot: None,
            imports: None,
            limit: 100,
        };
        let mut confirmed = 0;
        let interrupted = run_progress(
            &mut drive,
            &profile,
            41,
            chat,
            &root,
            batch(),
            &mut |event| {
                if event["stage"] == "sent" {
                    confirmed += 1;
                    if confirmed == 30 {
                        anyhow::bail!("interrupted");
                    }
                }
                Ok(())
            },
        );
        assert!(interrupted.is_err());
        assert_eq!(drive.messages.len(), 31);
        for expected in [33, 0, 0] {
            let resumed =
                run_progress(&mut drive, &profile, 41, chat, &root, batch(), &mut |_| {
                    Ok(())
                })?;
            assert_eq!(resumed["uploaded"], expected);
            assert_eq!(resumed["conflicts"], 0);
            assert_eq!(resumed["skipped"], 0);
        }
        assert_eq!(drive.messages.len(), 64);
        for (i, name) in names.iter().enumerate() {
            let matches = drive
                .messages
                .iter()
                .filter(|(m, _)| m.caption.ends_with(&format!("\nРабота/{name}")))
                .collect::<Vec<_>>();
            assert_eq!(matches.len(), 1);
            assert_eq!(matches[0].1, format!("content {i}").as_bytes());
        }
        assert_eq!(
            run(&mut drive, &profile, 41, chat, &root, 100)?["uploaded"],
            0
        );
    }
    Ok(())
}

#[test]
#[cfg(windows)]
fn a_large_shadow_batch_waits_for_live_bytes_and_versions_only_changes() -> Result<()> {
    for changed in [0, 20] {
        let (_temp, profile, root) = folder()?;
        let mut drive = Fake::default();
        let names = (0..24).map(|i| format!("draft{i}.txt")).collect::<Vec<_>>();
        let mut locks = Vec::new();
        for name in &names {
            let path = root.join(name);
            fs::write(&path, b"saved")?;
            locks.push(File::options().write(true).open(path)?);
        }
        let busy = run(&mut drive, &profile, 41, 0, &root, 100)?;
        assert_eq!(busy["busy"].as_array().unwrap().len(), names.len());
        let batch = Shadow::prepare(&profile, 41, 0, &root, Rules::SYNC, names.clone())?;
        let proof = batch.description();
        let scratch = Path::new(proof["marker"].as_str().unwrap())
            .parent()
            .unwrap();
        for name in &names {
            fs::write(scratch.join(name), b"saved")?;
        }
        let reply = batch.publish(&mut drive, &profile, 41, 0, 100, &mut |_| Ok(()))?;
        assert_eq!(reply["uploaded"], 24);
        batch.close()?;
        let waiting = run(&mut drive, &profile, 41, 0, &root, 100)?;
        assert_eq!(waiting["busy"].as_array().unwrap().len(), names.len());
        drop(locks);
        for name in names.iter().take(changed) {
            fs::write(root.join(name), b"other")?;
        }
        let complete = run(&mut drive, &profile, 41, 0, &root, 100)?;
        assert_eq!(complete["uploaded"], changed);
        assert_eq!(drive.messages.len(), 24 + changed);
        assert_eq!(run(&mut drive, &profile, 41, 0, &root, 100)?["uploaded"], 0);
    }
    Ok(())
}

#[test]
fn sync_rejects_executable_directory_paths_even_with_opt_in() {
    let rules = Rules::READ_SYNC;
    for name in [
        "unsafe.exe/good.txt",
        "nested/a.ps1/image.png",
        ".unsafe.js/data.txt",
        ".ssh/a.txt",
        ".notfs-stage",
    ] {
        assert!(!rules.sync_path(name), "{name}");
    }
    assert!(rules.sync_path(".config/scripts/file.ps1"));
    assert!(rules.sync_path("program.exe"));
    assert!(rules.sync_path(&["dir"; 64].join("/")));
    assert!(!rules.sync_path(&["dir"; 65].join("/")));
}

#[test]
fn audit_formats_and_pages() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let (_second, fresh, restored) = folder()?;
    let mut drive = Fake::default();
    let extensions = [
        "txt", "json", "xml", "csv", "log", "jpg", "png", "webp", "heic", "raw", "mp4", "mkv",
        "avi", "mov", "mp3", "flac", "wav", "zip", "7z", "rar", "tar", "zst", "iso", "bin", "pdf",
        "docx", "xlsx", "psd", "md", "bmp", "gif", "webm", "ogg", "rtf", "tiff", "epub", "css",
        "html", "svg", "yaml", "toml", "rs", "py", "jpg", "txt", "mp4", "bin", "zip",
    ];
    fs::create_dir(root.join("Фото 🪐"))?;
    let mut expected = Vec::new();
    for (i, ext) in extensions.iter().enumerate() {
        let path = format!("Фото 🪐/файл {i}.{ext}");
        let bytes = vec![i as u8; i * 31 + 1];
        fs::write(root.join(&path), &bytes)?;
        expected.push((path, bytes));
    }
    let sent = run(&mut drive, &profile, 41, 0, &root, 4096)?;
    assert_eq!(sent["uploaded"], 48, "{sent}");
    drive.pages = 0;
    let loaded = run(&mut drive, &fresh, 41, 0, &restored, 4096)?;
    assert_eq!(loaded["downloaded"], 48, "{loaded}");
    for (path, bytes) in expected {
        assert_eq!(fs::read(restored.join(&path))?, bytes, "{path}");
    }
    Ok(())
}

#[test]
fn audit_three_roots_in_one_group() -> Result<()> {
    let (temp, profile, _) = folder()?;
    let mut drive = Fake {
        chat: -7,
        ..Default::default()
    };
    let roots = ["Movies", "Work", "Home"].map(|s| temp.path().join(s));
    for (i, root) in roots.iter().enumerate() {
        fs::create_dir(root)?;
        for n in 0..48u8 {
            fs::write(root.join(format!("file-{n}.txt")), [i as u8, n])?;
        }
        assert_eq!(
            run(&mut drive, &profile, 41, -7, root, 100)?["uploaded"],
            48
        );
    }
    fs::write(roots[1].join("file-23.txt"), b"new work file")?;
    for (i, root) in roots.iter().enumerate() {
        let result = run(&mut drive, &profile, 41, -7, root, 100)?;
        assert_eq!(result["uploaded"], u64::from(i == 1));
        assert_eq!(result["conflicts"], 0);
    }
    assert_eq!(drive.messages.len(), 145);
    assert_eq!(drive.downloads, 0);
    let latest: BTreeMap<_, _> = drive
        .messages
        .iter()
        .map(|(f, bytes)| (tree_path(f).unwrap(), bytes))
        .collect();
    assert_eq!(latest.len(), 144);
    for root in &roots {
        for n in 0..48u8 {
            let name = format!("file-{n}.txt");
            let path = format!("{}/{name}", root.file_name().unwrap().to_str().unwrap());
            assert_eq!(*latest[path.as_str()], fs::read(root.join(name))?);
        }
    }
    Ok(())
}

#[test]
fn empty_entries_round_trip_and_truncation_becomes_latest() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let (_fresh, new_profile, restored) = folder()?;
    let mut drive = Fake::default();
    fs::create_dir_all(root.join("a/b"))?;
    fs::write(root.join("zero.txt"), [])?;
    let file = root.join("plan.txt");
    fs::write(&file, b"ABC")?;
    assert_eq!(run(&mut drive, &profile, 41, 0, &root, 100)?["uploaded"], 3);
    fs::write(&file, [])?;
    assert_eq!(run(&mut drive, &profile, 41, 0, &root, 100)?["uploaded"], 1);
    assert_eq!(run(&mut drive, &profile, 41, 0, &root, 100)?["uploaded"], 0);
    run(&mut drive, &new_profile, 41, 0, &restored, 100)?;
    for name in ["plan.txt", "zero.txt"] {
        assert_eq!(fs::metadata(restored.join(name))?.len(), 0);
    }
    assert_eq!(fs::read_dir(restored.join("a/b"))?.count(), 0);
    fs::write(&file, b"again")?;
    assert_eq!(run(&mut drive, &profile, 41, 0, &root, 100)?["uploaded"], 1);
    assert_eq!(drive.messages.last().unwrap().1, b"again");
    Ok(())
}

#[test]
fn automatic_audit_catches_preserved_timestamps_and_legacy_index() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake {
        chat: -7,
        ..Default::default()
    };
    let file = root.join("plan.txt");
    fs::write(&file, b"ABC")?;
    let original = fs::metadata(&file)?.modified()?;
    run(&mut drive, &profile, 41, -7, &root, 100)?;
    let path = index_path(&profile, 41, -7, &paths::resolve(&root)?)?;
    for bytes in [b"XYZ", b"123", b"456"] {
        if bytes == b"456" {
            // A clock rollback must not defer verification into the future.
            let mut index = Index::load(&path)?;
            index.last_audit += 86_400;
            for record in index.records.values_mut() {
                record.stamp = None;
            }
            index.store(&path)?;
        } else if bytes == b"123" || !cfg!(windows) {
            let mut data: Value = serde_json::from_slice(&fs::read(&path)?)?;
            data.as_object_mut().unwrap().remove("last_audit");
            for record in data["records"].as_object_mut().unwrap().values_mut() {
                record.as_object_mut().unwrap().remove("stamp");
            }
            fs::write(&path, serde_json::to_vec(&data)?)?;
        }
        fs::write(&file, bytes)?;
        File::options()
            .write(true)
            .open(&file)?
            .set_modified(original)?;
        assert_eq!(
            run(&mut drive, &profile, 41, -7, &root, 100)?["uploaded"],
            1
        );
        assert_eq!(drive.messages.last().unwrap().1, bytes);
        assert_eq!(
            run(&mut drive, &profile, 41, -7, &root, 100)?["uploaded"],
            0
        );
    }
    Ok(())
}

#[test]
fn empty_root_and_reserved_marker_do_not_leak_or_repeat() -> Result<()> {
    for chat in [0, -7] {
        let (_temp, profile, root) = folder()?;
        let mut drive = Fake {
            chat,
            ..Default::default()
        };
        assert_eq!(
            run(&mut drive, &profile, 41, chat, &root, 100)?["uploaded"],
            1
        );
        assert_eq!(
            run(&mut drive, &profile, 41, chat, &root, 100)?["uploaded"],
            0
        );
        assert_eq!(drive.messages.len(), 1);
        assert_eq!(fs::read_dir(&root)?.count(), 0);
        fs::write(root.join(EMPTY_DIR), b"not a marker")?;
        let result = run(&mut drive, &profile, 41, chat, &root, 100)?;
        assert_eq!(result["skipped"], 1);
        assert_eq!(result["exclusions"][0]["reason"], "service");
        assert_eq!(result["exclusions"][0]["path"], EMPTY_DIR);
        assert_eq!(fs::read(root.join(EMPTY_DIR))?, b"not a marker");
    }
    Ok(())
}

#[test]
fn watcher_batch_versions_only_changed_paths_even_if_size_and_time_match() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake {
        chat: -7,
        ..Default::default()
    };
    let names: Vec<_> = (0..64).map(|id| format!("{id}.txt")).collect();
    for name in &names {
        fs::write(root.join(name), b"before")?;
    }
    fs::write(root.join("later.txt"), b"before")?;
    assert_eq!(
        run(&mut drive, &profile, 41, -7, &root, 100)?["uploaded"],
        65
    );
    // A watcher notification can also be a metadata-only save. A file
    // outside this batch will be handled by the next notification.
    for name in names.iter().take(20) {
        let path = root.join(name);
        let stamp = path.metadata()?.modified()?;
        fs::write(&path, b"edited")?;
        File::options()
            .write(true)
            .open(path)?
            .set_modified(stamp)?;
    }
    fs::write(root.join("later.txt"), b"out of batch")?;
    for expected in [20, 0] {
        let result = run_progress(
            &mut drive,
            &profile,
            41,
            -7,
            &root,
            Policy {
                resend: None,
                receive: false,
                rules: &Rules::SYNC,
                retry: Some(&names),
                repair: false,
                approval: None,
                snapshot: None,
                imports: None,
                limit: 100,
            },
            &mut |_| Ok(()),
        )?;
        assert_eq!(result["uploaded"], expected);
        assert_eq!(result["conflicts"], 0);
    }
    assert_eq!(drive.messages.len(), 85);
    for (doc, data) in &drive.messages[65..] {
        assert!(names[..20].contains(&doc.name));
        assert_eq!(data, b"edited");
    }
    assert_eq!(
        run(&mut drive, &profile, 41, -7, &root, 100)?["uploaded"],
        1
    );
    assert_eq!(drive.messages.last().unwrap().0.name, "later.txt");
    Ok(())
}

#[test]
fn overdue_audit_versions_each_edit_even_when_timestamps_match() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake {
        chat: -7,
        ..Default::default()
    };
    let names: Vec<_> = (0..20).map(|id| root.join(format!("{id}.txt"))).collect();
    for path in &names {
        fs::write(path, b"before")?;
    }
    assert_eq!(
        run(&mut drive, &profile, 41, -7, &root, 100)?["uploaded"],
        20
    );
    let path = index_path(&profile, 41, -7, &paths::resolve(&root)?)?;
    let mut index = Index::load(&path)?;
    index.last_audit = 1;
    for record in index.records.values_mut() {
        record.stamp = None;
    }
    index.store(&path)?;
    for path in &names {
        let stamp = path.metadata()?.modified()?;
        fs::write(path, b"edited")?;
        File::options()
            .write(true)
            .open(path)?
            .set_modified(stamp)?;
    }
    let confirmed = run(&mut drive, &profile, 41, -7, &root, 100)?;
    assert_eq!(confirmed["uploaded"], 20);
    assert_eq!(drive.messages.len(), 40);
    assert!(Index::load(&path)?.last_audit > 1);
    assert_eq!(
        run(&mut drive, &profile, 41, -7, &root, 100)?["uploaded"],
        0
    );
    Ok(())
}

#[test]
fn lost_directory_receipt_is_verified_without_reposting() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    fs::create_dir(root.join("sub"))?;
    let mut drive = Fake {
        lost: true,
        ..Default::default()
    };
    run(&mut drive, &profile, 41, 0, &root, 100)?;
    drive.lost = false;
    let checked = run(&mut drive, &profile, 41, 0, &root, 100)?;
    assert_eq!(checked["uploaded"], 0);
    assert_eq!(checked["skipped"], 0);
    assert_eq!(drive.messages.len(), 1);
    assert_eq!(drive.verifications, 1);
    assert_eq!(fs::read_dir(root.join("sub"))?.count(), 0);
    Ok(())
}

#[test]
fn removal_retires_only_one_topic_and_requires_explicit_reconnection() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let profile = paths::resolve(&profile)?;
    let root = paths::resolve(&root)?;
    let general = -6_000_000_000_000_000_001;
    let work = general - 1;
    let mut drive = Fake {
        chat: general,
        ..Default::default()
    };
    fs::write(root.join("plan.txt"), b"first")?;
    run(&mut drive, &profile, 41, general, &root, 100)?;
    drive.chat = work;
    run(&mut drive, &profile, 41, work, &root, 100)?;
    assert_eq!(drive.messages.len(), 2);
    let previous = index_path(&profile, 41, work, &root)?;
    assert_ne!(previous, index_path(&profile, 41, general, &root)?);
    drive.messages.retain(|(file, _)| file.chat_id != work);
    retire(
        &profile,
        41,
        work,
        "Работа",
        &blake3::hash(b"operation").to_string(),
    )?;
    assert!(previous.exists());
    assert_ne!(previous, index_path(&profile, 41, work, &root)?);
    assert_eq!(
        folder_status(&mut drive, &profile, 41, work, &root)?["state"],
        "removed"
    );
    assert!(run(&mut drive, &profile, 41, work, &root, 100).is_err());
    assert_eq!(drive.messages.len(), 1);
    assert_eq!(fs::read(root.join("plan.txt"))?, b"first");
    drive.chat = general;
    assert_eq!(
        folder_status(&mut drive, &profile, 41, general, &root)?["state"],
        "known"
    );
    assert_eq!(
        run(&mut drive, &profile, 41, general, &root, 100)?["uploaded"],
        0
    );
    drive.chat = work;
    reconnect(&profile, 41, work, &root)?;
    assert_eq!(
        folder_status(&mut drive, &profile, 41, work, &root)?["state"],
        "known"
    );
    assert_eq!(
        run(&mut drive, &profile, 41, work, &root, 100)?["uploaded"],
        1
    );
    assert_eq!(drive.messages.len(), 2);
    Ok(())
}

// Review: a file that can never be sent must not turn the daily byte audit and
// the full history walk into work repeated by every one-minute sweep.
#[test]
fn review_permanent_issue_does_not_repeat_the_full_audit() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake {
        chat: -7,
        ..Default::default()
    };
    fs::write(root.join("plan.txt"), b"ABC")?;
    fs::write(root.join("data.bin"), b"SQLite format 3\0payload")?;
    let first = run(&mut drive, &profile, 41, -7, &root, 100)?;
    assert_eq!(first["uploaded"], 1);
    assert_eq!(first["issues"][0]["reason"], "databaseType");
    let path = index_path(&profile, 41, -7, &paths::resolve(&root)?)?;
    assert!(
        Index::load(&path)?.last_audit > 0,
        "audit repeats every pass"
    );
    drive.group_pages = 0;
    let second = run(&mut drive, &profile, 41, -7, &root, 100)?;
    assert_eq!(second["uploaded"], 0);
    assert_eq!(second["issues"][0]["reason"], "databaseType");
    assert_eq!(drive.group_pages, 0, "the whole chat is read every pass");
    Ok(())
}

#[test]
fn a_policy_skip_is_rechecked_without_revisiting_the_whole_chat() -> Result<()> {
    for case in ["sqlite", "limit"] {
        let (_temp, profile, root) = folder()?;
        let mut drive = Fake {
            chat: -7,
            ..Default::default()
        };
        for i in 0..11 {
            drive.add(&format!("other-{i}.txt"), b"unrelated");
        }
        fs::write(root.join("plan.txt"), b"ABC")?;
        let path = root.join("data.bin");
        let body = b"SQLite format 3\0payload";
        let normal = vec![b'x'; body.len()];
        let limit = if case == "sqlite" { 100 } else { 10 };
        fs::write(
            &path,
            if case == "sqlite" {
                body.as_slice()
            } else {
                normal.as_slice()
            },
        )?;
        let modified = path.metadata()?.modified()?;
        let first = run(&mut drive, &profile, 41, -7, &root, limit)?;
        assert_eq!(first["uploaded"], 1);
        let index = index_path(&profile, 41, -7, &paths::resolve(&root)?)?;
        let audit = Index::load(&index)?.last_audit;
        assert!(audit > 0);
        let mut messages = drive.messages.len();
        for _ in 0..100 {
            drive.group_pages = 0;
            let result = run(&mut drive, &profile, 41, -7, &root, limit)?;
            assert_eq!(
                result["issues"][0]["reason"],
                if case == "sqlite" {
                    "databaseType"
                } else {
                    "size"
                }
            );
            assert_eq!(result["uploaded"], 0);
            assert_eq!(drive.group_pages, 0);
            assert_eq!(Index::load(&index)?.last_audit, audit);
        }
        // A same-size replacement preserving the timestamp must be noticed.
        if case == "sqlite" {
            fs::remove_file(&path)?;
            fs::write(&path, &normal)?;
            File::options()
                .write(true)
                .open(&path)?
                .set_modified(modified)?;
        }
        let allowed = run(&mut drive, &profile, 41, -7, &root, 100)?;
        assert_eq!(allowed["uploaded"], 1);
        assert!(drive.group_pages > 0);
        messages += 1;
        assert_eq!(drive.messages.len(), messages);
        assert_eq!(drive.messages.last().unwrap().1, normal);
        assert_eq!(
            run(&mut drive, &profile, 41, -7, &root, 100)?["uploaded"],
            0
        );
    }
    Ok(())
}

#[test]
fn one_history_walk_per_batch_and_none_for_unchanged_files() -> Result<()> {
    for new_count in [1, 4] {
        let (_temp, profile, root) = folder()?;
        let mut drive = Fake {
            chat: -7,
            ..Default::default()
        };
        for i in 0..11 {
            drive.add(&format!("other-{i}.txt"), b"unrelated");
        }
        fs::write(root.join("plan.txt"), b"ABC")?;
        run(&mut drive, &profile, 41, -7, &root, 100)?;
        drive.group_pages = 0;
        for i in 0..new_count {
            fs::write(root.join(format!("more-{i}.txt")), b"test")?;
        }
        let result = run(&mut drive, &profile, 41, -7, &root, 100)?;
        assert_eq!(result["uploaded"], new_count);
        assert_eq!(drive.group_pages, 6);
        drive.group_pages = 0;
        assert_eq!(
            run(&mut drive, &profile, 41, -7, &root, 100)?["uploaded"],
            0
        );
        assert_eq!(drive.group_pages, 0);
    }
    Ok(())
}

#[test]
fn warning_fingerprint_covers_omitted_paths_reasons_and_conflicts() {
    fn sample(reverse: bool, last: &str, reason: &str, conflict: &str) -> String {
        let mut stats = Stats::default();
        for n in 0..65 {
            let item = if reverse { 64 - n } else { n };
            if item == 64 {
                stats.issue(last, reason);
            } else {
                stats.issue(&format!("item-{item}"), "read");
            }
        }
        stats.conflict(conflict);
        assert_eq!(stats.issues.len(), 64);
        stats.warning_key().unwrap()
    }
    assert!(Stats::default().warning_key().is_none());
    let key = sample(false, "last", "size", "id");
    assert_eq!(key, sample(true, "last", "size", "id"));
    assert_ne!(key, sample(false, "other", "size", "id"));
    assert_ne!(key, sample(false, "last", "path", "id"));
    assert_ne!(key, sample(false, "last", "size", "other"));
}
