use super::*;

use tfs_telegram::FREE_LIMIT;
const LARGE_SIZE: u64 = (8 << 30) + (4 << 20);
const SMALL: &[u8] = b"small file after the multi-volume file\n";

// Each synthetic Telegram document keeps one link to the encrypted file.
// Both uploading and downloading stay on the test's temporary volume.
struct LinkedDocuments {
    root: PathBuf,
    documents: Vec<DriveFile>,
    downloaded: Vec<i64>,
}

impl Transport for LinkedDocuments {
    fn submit(
        &mut self,
        doc: &Upload<'_>,
        mark: &mut dyn FnMut(blake3::Hash) -> Result<()>,
    ) -> Result<DriveFile> {
        let path = doc.path;
        ensure!(doc.wrapped.is_none() && doc.caption.is_empty());
        ensure!(path.canonicalize()?.starts_with(&self.root));
        let id = self.documents.len() as i64 + 1;
        let size = path.metadata()?.len();
        ensure!((1..=PREMIUM_LIMIT).contains(&size));
        let file = DriveFile {
            id,
            chat_id: 0,
            mine: true,
            name: path
                .file_name()
                .and_then(|s| s.to_str())
                .context("filename")?
                .into(),
            size,
            date: 1_700_000_000,
            unique_id: format!("large-test-{id}"),
            caption: String::new(),
        };
        mark(
            blake3::Hasher::new()
                .update_reader(File::open(path)?)?
                .finalize(),
        )?;
        fs::hard_link(path, self.root.join(id.to_string()))?;
        self.documents.push(file.clone());
        Ok(file)
    }

    fn receipt(&mut self, saved: bool, name: &str, id: Option<i64>) -> Result<Option<DriveFile>> {
        ensure!(!saved);
        Ok(self
            .documents
            .iter()
            .find(|f| f.name == name && id.is_none_or(|value| value == f.id))
            .cloned())
    }

    fn info(&mut self, id: i64) -> Result<DriveFile> {
        self.documents
            .iter()
            .find(|f| f.id == id)
            .cloned()
            .context("missing document")
    }

    fn download(&mut self, file: &DriveFile, dest: &Path) -> Result<()> {
        ensure!(
            dest.parent()
                .context("destination")?
                .canonicalize()?
                .starts_with(&self.root)
        );
        ensure!(&self.info(file.id)? == file);
        // Like TDLib, give the reader a private copy that can be retained
        // safely. A hard link back to a "remote" document would hide writes.
        fs::copy(self.root.join(file.id.to_string()), dest)?;
        if file.name.ends_with(".tfspart") {
            self.downloaded.push(file.id);
        }
        Ok(())
    }
}

fn generate_file(path: &Path) -> Result<()> {
    // A continuous deterministic XOF stream gives each block distinct,
    // incompressible bytes without allocating a multi-gigabyte buffer.
    let mut stream = blake3::Hasher::new().update(b"tfs-large-v1").finalize_xof();
    let mut buffer = vec![0; BLOCK_SIZE];
    let mut output = File::create_new(path)?;
    let mut left = LARGE_SIZE;
    while left > 0 {
        let n = left.min(BLOCK_SIZE as u64) as usize;
        stream.fill(&mut buffer[..n]);
        output.write_all(&buffer[..n])?;
        left -= n as u64;
    }
    output.sync_all()?;
    Ok(())
}

fn digest(path: &Path) -> Result<blake3::Hash> {
    let file = File::open(path)?;
    assert_eq!(file.metadata()?.len(), LARGE_SIZE);
    Ok(blake3::Hasher::new().update_reader(file)?.finalize())
}

#[test]
#[ignore = "requires 27 GiB free in the temporary directory and hard link support; use --release"]
fn backup_over_8_gib() -> Result<()> {
    let (limit, expected_parts) = if std::env::var_os("TFS_TEST_FREE").is_some() {
        (FREE_LIMIT, 5)
    } else {
        (PREMIUM_LIMIT, 3)
    };
    let temp = tempfile::tempdir()?;
    let root = temp.path().canonicalize()?;
    tfs_agent::check_space(&root, 27 << 30)?;
    let profile = root.join("profile");
    let folder = root.join("documents");
    let key = root.join("recovery.tfskey");
    let dest = root.join("restored");
    fs::create_dir(&profile)?;
    fs::create_dir(&folder)?;
    let source = folder.join("large.bin");
    generate_file(&source)?;
    fs::write(folder.join("small.txt"), SMALL)?;
    let expected = digest(&source)?;

    let job = Job {
        rules: sync::Rules::BACKUP,
        live_sqlite: false,
        pre_skipped: 0,
        profile: &profile,
        account: 42,
        chat: 0,
        limit,
    };
    let mut transport = LinkedDocuments {
        root,
        documents: Vec::new(),
        downloaded: Vec::new(),
    };
    let preview = job.preview(&folder)?;
    let total = LARGE_SIZE + SMALL.len() as u64;
    assert_eq!(preview["files"], 2);
    assert_eq!(preview["bytes"], total);
    assert_eq!(preview["maxParts"], expected_parts);
    assert_eq!(preview["premiumParts"], 3);
    assert_eq!(preview["premium"], limit == PREMIUM_LIMIT);
    let token = preview["token"].as_str().context("preview token")?;
    let start = std::time::Instant::now();
    // Lose the local acknowledgement of part two. The next process has to
    // reuse both a confirmed part and a part with an uncertain delivery.
    let mut state = json!({});
    let mut writes = 0;
    let failure = job
        .create_with_receipts(
            &mut transport,
            &folder,
            key::Key::Local(key.clone()),
            token,
            Some(json!({})),
            &mut |event| {
                if event["event"] == "backupCheckpoint" {
                    writes += 1;
                    ensure!(writes != 5, "lost acknowledgement");
                    state = event["state"].clone();
                }
                Ok(())
            },
        )
        .unwrap_err();
    assert_eq!(failure.to_string(), SAVE);
    assert_eq!(transport.documents.len(), 2);
    let previous = transport.documents.clone();
    let (created, _) = job.create_with_receipts(
        &mut transport,
        &folder,
        key::Key::Local(key.clone()),
        token,
        Some(state),
        &mut |event| {
            if event["event"] == "backupCheckpoint" {
                assert!(event["state"].to_string().len() <= 180 * 1024);
            }
            Ok(())
        },
    )?;
    assert_eq!(transport.documents[..2], previous);
    // Upload reconciliation independently downloads the receipt lost above.
    // Count only recovery traffic from here on.
    assert_eq!(transport.downloaded, [2]);
    transport.downloaded.clear();
    eprintln!("create {} ms", start.elapsed().as_millis());
    let (catalog, parts) = transport
        .documents
        .split_last()
        .context("missing catalog")?;
    assert!(catalog.name.ends_with(".tfsbackup"));
    eprintln!(
        "archive bytes {total}, part sizes {:?}",
        parts.iter().map(|p| p.size).collect::<Vec<_>>()
    );
    assert_eq!(parts.len(), expected_parts);
    assert!(
        parts
            .iter()
            .all(|f| f.name.ends_with(".tfspart") && (1..=limit).contains(&f.size))
    );
    assert_eq!(created["parts"], parts.len());
    assert_eq!(created["bytes"], total);
    let catalog = catalog.clone();

    // Remove only the two synthetic inputs. Restore must be independent of
    // both originals, and they need not occupy space during reconstruction.
    fs::remove_file(source)?;
    fs::remove_file(folder.join("small.txt"))?;
    let start = std::time::Instant::now();
    let first_bytes = parts[0].size;
    let interrupted = job
        .restore(
            &mut transport,
            &catalog,
            key::Key::Local(key.clone()),
            &dest,
            None,
            &mut |event| {
                if event["stage"] == "restore" && event["parts"] == 1 {
                    anyhow::bail!(tfs_telegram::transfer::Cancelled);
                }
                Ok(())
            },
        )
        .unwrap_err();
    assert!(interrupted.is::<tfs_telegram::transfer::Cancelled>());
    assert_eq!(transport.downloaded, [1]);
    assert!(!dest.try_exists()?);
    let restored = Job {
        limit: FREE_LIMIT,
        ..job
    }
    .restore(
        &mut transport,
        &catalog,
        key::Key::Local(key),
        &dest,
        None,
        &mut |_| Ok(()),
    )?;
    eprintln!("restore {} ms", start.elapsed().as_millis());
    assert_eq!(restored["parts"], expected_parts);
    assert_eq!(restored["reused"], json!({"parts":1,"bytes":first_bytes}));
    assert_eq!(
        transport.downloaded,
        (1..=expected_parts as i64).collect::<Vec<_>>()
    );
    assert_eq!(restored["bytes"], total);
    assert_eq!(digest(&dest.join("large.bin"))?, expected);
    assert_eq!(fs::read(dest.join("small.txt"))?, SMALL);
    Ok(())
}

#[test]
#[ignore = "uses local disk for archive parts and restored data"]
fn local_snapshot_round_trip() -> Result<()> {
    let sample = tempfile::tempdir()?;
    let (source, dest) = match (
        std::env::var_os("TFS_QA_SOURCE"),
        std::env::var_os("TFS_QA_RESTORE"),
    ) {
        (Some(input), Some(output)) => (PathBuf::from(input), PathBuf::from(output)),
        (None, None) => {
            let folder = sample.path().join("docs");
            fs::create_dir_all(folder.join("nested"))?;
            fs::write(folder.join("nested/readme.txt"), SMALL)?;
            (folder, sample.path().join("restore"))
        }
        _ => anyhow::bail!("set both TFS_QA_SOURCE and TFS_QA_RESTORE"),
    };
    ensure!(
        !dest.try_exists()? && !paths::overlaps(&paths::resolve(&source)?, &paths::resolve(&dest)?)
    );
    let temp = tempfile::tempdir()?;
    let root = temp.path().canonicalize()?;
    let profile = root.join("profile");
    fs::create_dir(&profile)?;
    let job = Job {
        rules: sync::Rules::BACKUP,
        live_sqlite: false,
        pre_skipped: 0,
        profile: &profile,
        account: 42,
        chat: 0,
        limit: PREMIUM_LIMIT,
    };
    let plan = job.scan(&source)?;
    assert_eq!(plan.counts.skipped, 0);
    let key = root.join("test.tfskey");
    let mut store = LinkedDocuments {
        root,
        documents: vec![],
        downloaded: Vec::new(),
    };
    let (created, catalog) = job.create(
        &mut store,
        &source,
        key::Key::Local(key.clone()),
        &plan.token,
        &mut |_| Ok(()),
    )?;
    let stored = store.documents.iter().map(|d| d.size).sum::<u64>();
    eprintln!(
        "Source {} files / {} bytes; stored {stored} bytes, documents {:?}",
        plan.counts.files,
        plan.counts.bytes,
        store.documents.iter().map(|d| d.size).collect::<Vec<_>>()
    );
    assert_eq!(created["stored"], stored);
    let restored = job.restore(
        &mut store,
        &catalog,
        key::Key::Local(key),
        &dest,
        None,
        &mut |_| Ok(()),
    )?;
    let mut expected = created;
    expected["status"] = json!("restored");
    assert_eq!(restored, expected);
    let output = job.scan(&dest)?;
    assert_eq!(output.items.len(), plan.items.len());
    for (before, after) in plan.items.iter().zip(output.items.iter()) {
        assert_eq!(
            (&before.path, before.size, before.directory),
            (&after.path, after.size, after.directory)
        );
        if !before.directory {
            let hash = |path: PathBuf| -> Result<blake3::Hash> {
                Ok(blake3::Hasher::new()
                    .update_reader(File::open(path)?)?
                    .finalize())
            };
            assert_eq!(
                hash(source.join(&before.path))?,
                hash(dest.join(&after.path))?
            );
        }
    }
    Ok(())
}
