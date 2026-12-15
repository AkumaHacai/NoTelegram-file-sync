//! Folder backup v1. A single sequential stream of authenticated records across
//! Telegram documents. Only the encrypted catalog commits a complete snapshot.
use super::{files, sync};
use crate::{checkpoint, paths};
use anyhow::{Context, Result, ensure};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::{
    fs::{self, File},
    io::{BufReader, Read, Write},
    path::{Path, PathBuf},
};
use tfs_agent::{Item, Restore};
use tfs_archive::{BACKUP_CATALOG_OVERHEAD, BACKUP_OVERHEAD, BLOCK_SIZE, BackupCodec};
use tfs_telegram::{DriveFile, PREMIUM_LIMIT, Session};

pub(super) mod key;
#[cfg(test)]
mod large;
mod restore;
#[cfg(test)]
mod tests;

const MAX_CATALOG: usize = 64 * 1024 * 1024;
const INVALID: &str = "Копия повреждена или неполна. Восстановление отменено.";
const CHANGED: &str = "Папка или лимит изменились. Проверьте состав копии заново.";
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
    fn send(&mut self, path: &Path) -> Result<DriveFile>;
    fn send_catalog(&mut self, path: &Path, caption: &str) -> Result<DriveFile> {
        ensure!(caption.is_empty());
        self.send(path)
    }
    fn send_wrapped(&mut self, _saved: bool, _path: &Path, _bytes: &[u8]) -> Result<DriveFile> {
        anyhow::bail!("unsupported key destination")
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
}

impl Transport for Session {
    fn send_catalog(&mut self, path: &Path, caption: &str) -> Result<DriveFile> {
        self.drive_send_caption(path, caption)
    }
    fn send_wrapped(&mut self, saved: bool, path: &Path, bytes: &[u8]) -> Result<DriveFile> {
        self.drive_send_wrapped(saved, path, bytes)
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
    fn send(&mut self, path: &Path) -> Result<DriveFile> {
        self.drive_send(path)
    }
    fn info(&mut self, id: i64) -> Result<DriveFile> {
        self.drive_info(id)
    }
    fn download(&mut self, file: &DriveFile, dest: &Path) -> Result<()> {
        self.drive_download(file, dest)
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

pub(super) struct Job<'a> {
    pub profile: &'a Path,
    pub account: i64,
    pub chat: i64,
    pub limit: u64,
}

struct Plan {
    root: PathBuf,
    items: Vec<Item>,
    counts: Counts,
    token: String,
    exclusions: Vec<sync::Exclusion>,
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
        let root = sync::checked_root(folder, self.profile, self.account)?;
        let _pin = sync::pin(&root)?;
        let (items, exclusions) = sync::backup_items(&root)?;
        let skipped = exclusions.len() as u64;
        ensure!(
            !items.is_empty(),
            "В папке нет доступных данных для Backup."
        );
        let mut counts = Counts {
            skipped,
            ..Counts::default()
        };
        let mut digest = blake3::Hasher::new();
        digest.update(&serde_json::to_vec(&(
            self.account,
            self.chat,
            self.limit,
            &root,
            &exclusions,
        ))?);
        let mut estimate: u64 = 1024;
        for item in &items {
            digest.update(&serde_json::to_vec(&(
                &item.path,
                item.directory,
                item.size,
                item.modified_ns,
            ))?);
            if !item.directory {
                counts.files += 1;
                counts.bytes = counts.bytes.checked_add(item.size).context(TOO_LARGE)?;
            }
            estimate += item.path.len() as u64 + 90 + item.size.div_ceil(BLOCK_SIZE as u64) * 110;
            ensure!(estimate < MAX_CATALOG as u64, "{TOO_LARGE}");
        }
        Ok(Plan {
            root,
            items,
            counts,
            token: digest.finalize().to_hex().to_string(),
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
        Ok(
            json!({"ok":true,"files":plan.counts.files,"bytes":plan.counts.bytes,
            "premium":premium,"maxParts":parts,"premiumParts":premium_parts,
            "skipped":plan.counts.skipped,"exclusions":plan.exclusions,"limit":self.limit,"token":plan.token}),
        )
    }

    pub(super) fn create(
        &self,
        transport: &mut impl Transport,
        folder: &Path,
        key: key::Key,
        token: &str,
        report: &mut Report<'_>,
    ) -> Result<(Value, DriveFile)> {
        let plan = self.scan(folder)?;
        ensure!(token == plan.token, "{CHANGED}");
        let _pin = sync::pin(&plan.root)?;
        let reserve = plan.counts.bytes.saturating_add(
            (plan.counts.bytes / BLOCK_SIZE as u64 + plan.counts.files) * BACKUP_OVERHEAD as u64,
        );
        tfs_agent::check_space(self.profile, reserve.min(self.limit)).context(SPACE)?;
        let tmp = tempfile::tempdir_in(self.profile)?;
        checkpoint()?;
        let (codec, tag, publication) = key.prepare(&plan.root)?;
        let mut catalog = Catalog {
            version: 1,
            account: self.account,
            chat: self.chat,
            tag,
            skipped: plan.counts.skipped,
            entries: Vec::with_capacity(plan.items.len()),
            parts: Vec::new(),
        };
        let mut counts = Counts {
            skipped: plan.counts.skipped,
            ..Counts::default()
        };
        let mut volume: Option<File> = None;
        let mut used = 0u64;
        let mut buffer = vec![0u8; BLOCK_SIZE];
        let mut record = Vec::new();
        counts.emit(report, "pack")?;
        for item in &plan.items {
            checkpoint()?;
            let mut entry = Entry {
                path: item.path.clone(),
                directory: item.directory,
                size: item.size,
                blocks: Vec::new(),
            };
            if !item.directory {
                let mut src = tfs_agent::open_source(&plan.root, item).context(CHANGED)?;
                let mut left = item.size;
                while left > 0 {
                    checkpoint()?;
                    let n = left.min(BLOCK_SIZE as u64) as usize;
                    src.read_exact(&mut buffer[..n]).context(CHANGED)?;
                    if left == item.size {
                        ensure!(
                            !buffer[..n].starts_with(b"TFSKEY01"),
                            "В папке обнаружен ключ восстановления. Уберите его из папки."
                        );
                    }
                    let data = &buffer[..n];
                    codec.encode_into(data, &mut record)?;
                    let stored = record.len() as u64;
                    ensure!(
                        stored <= self.limit && stored <= (n + BACKUP_OVERHEAD) as u64,
                        "{INVALID}"
                    );
                    if used + stored > self.limit {
                        drop(volume.take());
                        catalog.flush(transport, tmp.path(), used, &mut counts, report)?;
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
                    entry.blocks.push(Block {
                        stored: stored as u32,
                        hash: blake3::hash(data).to_hex().to_string(),
                    });
                    used += stored;
                    left -= n as u64;
                    counts.bytes += n as u64;
                    if counts.bytes % (32 * 1024 * 1024) < n as u64 {
                        counts.emit(report, "pack")?;
                    }
                }
                counts.files += 1;
            }
            catalog.entries.push(entry);
        }
        if volume.is_some() {
            drop(volume);
            catalog.flush(transport, tmp.path(), used, &mut counts, report)?;
        }
        // A changed selection or a lost/replaced key must not produce a
        // seemingly complete snapshot. Only the small catalog is re-opened.
        ensure!(self.scan(folder)?.token == token, "{CHANGED}");
        ensure!(catalog.validate()? == counts.bytes, "{INVALID}");
        let bytes = serde_json::to_vec(&catalog)?;
        ensure!(bytes.len() <= MAX_CATALOG, "{TOO_LARGE}");
        let data = codec.seal_catalog(&bytes)?;
        drop(bytes);
        checkpoint()?;
        if matches!(publication, key::Publication::Cloud { .. }) {
            counts.emit(report, "upload")?;
        }
        let caption = publication.confirm(transport, tmp.path(), self.chat, &data)?;
        let path = tmp.path().join(catalog.filename());
        fs::write(&path, &data).context(SPACE)?;
        checkpoint()?;
        counts.emit(report, "upload")?;
        let root = transport.send_catalog(&path, &caption).context(SEND)?;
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
    ) -> Result<()> {
        checkpoint()?;
        let name = self.next_name();
        let path = dir.join(&name);
        counts.emit(report, "upload")?;
        let sent = transport.send(&path).context(SEND)?;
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
