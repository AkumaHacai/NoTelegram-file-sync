//! Physical messages used by the explicit folder-removal preview. Never rely on
//! the search index for negative evidence or accept message IDs from the UI.
use super::*;
use std::collections::{BTreeMap, BTreeSet};

const HISTORY: &str = "Не удалось проверить всю историю чата. Удаление остановлено.";
const CHANGED: &str = "Сообщения изменились. Проверьте папку в Telegram ещё раз.";
const RIGHTS: &str = "Нет прав для удаления всех выбранных сообщений в Telegram.";
const UNCERTAIN: &str = "Telegram не подтвердил удаление. Откройте удаление папки ещё раз.";

#[derive(Clone, Debug)]
pub struct RemovalPart {
    pub id: i64,
    pub name: String,
    pub size: u64,
}

#[derive(Clone, Debug)]
pub struct RemovalDocument {
    pub raw: DriveFile,
    pub logical: DriveFile,
    pub parts: Vec<RemovalPart>,
}

#[derive(Default)]
pub struct RemovalHistory {
    /// Only originals by this user in the selected destination.
    pub documents: BTreeMap<i64, RemovalDocument>,
    pub chunks: BTreeMap<i64, DriveFile>,
    /// Catalogs from other users or topics may protect, never authorize.
    pub protected: BTreeSet<i64>,
    pub uncertain: bool,
}

impl Session {
    fn catalog_parts(
        &mut self,
        raw: &DriveFile,
        logical: &DriveFile,
        author: i64,
    ) -> Result<Vec<RemovalPart>> {
        let temp = tempfile::tempdir_in(&self.cache)?;
        let path = temp.path().join("catalog");
        let chat = if raw.chat_id == 0 {
            self.saved
        } else {
            raw.chat_id
        };
        self.download_at(chat, raw, &path, Download::Restore(author))?;
        let full = multipart::hash_in_caption(&logical.caption)?;
        Ok(multipart::validate_catalog(&fs::read(path)?, raw, logical)?
            .into_iter()
            .enumerate()
            .map(|(i, (id, size, _))| RemovalPart {
                id,
                size,
                name: multipart::chunk_name(full, i),
            })
            .collect())
    }

    fn removal_message(
        &mut self,
        msg: &Value,
        full: bool,
        history: &mut RemovalHistory,
    ) -> Result<()> {
        let Some((_, name)) = attachment(&msg["content"]) else {
            return Ok(());
        };
        let catalog = name.ends_with(".tfsjoin");
        let selected = self.matches_scope(self.drive_chat, msg);
        let own = selected && msg["sender_id"]["user_id"] == self.user;
        if !(own || full && catalog) {
            return Ok(());
        }
        let author = msg["sender_id"]["user_id"].as_i64().unwrap_or_default();
        let key = if selected {
            self.drive_chat
        } else {
            self.wire(self.drive_chat)?
        };
        let Some(raw) = self
            .document_for(key, msg, author)
            .filter(|f| f.mine && author > 0 && (key != self.saved || author == self.user))
        else {
            history.uncertain |= catalog;
            return Ok(());
        };
        if raw.name.ends_with(".tfschunk") {
            if full && own && raw.caption.is_empty() {
                history.chunks.insert(raw.id, raw);
            }
            return Ok(());
        }
        let Some(logical) = multipart::project(raw.clone()) else {
            history.uncertain |= catalog;
            return Ok(());
        };
        if !logical.caption.starts_with("#TFS1 ") && !logical.caption.starts_with("#TFSVersion1_") {
            return Ok(());
        }
        let parts = if full && catalog {
            // Read only the bounded catalog, never the large file or a chunk.
            self.catalog_parts(&raw, &logical, author)?
        } else {
            Vec::new()
        };
        if own {
            history.documents.insert(
                raw.id,
                RemovalDocument {
                    raw,
                    logical,
                    parts,
                },
            );
        } else {
            history
                .protected
                .extend(parts.into_iter().map(|part| part.id));
        }
        Ok(())
    }

    /// The whole physical history is needed even for a single topic: an old
    /// catalog elsewhere may still refer to one of the selected messages.
    pub fn drive_removal_history(&mut self, full: bool) -> Result<RemovalHistory> {
        self.drive_require_write()?;
        let chat = self.wire(self.drive_chat)?;
        let mut history = RemovalHistory::default();
        let mut before = None;
        for _ in 0..10_000 {
            transfer::check()?;
            let reply = self.history_page(chat, before, 100)?;
            let messages = reply["messages"].as_array().context(HISTORY)?;
            ensure!(kind(&reply) == "messages" && messages.len() <= 100, HISTORY);
            if messages.is_empty() {
                return Ok(history);
            }
            for (index, msg) in messages.iter().enumerate() {
                transfer::check()?;
                let id = number(msg, "id")?;
                ensure!(
                    kind(msg) == "message" && msg["chat_id"] == chat && id > 0,
                    HISTORY
                );
                // Some pages include the previous boundary. Only skip it if
                // the same page also advances into older history.
                if index == 0 && before == Some(id) && messages.len() > 1 {
                    continue;
                }
                ensure!(before.is_none_or(|last| id < last), HISTORY);
                self.removal_message(msg, full, &mut history)?;
                before = Some(id);
            }
        }
        anyhow::bail!(HISTORY)
    }

    fn removal_eligible(&self, file: &DriveFile) -> bool {
        file.mine
            && file.chat_id == self.drive_target_id()
            && file.id > 0
            && (file.name.ends_with(".tfschunk") && file.caption.is_empty()
                || multipart::project(file.clone()).is_some_and(|doc| {
                    doc.caption.starts_with("#TFS1 ") || doc.caption.starts_with("#TFSVersion1_")
                }))
    }

    /// Check the exact original again, including its scope, author, caption,
    /// unique remote ID and current per-message delete permission.
    pub fn drive_check_removal(&mut self, files: &[DriveFile]) -> Result<()> {
        ensure!((1..=50).contains(&files.len()), CHANGED);
        self.drive_require_write()?;
        let chat = self.wire(self.drive_chat)?;
        let mut ids = BTreeSet::new();
        for file in files {
            transfer::check()?;
            ensure!(self.removal_eligible(file) && ids.insert(file.id), CHANGED);
            let current = self.client.call(
                json!({"@type":"getMessage","chat_id":chat,"message_id":file.id}),
                REQUEST,
            )?;
            ensure!(
                self.drive_document(self.drive_chat, &current).as_ref() == Some(file),
                CHANGED
            );
            let properties = self.client.call(
                json!({"@type":"getMessageProperties","chat_id":chat,"message_id":file.id}),
                REQUEST,
            )?;
            ensure!(
                kind(&properties) == "messageProperties"
                    && (properties["can_be_deleted_for_all_users"] == true
                        || chat == self.saved
                            && properties["can_be_deleted_only_for_self"] == true),
                RIGHTS
            );
        }
        Ok(())
    }

    /// A failed or uncertain write must never be automatically retried.
    pub fn drive_remove_batch(&mut self, files: &[DriveFile]) -> Result<()> {
        self.drive_check_removal(files)?;
        let chat = self.wire(self.drive_chat)?;
        let ids: Vec<_> = files.iter().map(|file| file.id).collect();
        self.drive_require_write()?;
        transfer::check()?;
        let reply = self.client.call(
            json!({"@type":"deleteMessages","chat_id":chat,
            "message_ids":ids,"revoke":chat!=self.saved}),
            REQUEST,
        )?;
        ensure!(kind(&reply) == "ok", UNCERTAIN);
        ensure!(self.drive_missing(&ids)?.len() == ids.len(), UNCERTAIN);
        let destination = self.drive_target_id();
        for id in ids {
            self.sent_files.remove(&(destination, id));
        }
        Ok(())
    }
}
