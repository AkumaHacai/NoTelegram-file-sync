//! Resolve Drive destinations. Only an explicit creation request changes Telegram.
use std::collections::HashSet;

use anyhow::{Context, Result, ensure};
use serde_json::{Value, json};

use super::{Client, REQUEST, Session, kind, number, protocol, transfer};

impl Client {
    // getChats always starts at the beginning. Expand once for a large
    // list, including when warming an empty TDLib chat cache after a restore.
    pub(super) fn chat_page(&mut self, list: &str, limit: i64) -> Result<(Value, Option<i64>)> {
        let page = self.call(
            json!({"@type":"getChats","chat_list":{"@type":list},"limit":limit}),
            REQUEST,
        )?;
        ensure!(kind(&page) == "chats", "Неверный список диалогов");
        let count = number(&page, "total_count")?;
        Ok((page, (limit == 256 && count > limit).then_some(count)))
    }
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct DriveTarget {
    /// Zero is the public alias for the current account's Saved Messages.
    pub id: i64,
    pub title: String,
    pub kind: String,
    pub forum: bool,
    pub group_id: i64,
    pub topic_id: i32,
    pub topic_name: Option<String>,
    pub closed: bool,
}

fn saved_target() -> DriveTarget {
    DriveTarget {
        id: 0,
        title: "Избранное".into(),
        kind: "saved".into(),
        ..Default::default()
    }
}

// Channel administrators need a separate posting right.
fn manages_group(group: &Value) -> bool {
    let status = &group["status"];
    match kind(status) {
        "chatMemberStatusCreator" => status["is_member"] == true && status["is_anonymous"] == false,
        "chatMemberStatusAdministrator" => {
            kind(&status["rights"]) == "chatAdministratorRights"
                && status["rights"]["is_anonymous"] == false
                && (group["is_channel"] != true || status["rights"]["can_post_messages"] == true)
        }
        _ => false,
    }
}

fn allowed(group: &Value, read_only: bool) -> bool {
    manages_group(group)
        || read_only
            && match kind(&group["status"]) {
                "chatMemberStatusMember" | "chatMemberStatusAdministrator" => true,
                "chatMemberStatusCreator" | "chatMemberStatusRestricted" => {
                    group["status"]["is_member"] == true
                }
                _ => false,
            }
}

fn is_private(group: &Value) -> bool {
    let names = &group["usernames"];
    group["has_location"] == false
        && group["has_linked_chat"] == false
        && (names.is_null()
            || names["active_usernames"]
                .as_array()
                .is_some_and(Vec::is_empty))
}

fn private_owner(group: &Value) -> bool {
    kind(&group["status"]) == "chatMemberStatusCreator"
        && group["status"]["is_member"] == true
        && is_private(group)
}

impl Session {
    fn supergroup_info(&mut self, id: i64) -> Result<Value> {
        self.client
            .call(json!({"@type":"getSupergroup","supergroup_id":id}), REQUEST)
    }

    // Keep the privacy requirement across restarts without saving the title.
    fn private_marker(&self, id: i64) -> std::path::PathBuf {
        let scope = blake3::hash(format!("{}/{id}", self.user).as_bytes());
        self.cache.with_file_name(format!("private-{scope}"))
    }

    pub fn drive_create_private(&mut self, title: &str, channel: bool) -> Result<DriveTarget> {
        const FAILED: &str =
            "Не удалось подтвердить создание чата. Проверьте Telegram перед повтором.";
        const SETUP: &str = "Чат создан, но настройки приватности или отправителя не подтверждены. Файлы не отправлены.";
        let title = title.trim();
        let unsafe_char = |c: char| {
            c.is_control()
                || matches!(c, '\u{061c}' | '\u{200b}'..='\u{200f}' | '\u{202a}'..='\u{202e}' | '\u{2066}'..='\u{2069}' | '\u{feff}')
        };
        ensure!(
            !title.is_empty()
                && title.encode_utf16().count() <= 128
                && !title.chars().any(unsafe_char),
            "Проверьте название чата. Допустимо от 1 до 128 символов."
        );
        ensure!(self.cache.parent().is_some(), "{FAILED}");
        let chat = self.client.call(json!({
            "@type":"createNewSupergroupChat","title":title,"is_forum":false,"is_channel":channel,
            "description":"","location":null,"message_auto_delete_time":0,"for_import":false
        }), REQUEST).context(FAILED)?;
        let id = number(&chat, "id").context(FAILED)?;
        let ty = &chat["type"];
        ensure!(
            kind(&chat) == "chat"
                && id < 0
                && id != self.drive_chat
                && chat["title"] == title
                && kind(ty) == "chatTypeSupergroup"
                && ty["is_channel"] == channel
                && chat["message_auto_delete_time"] == 0,
            "{FAILED}"
        );
        let gid = number(ty, "supergroup_id").context(SETUP)?;
        ensure!(gid > 0, "{SETUP}");
        if channel {
            let group = self.supergroup_info(gid).context(SETUP)?;
            ensure!(
                kind(&group) == "supergroup"
                    && group["id"] == gid
                    && group["is_channel"] == true
                    && private_owner(&group),
                "{SETUP}"
            );
            // Unsigned channel posts have no verifiable user ID. Select the
            // account only in the newly created channel, never in an existing one.
            for request in [
                json!({"@type":"toggleSupergroupSignMessages","supergroup_id":gid,
                    "sign_messages":true,"show_message_sender":true}),
                json!({"@type":"setChatMessageSender","chat_id":id,
                    "message_sender_id":{"@type":"messageSenderUser","user_id":self.user}}),
            ] {
                ensure!(
                    kind(&self.client.call(request, REQUEST).context(SETUP)?) == "ok",
                    "{SETUP}"
                );
            }
        }
        std::fs::File::create_new(self.private_marker(id))
            .context(SETUP)?
            .sync_all()
            .context(SETUP)?;
        let target = self.check_target(id).context(SETUP)?;
        ensure!(
            target.title == title
                && target.kind == if channel { "private_channel" } else { "group" },
            "{SETUP}"
        );
        Ok(target)
    }

    pub fn drive_target_id(&self) -> i64 {
        if self.drive_chat == self.saved {
            0
        } else {
            self.drive_chat
        }
    }

    fn eligible_target(&mut self, id: i64) -> Result<Option<DriveTarget>> {
        Ok(self.target_for(id, false)?.map(|(target, _)| target))
    }

    pub(super) fn check_restore(&mut self, id: i64) -> Result<()> {
        self.target_for(id, true)?
            .context(protocol::Unavailable::Chat)?;
        Ok(())
    }

    fn target_chat(&mut self, id: i64, background: bool) -> Result<Value> {
        let read =
            |client: &mut Client| client.call(json!({"@type":"getChat","chat_id":id}), REQUEST);
        let first = read(&mut self.client);
        // A stored job can outlive TDLib's in-memory directory. Refresh metadata
        // once for a cold exact lookup. Never retry a send or an access denial.
        let cold = |reply: &Result<Value>| match reply {
            Ok(chat) => {
                kind(chat) == "chat"
                    && chat["id"] == id
                    && chat["chat_lists"].as_array().is_some_and(Vec::is_empty)
            }
            Err(error) => matches!(
                error.downcast_ref::<protocol::Unavailable>(),
                Some(protocol::Unavailable::ColdChat)
            ),
        };
        if id < 0 && cold(&first) && (background || self.private_marker(id).try_exists()?) {
            self.client.chat_page("chatListMain", 256)?;
            let refreshed = read(&mut self.client);
            if cold(&refreshed) {
                return Err(protocol::SyncStop::cold_chat().into());
            }
            return refreshed;
        }
        first
    }

    pub(crate) fn target_for(
        &mut self,
        key: i64,
        read_only: bool,
    ) -> Result<Option<(DriveTarget, bool)>> {
        self.resolve_target(key, read_only, false)
    }

    fn resolve_target(
        &mut self,
        key: i64,
        read_only: bool,
        background: bool,
    ) -> Result<Option<(DriveTarget, bool)>> {
        let route = self.topics.resolve(key)?;
        let id = route.chat;
        ensure!(id == self.saved || id < 0, "Недопустимый чат");
        let chat = self.target_chat(id, background)?;
        ensure!(
            kind(&chat) == "chat" && chat["id"] == id,
            "Неверный ответ о чате"
        );
        if id == self.saved {
            protocol::saved_id(&chat, self.user)?;
            return Ok(Some((saved_target(), true)));
        }
        let listed = chat["chat_lists"].as_array().is_some_and(|lists| {
            lists
                .iter()
                .any(|list| matches!(kind(list), "chatListMain" | "chatListArchive"))
        });
        // Telegram may remember an unrelated channel as the default "Send As".
        // Do not change that setting or post under an unexpected identity.
        let sender = &chat["message_sender_id"];
        let expected_sender = sender.is_null()
            || (kind(sender) == "messageSenderUser" && sender["user_id"] == self.user);
        if !listed
            || (!read_only && !expected_sender)
            || chat["message_auto_delete_time"] != 0
            || chat["has_protected_content"] != false
            || !chat["block_list"].is_null()
        {
            return Ok(None);
        }
        let Some(title) = chat["title"].as_str().filter(|s| !s.trim().is_empty()) else {
            return Ok(None);
        };
        let ty = &chat["type"];
        let channel = kind(ty) == "chatTypeSupergroup" && ty["is_channel"] == true;
        if channel && (sender.is_null() || !expected_sender) {
            return Ok(None);
        }
        let mut forum = false;
        let managed = match kind(ty) {
            "chatTypeBasicGroup" => {
                let gid = number(ty, "basic_group_id")?;
                let group = self.client.call(
                    json!({"@type":"getBasicGroup","basic_group_id":gid}),
                    REQUEST,
                )?;
                if kind(&group) != "basicGroup"
                    || group["id"] != gid
                    || group["is_active"] != true
                    || !allowed(&group, read_only)
                {
                    return Ok(None);
                }
                manages_group(&group)
            }
            "chatTypeSupergroup" if ty["is_channel"].is_boolean() => {
                let gid = number(ty, "supergroup_id")?;
                let group = self.supergroup_info(gid)?;
                forum = !channel && group["is_forum"] == true;
                if kind(&group) != "supergroup"
                    || group["id"] != gid
                    || group["is_channel"] != channel
                    || !channel && !group["is_forum"].is_boolean()
                    || group["is_broadcast_group"] != false
                    || group["is_direct_messages_group"] != false
                    || group["paid_message_star_count"] != 0
                    || !group["restriction_info"].is_null()
                    || !channel && !allowed(&group, read_only)
                    || channel
                        && (!is_private(&group)
                            || !manages_group(&group)
                            || group["sign_messages"] != true
                            || group["show_message_sender"] != true)
                    || self.private_marker(id).try_exists()? && !private_owner(&group)
                {
                    return Ok(None);
                }
                manages_group(&group)
            }
            _ => return Ok(None),
        };
        self.topics.mark(id, forum);
        let mut target = DriveTarget {
            id,
            title: title.to_owned(),
            kind: if channel { "private_channel" } else { "group" }.into(),
            forum,
            ..Default::default()
        };
        if route.topic > 0 {
            target = self.verify_topic(&target, route)?;
            self.topics.remember(key)?;
        }
        Ok(Some((target, managed && expected_sender)))
    }

    /// Build both pickers in one pass. The second field is never a grant:
    /// drive_select and every read/write still validate the current role.
    pub fn drive_directory(&mut self) -> Result<Vec<(DriveTarget, bool)>> {
        let mut targets = self.targets_for(true)?;
        let mut known = Vec::new();
        for (group, writable) in &targets {
            if !group.forum {
                continue;
            }
            for key in self.topics.known(group.id) {
                transfer::check()?;
                let route = self.topics.resolve(key)?;
                match self.verify_topic(group, route) {
                    Ok(target) => known.push((target, *writable)),
                    Err(err) if err.is::<protocol::Unavailable>() => continue,
                    Err(err) => return Err(err),
                }
            }
        }
        targets.extend(known);
        Ok(targets)
    }

    /// A snapshot of the main and archived chat lists. No change of destination.
    pub fn drive_targets(&mut self) -> Result<Vec<DriveTarget>> {
        Ok(self
            .targets_for(false)?
            .into_iter()
            .map(|(t, _)| t)
            .collect())
    }

    pub fn restore_targets(&mut self) -> Result<Vec<DriveTarget>> {
        Ok(self
            .drive_directory()?
            .into_iter()
            .map(|(t, _)| t)
            .collect())
    }

    fn targets_for(&mut self, read_only: bool) -> Result<Vec<(DriveTarget, bool)>> {
        let mut result = vec![(self.check_target(self.saved)?, true)];
        let mut visited = HashSet::new();
        for list in ["chatListMain", "chatListArchive"] {
            let mut limit = 256;
            loop {
                let (page, next) = self.client.chat_page(list, limit)?;
                let ids = page["chat_ids"].as_array().context("Нет списка диалогов")?;
                for id in ids {
                    let id = id.as_i64().context("Нет номера диалога")?;
                    if id < 0 && visited.insert(id) {
                        match self.target_for(id, read_only) {
                            Ok(Some(target)) => result.push(target),
                            Ok(None) => {}
                            Err(e) if e.is::<protocol::Unavailable>() => continue,
                            Err(e) => return Err(e),
                        }
                    }
                }
                let Some(next) = next else {
                    break;
                };
                limit = next;
            }
        }
        Ok(result)
    }

    pub(super) fn check_target(&mut self, id: i64) -> Result<DriveTarget> {
        self.eligible_target(id)?
            .context(protocol::Unavailable::Chat)
    }

    /// Re-read current TDLib state before every Drive operation. Never switch
    /// destinations automatically if this chat is no longer authorized.
    pub fn drive_validate_target(&mut self) -> Result<()> {
        self.check_target(self.drive_chat)?;
        Ok(())
    }

    /// Serialized background commands must never retarget the visible library.
    pub fn with_drive_target<T>(
        &mut self,
        chat: i64,
        run: impl FnOnce(&mut Self) -> Result<T>,
    ) -> Result<T> {
        self.with_drive_target_info(chat, |session, _| run(session))
    }

    /// The current permissions and topic state are valid only for this command.
    /// Each final send and destructive batch still obtains a fresh check.
    pub fn with_drive_target_info<T>(
        &mut self,
        chat: i64,
        run: impl FnOnce(&mut Self, &DriveTarget) -> Result<T>,
    ) -> Result<T> {
        let previous = self.drive_chat;
        let target = self.select(chat, true)?;
        let result = run(self, &target);
        self.drive_chat = previous;
        result
    }

    /// A rejected selection leaves the current target unchanged.
    pub fn drive_select(&mut self, chat: i64) -> Result<DriveTarget> {
        self.select(chat, false)
    }

    fn select(&mut self, chat: i64, background: bool) -> Result<DriveTarget> {
        ensure!(chat <= 0, "Выберите Избранное, группу или приватный канал");
        let id = if chat == 0 { self.saved } else { chat };
        let (target, _) = self
            .resolve_target(id, false, background)?
            .context(protocol::Unavailable::Chat)?;
        self.drive_chat = id;
        Ok(target)
    }
}
