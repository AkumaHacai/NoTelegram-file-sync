//! The Cloud Files provider owns placeholders. Rust only touches normal files
//! in a private per-request directory under the profile or the restoration destination.
use super::{display, files, recovery, sync};
use crate::paths;
use anyhow::{Context, Result, ensure};
use serde_json::{Value, json};
use std::collections::{BTreeMap, HashMap};
use std::fs::File;
use std::io::{Read, Seek, Write};
use std::path::{Path, PathBuf};
use tempfile::TempDir;
use tfs_telegram::{Desktop, DriveFile, DrivePage, Session};

#[cfg(test)]
mod tests;

const STALE: &str = "Версия файла изменилась. Обновите список.";
const CONFLICT: &str = "Обнаружена более новая версия или конфликт. Локальные изменения сохранены.";
const BAD_PATH: &str = "Неверный временный путь облачного файла.";
const CHANGED: &str = "Файл изменился. Перед повтором проверьте историю версий.";
const FRESH: &str =
    "Не удалось проверить загрузку из Telegram. Обновите подключение и повторите попытку.";
const PREFIX: &str = "#TFSVersion1_";
const MAX_TRANSFERS: usize = 8;

pub(super) trait Drive {
    fn account(&self) -> i64;
    fn chat(&self) -> i64;
    fn page(&mut self, before: Option<i64>, query: &str) -> Result<DrivePage>;
    fn recent(&mut self) -> Result<Vec<DriveFile>>;
    fn info(&mut self, id: i64) -> Result<DriveFile>;
    fn fetch(&mut self, file: &DriveFile, path: &Path, fresh: bool) -> Result<blake3::Hash>;
    fn send(
        &mut self,
        path: &Path,
        caption: &str,
        checkpoint: &mut dyn FnMut() -> Result<()>,
    ) -> Result<DriveFile>;
}

impl Drive for Session {
    fn account(&self) -> i64 {
        self.user_id()
    }
    fn chat(&self) -> i64 {
        self.drive_target_id()
    }
    fn page(&mut self, before: Option<i64>, query: &str) -> Result<DrivePage> {
        self.drive_catalog(before, query, true)
    }
    fn recent(&mut self) -> Result<Vec<DriveFile>> {
        self.drive_recent()
    }
    fn info(&mut self, id: i64) -> Result<DriveFile> {
        self.drive_info(id)
    }
    fn fetch(&mut self, file: &DriveFile, path: &Path, fresh: bool) -> Result<blake3::Hash> {
        if fresh {
            self.drive_download_fresh(file, path)
        } else {
            self.drive_download_for_read(file, path)
        }
    }
    fn send(
        &mut self,
        path: &Path,
        caption: &str,
        checkpoint: &mut dyn FnMut() -> Result<()>,
    ) -> Result<DriveFile> {
        self.drive_send_sync(path, caption, checkpoint)
    }
}

pub(super) struct Revision {
    pub(super) root: i64,
    pub(super) parent: i64,
    pub(super) previous: Option<blake3::Hash>,
    digest: Option<blake3::Hash>,
}

pub(super) fn revision(file: &DriveFile, chat: i64) -> Option<Revision> {
    if !file.mine {
        return None;
    }
    parse_revision(file, chat)
}

fn parse_revision(file: &DriveFile, chat: i64) -> Option<Revision> {
    if file.chat_id != chat
        || file.id <= 0
        || file.size == 0 && !file.unique_id.starts_with("tfsjoin1:")
        || file.unique_id.is_empty()
        || file.unique_id.len() > 512
        || !sync::Rules::history_path(&file.name)
    {
        return None;
    }
    let Some(meta) = file.caption.strip_prefix(PREFIX) else {
        return Some(Revision {
            root: file.id,
            parent: 0,
            previous: None,
            digest: None,
        });
    };
    let header = if let Some((header, _)) = meta.split_once('\n') {
        sync::recovery_path(file)?;
        header
    } else {
        meta
    };
    let mut fields = header.split(' ');
    let root = fields.next()?.parse().ok()?;
    let parent = fields.next()?.parse().ok()?;
    let previous = blake3::Hash::from_hex(fields.next()?).ok()?;
    let digest = blake3::Hash::from_hex(fields.next()?).ok()?;
    (root > 0 && root <= parent && parent < file.id && fields.next().is_none()).then_some(
        Revision {
            root,
            parent,
            previous: Some(previous),
            digest: Some(digest),
        },
    )
}

fn metadata(file: &DriveFile, rev: &Revision) -> Value {
    let mut value = display(file);
    value["version"] = json!(file.unique_id);
    value["root"] = json!(rev.root);
    value["parent"] = json!(rev.parent);
    value["digest"] = json!(rev.digest.map(|h| h.to_string()).unwrap_or_default());
    value
}

pub(super) fn catalog_entry(file: &DriveFile, chat: i64) -> Value {
    match revision(file, chat) {
        Some(rev) => metadata(file, &rev),
        None => display(file),
    }
}

pub(super) fn version_digest(file: &DriveFile, chat: i64) -> Option<blake3::Hash> {
    revision(file, chat)?.digest
}

pub(super) fn declared(file: &DriveFile, rev: &Revision) -> Option<blake3::Hash> {
    rev.digest.or_else(|| {
        sync::tree_path(file)?;
        blake3::Hash::from_hex(file.caption.strip_prefix("#TFS1 ")?.split_once('\n')?.0).ok()
    })
}

// A replaced attempt can arrive with a later ID than the approved one. Keep it
// in the history, but never offer its older bytes as the current version.
pub(super) fn visible(drive: &impl Drive, profile: &Path, file: &DriveFile) -> bool {
    let Some(rev) = revision(file, drive.chat()) else {
        return true;
    };
    let head = head_path(profile, drive, rev.root);
    let Ok(resent) = Resent::load(&head) else {
        // A locked or damaged retry record affects only this series. Never
        // substitute the original or a late retry for the confirmed version.
        return Head::load(&head).is_ok_and(|saved| saved.id == file.id && saved.intent.is_none());
    };
    if !resent.covers(drive, file) {
        return true;
    }
    // Identical bytes share a fingerprint. The confirmed copy stays visible,
    // and so does an attempt that is still waiting for its own receipt.
    let attempt = upload_fingerprint(drive, &file.name, &file.caption);
    Head::load(&head).is_ok_and(|saved| saved.id == file.id || saved.intent == Some(attempt))
}

pub(super) fn list(drive: &mut impl Drive, profile: &Path, before: Option<i64>) -> Result<Value> {
    let profile = paths::resolve(profile)?;
    let page = drive.page(before, "")?;
    let mut documents = BTreeMap::new();
    for file in page.files {
        if !restricted(&file)
            && let Some(rev) = revision(&file, drive.chat())
            && visible(drive, &profile, &file)
        {
            documents.insert(file.id, metadata(&file, &rev));
        }
    }
    if before.is_none() {
        // Include confirmed uploads while full-text indexing catches up. The
        // cursor remains the server cursor for the original document search.
        let latest = documents.last_key_value().map_or(0, |(id, _)| *id);
        for file in drive.recent()? {
            if file.id > latest
                && !restricted(&file)
                && let Some(rev) = revision(&file, drive.chat())
                && visible(drive, &profile, &file)
            {
                documents.insert(file.id, metadata(&file, &rev));
            }
        }
    }
    let files: Vec<_> = documents.into_values().rev().collect();
    Ok(json!({"ok":true,"files":files,"next":page.next}))
}

fn checked(drive: &mut impl Drive, id: i64, version: &str) -> Result<(DriveFile, Revision)> {
    ensure!(
        id > 0 && !version.is_empty() && version.len() <= 512,
        "{STALE}"
    );
    let file = drive.info(id)?;
    ensure!(file.id == id && file.unique_id == version, "{STALE}");
    let rev = revision(&file, drive.chat()).context(STALE)?;
    Ok((file, rev))
}

// Ordinary sync has always addressed a document by its full tagged path.
// Standalone uploads with the same basename are independent roots.
fn versions(
    drive: &mut impl Drive,
    file: &DriveFile,
    rev: &Revision,
) -> Result<BTreeMap<i64, DriveFile>> {
    let chat = drive.chat();
    let root = if rev.root == file.id {
        file.clone()
    } else {
        drive.info(rev.root)?
    };
    ensure!(
        root.id == rev.root
            && root.name == file.name
            && revision(&root, chat).is_some_and(|r| r.parent == 0),
        "{STALE}"
    );
    let tree = sync::tree_path(&root);
    ensure!(
        sync::tree_path(file).is_none_or(|p| Some(p) == tree),
        "{STALE}"
    );
    let mut files = BTreeMap::from([(root.id, root.clone()), (file.id, file.clone())]);
    let query = if tree.is_some() {
        String::new()
    } else {
        format!("{PREFIX}{}", rev.root)
    };
    let mut before = None;
    for _ in 0..10_000 {
        tfs_telegram::transfer::check()?;
        let mut page = drive.page(before, &query)?;
        if before.is_none() {
            page.files.extend(drive.recent()?);
        }
        for item in page.files {
            if item.name != file.name {
                continue;
            }
            let Some(other) = revision(&item, chat) else {
                continue;
            };
            if other.root != rev.root && (tree.is_none() || sync::tree_path(&item) != tree) {
                continue;
            }
            if sync::tree_path(&item).is_some_and(|p| Some(p) != tree) {
                continue;
            }
            ensure!(
                files.get(&item.id).is_none_or(|old| old == &item),
                "{STALE}"
            );
            files.insert(item.id, item);
            ensure!(files.len() <= 100_000, "Слишком много версий файла");
        }
        let Some(next) = page.next else {
            return Ok(files);
        };
        ensure!(
            next > 0 && before.is_none_or(|n| next < n),
            "Повтор страницы Telegram"
        );
        before = Some(next);
    }
    anyhow::bail!("Не удалось проверить всю историю файла")
}

pub(super) fn history(drive: &mut impl Drive, id: i64, version: &str) -> Result<Value> {
    let (file, rev) = checked(drive, id, version)?;
    let files: Vec<_> = versions(drive, &file, &rev)?
        .into_values()
        .rev()
        .map(|item| catalog_entry(&item, drive.chat()))
        .collect();
    Ok(json!({"ok":true,"files":files}))
}

#[derive(Debug)]
pub(super) enum Restore {
    Published(DriveFile),
    Unconfirmed(String),
}

pub(super) fn restore_version(
    drive: &mut impl Drive,
    profile: &Path,
    head: (i64, &str),
    source: (i64, &str),
    folder: Option<&Path>,
    allow_restricted: bool,
    resend: Option<&str>,
) -> Result<Restore> {
    let (current, rev) = checked(drive, head.0, head.1)?;
    let (old, prior) = checked(drive, source.0, source.1)?;
    ensure!(
        allow_restricted || !restricted(&old) && !restricted(&current),
        "{STALE}"
    );
    ensure!(
        old.id < current.id
            && old.name == current.name
            && (prior.root == rev.root
                || sync::tree_path(&old).is_some_and(|p| Some(p) == sync::tree_path(&current))),
        "{STALE}"
    );
    let mut workspace = Workspace::default();
    tfs_agent::check_space(profile, old.size.saturating_mul(3))?;
    let (stage, lease) = workspace.allocate(profile, current.clone(), true)?;
    let hash = drive.fetch(&old, &stage, true).context(FRESH)?;
    ensure!(
        declared(&old, &prior).is_none_or(|h| h == hash) && drive.info(old.id)? == old,
        "{FRESH}"
    );
    ensure!(
        declared(&current, &rev) != Some(hash),
        "Эта версия уже совпадает с текущей."
    );
    files::downloaded(&stage, old.size)?;
    let guard = files::checked_source(&stage)?;
    workspace.leases.insert(stage.clone(), lease);
    let account = drive.account();
    let publish = || -> Result<Restore> {
        let history = versions(drive, &current, &rev)?;
        ensure!(history.get(&old.id) == Some(&old), "{CONFLICT}");
        let resent = Resent::load(&head_path(&paths::resolve(profile)?, drive, rev.root))?;
        let latest = history
            .values()
            .rev()
            .find(|f| f.id == current.id || !resent.covers(drive, f))
            .context(CONFLICT)?
            .id;
        // A lost response can leave our own receipt at the tip. Only submit
        // can reconcile it against the durable intent and verified bytes.
        // Once a newer message was seen, never authorize another send.
        if latest != current.id {
            let saved = Head::load(&head_path(&paths::resolve(profile)?, drive, rev.root))?;
            ensure!(
                saved.id == current.id && saved.intent.is_some(),
                "{CONFLICT}"
            );
        }
        for item in [&old, &current] {
            let mut cursor = item;
            while let Some(previous) = revision(cursor, drive.chat()).filter(|r| r.parent != 0) {
                cursor = history.get(&previous.parent).context(CONFLICT)?;
                ensure!(
                    revision(cursor, drive.chat()).is_some_and(|r| r.root == previous.root)
                        && previous.previous == Some(blake3::hash(cursor.unique_id.as_bytes())),
                    "{CONFLICT}"
                );
            }
        }
        tfs_telegram::transfer::check()?;
        let consent = if latest == current.id { resend } else { None };
        let (response, sent) = workspace.submit(drive, profile, head.0, head.1, &stage, consent)?;
        ensure!(response["earlier"] != true, "{CONFLICT}");
        if let Some(ticket) = response["unconfirmed"].as_str() {
            ensure!(latest == current.id, "{CONFLICT}");
            return Ok(Restore::Unconfirmed(ticket.to_owned()));
        }
        let sent = sent.context(CHANGED)?;
        ensure!(latest == current.id || latest == sent.id, "{CONFLICT}");
        // TDLib may still point to the upload source. Release it before
        // requesting an independent read-back from Telegram.
        drop(guard);
        workspace.release(&stage)?;
        let (verify, _lease) = workspace.allocate(profile, sent.clone(), false)?;
        ensure!(
            drive.fetch(&sent, &verify, true).context(CHANGED)? == hash
                && drive.info(sent.id)? == sent,
            "{CHANGED}"
        );
        Ok(Restore::Published(sent))
    };
    sync::restore_version(folder, profile, account, &current, &stage, hash, publish)
}

pub(super) fn download(session: &mut Session, file: &DriveFile, path: &Path) -> Result<()> {
    if let Some(expected) =
        revision(file, session.drive_target_id()).and_then(|r| declared(file, &r))
    {
        ensure!(
            session.drive_download_for_read(file, path)? == expected,
            "{FRESH}"
        );
        Ok(())
    } else {
        session.drive_download(file, path)
    }
}

// Each confirmed upload records a high-water mark scoped to account/chat/root.
// No filename, local content or Telegram credentials go into this record.
fn head_path(profile: &Path, drive: &impl Drive, root: i64) -> PathBuf {
    let identity = format!("{}/{}/{root}", drive.account(), drive.chat());
    profile.join(format!("cloud-{}.head", blake3::hash(identity.as_bytes())))
}

// An eight-byte record is a confirmed high-water mark, including old clients.
// Before sending the logical document, also store a fingerprint of its exact
// parent, version, path and contents. An unknown result must survive a restart.
#[derive(Default, PartialEq)]
struct Head {
    id: i64,
    intent: Option<blake3::Hash>,
}

impl Head {
    fn load(path: &Path) -> Result<Self> {
        if !path.try_exists()? {
            return Ok(Self::default());
        }
        let mut file = files::guard(path)?;
        ensure!(
            single_link(&file)? && paths::resolve(path)? == path,
            "{CONFLICT}"
        );
        let mut id = [0; 8];
        file.read_exact(&mut id)?;
        let id = i64::from_le_bytes(id);
        ensure!(id > 0, "{CONFLICT}");
        let intent = match file.metadata()?.len() {
            8 => None,
            40 => {
                let mut fingerprint = [0; 32];
                file.read_exact(&mut fingerprint)?;
                Some(blake3::Hash::from(fingerprint))
            }
            _ => anyhow::bail!("{CONFLICT}"),
        };
        Ok(Self { id, intent })
    }

    fn save(&self, path: &Path) -> Result<()> {
        let mut tmp = tempfile::NamedTempFile::new_in(path.parent().context(BAD_PATH)?)?;
        tmp.write_all(&self.id.to_le_bytes())?;
        if let Some(intent) = self.intent {
            tmp.write_all(intent.as_bytes())?;
        }
        tmp.as_file().sync_all()?;
        tmp.persist(path).context(CHANGED)?;
        Ok(())
    }
}

// Attempts replaced after the user approved another send. Any of them can
// still arrive. Such a document is our own older version, not a conflict. This
// is a separate file because earlier releases reject an unknown head length.
#[derive(Default)]
struct Resent(Vec<blake3::Hash>);

impl Resent {
    fn path(head: &Path) -> PathBuf {
        head.with_extension("resent")
    }

    fn load(head: &Path) -> Result<Self> {
        let path = Self::path(head);
        if !path.try_exists()? {
            return Ok(Self::default());
        }
        let mut file = files::guard(&path)?;
        let size = file.metadata()?.len();
        ensure!(
            single_link(&file)?
                && paths::resolve(&path)? == path
                && size > 0
                && size.is_multiple_of(32)
                && size <= 1024 * 1024,
            "{CONFLICT}"
        );
        let mut bytes = Vec::new();
        file.read_to_end(&mut bytes)?;
        ensure!(bytes.len() as u64 == size, "{CONFLICT}");
        let mut hashes = Vec::new();
        for chunk in bytes.chunks_exact(32) {
            hashes.push(blake3::Hash::from(<[u8; 32]>::try_from(chunk)?));
        }
        Ok(Self(hashes))
    }

    // Commit before the new attempt can reach Telegram.
    fn add(&mut self, head: &Path, attempt: blake3::Hash) -> Result<()> {
        if self.0.contains(&attempt) {
            return Ok(());
        }
        self.0.push(attempt);
        let mut tmp = tempfile::NamedTempFile::new_in(head.parent().context(BAD_PATH)?)?;
        for hash in &self.0 {
            tmp.write_all(hash.as_bytes())?;
        }
        tmp.as_file().sync_all()?;
        tmp.persist(Self::path(head)).context(CHANGED)?;
        Ok(())
    }

    fn covers(&self, drive: &impl Drive, file: &DriveFile) -> bool {
        if self.0.is_empty() {
            return false;
        }
        let attempt = upload_fingerprint(drive, &file.name, &file.caption);
        self.0.contains(&attempt)
    }
}

// A local edit can revert to the old bytes while a previous upload is
// unacknowledged. Do not mark the placeholder clean until it has reconciled.
pub(super) fn pending(drive: &impl Drive, profile: &Path, root: i64, id: i64) -> Result<bool> {
    ensure!(root > 0 && id >= root, "{STALE}");
    let path = head_path(&paths::resolve(profile)?, drive, root);
    Resent::load(&path)?;
    let head = Head::load(&path)?;
    Ok(head.intent.is_some() || head.id > id)
}

fn check_head(
    drive: &mut impl Drive,
    file: &DriveFile,
    rev: &Revision,
    resent: &Resent,
) -> Result<()> {
    if let Some(hash) = rev.previous {
        let previous = drive.info(rev.parent)?;
        let prior = revision(&previous, drive.chat()).context(CONFLICT)?;
        ensure!(
            prior.root == rev.root
                && previous.id == rev.parent
                && previous.name == file.name
                && hash == blake3::hash(previous.unique_id.as_bytes()),
            "{CONFLICT}"
        );
    }
    let tree = sync::tree_path(file);
    let assert_compatible = |candidate: &DriveFile, chat| -> Result<()> {
        // A broken or foreign receipt for this series is a conflict, not
        // evidence that the earlier send failed.
        if candidate.id > file.id
            && candidate.name == file.name
            && candidate
                .caption
                .strip_prefix(PREFIX)
                .and_then(|s| s.split_once(' '))
                .is_some_and(|(root, _)| root.parse::<i64>() == Ok(rev.root))
        {
            ensure!(revision(candidate, chat).is_some(), "{CONFLICT}");
        }
        if let Some(other) = revision(candidate, chat) {
            if other.root != rev.root {
                ensure!(
                    candidate.id <= file.id || tree.is_none() || sync::tree_path(candidate) != tree,
                    "{CONFLICT}"
                );
                return Ok(());
            }
            ensure!(
                candidate.id <= file.id && (candidate.id == file.id || other.parent != rev.parent),
                "{CONFLICT}"
            );
        }
        Ok(())
    };
    // Ordinary folder sync starts a new message root on each edit. A search
    // by root alone misses those revisions of the same path.
    let query = if tree.is_some() {
        String::new()
    } else {
        format!("{PREFIX}{}", rev.root)
    };
    let floor = if tree.is_some() {
        file.id
    } else {
        rev.parent.max(rev.root)
    };
    let mut cursor = None;
    for _ in 0..10_000 {
        tfs_telegram::transfer::check()?;
        let page = drive.page(cursor, &query)?;
        for candidate in page.files {
            if !resent.covers(drive, &candidate) {
                assert_compatible(&candidate, drive.chat())?;
            }
        }
        ensure!(
            page.next
                .is_none_or(|id| id > 0 && cursor.is_none_or(|old| id < old)),
            "{CONFLICT}"
        );
        cursor = page.next;
        if cursor.is_none_or(|id| id < floor) {
            break;
        }
    }
    ensure!(cursor.is_none_or(|id| id < floor), "{CONFLICT}");
    for candidate in drive.recent()? {
        if !resent.covers(drive, &candidate) {
            assert_compatible(&candidate, drive.chat())?;
        }
    }
    ensure!(drive.info(file.id)? == *file, "{STALE}");
    Ok(())
}

fn upload_fingerprint(drive: &impl Drive, name: &str, caption: &str) -> blake3::Hash {
    let mut fingerprint = blake3::Hasher::new();
    fingerprint.update(&drive.account().to_le_bytes());
    fingerprint.update(&drive.chat().to_le_bytes());
    fingerprint.update(name.as_bytes());
    fingerprint.update(b"\0");
    fingerprint.update(caption.as_bytes());
    fingerprint.finalize()
}

fn resend_ticket(pending: blake3::Hash, staged: blake3::Hash) -> String {
    let mut hash = blake3::Hasher::new();
    hash.update(b"NoTFS cloud retry\0");
    hash.update(pending.as_bytes());
    hash.update(staged.as_bytes());
    hash.finalize().to_string()
}

struct Lease {
    // Drop directory pin before cleanup. Only this process creates the folder.
    _pin: File,
    folder: TempDir,
    file: DriveFile,
    writable: bool,
}

#[derive(Default)]
pub(super) struct Workspace {
    leases: HashMap<PathBuf, Lease>,
}

impl Workspace {
    fn allocate(
        &self,
        profile: &Path,
        file: DriveFile,
        writable: bool,
    ) -> Result<(PathBuf, Lease)> {
        ensure!(
            self.leases.len() < MAX_TRANSFERS,
            "Слишком много временных файлов. Завершите текущую операцию."
        );
        files::validate_name(&file.name)?;
        let profile = paths::resolve(profile)?;
        let folder = tempfile::Builder::new()
            .prefix("cloud-")
            .tempdir_in(&profile)?;
        let pin = sync::pin(folder.path())?;
        let path = folder.path().join(&file.name);
        ensure!(
            folder.path().parent() == Some(&profile)
                && paths::resolve(&path)? == path
                && !path.try_exists()?,
            "{BAD_PATH}"
        );
        let text = path.to_str().context(BAD_PATH)?;
        let public = PathBuf::from(text.strip_prefix(r"\\?\").unwrap_or(text));
        ensure!(paths::resolve(&public)? == path, "{BAD_PATH}");
        Ok((
            public,
            Lease {
                _pin: pin,
                folder,
                file,
                writable,
            },
        ))
    }

    pub(super) fn get(
        &mut self,
        drive: &mut impl Drive,
        profile: &Path,
        id: i64,
        version: &str,
        fresh: bool,
    ) -> Result<Value> {
        let (file, rev) = checked(drive, id, version)?;
        ensure!(sync::allowed(&file.name), "{STALE}");
        tfs_agent::check_space(profile, file.size.saturating_mul(2))?;
        let (path, lease) = self.allocate(profile, file, false)?;
        let digest = drive.fetch(&lease.file, &path, fresh).context(FRESH)?;
        ensure!(
            declared(&lease.file, &rev).is_none_or(|expected| expected == digest),
            "{FRESH}"
        );
        files::downloaded(&path, lease.file.size)?;
        ensure!(drive.info(id)? == lease.file, "{STALE}");
        let result = json!({"ok":true,"path":path,"file":metadata(&lease.file,&rev),"digest":digest.to_string()});
        self.leases.insert(path, lease);
        Ok(result)
    }

    pub(super) fn recover(
        &mut self,
        desktop: &mut Desktop,
        dest: &recovery::Destination,
        (chat, author): (i64, i64),
        id: i64,
        token: &str,
        allow_restricted: bool,
    ) -> Result<Value> {
        // Only retain a lease after TDLib closed its files and cache cleanup
        // succeeded. Otherwise the desktop will never receive a release token.
        let (path, lease) = dest.cached(desktop, |session, _| {
            let file = session.restore_info(chat, author, id)?;
            let item = recovery_item(&file, author, allow_restricted).context(STALE)?;
            ensure!(item["token"] == token, "{STALE}");
            tfs_agent::check_space(dest.root(), file.size.saturating_mul(2))?;
            let (path, lease) = self.allocate(dest.root(), file, false)?;
            let digest = session.restore_read(author, &lease.file, &path)?;
            ensure!(
                item["digest"] == digest.to_string()
                    && session.restore_info(chat, author, id)? == lease.file,
                "{FRESH}"
            );
            files::downloaded(&path, lease.file.size)?;
            Ok((path, lease))
        })?;
        let response = json!({"ok":true,"path":path,"token":token});
        self.leases.insert(path, lease);
        Ok(response)
    }

    pub(super) fn stage(
        &mut self,
        drive: &mut impl Drive,
        profile: &Path,
        id: i64,
        version: &str,
    ) -> Result<Value> {
        let (file, _) = checked(drive, id, version)?;
        ensure!(sync::allowed(&file.name) && !restricted(&file), "{STALE}");
        let (path, lease) = self.allocate(profile, file, true)?;
        let result = json!({"ok":true,"path":path});
        self.leases.insert(path, lease);
        Ok(result)
    }

    #[cfg(test)]
    fn put(
        &mut self,
        drive: &mut impl Drive,
        profile: &Path,
        id: i64,
        version: &str,
        path: &Path,
    ) -> Result<(Value, DriveFile)> {
        let (response, sent) = self.submit(drive, profile, id, version, path, None)?;
        ensure!(response["earlier"] != true, "{CONFLICT}");
        Ok((response, sent.context(CHANGED)?))
    }

    pub(super) fn submit(
        &mut self,
        drive: &mut impl Drive,
        profile: &Path,
        id: i64,
        version: &str,
        path: &Path,
        resend: Option<&str>,
    ) -> Result<(Value, Option<DriveFile>)> {
        let lease = self.leases.get(path).context(BAD_PATH)?;
        ensure!(
            lease.writable
                && lease.folder.path().parent() == Some(paths::resolve(profile)?.as_path())
                && paths::resolve(path)? == lease.folder.path().join(&lease.file.name),
            "{BAD_PATH}"
        );
        let (file, rev) = checked(drive, id, version)?;
        ensure!(file == lease.file, "{STALE}");
        let mut reader = files::checked_source(path)?;
        ensure!(single_link(&reader)?, "{BAD_PATH}");
        reader.rewind()?;
        let mut digest = blake3::Hasher::new();
        tfs_telegram::transfer::copy(&reader, &mut digest)?;
        let digest = digest.finalize();
        let head = head_path(
            lease.folder.path().parent().context(BAD_PATH)?,
            drive,
            rev.root,
        );
        let previous = blake3::hash(version.as_bytes());
        let caption_for = |hash: blake3::Hash| {
            let mut caption = format!("{PREFIX}{} {id} {previous} {hash}", rev.root);
            if let Some(tree) = sync::tree_path(&file) {
                caption.push('\n');
                caption.push_str(tree);
            }
            caption
        };
        let caption = caption_for(digest);
        // The command loop holds SessionDir's exclusive profile lock and
        // processes one request at a time, including restore_version. A
        // second create-new marker can outlive a power loss and block every
        // folder. Leave any legacy marker alone.
        let mut saved = Head::load(&head)?;
        let mut resent = Resent::load(&head)?;
        if let Some(pending) = saved.intent
            && saved.id < id
        {
            // The desktop stored the recovered base and is submitting the
            // next edit. Do not clear the old intent for an unrelated parent.
            ensure!(
                saved.id == rev.parent
                    && pending == upload_fingerprint(drive, &file.name, &file.caption),
                "{CONFLICT}"
            );
            check_head(drive, &file, &rev, &resent)?;
            let expected = rev.digest.context(CONFLICT)?;
            let (verify, _lease) = self.allocate(profile, file.clone(), false)?;
            ensure!(
                drive.fetch(&file, &verify, true).context(FRESH)? == expected
                    && verify.metadata()?.len() == file.size
                    && drive.info(id)? == file,
                "{FRESH}"
            );
            ensure!(Head::load(&head)? == saved, "{CONFLICT}");
            saved = Head { id, intent: None };
            saved.save(&head)?;
        }
        let current = upload_fingerprint(drive, &file.name, &caption);
        let intent = Head {
            id,
            intent: Some(current),
        };
        let size = reader.metadata()?.len();
        let mut retrying = false;
        if saved.intent.is_some() || saved.id > id {
            self.leases.get_mut(path).context(BAD_PATH)?.writable = false;
            ensure!(saved.intent.is_none() || saved.id == id, "{CONFLICT}");
            let history = versions(drive, &file, &rev)?;
            let later: Vec<_> = history
                .range((std::ops::Bound::Excluded(id), std::ops::Bound::Unbounded))
                .map(|(_, found)| found)
                .collect();
            // An approved retry of the same bytes has the same fingerprint as
            // the first attempt. Either one proves delivery, so use the latest.
            let receipt = later.iter().rev().find(|found| match saved.intent {
                Some(pending) => pending == upload_fingerprint(drive, &found.name, &found.caption),
                None => found.id == saved.id,
            });
            let receipt = receipt.map(|found| found.id);
            let mut candidates = later
                .into_iter()
                .filter(|found| Some(found.id) == receipt || !resent.covers(drive, found))
                .collect::<Vec<_>>()
                .into_iter();
            if let Some(found) = candidates.next() {
                // A later local edit has a different caption. Match the receipt to
                // the persisted attempt, never to the most recent local bytes.
                let candidate = revision(found, drive.chat()).context(CONFLICT)?;
                let received = candidate.digest.context(CONFLICT)?;
                let fingerprint = upload_fingerprint(drive, &found.name, &found.caption);
                ensure!(
                    candidates.next().is_none()
                        && found.name == file.name
                        && candidate.parent == id
                        && candidate.root == rev.root
                        && candidate.previous == Some(previous)
                        && sync::tree_path(found) == sync::tree_path(&file)
                        && match saved.intent {
                            Some(pending) => pending == fingerprint,
                            // Telegram confirmed this exact message before the
                            // desktop could update its placeholder. The user may
                            // already have saved newer bytes at the same path.
                            None => found.id == saved.id && found.caption == caption_for(received),
                        },
                    "{CONFLICT}"
                );
                let earlier = received != digest;
                ensure!(
                    earlier || (found.caption == caption && found.size == size),
                    "{CONFLICT}"
                );
                check_head(drive, found, &candidate, &resent)?;
                let (verify, _lease) = self.allocate(profile, found.clone(), false)?;
                ensure!(
                    drive.fetch(found, &verify, true).context(FRESH)? == received
                        && verify.metadata()?.len() == found.size
                        && drive.info(found.id)? == *found,
                    "{FRESH}"
                );
                check_head(drive, found, &candidate, &resent)?;
                ensure!(Head::load(&head)? == saved, "{CONFLICT}");
                // Keep proof of the first write until the desktop has advanced
                // its placeholder. A crash or failed read-back can replay it.
                if !earlier {
                    Head {
                        id: found.id,
                        intent: None,
                    }
                    .save(&head)?;
                }
                let response = json!({"ok":true,"file":metadata(found,&candidate),
                    "digest":received.to_string(),"earlier":earlier});
                return Ok((response, Some(found.clone())));
            }
            // Search results can lag delivery. Absence is not permission to
            // post again. Recheck both the saved intent and the new contents
            // when the user explicitly confirms this exact retry.
            let pending = saved.intent.context(CHANGED)?;
            check_head(drive, &file, &rev, &resent)?;
            let ticket = resend_ticket(pending, current);
            if resend.is_none() {
                return Ok((json!({"ok":true,"unconfirmed":ticket}), None));
            }
            ensure!(resend == Some(ticket.as_str()), "{CHANGED}");
            resent.add(&head, pending)?;
            retrying = true;
        } else {
            ensure!(resend.is_none(), "{CHANGED}");
            check_head(drive, &file, &rev, &resent)?;
            self.leases.get_mut(path).context(BAD_PATH)?.writable = false;
        }
        let mut marked = false;
        let result = drive.send(path, &caption, &mut || {
            ensure!(!marked && Head::load(&head)? == saved, "{CONFLICT}");
            intent.save(&head)?;
            marked = true;
            Ok(())
        });
        if marked
            && let Err(error) = &result
            && tfs_telegram::SyncStop::refused_submission(error)
        {
            // Refusal of the retry says nothing about the initial attempt.
            ensure!(Head::load(&head)? == intent, "{CONFLICT}");
            if retrying {
                saved.save(&head)?;
            } else {
                Head { id, intent: None }.save(&head)?;
            }
        }
        let sent = result.context(CHANGED)?;
        let updated = revision(&sent, drive.chat()).context(CHANGED)?;
        ensure!(
            sent.caption == caption
                && sent.name == file.name
                && sent.size == size
                && sent.id > id
                && updated.parent == id
                && updated.root == rev.root,
            "{CHANGED}"
        );
        Head {
            id: sent.id,
            intent: None,
        }
        .save(&head)?;
        // A second device can publish between the preflight and acknowledgement.
        // The local head above prevents an automatic resend after an ambiguous reply.
        let tree = sync::tree_path(&file);
        for item in drive.recent().context(CHANGED)? {
            if item.id > id
                && item.id != sent.id
                && !resent.covers(drive, &item)
                && let Some(other) = revision(&item, drive.chat())
            {
                ensure!(
                    other.root != rev.root && (tree.is_none() || sync::tree_path(&item) != tree),
                    "{CONFLICT}"
                );
            }
        }
        let response =
            json!({"ok":true,"file":metadata(&sent,&updated),"digest":digest.to_string()});
        Ok((response, Some(sent)))
    }

    pub(super) fn release(&mut self, path: &Path) -> Result<Value> {
        let Lease { _pin, folder, .. } = self.leases.remove(path).context(BAD_PATH)?;
        drop(_pin);
        folder.close().context(BAD_PATH)?;
        Ok(json!({"ok":true}))
    }
}

#[cfg(windows)]
pub(super) fn single_link(file: &File) -> Result<bool> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::{
        BY_HANDLE_FILE_INFORMATION, GetFileInformationByHandle,
    };
    let mut info = BY_HANDLE_FILE_INFORMATION::default();
    // SAFETY: the source remains open and the output structure is writable.
    if unsafe { GetFileInformationByHandle(file.as_raw_handle(), &mut info) } == 0 {
        return Err(std::io::Error::last_os_error().into());
    }
    Ok(info.nNumberOfLinks == 1)
}

#[cfg(unix)]
pub(super) fn single_link(file: &File) -> Result<bool> {
    use std::os::unix::fs::MetadataExt;
    Ok(file.metadata()?.nlink() == 1)
}

pub(super) fn restricted(file: &DriveFile) -> bool {
    restricted_path(sync::recovery_path(file).unwrap_or(&file.name))
}

pub(super) fn restricted_path(path: &str) -> bool {
    path.split('/').any(|part| {
        part.starts_with('.')
            || sync::project_secret(part)
            || part.eq_ignore_ascii_case("_netrc")
            || part.eq_ignore_ascii_case("gcloud")
            || part.rsplit_once('.').is_some_and(|(_, ext)| {
                let lower = ext.to_ascii_lowercase();
                sync::script_extension(&lower)
                    || matches!(
                        lower.as_str(),
                        "exe"
                            | "env"
                            | "com"
                            | "scr"
                            | "dll"
                            | "msi"
                            | "msc"
                            | "msix"
                            | "appinstaller"
                            | "gadget"
                            | "application"
                            | "chm"
                            | "scf"
                            | "hta"
                            | "reg"
                            | "library-ms"
                            | "search-ms"
                            | "website"
                            | "pif"
                            | "cpl"
                            | "lnk"
                            | "url"
                            | "appx"
                            | "appxbundle"
                            | "msixbundle"
                            | "msp"
                            | "mst"
                            | "wsc"
                            | "xll"
                            | "settingcontent-ms"
                            | "searchconnector-ms"
                            | "diagcab"
                    )
            })
    })
}

// Separate from the normal catalog: a shared original never grants ownership.
// Commit to the exact author, chat, revision and complete caption at discovery.
pub(super) fn recovery_item(
    file: &DriveFile,
    author: i64,
    include_restricted: bool,
) -> Option<Value> {
    let rev = parse_revision(file, file.chat_id)?;
    let path = sync::recovery_path(file);
    if !include_restricted && restricted(file) {
        return None;
    }
    let digest = if let Some(digest) = rev.digest {
        digest
    } else {
        path?;
        let hash = file.caption.strip_prefix("#TFS1 ")?.split_once('\n')?.0;
        blake3::Hash::from_hex(hash).ok()?
    };
    let token = blake3::hash(
        &serde_json::to_vec(&(
            file.chat_id,
            author,
            file.id,
            &file.unique_id,
            &file.caption,
            &file.name,
            file.size,
            file.date,
        ))
        .ok()?,
    );
    Some(
        json!({"author":author,"id":file.id,"name":file.name,"size":file.size,"date":file.date,
        "tree":path,"root":rev.root,"parent":rev.parent,"digest":digest.to_string(),"token":token.to_string()}),
    )
}
