//! Telegram chat IDs fit in 53 bits. Local negative keys below -2^62 keep
//! per-topic indexes, schedules, jobs and leases separate, including General.
//! Only the underlying chat ID and MessageTopic are sent to TDLib.
use super::{DriveTarget, REQUEST, Session, kind, number, protocol, transfer};
use anyhow::{Context, Result, ensure};
use serde_json::{Value, json};
use std::collections::{BTreeMap, BTreeSet};
#[cfg(any(windows, test))]
use std::fs;
use std::io::Write;
#[cfg(any(windows, test))]
use std::path::Path;
use std::path::PathBuf;
use tempfile::NamedTempFile;

const TAG: i64 = 1 << 62;
const STORAGE: &str =
    "Не удалось прочитать список сохранённых тем. Проверьте доступ к профилю NoTFS.";
pub(crate) const INVALID: &str =
    "Не удалось проверить тему. Обновите список тем и выберите её заново.";
pub const CHOOSE: &str =
    "Для этой группы выберите тему. Автоматический переход в General отключён.";
pub const CLOSED: &str = "Тема закрыта или скрыта. Файлы не отправлены.";

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub(crate) struct Route {
    pub chat: i64,
    pub topic: i32,
}

impl Route {
    fn key(self, user: i64) -> i64 {
        let digest =
            blake3::hash(format!("forum-v1/{user}/{}/{}", self.chat, self.topic).as_bytes());
        let mut bytes = [0; 8];
        bytes.copy_from_slice(&digest.as_bytes()[..8]);
        -(TAG | (i64::from_le_bytes(bytes) & (TAG - 1)))
    }

    fn from_info(chat: i64, info: &Value) -> Result<Self> {
        ensure!(
            kind(info) == "forumTopicInfo" && info["chat_id"] == chat && chat < 0 && chat > -TAG,
            INVALID
        );
        let topic = i32::try_from(number(info, "forum_topic_id")?).context(INVALID)?;
        ensure!(topic > 0 && info["is_general"] == (topic == 1), INVALID);
        Ok(Self { chat, topic })
    }

    fn target(self, user: i64, group: &DriveTarget, info: &Value) -> Result<DriveTarget> {
        ensure!(
            group.forum && group.id == self.chat && Self::from_info(self.chat, info)? == self,
            INVALID
        );
        let name = info["name"]
            .as_str()
            .filter(|s| !s.trim().is_empty())
            .context(INVALID)?;
        let closed = info["is_closed"].as_bool().context(INVALID)?
            || info["is_hidden"].as_bool().context(INVALID)?;
        Ok(DriveTarget {
            id: self.key(user),
            title: group.title.clone(),
            topic_name: Some(name.into()),
            kind: "group".into(),
            forum: true,
            group_id: self.chat,
            topic_id: self.topic,
            closed,
        })
    }
}

// Store only ID pairs for destinations that have actually been used. Titles,
// permissions, closure and membership are never trusted across requests.
#[derive(Default)]
pub(crate) struct TopicBook {
    routes: BTreeMap<i64, Route>,
    known: BTreeSet<i64>,
    forums: BTreeSet<i64>,
    path: Option<PathBuf>,
    unavailable: bool,
}

impl TopicBook {
    #[cfg(any(windows, test))]
    pub(crate) fn open(cache: &Path, user: i64) -> Self {
        // A damaged topic cache must not lock the account out of Saved
        // Messages, ordinary chats or the CLI. Never overwrite it on failure.
        Self::load(cache, user).unwrap_or_else(|_| Self {
            unavailable: true,
            ..Self::default()
        })
    }

    #[cfg(any(windows, test))]
    pub(crate) fn load(cache: &Path, user: i64) -> Result<Self> {
        let path = cache.with_file_name(format!(
            "forum-scopes-{}.json",
            blake3::hash(user.to_string().as_bytes())
        ));
        let mut book = Self {
            path: Some(path.clone()),
            ..Self::default()
        };
        if !path.try_exists()? {
            return Ok(book);
        }
        let meta = fs::symlink_metadata(&path)?;
        ensure!(meta.is_file() && meta.len() <= 2 * 1024 * 1024, INVALID);
        let pairs: Vec<(i64, i32)> = serde_json::from_slice(&fs::read(path)?).context(INVALID)?;
        for (chat, topic) in pairs {
            ensure!(chat < 0 && chat > -TAG && topic > 0, INVALID);
            let key = book.register(user, Route { chat, topic })?;
            book.known.insert(key);
        }
        Ok(book)
    }

    fn register(&mut self, user: i64, route: Route) -> Result<i64> {
        let key = route.key(user);
        ensure!(
            self.routes.get(&key).is_none_or(|old| *old == route),
            INVALID
        );
        self.routes.insert(key, route);
        Ok(key)
    }

    pub(crate) fn remember(&mut self, key: i64) -> Result<()> {
        if key > -TAG || self.known.contains(&key) {
            return Ok(());
        }
        ensure!(self.routes.contains_key(&key), INVALID);
        if let Some(path) = &self.path {
            let pairs: Vec<_> = self
                .known
                .iter()
                .chain([&key])
                .map(|id| {
                    let r = self.routes[id];
                    (r.chat, r.topic)
                })
                .collect();
            let bytes = serde_json::to_vec(&pairs)?;
            ensure!(bytes.len() <= 2 * 1024 * 1024, INVALID);
            let mut tmp = NamedTempFile::new_in(path.parent().context(INVALID)?)?;
            tmp.write_all(&bytes)?;
            tmp.as_file().sync_all()?;
            tmp.persist(path).context(INVALID)?;
        }
        self.known.insert(key);
        Ok(())
    }

    pub(crate) fn known(&self, chat: i64) -> Vec<i64> {
        self.known
            .iter()
            .copied()
            .filter(|id| self.routes[id].chat == chat)
            .collect()
    }
    pub(crate) fn mark(&mut self, chat: i64, forum: bool) {
        if forum {
            self.forums.insert(chat);
        } else {
            self.forums.remove(&chat);
        }
    }
    pub(crate) fn resolve(&self, key: i64) -> Result<Route> {
        if key > -TAG {
            return Ok(Route {
                chat: key,
                topic: 0,
            });
        }
        ensure!(!self.unavailable, protocol::SyncStop::destination(STORAGE));
        self.routes
            .get(&key)
            .copied()
            .context(protocol::SyncStop::destination(INVALID))
    }
    pub(crate) fn whole(&self, key: i64) -> bool {
        self.forums.contains(&key)
    }
}

impl Session {
    pub(crate) fn wire(&self, key: i64) -> Result<i64> {
        Ok(self.topics.resolve(key)?.chat)
    }
    pub(crate) fn topic_param(&self, key: i64) -> Result<Option<Value>> {
        let id = self.topics.resolve(key)?.topic;
        Ok((id > 0).then(|| json!({"@type":"messageTopicForum","forum_topic_id":id})))
    }
    pub(crate) fn matches_scope(&self, key: i64, msg: &Value) -> bool {
        let Ok(route) = self.topics.resolve(key) else {
            return false;
        };
        msg["chat_id"] == route.chat
            && (route.topic == 0
                || kind(&msg["topic_id"]) == "messageTopicForum"
                    && msg["topic_id"]["forum_topic_id"] == route.topic)
    }
    pub(crate) fn history_page(
        &mut self,
        key: i64,
        before: Option<i64>,
        limit: usize,
    ) -> Result<Value> {
        let route = self.topics.resolve(key)?;
        let mut request = json!({"chat_id":route.chat,"from_message_id":before.unwrap_or(0),"offset":0,"limit":limit});
        if route.topic > 0 {
            request["@type"] = json!("getForumTopicHistory");
            request["forum_topic_id"] = json!(route.topic);
        } else {
            request["@type"] = json!("getChatHistory");
            request["only_local"] = json!(false);
        }
        self.client.call(request, REQUEST)
    }
    pub(crate) fn verify_topic(
        &mut self,
        group: &DriveTarget,
        route: Route,
    ) -> Result<DriveTarget> {
        ensure!(
            group.forum && route.topic > 0,
            protocol::SyncStop::destination(INVALID)
        );
        let reply = self
            .client
            .call(
                json!({"@type":"getForumTopic","chat_id":route.chat,"forum_topic_id":route.topic}),
                REQUEST,
            )
            .map_err(|e| {
                if e.is::<protocol::Unavailable>() && !e.is::<protocol::SyncStop>() {
                    e.context(protocol::SyncStop::destination(INVALID))
                } else {
                    e
                }
            })?;
        ensure!(kind(&reply) == "forumTopic", INVALID);
        route.target(self.user, group, &reply["info"])
    }

    /// Fetch on explicit selection, never enumerate topics in unrelated groups.
    pub fn drive_topics(&mut self, chat: i64, read_only: bool) -> Result<Vec<DriveTarget>> {
        ensure!(!self.topics.unavailable, STORAGE);
        ensure!(chat < 0 && chat > -TAG, INVALID);
        let group = self
            .target_for(chat, read_only)?
            .context(protocol::Unavailable::Chat)?
            .0;
        ensure!(group.forum, INVALID);
        let mut found = BTreeSet::new();
        let mut cursors = BTreeSet::new();
        let mut offset = (0, 0, 0);
        let mut answer = Vec::new();
        loop {
            transfer::check()?;
            ensure!(cursors.len() < 1000 && cursors.insert(offset), INVALID);
            let page=self.client.call(json!({"@type":"getForumTopics","chat_id":chat,"query":"",
                "icon_custom_emoji_id":"0","exclude_open":false,"exclude_closed":false,
                "offset_date":offset.0,"offset_message_id":offset.1,"offset_forum_topic_id":offset.2,"limit":100}),REQUEST)?;
            ensure!(kind(&page) == "forumTopics", INVALID);
            let rows = page["topics"].as_array().context(INVALID)?;
            ensure!(rows.len() <= 100, INVALID);
            for row in rows {
                ensure!(kind(row) == "forumTopic", INVALID);
                let info = &row["info"];
                let route = Route::from_info(chat, info)?;
                let target = route.target(self.user, &group, info)?;
                self.topics.register(self.user, route)?;
                if found.insert(route.topic) {
                    answer.push(target);
                }
            }
            offset = (
                number(&page, "next_offset_date")?,
                number(&page, "next_offset_message_id")?,
                number(&page, "next_offset_forum_topic_id")?,
            );
            ensure!(offset.0 >= 0 && offset.1 >= 0 && offset.2 >= 0, INVALID);
            if rows.is_empty() || offset == (0, 0, 0) {
                break;
            }
        }
        Ok(answer)
    }

    pub fn whole_forum(&self) -> bool {
        self.topics.whole(self.drive_chat)
    }
    pub fn drive_require_write(&mut self) -> Result<()> {
        self.writable_target(self.drive_chat)
    }

    pub(crate) fn writable_target(&mut self, key: i64) -> Result<()> {
        self.check_target(key)?.require_write()
    }
}

impl DriveTarget {
    pub fn require_write(&self) -> Result<()> {
        ensure!(
            !self.forum || self.topic_id > 0,
            protocol::SyncStop::destination(CHOOSE)
        );
        ensure!(!self.closed, protocol::SyncStop::destination(CLOSED));
        Ok(())
    }
}
