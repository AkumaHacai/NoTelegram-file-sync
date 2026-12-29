//! 0.9.2 replays the send log and rewrites the index without review fields.
//! This companion can only request a history check for an existing receipt.
use super::{Index, Record, replace_file, retry_locked, unsafe_meta};
use anyhow::{Context, Result, ensure};
use serde::{Deserialize, Serialize};
use std::fs::{self, File};
use std::io::{BufRead, BufReader, BufWriter, Write};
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
        let from = record.review_from?;
        let base = record.review_base.unwrap_or(from);
        Some(Self::new(scope, id, record, from, base))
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

    fn merge(self, scope: &str, index: &mut Index) {
        let Some(record) = index.records.get_mut(self.key) else {
            return;
        };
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
                // At most one compacted set plus the current batch, each
                // bounded by MAX_ENTRIES. No file names or document bytes.
                ensure!(
                    meta.is_file() && !unsafe_meta(&meta) && meta.len() <= 64 * 1024 * 1024,
                    "Недопустимый журнал синхронизации"
                );
                let mut reader = BufReader::new(File::open(&log.path)?);
                let mut line = Vec::new();
                while reader.read_until(b'\n', &mut line)? > 0 && line.ends_with(b"\n") {
                    // A torn or malformed line is not a receipt. Keep independent
                    // checks and prefer any intact fields from the main index.
                    if let Ok(check) = serde_json::from_slice::<Check>(&line) {
                        check.merge(scope, index);
                    }
                    line.clear();
                }
            }
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {
                if !index.records.values().any(|r| r.review_from.is_some()) {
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

    pub(super) fn remember(&mut self, id: &str, record: &Record) -> Result<()> {
        let Some(check) = Check::pending(self.scope, id, record) else {
            return Ok(());
        };
        let file = match &mut self.file {
            Some(file) => file,
            None => self.file.insert(File::create_new(&self.path)?),
        };
        check.write(file)?;
        file.sync_all()?;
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
