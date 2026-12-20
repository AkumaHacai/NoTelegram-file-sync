use super::*;

// Simulate the app closing at a precise durable write. Even when the receipt
// itself was lost, the previous write still identifies the ciphertext.
#[derive(Default)]
struct Desktop {
    state: Option<Value>,
    fail_write: Option<usize>,
    writes: usize,
}

impl Desktop {
    fn run(
        &mut self,
        job: &Job<'_>,
        remote: &mut Store,
        folder: &Path,
        key: key::Key,
    ) -> Result<(Value, DriveFile)> {
        let plan = job.preview(folder)?;
        let state = self.state.clone().unwrap_or_else(|| json!({}));
        job.create_with_receipts(
            remote,
            folder,
            key,
            plan["token"].as_str().unwrap(),
            Some(state),
            &mut |event| {
                if event["event"] == "backupCheckpoint" {
                    self.writes += 1;
                    ensure!(Some(self.writes) != self.fail_write, "simulated app exit");
                    self.state = Some(event["state"].clone());
                }
                Ok(())
            },
        )
    }
}

#[test]
fn lost_receipt_reuses_part_envelope_and_catalog_in_all_key_modes() -> Result<()> {
    for mode in ["local", "saved", "chat"] {
        let dir = tempdir()?;
        let source = dir.path().join("docs");
        let profile = dir.path().join("profile");
        let writer = job(&profile)?;
        fs::create_dir(&source)?;
        fs::write(source.join("private-filename.txt"), b"document")?;
        let key = || {
            if mode == "local" {
                key::Key::Local(dir.path().join("my.tfskey"))
            } else {
                cloud(mode == "saved")
            }
        };
        let count = if mode == "local" { 2 } else { 3 };
        let mut remote = Store::default();
        let mut desktop = Desktop::default();
        for index in 0..count {
            desktop.fail_write = Some(desktop.writes + 3);
            // After a restart a recovered receipt also costs one journal write.
            assert!(desktop.run(&writer, &mut remote, &source, key()).is_err());
            assert_eq!(remote.files.len(), index + 1, "{mode}");
            let serialized = desktop.state.as_ref().unwrap().to_string();
            assert!(
                !serialized.contains("private-filename")
                    && !serialized.contains("backup test passphrase")
                    && !serialized.contains("my.tfskey")
            );
        }
        let (result, root) = desktop.run(&writer, &mut remote, &source, key())?;
        assert_eq!(remote.files.len(), count);
        assert_eq!(result["parts"], 1);
        writer.verify(&mut remote, &root, key(), &mut |_| Ok(()))?;
        let (_, again) = desktop.run(&writer, &mut remote, &source, key())?;
        assert_eq!(root, again);
        assert_eq!(remote.files.len(), count);
    }
    Ok(())
}

#[test]
fn interruption_between_two_parts_reuses_confirmed_part_and_restores() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let writer = job(&profile)?;
    let source = dir.path().join("docs");
    fs::create_dir(&source)?;
    let mut random = vec![0u8; BLOCK_SIZE * 2];
    blake3::Hasher::new().finalize_xof().fill(&mut random);
    fs::write(source.join("two.bin"), &random)?;
    let key = || key::Key::Local(dir.path().join("test.tfskey"));
    let mut remote = Store {
        fail_at: Some(1),
        ..Default::default()
    };
    let mut desktop = Desktop::default();
    assert!(desktop.run(&writer, &mut remote, &source, key()).is_err());
    assert_eq!(remote.files.len(), 1);
    let first = remote.files[0].0.clone();
    remote.fail_at = None;
    let (result, root) = desktop.run(&writer, &mut remote, &source, key())?;
    assert_eq!(result["parts"], 2);
    assert_eq!(remote.files.len(), 3);
    assert_eq!(remote.files[0].0, first);
    let dest = dir.path().join("restored");
    writer.restore(&mut remote, &root, key(), &dest, None, &mut |_| Ok(()))?;
    assert_eq!(fs::read(dest.join("two.bin"))?, random);
    Ok(())
}

#[test]
fn missing_or_replaced_uncertain_upload_never_causes_another_send() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let job = job(&profile)?;
    let source = dir.path().join("docs");
    fs::create_dir(&source)?;
    fs::write(source.join("note.txt"), b"before")?;
    let key = || key::Key::Local(dir.path().join("test.tfskey"));
    let mut remote = Store::default();
    let mut desktop = Desktop {
        fail_write: Some(3),
        ..Default::default()
    };
    assert!(desktop.run(&job, &mut remote, &source, key()).is_err());
    let mut original = remote.files.pop().unwrap();
    let err = desktop.run(&job, &mut remote, &source, key()).unwrap_err();
    assert_eq!(err.to_string(), PENDING);
    assert!(remote.files.is_empty());
    original.1[0] ^= 1;
    remote.files.push(original);
    let err = desktop.run(&job, &mut remote, &source, key()).unwrap_err();
    assert_eq!(err.to_string(), INVALID_STATE);
    assert_eq!(remote.files.len(), 1);
    fs::write(source.join("note.txt"), b"changed and longer")?;
    let err = desktop.run(&job, &mut remote, &source, key()).unwrap_err();
    assert_eq!(err.to_string(), INVALID_STATE);
    assert_eq!(remote.files.len(), 1);
    Ok(())
}

#[test]
fn changed_plaintext_with_the_same_length_and_mtime_cannot_reuse_a_part() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let writer = job(&profile)?;
    let source = dir.path().join("docs");
    fs::create_dir(&source)?;
    let file = source.join("note.txt");
    fs::write(&file, b"version A")?;
    let timestamp = fs::metadata(&file)?.modified()?;
    let key = || key::Key::Local(dir.path().join("test.tfskey"));
    let mut remote = Store {
        fail_at: Some(1),
        ..Default::default()
    };
    let mut desktop = Desktop::default();
    assert!(desktop.run(&writer, &mut remote, &source, key()).is_err());
    remote.fail_at = None;
    let token = writer.preview(&source)?["token"].clone();
    fs::write(&file, b"version B")?;
    File::options()
        .write(true)
        .open(&file)?
        .set_modified(timestamp)?;
    assert_eq!(writer.preview(&source)?["token"], token);
    let err = desktop
        .run(&writer, &mut remote, &source, key())
        .unwrap_err();
    assert_eq!(err.to_string(), INVALID_STATE);
    assert_eq!(remote.files.len(), 1);
    Ok(())
}

#[test]
fn an_empty_journal_can_follow_file_edits_only_within_the_original_job() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let writer = job(&profile)?;
    let source = dir.path().join("docs");
    let other = dir.path().join("other");
    for folder in [&source, &other] {
        fs::create_dir(folder)?;
        fs::write(folder.join("note.txt"), b"original")?;
    }
    let key = || key::Key::Local(dir.path().join("local.tfskey"));
    let mut remote = Store {
        fail_at: Some(0),
        ..Default::default()
    };
    let mut desktop = Desktop::default();
    assert!(desktop.run(&writer, &mut remote, &source, key()).is_err());
    let state = desktop.state.clone().unwrap();
    remote.fail_at = None;
    fs::write(source.join("note.txt"), b"edited before sending")?;
    for change in [
        "account",
        "chat",
        "root",
        "limit",
        "rules",
        "sqlite",
        "exclusions",
    ] {
        let mut job = writer.clone();
        let mut folder = &source;
        match change {
            "account" => job.account += 1,
            "chat" => job.chat -= 1,
            "root" => folder = &other,
            "limit" => job.limit += 1,
            "rules" => job.rules.exclude.push("*.tmp".into()),
            "sqlite" => job.live_sqlite = true,
            "exclusions" => job.pre_skipped += 1,
            _ => unreachable!(),
        }
        let error = desktop.run(&job, &mut remote, folder, key()).unwrap_err();
        assert_eq!(error.to_string(), INVALID_STATE, "{change}");
        assert_eq!(desktop.state.as_ref(), Some(&state));
        assert!(remote.files.is_empty());
    }
    let (_, root) = desktop.run(&writer, &mut remote, &source, key())?;
    assert_eq!(remote.files.len(), 2);
    assert_eq!(desktop.state.as_ref().unwrap()["tag"], state["tag"]);
    let dest = dir.path().join("restored");
    writer.restore(&mut remote, &root, key(), &dest, None, &mut |_| Ok(()))?;
    assert_eq!(fs::read(dest.join("note.txt"))?, b"edited before sending");
    Ok(())
}

#[test]
fn a_rejected_catalog_keeps_the_prior_part_and_does_not_wait_for_a_missing_message() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let writer = job(&profile)?;
    let source = dir.path().join("docs");
    fs::create_dir(&source)?;
    fs::write(source.join("note.txt"), b"sample")?;
    let key = || key::Key::Local(dir.path().join("local.tfskey"));
    let mut remote = Store {
        throttle_at: Some(1),
        ..Default::default()
    };
    let mut desktop = Desktop::default();
    let refusal = desktop
        .run(&writer, &mut remote, &source, key())
        .unwrap_err();
    assert!(
        refusal
            .downcast_ref::<tfs_telegram::SyncStop>()
            .unwrap()
            .throttled
    );
    assert_eq!(remote.files.len(), 1);
    let first = remote.files[0].0.clone();
    remote.files[0].0.unique_id = "replaced".into();
    let changed = desktop
        .run(&writer, &mut remote, &source, key())
        .unwrap_err();
    assert_eq!(changed.to_string(), INVALID_STATE);
    remote.files[0].0 = first.clone();
    let (_, root) = desktop.run(&writer, &mut remote, &source, key())?;
    assert_eq!(remote.files.len(), 2);
    assert_eq!(remote.files[0].0, first);
    writer.verify(&mut remote, &root, key(), &mut |_| Ok(()))?;
    Ok(())
}

#[test]
fn legacy_confirmed_part_and_uncertain_catalog_are_reopened_without_a_resend() -> Result<()> {
    use base64::{
        Engine,
        engine::general_purpose::{STANDARD, URL_SAFE_NO_PAD},
    };
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let writer = job(&profile)?;
    let source = dir.path().join("docs");
    fs::create_dir(&source)?;
    fs::write(source.join("note.txt"), b"legacy snapshot")?;
    let path = dir.path().join("local.tfskey");
    let key = || key::Key::Local(path.clone());
    let mut remote = Store::default();
    let mut desktop = Desktop {
        fail_write: Some(3),
        ..Default::default()
    };
    assert!(desktop.run(&writer, &mut remote, &source, key()).is_err());
    let codec = BackupCodec::open(&path)?;
    let read = |state: &Value| -> Result<Value> {
        let data = URL_SAFE_NO_PAD.decode(state["sealed"].as_str().unwrap())?;
        Ok(serde_json::from_slice(&codec.open_catalog(&data)?)?)
    };
    let mut part = read(desktop.state.as_ref().unwrap())?["receipts"][0].take();
    desktop.fail_write = Some(6);
    assert!(desktop.run(&writer, &mut remote, &source, key()).is_err());
    assert_eq!(remote.files.len(), 2);
    let state = desktop.state.as_mut().unwrap();
    let book = read(state)?;
    part["confirmed"] = json!([remote.files[0].0.id, remote.files[0].0.unique_id]);
    let mut pending = book["receipts"][0].clone();
    pending["confirmed"] = Value::Null;
    let legacy = json!({"tag":book["tag"],"saved":book["saved"],
        "plan":book["plan"],"receipts":[part,pending]});
    state["sealed"] = json!(STANDARD.encode(codec.seal_catalog(&serde_json::to_vec(&legacy)?)?));
    let (_, root) = desktop.run(&writer, &mut remote, &source, key())?;
    assert_eq!(remote.files.len(), 2);
    assert_eq!(root, remote.files[1].0);
    let upgraded = read(desktop.state.as_ref().unwrap())?;
    assert_eq!(upgraded["confirmed"].as_array().unwrap().len(), 2);
    assert_eq!(upgraded["receipts"], json!([]));
    Ok(())
}

#[test]
fn refusal_to_persist_intent_stops_before_publishing() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let job = job(&profile)?;
    let source = dir.path().join("docs");
    fs::create_dir(&source)?;
    fs::write(source.join("sample.txt"), b"sample")?;
    let mut remote = Store::default();
    let mut desktop = Desktop {
        fail_write: Some(2),
        ..Default::default()
    };
    let err = desktop
        .run(&job, &mut remote, &source, cloud(false))
        .unwrap_err();
    assert_eq!(err.to_string(), SAVE);
    assert!(remote.files.is_empty());
    let err = desktop
        .run(&job, &mut remote, &source, cloud(true))
        .unwrap_err();
    assert_eq!(err.to_string(), INVALID_STATE);
    assert!(remote.files.is_empty());
    Ok(())
}
