use std::{
    fs,
    path::Path,
    process::{Command, Output},
};
use tempfile::tempdir;
use tfs_archive::{Archive, BLOCK_SIZE};

fn run(root: &Path, args: &[&str], success: bool) -> Output {
    let output = Command::new(env!("CARGO_BIN_EXE_tfs"))
        .current_dir(root)
        .args([
            "--repo",
            "archive",
            "--key",
            "key.tfskey",
            "--state",
            "journal",
        ])
        .args(args)
        .output()
        .unwrap();
    assert_eq!(
        output.status.success(),
        success,
        "{args:?} stdout={} stderr={}",
        String::from_utf8_lossy(&output.stdout),
        String::from_utf8_lossy(&output.stderr)
    );
    output
}

fn new_repo(root: &Path) {
    run(root, &["init"], true);
    fs::create_dir(root.join("src")).unwrap();
}

fn archive(root: &Path) -> Archive {
    Archive::open(&root.join("archive"), &root.join("key.tfskey")).unwrap()
}

#[test]
fn two_versions_restore_without_source_or_journal() {
    let original = tempdir().unwrap();
    let a = original.path();
    new_repo(a);
    let dir = a.join("src/Фото");
    fs::create_dir_all(dir.join("пусто")).unwrap();
    fs::write(dir.join("ноль"), []).unwrap();
    fs::write(dir.join("secret-name.txt"), b"private-test-plaintext").unwrap();
    fs::write(a.join("src/skip"), b"excluded").unwrap();
    let mut data = vec![42u8; 2 * BLOCK_SIZE + 5];
    fs::write(a.join("src/data.bin"), &data).unwrap();
    let backup = &["backup", "src", "--exclude", "skip"];
    run(a, backup, true);
    run(a, backup, true);
    assert_eq!(archive(a).list().unwrap(), [1]);
    fs::rename(dir.join("secret-name.txt"), dir.join("moved")).unwrap();
    fs::remove_file(dir.join("ноль")).unwrap();
    data[BLOCK_SIZE + 12] = 43;
    fs::write(a.join("src/data.bin"), &data).unwrap();
    run(a, backup, true);
    assert_eq!(archive(a).list().unwrap(), [1, 2]);
    let first = archive(a).load(1).unwrap();
    let second = archive(a).load(2).unwrap();
    let v1 = &first
        .entries
        .iter()
        .find(|e| e.path == "data.bin")
        .unwrap()
        .blocks;
    let v2 = &second
        .entries
        .iter()
        .find(|e| e.path == "data.bin")
        .unwrap()
        .blocks;
    assert_eq!(v1[0].volume, v2[0].volume);
    assert_ne!(v1[1].volume, v2[1].volume);
    assert_eq!(v1[2].volume, v2[2].volume);
    let clean = tempdir().unwrap();
    let b = clean.path();
    for sub in ["volumes", "snapshots"] {
        fs::create_dir_all(b.join("archive").join(sub)).unwrap();
        for item in fs::read_dir(a.join("archive").join(sub)).unwrap() {
            let item = item.unwrap();
            let bytes = fs::read(item.path()).unwrap();
            for pattern in ["secret-name.txt", "private-test-plaintext"] {
                assert!(
                    !bytes
                        .windows(pattern.len())
                        .any(|w| w == pattern.as_bytes())
                );
            }
            fs::write(b.join("archive").join(sub).join(item.file_name()), bytes).unwrap();
        }
    }
    for file in ["archive/archive.tfs", "key.tfskey"] {
        fs::copy(a.join(file), b.join(file)).unwrap();
    }
    drop(original);
    run(b, &["list", "--files"], true);
    run(b, &["verify", "--snapshot", "1"], true);
    run(b, &["restore", "v2"], true);
    assert_eq!(fs::read(b.join("v2/data.bin")).unwrap(), data);
    assert!(b.join("v2/Фото/пусто").is_dir());
    assert!(!b.join("v2/skip").exists());
    assert!(!b.join("v2/Фото/ноль").exists());
    run(b, &["restore", "v1", "--snapshot", "1"], true);
    data[BLOCK_SIZE + 12] = 42;
    assert_eq!(fs::read(b.join("v1/data.bin")).unwrap(), data);
    assert_eq!(fs::metadata(b.join("v1/Фото/ноль")).unwrap().len(), 0);
    run(b, &["restore", "single", "--only", "Фото/moved"], true);
    assert_eq!(
        fs::read(b.join("single/Фото/moved")).unwrap(),
        b"private-test-plaintext"
    );
    assert!(!b.join("single/data.bin").exists());
    run(b, &["restore", "v1"], false);
    assert_eq!(fs::read(b.join("v1/data.bin")).unwrap(), data);
}

#[test]
fn corrupted_volume_never_publishes_output_and_can_be_replaced() {
    let tmp = tempdir().unwrap();
    let root = tmp.path();
    new_repo(root);
    fs::write(root.join("src/file"), b"abc").unwrap();
    run(root, &["backup", "src"], true);
    let volume = fs::read_dir(root.join("archive/volumes"))
        .unwrap()
        .next()
        .unwrap()
        .unwrap()
        .path();
    fs::write(volume, b"truncated").unwrap();
    run(root, &["verify"], false);
    run(root, &["restore", "damaged"], false);
    assert!(!root.join("damaged").exists());
    assert!(!fs::read_dir(root).unwrap().any(|entry| {
        entry
            .unwrap()
            .file_name()
            .to_string_lossy()
            .starts_with(".tfs-restore-")
    }));
    run(root, &["backup", "src"], true);
    run(root, &["verify"], true);
    run(root, &["verify", "--snapshot", "1"], false);
    assert_eq!(fs::read(root.join("src/file")).unwrap(), b"abc");
}

#[test]
fn reject_path_traversal_overlap_and_wrong_key() {
    let tmp = tempdir().unwrap();
    let root = tmp.path();
    new_repo(root);
    run(root, &["init"], false);
    run(root, &["backup", "."], false);
    run(root, &["backup", "src", "--exclude", "../archive"], false);
    run(root, &["backup", "src"], true);
    run(root, &["restore", "archive/new"], false);
    run(root, &["restore", "copy", "--only", "../escape"], false);
    run(root, &["restore", "copy", "--only", "missing"], false);
    run(root, &["restore", "empty"], true);
    assert!(root.join("empty").is_dir());
    let other = tempdir().unwrap();
    new_repo(other.path());
    fs::copy(other.path().join("key.tfskey"), root.join("key.tfskey")).unwrap();
    run(root, &["restore", "copy"], false);
    assert!(!root.join("copy").exists());
}

#[test]
fn native_window_receives_machine_readable_history() {
    let tmp = tempdir().unwrap();
    let root = tmp.path();
    new_repo(root);
    let list = || {
        serde_json::from_slice::<serde_json::Value>(&run(root, &["list", "--json"], true).stdout)
            .unwrap()
    };
    assert_eq!(list(), serde_json::json!([]));
    fs::write(root.join("src/note"), b"abc").unwrap();
    run(root, &["backup", "src"], true);
    assert_eq!(list(), serde_json::json!([{"id":1,"entries":1,"bytes":3}]));
}

#[test]
fn nested_paths_longer_than_legacy_windows_limit() {
    let tmp = tempdir().unwrap();
    let root = tmp.path();
    new_repo(root);
    let relative = "длинный-каталог/".repeat(18);
    let deep = root.join("src").join(&relative);
    fs::create_dir_all(&deep).unwrap();
    fs::write(deep.join("x"), b"x").unwrap();
    run(root, &["backup", "src"], true);
    run(root, &["restore", "out"], true);
    assert_eq!(
        fs::read(root.join("out").join(relative).join("x")).unwrap(),
        b"x"
    );
}

#[test]
fn watch_observes_edit_and_restart_preserves_history() {
    use std::{
        process::Stdio,
        time::{Duration, Instant},
    };
    let tmp = tempdir().unwrap();
    let root = tmp.path();
    new_repo(root);
    fs::write(root.join("src/note"), "before").unwrap();
    let mut child = Command::new(env!("CARGO_BIN_EXE_tfs"))
        .current_dir(root)
        .args([
            "--repo",
            "archive",
            "--key",
            "key.tfskey",
            "--state",
            "journal",
            "watch",
            "src",
        ])
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .spawn()
        .unwrap();
    let wait_for = |n| {
        let start = Instant::now();
        while start.elapsed() < Duration::from_secs(12) {
            if root
                .join(format!("archive/snapshots/{n:020}.tfs"))
                .is_file()
            {
                return true;
            }
            std::thread::sleep(Duration::from_millis(100));
        }
        false
    };
    let first = wait_for(1);
    let edited = fs::write(root.join("src/note"), "after");
    let second = first && wait_for(2);
    // Terminate only our own subprocess, exercising an ungraceful exit.
    let _ = child.kill();
    child.wait().unwrap();
    edited.unwrap();
    assert!(first && second);
    run(root, &["backup", "src"], true);
    assert_eq!(archive(root).list().unwrap(), [1, 2]);
    run(root, &["restore", "older", "--snapshot", "1"], true);
    run(root, &["restore", "newer"], true);
    assert_eq!(fs::read(root.join("older/note")).unwrap(), b"before");
    assert_eq!(fs::read(root.join("newer/note")).unwrap(), b"after");
}

#[test]
fn authenticated_manifest_with_an_unsafe_name_is_still_rejected() {
    use tfs_archive::{Entry, Manifest};
    let tmp = tempdir().unwrap();
    let root = tmp.path();
    new_repo(root);
    let archive = archive(root);
    let entries = vec![Entry {
        path: "../escape".into(),
        directory: true,
        size: 0,
        hash: String::new(),
        blocks: vec![],
        modified_ns: None,
    }];
    archive
        .writer()
        .unwrap()
        .commit(&Manifest { entries })
        .unwrap();
    run(root, &["restore", "copy"], false);
    assert!(!root.join("copy").exists() && !root.join("escape").exists());
}
