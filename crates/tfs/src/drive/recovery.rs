//! A one-time copy produces ordinary files, never a sync root. The selected
//! parent owns the TDLib cache, multipart assembly and verified publication.
use super::{Pipe, cloud, files, sync};
use crate::{checkpoint, paths};
use anyhow::{Context, Result, ensure};
use serde::Deserialize;
use serde_json::{Value, json};
use std::collections::BTreeSet;
use std::fs::{self, File};
use std::io::{BufRead, Write};
use std::path::{Path, PathBuf};
use tfs_telegram::{Desktop, Session};

const INVALID: &str = "Проверьте папки для восстановления.";
const CHANGED: &str = "Версия файла изменилась. Обновите список.";
const SPACE: &str = "Недостаточно места в выбранной папке для файлов и временной копии.";
const MAX_ITEMS: usize = 100_000;

pub(super) struct Destination {
    root: PathBuf,
    _pin: File,
}

impl Destination {
    pub(super) fn open(folder: &Path) -> Result<Self> {
        let root = files::selection(folder)?;
        paths::check_folder(&root)?;
        let pin = sync::pin(&root)?;
        ensure!(paths::resolve(folder)? == root, "{INVALID}");
        Ok(Self { root, _pin: pin })
    }

    pub(super) fn root(&self) -> &Path {
        &self.root
    }

    fn scratch<T>(&self, run: impl FnOnce(&Path, &Path) -> Result<T>) -> Result<T> {
        let tmp = tempfile::Builder::new()
            .prefix(".tfs-download-")
            .tempdir_in(&self.root)?;
        let pin = sync::pin(tmp.path())?;
        let cache = tmp.path().join("cache");
        fs::create_dir(&cache)?;
        let cache_pin = sync::pin(&cache)?;
        ensure!(paths::resolve(&cache)? == cache, "{INVALID}");
        let result = run(&cache, &tmp.path().join("download.part"));
        drop(cache_pin);
        drop(pin);
        tmp.close().context("Не удалось удалить временную копию.")?;
        result
    }

    pub(super) fn cached<T>(
        &self,
        desktop: &mut Desktop,
        run: impl FnOnce(&mut Session, &Path) -> Result<T>,
    ) -> Result<T> {
        self.scratch(|cache, part| desktop.with_recovery_cache(cache, |session| run(session, part)))
    }

    // A missing component is enough to classify a new file without creating
    // directories during preflight. Existing links must never be followed.
    fn existing(&self, item: &Entry) -> Result<Existing> {
        let mut path = self.root.clone();
        let mut parents = vec![];
        let mut parts = item.tree.split('/').peekable();
        while let Some(part) = parts.next() {
            if parts.peek().is_none() && item.directory() {
                return Ok(Existing::Same);
            }
            path.push(part);
            let meta = match fs::symlink_metadata(&path) {
                Ok(meta) => meta,
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(Existing::Missing),
                Err(e) => return Err(e.into()),
            };
            ensure!(!sync::unsafe_meta(&meta), "{INVALID}");
            if parts.peek().is_some() {
                if !meta.is_dir() {
                    return Ok(Existing::Conflict);
                }
                parents.push(sync::pin(&path)?);
                ensure!(paths::resolve(&path)? == path, "{INVALID}");
            } else {
                if !meta.is_file() || meta.len() != item.size {
                    return Ok(Existing::Conflict);
                }
                let file = files::guard(&path)?;
                ensure!(
                    !sync::unsafe_meta(&file.metadata()?) && cloud::single_link(&file)?,
                    "{INVALID}"
                );
                if sync::digest(file)? == item.digest {
                    return Ok(Existing::Same);
                }
                return Ok(Existing::Conflict);
            }
        }
        anyhow::bail!("{INVALID}")
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct CopyRequest {
    folder: PathBuf,
    chat: i64,
    author: i64,
    count: usize,
    #[serde(default)]
    allow_restricted: bool,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Entry {
    id: i64,
    tree: String,
    size: u64,
    token: String,
    digest: String,
}

impl Entry {
    fn directory(&self) -> bool {
        self.size == 0 && self.tree.rsplit('/').next() == Some(sync::EMPTY_DIR)
    }

    fn validate(&self, allow_restricted: bool) -> Result<()> {
        ensure!(
            self.id > 0
                && (self.size > 0 || self.digest == blake3::hash(b"").to_string())
                && self.tree.encode_utf16().count() <= 1024
                && blake3::Hash::from_hex(&self.token).is_ok()
                && blake3::Hash::from_hex(&self.digest).is_ok(),
            "{INVALID}"
        );
        let (root, relative) = self.tree.split_once('/').context(INVALID)?;
        ensure!(
            sync::allowed(root)
                && sync::Rules::history_path(relative)
                && (allow_restricted || !cloud::restricted_path(&self.tree)),
            "{INVALID}"
        );
        for name in self.tree.split('/') {
            files::validate_name(name)?;
        }
        Ok(())
    }

    fn fetch(&self, session: &mut Session, job: &CopyRequest, part: &Path) -> Result<()> {
        let info = |session: &mut Session, id| session.restore_info(job.chat, job.author, id);
        let file = info(session, self.id)?;
        let item =
            cloud::recovery_item(&file, job.author, job.allow_restricted).context(CHANGED)?;
        ensure!(
            item["token"] == self.token
                && item["digest"] == self.digest
                && file.size == self.size
                && self.tree.rsplit('/').next() == Some(&file.name),
            "{CHANGED}"
        );
        // Old revisions can omit the path. Only the same author's original
        // message may supply that path, never a client-supplied filename alone.
        if item["tree"].is_null() {
            let root = item["root"]
                .as_i64()
                .filter(|id| *id > 0 && *id < self.id)
                .context(CHANGED)?;
            let original = info(session, root)?;
            ensure!(
                sync::recovery_path(&original) == Some(&self.tree),
                "{CHANGED}"
            );
        } else {
            ensure!(item["tree"] == self.tree, "{CHANGED}");
        }
        let digest = session.restore_read(job.author, &file, part)?;
        ensure!(
            digest.to_string() == self.digest && info(session, self.id)? == file,
            "{CHANGED}"
        );
        Ok(())
    }
}

#[derive(PartialEq, Eq)]
enum Existing {
    Missing,
    Same,
    Conflict,
}

#[derive(Default)]
struct Plan {
    pending: Vec<Entry>,
    same: usize,
    conflicts: usize,
    examples: Vec<String>,
    total: u64,
    largest: u64,
}

impl Plan {
    fn conflict(&mut self, tree: &str) {
        self.conflicts += 1;
        if self.examples.len() < 3 {
            self.examples.push(tree.to_owned());
        }
    }

    fn build(dest: &Destination, entries: Vec<Entry>, allow_restricted: bool) -> Result<Self> {
        let mut plan = Self::default();
        let mut names = BTreeSet::new();
        for entry in entries {
            checkpoint()?;
            entry.validate(allow_restricted)?;
            ensure!(names.insert(entry.tree.to_uppercase()), "{INVALID}");
            match dest.existing(&entry)? {
                Existing::Same => plan.same += 1,
                Existing::Conflict => plan.conflict(&entry.tree),
                Existing::Missing => {
                    plan.largest = plan.largest.max(entry.size);
                    plan.total = plan.total.checked_add(entry.size).context(SPACE)?;
                    plan.pending.push(entry);
                }
            }
        }
        for name in &names {
            for (end, _) in name.match_indices('/') {
                ensure!(!names.contains(&name[..end]), "{INVALID}");
            }
        }
        Ok(plan)
    }

    fn check_space(&self, available: u64) -> Result<()> {
        // The verified part becomes the final file by a same-volume rename.
        // Leave an additional file's worth for TDLib and multipart pieces.
        ensure!(
            self.total
                .checked_add(self.largest)
                .is_some_and(|n| n <= available),
            "{SPACE}"
        );
        Ok(())
    }

    fn copy(
        &mut self,
        dest: &Destination,
        part: &Path,
        mut fetch: impl FnMut(&Entry, &Path) -> Result<()>,
        mut progress: impl FnMut(usize) -> Result<()>,
    ) -> Result<usize> {
        let mut done = 0;
        for entry in std::mem::take(&mut self.pending) {
            checkpoint()?;
            if entry.directory() {
                fetch(&entry, part)?;
                files::downloaded(part, 0)?;
                fs::remove_file(part)?;
                checkpoint()?;
                sync::destination(dest.root(), &entry.tree, true)?;
                done += 1;
                progress(done)?;
                continue;
            }
            let (parent, _pins) = sync::destination(dest.root(), &entry.tree, true)?;
            let target = parent.join(entry.tree.rsplit('/').next().context(INVALID)?);
            if target.try_exists()? {
                self.conflict(&entry.tree);
            } else {
                ensure!(
                    tfs_agent::available_space(dest.root())?
                        >= entry.size.checked_mul(2).context(SPACE)?,
                    "{SPACE}"
                );
                fetch(&entry, part)?;
                files::downloaded(part, entry.size)?;
                checkpoint()?;
                ensure!(paths::resolve(&parent)? == parent, "{INVALID}");
                tempfile::TempPath::try_from_path(part)?
                    .persist_noclobber(&target)
                    .context("Не удалось сохранить файл без перезаписи")?;
                done += 1;
            }
            progress(done + self.same + self.conflicts)?;
        }
        Ok(done)
    }
}

impl CopyRequest {
    fn entries(&self, pipe: &mut Pipe<impl BufRead, impl Write>) -> Result<Vec<Entry>> {
        ensure!(
            self.chat <= 0 && self.author > 0 && (1..=MAX_ITEMS).contains(&self.count),
            "{INVALID}"
        );
        let mut entries = Vec::with_capacity(self.count);
        // Keep the existing per-line limit on the pipe, even for large trees.
        // Ask for each entry before reading it so cancellation cannot leave
        // queued manifest lines to be interpreted as subsequent commands.
        for index in 0..self.count {
            checkpoint()?;
            pipe.send(json!({"event":"treeEntry","index":index}))?;
            let item: Option<Entry> = pipe.read()?.context(INVALID)?;
            entries.push(item.context(tfs_telegram::transfer::Cancelled)?);
        }
        Ok(entries)
    }

    pub(super) fn run(
        self,
        desktop: &mut Desktop,
        pipe: &mut Pipe<impl BufRead, impl Write>,
    ) -> Result<Value> {
        let dest = Destination::open(&self.folder)?;
        let entries = self.entries(pipe)?;
        let mut plan = Plan::build(&dest, entries, self.allow_restricted)?;
        plan.check_space(tfs_agent::available_space(dest.root())?)?;
        let copied = if plan.pending.is_empty() {
            0
        } else {
            dest.cached(desktop, |session, part| {
                plan.copy(
                    &dest,
                    part,
                    |item, path| item.fetch(session, &self, path),
                    |done| pipe.send(json!({"event":"treeProgress","done":done})),
                )
            })?
        };
        Ok(
            json!({"ok":true,"copied":copied,"same":plan.same,"conflicts":plan.conflicts,"examples":plan.examples}),
        )
    }
}

#[cfg(test)]
mod tests;
