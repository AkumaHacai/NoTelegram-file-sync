use anyhow::Result;
use std::{
    fs,
    io::{Read, Write},
    time::Duration,
};
use tempfile::tempdir;
use tfs_agent::{
    Agent, Restore, check_space, open_source, scan, scan_excluding, validate_path, watch,
};

#[test]
fn journal_is_exclusive_recovers_and_accepts_only_operations() -> Result<()> {
    let dir = tempdir()?;
    let state = dir.path().join("new").join("state");
    let mut first = Agent::open(&state)?;
    assert!(Agent::open(&state).is_err());
    assert!(first.start("secret key or path").is_err());
    let done = first.start("backup")?;
    first.finish(done, true)?;
    assert!(first.finish(done, false).is_err());
    let interrupted = first.start("restore")?;
    drop(first);
    let mut second = Agent::open(&state)?;
    assert!(second.finish(interrupted, true).is_err());
    let failed = second.start("verify")?;
    second.finish(failed, false)?;
    drop(second);
    let db = rusqlite::Connection::open(state.join("profile/jobs.sqlite3"))?;
    let mut query = db.prepare("SELECT status FROM jobs ORDER BY id")?;
    let rows = query
        .query_map([], |row| row.get::<_, String>(0))?
        .collect::<Result<Vec<_>, _>>()?;
    assert_eq!(rows, ["completed", "interrupted", "failed"]);
    Ok(())
}

#[test]
fn rejects_foreign_state() -> Result<()> {
    let dir = tempdir()?;
    fs::write(dir.path().join("important"), "unchanged")?;
    assert!(Agent::open(dir.path()).is_err());
    assert_eq!(
        fs::read_to_string(dir.path().join("important"))?,
        "unchanged"
    );
    Ok(())
}

#[test]
fn rejects_ambiguous_names() {
    for name in [
        "",
        "/",
        "../a",
        "foo/..",
        ".",
        "a/./b",
        "foo//a",
        "a/",
        "C:/file",
        "file:x",
        "a\\b",
        "nul",
        "PRN.txt",
        "a/Com¹.foo",
        "lpt3 .jpg",
        "CONOUT$",
        "x.",
        "x ",
        "x\0",
        "a\n",
        "a<",
        "a*",
        "a?",
        "a|",
    ] {
        assert!(validate_path(name).is_err(), "{name:?}");
    }
    assert!(validate_path("документы/.env").is_ok());
    assert!(validate_path("a/COM10.txt").is_ok());
    assert!(validate_path(&"x".repeat(256)).is_err());
}

#[test]
fn scan_exclude_lock_and_restore() -> Result<()> {
    let dir = tempdir()?;
    let src = dir.path().join("src");
    fs::create_dir_all(src.join("folder"))?;
    fs::create_dir_all(src.join("empty"))?;
    fs::write(src.join("folder/файл"), b"abc")?;
    check_space(&src, 3)?;
    assert_eq!(
        check_space(&src, u64::MAX).unwrap_err().to_string(),
        "Недостаточно места. Проверьте свободное место на диске с папкой и на системном диске."
    );
    let items = scan(&src)?;
    assert_eq!(
        items.iter().map(|e| e.path.as_str()).collect::<Vec<_>>(),
        ["empty", "folder", "folder/файл"]
    );
    let exclude = if cfg!(windows) { "FOLDER" } else { "folder" };
    assert_eq!(scan_excluding(&src, &[exclude.into()])?, &items[..1]);
    let mut read = open_source(&src, &items[2])?;
    #[cfg(windows)]
    assert!(fs::write(src.join("folder/файл"), "new").is_err());
    let mut buf = vec![];
    read.read_to_end(&mut buf)?;
    assert_eq!(buf, b"abc");
    drop(read);
    fs::write(src.join("folder/файл"), "different")?;
    assert!(open_source(&src, &items[2]).is_err());
    let dest = dir.path().join("out");
    let restore = Restore::new(&dest)?;
    assert!(restore.create("../escape").is_err());
    restore.mkdir("folder")?;
    restore.create("folder/файл")?.write_all(&buf)?;
    assert!(restore.create("folder/файл").is_err());
    assert!(!dest.exists());
    restore.commit()?;
    assert_eq!(fs::read(dest.join("folder/файл"))?, buf);
    assert!(Restore::new(&dest).is_err());
    Ok(())
}

#[test]
fn cancellation_and_destination_race() -> Result<()> {
    let dir = tempdir()?;
    let dest = dir.path().join("out");
    let restore = Restore::new(&dest)?;
    restore.create("somefile")?;
    drop(restore);
    assert_eq!(fs::read_dir(dir.path())?.count(), 0);
    let restore = Restore::new(&dest)?;
    restore.create("somefile")?;
    fs::create_dir(&dest)?;
    assert!(restore.commit().is_err());
    assert!(dest.is_dir() && !dest.join("somefile").exists());
    assert_eq!(fs::read_dir(dir.path())?.count(), 1);
    Ok(())
}

#[test]
#[cfg(windows)]
fn restore_waits_for_a_brief_reader_without_replacing_a_new_destination() -> Result<()> {
    use std::os::windows::fs::OpenOptionsExt;
    use windows_sys::Win32::Storage::FileSystem::FILE_SHARE_READ;

    for race in [false, true] {
        let temp = tempdir()?;
        let dest = temp.path().join("restore");
        let staged = Restore::new(&dest)?;
        staged.create("document.bin")?.write_all(b"sample")?;
        let reader = fs::OpenOptions::new()
            .read(true)
            .share_mode(FILE_SHARE_READ)
            .open(staged.staging_path().join("document.bin"))?;
        let competing = dest.clone();
        let release = std::thread::spawn(move || {
            std::thread::sleep(Duration::from_millis(70));
            if race {
                fs::create_dir(&competing).unwrap();
                fs::write(competing.join("keep.txt"), b"original").unwrap();
            }
            drop(reader);
        });
        let outcome = staged.commit();
        release.join().unwrap();
        if race {
            assert!(outcome.is_err());
            assert_eq!(fs::read(dest.join("keep.txt"))?, b"original");
            assert!(!dest.join("document.bin").exists());
        } else {
            outcome?;
            assert_eq!(fs::read(dest.join("document.bin"))?, b"sample");
        }
    }
    Ok(())
}

#[test]
#[cfg(windows)]
fn failed_restore_removes_plaintext_after_the_reader_releases_it() -> Result<()> {
    use std::os::windows::fs::OpenOptionsExt;
    use windows_sys::Win32::Storage::FileSystem::FILE_SHARE_READ;
    let temp = tempdir()?;
    let dest = temp.path().join("restore");
    let unrelated = temp.path().join(".tfs-restore-other");
    fs::create_dir(&unrelated)?;
    fs::write(unrelated.join("keep"), b"mine")?;
    for immediate in [false, true] {
        let stage = Restore::new(&dest)?;
        stage.mkdir("sub")?;
        stage.create("sub/open")?.write_all(b"sample")?;
        stage.create("closed")?.write_all(b"sample")?;
        let scratch = stage.staging_path().to_owned();
        let lock = fs::File::options()
            .read(true)
            .share_mode(FILE_SHARE_READ)
            .open(scratch.join("sub/open"))?;
        let err = stage.commit().unwrap_err();
        assert!(err.to_string().contains("временн"));
        assert!(!dest.exists() && !scratch.join("closed").exists());
        drop(lock);
        if immediate {
            let retry = Restore::new(&dest)?;
            retry.create("new")?.write_all(b"verified")?;
            retry.commit()?;
            assert_eq!(fs::read(dest.join("new"))?, b"verified");
        } else {
            for _ in 0..50 {
                if !scratch.exists() {
                    break;
                }
                std::thread::sleep(Duration::from_millis(100));
            }
        }
        assert!(!scratch.exists());
        assert_eq!(fs::read(unrelated.join("keep"))?, b"mine");
    }
    Ok(())
}

#[test]
fn reports_nested_changes() -> Result<()> {
    let dir = tempdir()?;
    fs::create_dir(dir.path().join("inner"))?;
    let watcher = watch(dir.path())?;
    fs::write(dir.path().join("inner/x"), "x")?;
    watcher.rx.recv_timeout(Duration::from_secs(5))?;
    Ok(())
}

#[test]
fn rejects_redirected_source_and_restore_parent() -> Result<()> {
    let dir = tempdir()?;
    let root = dir.path().canonicalize()?;
    let source = root.join("source");
    let other = root.join("other");
    fs::create_dir(&source)?;
    fs::create_dir(&other)?;
    let link = source.join("redirect");
    #[cfg(windows)]
    junction::create(&other, &link)?;
    #[cfg(unix)]
    std::os::unix::fs::symlink(&other, &link)?;
    assert!(scan(&source).is_err());
    assert!(scan_excluding(&source, &["redirect".into()])?.is_empty());
    assert!(Restore::new(&link.join("out")).is_err());
    assert!(!other.join("out").exists());
    let out = Restore::new(&root.join("ok"))?;
    out.create("file")?;
    out.commit()?;
    Ok(())
}

#[test]
#[cfg(windows)]
fn rejects_foreign_profile_and_junction_inserted_during_restore() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    fs::create_dir(&profile)?;
    assert!(Agent::open(dir.path()).is_err());
    assert_eq!(fs::read_dir(&profile)?.count(), 0);

    let restore = Restore::new(&dir.path().join("out"))?;
    let stage = fs::read_dir(dir.path())?
        .filter_map(Result::ok)
        .find(|e| e.file_name().to_string_lossy().starts_with(".tfs-restore-"))
        .unwrap()
        .path();
    junction::create(&profile, stage.join("redirect"))?;
    assert!(restore.create("redirect/file").is_err());
    assert!(Agent::open(&stage.join("redirect/state")).is_err());
    drop(restore);
    assert!(!stage.exists());
    assert_eq!(fs::read_dir(profile)?.count(), 0);
    Ok(())
}
