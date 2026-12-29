//! 0.9.2 replays the send log and rewrites the index without review fields.
//! This companion can request a history check, never prove delivery or retry a send.
use super::{Index, Record, replace_file, retry_locked, unsafe_meta};
use anyhow::{Context, Result, ensure};
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;
use std::fs::{self, File};
use std::io::{BufRead, BufReader, BufWriter, Seek, Write};
use std::path::{Path, PathBuf};

#[derive(Serialize, Deserialize)]
struct Check<'a> {
    key: &'a str,
    base: i64,
    from: i64,
    stamp: String,
}

impl<'a> Check<'a> {
    fn pending(scope: &str, id: &'a str, record: &Record) -> Option<Self> {
        let base = record.review_base.or(record.review_from)?;
        // A zero cursor means the upload never got a reply. Even if 0.9.2
        // has since verified it, check backwards from that exact receipt.
        let from = record.review_from.unwrap_or(0);
        if record.id == 0 {
            Some(Self::intent(scope, id, record, base))
        } else {
            Some(Self::new(scope, id, record, from, base))
        }
    }

    fn intent(scope: &str, key: &'a str, record: &Record, base: i64) -> Self {
        // 0.9.2 replaces both id and remote on adoption. Only the attempted
        // bytes and source metadata are common to both sides of that change.
        let modified = record.modified.map_or_else(String::new, |n| n.to_string());
        let stamp = super::key(&format!(
            "intent/{scope}/{key}/{base}/{}/{}/{modified}",
            record.local, record.size
        ));
        Self {
            key,
            base,
            from: 0,
            stamp,
        }
    }

    fn new(scope: &str, key: &'a str, record: &Record, from: i64, base: i64) -> Self {
        // The index name includes account, chat or topic, folder and generation.
        // Include the receipt and boundaries so a stale or damaged line cannot
        // change the range of an unrelated check.
        let stamp = super::key(&format!(
            "{scope}/{key}/{}/{}/{base}/{from}",
            record.id, record.remote
        ));
        Self {
            key,
            base,
            from,
            stamp,
        }
    }

    fn matches_attempt(&self, scope: &str, record: &Record) -> bool {
        if self.base < 0 || record.review_from.is_some() || record.review_base.is_some() {
            return false;
        }
        if record.id == 0 {
            if record.remote.is_empty() || record.remote == record.local {
                return false;
            }
        } else {
            if record.id <= self.base || record.conflict() {
                return false;
            }
            // After one recovery the check is bound to the exact receipt.
            if self.stamp == Self::new(scope, self.key, record, 0, self.base).stamp {
                return true;
            }
        }
        self.stamp == Self::intent(scope, self.key, record, self.base).stamp
    }

    fn merge(self, scope: &str, index: &mut Index, attempts: &mut BTreeMap<String, i64>) {
        let Some(record) = index.records.get_mut(self.key) else {
            return;
        };
        if self.from == 0 {
            if self.matches_attempt(scope, record) {
                // Only an approved retry has no original boundary.
                if self.base == 0 {
                    attempts.remove(self.key);
                } else {
                    attempts.insert(self.key.to_owned(), self.base);
                }
            }
            return;
        }
        // A receipt supersedes the earlier attempt, including after an
        // explicit restore. If the main log still has id=0, the process
        // stopped between the two receipt writes. Keep the intent only.
        if record.id != 0 {
            attempts.remove(self.key);
        }
        // Intermediate builds kept the chat cursor but not the file base.
        // Never replace a different cursor or a complete in-line check.
        if record.review_base.is_none()
            && record.review_from.is_none_or(|from| from == self.from)
            && !record.conflict()
            && self.base > 0
            && self.base <= self.from
            && self.from < record.id
            && self.stamp == Self::new(scope, self.key, record, self.from, self.base).stamp
        {
            record.review_from = Some(self.from);
            record.review_base = (self.base < self.from).then_some(self.base);
        }
    }

    fn write(&self, out: &mut impl Write) -> Result<()> {
        let mut bytes = serde_json::to_vec(self)?;
        bytes.push(b'\n');
        out.write_all(&bytes)?;
        Ok(())
    }
}

pub(super) struct Reviews<'a> {
    scope: &'a str,
    path: PathBuf,
    file: Option<File>,
}

impl<'a> Reviews<'a> {
    pub(super) fn recover(path: &'a Path, index: &mut Index) -> Result<Self> {
        let scope = path
            .file_stem()
            .and_then(|s| s.to_str())
            .context("Нет профиля")?;
        let mut log = Self {
            scope,
            path: path.with_extension("review"),
            file: None,
        };
        match fs::symlink_metadata(&log.path) {
            Ok(meta) => {
                // One compacted set, then at most one intent and one receipt
                // per upload. Each row fits in 210 bytes for a hashed path.
                ensure!(
                    meta.is_file() && !unsafe_meta(&meta) && meta.len() <= 64 * 1024 * 1024,
                    "Недопустимый журнал синхронизации"
                );
                let mut reader = BufReader::new(File::open(&log.path)?);
                let mut line = Vec::new();
                let mut attempts = BTreeMap::new();
                while reader.read_until(b'\n', &mut line)? > 0 && line.ends_with(b"\n") {
                    // A torn or malformed line is not a receipt. Keep independent
                    // checks and prefer any intact fields from the main index.
                    if let Ok(check) = serde_json::from_slice::<Check>(&line) {
                        check.merge(scope, index, &mut attempts);
                    }
                    line.clear();
                }
                for (id, base) in attempts {
                    if let Some(record) = index.records.get_mut(&id) {
                        record.review_base = Some(base);
                    }
                }
            }
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {
                if !index
                    .records
                    .values()
                    .any(|r| r.review_from.is_some() || r.review_base.is_some())
                {
                    return Ok(log);
                }
            }
            Err(e) => return Err(e.into()),
        }
        // Compact across repeated interruptions and protect an older in-line
        // checkpoint before another rollback can consume it.
        log.replace(index)?;
        Ok(log)
    }

    pub(super) fn remember(&mut self, id: &str, record: &Record) -> Result<Option<u64>> {
        let Some(check) = Check::pending(self.scope, id, record) else {
            return Ok(None);
        };
        self.append(check).map(Some)
    }

    pub(super) fn supersede(&mut self, id: &str, record: &Record) -> Result<u64> {
        self.append(Check::intent(self.scope, id, record, 0))
    }

    fn append(&mut self, check: Check<'_>) -> Result<u64> {
        let file = match &mut self.file {
            Some(file) => file,
            None => self.file.insert(File::create_new(&self.path)?),
        };
        let start = file.stream_position()?;
        check.write(file)?;
        file.sync_all()?;
        Ok(start)
    }

    pub(super) fn rollback(&mut self, start: Option<u64>) -> Result<()> {
        if let Some(start) = start {
            super::rollback_line(self.file.as_mut(), start)?;
        }
        Ok(())
    }

    fn replace(&mut self, index: &Index) -> Result<()> {
        self.file = None;
        let mut pending = index
            .records
            .iter()
            .filter_map(|(id, r)| Check::pending(self.scope, id, r))
            .peekable();
        if pending.peek().is_none() {
            retry_locked(|| fs::remove_file(&self.path))?;
            return Ok(());
        }
        let mut tmp = tempfile::NamedTempFile::new_in(self.path.parent().context("Нет профиля")?)?;
        {
            let mut out = BufWriter::new(tmp.as_file_mut());
            for check in pending {
                check.write(&mut out)?;
            }
            out.flush()?;
        }
        tmp.as_file().sync_all()?;
        self.file = Some(replace_file(tmp, &self.path)?);
        Ok(())
    }

    pub(super) fn finish(mut self, index: &Index) -> Result<()> {
        if self.file.is_some() {
            self.replace(index)?;
        }
        Ok(())
    }
}
