use super::*;
use crate::DriveTarget;
use crate::protocol::Unavailable;

const KEY_BYTES: u64 = 152;
const MAX_GROUPS: usize = 20;

pub struct UsedChats {
    pub checked: Vec<i64>,
    pub partial: bool,
    pub recent: Vec<(DriveTarget, Vec<DriveFile>)>,
}

fn wrapped_name(name: &str) -> bool {
    name.strip_prefix("Backup-")
        .and_then(|s| s.strip_suffix(".tfswrapped"))
        .is_some_and(|id| id.len() == 32 && id.bytes().all(|c| c.is_ascii_hexdigit()))
}

impl Session {
    /// An alternative key destination can only be Saved Messages. The active
    /// target remains unchanged even on cancellation and TDLib errors.
    fn key_chat(&mut self, saved: bool) -> Result<i64> {
        if saved && self.drive_chat != self.saved {
            self.drive_validate_target()?;
            Ok(self.saved)
        } else {
            Ok(self.drive_chat)
        }
    }

    pub fn drive_send_wrapped(
        &mut self,
        saved: bool,
        path: &Path,
        encrypted: &[u8],
    ) -> Result<DriveFile> {
        self.drive_send_backup(path, "", Some((saved, encrypted)), &mut |_| Ok(()))
    }

    /// Record the exact ciphertext digest after upload preparation and immediately
    /// before the only call that can publish a document to the chat.
    pub fn drive_send_backup(
        &mut self,
        path: &Path,
        caption: &str,
        wrapped: Option<(bool, &[u8])>,
        checkpoint: &mut dyn FnMut(blake3::Hash) -> Result<()>,
    ) -> Result<DriveFile> {
        let Some((saved, encrypted)) = wrapped else {
            return self.send_at(self.drive_chat, path, caption, None, checkpoint);
        };
        ensure!(
            caption.is_empty()
                && encrypted.len() as u64 == KEY_BYTES
                && encrypted.starts_with(b"TFSWRP01")
                && path
                    .file_name()
                    .and_then(|n| n.to_str())
                    .is_some_and(wrapped_name),
            "Неверный формат ключа"
        );
        let chat = self.key_chat(saved)?;
        self.send_at(chat, path, "", Some(encrypted), checkpoint)
    }

    /// A missing search result can mean that Telegram hasn't indexed the upload.
    /// Only a wrapped key may be looked up outside the selected destination.
    pub fn drive_backup_receipt(
        &mut self,
        saved: bool,
        name: &str,
        id: Option<i64>,
    ) -> Result<Option<DriveFile>> {
        ensure!(
            wrapped_name(name)
                || !saved && (name.ends_with(".tfspart") || name.ends_with(".tfsbackup")),
            "Проверьте имя части копии."
        );
        let chat = self.key_chat(saved)?;
        if let Some(id) = id {
            return Ok(Some(self.drive_message(chat, id)?.0));
        }
        let mut cursor = None;
        for _ in 0..4 {
            let page = self.search_at(chat, cursor, name, Search::Documents)?;
            if let Some(file) = page.files.into_iter().find(|f| f.mine && f.name == name) {
                return Ok(Some(file));
            }
            if page.next.is_none() {
                break;
            }
            cursor = page.next;
        }
        Ok(None)
    }

    pub fn drive_fetch_wrapped(
        &mut self,
        saved: bool,
        name: &str,
        hint: Option<i64>,
        dest: &Path,
    ) -> Result<()> {
        ensure!(wrapped_name(name), "Неверное имя ключа");
        ensure!(!dest.try_exists()?, "Файл назначения уже существует");
        let chat = self.key_chat(saved)?;
        let public_id = if chat == self.saved { 0 } else { chat };
        let matches_key = |f: &DriveFile| {
            f.mine && f.chat_id == public_id && f.name == name && f.size == KEY_BYTES
        };
        if let Some(id) = hint.filter(|&id| id > 0) {
            match self.drive_message(chat, id) {
                Ok((file, source)) if matches_key(&file) => {
                    return self
                        .download_checked(chat, &file, &source, dest, Download::Ordinary)
                        .map(drop);
                }
                Ok(_) => {}
                Err(e) if e.is::<Unavailable>() => {}
                Err(e) => return Err(e),
            }
        }
        let mut cursor = None;
        // A random 128-bit tag makes a multi-page result very unlikely. Never
        // broaden a miss to other chats, unbounded history or foreign uploads.
        for _ in 0..4 {
            let page = self.search_at(chat, cursor, name, Search::Documents)?;
            if let Some(file) = page.files.iter().find(|f| matches_key(f)) {
                return self
                    .download_at(chat, file, dest, Download::Ordinary)
                    .map(drop);
            }
            if page.next.is_none() {
                break;
            }
            cursor = page.next;
        }
        anyhow::bail!("Защищённый ключ не найден")
    }

    /// Inspect at most one page per managed group, without switching the UI.
    pub fn drive_used_chats(&mut self, skip: &[i64]) -> Result<UsedChats> {
        let skip: std::collections::HashSet<_> = skip.iter().copied().collect();
        let mut targets = self
            .drive_targets()?
            .into_iter()
            .filter(|t| t.id < 0 && !skip.contains(&t.id));
        let mut result = UsedChats {
            checked: Vec::new(),
            partial: false,
            recent: Vec::new(),
        };
        for target in targets.by_ref().take(MAX_GROUPS) {
            result.checked.push(target.id);
            let first = self.search_at(target.id, None, "", Search::Discovery);
            // Some groups reject sender + document filtering. Retry only this
            // known incompatibility, with the same target and a fresh role check.
            let result_page = match first {
                Err(e)
                    if matches!(
                        e.downcast_ref::<Unavailable>(),
                        Some(Unavailable::SenderFilter)
                    ) =>
                {
                    self.search_at(target.id, None, "", Search::Own)
                }
                other => other,
            };
            let page = match result_page {
                Ok(page) => page,
                Err(e) if e.is::<Unavailable>() => continue,
                Err(e) => return Err(e),
            };
            if !page.files.is_empty() {
                result.recent.push((target, page.files));
            }
        }
        result.partial = targets.next().is_some();
        Ok(result)
    }
}
