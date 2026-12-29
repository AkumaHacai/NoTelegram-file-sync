//! Ordinary, unencrypted Telegram documents. Never treat a remote name as a path.
use std::fs::{self, File, OpenOptions};
use std::io::{Read, Write};
use std::path::{Path, PathBuf};

use anyhow::{Context, Result, ensure};
use serde_json::{Value, json};
use tempfile::NamedTempFile;

use super::{REQUEST, Session, kind, name_ok, number, text, transfer};

mod multipart;
mod recovery;
mod removal;
pub use removal::{RemovalDocument, RemovalHistory, RemovalPart};
mod wrapped;
pub use wrapped::UsedChats;

const FRESH: &str =
    "Не удалось проверить загрузку из Telegram. Обновите подключение и повторите попытку.";

pub const FREE_LIMIT: u64 = 1_990_000_000;
pub const PREMIUM_LIMIT: u64 = 3_990_000_000;
// A free account can download a document posted by a Premium user.
const DOWNLOAD_LIMIT: u64 = 8_000 * 524_288;
const PAGE_SIZE: usize = 50;
// Pinned TDLib 1.8.71, MessageId.h: server_message_id << SERVER_ID_SHIFT.
// Cloud Files only lists sent documents, never local or pending messages.
const FIRST_SERVER_MESSAGE: i64 = 1 << 20;

#[derive(Clone, Copy, PartialEq, Eq)]
enum Download {
    Ordinary,
    ForRead,
    Fresh,
    Restore(i64),
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Search {
    Documents,
    Own,
    Sync,
    Discovery,
}

// Only this live session can vouch for a TDLib path outside its download cache.
pub(super) struct Receipt {
    path: PathBuf,
    unique_id: String,
    digest: blake3::Hash,
    media: bool,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct DriveFile {
    pub id: i64,
    /// Message IDs are only unique within a chat. Zero denotes Saved Messages.
    pub chat_id: i64,
    pub mine: bool,
    /// Only self-authored, non-forwarded captions are eligible as sync metadata.
    pub caption: String,
    /// Display metadata only. The caller chooses a safe, private local destination.
    pub name: String,
    pub size: u64,
    /// Server timestamp in Unix seconds.
    pub date: i64,
    pub unique_id: String,
}

#[derive(Clone, Debug)]
pub struct DrivePage {
    pub files: Vec<DriveFile>,
    /// Pass this value unchanged into the next call, even if this page was filtered out.
    pub next: Option<i64>,
}

fn merge_catalog(mut documents: DrivePage, tagged: DrivePage) -> DrivePage {
    let next = documents.next.max(tagged.next);
    documents.files.extend(tagged.files);
    documents
        .files
        .retain(|f| next.is_none_or(|cursor| f.id >= cursor));
    documents.files.sort_by_key(|f| std::cmp::Reverse(f.id));
    documents.files.dedup_by_key(|f| f.id);
    documents.next = next;
    documents
}

fn regular_file(path: &Path) -> Result<File> {
    let mut options = OpenOptions::new();
    options.read(true);
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::{
            FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_READ,
        };
        options
            .share_mode(FILE_SHARE_READ)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT);
    }
    let file = options.open(path)?;
    let meta = file.metadata()?;
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_REPARSE_POINT;
        ensure!(
            meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT == 0,
            "Переадресованный файл недоступен"
        );
    }
    ensure!(meta.is_file(), "Требуется обычный файл");
    Ok(file)
}

// TDLib may turn spaces in long filenames into underscores. Recover only
// this exact substitution for an original NoTFS document. A caption cannot
// change any other character, extension or directory component of the name.
fn sync_basename<'a>(wire: &'a str, caption: &'a str) -> &'a str {
    let Some((header, path)) = caption.split_once('\n') else {
        return wire;
    };
    if !(header.starts_with("#TFS1 ") || header.starts_with("#TFSVersion1_"))
        || header
            .split_whitespace()
            .next_back()
            .is_none_or(|s| blake3::Hash::from_hex(s).is_err())
    {
        return wire;
    }
    let Some((_, name)) = path.rsplit_once('/') else {
        return wire;
    };
    if name.len() == wire.len()
        && !name.starts_with(' ')
        && !name.ends_with(' ')
        && name
            .bytes()
            .zip(wire.bytes())
            .all(|(a, b)| a == b || a == b' ' && b == b'_')
    {
        name
    } else {
        wire
    }
}

// Only the primary payload is eligible. A thumbnail, album cover or alternate
// stream is never an acceptable replacement, even if its length happens to match.
fn attachment(content: &Value) -> Option<(&Value, &str)> {
    let key = match kind(content) {
        "messageDocument" => "document",
        "messageVideo" => "video",
        "messageAnimation" => "animation",
        "messageAudio" => "audio",
        "messagePhoto" if kind(&content["photo"]) == "photo" => {
            let size = content["photo"]["sizes"]
                .as_array()?
                .iter()
                .filter(|s| kind(s) == "photoSize")
                .max_by_key(|s| {
                    u128::from(s["width"].as_u64().unwrap_or(0))
                        * u128::from(s["height"].as_u64().unwrap_or(0))
                })?;
            if size["width"].as_u64()? == 0 || size["height"].as_u64()? == 0 {
                return None;
            }
            return Some((&size["photo"], ""));
        }
        _ => return None,
    };
    let body = &content[key];
    if kind(body) != key {
        return None;
    }
    let name = match body.get("file_name") {
        None if key != "document" => "",
        name => name?.as_str()?,
    };
    Some((&body[key], name))
}

fn media_name<'a>(content: &Value, wire: &'a str, caption: &'a str) -> Option<&'a str> {
    multipart::hash_in_caption(caption).ok()?;
    let (_, path) = caption.split_once('\n')?;
    if !path.contains('/')
        || path.contains(['\\', ':'])
        || path.chars().any(char::is_control)
        || path
            .split('/')
            .any(|p| p.trim() != p || p.is_empty() || p.ends_with('.'))
    {
        return None;
    }
    let name = path.rsplit('/').next()?;
    if !wire.is_empty() {
        return (sync_basename(wire, caption) == name).then_some(name);
    }
    let ext = name.rsplit_once('.')?.1.to_ascii_lowercase();
    let allowed = match kind(content) {
        "messagePhoto" => matches!(
            ext.as_str(),
            "jpg" | "jpeg" | "png" | "webp" | "heic" | "avif"
        ),
        "messageVideo" => matches!(ext.as_str(), "mp4" | "m4v" | "mov" | "mkv" | "webm"),
        "messageAudio" => matches!(ext.as_str(), "mp3" | "flac" | "m4a" | "ogg" | "wav" | "aac"),
        "messageAnimation" => matches!(ext.as_str(), "gif" | "mp4"),
        _ => false,
    };
    allowed.then_some(name)
}

impl Session {
    // Forwarded messages can have a different original sender. Their enclosing
    // message must still belong to this session's selected Drive chat.
    fn drive_document(&self, chat: i64, message: &Value) -> Option<DriveFile> {
        self.document_for(chat, message, self.user)
    }

    // Private to the transport. Multipart verification uses the exact same
    // author for the catalog and every part. Never grant a write capability.
    fn document_for(&self, chat: i64, message: &Value, author: i64) -> Option<DriveFile> {
        let content = &message["content"];
        let (file, wire) = attachment(content)?;
        let id = message["id"].as_i64()?;
        let date = message["date"].as_i64()?;
        let size = file["size"].as_u64()?;
        let unique_id = file["remote"]["unique_id"].as_str()?;
        if kind(message) != "message"
            || !self.matches_scope(chat, message)
            || message["can_be_saved"] != true
            || !message["sending_state"].is_null()
            || !message["scheduling_state"].is_null()
            || !message["self_destruct_type"].is_null()
            || !message["ephemeral_content"].is_null()
            || message["self_destruct_in"].as_f64() != Some(0.0)
            || message["auto_delete_in"].as_f64() != Some(0.0)
            || kind(file) != "file"
            || file["id"].as_i64()? <= 0
            || id <= 0
            || date <= 0
            || !(1..=DOWNLOAD_LIMIT).contains(&size)
            || unique_id.is_empty()
            || name_ok(wire)
        {
            return None;
        }
        let authored = kind(&message["sender_id"]) == "messageSenderUser"
            && message["sender_id"]["user_id"] == author
            && message["forward_info"].is_null()
            && message["import_info"].is_null()
            && message["guest_bot_caller_id"].is_null()
            && message["sender_business_bot_user_id"].as_i64().unwrap_or(0) == 0
            && message["is_from_offline"] != true
            && message["via_bot_user_id"].as_i64().unwrap_or(0) == 0;

        let caption = if authored {
            content["caption"]["text"].as_str().unwrap_or_default()
        } else {
            ""
        };
        let name = if kind(content) == "messageDocument" {
            sync_basename(wire, caption)
        } else {
            media_name(content, wire, caption)?
        };
        if name_ok(name) {
            return None;
        }
        Some(DriveFile {
            id,
            chat_id: if chat == self.saved { 0 } else { chat },
            mine: authored,
            caption: caption.into(),
            size,
            date,
            unique_id: unique_id.to_owned(),
            name: if name.trim().is_empty() {
                format!("Документ-{id}")
            } else {
                name.to_owned()
            },
        })
    }

    /// One server-side document search. No traversal of unrelated chat history.
    pub fn drive_page(&mut self, before: Option<i64>) -> Result<DrivePage> {
        self.drive_search(before, "")
    }

    /// Personal, original documents in this chat only. Recent history provides
    /// a second source for new messages that Telegram hasn't indexed yet.
    pub fn drive_own_page(&mut self, before: Option<i64>, query: &str) -> Result<DrivePage> {
        self.search_at(self.drive_chat, before, query, Search::Own)
    }

    // Telegram can omit WebP documents from its document-only filter. Search
    // our own sync captions separately without that filter. Use a single shared
    // cursor so a repeated result from either stream cannot duplicate a row.
    pub fn drive_catalog(
        &mut self,
        before: Option<i64>,
        query: &str,
        own: bool,
    ) -> Result<DrivePage> {
        let mut documents = if own {
            self.drive_own_page(before, query)?
        } else {
            self.drive_search(before, query)?
        };
        documents.files = documents
            .files
            .into_iter()
            .filter_map(multipart::project)
            .collect();
        // The unfiltered General stream already includes captioned media.
        // Mixing in a second cursor can duplicate or skip rows after text-only pages.
        if (query.is_empty() && self.topics.resolve(self.drive_chat)?.topic == 1)
            || (!query.is_empty() && own)
        {
            return Ok(documents);
        }
        let tagged = if query.is_empty() {
            self.tagged_page(before, Search::Own)?
        } else {
            let mut page = self.drive_own_page(before, query)?;
            page.files = page
                .files
                .into_iter()
                .filter_map(multipart::project)
                .filter(|f| {
                    f.caption.starts_with("#TFS1 ") || f.caption.starts_with("#TFSVersion1_")
                })
                .collect();
            page
        };
        Ok(merge_catalog(documents, tagged))
    }

    fn tagged_page(&mut self, before: Option<i64>, search: Search) -> Result<DrivePage> {
        let originals = self.search_at(self.drive_chat, before, "#TFS1", search)?;
        let versions = self.search_at(self.drive_chat, before, "#TFSVersion1", search)?;
        let mut tagged = merge_catalog(originals, versions);
        tagged.files = tagged
            .files
            .into_iter()
            .filter_map(multipart::project)
            .collect();
        tagged.files.retain(|f| {
            f.mine && (f.caption.starts_with("#TFS1 ") || f.caption.starts_with("#TFSVersion1_"))
        });
        Ok(tagged)
    }

    /// Only a confirmed upload of this exact version in the active chat can
    /// supply a digest. This does not read or trust the current local source.
    pub fn drive_receipt(&self, file: &DriveFile) -> Option<String> {
        if !file.mine || file.chat_id != self.drive_target_id() || file.id <= 0 {
            return None;
        }
        self.sent_files
            .get(&(file.chat_id, file.id))
            .filter(|r| !r.media && r.unique_id == file.unique_id)
            .map(|r| r.digest.to_string())
    }

    pub fn drive_recent(&mut self) -> Result<Vec<DriveFile>> {
        Ok(self
            .recent_physical()?
            .into_iter()
            .filter_map(multipart::project)
            .collect())
    }

    fn recent_physical(&mut self) -> Result<Vec<DriveFile>> {
        self.drive_validate_target()?;
        let history = self.history_page(self.drive_chat, None, 50)?;
        ensure!(kind(&history) == "messages", "Неверный ответ истории");
        let messages = history["messages"]
            .as_array()
            .context("Нет списка документов")?;
        ensure!(messages.len() <= 50, "Неверный ответ истории");
        Ok(messages
            .iter()
            .filter_map(|m| self.drive_document(self.drive_chat, m))
            .filter(|f| f.mine)
            .collect())
    }

    /// Sync pull is limited to the account's own originals in Saved Messages.
    pub fn drive_sync_page(&mut self, before: Option<i64>) -> Result<DrivePage> {
        ensure!(
            self.drive_chat == self.saved,
            "Получение синхронизации доступно только в Избранном"
        );
        self.tagged_page(before, Search::Sync)
    }

    /// Search documents on the server in the selected authorized chat only.
    pub fn drive_search(&mut self, before: Option<i64>, query: &str) -> Result<DrivePage> {
        self.search_at(self.drive_chat, before, query, Search::Documents)
    }
    fn search_at(
        &mut self,
        chat: i64,
        before: Option<i64>,
        query: &str,
        search: Search,
    ) -> Result<DrivePage> {
        ensure!(before.is_none_or(|id| id > 0), "Неверная граница страницы");
        ensure!(!query.contains('\0'), "Неверный запрос поиска");
        let target = self.check_target(chat)?;
        // TDLib doesn't guarantee arbitrary filter combinations. In Cloud Files
        // use one criterion: documents for listing, plain text for version checks.
        // Always enforce the active chat, document type and authorship locally.
        let sender = (search == Search::Discovery)
            .then(|| json!({"@type":"messageSenderUser","user_id":self.user}));
        // An empty document search in General can return zero rows even for
        // confirmed uploads. Keep the explicit topic and select files locally.
        let documents_only = if query.is_empty() {
            target.topic_id != 1
        } else {
            !matches!(search, Search::Own | Search::Sync)
        };
        let filter = documents_only.then(|| json!({"@type":"searchMessagesFilterDocument"}));
        let page = self.client.call(
            json!({
                "@type":"searchChatMessages", "chat_id":self.wire(chat)?, "topic_id":self.topic_param(chat)?, "query":query, "sender_id":sender,
                "from_message_id":before.unwrap_or(0), "offset":0, "limit":PAGE_SIZE,
                "filter":filter
            }),
            REQUEST,
        )?;
        ensure!(
            kind(&page) == "foundChatMessages",
            "Неверная страница документов"
        );
        let messages = page["messages"]
            .as_array()
            .context("Нет списка документов")?;
        let cursor = number(&page, "next_from_message_id")?;
        ensure!(
            messages.len() <= PAGE_SIZE
                && cursor >= 0
                && before
                    .is_none_or(|id| cursor < id
                        || (cursor == id && messages.iter().all(|m| m["id"] == id))),
            "Ошибочная граница следующей страницы"
        );
        let files = messages
            .iter()
            .filter_map(|m| self.drive_document(chat, m))
            .filter(|f| search == Search::Documents || f.mine)
            .collect();
        Ok(DrivePage {
            files,
            // TDLib can return the last message as the cursor. A repeated
            // boundary-only page cannot advance. Never decrement a TDLib ID.
            next: (cursor > 0
                && Some(cursor) != before
                && !(search == Search::Own && cursor <= FIRST_SERVER_MESSAGE))
                .then_some(cursor),
        })
    }

    fn drive_message(&mut self, chat: i64, id: i64) -> Result<(DriveFile, Value)> {
        self.message_for(chat, id, Download::Ordinary)
    }

    fn check_read(&mut self, chat: i64, mode: Download) -> Result<()> {
        if let Download::Restore(author) = mode {
            ensure!(
                author > 0 && (chat != self.saved || author == self.user),
                "{FRESH}"
            );
            self.check_restore(chat)
        } else {
            self.check_target(chat).map(drop)
        }
    }

    fn message_for(&mut self, chat: i64, id: i64, mode: Download) -> Result<(DriveFile, Value)> {
        ensure!(id > 0, "Неверный ID документа");
        self.check_read(chat, mode)?;
        let message = self.client.call(
            json!({"@type":"getMessage","chat_id":self.wire(chat)?,"message_id":id}),
            REQUEST,
        )?;
        let info = match mode {
            Download::Restore(author) => {
                self.document_for(chat, &message, author).filter(|f| f.mine)
            }
            _ => self.drive_document(chat, &message),
        }
        .context(crate::protocol::Unavailable::Document)?;
        ensure!(info.id == id, "Номер документа изменился");
        let (payload, _) =
            attachment(&message["content"]).context(crate::protocol::Unavailable::Document)?;
        Ok((info, payload.clone()))
    }

    pub fn drive_info(&mut self, id: i64) -> Result<DriveFile> {
        let raw = self.drive_message(self.drive_chat, id)?.0;
        multipart::project(raw).context(FRESH)
    }

    /// A search miss isn't evidence of deletion. Accept only a null slot in
    /// a complete response for the selected chat, followed by a direct 404.
    pub fn drive_missing(&mut self, ids: &[i64]) -> Result<std::collections::BTreeSet<i64>> {
        let chat = self.drive_chat;
        self.drive_validate_target()?;
        let mut missing = std::collections::BTreeSet::new();
        for batch in ids.chunks(50) {
            ensure!(batch.iter().all(|id| *id > 0), "Неверный ID документа");
            let reply = self.client.call(
                json!({"@type":"getMessages","chat_id":self.wire(chat)?,"message_ids":batch}),
                REQUEST,
            )?;
            let items = reply["messages"]
                .as_array()
                .context("Нет списка сообщений")?;
            ensure!(
                kind(&reply) == "messages" && items.len() == batch.len(),
                "Неполный ответ Telegram"
            );
            for (&id, item) in batch.iter().zip(items) {
                if !item.is_null() {
                    ensure!(
                        kind(item) == "message"
                            && self.matches_scope(chat, item)
                            && item["id"] == id,
                        "Неверное сообщение"
                    );
                    continue;
                }
                match self.client.call(
                    json!({"@type":"getMessage","chat_id":self.wire(chat)?,"message_id":id}),
                    REQUEST,
                ) {
                    Err(e)
                        if matches!(
                            e.downcast_ref::<crate::protocol::Unavailable>(),
                            Some(crate::protocol::Unavailable::Request { code: 404, .. })
                        ) =>
                    {
                        missing.insert(id);
                    }
                    Err(e) => return Err(e),
                    Ok(_) => {}
                }
            }
        }
        Ok(missing)
    }

    pub fn drive_limit(&mut self) -> Result<u64> {
        Ok(self.drive_plan()?.1)
    }

    /// Optional presentation data. Login remains usable without a picture.
    pub fn drive_profile(&mut self) -> Result<Value> {
        let me = self.client.call(json!({"@type":"getMe"}), REQUEST)?;
        ensure!(
            kind(&me) == "user" && number(&me, "id")? == self.user_id(),
            "Unexpected account"
        );
        let name = ["first_name", "last_name"]
            .iter()
            .filter_map(|k| me[*k].as_str())
            .collect::<Vec<_>>()
            .join(" ");
        let handle = me["usernames"]["active_usernames"][0]
            .as_str()
            .unwrap_or_default();
        let avatar = self.small_photo(&me["profile_photo"]["small"]).ok();
        Ok(json!({"name":name.trim(),"username":handle,"avatar":avatar}))
    }

    fn small_photo(&mut self, photo: &Value) -> Result<String> {
        use base64::{Engine, engine::general_purpose::STANDARD};
        const MAX: u64 = 512 * 1024;
        let id = number(photo, "id")?;
        ensure!(
            id > 0 && photo["size"].as_u64().unwrap_or_default() <= MAX,
            "Photo size"
        );
        let result = self.client.call(
            json!({"@type":"downloadFile","file_id":id,
            "priority":1,"limit":MAX,"offset":0,"synchronous":true}),
            std::time::Duration::from_secs(5),
        )?;
        ensure!(
            kind(&result) == "file"
                && number(&result, "id")? == id
                && result["local"]["is_downloading_completed"] == true,
            "Photo unavailable"
        );
        let path =
            Path::new(result["local"]["path"].as_str().context("No photo")?).canonicalize()?;
        // TDLib stores small profile pictures alongside its database.
        // Never allow an arbitrary file under db or a redirected directory.
        let photos = self
            .cache
            .parent()
            .context("No profile")?
            .join("db")
            .join("profile_photos");
        ensure!(
            !self.cache.as_os_str().is_empty()
                && (path.starts_with(&self.cache) || path.parent() == Some(photos.as_path())),
            "Photo outside profile"
        );
        let mut bytes = Vec::new();
        File::open(path)?.take(MAX + 1).read_to_end(&mut bytes)?;
        ensure!(
            bytes.starts_with(&[0xff, 0xd8, 0xff]) && bytes.len() as u64 <= MAX,
            "Photo format"
        );
        Ok(STANDARD.encode(bytes))
    }

    /// Fetch account status and the matching safe per-document cap together.
    fn bool_option(&mut self, name: &str) -> Result<bool> {
        let value = self
            .client
            .call(json!({"@type":"getOption","name":name}), REQUEST)?;
        Ok(kind(&value) == "optionValueBoolean" && value["value"] == true)
    }

    pub fn drive_premium_available(&mut self) -> bool {
        self.bool_option("is_premium_available").unwrap_or(false)
    }

    pub fn drive_plan(&mut self) -> Result<(bool, u64)> {
        let premium = self.bool_option("is_premium")?;
        Ok((premium, if premium { PREMIUM_LIMIT } else { FREE_LIMIT }))
    }

    /// Send the selected file as an ordinary unencrypted document, retaining its basename.
    pub fn drive_send(&mut self, path: &Path) -> Result<DriveFile> {
        self.drive_send_caption(path, "")
    }

    pub fn drive_send_caption(&mut self, path: &Path, caption: &str) -> Result<DriveFile> {
        self.send_at(self.drive_chat, path, caption, None, &mut |_| Ok(()))
    }
    fn send_at(
        &mut self,
        chat: i64,
        path: &Path,
        caption: &str,
        envelope: Option<&[u8]>,
        checkpoint: &mut dyn FnMut(blake3::Hash) -> Result<()>,
    ) -> Result<DriveFile> {
        transfer::check()?;
        ensure!(
            !caption.contains('\0') && caption.encode_utf16().count() <= 1024,
            "Подпись документа недопустима или слишком длинна"
        );
        ensure!(
            fs::symlink_metadata(path)?.is_file(),
            "Требуется обычный файл"
        );
        let path = path.canonicalize()?;
        let name = path
            .file_name()
            .and_then(|n| n.to_str())
            .context("Неверное имя документа")?;
        ensure!(!name_ok(name), "Служебное имя архива NoTFS");
        let source = regular_file(&path)?;
        let meta = source.metadata()?;
        let limit = self.drive_limit()?;
        ensure!(
            (1..=limit).contains(&meta.len()),
            "Размер документа должен быть от 1 до {limit} байт"
        );
        let mut reader = &source;
        let mut first = [0; 8];
        let n = meta.len().min(8) as usize;
        reader.read_exact(&mut first[..n])?;
        ensure!(
            first != *b"TFSKEY01" && !name.to_ascii_lowercase().ends_with(".tfskey"),
            "Ключ восстановления NoTFS нельзя отправлять в Telegram"
        );
        let mut digest = blake3::Hasher::new();
        digest.update(&first[..n]);
        transfer::copy(reader, &mut digest)?;
        let digest = digest.finalize();
        if let Ok(expected) = multipart::hash_in_caption(caption) {
            ensure!(
                digest == expected,
                "Содержимое документа не совпадает с подписью NoTFS"
            );
        }
        if let Some(expected) = envelope {
            ensure!(
                digest == blake3::hash(expected),
                "Защищённый ключ изменился"
            );
        }
        self.writable_target(chat)?;
        let input = self.client.prepare_document(
            json!({"@type":"inputFileLocal", "path":text(&path)?}),
            meta.len(),
        )?;
        if transfer::enabled() {
            self.writable_target(chat)?;
        }
        let wire = self.wire(chat)?;
        let topic = self.topic_param(chat)?;
        // After the sync uncertainty record is written, wait for the definitive
        // send outcome. Never delete or retry a potentially accepted message.
        transfer::check()?;
        checkpoint(digest)?;
        let sent = self.client.send_document(
            json!({
                "@type":"sendMessage", "chat_id":wire, "topic_id":topic,
                "options":{"@type":"messageSendOptions", "disable_notification":true},
                "input_message_content":{"@type":"inputMessageDocument",
                    "caption":{"@type":"formattedText","text":caption,"entities":[]},
                    "document":{"@type":"inputDocument", "disable_content_type_detection":true,
                        "document":input}}
            }),
            wire,
        )?;
        let info = self
            .drive_document(chat, &sent)
            .context("Проверьте отправленный документ в выбранном чате")?;
        let after = source.metadata()?;
        ensure!(
            info.mine
                && info.caption == caption
                && info.name == name
                && info.size == meta.len()
                && meta.len() == after.len()
                && meta.modified()? == after.modified()?,
            "Документ изменился. Перед повтором проверьте выбранный чат"
        );
        // Keep only a small, process-local record. Release the read lock on return.
        if self.sent_files.len() >= 1024 {
            self.sent_files.pop_first();
        }
        self.sent_files.insert(
            (info.chat_id, info.id),
            Receipt {
                path,
                unique_id: info.unique_id.clone(),
                digest,
                media: kind(&sent["content"]) != "messageDocument",
            },
        );
        Ok(info)
    }

    /// Copy an exact, revalidated document into a new file under the caller's private cache.
    pub fn drive_download(&mut self, file: &DriveFile, dest: &Path) -> Result<()> {
        ensure!(
            file.chat_id == self.drive_target_id(),
            "Выбран другой чат. Обновите список"
        );
        if multipart::joined(file) {
            return self.join_file(file, dest, Download::Ordinary).map(drop);
        }
        self.download_at(self.drive_chat, file, dest, Download::Ordinary)
            .map(drop)
    }

    /// Read a document, including a verified upload source. The digest here
    /// is for reading only and cannot authorize freeing local disk space.
    pub fn drive_download_for_read(
        &mut self,
        file: &DriveFile,
        dest: &Path,
    ) -> Result<blake3::Hash> {
        ensure!(
            file.mine && file.chat_id == self.drive_target_id(),
            "{FRESH}"
        );
        if multipart::joined(file) {
            return self.join_file(file, dest, Download::ForRead);
        }
        self.download_at(self.drive_chat, file, dest, Download::ForRead)?
            .context(FRESH)
    }

    /// Always hydrate from Telegram. Never report a local upload source as a
    /// verified cloud copy, or ask TDLib to delete anything outside its cache.
    pub fn drive_download_fresh(&mut self, file: &DriveFile, dest: &Path) -> Result<blake3::Hash> {
        if multipart::joined(file) {
            return self.join_file(file, dest, Download::Fresh);
        }
        self.fresh_physical(file, dest)
    }

    /// Re-read uncertain deliveries and media independently of the upload path.
    /// Ordinary document acknowledgements already carry a checked upload receipt.
    pub fn drive_verify_sync(&mut self, file: &DriveFile) -> Result<()> {
        let expected = multipart::hash_in_caption(&file.caption)?;
        if self
            .sent_files
            .get(&(file.chat_id, file.id))
            .is_some_and(|r| {
                !r.media
                    && ((r.unique_id == file.unique_id && r.digest == expected)
                        || multipart::confirmed_join(file, r))
            })
        {
            return Ok(());
        }
        let dir = tempfile::tempdir_in(&self.cache)?;
        let digest = self.drive_download_fresh(file, &dir.path().join("check"))?;
        ensure!(
            digest == expected,
            "Содержимое документа не совпадает с подписью NoTFS"
        );
        Ok(())
    }

    fn fresh_physical(&mut self, file: &DriveFile, dest: &Path) -> Result<blake3::Hash> {
        ensure!(
            file.mine && file.chat_id == self.drive_target_id() && !dest.try_exists()?,
            "{FRESH}"
        );
        let chat = self.drive_chat;
        let (current, source) = self.drive_message(chat, file.id)?;
        ensure!(&current == file, "{FRESH}");
        let local = &source["local"];
        if let Some(raw) = local["path"].as_str().filter(|s| !s.is_empty()) {
            let path = Path::new(raw);
            if path.try_exists()? {
                let path = path.canonicalize()?;
                ensure!(
                    !self.cache.as_os_str().is_empty()
                        && path.starts_with(&self.cache)
                        && path.is_file()
                        && local["can_be_deleted"] == true
                        && local["is_downloading_active"] != true
                        && !self.sent_files.values().any(|r| r.path == path),
                    "{FRESH}"
                );
                let deleted = self.client.call(
                    json!({"@type":"deleteFile","file_id":number(&source,"id")?}),
                    REQUEST,
                )?;
                ensure!(kind(&deleted) == "ok" && !path.try_exists()?, "{FRESH}");
            }
        } else {
            ensure!(local["downloaded_size"] == 0, "{FRESH}");
        }
        self.download_checked(chat, file, &source, dest, Download::Fresh)?
            .context(FRESH)
    }

    fn download_at(
        &mut self,
        chat: i64,
        file: &DriveFile,
        dest: &Path,
        mode: Download,
    ) -> Result<Option<blake3::Hash>> {
        ensure!(!dest.try_exists()?, "Файл назначения уже существует");
        let (current, source) = self.message_for(chat, file.id, mode)?;
        ensure!(&current == file, "Документ изменился. Обновите список");
        self.download_checked(chat, file, &source, dest, mode)
    }

    fn download_checked(
        &mut self,
        chat: i64,
        file: &DriveFile,
        source: &Value,
        dest: &Path,
        mode: Download,
    ) -> Result<Option<blake3::Hash>> {
        let fresh = mode == Download::Fresh;
        let parent = dest.parent().context("Нет каталога назначения")?;
        let mut temp = NamedTempFile::new_in(parent)?;
        let id = number(source, "id")?;
        self.check_read(chat, mode)?;
        let result = self.client.download_document(id, file.size)?;
        let local = &result["local"];
        ensure!(
            kind(&result) == "file"
                && result["id"] == id
                && result["size"] == file.size
                && result["remote"]["unique_id"] == file.unique_id
                && local["is_downloading_completed"] == true,
            "Загрузка не завершена или документ изменился"
        );
        let path = Path::new(local["path"].as_str().context("Нет файла TDLib")?)
            .canonicalize()
            .context("Локальная копия недоступна. Обновите подключение и повторите загрузку")?;
        let receipt = self
            .sent_files
            .get(&(file.chat_id, file.id))
            .filter(|r| r.unique_id == file.unique_id);
        let is_original = receipt.is_some_and(|r| r.path == path);
        let cache = self.recovery_cache.as_ref().unwrap_or(&self.cache);
        let in_cache = !cache.as_os_str().is_empty() && path.starts_with(cache);
        if self.recovery_cache.is_some() {
            ensure!(
                matches!(mode, Download::Restore(_)) && in_cache && !is_original,
                "{FRESH}"
            );
        }
        ensure!(!fresh || in_cache && !is_original, "{FRESH}");
        ensure!(
            in_cache || is_original,
            "TDLib вернула неизвестный локальный файл. Обновите подключение и повторите загрузку"
        );
        let input = regular_file(&path)?;
        ensure!(
            input.metadata()?.len() == file.size,
            "Неверный размер документа"
        );
        let declared = multipart::hash_in_caption(&file.caption).ok();
        let hash = if mode != Download::Ordinary || receipt.is_some() || declared.is_some() {
            // Hash the bytes that actually reach the temporary file, so even
            // same-size changes to a recently uploaded original are detected.
            let mut reader = input.take(file.size + 1);
            let mut digest = blake3::Hasher::new();
            let mut buf = vec![0; 128 * 1024];
            loop {
                transfer::check()?;
                let n = reader.read(&mut buf)?;
                if n == 0 {
                    break;
                }
                digest.update(&buf[..n]);
                temp.write_all(&buf[..n])?;
            }
            let hash = digest.finalize();
            ensure!(
                digest.count() == file.size && receipt.is_none_or(|r| hash == r.digest),
                "Локальный файл изменился. Обновите подключение и повторите загрузку"
            );
            ensure!(
                declared.is_none_or(|expected| expected == hash),
                "Содержимое документа не совпадает с подписью NoTFS"
            );
            Some(hash)
        } else {
            ensure!(
                transfer::copy(input.take(file.size + 1), &mut temp)? == file.size,
                "Размер документа изменился"
            );
            None
        };
        temp.as_file().sync_all()?;
        self.check_read(chat, mode)?;
        transfer::check()?;
        temp.persist_noclobber(dest).map_err(|e| e.error)?;
        if in_cache
            && !is_original
            && (fresh || source["local"]["downloaded_size"] == 0)
            && local["can_be_deleted"] == true
        {
            let _ = self
                .client
                .call(json!({"@type":"deleteFile", "file_id":id}), REQUEST);
        }
        Ok(hash)
    }
}

#[cfg(test)]
mod tests {
    use std::{cell::RefCell, collections::VecDeque, path::PathBuf, rc::Rc, time::Duration};

    use super::*;
    use crate::protocol::{Client, Wire};

    const ME: i64 = 123;
    const NAME: &str = "Смета 2026.pdf";
    type Sent = Rc<RefCell<Vec<Value>>>;

    struct Fake {
        replies: RefCell<VecDeque<Value>>,
        requests: Sent,
    }

    impl Wire for Fake {
        fn send(&self, req: &Value) -> Result<()> {
            self.requests.borrow_mut().push(req.clone());
            Ok(())
        }

        fn receive(&self, _: Duration) -> Result<Option<Value>> {
            let mut item = self.replies.borrow_mut().pop_front()
                .unwrap_or_else(||json!({"@type":"updateAuthorizationState","authorization_state":{"@type":"authorizationStateClosed"}}));
            if !kind(&item).starts_with("update") {
                item["@extra"] = json!(self.requests.borrow().len());
            }
            Ok(Some(item))
        }
    }

    fn fake(replies: Vec<Value>) -> (Session, Sent) {
        let requests = Sent::default();
        let wire = Fake {
            replies: RefCell::new(replies.into()),
            requests: requests.clone(),
        };
        (
            Session {
                client: Client::new(wire),
                user: ME,
                saved: ME,
                drive_chat: ME,
                topics: Default::default(),
                cache: PathBuf::new(),
                recovery_cache: None,
                sent_files: Default::default(),
            },
            requests,
        )
    }

    fn message(id: i64) -> Value {
        json!({
            "@type":"message","id":id,"chat_id":ME,"date":1000,"can_be_saved":true,
            "sender_id":{"@type":"messageSenderUser","user_id":ME},
            "auto_delete_in":0.0,"self_destruct_in":0.0,
            "content":{"@type":"messageDocument","document":{"@type":"document","file_name":NAME,
                "document":{"@type":"file","id":44,"size":3,"remote":{"unique_id":"uid"},
                    "local":{"downloaded_size":0}}}}
        })
    }

    fn tagged_media(media: &str, name: &str) -> Value {
        let mut reply = message(77);
        let file = reply["content"]["document"]["document"].clone();
        let caption = format!("#TFS1 {}\nProject/files/{name}", blake3::hash(b"abc"));
        let mut body = json!({"@type":media,"file_name":name});
        if media == "photo" {
            let mut small = file.clone();
            small["id"] = json!(12);
            body = json!({"@type":"photo","sizes":[
                {"@type":"photoSize","width":1200,"height":800,"photo":file},
                {"@type":"photoSize","width":90,"height":60,"photo":small}
            ]});
        } else {
            body[media] = file;
        }
        let ty = format!("message{}{}", media[..1].to_uppercase(), &media[1..]);
        reply["content"] = json!({"@type":ty,"caption":{"@type":"formattedText","text":caption}});
        reply["content"][media] = body;
        reply
    }

    #[test]
    fn tagged_delivery_and_history_use_the_same_original() -> Result<()> {
        let dir = tempfile::tempdir()?;
        for (media, name) in [
            ("document", "a.pdf"),
            ("video", "clip@12-16-42.mp4"),
            ("photo", "still.jpg"),
            ("audio", "track.mp3"),
            ("animation", "loop.gif"),
        ] {
            let path = dir.path().join(name);
            fs::write(&path, b"abc")?;
            let reply = tagged_media(media, name);
            let caption = reply["content"]["caption"]["text"].as_str().unwrap();
            let (mut client, _) = fake(vec![
                json!({"@type":"optionValueBoolean","value":false}),
                saved(),
                json!({"@type":"message","chat_id":ME,"id":2}),
                json!({"@type":"updateMessageSendSucceeded","old_message_id":2,"message":reply}),
                saved(),
                reply.clone(),
            ]);
            let mut pending = false;
            let info = client.send_at(ME, &path, caption, None, &mut |_| {
                pending = true;
                Ok(())
            })?;
            assert!(pending);
            let (current, file) = client.drive_message(ME, 77)?;
            assert_eq!(current, info);
            assert_eq!(current.name, name);
            assert_eq!(file["id"], 44);
            let mut group = reply;
            group["chat_id"] = json!(-5);
            assert_eq!(client.drive_document(-5, &group).unwrap().chat_id, -5);
        }
        Ok(())
    }

    #[test]
    fn media_requires_original_sender_safe_path_and_consistent_name() {
        let (client, _) = fake(vec![]);
        for (media, name) in [("photo", "a.jpg"), ("video", "clip.mp4")] {
            let msg = tagged_media(media, name);
            assert!(client.drive_document(ME, &msg).is_some());
            for (field, value) in [
                ("/content/caption/text", json!("private")),
                (
                    "/content/caption/text",
                    json!(format!("#TFS1 {}\nProject/../{name}", blake3::hash(b"abc"))),
                ),
                ("/sender_id/user_id", json!(9_999)),
                ("/auto_delete_in", json!(30)),
            ] {
                let mut bad = msg.clone();
                *bad.pointer_mut(field).unwrap() = value;
                assert!(client.drive_document(ME, &bad).is_none());
            }
        }
        let mut changed = tagged_media("video", "clip.mp4");
        changed["content"]["video"]["file_name"] = json!("other.mp4");
        assert!(client.drive_document(ME, &changed).is_none());
        assert!(
            client
                .drive_document(ME, &tagged_media("photo", "image.exe"))
                .is_none()
        );
    }

    #[test]
    fn sync_history_counts_filtered_messages_but_not_the_repeated_cursor() -> Result<()> {
        let mut text = message(8);
        text["content"] = json!({"@type":"messageText"});
        let (mut client, sent) = fake(vec![
            saved(),
            json!({"@type":"messages","messages":[message(9),text,message(7)]}),
            saved(),
            json!({"@type":"messages","messages":[message(7)]}),
        ]);
        let ((files, next), count) = client.restore_page_counted(0, Some(9))?;
        assert_eq!((next, count), (Some(7), 2));
        assert_eq!(files.len(), 1);
        assert_eq!(files[0].1.id, 7);
        let ((files, end), count) = client.restore_page_counted(0, next)?;
        assert!(files.is_empty());
        assert_eq!((end, count), (None, 0));
        assert_eq!(sent.borrow()[3]["from_message_id"], 7);
        Ok(())
    }

    #[test]
    fn member_can_read_originals_without_becoming_a_sync_target() -> Result<()> {
        let chat = json!({"@type":"chat","id":-5,"title":"Shared","chat_lists":[{"@type":"chatListMain"}],
            "message_auto_delete_time":0,"has_protected_content":false,"type":{"@type":"chatTypeBasicGroup","basic_group_id":5}});
        let group = json!({"@type":"basicGroup","id":5,"is_active":true,"status":{"@type":"chatMemberStatusMember"}});
        let mut doc = message(7);
        doc["chat_id"] = json!(-5);
        doc["sender_id"]["user_id"] = json!(888);
        doc["content"]["caption"] = json!({"text":"#TFS1 hash\nTest/name"});
        let mut forward = doc.clone();
        forward["id"] = json!(6);
        forward["forward_info"] = json!({});
        let (mut client, sent) = fake(vec![
            chat.clone(),
            group.clone(),
            json!({"@type":"messages","messages":[doc.clone(),forward]}),
            chat.clone(),
            group.clone(),
            doc,
            chat,
            group,
        ]);
        let (files, next) = client.restore_page(-5, None)?;
        assert_eq!(next, Some(6));
        assert_eq!(files.len(), 1);
        assert_eq!(files[0].0, 888);
        assert!(!files[0].1.mine);
        assert!(client.restore_info(-5, 777, 7).is_err());
        assert!(client.drive_select(-5).is_err());
        assert!(client.restore_page(888, None).is_err());
        assert_eq!(client.drive_target_id(), 0);
        assert!(!sent.borrow().iter().any(|q| q["@type"] == "sendMessage"));
        Ok(())
    }

    #[test]
    fn original_sync_names_survive_telegram_space_replacement() {
        let (client, _) = fake(vec![]);
        let mut msg = message(7);
        let wire = "Что_делать_если_Secure_Boot_препятствует_загрузке.txt";
        let original = wire.replace('_', " ");
        msg["content"]["document"]["file_name"] = json!(wire);
        let hash = blake3::hash(b"abc");
        for prefix in [
            format!("#TFS1 {hash}"),
            format!("#TFSVersion1_1 2 {hash} {hash}"),
        ] {
            msg["content"]["caption"]["text"] = json!(format!("{prefix}\nTest/sub/{original}"));
            assert_eq!(client.drive_document(ME, &msg).unwrap().name, original);
        }
        msg["forward_info"] = json!({});
        assert_eq!(client.drive_document(ME, &msg).unwrap().name, wire);
        assert_eq!(
            sync_basename(wire, &format!("#TFS1 {hash}\nTest/sub/other.txt")),
            wire
        );
        assert_eq!(
            sync_basename("two_words.txt", "other\na/two words.txt"),
            "two_words.txt"
        );
    }

    fn complete(path: &Path) -> Value {
        json!({"@type":"file","id":44,"size":3,"remote":{"unique_id":"uid"},"local":{
            "path":path,"is_downloading_completed":true,"can_be_deleted":true}})
    }

    fn saved() -> Value {
        json!({"@type":"chat","id":ME,"type":{"@type":"chatTypePrivate","user_id":ME},
            "message_auto_delete_time":0})
    }

    mod targets;
    mod transfers;

    #[test]
    fn verify_missing_requires_both_null_and_direct_404() -> Result<()> {
        let reply = json!({"@type":"messages","messages":[null,message(2)]});
        let (mut client, _) = fake(vec![
            saved(),
            reply.clone(),
            json!({"@type":"error","code":404,"message":"Not found"}),
        ]);
        assert_eq!(
            client.drive_missing(&[1, 2])?,
            std::collections::BTreeSet::from([1])
        );
        let (mut client, _) = fake(vec![saved(), reply.clone(), message(1)]);
        assert!(client.drive_missing(&[1, 2])?.is_empty());
        let (mut client, _) = fake(vec![
            saved(),
            reply.clone(),
            json!({"@type":"error","code":500,"message":"Offline"}),
        ]);
        assert!(client.drive_missing(&[1, 2]).is_err());
        let (mut client, _) = fake(vec![saved(), reply]);
        assert!(client.drive_missing(&[1, 2, 3]).is_err());
        Ok(())
    }

    #[test]
    fn catalog_merges_sync_captions_without_skipping_pages() -> Result<()> {
        let (client, _) = fake(vec![]);
        let doc = |id| client.drive_document(ME, &message(id)).unwrap();
        let docs = DrivePage {
            files: vec![doc(10), doc(6), doc(3)],
            next: Some(2),
        };
        let tagged = DrivePage {
            files: vec![doc(10), doc(8)],
            next: Some(5),
        };
        let merged = merge_catalog(docs, tagged);
        assert_eq!(merged.next, Some(5));
        assert_eq!(
            merged.files.iter().map(|f| f.id).collect::<Vec<_>>(),
            [10, 8, 6]
        );
        Ok(())
    }

    #[test]
    fn altered_photo_and_video_are_never_committed_even_at_original_size() -> Result<()> {
        for (media, name) in [
            ("document", "sample.txt"),
            ("photo", "sample.jpeg"),
            ("video", "sample.mp4"),
            ("audio", "sample.mp3"),
            ("animation", "sample.gif"),
        ] {
            let dir = tempfile::tempdir()?;
            let cache = dir.path().join("cache");
            fs::create_dir(&cache)?;
            let remote = cache.join("download");
            let dest = dir.path().join("restored");
            let msg = tagged_media(media, name);
            let mut replies = Vec::new();
            for valid in [false, false, true] {
                replies.extend([saved(), msg.clone(), saved(), complete(&remote)]);
                if valid {
                    replies.extend([saved(), json!({"@type":"ok"})]);
                }
            }
            let (mut client, requests) = fake(replies);
            client.cache = cache.canonicalize()?;
            let info = client.drive_document(ME, &msg).unwrap();
            fs::write(&remote, b"xyz")?;
            assert!(client.drive_verify_sync(&info).is_err());
            assert!(client.drive_download(&info, &dest).is_err());
            assert!(!dest.exists());
            fs::write(&remote, b"abc")?;
            client.drive_download(&info, &dest)?;
            assert_eq!(fs::read(dest)?, b"abc");
            assert!(
                requests
                    .borrow()
                    .iter()
                    .filter(|r| kind(r) == "downloadFile")
                    .all(|r| r["file_id"] == 44)
            );
        }
        Ok(())
    }

    #[test]
    fn fresh_download_rejects_the_upload_source_and_never_uses_an_uncleared_cache() -> Result<()> {
        let dir = tempfile::tempdir()?;
        let cache = dir.path().join("tdlib");
        fs::create_dir(&cache)?;
        let origin = dir.path().join(NAME);
        let old = cache.join("old");
        let new = cache.join("new");
        let copy = dir.path().join("copy");
        fs::write(&origin, b"abc")?;
        fs::write(&old, b"old")?;
        fs::write(&new, b"abc")?;
        let mut local = message(77);
        local["content"]["document"]["document"]["local"] = complete(&origin)["local"].clone();
        let mut stale = message(77);
        stale["content"]["document"]["document"]["local"] = complete(&old)["local"].clone();
        let (mut client, sent) = fake(vec![
            saved(),
            local.clone(),
            saved(),
            stale,
            json!({"@type":"ok"}),
            saved(),
            local,
            saved(),
            complete(&new),
            saved(),
            json!({"@type":"ok"}),
        ]);
        client.cache = cache.canonicalize()?;
        let file = client.drive_document(ME, &message(77)).unwrap();
        assert!(client.drive_download_fresh(&file, &copy).is_err());
        assert!(sent.borrow().iter().all(|q| kind(q) != "deleteFile"));
        assert_eq!(fs::read(&origin)?, b"abc");
        assert!(client.drive_download_fresh(&file, &copy).is_err());
        assert!(sent.borrow().iter().all(|q| kind(q) != "downloadFile"));
        assert_eq!(kind(sent.borrow().last().unwrap()), "deleteFile");
        assert!(!copy.exists());
        fs::remove_file(origin)?;
        let digest = client.drive_download_fresh(&file, &copy)?;
        assert_eq!(digest, blake3::hash(b"abc"));
        assert_eq!(fs::read(copy)?, b"abc");
        assert_eq!(
            sent.borrow()
                .iter()
                .filter(|q| kind(q) == "downloadFile")
                .count(),
            1
        );
        Ok(())
    }

    #[test]
    fn paginates_saved_documents_including_forwards_and_skipping_protected_files() -> Result<()> {
        let mut forward = message(100);
        forward["sender_id"]["user_id"] = json!(456);
        forward["forward_info"] = json!({"@type":"messageForwardInfo"});
        let mut other = message(99);
        other["chat_id"] = json!(456);
        let mut ttl = message(98);
        ttl["self_destruct_type"] = json!({"@type":"messageSelfDestructTypeTimer"});
        let mut internal = message(97);
        internal["content"]["document"]["file_name"] =
            json!("tfs-0123456789abcdef0123456789abcdef-s-42.bin");
        let mut protected = message(96);
        protected["can_be_saved"] = json!(false);
        let (mut client, sent) = fake(vec![
            saved(),
            json!({"@type":"foundChatMessages","messages":[forward,other,ttl,internal,protected],"next_from_message_id":95}),
            saved(),
            json!({"@type":"foundChatMessages","messages":[message(95)],"next_from_message_id":0}),
        ]);
        let first = client.drive_page(None)?;
        assert_eq!(sent.borrow().len(), 2);
        assert_eq!(first.files.len(), 1);
        assert_eq!(first.files[0].id, 100);
        assert_eq!(first.next, Some(95));
        let second = client.drive_page(first.next)?;
        assert_eq!(second.files[0].id, 95);
        assert_eq!(second.next, None);
        let sent = sent.borrow();
        assert_eq!(sent[3]["from_message_id"], 95);
        assert!(
            sent.iter()
                .skip(1)
                .step_by(2)
                .all(|q| kind(q) == "searchChatMessages"
                    && q["chat_id"] == ME
                    && kind(&q["filter"]) == "searchMessagesFilterDocument")
        );
        Ok(())
    }

    #[test]
    fn premium_offer_requires_explicit_availability() {
        let (mut client, sent) = fake(vec![
            json!({"@type":"optionValueEmpty"}),
            json!({"@type":"optionValueBoolean","value":false}),
            json!({"@type":"optionValueBoolean","value":true}),
        ]);
        assert!(!client.drive_premium_available());
        assert!(!client.drive_premium_available());
        assert!(client.drive_premium_available());
        assert!(
            sent.borrow()
                .iter()
                .all(|q| q["name"] == "is_premium_available")
        );
    }

    #[test]
    fn sends_empty_content_as_one_nonempty_verified_catalog() -> Result<()> {
        let temp = tempfile::tempdir()?;
        let path = temp.path().join(NAME);
        fs::write(&path, [])?;
        let caption = format!("#TFS1 {}\nWork/{NAME}", blake3::hash(b""));
        let data = serde_json::to_vec(&(NAME, &caption, 0, Vec::<u8>::new()))?;
        let mut posted = message(77);
        posted["content"]["document"]["file_name"] =
            json!(format!("{}.tfsjoin", blake3::hash(&data)));
        posted["content"]["document"]["document"]["size"] = json!(data.len());
        posted["content"]["caption"]["text"] = json!(format!("#TFSJoin1 0\n{NAME}\n{caption}"));
        let (mut client, sent) = fake(vec![
            json!({"@type":"optionValueBoolean","value":false}),
            json!({"@type":"optionValueBoolean","value":false}),
            saved(),
            json!({"@type":"message","chat_id":ME,"id":2}),
            json!({"@type":"updateMessageSendSucceeded","old_message_id":2,"message":posted}),
        ]);
        client.cache = temp.path().to_path_buf();
        let mut intents = 0;
        let result = client.drive_send_sync(&path, &caption, &mut || {
            intents += 1;
            Ok(())
        })?;
        assert_eq!(intents, 1);
        assert_eq!(result.size, 0);
        assert_eq!(result.name, NAME);
        client.drive_verify_sync(&result)?;
        assert_eq!(
            sent.borrow()
                .iter()
                .filter(|v| kind(v) == "sendMessage")
                .count(),
            1
        );
        Ok(())
    }

    #[test]
    fn sends_original_document_after_premium_and_chat_checks() -> Result<()> {
        let dir = tempfile::tempdir()?;
        let path = dir.path().join(NAME);
        fs::write(&path, b"abc")?;
        let (mut client, sent) = fake(vec![
            json!({"@type":"optionValueBoolean","value":true}),
            json!({"@type":"optionValueEmpty"}),
            json!({"@type":"optionValueBoolean","value":false}),
            saved(),
            json!({"@type":"message","chat_id":ME,"id":2}),
            json!({"@type":"updateMessageSendAcknowledged","chat_id":ME,"message_id":2}),
            json!({"@type":"updateMessageSendSucceeded","old_message_id":2,"message":message(77)}),
        ]);
        assert_eq!(client.drive_plan()?, (true, 3_990_000_000));
        assert_eq!(client.drive_plan()?, (false, 1_990_000_000));
        let result = client.drive_send(&path)?;
        assert_eq!((result.id, result.name.as_str()), (77, NAME));
        let sent = sent.borrow();
        assert_eq!(sent[2]["name"], "is_premium");
        assert_eq!(sent[4]["chat_id"], ME);
        assert_eq!(kind(&sent[4]), "sendMessage");
        let inner = &sent[4]["input_message_content"]["document"];
        assert_eq!(kind(inner), "inputDocument");
        assert_eq!(inner["disable_content_type_detection"], true);
        assert_eq!(inner["document"]["path"], text(&path.canonicalize()?)?);
        Ok(())
    }

    #[test]
    fn verifies_identity_before_transfer_and_rejects_an_unknown_original() -> Result<()> {
        let dir = tempfile::tempdir()?;
        let file = dir.path().join(NAME);
        let dest = dir.path().join("download");
        fs::write(&file, b"new")?;
        let mut replaced = message(77);
        replaced["content"]["document"]["document"]["remote"]["unique_id"] = json!("changed");
        let (mut client, sent) = fake(vec![
            saved(),
            message(77),
            saved(),
            replaced,
            saved(),
            message(77),
            saved(),
            complete(&file),
        ]);
        client.cache = dir.path().canonicalize()?.join("cache");
        let info = client.drive_info(77)?;
        assert!(client.drive_download(&info, &dest).is_err());
        assert_eq!(sent.borrow().len(), 4);
        assert!(client.drive_download(&info, &dest).is_err());
        assert!(!dest.exists());
        assert!(sent.borrow().iter().all(|q| kind(q) != "deleteFile"));
        assert_eq!(fs::read(file)?, b"new");
        Ok(())
    }

    #[test]
    fn immediate_open_requires_the_original_upload_digest_and_never_deletes_the_source()
    -> Result<()> {
        let dir = tempfile::tempdir()?;
        let original = dir.path().join(NAME);
        fs::write(&original, b"abc")?;
        let cache = dir.path().join("tdlib");
        fs::create_dir(&cache)?;
        let fresh = cache.join("download");
        fs::write(&fresh, b"abc")?;
        let mut local = message(77);
        local["content"]["document"]["document"]["local"] = complete(&original)["local"].clone();
        let (mut client, sent) = fake(vec![
            json!({"@type":"optionValueBoolean","value":false}),
            saved(),
            json!({"@type":"message","chat_id":ME,"id":2}),
            json!({"@type":"updateMessageSendSucceeded","old_message_id":2,"message":message(77)}),
            saved(),
            local,
            saved(),
            message(77),
            saved(),
            complete(&original),
            saved(),
            saved(),
            message(77),
            saved(),
            complete(&original),
            saved(),
            message(77),
            saved(),
            complete(&fresh),
            saved(),
            json!({"@type":"ok"}),
        ]);
        client.cache = cache.canonicalize()?;
        let file = client.drive_send(&original)?;
        assert_eq!(
            client.drive_receipt(&file),
            Some(blake3::hash(b"abc").to_string())
        );
        for other in [
            DriveFile {
                id: 78,
                ..file.clone()
            },
            DriveFile {
                chat_id: -7,
                ..file.clone()
            },
            DriveFile {
                mine: false,
                ..file.clone()
            },
            DriveFile {
                unique_id: "changed".into(),
                ..file.clone()
            },
        ] {
            assert!(client.drive_receipt(&other).is_none());
        }
        let opened = dir.path().join("opened");
        assert!(client.drive_download_fresh(&file, &opened).is_err());
        assert!(!opened.exists());
        assert_eq!(
            client.drive_download_for_read(&file, &opened)?,
            blake3::hash(b"abc")
        );
        assert_eq!(fs::read(opened)?, b"abc");
        fs::write(&original, b"xyz")?;
        let retry = dir.path().join("retry");
        assert!(client.drive_download_for_read(&file, &retry).is_err());
        assert!(!retry.exists());
        assert!(sent.borrow().iter().all(|q| kind(q) != "deleteFile"));
        assert_eq!(fs::read(&original)?, b"xyz");
        fs::remove_file(original)?;
        client.drive_download(&file, &retry)?;
        assert_eq!(fs::read(retry)?, b"abc");
        Ok(())
    }

    #[test]
    fn downloads_once_and_only_releases_new_cached_bytes() -> Result<()> {
        let dir = tempfile::tempdir()?;
        let cache = dir.path().join("cache");
        fs::create_dir(&cache)?;
        let doc = cache.join(NAME);
        let dest = dir.path().join("copy");
        fs::write(&doc, b"abc")?;
        let mut previous = message(77);
        previous["content"]["document"]["document"]["local"]["downloaded_size"] = json!(3);
        let (mut client, sent) = fake(vec![
            saved(),
            message(77),
            saved(),
            message(77),
            saved(),
            complete(&doc),
            saved(),
            json!({"@type":"ok"}),
            saved(),
            previous,
            saved(),
            complete(&doc),
            saved(),
        ]);
        client.cache = cache.canonicalize()?;
        let info = client.drive_info(77)?;
        client.drive_download(&info, &dest)?;
        assert!(client.drive_download(&info, &dest).is_err());
        assert_eq!(fs::read(&dest)?, b"abc");
        assert_eq!(
            client.drive_download_for_read(&info, &dir.path().join("again"))?,
            blake3::hash(b"abc")
        );
        let sent = sent.borrow();
        assert_eq!(sent.iter().filter(|q| kind(q) == "deleteFile").count(), 1);
        assert_eq!(kind(&sent[7]), "deleteFile");
        assert_eq!(sent[7]["file_id"], 44);
        Ok(())
    }
}
