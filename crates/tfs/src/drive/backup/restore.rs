use super::*;
use std::collections::HashSet;

impl Catalog {
    pub(super) fn validate(&self) -> Result<u64> {
        ensure!(
            matches!(self.version, 1..=3) && (1..=100_000).contains(&self.entries.len()),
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
                    && (sync::backup_allowed(name, entry.directory, self.version >= 2)
                        || self.version == 3 && !entry.directory && sync::project_secret(name))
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
                        && block.hash.len() == 64
                        && block
                            .hash
                            .bytes()
                            .all(|b| b.is_ascii_digit() || matches!(b, b'a'..=b'f')),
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

mod cache;
mod failure;
mod space;

use crate::drive::{Decision, cloud::restricted_path};
use cache::Cache;
#[cfg(test)]
pub(super) use cache::TEST_CACHE_READ;
pub(in crate::drive) use cache::cleanup_cache;
pub(super) use failure::metadata_failure;
pub(in crate::drive) use failure::report_failure;
use failure::{Interrupted, PartFailure, Progress};
use space::{Destination, Need};

const DESTINATION: &str = "Папка назначения изменилась. Выберите её заново.";
const CACHE_CHANGED: &str = "Локальные части копии изменились. Повторите проверку.";
const PLAN_CHANGED: &str = "Условия восстановления изменились. Повторите проверку.";

#[derive(Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(in crate::drive) enum RestoreStep {
    // The existing desktop already asks the user to start a restore. It goes
    // through the same complete preflight even without a separate preview.
    #[default]
    Restore,
    Check,
    Confirm(String),
}

pub(in crate::drive) struct RestoreRequest {
    pub step: RestoreStep,
    pub decision: Option<Decision>,
}

impl From<Option<Decision>> for RestoreRequest {
    fn from(decision: Option<Decision>) -> Self {
        Self {
            step: RestoreStep::Restore,
            decision,
        }
    }
}

impl Entry {
    fn block_size(&self, index: usize) -> u64 {
        (self.size - index as u64 * BLOCK_SIZE as u64).min(BLOCK_SIZE as u64)
    }
}

fn read_block(
    input: &mut BufReader<File>,
    codec: &BackupCodec,
    block: &Block,
    n: u64,
    buf: &mut Vec<u8>,
) -> Result<()> {
    buf.resize(block.stored as usize, 0);
    input.read_exact(buf).context(INVALID)?;
    *buf = codec
        .decode(std::mem::take(buf), &block.hash, n as u32)
        .context(INVALID)?;
    Ok(())
}

struct Snapshot<'a> {
    root: &'a DriveFile,
    catalog: Catalog,
    digest: blake3::Hash,
    codec: BackupCodec,
    total: u64,
    cloud: bool,
}

impl Snapshot<'_> {
    fn part(&self, remote: &mut impl Transport, index: usize) -> Result<DriveFile> {
        checkpoint()?;
        let expected = &self.catalog.parts[index];
        let current = remote
            .info(expected.id)
            .map_err(|e| PartFailure::wrap(index, e))?;
        ensure!(
            current.id == expected.id
                && (!self.cloud || current.mine)
                && current.chat_id == self.catalog.chat
                && current.unique_id == expected.uid
                && current.size == expected.size
                && current.name == self.catalog.part_name(index),
            PartFailure::changed(index)
        );
        Ok(current)
    }

    fn preflight(&self, remote: &mut impl Transport) -> Result<()> {
        for index in 0..self.catalog.parts.len() {
            self.part(remote, index)?;
        }
        Ok(())
    }
}

struct Volume {
    input: BufReader<File>,
    left: u64,
    downloaded: bool,
}

impl Volume {
    fn open(
        transport: &mut impl Transport,
        snapshot: &Snapshot<'_>,
        output: Option<&Output>,
        profile: &Path,
        path: &Path,
        counts: &Counts,
        report: &mut Report<'_>,
    ) -> Result<Self> {
        let index = counts.parts as usize;
        let file = snapshot.part(transport, index)?;
        if let Some(out) = output {
            out.dest.check(profile)?;
            out.dest.space(profile, out.need[index])?.require()?;
            if let Some(handle) = out.cache.open(index, file.size)? {
                return Ok(Self {
                    input: BufReader::new(handle),
                    left: file.size,
                    downloaded: false,
                });
            }
        } else {
            tfs_agent::check_space(profile, file.size * 2).context(SPACE)?;
        }
        counts.emit(report, "download")?;
        let transfer = if output.is_some() {
            transport.download(&file, path)
        } else {
            transport.download_fresh(&file, path).map(drop)
        };
        transfer.map_err(|e| PartFailure::wrap(index, e))?;
        checkpoint()?;
        if let Some(out) = output {
            out.dest.check(profile)?;
            let need = out.need[index].after_download(out.need[index + 1])?;
            out.dest.space(profile, need)?.require()?;
        }
        let handle = open_download(path)?;
        ensure!(
            handle.metadata()?.len() == file.size,
            PartFailure::corrupt(index)
        );
        Ok(Self {
            input: BufReader::new(handle),
            left: file.size,
            downloaded: true,
        })
    }

    fn finish(
        self,
        output: Option<&mut Output>,
        profile: &Path,
        path: &Path,
        index: usize,
    ) -> Result<()> {
        if self.downloaded {
            let handle = self.input.into_inner();
            if let Some(out) = output {
                out.cache.save(profile, index, path, handle)?;
            } else {
                drop(handle);
                fs::remove_file(path)?;
            }
        }
        Ok(())
    }
}

struct Output {
    dest: Destination,
    cache: Cache,
    need: Vec<Need>,
    skip: bool,
    initial: Progress,
}

impl Job<'_> {
    pub(in crate::drive) fn restore(
        &self,
        transport: &mut impl Transport,
        root: &DriveFile,
        key: key::Key,
        dest: &Path,
        request: impl Into<RestoreRequest>,
        report: &mut Report<'_>,
    ) -> Result<Value> {
        let dest = Destination::select(dest, self.profile)?;
        let tmp = sync::backup_scratch(&self.profile.canonicalize()?)?;
        let snapshot = self.open_snapshot(transport, root, key, tmp.path(), false, report)?;
        // Check a fresh request before reading the potentially large cache.
        // On confirmation validate the plan first, so that a failed remote
        // check can report only the parts that are still safe to resume.
        let RestoreRequest { step, decision } = request.into();
        if !matches!(step, RestoreStep::Confirm(_)) {
            snapshot.preflight(transport)?;
        }
        dest.check(self.profile)?;
        let catalog = &snapshot.catalog;
        let scope = dest.scope(root, &snapshot.digest)?;
        let cache = Cache::inspect(self.profile, &scope, catalog, &snapshot.codec)?;
        let initial = cache.progress(catalog);
        let present = cache.present();
        let fingerprint =
            blake3::hash(&serde_json::to_vec(&(&scope, &dest.path, &present))?).to_string();
        let restricted: Vec<_> = catalog
            .entries
            .iter()
            .filter(|e| restricted_path(&e.path))
            .map(|e| e.path.as_str())
            .collect();
        let interrupted = |error: anyhow::Error, retained| {
            let reason = error.to_string();
            error.context(Interrupted {
                retained,
                cleanup_pending: Restore::cleanup_pending(self.profile).unwrap_or(true),
                reason,
            })
        };
        if let RestoreStep::Confirm(token) = &step {
            ensure!(*token == fingerprint, "{PLAN_CHANGED}");
            snapshot
                .preflight(transport)
                .map_err(|error| interrupted(error, initial))?;
            dest.check(self.profile)?;
        }
        let check = matches!(step, RestoreStep::Check);
        let prompt = !restricted.is_empty() && decision.is_none();
        let skip = if let Some(answer) = decision {
            ensure!(
                !check && !restricted.is_empty() && answer.token == scope,
                "{TARGET}"
            );
            !answer.allow
        } else {
            false
        };
        let need = Need::schedule(catalog, &present, skip)?;
        let space = dest.space(self.profile, need[0])?;
        if check || prompt {
            let mut preview = json!({
                "ok": true, "status": "partsAvailable", "plan": fingerprint,
                "parts":catalog.parts.len(), "bytes":need[0].output,
                "files":catalog.entries.iter().filter(|e| !e.directory).count(),
                "skipped":catalog.skipped, "transferBytes":need[0].transfer,
                "temporaryBytes":initial.bytes + need[0].cache, "retained":initial, "space":space,
            });
            if let Some(part) = cache.read_failure {
                preview["cacheReadPart"] = json!(part);
            }
            if prompt {
                preview["restricted"] = json!(restricted);
                preview["token"] = json!(scope);
            }
            return Ok(preview);
        }
        let mut output = Output {
            dest,
            cache,
            need,
            skip,
            initial,
        };
        let restored = space.require().and_then(|()| {
            self.stream(transport, &snapshot, tmp.path(), Some(&mut output), report)
        });
        match restored {
            Err(error) => Err(interrupted(error, output.cache.progress(catalog))),
            Ok(mut result) => {
                let pending = output.cache.retire(catalog);
                if pending.parts > 0 {
                    result["retained"] = json!(pending);
                }
                Ok(result)
            }
        }
    }

    pub(in crate::drive) fn verify(
        &self,
        transport: &mut impl Transport,
        root: &DriveFile,
        key: key::Key,
        report: &mut Report<'_>,
    ) -> Result<()> {
        let tmp = sync::backup_scratch(&self.profile.canonicalize()?)?;
        let report = &mut |mut event: Value| {
            event["stage"] = json!("verify");
            report(event)
        };
        let snapshot = self.open_snapshot(transport, root, key, tmp.path(), true, report)?;
        snapshot.preflight(transport)?;
        self.stream(transport, &snapshot, tmp.path(), None, report)?;
        Ok(())
    }

    fn open_snapshot<'a>(
        &self,
        transport: &mut impl Transport,
        root: &'a DriveFile,
        key: key::Key,
        tmp: &Path,
        verify: bool,
        report: &mut Report<'_>,
    ) -> Result<Snapshot<'a>> {
        ensure!(
            root.chat_id == self.chat
                && root.id > 0
                && !root.unique_id.is_empty()
                && root.name.ends_with(".tfsbackup")
                && root.size <= (MAX_CATALOG + BACKUP_CATALOG_OVERHEAD) as u64,
            "{TARGET}"
        );
        let cloud = matches!(key, key::Key::Cloud { .. });
        Counts::default().emit(report, "download")?;
        let codec = key.open(transport, root, tmp)?;
        checkpoint()?;
        let path = tmp.join("catalog");
        if verify {
            transport.download_fresh(root, &path).map(drop)
        } else {
            transport.download(root, &path)
        }
        .map_err(|error| metadata_failure(error, "catalog", "Не удалось скачать каталог копии."))?;
        ensure!(fs::metadata(&path)?.len() == root.size, "{INVALID}");
        let raw = codec.open_catalog(&fs::read(&path)?).context(WRONG_KEY)?;
        fs::remove_file(path)?;
        let catalog: Catalog = serde_json::from_slice(&raw).context(INVALID)?;
        ensure!(
            catalog.account == self.account
                && catalog.chat == self.chat
                && key::valid_tag(&catalog.tag)
                && catalog.filename() == root.name,
            "{TARGET}"
        );
        let total = catalog.validate()?;
        Ok(Snapshot {
            root,
            catalog,
            digest: blake3::hash(&raw),
            codec,
            total,
            cloud,
        })
    }

    // Verification always re-downloads every document. A restore may instead
    // use an authenticated encrypted checkpoint, but decodes it again on read.
    fn stream(
        &self,
        transport: &mut impl Transport,
        snapshot: &Snapshot<'_>,
        tmp: &Path,
        mut output: Option<&mut Output>,
        report: &mut Report<'_>,
    ) -> Result<Value> {
        let catalog = &snapshot.catalog;
        let verify = output.is_none();
        let skip = output.as_ref().is_some_and(|o| o.skip);
        let stage = if let Some(out) = &mut output {
            checkpoint()?;
            ensure!(
                &transport.info(snapshot.root.id)? == snapshot.root,
                "{PLAN_CHANGED}"
            );
            out.dest.check(self.profile)?;
            out.dest.space(self.profile, out.need[0])?.require()?;
            Some(Restore::tracked(&out.dest.path, self.profile)?)
        } else {
            None
        };
        let mut counts = Counts {
            skipped: catalog.skipped,
            ..Counts::default()
        };
        let mut volume = None;
        let part_path = tmp.join("volume");
        let mut declined = Vec::new();
        let mut omitted = 0;
        let mut buf = Vec::new();
        for entry in &catalog.entries {
            checkpoint()?;
            let restricted = restricted_path(&entry.path);
            let exclude = skip && restricted;
            if exclude {
                declined.push(&entry.path);
                omitted += entry.size;
            }
            if entry.directory {
                if !exclude && let Some(stage) = &stage {
                    stage.mkdir(&entry.path)?;
                }
                continue;
            }
            let mut out = if exclude {
                None
            } else {
                stage.as_ref().map(|s| s.create(&entry.path)).transpose()?
            };
            let mut sqlite_copy = None;
            for (record, block) in entry.blocks.iter().enumerate() {
                checkpoint()?;
                let index = counts.parts as usize;
                if volume.is_none() {
                    volume = Some(Volume::open(
                        transport,
                        snapshot,
                        output.as_deref(),
                        self.profile,
                        &part_path,
                        &counts,
                        report,
                    )?);
                }
                let current = volume.as_mut().context(INVALID)?;
                let n = entry.block_size(record);
                read_block(&mut current.input, &snapshot.codec, block, n, &mut buf)
                    .map_err(|error| PartFailure::read(index, error))?;
                if verify && record == 0 && buf.starts_with(b"SQLite format 3\0") {
                    tfs_agent::check_space(self.profile, entry.size).context(SPACE)?;
                    sqlite_copy = Some(tempfile::NamedTempFile::new_in(tmp)?);
                }
                if let Some(copy) = &mut sqlite_copy {
                    copy.write_all(&buf).context(SPACE)?;
                }
                if let Some(output) = out.as_mut() {
                    output.write_all(&buf).context(SPACE)?;
                }
                current.left = current
                    .left
                    .checked_sub(u64::from(block.stored))
                    .context(INVALID)?;
                counts.bytes += n;
                if current.left == 0 {
                    volume.take().context(INVALID)?.finish(
                        output.as_deref_mut(),
                        self.profile,
                        &part_path,
                        index,
                    )?;
                    counts.parts += 1;
                    counts.emit(report, "restore")?;
                } else if counts.bytes % (32 * 1024 * 1024) < n {
                    counts.emit(report, "restore")?;
                }
            }
            if let Some(copy) = sqlite_copy {
                let path = copy.into_temp_path();
                let db = rusqlite::Connection::open_with_flags(
                    &path,
                    rusqlite::OpenFlags::SQLITE_OPEN_READ_ONLY,
                )?;
                db.execute_batch("PRAGMA trusted_schema=OFF; PRAGMA query_only=ON;")?;
                let integrity: String =
                    db.query_row("PRAGMA integrity_check", [], |row| row.get(0))?;
                ensure!(integrity == "ok", "{INVALID}");
            }
            if verify {
                counts.files += 1;
            }
            if let Some(output) = out {
                output.sync_all()?;
                drop(output);
                if restricted && let Some(stage) = &stage {
                    let root = stage.staging_path();
                    let (_dir, _pins) = sync::destination(root, &entry.path, false)?;
                    files::downloaded(&root.join(&entry.path), entry.size)?;
                }
                counts.files += 1;
            }
        }
        ensure!(
            counts.bytes == snapshot.total
                && volume.is_none()
                && counts.parts == catalog.parts.len() as u64,
            "{INVALID}"
        );
        checkpoint()?;
        if let Some(stage) = stage {
            let target = &output.as_ref().context(INVALID)?.dest;
            target.check(self.profile)?;
            stage.commit()?;
        }
        counts.bytes -= omitted;
        let mut result = counts.result(catalog, snapshot.root.size);
        if !declined.is_empty() {
            result["declined"] = json!(declined.len());
            result["declinedPaths"] = json!(declined);
        }
        if let Some(output) = output
            && output.initial.parts != 0
        {
            result["reused"] = json!(output.initial);
        }
        result["catalog"] = json!(snapshot.root.name);
        result["status"] = json!(if verify {
            "contentVerified"
        } else if counts.skipped > 0 || !declined.is_empty() {
            "restoredWithSkips"
        } else {
            "restored"
        });
        Ok(result)
    }
}

fn open_download(path: &Path) -> Result<File> {
    let mut options = fs::OpenOptions::new();
    options.read(true).write(true);
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::{
            FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_READ,
        };
        options
            .share_mode(FILE_SHARE_READ)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT);
    }
    let file = options.open(path)?;
    let md = file.metadata()?;
    ensure!(
        md.is_file() && !sync::unsafe_meta(&md) && crate::drive::cloud::single_link(&file)?,
        "{INVALID}"
    );
    Ok(file)
}
