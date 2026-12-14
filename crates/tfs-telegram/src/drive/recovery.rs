//! History-only access. The selected write target and receipt map never change.
use super::*;

type RecoveryPage = (Vec<(i64, DriveFile)>, Option<i64>);

impl Session {
    fn recovery_chat(&self, chat: i64) -> Result<i64> {
        ensure!(chat <= 0, "{FRESH}");
        Ok(if chat == 0 { self.saved } else { chat })
    }

    fn original(&self, chat: i64, msg: &Value, author: i64) -> Option<DriveFile> {
        if author <= 0 || chat == self.saved && author != self.user {
            return None;
        }
        let raw = self.document_for(chat, msg, author).filter(|f| f.mine)?;
        let mut file = multipart::project(raw)?;
        file.mine = author == self.user;
        Some(file)
    }

    /// The cursor follows every history message, including filtered pages.
    /// Search-by-document alone misses some files and newly posted revisions.
    pub fn restore_page(&mut self, chat: i64, before: Option<i64>) -> Result<RecoveryPage> {
        let chat = self.recovery_chat(chat)?;
        self.check_restore(chat)?;
        ensure!(before.is_none_or(|id| id > 0), "{FRESH}");
        let reply = self.client.call(
            json!({
                "@type":"getChatHistory","chat_id":chat,"from_message_id":before.unwrap_or(0),
                "offset":0,"limit":100,"only_local":false
            }),
            REQUEST,
        )?;
        let messages = reply["messages"].as_array().context(FRESH)?;
        ensure!(
            kind(&reply) == "messages" && messages.len() <= 100,
            "{FRESH}"
        );
        let mut next = None;
        let mut files = vec![];
        for msg in messages {
            let id = number(msg, "id")?;
            ensure!(id > 0 && msg["chat_id"] == chat, "{FRESH}");
            if before.is_some_and(|cursor| id >= cursor) {
                continue;
            }
            next = Some(next.map_or(id, |n: i64| n.min(id)));
            if let Some(author) = msg["sender_id"]["user_id"].as_i64()
                && let Some(file) = self.original(chat, msg, author)
            {
                files.push((author, file));
            }
        }
        Ok((files, next))
    }

    pub fn restore_info(&mut self, chat: i64, author: i64, id: i64) -> Result<DriveFile> {
        let chat = self.recovery_chat(chat)?;
        let raw = self.message_for(chat, id, Download::Restore(author))?.0;
        let mut file = multipart::project(raw).context(FRESH)?;
        file.mine = author == self.user;
        Ok(file)
    }

    pub fn restore_read(
        &mut self,
        author: i64,
        file: &DriveFile,
        dest: &Path,
    ) -> Result<blake3::Hash> {
        let chat = self.recovery_chat(file.chat_id)?;
        let mode = Download::Restore(author);
        ensure!(
            self.restore_info(file.chat_id, author, file.id)? == *file,
            "{FRESH}"
        );
        // Only inside this read operation, "mine" is relative to the chosen
        // author. Every physical message is re-checked against that user ID.
        let mut original = file.clone();
        original.mine = true;
        if multipart::joined(file) {
            return self.join_file(&original, dest, mode);
        }
        self.download_at(chat, &original, dest, mode)?
            .context(FRESH)
    }
}
