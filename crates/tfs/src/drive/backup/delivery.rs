//! Retry a single snapshot. WinUI must durably acknowledge each checkpoint
//! before sendMessage. A lost reply can only trigger a lookup, never a resend.
use super::*;
use base64::{Engine, engine::general_purpose::STANDARD};

pub(in crate::drive) const PENDING: &str =
    "Нет подтверждения части копии. Повтор проверит чат без повторной отправки.";
pub(in crate::drive) const INVALID_STATE: &str =
    "Копия изменилась или недоступна. Проверьте исходную папку, ключ и чат.";
pub(in crate::drive) const SAVE: &str =
    "Не удалось сохранить ход копирования. Отправка остановлена.";

pub(in crate::drive) struct Upload<'a> {
    pub path: &'a Path,
    pub caption: &'a str,
    pub wrapped: Option<(bool, &'a [u8])>,
}

#[derive(Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
struct Receipt {
    name: String,
    logical: String,
    ciphertext: String,
    confirmed: Option<(i64, String)>,
}

impl Receipt {
    fn recover(
        &self,
        transport: &mut impl Transport,
        doc: &Upload<'_>,
        size: u64,
    ) -> Result<DriveFile> {
        let saved = matches!(doc.wrapped, Some((true, _)));
        let id = self.confirmed.as_ref().map(|(id, _)| *id);
        let found = transport
            .receipt(saved, &self.name, id)
            .context(PENDING)?
            .context(PENDING)?;
        ensure!(
            found.mine
                && found.name == self.name
                && found.caption == doc.caption
                && found.size == size
                && found.id > 0,
            "{INVALID_STATE}"
        );
        if let Some((id, uid)) = &self.confirmed {
            ensure!(
                *id == found.id && *uid == found.unique_id,
                "{INVALID_STATE}"
            );
            return Ok(found);
        }

        // A filename alone cannot prove a lost delivery. Match the bytes of
        // the original upload, using the digest calculated during download.
        checkpoint()?;
        let parent = doc.path.parent().context(INVALID_STATE)?;
        let check = tempfile::tempdir_in(parent)?;
        let dest = check.path().join(&self.name);
        let digest = if doc.wrapped.is_some() {
            transport
                .fetch_wrapped(saved, &self.name, Some(found.id), &dest)
                .context(PENDING)?;
            blake3::hash(&fs::read(&dest)?)
        } else {
            fs::remove_file(doc.path)?;
            tfs_agent::check_space(parent, size.saturating_mul(2)).context(SPACE)?;
            transport.download_fresh(&found, &dest).context(PENDING)?
        };
        ensure!(
            digest.to_hex().as_str() == self.ciphertext,
            "{INVALID_STATE}"
        );
        if doc.wrapped.is_none() {
            fs::rename(&dest, doc.path)?;
        }
        Ok(found)
    }
}

#[derive(Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
struct Book {
    plan: String,
    tag: String,
    saved: Option<bool>,
    receipts: Vec<Receipt>,
}

// The same encrypted key envelope which would be sent to Telegram. No raw
// local key, path or password is included in the resume protocol.
#[derive(Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
struct State {
    tag: String,
    envelope: Option<String>,
    sealed: String,
}

struct Journal {
    book: Book,
    envelope: Option<String>,
    cursor: usize,
}

impl Journal {
    fn save(&self, codec: &BackupCodec, report: &mut Report<'_>) -> Result<()> {
        let sealed = codec.seal_catalog(&serde_json::to_vec(&self.book)?)?;
        let state = State {
            tag: self.book.tag.clone(),
            envelope: self.envelope.clone(),
            sealed: STANDARD.encode(sealed),
        };
        report(json!({"event":"backupCheckpoint","state":state})).context(SAVE)
    }

    fn reopen(
        state: Value,
        key: key::Key,
        root: &Path,
        token: &str,
    ) -> Result<(Self, BackupCodec, key::Publication)> {
        let state: State = serde_json::from_value(state)?;
        ensure!(key::valid_tag(&state.tag));
        let (codec, publication, saved) = match key {
            key::Key::Local(path) => {
                ensure!(state.envelope.is_none());
                let path = files::selection(&path)?;
                paths::check_folder(path.parent().context(KEY)?)?;
                ensure!(!paths::overlaps(root, &path));
                (
                    BackupCodec::open(&path)?,
                    key::Publication::Local(path),
                    None,
                )
            }
            key::Key::Cloud { saved, password } => {
                let name = format!("Backup-{}.tfswrapped", state.tag);
                let bytes = STANDARD.decode(state.envelope.as_ref().context(INVALID_STATE)?)?;
                (
                    BackupCodec::open_wrapped(&name, &bytes, &password)?,
                    key::Publication::Cloud { saved, name, bytes },
                    Some(saved),
                )
            }
        };
        let clear = codec.open_catalog(&STANDARD.decode(state.sealed)?)?;
        let book: Book = serde_json::from_slice(&clear)?;
        ensure!(book.plan == token && book.tag == state.tag && book.saved == saved);
        Ok((
            Self {
                book,
                envelope: state.envelope,
                cursor: 0,
            },
            codec,
            publication,
        ))
    }
}

pub(super) struct Delivery {
    pub codec: BackupCodec,
    journal: Option<Journal>,
    blocks: blake3::Hasher,
}

impl Delivery {
    pub(super) fn prepare(
        key: key::Key,
        root: &Path,
        token: &str,
        resume: Option<Value>,
        report: &mut Report<'_>,
    ) -> Result<(Self, String, key::Publication)> {
        let blocks = blake3::Hasher::new();
        let tracked = resume.is_some();
        if let Some(state) = resume
            && !state.as_object().is_some_and(serde_json::Map::is_empty)
        {
            let (journal, codec, publication) =
                Journal::reopen(state, key, root, token).context(INVALID_STATE)?;
            let tag = journal.book.tag.clone();
            return Ok((
                Self {
                    codec,
                    journal: Some(journal),
                    blocks,
                },
                tag,
                publication,
            ));
        }
        let (codec, tag, publication) = key.prepare(root)?;
        let journal = if tracked {
            let (envelope, saved) = match &publication {
                key::Publication::Local(_) => (None, None),
                key::Publication::Cloud { bytes, saved, .. } => {
                    (Some(STANDARD.encode(bytes)), Some(*saved))
                }
            };
            let journal = Journal {
                book: Book {
                    plan: token.to_owned(),
                    tag: tag.clone(),
                    saved,
                    receipts: Vec::new(),
                },
                envelope,
                cursor: 0,
            };
            journal.save(&codec, report)?;
            Some(journal)
        } else {
            None
        };
        Ok((
            Self {
                codec,
                journal,
                blocks,
            },
            tag,
            publication,
        ))
    }

    // Repacking generates fresh ciphertext. The original part can be reused
    // only if all plaintext hashes and record boundaries still agree.
    pub(super) fn block(&mut self, length: usize, stored: usize, hash: blake3::Hash) {
        self.blocks.update(&(length as u64).to_le_bytes());
        self.blocks.update(&(stored as u64).to_le_bytes());
        self.blocks.update(hash.as_bytes());
    }

    pub(super) fn finish_part(&mut self) -> blake3::Hash {
        let hash = self.blocks.finalize();
        self.blocks.reset();
        hash
    }

    pub(super) fn publish(
        &mut self,
        transport: &mut impl Transport,
        doc: Upload<'_>,
        fingerprint: blake3::Hash,
        report: &mut Report<'_>,
    ) -> Result<DriveFile> {
        let Some(journal) = &mut self.journal else {
            return transport.submit(&doc, &mut |_| Ok(())).context(SEND);
        };
        let name = doc
            .path
            .file_name()
            .and_then(|v| v.to_str())
            .context(INVALID_STATE)?;
        let index = journal.cursor;
        let logical = fingerprint.to_hex().to_string();
        let size = fs::metadata(doc.path)?.len();
        let sent = if let Some(previous) = journal.book.receipts.get(index) {
            ensure!(
                previous.name == name && previous.logical == logical,
                "{INVALID_STATE}"
            );
            previous.recover(transport, &doc, size)?
        } else {
            let mut failure = SEND;
            let sent = transport.submit(&doc, &mut |digest| {
                ensure!(journal.book.receipts.len() == index, "{INVALID_STATE}");
                journal.book.receipts.push(Receipt {
                    name: name.to_owned(),
                    logical: logical.clone(),
                    ciphertext: digest.to_string(),
                    confirmed: None,
                });
                failure = SAVE;
                journal.save(&self.codec, report)?;
                failure = PENDING;
                Ok(())
            });
            sent.context(failure)?
        };
        ensure!(
            sent.id > 0
                && sent.mine
                && sent.name == name
                && sent.size == size
                && sent.caption == doc.caption
                && !sent.unique_id.is_empty()
                && sent.unique_id.len() <= 512,
            "{PENDING}"
        );
        let record = journal.book.receipts.get_mut(index).context(SAVE)?;
        if record.confirmed.is_none() {
            record.confirmed = Some((sent.id, sent.unique_id.clone()));
            journal.save(&self.codec, report)?;
        }
        journal.cursor += 1;
        Ok(sent)
    }
}
