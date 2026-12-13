//! Ordinary, unencrypted Telegram documents. Never treat a remote name as a path.
use std::fs::{self, File, OpenOptions};
use std::io::{self, Read, Write};
use std::path::{Path, PathBuf};

use anyhow::{Context, Result, ensure};
use serde_json::{Value, json};
use tempfile::NamedTempFile;

use super::{REQUEST, Session, TRANSFER, kind, name_ok, number, protocol, text};

const FREE_LIMIT: u64 = 1_990_000_000;
const PREMIUM_LIMIT: u64 = 3_990_000_000;
// A free account can download a document posted by a Premium user.
const DOWNLOAD_LIMIT: u64 = 8_000 * 524_288;
const PAGE_SIZE: usize = 50;

// Only this live session can vouch for a TDLib path outside its download cache.
pub(super) struct Receipt {
    path: PathBuf,
    unique_id: String,
    digest: blake3::Hash,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct DriveFile {
    pub id: i64,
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

impl Session {
    // Forwarded messages can have a different original sender. Their enclosing
    // message must still belong to this session's own private Saved Messages.
    fn drive_document(&self, message: &Value) -> Option<DriveFile> {
        let content = &message["content"];
        let document = &content["document"];
        let file = &document["document"];
        let id = message["id"].as_i64()?;
        let date = message["date"].as_i64()?;
        let size = file["size"].as_u64()?;
        let unique_id = file["remote"]["unique_id"].as_str()?;
        let name = document["file_name"].as_str()?;
        if kind(message) != "message"
            || self.saved != self.user
            || message["chat_id"] != self.saved
            || message["can_be_saved"] != true
            || !message["sending_state"].is_null()
            || !message["scheduling_state"].is_null()
            || !message["self_destruct_type"].is_null()
            || !message["ephemeral_content"].is_null()
            || message["self_destruct_in"].as_f64() != Some(0.0)
            || message["auto_delete_in"].as_f64() != Some(0.0)
            || kind(content) != "messageDocument"
            || kind(document) != "document"
            || kind(file) != "file"
            || file["id"].as_i64()? <= 0
            || id <= 0
            || date <= 0
            || !(1..=DOWNLOAD_LIMIT).contains(&size)
            || unique_id.is_empty()
            || name_ok(name)
        {
            return None;
        }
        Some(DriveFile {
            id,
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
        ensure!(before.is_none_or(|id| id > 0), "Неверная граница страницы");
        let page = self.client.call(
            json!({
                "@type":"searchChatMessages", "chat_id":self.saved, "query":"",
                "from_message_id":before.unwrap_or(0), "offset":0, "limit":PAGE_SIZE,
                "filter":{"@type":"searchMessagesFilterDocument"}
            }),
            REQUEST,
        )?;
        ensure!(
            kind(&page) == "foundChatMessages",
            "Неверная страница Избранного"
        );
        let messages = page["messages"]
            .as_array()
            .context("Нет списка документов")?;
        let cursor = number(&page, "next_from_message_id")?;
        ensure!(
            messages.len() <= PAGE_SIZE && cursor >= 0 && before.is_none_or(|id| cursor < id),
            "Ошибочная граница следующей страницы"
        );
        let files = messages
            .iter()
            .filter_map(|m| self.drive_document(m))
            .collect();
        Ok(DrivePage {
            files,
            next: (cursor > 0).then_some(cursor),
        })
    }

    fn drive_message(&mut self, id: i64) -> Result<(DriveFile, Value)> {
        ensure!(id > 0, "Неверный ID документа");
        let mut message = self.client.call(
            json!({"@type":"getMessage","chat_id":self.saved,"message_id":id}),
            REQUEST,
        )?;
        let info = self
            .drive_document(&message)
            .context("Документ недоступен в Избранном")?;
        ensure!(info.id == id, "Номер документа изменился");
        Ok((info, message["content"]["document"]["document"].take()))
    }

    pub fn drive_info(&mut self, id: i64) -> Result<DriveFile> {
        Ok(self.drive_message(id)?.0)
    }

    pub fn drive_limit(&mut self) -> Result<u64> {
        let premium = self
            .client
            .call(json!({"@type":"getOption","name":"is_premium"}), REQUEST)?;
        Ok(
            if kind(&premium) == "optionValueBoolean" && premium["value"] == true {
                PREMIUM_LIMIT
            } else {
                FREE_LIMIT
            },
        )
    }

    /// Send the selected file as an ordinary unencrypted document, retaining its basename.
    pub fn drive_send(&mut self, path: &Path) -> Result<DriveFile> {
        ensure!(
            fs::symlink_metadata(path)?.is_file(),
            "Требуется обычный файл"
        );
        let path = path.canonicalize()?;
        let name = path
            .file_name()
            .and_then(|n| n.to_str())
            .context("Неверное имя документа")?;
        ensure!(!name_ok(name), "Служебное имя архива TFS");
        let source = regular_file(&path)?;
        let meta = source.metadata()?;
        let limit = self.drive_limit()?;
        ensure!(
            (1..=limit).contains(&meta.len()),
            "Размер документа должен быть от 1 до {limit} байт"
        );
        let digest = blake3::Hasher::new().update_reader(&source)?.finalize();
        let chat = self
            .client
            .call(json!({"@type":"getChat","chat_id":self.saved}), REQUEST)?;
        ensure!(
            protocol::saved_id(&chat, self.user)? == self.saved,
            "Изменился чат"
        );
        let sent = self.client.send_document(
            json!({
                "@type":"sendMessage", "chat_id":self.saved,
                "options":{"@type":"messageSendOptions", "disable_notification":true},
                "input_message_content":{"@type":"inputMessageDocument",
                    "document":{"@type":"inputDocument", "disable_content_type_detection":true,
                        "document":{"@type":"inputFileLocal", "path":text(&path)?}}}
            }),
            self.saved,
        )?;
        let info = self
            .drive_document(&sent)
            .context("Проверьте отправленный документ в Избранном")?;
        let after = source.metadata()?;
        ensure!(
            kind(&sent["sender_id"]) == "messageSenderUser"
                && sent["sender_id"]["user_id"] == self.user
                && sent["forward_info"].is_null()
                && info.name == name
                && info.size == meta.len()
                && meta.len() == after.len()
                && meta.modified()? == after.modified()?,
            "Документ изменился. Перед повтором проверьте Избранное"
        );
        // Keep only a small, process-local record. Release the read lock on return.
        if self.sent_files.len() >= 1024 {
            self.sent_files.pop_first();
        }
        self.sent_files.insert(
            info.id,
            Receipt {
                path,
                unique_id: info.unique_id.clone(),
                digest,
            },
        );
        Ok(info)
    }

    /// Copy an exact, revalidated document into a new file under the caller's private cache.
    pub fn drive_download(&mut self, file: &DriveFile, dest: &Path) -> Result<()> {
        ensure!(!dest.try_exists()?, "Файл назначения уже существует");
        let parent = dest.parent().context("Нет каталога назначения")?;
        let mut temp = NamedTempFile::new_in(parent)?;
        let (current, source) = self.drive_message(file.id)?;
        ensure!(&current == file, "Документ изменился. Обновите список");
        let id = number(&source, "id")?;
        let result = self.client.call(
            json!({"@type":"downloadFile", "file_id":id,
            "priority":16, "offset":0, "limit":file.size, "synchronous":true}),
            TRANSFER,
        )?;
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
            .get(&file.id)
            .filter(|r| r.unique_id == file.unique_id);
        let is_original = receipt.is_some_and(|r| r.path == path);
        let in_cache = !self.cache.as_os_str().is_empty() && path.starts_with(&self.cache);
        ensure!(
            in_cache || is_original,
            "TDLib вернула неизвестный локальный файл. Обновите подключение и повторите загрузку"
        );
        let input = regular_file(&path)?;
        ensure!(
            input.metadata()?.len() == file.size,
            "Неверный размер документа"
        );
        if let Some(receipt) = receipt {
            // Hash the bytes that actually reach the temporary file, so even
            // same-size changes to a recently uploaded original are detected.
            let mut reader = input.take(file.size + 1);
            let mut digest = blake3::Hasher::new();
            let mut buf = vec![0; 128 * 1024];
            loop {
                let n = reader.read(&mut buf)?;
                if n == 0 {
                    break;
                }
                digest.update(&buf[..n]);
                temp.write_all(&buf[..n])?;
            }
            ensure!(
                digest.count() == file.size && digest.finalize() == receipt.digest,
                "Локальный файл изменился. Обновите подключение и повторите загрузку"
            );
        } else {
            ensure!(
                io::copy(&mut input.take(file.size + 1), &mut temp)? == file.size,
                "Размер документа изменился"
            );
        }
        temp.as_file().sync_all()?;
        temp.persist_noclobber(dest).map_err(|e| e.error)?;
        if in_cache
            && !is_original
            && source["local"]["downloaded_size"] == 0
            && local["can_be_deleted"] == true
        {
            let _ = self
                .client
                .call(json!({"@type":"deleteFile", "file_id":id}), REQUEST);
        }
        Ok(())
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
                cache: PathBuf::new(),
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

    fn complete(path: &Path) -> Value {
        json!({"@type":"file","id":44,"size":3,"remote":{"unique_id":"uid"},"local":{
            "path":path,"is_downloading_completed":true,"can_be_deleted":true}})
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
            json!({"@type":"foundChatMessages","messages":[forward,other,ttl,internal,protected],"next_from_message_id":95}),
            json!({"@type":"foundChatMessages","messages":[message(95)],"next_from_message_id":0}),
        ]);
        let first = client.drive_page(None)?;
        assert_eq!(sent.borrow().len(), 1);
        assert_eq!(first.files.len(), 1);
        assert_eq!(first.files[0].id, 100);
        assert_eq!(first.next, Some(95));
        let second = client.drive_page(first.next)?;
        assert_eq!(second.files[0].id, 95);
        assert_eq!(second.next, None);
        let sent = sent.borrow();
        assert_eq!(sent[1]["from_message_id"], 95);
        assert!(sent.iter().all(|q| kind(q) == "searchChatMessages"
            && q["chat_id"] == ME
            && kind(&q["filter"]) == "searchMessagesFilterDocument"));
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
            json!({"@type":"chat","id":ME,"type":{"@type":"chatTypePrivate","user_id":ME},"message_auto_delete_time":0}),
            json!({"@type":"message","chat_id":ME,"id":2}),
            json!({"@type":"updateMessageSendAcknowledged","chat_id":ME,"message_id":2}),
            json!({"@type":"updateMessageSendSucceeded","old_message_id":2,"message":message(77)}),
        ]);
        assert_eq!(client.drive_limit()?, 3_990_000_000);
        assert_eq!(client.drive_limit()?, 1_990_000_000);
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
        let (mut client, sent) = fake(vec![message(77), replaced, message(77), complete(&file)]);
        client.cache = dir.path().canonicalize()?.join("cache");
        let info = client.drive_info(77)?;
        assert!(client.drive_download(&info, &dest).is_err());
        assert_eq!(sent.borrow().len(), 2);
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
        let (mut client, sent) = fake(vec![
            json!({"@type":"optionValueBoolean","value":false}),
            json!({"@type":"chat","id":ME,"type":{"@type":"chatTypePrivate","user_id":ME},"message_auto_delete_time":0}),
            json!({"@type":"message","chat_id":ME,"id":2}),
            json!({"@type":"updateMessageSendSucceeded","old_message_id":2,"message":message(77)}),
            message(77),
            complete(&original),
            message(77),
            complete(&original),
            message(77),
            complete(&fresh),
            json!({"@type":"ok"}),
        ]);
        client.cache = cache.canonicalize()?;
        let file = client.drive_send(&original)?;
        let opened = dir.path().join("opened");
        client.drive_download(&file, &opened)?;
        assert_eq!(fs::read(opened)?, b"abc");
        fs::write(&original, b"xyz")?;
        let retry = dir.path().join("retry");
        assert!(client.drive_download(&file, &retry).is_err());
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
            message(77),
            message(77),
            complete(&doc),
            json!({"@type":"ok"}),
            previous,
            complete(&doc),
        ]);
        client.cache = cache.canonicalize()?;
        let info = client.drive_info(77)?;
        client.drive_download(&info, &dest)?;
        assert!(client.drive_download(&info, &dest).is_err());
        assert_eq!(fs::read(&dest)?, b"abc");
        client.drive_download(&info, &dir.path().join("again"))?;
        let sent = sent.borrow();
        assert_eq!(sent.iter().filter(|q| kind(q) == "deleteFile").count(), 1);
        assert_eq!(kind(&sent[3]), "deleteFile");
        assert_eq!(sent[3]["file_id"], 44);
        Ok(())
    }
}
