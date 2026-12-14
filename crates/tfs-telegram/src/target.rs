//! Resolve existing, writable Drive destinations. Never create or join chats.
use std::collections::HashSet;

use anyhow::{Context, Result, ensure};
use serde_json::{Value, json};

use super::{REQUEST, Session, kind, number, protocol};

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct DriveTarget {
    /// Zero is the public alias for the current account's Saved Messages.
    pub id: i64,
    pub title: String,
    pub kind: String,
}

fn saved_target() -> DriveTarget {
    DriveTarget {
        id: 0,
        title: "Избранное".into(),
        kind: "saved".into(),
    }
}

// Administrators and current owners can post documents in ordinary groups.
// Default member permissions don't prove this user's role or posting identity.
fn manages_group(group: &Value) -> bool {
    let status = &group["status"];
    match kind(status) {
        "chatMemberStatusCreator" => status["is_member"] == true && status["is_anonymous"] == false,
        "chatMemberStatusAdministrator" => {
            kind(&status["rights"]) == "chatAdministratorRights"
                && status["rights"]["is_anonymous"] == false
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

impl Session {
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

    fn target_for(&mut self, id: i64, read_only: bool) -> Result<Option<(DriveTarget, bool)>> {
        ensure!(id == self.saved || id < 0, "Недопустимый чат");
        let chat = self
            .client
            .call(json!({"@type":"getChat","chat_id":id}), REQUEST)?;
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
            "chatTypeSupergroup" if ty["is_channel"] == false => {
                let gid = number(ty, "supergroup_id")?;
                let group = self.client.call(
                    json!({"@type":"getSupergroup","supergroup_id":gid}),
                    REQUEST,
                )?;
                if kind(&group) != "supergroup"
                    || group["id"] != gid
                    || group["is_channel"] != false
                    || group["is_broadcast_group"] != false
                    || group["is_direct_messages_group"] != false
                    || group["paid_message_star_count"] != 0
                    || !group["restriction_info"].is_null()
                    || !allowed(&group, read_only)
                {
                    return Ok(None);
                }
                manages_group(&group)
            }
            _ => return Ok(None),
        };
        Ok(Some((
            DriveTarget {
                id,
                title: title.to_owned(),
                kind: "group".into(),
            },
            managed && expected_sender,
        )))
    }

    /// Build both pickers in one pass. The second field is never a grant:
    /// drive_select and every read/write still validate the current role.
    pub fn drive_directory(&mut self) -> Result<Vec<(DriveTarget, bool)>> {
        self.targets_for(true)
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
                let page = self.client.call(
                    json!({
                        "@type":"getChats","chat_list":{"@type":list},"limit":limit
                    }),
                    REQUEST,
                )?;
                ensure!(kind(&page) == "chats", "Неверный список диалогов");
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
                // getChats always starts at the beginning. Expand once for a
                // large list and ignore duplicates or reorderings while loading.
                let count = number(&page, "total_count")?;
                if limit != 256 || count <= limit {
                    break;
                }
                limit = count;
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
        let previous = self.drive_chat;
        self.drive_select(chat)?;
        let result = run(self);
        self.drive_chat = previous;
        result
    }

    /// A rejected selection leaves the current target unchanged.
    pub fn drive_select(&mut self, chat: i64) -> Result<DriveTarget> {
        ensure!(
            chat <= 0,
            "Выберите Избранное или группу, которой вы управляете"
        );
        let id = if chat == 0 { self.saved } else { chat };
        let target = self.check_target(id)?;
        self.drive_chat = id;
        Ok(target)
    }
}
