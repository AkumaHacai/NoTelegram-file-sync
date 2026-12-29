use super::*;

// Telegram accepted our edit but the caller never received its message ID.
fn lost_edit(chat: i64, rival: bool) -> Result<(TempDir, PathBuf, PathBuf, Fake, PathBuf)> {
    let (temp, profile, root) = folder()?;
    let mut drive = Fake {
        chat,
        ..Default::default()
    };
    fs::write(root.join("a"), b"base")?;
    run(&mut drive, &profile, 41, chat, &root, 100)?;
    fs::write(root.join("a"), b"our edit")?;
    drive.rival = rival.then(|| (1, "a".into()));
    drive.timeout_at = Some(if rival { 3 } else { 2 });
    let lost = run(&mut drive, &profile, 41, chat, &root, 100)?;
    assert_eq!(lost["unconfirmed"], true);
    let path = index_path(&profile, 41, chat, &paths::resolve(&root)?)?;
    Ok((temp, profile, root, drive, path))
}

// An older build can either rewrite the pending record or find and verify
// the exact upload. Neither code path knows about review_from / review_base.
fn rollback(path: &Path, receipt: Option<i64>) -> Result<()> {
    rewrite_as_092(path)?;
    if let Some(sent) = receipt {
        let mut index = Index::load(path)?;
        let record = index.records.get_mut(&key("a")).unwrap();
        assert_eq!(record.id, 0);
        record.id = sent;
        record.remote.clone_from(&record.local);
        index.store(path)?;
    }
    Ok(())
}

#[test]
fn legacy_lost_reply_survives_rewrite_or_adoption_and_a_second_interruption() -> Result<()> {
    for chat in [0, -7] {
        for adopted in [false, true] {
            for rival in [true, false] {
                let (_temp, profile, root, mut drive, path) = lost_edit(chat, rival)?;
                let sent = drive.messages.len();
                rollback(&path, adopted.then_some(sent as i64))?;
                let stored = drive.messages.clone();
                drive.history_reads = 0;
                drive.interrupt_history = Some(1);
                assert!(run(&mut drive, &profile, 41, chat, &root, 100).is_err());
                drive.interrupt_history = None;
                rewrite_as_092(&path)?;
                for expected in [u64::from(rival), 0] {
                    let result = run(&mut drive, &profile, 41, chat, &root, 100)?;
                    assert_eq!(
                        result["conflicts"], expected,
                        "adopted={adopted} chat={chat}"
                    );
                    assert_eq!(result["uploaded"], 0);
                    assert_eq!(drive.downloads, 0);
                    assert_eq!(drive.messages, stored);
                    assert_eq!(fs::read(root.join("a"))?, b"our edit");
                    assert!(!path.with_extension("review").exists());
                }
            }
        }
    }
    Ok(())
}

#[test]
fn legacy_retry_does_not_adopt_identical_bytes_older_than_the_base() -> Result<()> {
    for chat in [0, -7] {
        let (_temp, profile, root) = folder()?;
        let mut drive = Fake {
            chat,
            ..Default::default()
        };
        for bytes in ["first", "second"] {
            fs::write(root.join("a"), bytes)?;
            run(&mut drive, &profile, 41, chat, &root, 100)?;
        }
        fs::write(root.join("a"), b"first")?;
        drive.rival = Some((2, "a".into()));
        drive.timeout_at = Some(4);
        let lost = run(&mut drive, &profile, 41, chat, &root, 100)?;
        assert_eq!(lost["unconfirmed"], true);
        let path = index_path(&profile, 41, chat, &paths::resolve(&root)?)?;
        rewrite_as_092(&path)?;
        // A stale search can show #1 with the right bytes. Only #4 can
        // acknowledge the edit that started at #2.
        drive.unindexed.extend([2, 3, 4]);
        drive.first_page = Some(1);
        drive.add("unrelated", b"unrelated");
        drive.messages.last_mut().unwrap().0.caption.clear();
        let stale = run(&mut drive, &profile, 41, chat, &root, 100)?;
        assert_eq!(stale["uploaded"], 0);
        assert_eq!(stale["unconfirmed"], true, "chat={chat}");
        assert_eq!(Index::load(&path)?.records[&key("a")].id, 0);
        drive.unindexed.clear();
        let result = run(&mut drive, &profile, 41, chat, &root, 100)?;
        assert_eq!(result["conflicts"], 1);
        assert_eq!(result["uploaded"], 0);
        assert_eq!(Index::load(&path)?.records[&key("a")].id, 4);
        assert_eq!(drive.messages.len(), 5);
    }
    Ok(())
}

#[test]
fn legacy_lost_reply_keeps_the_next_edit_separate() -> Result<()> {
    for receipt in [None, Some(3)] {
        let (_temp, profile, root, mut drive, path) = lost_edit(-7, true)?;
        rollback(&path, receipt)?;
        fs::write(root.join("a"), b"edited again")?;
        let result = run(&mut drive, &profile, 41, -7, &root, 100)?;
        assert_eq!(result["conflicts"], 1);
        assert_eq!(result["uploaded"], 1);
        assert_eq!(drive.messages.len(), 4);
        assert_eq!(drive.messages[1].1, b"concurrent edit");
        assert_eq!(drive.messages[2].1, b"our edit");
        assert_eq!(drive.messages[3].1, b"edited again");
        rewrite_as_092(&path)?;
        let next = run(&mut drive, &profile, 41, -7, &root, 100)?;
        assert_eq!(next["conflicts"], 0);
        assert_eq!(next["uploaded"], 0);
    }
    Ok(())
}

#[test]
fn legacy_lost_reply_cannot_authorize_another_upload() -> Result<()> {
    let (_temp, profile, root, mut drive, path) = lost_edit(-7, false)?;
    let late = drive.messages.pop().unwrap();
    for _ in 0..2 {
        rewrite_as_092(&path)?;
        let result = run(&mut drive, &profile, 41, -7, &root, 100)?;
        assert_eq!(result["unconfirmed"], true);
        assert_eq!(result["uploaded"], 0);
        assert_eq!(drive.messages.len(), 1);
        assert_eq!(Index::load(&path)?.records[&key("a")].id, 0);
        assert!(path.with_extension("review").exists());
    }
    let prompt = manual_retry(&mut drive, &profile, &root, None, None)?;
    let choice = Resend {
        relative: "a".into(),
        ticket: prompt["issues"][0]["ticket"].as_str().unwrap().into(),
    };
    rewrite_as_092(&path)?;
    drive.messages.push(late);
    let result = manual_retry(&mut drive, &profile, &root, Some(&choice), None)?;
    assert_eq!(result["conflicts"], 0);
    assert_eq!(result["uploaded"], 0);
    assert_eq!(drive.messages.len(), 2);
    assert!(!path.with_extension("review").exists());
    Ok(())
}

#[test]
fn legacy_replay_between_receipt_writes_only_recovers_the_boundary() -> Result<()> {
    let (_temp, profile, root, mut drive, path) = interrupted_review(-7)?;
    // Both companion rows reached disk. The main log only persisted the
    // intent when the process stopped, and 0.9.2 then consumed that log.
    let log = path.with_extension("log");
    let rows = fs::read_to_string(&log)?;
    assert_eq!(rows.lines().count(), 2);
    fs::write(&log, format!("{}\n", rows.lines().next().unwrap()))?;
    rewrite_as_092(&path)?;
    let mut index = Index::load(&path)?;
    reviews::Reviews::recover(&path, &mut index)?;
    let record = &index.records[&key("a")];
    assert_eq!(
        (record.id, record.review_from, record.review_base),
        (0, None, Some(1))
    );
    drive.unindexed.clear();
    let result = run(&mut drive, &profile, 41, -7, &root, 100)?;
    assert_eq!(result["conflicts"], 1);
    assert_eq!(result["uploaded"], 0);
    assert_eq!(drive.messages.len(), 4);
    Ok(())
}

#[test]
fn legacy_attempt_is_scoped_and_never_follows_a_restore_or_another_source() -> Result<()> {
    let (_temp, profile, root, _drive, path) = lost_edit(-7, true)?;
    let profile = paths::resolve(&profile)?;
    let file = path.with_extension("review");
    let saved = fs::read(&file)?;
    rewrite_as_092(&path)?;
    let root = paths::resolve(&root)?;
    for (account, chat, source) in [
        (42, -7, root.clone()),
        (41, -8, root.clone()),
        (41, -6_000_000_000_000_000_001, root.clone()),
        (41, 0, root.clone()),
        (41, -7, root.join("other")),
    ] {
        let other = index_path(&profile, account, chat, &source)?;
        fs::write(other.with_extension("review"), &saved)?;
        let mut index = Index::load(&path)?;
        reviews::Reviews::recover(&other, &mut index)?;
        assert_eq!(index.records[&key("a")].review_base, None);
        assert!(!other.with_extension("review").exists());
    }
    for case in [
        "bytes", "size", "older", "restore", "conflict", "path", "corrupt",
    ] {
        let mut index = Index::load(&path)?;
        fs::write(&file, &saved)?;
        let record = index.records.get_mut(&key("a")).unwrap();
        match case {
            "bytes" => record.local = key("different upload"),
            "size" => record.size += 1,
            "older" => {
                record.id = 1;
                record.remote.clone_from(&record.local);
            }
            "restore" => {
                record.id = 4;
                record.remote.clone_from(&record.local);
                record.modified = None; // restore_version invalidates the source
            }
            "conflict" => record.id = 2,
            "path" => {
                let old = index.records.remove(&key("a")).unwrap();
                index.records.insert(key("b"), old);
            }
            _ => {
                let mut check: Value = serde_json::from_slice(&saved)?;
                check["base"] = json!(2);
                fs::write(&file, format!("{check}\n"))?;
            }
        }
        let before = serde_json::to_vec(&index)?;
        reviews::Reviews::recover(&path, &mut index)?;
        assert_eq!(serde_json::to_vec(&index)?, before, "{case}");
        assert!(!file.exists(), "{case}");
    }
    retire(&profile, 41, -7, "Работа", "reset")?;
    let other = index_path(&profile, 41, -7, &root)?;
    fs::write(other.with_extension("review"), &saved)?;
    let mut index = Index::load(&path)?;
    reviews::Reviews::recover(&other, &mut index)?;
    assert_eq!(index.records[&key("a")].review_base, None);
    Ok(())
}

#[test]
fn legacy_adopted_receipt_is_pinned_before_another_rollback() -> Result<()> {
    let (_temp, _profile, _root, _drive, path) = lost_edit(-7, true)?;
    rollback(&path, Some(3))?;
    let mut index = Index::load(&path)?;
    reviews::Reviews::recover(&path, &mut index)?;
    assert_eq!(index.records[&key("a")].review_base, Some(1));
    // A later message with the same bytes must not inherit that check.
    let mut index = Index::load(&path)?;
    index.records.get_mut(&key("a")).unwrap().id = 4;
    reviews::Reviews::recover(&path, &mut index)?;
    assert_eq!(index.records[&key("a")].review_base, None);
    assert!(!path.with_extension("review").exists());
    Ok(())
}

#[test]
fn legacy_approved_resend_cancels_only_its_original_boundary() -> Result<()> {
    for refused in [false, true] {
        let (_temp, profile, root, mut drive, path) = lost_edit(-7, false)?;
        let first = drive.messages.pop().unwrap();
        rewrite_as_092(&path)?;
        let prompt = manual_retry(&mut drive, &profile, &root, None, None)?;
        let choice = Resend {
            relative: "a".into(),
            ticket: prompt["issues"][0]["ticket"].as_str().unwrap().into(),
        };
        drive.write_forbidden = refused;
        // Either an explicit rejection or an interruption after the send
        // leaves both files on disk without final compaction.
        drive.throttle_verification = !refused;
        assert!(manual_retry(&mut drive, &profile, &root, Some(&choice), None).is_err());
        rewrite_as_092(&path)?;
        let mut index = Index::load(&path)?;
        reviews::Reviews::recover(&path, &mut index)?;
        let record = &index.records[&key("a")];
        assert_eq!(record.id, 0);
        assert_eq!(record.review_base, refused.then_some(1));
        if refused {
            drive.messages.push(first);
        } else {
            // Both the authorized retry and the delayed first attempt arrive.
            drive.add("a", &first.1);
        }
        let result = run(&mut drive, &profile, 41, -7, &root, 100)?;
        assert_eq!(result["uploaded"], 0);
        assert_eq!(result["conflicts"], 0);
        assert_eq!(drive.messages.len(), if refused { 2 } else { 3 });
        assert!(!path.with_extension("review").exists());
    }
    Ok(())
}
