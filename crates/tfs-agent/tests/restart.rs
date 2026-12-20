#![cfg(windows)]

use anyhow::{Result, ensure};
use std::fs::{self, File, OpenOptions};
use std::io::{BufRead, BufReader, Write};
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use tempfile::tempdir;
use tfs_agent::Restore;
use windows_sys::Win32::Storage::FileSystem::{FILE_ATTRIBUTE_REPARSE_POINT, FILE_SHARE_READ};

const CHILD: &str = "NOTFS_TEST_RESTORE_ABORT";

fn reader(path: &Path) -> Result<File> {
    Ok(OpenOptions::new()
        .read(true)
        .share_mode(FILE_SHARE_READ)
        .open(path)?)
}

// The parent terminates this process without unwinding Restore or its cleanup worker.
fn crash_fixture(root: PathBuf) -> Result<()> {
    let profile = root.join("profile");
    fs::create_dir(&profile)?;
    let stage = Restore::tracked(&root.join("result"), &profile)?;
    stage.mkdir("документы")?;
    stage.create("документы/open")?.write_all(b"sample")?;
    let path = stage.staging_path().to_owned();
    let _hold = reader(&path.join("документы/open"))?;
    if std::env::var_os("NOTFS_TEST_FAILED_RENAME").is_some() {
        stage.create("sibling")?.write_all(b"other")?;
        assert!(stage.commit().is_err());
        assert!(!path.join("sibling").exists());
    }
    println!("stage-ready");
    std::io::stdout().flush()?;
    // The test runner normally kills us. Never outlive an interrupted parent for long.
    std::thread::sleep(std::time::Duration::from_secs(30));
    panic!("expected parent to stop this fixture")
}

fn interrupt(root: &Path, rename: bool) -> Result<PathBuf> {
    let mut cmd = Command::new(std::env::current_exe()?);
    cmd.args([
        "--exact",
        "restart_cleans_after_crash_before_commit_and_after_blocked_rename",
        "--nocapture",
    ])
    .env(CHILD, root)
    .env_remove("NOTFS_TEST_FAILED_RENAME")
    .stdout(Stdio::piped());
    if rename {
        cmd.env("NOTFS_TEST_FAILED_RENAME", "1");
    }
    let mut child = cmd.spawn()?;
    let ready = BufReader::new(child.stdout.take().unwrap())
        .lines()
        .map_while(Result::ok)
        .any(|s| s.contains("stage-ready"));
    if ready {
        child.kill()?;
    }
    let status = child.wait()?;
    ensure!(ready && !status.success(), "child did not stop in restore");
    let path = fs::read_dir(root)?
        .filter_map(Result::ok)
        .find(|e| e.file_name().to_string_lossy().starts_with(".tfs-restore-"))
        .unwrap()
        .path();
    assert_eq!(fs::read(path.join("документы/open"))?, b"sample");
    Ok(path)
}

#[test]
fn restart_cleans_after_crash_before_commit_and_after_blocked_rename() -> Result<()> {
    if let Some(root) = std::env::var_os(CHILD) {
        return crash_fixture(root.into());
    }
    for rename in [false, true] {
        let temp = tempdir()?;
        let root = temp.path();
        let profile = root.join("profile");
        let stage = interrupt(root, rename)?;
        let other = root.join(".tfs-restore-other");
        fs::create_dir(&other)?;
        fs::write(other.join("keep"), b"mine")?;
        let lock = reader(&stage.join("документы/open"))?;
        assert!(Restore::recover_pending(&profile).is_err());
        assert!(stage.exists());
        drop(lock);
        Restore::recover_pending(&profile)?;
        Restore::recover_pending(&profile)?;
        assert!(!stage.exists() && !root.join("result").exists());
        assert_eq!(fs::read(other.join("keep"))?, b"mine");
        assert_eq!(fs::read_dir(profile)?.count(), 0);
    }
    Ok(())
}

// Keep the crash fixture's profile outside the restore parent during recovery.
fn interrupted_parent(base: &Path) -> Result<(PathBuf, PathBuf, PathBuf)> {
    let parent = base.join("original");
    let profile = base.join("profile");
    fs::create_dir(&parent)?;
    let stage = interrupt(&parent, false)?;
    fs::rename(parent.join("profile"), &profile)?;
    Ok((parent, stage, profile))
}

fn check_parent_move(recreate: bool) -> Result<()> {
    let temp = tempdir()?;
    let (root, stage, profile) = interrupted_parent(temp.path())?;
    let other = temp.path().join("moved");
    fs::rename(&root, &other)?;
    if recreate {
        fs::create_dir(&root)?;
        fs::write(root.join("unrelated"), b"keep")?;
    }
    assert!(Restore::recover_pending(&profile).is_err());
    assert_eq!(fs::read_dir(&profile)?.count(), 1);
    let sample = other
        .join(stage.file_name().unwrap())
        .join("документы/open");
    assert_eq!(fs::read(&sample)?, b"sample");
    if recreate {
        assert_eq!(fs::read(root.join("unrelated"))?, b"keep");
        fs::rename(&root, temp.path().join("replacement"))?;
    }
    fs::rename(&other, &root)?;
    Restore::recover_pending(&profile)?;
    assert!(!stage.exists());
    assert_eq!(fs::read_dir(&profile)?.count(), 0);
    Ok(())
}

#[test]
fn restart_parent_move_and_return() -> Result<()> {
    check_parent_move(false)
}

#[test]
fn restart_parent_move_recreate_and_return() -> Result<()> {
    check_parent_move(true)
}

#[test]
fn restart_preserves_published_files_if_the_ticket_outlived_the_rename() -> Result<()> {
    let temp = tempdir()?;
    let root = temp.path();
    let stage = interrupt(root, false)?;
    let dest = root.join("result");
    fs::rename(&stage, &dest)?;
    Restore::recover_pending(&root.join("profile"))?;
    assert_eq!(fs::read(dest.join("документы/open"))?, b"sample");
    assert_eq!(fs::read_dir(root.join("profile"))?.count(), 0);
    Ok(())
}

#[test]
fn restart_refuses_to_delete_a_file_with_another_link() -> Result<()> {
    let temp = tempdir()?;
    let root = temp.path();
    let stage = interrupt(root, false)?;
    let original = stage.join("документы/open");
    let outside = root.join("keep");
    fs::hard_link(&original, &outside)?;
    assert!(Restore::recover_pending(&root.join("profile")).is_err());
    assert_eq!(fs::read(outside)?, b"sample");
    assert_eq!(fs::read(original)?, b"sample");
    Ok(())
}

#[test]
fn restart_rejects_replaced_stage_and_junction() -> Result<()> {
    let temp = tempdir()?;
    let root = temp.path();
    let stage = interrupt(root, false)?;
    let profile = root.join("profile");
    let moved = root.join("moved");
    fs::rename(&stage, &moved)?;
    junction::create(&moved, &stage)?;
    assert!(Restore::recover_pending(&profile).is_err());
    junction::delete(&stage)?;
    if !stage.exists() {
        fs::create_dir(&stage)?;
    }
    assert_eq!(
        fs::symlink_metadata(&stage)?.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT,
        0
    );
    fs::write(stage.join("keep"), b"original")?;
    assert!(Restore::recover_pending(&profile).is_err());
    assert_eq!(fs::read(stage.join("keep"))?, b"original");
    assert_eq!(fs::read(moved.join("документы/open"))?, b"sample");
    Ok(())
}

#[test]
fn restart_rejects_injected_entries_and_replaced_file() -> Result<()> {
    let temp = tempdir()?;
    let root = temp.path();
    let stage = interrupt(root, false)?;
    let path = stage.join("документы/open");
    fs::rename(&path, stage.join("moved"))?;
    fs::write(&path, b"do not delete")?;
    let foreign = root.join("foreign");
    fs::create_dir(&foreign)?;
    fs::write(foreign.join("keep"), b"outside")?;
    junction::create(&foreign, stage.join("link"))?;
    assert!(Restore::recover_pending(&root.join("profile")).is_err());
    assert_eq!(fs::read(path)?, b"do not delete");
    assert_eq!(fs::read(stage.join("moved"))?, b"sample");
    assert_eq!(fs::read(foreign.join("keep"))?, b"outside");
    Ok(())
}

#[test]
fn restart_does_not_follow_a_published_stage_or_disrupt_an_active_restore() -> Result<()> {
    let temp = tempdir()?;
    let root = temp.path();
    let profile = root.join("profile");
    fs::create_dir(&profile)?;
    let dest = root.join("result");
    let stage = Restore::tracked(&dest, &profile)?;
    let scratch = stage.staging_path().to_owned();
    stage.create("owned")?.write_all(b"ok")?;
    assert!(Restore::recover_pending(&profile).is_err());
    stage.commit()?;
    fs::create_dir(&scratch)?;
    fs::write(scratch.join("owned"), b"unrelated")?;
    Restore::recover_pending(&profile)?;
    assert_eq!(fs::read(scratch.join("owned"))?, b"unrelated");
    assert_eq!(fs::read(dest.join("owned"))?, b"ok");
    Ok(())
}

#[test]
fn a_damaged_ticket_cannot_authorize_deletion() -> Result<()> {
    let temp = tempdir()?;
    let root = temp.path();
    let stage = interrupt(root, false)?;
    let profile = root.join("profile");
    let receipt = profile
        .join(stage.file_name().unwrap())
        .with_extension("dpapi");
    let mut bytes = fs::read(&receipt)?;
    assert!(
        !bytes
            .windows("документы".len())
            .any(|s| s == "документы".as_bytes())
    );
    bytes.truncate(20);
    fs::write(receipt, bytes)?;
    assert!(Restore::recover_pending(&profile).is_err());
    assert_eq!(fs::read(stage.join("документы/open"))?, b"sample");
    Ok(())
}

#[test]
fn restart_retires_a_ticket_after_the_restore_parent_was_deleted() -> Result<()> {
    let temp = tempdir()?;
    let (parent, _, profile) = interrupted_parent(temp.path())?;
    assert_eq!(fs::read_dir(&profile)?.count(), 1);
    fs::remove_dir_all(parent)?;
    Restore::recover_pending(&profile)?;
    assert_eq!(fs::read_dir(&profile)?.count(), 0);
    Ok(())
}

#[test]
fn restart_never_mistakes_a_different_destination_for_publication() -> Result<()> {
    let temp = tempdir()?;
    let (parent, stage, profile) = interrupted_parent(temp.path())?;
    let moved = parent.join("renamed");
    let unrelated = parent.join("result");
    fs::rename(&stage, &moved)?;
    fs::create_dir(&unrelated)?;
    fs::write(unrelated.join("keep"), b"unrelated")?;
    assert!(Restore::recover_pending(&profile).is_err());
    assert_eq!(fs::read_dir(&profile)?.count(), 1);
    assert_eq!(fs::read(moved.join("документы/open"))?, b"sample");
    fs::rename(moved, &stage)?;
    Restore::recover_pending(&profile)?;
    assert!(!stage.exists());
    assert_eq!(fs::read(unrelated.join("keep"))?, b"unrelated");
    Ok(())
}
