//! Deletion is an explicit, two-step operation. The client can name a root,
//! never a message. The durable intent is written before the first batch and
//! only a new preview can resume it, even after an uncertain network reply.
use super::{cloud, sync};
use crate::paths;
use anyhow::{Context, Result, ensure};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::collections::{BTreeMap, BTreeSet};
use std::fs;
use std::io::Write;
use std::path::{Path, PathBuf};
use tfs_telegram::{DriveFile, RemovalHistory, Session, transfer};

#[cfg(test)]
mod tests;

const CHANGED: &str = "Состав папки изменился. Откройте удаление папки ещё раз.";
const INVALID: &str = "Не удалось проверить журнал удаления. Удаление остановлено.";
const PENDING: &str =
    "Удаление папки не завершено. Продолжите удаление или оставьте остальные сообщения.";
const PROOF: &str = "Не удалось проверить историю версий папки. Удаление остановлено.";
const JOURNAL_LIMIT: u64 = 32 * 1024 * 1024;
const BATCH: usize = 50;

trait Remote {
    fn history(&mut self, full: bool) -> Result<RemovalHistory>;
    fn check(&mut self, files: &[DriveFile]) -> Result<()>;
    fn delete(&mut self, files: &[DriveFile]) -> Result<()>;
    fn missing(&mut self, ids: &[i64]) -> Result<bool>;
}
impl Remote for Session {
    fn history(&mut self, full: bool) -> Result<RemovalHistory> {
        self.drive_removal_history(full)
    }
    fn check(&mut self, files: &[DriveFile]) -> Result<()> {
        self.drive_check_removal(files)
    }
    fn delete(&mut self, files: &[DriveFile]) -> Result<()> {
        self.drive_remove_batch(files)
    }
    fn missing(&mut self, ids: &[i64]) -> Result<bool> {
        Ok(self.drive_missing(ids)?.len() == ids.len())
    }
}

#[derive(Clone, Copy)]
struct Scope<'a> {
    profile: &'a Path,
    account: i64,
    chat: i64,
}

#[derive(Serialize, Deserialize, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
struct Intent {
    account: i64,
    chat: i64,
    root: String,
    documents: BTreeMap<i64, String>,
    chunks: BTreeMap<i64, String>,
}

fn stamp(file: &DriveFile) -> Result<String> {
    Ok(blake3::hash(&serde_json::to_vec(&(
        file.chat_id,
        file.id,
        &file.unique_id,
        &file.caption,
        &file.name,
        file.size,
        file.date,
    ))?)
    .to_string())
}

fn valid_root(root: &str) -> bool {
    !root.is_empty()
        && !root.contains(['/', '\\', ':'])
        && root.encode_utf16().count() <= 255
        && sync::allowed(root)
}

impl Scope<'_> {
    fn journal(&self) -> PathBuf {
        let hash = blake3::hash(format!("remove-v1/{}/{}", self.account, self.chat).as_bytes());
        self.profile.join(format!("remove-{hash}.json"))
    }

    fn pending(&self) -> Result<Option<Intent>> {
        let path = self.journal();
        if !path.try_exists()? {
            return Ok(None);
        }
        let meta = fs::symlink_metadata(&path)?;
        ensure!(
            meta.is_file()
                && !sync::unsafe_meta(&meta)
                && meta.len() <= JOURNAL_LIMIT
                && paths::resolve(&path)? == path,
            INVALID
        );
        let intent: Intent = serde_json::from_slice(&fs::read(path)?).context(INVALID)?;
        ensure!(
            intent.account == self.account
                && intent.chat == self.chat
                && valid_root(&intent.root)
                && !intent.documents.is_empty()
                && intent
                    .documents
                    .iter()
                    .chain(&intent.chunks)
                    .all(|(&id, hash)| id > 0 && blake3::Hash::from_hex(hash).is_ok())
                && intent
                    .documents
                    .keys()
                    .all(|id| !intent.chunks.contains_key(id)),
            INVALID
        );
        Ok(Some(intent))
    }

    fn start(&self, intent: &Intent) -> Result<()> {
        // A non-canonical path would fail the read-back and strand a journal.
        let path = self.journal();
        ensure!(paths::resolve(&path)? == path, INVALID);
        let data = serde_json::to_vec(intent)?;
        ensure!(data.len() as u64 <= JOURNAL_LIMIT, INVALID);
        let mut tmp = tempfile::NamedTempFile::new_in(self.profile)?;
        tmp.write_all(&data)?;
        tmp.as_file().sync_all()?;
        tmp.persist_noclobber(path).context(PENDING)?;
        Ok(())
    }

    fn finish(&self, intent: &Intent) -> Result<()> {
        ensure!(self.pending()?.as_ref() == Some(intent), INVALID);
        // Keep old local indexes for crash recovery but never let them mark a
        // new connection as up-to-date or cause a stale timer to send it again.
        let generation = blake3::hash(&serde_json::to_vec(intent)?).to_string();
        sync::retire(
            self.profile,
            self.account,
            self.chat,
            &intent.root,
            &generation,
        )?;
        fs::remove_file(self.journal())?;
        Ok(())
    }
}

pub(super) fn check_sync(profile: &Path, account: i64, chat: i64, root: &str) -> Result<()> {
    let scope = Scope {
        profile,
        account,
        chat,
    };
    ensure!(
        !scope
            .pending()?
            .is_some_and(|p| p.root.eq_ignore_ascii_case(root)
                || p.root.to_uppercase() == root.to_uppercase()),
        PENDING
    );
    Ok(())
}

// Resolve legacy pathless versions through a verified chain of originals.
// A cloud revision commits to its parent's Telegram unique ID, not its date.
fn paths_by_id(
    history: &RemovalHistory,
    chat: i64,
    selected: Option<&str>,
) -> Result<BTreeMap<i64, String>> {
    let mut verified = BTreeMap::<i64, (i64, String)>::new();
    for (&id, doc) in &history.documents {
        let file = &doc.logical;
        ensure!(
            doc.raw.mine
                && file.mine
                && file.id == id
                && doc.raw.id == id
                && doc.raw.chat_id == chat
                && file.chat_id == chat,
            CHANGED
        );
        let path = sync::tree_path(file);
        let Some(rev) = cloud::revision(file, chat) else {
            ensure!(!in_root(path, selected), PROOF);
            continue;
        };
        if rev.parent == 0 {
            if let Some(path) = path
                && cloud::declared(file, &rev).is_some()
            {
                verified.insert(id, (id, path.into()));
            } else {
                ensure!(!in_root(path, selected), PROOF);
            }
            continue;
        }
        let inherited = verified.get(&rev.root).map(|(_, s)| s.as_str());
        if let Some((root, source)) = verified.get(&rev.parent)
            && *root == rev.root
            && Some(source.as_str()) == inherited
            && path.is_none_or(|p| p == source)
            && let Some(parent) = history.documents.get(&rev.parent)
            && file.name == parent.logical.name
            && Some(blake3::hash(parent.logical.unique_id.as_bytes())) == rev.previous
        {
            verified.insert(id, (rev.root, source.clone()));
        } else {
            ensure!(
                !in_root(path, selected) && !in_root(inherited, selected),
                PROOF
            );
        }
    }
    Ok(verified
        .into_iter()
        .map(|(id, (_, path))| (id, path))
        .collect())
}

fn in_root(path: Option<&str>, selected: Option<&str>) -> bool {
    selected.is_some()
        && path
            .and_then(|path| path.split_once('/'))
            .map(|(label, _)| label)
            == selected
}

pub(super) fn folders(session: &mut Session, profile: &Path) -> Result<Value> {
    list(
        session,
        Scope {
            profile,
            account: session.user_id(),
            chat: session.drive_target_id(),
        },
    )
}

fn list(remote: &mut impl Remote, scope: Scope) -> Result<Value> {
    if let Some(intent) = scope.pending()? {
        return Ok(json!({"ok":true,"roots":[intent.root],"pending":true}));
    }
    let history = remote.history(false)?;
    let paths = paths_by_id(&history, scope.chat, None)?;
    let roots: BTreeSet<_> = paths
        .values()
        .filter_map(|s| s.split_once('/').map(|(name, _)| name))
        .filter(|n| valid_root(n))
        .collect();
    Ok(json!({"ok":true,"roots":roots,"pending":false}))
}

#[derive(Serialize)]
struct Example {
    path: String,
    versions: usize,
}

struct Plan {
    intent: Intent,
    resuming: bool,
    batches: Vec<Vec<DriveFile>>,
    chunks: Vec<DriveFile>,
    entries: usize,
    examples: Vec<Example>,
    bytes: u64,
    retained: usize,
}

impl Plan {
    fn versions(&self) -> usize {
        self.batches.iter().map(Vec::len).sum()
    }

    // Hold no filenames, individual paths or messages after a cancelled preview.
    fn snapshot(&self) -> Result<blake3::Hash> {
        let docs: Vec<_> = self.batches.iter().flatten().map(|file| file.id).collect();
        let parts: Vec<_> = self.chunks.iter().map(|file| file.id).collect();
        Ok(blake3::hash(&serde_json::to_vec(&(
            &self.intent,
            self.resuming,
            docs,
            parts,
            self.entries,
            self.bytes,
            self.retained,
        ))?))
    }
}

fn prepare(remote: &mut impl Remote, scope: Scope, root: &str) -> Result<Plan> {
    ensure!(valid_root(root), CHANGED);
    let pending = scope.pending()?;
    ensure!(pending.as_ref().is_none_or(|p| p.root == root), PENDING);
    let history = remote.history(true)?;
    let paths = paths_by_id(&history, scope.chat, Some(root))?;
    let mut proofs = BTreeMap::new();
    let mut parts = BTreeSet::new();
    let mut protected = history.protected;
    let mut entries = BTreeMap::new();
    let mut batches = Vec::new();
    let mut documents = Vec::new();
    let mut parents = BTreeSet::new();
    let mut bytes = 0u64;
    for (id, doc) in history.documents.into_iter().rev() {
        let path = paths.get(&id).map(String::as_str);
        if !in_root(path, Some(root)) {
            protected.extend(doc.parts.iter().map(|part| part.id));
            continue;
        }
        let signature = stamp(&doc.raw)?;
        ensure!(
            pending
                .as_ref()
                .is_none_or(|p| p.documents.get(&id) == Some(&signature)),
            CHANGED
        );
        proofs.insert(id, signature);
        *entries.entry(path.context(PROOF)?).or_insert(0usize) += 1;
        bytes = bytes.checked_add(doc.logical.size).context(PROOF)?;
        for part in doc.parts {
            parts.insert(part.id);
            if history
                .chunks
                .get(&part.id)
                .is_none_or(|chunk| chunk.name != part.name || chunk.size != part.size)
            {
                protected.insert(part.id);
            }
        }
        // An interrupted batch must never strand a pathless revision by
        // deleting the parent which proves its membership in this root.
        if documents.len() == BATCH || parents.contains(&id) {
            batches.push(std::mem::take(&mut documents));
            parents.clear();
        }
        let rev = cloud::revision(&doc.logical, scope.chat).context(PROOF)?;
        if rev.parent > 0 {
            parents.insert(rev.parent);
        }
        documents.push(doc.raw);
    }
    if !documents.is_empty() {
        batches.push(documents);
    }
    ensure!(!batches.is_empty() || pending.is_some(), CHANGED);
    if let Some(old) = &pending {
        let absent: Vec<_> = old
            .documents
            .keys()
            .filter(|id| !proofs.contains_key(id))
            .chain(
                old.chunks
                    .keys()
                    .filter(|id| !history.chunks.contains_key(id)),
            )
            .copied()
            .collect();
        for batch in absent.chunks(BATCH) {
            transfer::check()?;
            ensure!(remote.missing(batch)?, CHANGED);
        }
        // Only the already approved parts can survive the removal of their
        // header. A later catalog can protect a part, never add a new one.
        parts = old
            .chunks
            .keys()
            .filter(|id| history.chunks.contains_key(id))
            .copied()
            .collect();
    }
    let mut chunks = Vec::new();
    let mut confirmed = BTreeMap::new();
    let mut retained = 0;
    for id in parts {
        if history.uncertain || protected.contains(&id) {
            retained += 1;
            continue;
        }
        let chunk = history.chunks.get(&id).context(CHANGED)?;
        let signature = stamp(chunk)?;
        ensure!(
            chunk.mine
                && chunk.id == id
                && chunk.chat_id == scope.chat
                && chunk.caption.is_empty()
                && chunk.name.ends_with(".tfschunk")
                && pending
                    .as_ref()
                    .is_none_or(|p| p.chunks.get(&id) == Some(&signature)),
            CHANGED
        );
        confirmed.insert(id, signature);
        chunks.push(chunk.clone());
    }
    let resuming = pending.is_some();
    let intent = pending.unwrap_or_else(|| Intent {
        account: scope.account,
        chat: scope.chat,
        root: root.into(),
        documents: proofs,
        chunks: confirmed,
    });
    for batch in batches
        .iter()
        .map(Vec::as_slice)
        .chain(chunks.chunks(BATCH))
    {
        transfer::check()?;
        remote.check(batch)?;
    }
    Ok(Plan {
        intent,
        resuming,
        batches,
        chunks,
        entries: entries.len(),
        examples: entries
            .into_iter()
            .take(10)
            .map(|(path, versions)| {
                // A directory marker is an implementation detail. Show the real
                // folder path, including a trailing slash, in the confirmation.
                let path = path
                    .strip_suffix(sync::EMPTY_DIR)
                    .filter(|dir| dir.ends_with('/'))
                    .unwrap_or(path);
                Example {
                    path: path.into(),
                    versions,
                }
            })
            .collect(),
        bytes,
        retained,
    })
}

struct Preview {
    token: String,
    account: i64,
    chat: i64,
    root: String,
    snapshot: blake3::Hash,
}

#[derive(Default)]
pub(super) struct Remover(Option<Preview>);

impl Remover {
    pub(super) fn preview(
        &mut self,
        session: &mut Session,
        profile: &Path,
        root: &str,
    ) -> Result<Value> {
        let scope = Scope {
            profile,
            account: session.user_id(),
            chat: session.drive_target_id(),
        };
        self.review(session, scope, root)
    }

    fn review(&mut self, remote: &mut impl Remote, scope: Scope, root: &str) -> Result<Value> {
        self.0 = None;
        let plan = prepare(remote, scope, root)?;
        let now = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)?
            .as_nanos();
        let snapshot = plan.snapshot()?;
        let token = blake3::hash(&serde_json::to_vec(&(now, snapshot.as_bytes()))?).to_string();
        let response = json!({"ok":true,"root":root,"chat":scope.chat,"token":token,"resuming":plan.resuming,
            "entries":plan.entries,"examples":plan.examples,"versions":plan.versions(),"bytes":plan.bytes,
            "parts":plan.chunks.len(),"retained":plan.retained});
        self.0 = Some(Preview {
            token,
            account: scope.account,
            chat: scope.chat,
            root: root.into(),
            snapshot,
        });
        Ok(response)
    }

    pub(super) fn commit(
        &mut self,
        session: &mut Session,
        profile: &Path,
        root: &str,
        token: &str,
        report: &mut dyn FnMut(Value) -> Result<()>,
    ) -> Result<Value> {
        let scope = Scope {
            profile,
            account: session.user_id(),
            chat: session.drive_target_id(),
        };
        self.delete(session, scope, root, token, report)
    }

    #[cfg(test)]
    fn execute(
        &mut self,
        remote: &mut impl Remote,
        scope: Scope,
        root: &str,
        token: &str,
    ) -> Result<Value> {
        self.delete(remote, scope, root, token, &mut |_| Ok(()))
    }

    fn delete(
        &mut self,
        remote: &mut impl Remote,
        scope: Scope,
        root: &str,
        token: &str,
        report: &mut dyn FnMut(Value) -> Result<()>,
    ) -> Result<Value> {
        let preview = self.0.take().context(CHANGED)?;
        ensure!(
            token == preview.token
                && root == preview.root
                && scope.chat == preview.chat
                && scope.account == preview.account,
            CHANGED
        );
        transfer::check()?;
        let plan = prepare(remote, scope, root)?;
        ensure!(plan.snapshot()? == preview.snapshot, CHANGED);
        transfer::check()?;
        if !plan.resuming {
            scope.start(&plan.intent)?;
        }
        // Confirm that a restart can load this exact intent before the first
        // irreversible request, also when resuming an existing operation.
        ensure!(scope.pending()?.as_ref() == Some(&plan.intent), INVALID);
        let total = plan.versions() + plan.chunks.len();
        let mut removed = 0;
        for batch in &plan.batches {
            transfer::check()?;
            remote.delete(batch)?;
            removed += batch.len();
            report(json!({"event":"removal","done":removed,"total":total}))?;
        }
        let mut retained = plan.retained;
        for pieces in plan.chunks.chunks(BATCH) {
            // Headers are gone. Re-evaluate every remaining reference before
            // touching physical parts, including catalogs added during deletion.
            transfer::check()?;
            let current = remote.history(true)?;
            let mut used = current.protected;
            for doc in current.documents.values() {
                used.extend(doc.parts.iter().map(|part| part.id));
            }
            let mut orphans = Vec::new();
            for chunk in pieces {
                if current.uncertain || used.contains(&chunk.id) {
                    retained += 1;
                    continue;
                }
                ensure!(current.chunks.get(&chunk.id) == Some(chunk), CHANGED);
                orphans.push(chunk.clone());
            }
            if !orphans.is_empty() {
                transfer::check()?;
                remote.delete(&orphans)?;
                removed += orphans.len();
            }
            report(json!({"event":"removal","done":removed+retained-plan.retained,"total":total}))?;
        }
        scope.finish(&plan.intent)?;
        Ok(json!({"ok":true,"removed":removed,"retained":retained}))
    }

    pub(super) fn keep(&mut self, session: &Session, profile: &Path, root: &str) -> Result<Value> {
        self.0 = None;
        let scope = Scope {
            profile,
            account: session.user_id(),
            chat: session.drive_target_id(),
        };
        let intent = scope.pending()?.context(CHANGED)?;
        ensure!(root == intent.root, CHANGED);
        scope.finish(&intent)?;
        Ok(json!({"ok":true}))
    }
}
