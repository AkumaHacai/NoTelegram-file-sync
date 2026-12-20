//! Retry a single snapshot. WinUI must durably acknowledge each checkpoint
//! before sendMessage. A lost reply can only trigger a lookup, never a resend.
use super::*;
use base64::{
    Engine,
    engine::general_purpose::{STANDARD, URL_SAFE_NO_PAD},
};

// 2048 proofs plus one pending upload fit in the 180 KiB WinUI checkpoint.
// The 64 MiB catalog estimate and the free tier currently allow < 1300 parts.
pub(super) const MAX_DOCUMENTS: u64 = 2048;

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
    // Older builds stored all confirmed documents here as well.
    #[serde(skip_serializing_if = "Option::is_none")]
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
        let found = transport
            .receipt(saved, &self.name, None)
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
    binding: Option<String>,
    tag: String,
    saved: Option<bool>,
    #[serde(default)]
    confirmed: Vec<String>,
    receipts: Vec<Receipt>,
}

// Only an uncertain send needs its original ciphertext hash. After confirmation,
// retain the message id and a fixed-size proof of the complete expected identity.
fn proof(name: &str, logical: &str, id: i64, uid: &str) -> Result<String> {
    let digest = blake3::hash(&serde_json::to_vec(&(name, logical, id, uid))?);
    let mut bytes = [0; 40];
    bytes[..8].copy_from_slice(&id.to_le_bytes());
    bytes[8..].copy_from_slice(digest.as_bytes());
    Ok(URL_SAFE_NO_PAD.encode(bytes))
}

impl Book {
    fn resume(&mut self, plan: &Plan) -> Result<()> {
        if let Some(binding) = &self.binding {
            ensure!(*binding == plan.binding);
            if self.plan != plan.token {
                ensure!(self.confirmed.is_empty() && self.receipts.is_empty());
                self.plan.clone_from(&plan.token);
            }
        } else {
            // Legacy receipts prove the whole plan only. Never infer a new
            // target from an unbound empty journal.
            ensure!(self.plan == plan.token && self.confirmed.is_empty());
            for entry in std::mem::take(&mut self.receipts) {
                ensure!(self.receipts.is_empty());
                if let Some((id, uid)) = entry.confirmed {
                    self.confirmed
                        .push(proof(&entry.name, &entry.logical, id, &uid)?);
                } else {
                    self.receipts.push(entry);
                }
            }
            self.binding = Some(plan.binding.clone());
        }
        ensure!(self.receipts.len() <= 1 && self.receipts.iter().all(|r| r.confirmed.is_none()));
        ensure!((self.confirmed.len() + self.receipts.len()) as u64 <= MAX_DOCUMENTS);
        Ok(())
    }

    fn lookup(
        &self,
        index: usize,
        transport: &mut impl Transport,
        doc: &Upload<'_>,
        name: &str,
        logical: &str,
    ) -> Result<DriveFile> {
        let expected = &self.confirmed[index];
        let bytes: [u8; 40] = URL_SAFE_NO_PAD
            .decode(expected)
            .context(INVALID_STATE)?
            .try_into()
            .ok()
            .context(INVALID_STATE)?;
        let id = i64::from_le_bytes(bytes[..8].try_into()?);
        ensure!(id > 0, "{INVALID_STATE}");
        let saved = matches!(doc.wrapped, Some((true, _)));
        let found = transport
            .receipt(saved, name, Some(id))
            .context(PENDING)?
            .context(PENDING)?;
        ensure!(
            found.id == id
                && found.mine
                && found.name == name
                && found.caption == doc.caption
                && found.size == fs::metadata(doc.path)?.len()
                && *expected == proof(name, logical, id, &found.unique_id)?,
            "{INVALID_STATE}"
        );
        Ok(found)
    }
}

// The same encrypted key envelope which would be sent to Telegram. No raw
// local key, path or password is included in the resume protocol.
#[derive(Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
struct State {
    tag: String,
    envelope: Option<String>,
    sealed: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    preparing: Option<String>,
}

impl State {
    // Only the very first local checkpoint can precede key publication. Bind
    // this marker to the exact job, path and sealed empty book. The desktop
    // protects the entire receipt; no key bytes or key path cross the pipe here.
    fn reservation(&self, plan: &Plan, path: &Path) -> Result<String> {
        let fields = (&plan.binding, path, &self.tag, &self.sealed);
        Ok(blake3::hash(&serde_json::to_vec(&fields)?).to_string())
    }

    fn needs_key(&self, key: &key::Key, plan: &Plan) -> Result<bool> {
        let Some(marker) = &self.preparing else {
            return Ok(false);
        };
        let key::Key::Local(path) = key else {
            anyhow::bail!(INVALID_STATE);
        };
        let path = files::selection(path)?;
        ensure!(
            self.envelope.is_none()
                && !self.sealed.is_empty()
                && *marker == self.reservation(plan, &path)?
        );
        Ok(!path.try_exists()?)
    }
}

struct Journal {
    book: Book,
    envelope: Option<String>,
    cursor: usize,
}

impl Journal {
    fn save(&self, codec: &BackupCodec, report: &mut Report<'_>) -> Result<()> {
        self.checkpoint(codec, report, None)
    }

    fn checkpoint(
        &self,
        codec: &BackupCodec,
        report: &mut Report<'_>,
        preparing: Option<(&Plan, &Path)>,
    ) -> Result<()> {
        let sealed = codec.seal_catalog(&serde_json::to_vec(&self.book)?)?;
        let mut state = State {
            tag: self.book.tag.clone(),
            envelope: self.envelope.clone(),
            sealed: URL_SAFE_NO_PAD.encode(sealed),
            preparing: None,
        };
        if let Some((plan, path)) = preparing {
            ensure!(self.book.confirmed.is_empty() && self.book.receipts.is_empty());
            state.preparing = Some(state.reservation(plan, path)?);
        }
        report(json!({"event":"backupCheckpoint","state":state})).context(SAVE)
    }

    fn reopen(
        state: State,
        key: key::Key,
        plan: &Plan,
    ) -> Result<(Self, BackupCodec, key::Publication)> {
        let (codec, publication, saved) = match key {
            key::Key::Local(path) => {
                ensure!(state.envelope.is_none());
                let path = files::selection(&path)?;
                paths::check_folder(path.parent().context(KEY)?)?;
                ensure!(!paths::overlaps(&plan.root, &path));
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
        let data = URL_SAFE_NO_PAD
            .decode(&state.sealed)
            .or_else(|_| STANDARD.decode(&state.sealed))?;
        let clear = codec.open_catalog(&data)?;
        let mut book: Book = serde_json::from_slice(&clear)?;
        ensure!(book.tag == state.tag && book.saved == saved);
        if state.preparing.is_some() {
            ensure!(book.confirmed.is_empty() && book.receipts.is_empty());
        }
        book.resume(plan)?;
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
        plan: &Plan,
        resume: Option<Value>,
        report: &mut Report<'_>,
    ) -> Result<(Self, String, key::Publication)> {
        let blocks = blake3::Hasher::new();
        let tracked = resume.is_some();
        if let Some(state) = resume
            && !state.as_object().is_some_and(serde_json::Map::is_empty)
        {
            let state: State = serde_json::from_value(state).context(INVALID_STATE)?;
            ensure!(key::valid_tag(&state.tag), "{INVALID_STATE}");
            if !state.needs_key(&key, plan).context(INVALID_STATE)? {
                let (journal, codec, publication) =
                    Journal::reopen(state, key, plan).context(INVALID_STATE)?;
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
        }
        let (codec, tag, publication, pending) = key.prepare(&plan.root)?;
        let journal = if tracked {
            let (envelope, saved, preparing) = match &publication {
                key::Publication::Local(path) => (None, None, Some((plan, path.as_path()))),
                key::Publication::Cloud { bytes, saved, .. } => {
                    (Some(STANDARD.encode(bytes)), Some(*saved), None)
                }
            };
            let journal = Journal {
                book: Book {
                    plan: plan.token.clone(),
                    binding: Some(plan.binding.clone()),
                    tag: tag.clone(),
                    saved,
                    confirmed: Vec::new(),
                    receipts: Vec::new(),
                },
                envelope,
                cursor: 0,
            };
            journal.checkpoint(&codec, report, preparing)?;
            Some(journal)
        } else {
            None
        };
        if let Some(pending) = pending {
            pending.persist().context(KEY)?;
        }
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
        let confirmed = index < journal.book.confirmed.len();
        let sent = if confirmed {
            journal
                .book
                .lookup(index, transport, &doc, name, &logical)?
        } else if let Some(previous) = journal.book.receipts.first() {
            ensure!(
                previous.name == name && previous.logical == logical,
                "{INVALID_STATE}"
            );
            previous.recover(transport, &doc, size)?
        } else {
            let mut failure = SEND;
            let sent = transport.submit(&doc, &mut |digest| {
                ensure!(
                    journal.book.confirmed.len() == index && journal.book.receipts.is_empty(),
                    "{INVALID_STATE}"
                );
                ensure!((index as u64) < MAX_DOCUMENTS, "{TOO_LARGE}");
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
            match sent {
                Err(error)
                    if failure == PENDING && tfs_telegram::SyncStop::refused_submission(&error) =>
                {
                    journal.book.receipts.clear();
                    journal.save(&self.codec, report)?;
                    return Err(error);
                }
                other => other.context(failure)?,
            }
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
        if !confirmed {
            journal.book.receipts.pop().context(SAVE)?;
            journal
                .book
                .confirmed
                .push(proof(name, &logical, sent.id, &sent.unique_id)?);
            journal.save(&self.codec, report)?;
        }
        journal.cursor += 1;
        Ok(sent)
    }
}

#[test]
fn largest_supported_plan_fits_the_desktop_receipt_with_a_pending_document() -> Result<()> {
    let blocks = MAX_CATALOG as u64 / 110;
    let per_part = tfs_telegram::FREE_LIMIT / (BLOCK_SIZE + BACKUP_OVERHEAD) as u64;
    assert!(blocks.div_ceil(per_part) + 2 <= MAX_DOCUMENTS);
    let tmp = tempfile::tempdir()?;
    let key = key::Key::Local(tmp.path().join("local.tfskey"));
    let (codec, tag, _, _) = key.prepare(&tmp.path().join("source"))?;
    let name = format!("Backup-{tag}-2048.tfspart");
    let logical = "f".repeat(64);
    let item = proof(&name, &logical, i64::MAX, &"z".repeat(512))?;
    let mut journal = Journal {
        book: Book {
            plan: logical.clone(),
            binding: Some(logical.clone()),
            tag,
            saved: Some(true),
            confirmed: vec![item.clone(); MAX_DOCUMENTS as usize - 1],
            receipts: vec![Receipt {
                name,
                logical: logical.clone(),
                ciphertext: logical,
                confirmed: None,
            }],
        },
        envelope: Some(STANDARD.encode([255; tfs_archive::WRAPPED_KEY_SIZE])),
        cursor: 0,
    };
    let mut sizes = Vec::new();
    let mut report = |event: Value| {
        sizes.push(serde_json::to_vec(&event["state"])?.len());
        Ok(())
    };
    journal.save(&codec, &mut report)?;
    journal.book.receipts.clear();
    journal.book.confirmed.push(item);
    journal.save(&codec, &mut report)?;
    assert!(sizes[0] <= 180 * 1024 && sizes[1] < sizes[0], "{sizes:?}");
    Ok(())
}
