use super::*;

fn entry(tree: &str, data: &[u8]) -> Entry {
    Entry {
        id: 1,
        tree: tree.into(),
        size: data.len() as u64,
        token: "a".repeat(64),
        digest: blake3::hash(data).to_string(),
    }
}

#[test]
fn caches_parts_and_publication_stay_under_the_selected_parent() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let dest = Destination::open(dir.path())?;
    let mut plan = Plan::build(
        &dest,
        vec![
            entry("Photos/one.txt", b"123"),
            entry("Work/sub/two.txt", b"4567"),
        ],
        false,
    )?;
    assert!(plan.check_space(10).is_err());
    plan.check_space(11)?;
    let mut events = vec![];
    let done = dest.scratch(|cache, part| {
        assert_eq!(cache.parent(), part.parent());
        assert_eq!(part.parent().and_then(Path::parent), Some(dest.root()));
        fs::write(cache.join("piece"), b"temporary")?;
        plan.copy(
            &dest,
            part,
            |item, path| {
                assert_eq!(path, part);
                assert!(!path.exists());
                if item.size == 3 {
                    fs::write(path, b"123")?;
                } else {
                    fs::write(path, b"4567")?;
                }
                Ok(())
            },
            |n| {
                events.push(n);
                Ok(())
            },
        )
    })?;
    assert_eq!((done, events), (2, vec![1, 2]));
    assert_eq!(fs::read(dest.root.join("Photos/one.txt"))?, b"123");
    assert_eq!(fs::read(dest.root.join("Work/sub/two.txt"))?, b"4567");
    #[cfg(windows)]
    assert!(
        fs::read_to_string(dest.root.join("Photos/one.txt:Zone.Identifier"))?.contains("ZoneId=3")
    );
    assert_eq!(fs::read_dir(dir.path())?.count(), 2);
    Ok(())
}

#[test]
fn preflight_never_follows_a_link_or_writes_over_a_parent_file() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let root = dir.path().join("selected");
    fs::create_dir(&root)?;
    let dest = Destination::open(&root)?;
    let outside = dir.path().join("other.txt");
    fs::write(&outside, b"private")?;
    fs::create_dir(root.join("Photos"))?;
    fs::hard_link(&outside, root.join("Photos/photo.txt"))?;
    assert!(Plan::build(&dest, vec![entry("Photos/photo.txt", b"private")], false).is_err());
    fs::write(root.join("Documents"), b"local")?;
    let plan = Plan::build(&dest, vec![entry("Documents/note.txt", b"notes")], false)?;
    assert_eq!((plan.conflicts, plan.total, plan.pending.len()), (1, 0, 0));
    plan.check_space(0)?;
    assert_eq!(fs::read(root.join("Documents"))?, b"local");
    assert_eq!(fs::read(outside)?, b"private");
    Ok(())
}

#[test]
fn space_checks_preserve_large_sizes_and_reject_overflow() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let dest = Destination::open(dir.path())?;
    let large = 12_u64 << 30;
    let mut file = entry("Videos/film.bin", b"fixture");
    file.size = large;
    let plan = Plan::build(&dest, vec![file], false)?;
    assert!(plan.check_space(2 * large - 1).is_err());
    plan.check_space(2 * large)?;
    let mut huge = entry("Videos/too-large.bin", b"fixture");
    huge.size = u64::MAX;
    let plan = Plan::build(&dest, vec![huge], false)?;
    assert!(plan.check_space(u64::MAX).is_err());
    assert_eq!(dir.path().read_dir()?.count(), 0);
    Ok(())
}

#[test]
fn retry_after_cancellation_skips_verified_bytes_and_preserves_a_same_size_edit() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let dest = Destination::open(dir.path())?;
    let selection = || {
        vec![
            entry("A/done.txt", b"one"),
            entry("A/next.txt", b"two"),
            entry("A/local.txt", b"123"),
        ]
    };
    let mut plan = Plan::build(&dest, selection(), false)?;
    let result = dest.scratch(|cache, part| {
        plan.copy(
            &dest,
            part,
            |item, path| {
                if item.tree.ends_with("done.txt") {
                    fs::write(path, b"one")?;
                    return Ok(());
                }
                fs::write(cache.join("piece"), b"temporary")?;
                fs::write(path, b"incomplete")?;
                Err(tfs_telegram::transfer::Cancelled.into())
            },
            |_| Ok(()),
        )
    });
    assert!(
        result
            .unwrap_err()
            .is::<tfs_telegram::transfer::Cancelled>()
    );
    assert_eq!(fs::read_dir(dir.path())?.count(), 1);
    assert!(!dest.root.join("A/next.txt").exists());
    fs::write(dest.root.join("A/local.txt"), b"abc")?;
    let mut retry = Plan::build(&dest, selection(), false)?;
    assert_eq!((retry.same, retry.conflicts, retry.total), (1, 1, 3));
    assert_eq!(retry.examples, ["A/local.txt"]);
    retry.check_space(6)?;
    let done = dest.scratch(|_, part| {
        retry.copy(
            &dest,
            part,
            |item, path| {
                assert_eq!(item.tree, "A/next.txt");
                fs::write(path, b"two")?;
                Ok(())
            },
            |_| Ok(()),
        )
    })?;
    assert_eq!(done, 1);
    assert_eq!(fs::read(dest.root.join("A/local.txt"))?, b"abc");
    assert_eq!(fs::read(dest.root.join("A/next.txt"))?, b"two");
    Ok(())
}

#[test]
fn a_racing_writer_wins_and_short_downloads_are_not_visible() -> Result<()> {
    for race in [false, true] {
        let dir = tempfile::tempdir()?;
        let dest = Destination::open(dir.path())?;
        let target = dest.root.join("T/result.txt");
        let mut plan = Plan::build(&dest, vec![entry("T/result.txt", b"ok")], false)?;
        let result = dest.scratch(|_, part| {
            plan.copy(
                &dest,
                part,
                |_, path| {
                    if race {
                        fs::write(&target, b"local edit")?;
                        fs::write(path, b"ok")?;
                    } else {
                        fs::write(path, b"x")?;
                    }
                    Ok(())
                },
                |_| Ok(()),
            )
        });
        assert!(result.is_err());
        if race {
            assert_eq!(fs::read(&target)?, b"local edit");
        } else {
            assert!(!target.exists());
        }
        assert_eq!(fs::read_dir(dir.path())?.count(), 1);
    }
    Ok(())
}

#[test]
fn preflight_rejects_aliases_traversal_and_unapproved_programs_before_writing() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let dest = Destination::open(dir.path())?;
    for name in [
        "../bad.txt",
        "A/../bad.txt",
        "T/sub\\file.txt",
        "T/a:body",
        "T/CON.txt",
        "C:/T/a.txt",
        "T//bad.txt",
        "T/run.exe",
        "T/folder.AppX/a.txt",
    ] {
        assert!(
            Plan::build(&dest, vec![entry(name, b"x")], false).is_err(),
            "{name}"
        );
    }
    Plan::build(&dest, vec![entry("T/run.exe", b"x")], true)?;
    for name in ["t/A.txt", "T/a.txt/sub.txt"] {
        assert!(
            Plan::build(
                &dest,
                vec![entry("T/a.txt", b"x"), entry(name, b"x")],
                false
            )
            .is_err()
        );
    }
    assert_eq!(fs::read_dir(dir.path())?.count(), 0);
    Ok(())
}

#[test]
fn selected_parent_is_mandatory_and_manifest_stops_on_cancel() -> Result<()> {
    let mut request = json!({"op":"treecopy","chat":0,"author":1,"count":3});
    assert!(serde_json::from_value::<super::super::Request>(request.clone()).is_err());
    request["folder"] = json!(r"D:\Projects");
    let super::super::Request::TreeCopy(job) = serde_json::from_value(request)? else {
        panic!()
    };
    let input = format!(
        "{}\nnull\n",
        json!({"id":1,"tree":"T/one.txt","size":1,"digest":"a".repeat(64),"token":"b".repeat(64)})
    );
    let mut pipe = Pipe {
        input: input.as_bytes(),
        output: vec![],
    };
    let err = job.entries(&mut pipe).err().unwrap();
    assert!(err.is::<tfs_telegram::transfer::Cancelled>());
    assert_eq!(String::from_utf8(pipe.output)?.lines().count(), 2);
    Ok(())
}

#[test]
fn recover_empty_entries_without_exposing_markers_or_overwriting_local_files() -> Result<()> {
    let tmp = tempfile::tempdir()?;
    let dest = Destination::open(tmp.path())?;
    let entries = || {
        vec![
            entry("Work/zero.txt", b""),
            entry(&format!("Photos/sub/{}", sync::EMPTY_DIR), b""),
        ]
    };
    let mut plan = Plan::build(&dest, entries(), false)?;
    let count =
        dest.scratch(|_, part| plan.copy(&dest, part, |_, p| Ok(fs::write(p, [])?), |_| Ok(())))?;
    assert_eq!(count, 2);
    assert_eq!(fs::read_dir(tmp.path().join("Photos/sub"))?.count(), 0);
    assert_eq!(fs::metadata(tmp.path().join("Work/zero.txt"))?.len(), 0);
    assert_eq!(Plan::build(&dest, entries(), false)?.same, 2);
    fs::write(tmp.path().join("Work/zero.txt"), b"keep")?;
    assert_eq!(Plan::build(&dest, entries(), false)?.conflicts, 1);
    let mut bad = entry("Work/zero.txt", b"");
    bad.digest = "a".repeat(64);
    assert!(Plan::build(&dest, vec![bad], false).is_err());
    Ok(())
}
