//! Folder backup v1. A single sequential stream of authenticated records across
//! Telegram documents. Only the encrypted catalog commits a complete snapshot.
use super::{files, sync};
use crate::{checkpoint, paths};
use anyhow::{Context, Result, ensure};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::{
    collections::BTreeSet,
    fs::{self, File},
    io::{BufReader, Read, Write},
    path::{Path, PathBuf},
};
use tfs_agent::{Item, Restore};
use tfs_archive::{BACKUP_CATALOG_OVERHEAD, BACKUP_OVERHEAD, BLOCK_SIZE, BackupCodec};
use tfs_telegram::{DriveFile, PREMIUM_LIMIT, Session};

mod delivery;
pub(super) use delivery::{INVALID_STATE, PENDING, SAVE};
pub(super) mod key;
use delivery::{Delivery, Upload};
#[cfg(test)]
mod large;
mod restore;
pub(super) use restore::{RestoreRequest, RestoreStep, cleanup_cache, report_failure};
pub(super) mod sqlite;
#[cfg(test)]
mod tests;

const MAX_CATALOG: usize = 64 * 1024 * 1024;
const INVALID: &str = "Копия повреждена или неполна. Восстановление отменено.";
pub(super) const CHANGED: &str = "Папка или лимит изменились. Проверьте состав копии заново.";
const KEY: &str = "Выберите новый ключ .tfskey вне исходной папки.";
const SPACE: &str = "Недостаточно места для временной части или восстановления.";
const SEND: &str = "Передача прервана. Проверьте чат перед повтором. Сохраните ключ.";
const WRONG_KEY: &str = "Ключ не подходит или каталог повреждён.";
const TARGET: &str = "Выберите каталог .tfsbackup в исходном чате.";
const TOO_LARGE: &str = "Слишком много данных для каталога. Разделите папку на несколько копий.";

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Catalog {
    version: u8,
    account: i64,
    chat: i64,
    tag: String,
    skipped: u64,
    entries: Vec<Entry>,
    parts: Vec<Part>,
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Entry {
    path: String,
    directory: bool,
    size: u64,
    blocks: Vec<Block>,
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Block {
    stored: u32,
    hash: String,
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Part {
    id: i64,
    size: u64,
    uid: String,
}

pub(super) trait Transport {
    fn submit(
        &mut self,
        doc: &Upload<'_>,
        mark: &mut dyn FnMut(blake3::Hash) -> Result<()>,
    ) -> Result<DriveFile>;
    fn receipt(
        &mut self,
        _saved: bool,
        _name: &str,
        _id: Option<i64>,
    ) -> Result<Option<DriveFile>> {
        anyhow::bail!("unsupported receipt lookup")
    }
    fn fetch_wrapped(
        &mut self,
        _saved: bool,
        _name: &str,
        _hint: Option<i64>,
        _dest: &Path,
    ) -> Result<()> {
        anyhow::bail!("unsupported key destination")
    }
    fn info(&mut self, id: i64) -> Result<DriveFile>;
    fn download(&mut self, file: &DriveFile, dest: &Path) -> Result<()>;
    fn download_fresh(&mut self, file: &DriveFile, dest: &Path) -> Result<blake3::Hash> {
        self.download(file, dest)?;
        Ok(blake3::Hasher::new()
            .update_reader(File::open(dest)?)?
            .finalize())
    }
}

impl Transport for Session {
    fn submit(
        &mut self,
        doc: &Upload<'_>,
        mark: &mut dyn FnMut(blake3::Hash) -> Result<()>,
    ) -> Result<DriveFile> {
        self.drive_send_backup(doc.path, doc.caption, doc.wrapped, mark)
    }
    fn receipt(&mut self, saved: bool, name: &str, id: Option<i64>) -> Result<Option<DriveFile>> {
        self.drive_backup_receipt(saved, name, id)
    }
    fn fetch_wrapped(
        &mut self,
        saved: bool,
        name: &str,
        hint: Option<i64>,
        dest: &Path,
    ) -> Result<()> {
        self.drive_fetch_wrapped(saved, name, hint, dest)
    }
    fn info(&mut self, id: i64) -> Result<DriveFile> {
        self.drive_info(id)
    }
    fn download(&mut self, file: &DriveFile, dest: &Path) -> Result<()> {
        self.drive_download(file, dest)
    }
    fn download_fresh(&mut self, file: &DriveFile, dest: &Path) -> Result<blake3::Hash> {
        self.drive_download_fresh(file, dest)
    }
}

#[derive(Default)]
struct Counts {
    files: u64,
    bytes: u64,
    parts: u64,
    skipped: u64,
}

impl Counts {
    fn result(&self, catalog: &Catalog, catalog_bytes: u64) -> Value {
        let stored = catalog.parts.iter().map(|p| p.size).sum::<u64>() + catalog_bytes;
        json!({"ok":true,"files":self.files,"bytes":self.bytes,"parts":self.parts,"skipped":self.skipped,"stored":stored})
    }

    fn emit(&self, report: &mut Report<'_>, stage: &str) -> Result<()> {
        report(
            json!({"event":"backup","stage":stage,"files":self.files,"bytes":self.bytes,"parts":self.parts}),
        )
    }
}

type Report<'a> = dyn FnMut(Value) -> Result<()> + 'a;

#[derive(Clone)]
pub(super) struct Job<'a> {
    pub rules: sync::Rules,
    pub live_sqlite: bool,
    // VSS staging omits excluded paths before the final scan. Preserve their count on restore.
    pub pre_skipped: u32,
    pub profile: &'a Path,
    pub account: i64,
    pub chat: i64,
    pub limit: u64,
}

struct Plan {
    sqlite: BTreeSet<String>,
    root: PathBuf,
    items: Vec<Item>,
    counts: Counts,
    token: String,
    binding: String,
    exclusions: Vec<sync::Exclusion>,
}

fn open_backup_file<'a>(
    plan: &Plan,
    item: &'a Item,
    tmp: &Path,
) -> Result<Option<(&'a Item, File)>> {
    checkpoint()?;
    if plan.sqlite.contains(&item.path) {
        return sqlite::snapshot(&plan.root, &item.path, tmp)
            .map(|snapshot| snapshot.map(|file| (item, file)));
    }
    files::available(tfs_agent::open_source(&plan.root, item).map(|file| (item, file)))
        .context(CHANGED)
}

// Compression can only shrink records. Use the same whole-block boundaries as create.
fn max_parts(items: &[Item], limit: u64) -> u64 {
    let mut parts = 0;
    let mut remaining = 0;
    for item in items {
        let mut left = item.size;
        while left > 0 {
            let n = left.min(BLOCK_SIZE as u64);
            let stored = n + BACKUP_OVERHEAD as u64;
            if stored > remaining {
                parts += 1;
                remaining = limit;
            }
            remaining -= stored;
            left -= n;
        }
    }
    parts
}

impl Job<'_> {
    fn scan(&self, folder: &Path) -> Result<Plan> {
        ensure!(
            (BLOCK_SIZE as u64 + BACKUP_OVERHEAD as u64..=PREMIUM_LIMIT).contains(&self.limit),
            "{CHANGED}"
        );
        let root = sync::checked_source(folder, self.profile, self.account)?;
        let _pin = sync::pin(&root)?;
        let mut sqlite = BTreeSet::new();
        let (items, exclusions) =
            sync::backup_items(&self.rules, &root, self.live_sqlite.then_some(&mut sqlite))?;
        let skipped = exclusions.len() as u64;
        ensure!(
            !items.is_empty(),
            "В папке нет доступных данных для Backup."
        );
        let mut counts = Counts {
            skipped,
            ..Counts::default()
        };
        // Keep the original plan token compatible with old receipts. A second
        // fingerprint identifies the job independently of its changing files.
        let binding = blake3::hash(&serde_json::to_vec(&(
            self.account,
            self.chat,
            self.limit,
            &root,
            &self.rules,
            self.live_sqlite,
            self.pre_skipped,
        ))?);
        let mut digest = blake3::Hasher::new();
        digest.update(&serde_json::to_vec(&(
            self.account,
            self.chat,
            self.limit,
            &root,
            &self.rules,
            &exclusions,
            &sqlite,
        ))?);
        let mut estimate: u64 = 1024;
        for item in &items {
            let live = sqlite.contains(&item.path);
            digest.update(&serde_json::to_vec(&(
                &item.path,
                item.directory,
                if live { 0 } else { item.size },
                if live { None } else { item.modified_ns },
            ))?);
            if !item.directory {
                counts.files += 1;
                counts.bytes = counts.bytes.checked_add(item.size).context(TOO_LARGE)?;
            }
            estimate += item.path.len() as u64 + 90 + item.size.div_ceil(BLOCK_SIZE as u64) * 110;
            ensure!(estimate < MAX_CATALOG as u64, "{TOO_LARGE}");
        }
        Ok(Plan {
            sqlite,
            root,
            items,
            counts,
            token: digest.finalize().to_hex().to_string(),
            binding: binding.to_hex().to_string(),
            exclusions,
        })
    }

    pub(super) fn preview(&self, folder: &Path) -> Result<Value> {
        let plan = self.scan(folder)?;
        let parts = max_parts(&plan.items, self.limit);
        let premium = self.limit == PREMIUM_LIMIT;
        let premium_parts = if !premium && parts > 1 {
            max_parts(&plan.items, PREMIUM_LIMIT)
        } else {
            parts
        };
        let sqlite_bytes = plan
            .items
            .iter()
            .filter(|i| plan.sqlite.contains(&i.path))
            .map(|i| i.size)
            .max()
            .unwrap_or_default();
        let server = plan
            .items
            .iter()
            .any(|i| !i.directory && sync::server_data(&i.path))
            || self.rules.databases && plan.exclusions.iter().any(sync::Exclusion::server_marker);
        Ok(
            json!({"ok":true,"files":plan.counts.files,"bytes":plan.counts.bytes,
            "sqlite":plan.sqlite,"sqliteBytes":sqlite_bytes,"server":server,
            "premium":premium,"maxParts":parts,"premiumParts":premium_parts,
            "skipped":plan.counts.skipped,"exclusions":plan.exclusions,"limit":self.limit,"token":plan.token}),
        )
    }

    #[cfg(test)]
    fn create(
        &self,
        transport: &mut impl Transport,
        folder: &Path,
        key: key::Key,
        token: &str,
        report: &mut Report<'_>,
    ) -> Result<(Value, DriveFile)> {
        self.create_with_receipts(transport, folder, key, token, None, report)
    }

    pub(super) fn create_with_receipts(
        &self,
        transport: &mut impl Transport,
        folder: &Path,
        key: key::Key,
        token: &str,
        resume: Option<Value>,
        report: &mut Report<'_>,
    ) -> Result<(Value, DriveFile)> {
        let plan = self.scan(folder)?;
        ensure!(token == plan.token, "{CHANGED}");
        if resume.is_some() {
            // Reserve one entry each for the optional key and the catalog
            // before creating the key or publishing the first part.
            ensure!(
                max_parts(&plan.items, self.limit) + 2 <= delivery::MAX_DOCUMENTS,
                "{TOO_LARGE}"
            );
        }
        let _pin = sync::pin(&plan.root)?;
        let mut busy = BTreeSet::new();
        let tmp = sync::backup_scratch(self.profile)?;
        let mut sources = plan
            .items
            .iter()
            .filter(|item| !item.directory)
            .filter_map(|item| match open_backup_file(&plan, item, tmp.path()) {
                Ok(None) => {
                    busy.insert(item.path.as_str());
                    None
                }
                Ok(Some(source)) => Some(Ok(source)),
                Err(e) => Some(Err(e)),
            });
        let first = sources.next().transpose()?;
        ensure!(
            first.is_some() || plan.counts.files == 0,
            "Все файлы заняты. Закройте программы, которые их используют, и повторите попытку."
        );
        let reserve = plan.counts.bytes.saturating_add(
            (plan.counts.bytes / BLOCK_SIZE as u64 + plan.counts.files) * BACKUP_OVERHEAD as u64,
        );
        tfs_agent::check_space(self.profile, reserve.min(self.limit)).context(SPACE)?;
        checkpoint()?;
        let (mut delivery, tag, publication) = Delivery::prepare(key, &plan, resume, report)?;
        let mut catalog = Catalog {
            // Preserve compatibility unless the archive actually contains a
            // newly supported name. Older readers cannot restore those files.
            version: plan
                .items
                .iter()
                .map(|item| {
                    let name = item.path.rsplit('/').next().unwrap_or_default();
                    if sync::backup_allowed(name, item.directory, false) {
                        1
                    } else if sync::backup_allowed(name, item.directory, true) {
                        2
                    } else {
                        3
                    }
                })
                .max()
                .unwrap_or(1),
            account: self.account,
            chat: self.chat,
            tag,
            skipped: plan.counts.skipped,
            entries: Vec::with_capacity(plan.items.len()),
            parts: Vec::new(),
        };
        let mut counts = Counts {
            skipped: plan.counts.skipped + u64::from(self.pre_skipped),
            ..Counts::default()
        };
        let mut volume: Option<File> = None;
        let mut used = 0u64;
        let mut buffer = vec![0u8; BLOCK_SIZE];
        let mut record = Vec::new();
        counts.emit(report, "pack")?;
        let entry_for = |item: &Item| Entry {
            path: item.path.clone(),
            directory: item.directory,
            size: item.size,
            blocks: Vec::new(),
        };
        catalog
            .entries
            .extend(plan.items.iter().filter(|i| i.directory).map(entry_for));
        for source in first.map(Ok).into_iter().chain(sources) {
            let (item, mut src) = source?;
            let mut entry = entry_for(item);
            if plan.sqlite.contains(&item.path) {
                entry.size = src.metadata()?.len();
            }
            let mut left = entry.size;
            while left > 0 {
                checkpoint()?;
                let n = left.min(BLOCK_SIZE as u64) as usize;
                src.read_exact(&mut buffer[..n]).context(CHANGED)?;
                if left == entry.size {
                    ensure!(
                        !buffer[..n].starts_with(b"TFSKEY01"),
                        "В папке обнаружен ключ восстановления. Уберите его из папки."
                    );
                }
                let data = &buffer[..n];
                delivery.codec.encode_into(data, &mut record)?;
                let stored = record.len() as u64;
                ensure!(
                    stored <= self.limit && stored <= (n + BACKUP_OVERHEAD) as u64,
                    "{INVALID}"
                );
                if used + stored > self.limit {
                    drop(volume.take());
                    catalog.flush(
                        transport,
                        tmp.path(),
                        used,
                        &mut counts,
                        report,
                        &mut delivery,
                    )?;
                    used = 0;
                }
                if volume.is_none() {
                    volume = Some(File::create_new(tmp.path().join(catalog.next_name()))?);
                }
                volume
                    .as_mut()
                    .context(INVALID)?
                    .write_all(&record)
                    .context(SPACE)?;
                let digest = blake3::hash(data);
                delivery.block(n, record.len(), digest);
                entry.blocks.push(Block {
                    stored: stored as u32,
                    hash: digest.to_hex().to_string(),
                });
                used += stored;
                left -= n as u64;
                counts.bytes += n as u64;
                if counts.bytes % (32 * 1024 * 1024) < n as u64 {
                    counts.emit(report, "pack")?;
                }
            }
            counts.files += 1;
            catalog.entries.push(entry);
        }
        counts.skipped += busy.len() as u64;
        catalog.skipped = counts.skipped;
        if volume.is_some() {
            drop(volume);
            catalog.flush(
                transport,
                tmp.path(),
                used,
                &mut counts,
                report,
                &mut delivery,
            )?;
        }
        // A live SQLite snapshot is bound to a read transaction, not a timestamp.
        let current = sync::checked_source(folder, self.profile, self.account)?;
        ensure!(current == plan.root, "{CHANGED}");
        // A writer may have closed (and removed its journal) during upload.
        let mut sqlite = plan.sqlite.clone();
        let (items, exclusions) = sync::backup_items(
            &self.rules,
            &current,
            self.live_sqlite.then_some(&mut sqlite),
        )?;
        ensure!(
            sqlite == plan.sqlite
                && exclusions == plan.exclusions
                && items.len() == plan.items.len()
                && items.iter().zip(&plan.items).all(|(now, before)| {
                    now == before
                        || (!now.directory
                            && now.path == before.path
                            && (busy.contains(now.path.as_str()) || sqlite.contains(&now.path)))
                }),
            "{CHANGED}"
        );
        ensure!(catalog.validate()? == counts.bytes, "{INVALID}");
        let bytes = serde_json::to_vec(&catalog)?;
        ensure!(bytes.len() <= MAX_CATALOG, "{TOO_LARGE}");
        let fingerprint = blake3::hash(&bytes);
        let data = delivery.codec.seal_catalog(&bytes)?;
        drop(bytes);
        checkpoint()?;
        if matches!(publication, key::Publication::Cloud { .. }) {
            counts.emit(report, "upload")?;
        }
        let caption = publication.confirm(
            transport,
            tmp.path(),
            self.chat,
            &data,
            &mut delivery,
            report,
        )?;
        let path = tmp.path().join(catalog.filename());
        fs::write(&path, &data).context(SPACE)?;
        checkpoint()?;
        counts.emit(report, "upload")?;
        let root = delivery.publish(
            transport,
            Upload {
                path: &path,
                caption: &caption,
                wrapped: None,
            },
            fingerprint,
            report,
        )?;
        ensure!(
            root.chat_id == self.chat
                && root.mine
                && root.caption == caption
                && root.id > 0
                && root.size == data.len() as u64
                && root.name == catalog.filename(),
            "{SEND}"
        );
        let mut result = counts.result(&catalog, root.size);
        result["catalog"] = json!(root.name);
        if !busy.is_empty() {
            result["busy"] = json!(busy);
        }
        Ok((result, root))
    }
}

impl Catalog {
    fn filename(&self) -> String {
        format!("Backup-{}.tfsbackup", self.tag)
    }

    fn part_name(&self, index: usize) -> String {
        format!("Backup-{}-{:04}.tfspart", self.tag, index + 1)
    }

    fn next_name(&self) -> String {
        self.part_name(self.parts.len())
    }

    fn flush(
        &mut self,
        transport: &mut impl Transport,
        dir: &Path,
        size: u64,
        counts: &mut Counts,
        report: &mut Report<'_>,
        delivery: &mut Delivery,
    ) -> Result<()> {
        checkpoint()?;
        let name = self.next_name();
        let path = dir.join(&name);
        counts.emit(report, "upload")?;
        let fingerprint = delivery.finish_part();
        let sent = delivery.publish(
            transport,
            Upload {
                path: &path,
                caption: "",
                wrapped: None,
            },
            fingerprint,
            report,
        )?;
        ensure!(
            sent.chat_id == self.chat
                && sent.mine
                && sent.id > 0
                && sent.name == name
                && sent.size == size
                && !sent.unique_id.is_empty()
                && sent.unique_id.len() <= 512,
            "{SEND}"
        );
        self.parts.push(Part {
            id: sent.id,
            size,
            uid: sent.unique_id,
        });
        fs::remove_file(path)?;
        counts.parts += 1;
        counts.emit(report, "pack")
    }
}
