//! A single TDLib user session. Archive operations always use Saved Messages.
use std::fs::File;
use std::io::{self, Read};
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};

use anyhow::{Context, Result, ensure};
use serde_json::{Value, json};
use tempfile::NamedTempFile;

mod desktop;
mod drive;
pub use desktop::Desktop;
mod probe;
mod protocol;
mod target;
mod topics;
pub mod transfer;
pub use drive::{
    DriveFile, DrivePage, FREE_LIMIT, PREMIUM_LIMIT, RemovalDocument, RemovalHistory, RemovalPart,
    UsedChats,
};
pub use probe::RangeSample;
pub use protocol::connection::Proxy;
pub use protocol::{MissingMessage, SyncStop, stops_sync};
pub use target::DriveTarget;
#[cfg(test)]
mod tests;
use protocol::{Client, kind, number};
#[cfg(windows)]
mod windows;

const MAX_FILE: u64 = 256 * 1024 * 1024;
const REQUEST: Duration = Duration::from_secs(60);
const TRANSFER: Duration = Duration::from_secs(3600);

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Document {
    pub name: String,
    pub message_id: i64,
}

pub struct Session {
    client: Client,
    user: i64,
    saved: i64,
    drive_chat: i64,
    topics: topics::TopicBook,
    cache: PathBuf,
    // Keep private-chat markers and receipts bound to the profile even while
    // TDLib writes document bytes into a destination-local cache.
    recovery_cache: Option<PathBuf>,
    sent_files: std::collections::BTreeMap<(i64, i64), drive::Receipt>,
}

/// Local, synchronous login prompts on the thread that calls `Session::connect_ui`.
/// Treat the QR image and password as secrets. Return an error to cancel.
pub trait LoginUi {
    /// Validate an automatically selected route before starting interactive login.
    fn verify_route(&self) -> bool {
        false
    }

    /// Replace the previous image whenever TDLib refreshes the login token.
    fn show_qr(&mut self, png: &[u8]) -> Result<()>;
    /// Called again after a rejected password, at most three attempts in total.
    fn password(&mut self) -> Result<String>;
}

fn prefix_ok(name: &str) -> bool {
    name.starts_with("tfs-")
        && name.len() <= 200
        && name
            .bytes()
            .all(|c| c.is_ascii_lowercase() || c.is_ascii_digit() || matches!(c, b'.' | b'-'))
}

fn name_ok(name: &str) -> bool {
    let Some((tag, item)) = name
        .strip_prefix("tfs-")
        .and_then(|s| s.strip_suffix(".bin"))
        .and_then(|s| s.split_once('-'))
    else {
        return false;
    };
    let hex = |s: &str, len| {
        s.len() == len
            && s.bytes()
                .all(|c| c.is_ascii_hexdigit() && !c.is_ascii_uppercase())
    };
    hex(tag, 32)
        && (item.strip_prefix("v-").is_some_and(|id| hex(id, 64))
            || item.strip_prefix("s-").is_some_and(|id| {
                id.parse::<u64>()
                    .is_ok_and(|n| n > 0 && n.to_string() == id)
            }))
}

fn text(path: &Path) -> Result<&str> {
    let path = path.to_str().context("путь не представлен в UTF-8")?;
    // TDLib 1.8.71's Windows realpath uses GetFullPathNameW with MAX_PATH.
    #[cfg(windows)]
    let path = {
        let local = path.strip_prefix(r"\\?\").unwrap_or(path);
        ensure!(
            local
                .as_bytes()
                .first()
                .is_some_and(u8::is_ascii_alphabetic)
                && local.as_bytes().get(1..3) == Some(b":\\"),
            "TDLib требует локального пути Windows"
        );
        ensure!(
            local.encode_utf16().count() < 260,
            "слишком длинный служебный путь TDLib"
        );
        local
    };
    Ok(path)
}

impl Session {
    /// Validate the local library and schema without creating a Telegram client.
    pub fn inspect() -> Result<String> {
        #[cfg(windows)]
        return windows::inspect();
        #[cfg(not(windows))]
        anyhow::bail!("адаптер TDLib поддерживает только Windows")
    }

    /// The caller holds the lock on a dedicated, private profile directory.
    pub fn connect(profile: &Path, test_dc: bool) -> Result<Self> {
        Self::open(profile, test_dc, true, None, None)
    }

    /// Use a native login UI without opening a terminal. The caller locks the profile.
    pub fn connect_ui(profile: &Path, test_dc: bool, ui: &mut dyn LoginUi) -> Result<Self> {
        Self::open(profile, test_dc, true, Some(ui), None)
    }

    /// Apply the desktop route before starting Telegram network requests.
    pub fn connect_via(
        profile: &Path,
        test_dc: bool,
        ui: &mut dyn LoginUi,
        proxy: &Proxy,
    ) -> Result<Self> {
        proxy.validate()?;
        Self::open(profile, test_dc, true, Some(ui), Some(proxy))
    }

    /// Change the current TDLib connection without terminating the Telegram session.
    pub fn change_proxy(&mut self, proxy: Option<&Proxy>) -> Result<()> {
        self.client.change_proxy(proxy)
    }

    /// Only continue an existing login. Never show a QR code or prompt for 2FA.
    pub fn resume(profile: &Path, test_dc: bool) -> Result<Self> {
        Self::open(profile, test_dc, false, None, None)
    }

    fn open(
        profile: &Path,
        test_dc: bool,
        interactive: bool,
        ui: Option<&mut dyn LoginUi>,
        proxy: Option<&Proxy>,
    ) -> Result<Self> {
        #[cfg(windows)]
        {
            let (mut client, cache) = windows::connect(profile, test_dc, interactive, ui, proxy)?;
            let user = client.call(json!({"@type":"getMe"}), REQUEST)?;
            ensure!(kind(&user) == "user", "ожидался аккаунт Telegram");
            let user = number(&user, "id")?;
            ensure!(user > 0, "неверный ID аккаунта");
            let chat = client.call(
                json!({"@type":"createPrivateChat","user_id":user,"force":false}),
                REQUEST,
            )?;
            let saved = protocol::saved_id(&chat, user)?;
            client.logging_in = false;
            Ok(Self {
                client,
                user,
                saved,
                drive_chat: saved,
                topics: topics::TopicBook::open(&cache, user),
                cache,
                recovery_cache: None,
                sent_files: Default::default(),
            })
        }
        #[cfg(not(windows))]
        {
            let _ = (profile, test_dc, interactive, ui, proxy);
            anyhow::bail!("адаптер TDLib поддерживает только Windows")
        }
    }

    pub fn user_id(&self) -> i64 {
        self.user
    }

    pub fn logout(&mut self) -> Result<()> {
        self.client.logout()
    }

    fn document(&self, m: &Value) -> Option<Document> {
        let content = &m["content"];
        let document = &content["document"];
        let name = document["file_name"].as_str()?;
        let id = m["id"].as_i64()?;
        (kind(m) == "message"
            && id > 0
            && m["chat_id"] == self.saved
            && kind(&m["sender_id"]) == "messageSenderUser"
            && m["sender_id"]["user_id"] == self.user
            && m["sending_state"].is_null()
            && m["scheduling_state"].is_null()
            && m["forward_info"].is_null()
            && m["self_destruct_type"].is_null()
            && m["auto_delete_in"].as_f64() == Some(0.0)
            && m["self_destruct_in"].as_f64() == Some(0.0)
            && kind(content) == "messageDocument"
            && kind(document) == "document"
            && name_ok(name))
        .then(|| Document {
            name: name.into(),
            message_id: id,
        })
    }

    /// Validate the neutral NoTFS object name. The caller supplies verified ciphertext.
    pub fn send(&mut self, path: &Path) -> Result<i64> {
        let path = path.canonicalize()?;
        let name = path
            .file_name()
            .and_then(|n| n.to_str())
            .context("нет имени файла")?;
        let meta = path.metadata()?;
        ensure!(
            name_ok(name) && meta.is_file() && (1..=MAX_FILE).contains(&meta.len()),
            "недопустимый документ NoTFS"
        );
        let chat = self
            .client
            .call(json!({"@type":"getChat","chat_id":self.saved}), REQUEST)?;
        ensure!(
            protocol::saved_id(&chat, self.user)? == self.saved,
            "изменился чат"
        );
        let request = json!({
            "@type":"sendMessage", "chat_id":self.saved,
            "options":{"@type":"messageSendOptions","disable_notification":true},
            "input_message_content":{"@type":"inputMessageDocument",
                "document":{"@type":"inputDocument","disable_content_type_detection":true,
                    "document":{"@type":"inputFileLocal","path":text(&path)?}}}
        });
        let sent = self.client.send_document(request, self.saved)?;
        let doc = self
            .document(&sent)
            .context("неподтверждённый документ в Избранном")?;
        ensure!(doc.name == name, "имя документа изменилось при отправке");
        Ok(doc.message_id)
    }

    pub fn documents(&mut self, prefix: &str) -> Result<Vec<Document>> {
        ensure!(prefix_ok(prefix), "недопустимый префикс");
        let mut result = Vec::new();
        let mut cursor = 0;
        let end = Instant::now() + TRANSFER;
        loop {
            ensure!(Instant::now() < end, "истекло время просмотра Избранного");
            let page = self.client.call(
                json!({
                    "@type":"getChatHistory","chat_id":self.saved,"from_message_id":cursor,
                    "offset":0,"limit":100,"only_local":false
                }),
                REQUEST,
            )?;
            ensure!(kind(&page) == "messages", "неверный ответ истории");
            let messages = page["messages"]
                .as_array()
                .context("нет списка сообщений")?;
            if messages.is_empty() {
                break;
            }
            let before = cursor;
            for m in messages {
                let id = number(m, "id")?;
                ensure!(
                    id > 0 && (cursor == 0 || id <= cursor),
                    "нарушен порядок истории"
                );
                if cursor == id {
                    continue;
                }
                cursor = id;
                if let Some(doc) = self.document(m).filter(|d| d.name.starts_with(prefix)) {
                    ensure!(result.len() < 1_000_000, "слишком много документов NoTFS");
                    result.push(doc);
                }
            }
            if cursor == before {
                break;
            }
        }
        Ok(result)
    }

    pub fn download(&mut self, message_id: i64, dest: &Path) -> Result<()> {
        ensure!(
            message_id > 0 && !dest.try_exists()?,
            "неверный ID или файл назначения уже существует"
        );
        let m = self.client.call(
            json!({"@type":"getMessage","chat_id":self.saved,"message_id":message_id}),
            REQUEST,
        )?;
        let doc = self
            .document(&m)
            .context("недопустимое сообщение в Избранном")?;
        ensure!(doc.message_id == message_id, "не совпадает номер сообщения");
        let file = &m["content"]["document"]["document"];
        let size = file["size"].as_u64().context("нет размера документа")?;
        let id = number(file, "id")?;
        ensure!(
            kind(file) == "file" && id > 0 && (1..=MAX_FILE).contains(&size),
            "недопустимый размер или ID файла"
        );
        let file = self.client.call(
            json!({"@type":"downloadFile","file_id":id,
            "priority":16,"offset":0,"limit":size,"synchronous":true}),
            TRANSFER,
        )?;
        ensure!(
            kind(&file) == "file"
                && file["id"] == id
                && file["size"] == size
                && file["local"]["is_downloading_completed"] == true,
            "скачивание не завершено"
        );
        let local = file["local"]["path"]
            .as_str()
            .context("нет локального файла")?;
        let path = Path::new(local).canonicalize()?;
        ensure!(path.starts_with(&self.cache), "документ вне кэша TDLib");
        let input = File::open(path)?;
        let meta = input.metadata()?;
        ensure!(
            meta.is_file() && meta.len() == size,
            "неверный размер кэша TDLib"
        );
        let mut temp = NamedTempFile::new_in(dest.parent().context("нет каталога назначения")?)?;
        ensure!(
            io::copy(&mut input.take(size + 1), &mut temp)? == size,
            "скачанный файл изменился"
        );
        temp.as_file().sync_all()?;
        temp.persist_noclobber(dest).map_err(|e| e.error)?;
        if file["local"]["can_be_deleted"] == true {
            // TDLib deleteFile only releases cached bytes, never the message.
            let _ = self
                .client
                .call(json!({"@type":"deleteFile","file_id":id}), REQUEST);
        }
        Ok(())
    }
}
