use super::*;
use std::collections::HashSet;

impl Catalog {
    pub(super) fn validate(&self) -> Result<u64> {
        ensure!(
            self.version == 1 && (1..=100_000).contains(&self.entries.len()),
            "{INVALID}"
        );
        let mut ids = HashSet::new();
        for part in &self.parts {
            ensure!(
                part.id > 0
                    && ids.insert(part.id)
                    && (1..=PREMIUM_LIMIT).contains(&part.size)
                    && !part.uid.is_empty()
                    && part.uid.len() <= 512,
                "{INVALID}"
            );
        }
        let mut total = 0u64;
        let mut paths = HashSet::new();
        let mut dirs = HashSet::new();
        let mut parts = self.parts.iter();
        let mut remaining = 0;
        for entry in &self.entries {
            tfs_agent::validate_path(&entry.path).context(INVALID)?;
            // Each parent must already have passed the stricter directory rules.
            let name = entry.path.rsplit('/').next().context(INVALID)?;
            ensure!(
                entry.path.split('/').count() <= 64
                    && sync::backup_allowed(name, entry.directory)
                    && paths.insert(entry.path.to_uppercase()),
                "{INVALID}"
            );
            if let Some((parent, _)) = entry.path.rsplit_once('/') {
                ensure!(dirs.contains(parent), "{INVALID}");
            }
            if entry.directory {
                ensure!(entry.size == 0, "{INVALID}");
                dirs.insert(entry.path.as_str());
            }
            total = total.checked_add(entry.size).context(INVALID)?;
            ensure!(
                entry.blocks.len() as u64 == entry.size.div_ceil(BLOCK_SIZE as u64),
                "{INVALID}"
            );
            let mut left = entry.size;
            for block in &entry.blocks {
                let n = left.min(BLOCK_SIZE as u64);
                ensure!(
                    (block.stored as usize) > BACKUP_OVERHEAD
                        && (block.stored as usize) <= n as usize + BACKUP_OVERHEAD
                        && block.hash.len() == 64,
                    "{INVALID}"
                );
                if remaining == 0 {
                    remaining = parts.next().context(INVALID)?.size;
                }
                remaining = remaining
                    .checked_sub(block.stored as u64)
                    .context(INVALID)?;
                left -= n;
            }
        }
        ensure!(remaining == 0 && parts.next().is_none(), "{INVALID}");
        Ok(total)
    }
}

impl Job<'_> {
    pub(in crate::drive) fn restore(
        &self,
        transport: &mut impl Transport,
        root: &DriveFile,
        key: key::Key,
        dest: &Path,
        decision: Option<super::super::Decision>,
        report: &mut Report<'_>,
    ) -> Result<Value> {
        ensure!(
            root.chat_id == self.chat
                && root.name.ends_with(".tfsbackup")
                && root.size <= (MAX_CATALOG + BACKUP_CATALOG_OVERHEAD) as u64,
            "{TARGET}"
        );
        let cloud = matches!(key, key::Key::Cloud { .. });
        let dest = files::selection(dest)?;
        ensure!(!dest.try_exists()?, "Папка восстановления уже существует.");
        let parent = dest.parent().context(INVALID)?;
        paths::check_folder(parent)?;
        let tmp = tempfile::tempdir_in(self.profile)?;
        let path = tmp.path().join("catalog");
        let mut counts = Counts::default();
        counts.emit(report, "download")?;
        let codec = key.open(transport, root, tmp.path())?;
        checkpoint()?;
        transport.download(root, &path).context(INVALID)?;
        ensure!(fs::metadata(&path)?.len() == root.size, "{INVALID}");
        let raw = codec.open_catalog(&fs::read(&path)?).context(WRONG_KEY)?;
        let catalog: Catalog = serde_json::from_slice(&raw).context(INVALID)?;
        ensure!(
            catalog.account == self.account
                && catalog.chat == self.chat
                && catalog.tag.len() == 32
                && catalog.tag.bytes().all(|b| b.is_ascii_hexdigit())
                && catalog.filename() == root.name,
            "{TARGET}"
        );
        let total = catalog.validate()?;
        let restricted = catalog
            .entries
            .iter()
            .filter(|e| {
                super::super::cloud::restricted_path(&e.path)
                    || e.path
                        .rsplit_once('.')
                        .is_some_and(|(_, ext)| sync::script_extension(&ext.to_ascii_lowercase()))
            })
            .map(|e| e.path.as_str())
            .collect::<HashSet<_>>();
        let skip = if restricted.is_empty() {
            false
        } else {
            let token = blake3::hash(&raw).to_string();
            let Some(answer) = decision else {
                return Ok(json!({"ok":true,"restricted":restricted,"token":token}));
            };
            ensure!(answer.token == token, "{TARGET}");
            !answer.allow
        };
        drop(raw);
        tfs_agent::check_space(parent, total).context(SPACE)?;
        counts.skipped = catalog.skipped;
        let stage = Restore::new(&dest)?;
        let part_path = tmp.path().join("volume");
        let mut reader: Option<BufReader<File>> = None;
        let mut remaining = 0u64;
        let mut declined = 0;
        let mut omitted = 0;
        let mut buf = Vec::new();
        for entry in &catalog.entries {
            checkpoint()?;
            let exclude = skip && restricted.contains(entry.path.as_str());
            if entry.directory {
                if !exclude {
                    stage.mkdir(&entry.path)?;
                }
                continue;
            }
            let mut out = if exclude {
                declined += 1;
                omitted += entry.size;
                None
            } else {
                Some(stage.create(&entry.path)?)
            };
            let mut left = entry.size;
            for block in &entry.blocks {
                checkpoint()?;
                if remaining == 0 {
                    if reader.take().is_some() {
                        fs::remove_file(&part_path)?;
                    }
                    let index = counts.parts as usize;
                    let part = &catalog.parts[index];
                    let file = transport.info(part.id).context(INVALID)?;
                    ensure!(
                        file.id == part.id
                            && (!cloud || file.mine)
                            && file.chat_id == self.chat
                            && file.unique_id == part.uid
                            && file.size == part.size
                            && file.name == catalog.part_name(index),
                        "{INVALID}"
                    );
                    counts.emit(report, "download")?;
                    tfs_agent::check_space(self.profile, part.size * 2).context(SPACE)?;
                    transport.download(&file, &part_path).context(INVALID)?;
                    let handle = File::open(&part_path)?;
                    ensure!(handle.metadata()?.len() == part.size, "{INVALID}");
                    reader = Some(BufReader::new(handle));
                    remaining = part.size;
                    counts.parts += 1;
                    counts.emit(report, "restore")?;
                }
                let n = left.min(BLOCK_SIZE as u64);
                buf.resize(block.stored as usize, 0);
                reader
                    .as_mut()
                    .context(INVALID)?
                    .read_exact(&mut buf)
                    .context(INVALID)?;
                buf = codec.decode(buf, &block.hash, n as u32).context(INVALID)?;
                if let Some(output) = out.as_mut() {
                    output.write_all(&buf).context(SPACE)?;
                }
                remaining -= block.stored as u64;
                left -= n;
                counts.bytes += n;
                if counts.bytes % (32 * 1024 * 1024) < n {
                    counts.emit(report, "restore")?;
                }
            }
            if let Some(output) = out {
                output.sync_all()?;
                counts.files += 1;
            }
        }
        ensure!(counts.bytes == total && remaining == 0, "{INVALID}");
        checkpoint()?;
        stage.commit()?;
        counts.bytes -= omitted;
        let mut result = counts.result(&catalog, root.size);
        if declined > 0 {
            result["declined"] = json!(declined);
        }
        result["catalog"] = json!(root.name);
        Ok(result)
    }
}
