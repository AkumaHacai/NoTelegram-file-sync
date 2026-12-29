//! One child process per WinUI window. No listening socket, no account supplied by the UI.
mod backup;
mod cloud;
mod files;
mod recovery;
mod removal;
mod sync;
#[cfg(test)]
mod tests;
#[cfg(windows)]
mod transfers;

use crate::{paths, telegram};
use anyhow::{Context, Result, bail, ensure};
use base64::{Engine, engine::general_purpose::STANDARD};
use serde::Deserialize;
use serde_json::{Value, json};
use std::collections::HashMap;
use std::io::{self, BufRead, Read, Write};
use std::path::PathBuf;
use tfs_agent::SessionDir;
use tfs_telegram::{DriveFile, LoginUi, Session};
use zeroize::Zeroizing;

fn default_fresh() -> bool {
    true
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Decision {
    token: String,
    allow: bool,
}

// Existing string requests never gain access to application folders. Only
// source operations accept this explicit, path-scoped read-only selection.
#[derive(Deserialize)]
#[serde(untagged, deny_unknown_fields)]
enum SourceFolder {
    Ordinary(PathBuf),
    Confirmed { confirmed_read_only: PathBuf },
}

impl SourceFolder {
    fn resolve(self) -> Result<PathBuf> {
        let (path, confirmed) = match self {
            Self::Ordinary(path) => (path, false),
            Self::Confirmed {
                confirmed_read_only,
            } => (confirmed_read_only, true),
        };
        let root = files::selection(&path)?;
        if confirmed {
            paths::check_source(&root)?;
        } else {
            paths::check_folder(&root)?;
        }
        Ok(root)
    }
}

#[derive(Deserialize)]
#[serde(tag = "op", rename_all = "lowercase", deny_unknown_fields)]
enum Request {
    Login {
        proxy: Option<tfs_telegram::Proxy>,
        #[serde(default)]
        verify: bool,
    },
    CheckProxy {
        proxy: tfs_telegram::Proxy,
    },
    SetProxy {
        // Only an explicit null requests direct access on a live session.
        #[serde(deserialize_with = "Deserialize::deserialize")]
        proxy: Option<tfs_telegram::Proxy>,
        #[serde(default)]
        verify: bool,
    },
    Targets,
    ForumTopics {
        chat: i64,
        read_only: bool,
    },
    CreateChat {
        title: String,
        channel: bool,
    },
    RemoveFolders {
        chat: i64,
    },
    RemovePlan {
        chat: i64,
        root: String,
    },
    RemoveCommit {
        chat: i64,
        root: String,
        token: String,
    },
    RemoveKeep {
        chat: i64,
        root: String,
    },
    ReconnectFolder {
        chat: i64,
        folder: SourceFolder,
    },
    FolderStatus {
        chat: i64,
        folder: SourceFolder,
    },
    ReviewFolder {
        chat: i64,
        folder: SourceFolder,
        rules: sync::Rules,
        backup: bool,
    },
    RestoreGroups,
    TreePage {
        chat: i64,
        before: Option<i64>,
        #[serde(default)]
        include_restricted: bool,
    },
    TreeGet {
        folder: PathBuf,
        chat: i64,
        author: i64,
        id: i64,
        token: String,
        #[serde(default)]
        allow_restricted: bool,
    },
    TreeRelease {
        path: PathBuf,
    },
    TreeCopy(recovery::CopyRequest),
    CloudImport(sync::ImportRequest),
    CloudList {
        chat: i64,
        before: Option<i64>,
    },
    History {
        chat: i64,
        id: i64,
        version: String,
    },
    RestoreVersion {
        chat: i64,
        id: i64,
        version: String,
        source: i64,
        previous: String,
        folder: Option<PathBuf>,
        #[serde(default)]
        allow_restricted: bool,
        resend: Option<String>,
    },
    CloudGet {
        chat: i64,
        id: i64,
        version: String,
        #[serde(default = "default_fresh")]
        fresh: bool,
    },
    CloudPending {
        chat: i64,
        root: i64,
        id: i64,
    },
    CloudStage {
        chat: i64,
        id: i64,
        version: String,
    },
    CloudPut {
        chat: i64,
        id: i64,
        version: String,
        path: PathBuf,
        resend: Option<String>,
    },
    CloudRelease {
        chat: i64,
        path: PathBuf,
    },
    UsedChats {
        #[serde(default)]
        skip: Vec<i64>,
    },
    Locate {
        chat: i64,
        id: i64,
    },
    Select {
        chat: i64,
    },
    CheckTarget {
        chat: i64,
    },
    CompareFolder {
        paths: Option<Vec<String>>,
        #[serde(default)]
        rules: Option<sync::Rules>,
        chat: i64,
        folder: SourceFolder,
    },
    Sync(sync::Request),
    ShadowPlan {
        chat: i64,
        folder: SourceFolder,
        rules: sync::Rules,
        paths: Vec<String>,
    },
    ShadowUpload {
        chat: i64,
        token: String,
    },
    ShadowRelease {
        chat: i64,
        token: String,
    },
    BackupPlan {
        #[serde(default)]
        rules: Option<sync::Rules>,
        chat: i64,
        folder: SourceFolder,
        #[serde(default)]
        live_sqlite: bool,
    },
    Backup {
        resume: Option<Value>,
        #[serde(default)]
        rules: Option<sync::Rules>,
        chat: i64,
        folder: SourceFolder,
        #[serde(default)]
        live_sqlite: bool,
        #[serde(default)]
        verify: bool,
        #[serde(default)]
        pre_skipped: u32,
        key: PathBuf,
        #[serde(default)]
        key_mode: backup::key::KeyMode,
        #[serde(default, deserialize_with = "backup::key::passphrase")]
        passphrase: Option<Zeroizing<String>>,
        token: String,
    },
    RestoreBackup {
        #[serde(default)]
        step: backup::RestoreStep,
        decision: Option<Decision>,
        chat: i64,
        id: i64,
        key: PathBuf,
        #[serde(default)]
        key_mode: backup::key::KeyMode,
        #[serde(default, deserialize_with = "backup::key::passphrase")]
        passphrase: Option<Zeroizing<String>>,
        dest: PathBuf,
    },
    List {
        before: Option<i64>,
        #[serde(default)]
        chat: i64,
        #[serde(default)]
        query: String,
    },
    Upload {
        path: PathBuf,
        #[serde(default)]
        chat: i64,
        #[serde(default)]
        confirmed_secret: Option<String>,
    },
    Open {
        id: i64,
        #[serde(default)]
        chat: i64,
    },
    Save {
        id: i64,
        folder: PathBuf,
        #[serde(default)]
        allow_restricted: bool,
        #[serde(default)]
        chat: i64,
    },
    Logout,
}

struct Pipe<R, W> {
    input: R,
    output: W,
}

impl<R: BufRead, W: Write> Pipe<R, W> {
    fn read<T: serde::de::DeserializeOwned>(&mut self) -> Result<Option<T>> {
        let mut line = Zeroizing::new(String::new());
        let bytes = self.input.by_ref().take(262_144).read_line(&mut line)?;
        if bytes == 0 {
            return Ok(None);
        }
        ensure!(line.ends_with('\n'), "Неполная команда");
        // Never echo JSON, including malformed credentials.
        serde_json::from_str(&line)
            .map(Some)
            .map_err(|_| anyhow::anyhow!("Неверная команда NoTFS"))
    }

    fn send(&mut self, value: Value) -> Result<()> {
        serde_json::to_writer(&mut self.output, &value)?;
        self.output.write_all(b"\n")?;
        self.output.flush()?;
        Ok(())
    }

    fn report(&mut self, event: Value) -> Result<()> {
        let durable = event["event"] == "backupCheckpoint";
        self.send(event)?;
        if durable {
            #[derive(Deserialize)]
            #[serde(deny_unknown_fields)]
            struct Ack {
                stored: bool,
            }
            ensure!(
                self.read::<Ack>()?.is_some_and(|ack| ack.stored),
                "{}",
                backup::SAVE
            );
        }
        Ok(())
    }

    fn error(&mut self, error: anyhow::Error) -> Result<()> {
        let mut send = |mut reply: Value| {
            backup::report_failure(&error, &mut reply);
            self.send(reply)
        };
        if error.is::<tfs_telegram::transfer::Cancelled>() {
            return send(json!({"ok":false,"cancelled":true,"error":"Передача отменена"}));
        }
        // A rate limit or revoked permission takes precedence over a pending
        // receipt. An automatic reconnect cannot resolve either condition.
        let transient = tfs_telegram::SyncStop::is_transient(&error);
        if !transient && tfs_telegram::stops_sync(&error) {
            let stop = error.downcast_ref::<tfs_telegram::SyncStop>();
            let reason = if stop.is_some_and(|s| s.throttled) {
                "throttled"
            } else {
                "access"
            };
            let message = stop.map_or_else(|| error.to_string(), ToString::to_string);
            return send(json!({"ok":false,"error":message,"stop":reason,"transient":false}));
        }
        let message = error.to_string();
        let backup = match message.as_str() {
            backup::PENDING => Some("pending"),
            backup::INVALID_STATE | backup::CHANGED => Some("changed"),
            backup::SAVE => Some("storage"),
            _ => None,
        };
        let mut reply = json!({"ok":false,"error":message,"transient":transient});
        if let Some(reason) = backup {
            reply["backupFailure"] = json!(reason);
        }
        send(reply)
    }
}

struct LoginChannel<'a, R, W> {
    pipe: &'a mut Pipe<R, W>,
    verify: bool,
}

impl<R: BufRead, W: Write> LoginUi for LoginChannel<'_, R, W> {
    fn verify_route(&self) -> bool {
        self.verify
    }

    fn show_qr(&mut self, png: &[u8]) -> Result<()> {
        self.pipe
            .send(json!({"event":"qr","png":STANDARD.encode(png)}))
    }
    fn password(&mut self) -> Result<String> {
        #[derive(Deserialize)]
        #[serde(tag = "op", rename_all = "lowercase", deny_unknown_fields)]
        enum Reply {
            Password { value: String },
        }
        self.pipe.send(json!({"event":"password"}))?;
        let Some(Reply::Password { value }) = self.pipe.read()? else {
            bail!("Вход отменён")
        };
        ensure!(!value.is_empty(), "Введите облачный пароль");
        Ok(value)
    }
}

fn display(file: &DriveFile) -> Value {
    json!({"id":file.id,"name":file.name,"size":file.size,"date":file.date,
        "mine":file.mine,"tree":sync::tree_path(file),"key_mode":backup::key::displayed_mode(file)})
}

// A legacy forum view may contain equal paths in different topics. Do not
// collapse them as revisions or expose cross-topic version actions.
fn listed_file(session: &Session, file: &DriveFile) -> Value {
    if session.whole_forum() {
        display(file)
    } else {
        cloud::catalog_entry(file, session.drive_target_id())
    }
}

fn target_row(target: &tfs_telegram::DriveTarget) -> Value {
    json!({"id":target.id,"title":target.title,"kind":target.kind,
        "forum":target.forum,"groupId":target.group_id,"topicId":target.topic_id,
        "topicName":target.topic_name,"closed":target.closed})
}

#[derive(Default)]
struct Library {
    remover: removal::Remover,
    shadow: Option<sync::Shadow>,
    cloud: cloud::Workspace,
    recovery: cloud::Workspace,
    seen: HashMap<i64, DriveFile>,
    previews: files::Previews,
    query: String,
}

impl Request {
    fn worker_chat(&self) -> Option<i64> {
        match self {
            // Keep the seen-document set and preview leases bound to the
            // confirmed chat even if the UI switches while a job is pending.
            Self::List { chat, .. }
            | Self::Locate { chat, .. }
            | Self::Open { chat, .. }
            | Self::Save { chat, .. }
            | Self::Upload { chat, .. }
            | Self::BackupPlan { chat, .. }
            | Self::Backup { chat, .. }
            | Self::RestoreBackup { chat, .. }
            | Self::CompareFolder { chat, .. }
            | Self::RemoveFolders { chat }
            | Self::RemovePlan { chat, .. }
            | Self::RemoveCommit { chat, .. }
            | Self::RemoveKeep { chat, .. }
            | Self::ReconnectFolder { chat, .. }
            | Self::FolderStatus { chat, .. }
            | Self::ReviewFolder { chat, .. }
            | Self::CloudImport(sync::ImportRequest { chat, .. })
            | Self::CloudList { chat, .. }
            | Self::History { chat, .. }
            | Self::RestoreVersion { chat, .. }
            | Self::CloudGet { chat, .. }
            | Self::CloudPending { chat, .. }
            | Self::CloudStage { chat, .. }
            | Self::CloudPut { chat, .. }
            | Self::CloudRelease { chat, .. }
            | Self::ShadowPlan { chat, .. }
            | Self::ShadowUpload { chat, .. }
            | Self::ShadowRelease { chat, .. }
            | Self::Sync(sync::Request { chat, .. }) => Some(*chat),
            _ => None,
        }
    }

    fn check_operation(&self, target: &tfs_telegram::DriveTarget) -> Result<()> {
        if matches!(
            self,
            Self::List { .. }
                | Self::Locate { .. }
                | Self::Open { .. }
                | Self::Save { .. }
                | Self::CloudRelease { .. }
                | Self::ShadowRelease { .. }
        ) {
            return Ok(());
        }
        // An unscoped forum can only show the legacy view. Closed topics can
        // still be read, including for restoration and version history.
        if target.forum && target.topic_id == 0
            || matches!(
                self,
                Self::Upload { .. }
                    | Self::Sync(_)
                    | Self::BackupPlan { .. }
                    | Self::Backup { .. }
                    | Self::RestoreVersion { .. }
                    | Self::CloudStage { .. }
                    | Self::CloudPut { .. }
                    | Self::CloudImport(_)
                    | Self::ShadowUpload { .. }
                    | Self::ShadowPlan { .. }
                    | Self::ReconnectFolder { .. }
                    | Self::FolderStatus { .. }
                    | Self::RemoveFolders { .. }
                    | Self::RemovePlan { .. }
                    | Self::RemoveCommit { .. }
            )
        {
            target.require_write()?;
        }
        Ok(())
    }

    fn check_destination(&self, active: i64) -> Result<()> {
        if let Self::Select { chat } | Self::CheckTarget { chat } = self {
            ensure!(*chat <= 0, "Личные чаты недоступны");
        }
        if let Some(chat) = self.worker_chat() {
            ensure!(chat <= 0 && chat == active, "Выберите чат заново");
        }
        Ok(())
    }
}

impl Library {
    fn release_shadow(&mut self, token: &str) -> Result<Value> {
        if self.shadow.as_ref().is_some_and(|s| s.token() == token)
            && let Some(s) = self.shadow.take()
        {
            s.close()?;
        }
        Ok(json!({"ok":true}))
    }

    fn check(&self, current: &DriveFile) -> Result<()> {
        ensure!(
            self.seen.get(&current.id) == Some(current),
            "Файл изменился или недоступен. Обновите список"
        );
        files::validate_name(&current.name)
    }

    fn command(
        &mut self,
        session: &mut Session,
        profile: &SessionDir,
        request: Request,
        report: &mut dyn FnMut(Value) -> Result<()>,
    ) -> Result<Value> {
        request.check_destination(session.drive_target_id())?;
        match request {
            Request::ForumTopics { chat, read_only } => {
                let topics = session.drive_topics(chat, read_only)?;
                Ok(json!({"ok":true,"topics":topics.iter().map(target_row).collect::<Vec<_>>()}))
            }
            Request::CloudList { before, .. } => cloud::list(session, profile.path(), before),
            Request::History { id, version, .. } => cloud::history(session, id, &version),
            Request::RestoreVersion {
                id,
                version,
                source,
                previous,
                folder,
                allow_restricted,
                resend,
                ..
            } => {
                let file = match cloud::restore_version(
                    session,
                    profile.path(),
                    (id, &version),
                    (source, &previous),
                    folder.as_deref(),
                    allow_restricted,
                    resend.as_deref(),
                )? {
                    cloud::Restore::Published(file) => file,
                    cloud::Restore::Unconfirmed(ticket) => {
                        return Ok(json!({"ok":true, "unconfirmed":ticket}));
                    }
                };
                let response = json!({"ok":true,"file":listed_file(session,&file)});
                self.seen.insert(file.id, file);
                Ok(response)
            }
            Request::CloudGet {
                id, version, fresh, ..
            } => self.cloud.get(session, profile.path(), id, &version, fresh),
            Request::CloudPending { root, id, .. } => {
                let pending = cloud::pending(session, profile.path(), root, id)?;
                Ok(json!({"ok":true,"pending":pending}))
            }
            Request::CloudStage { id, version, .. } => {
                self.cloud.stage(session, profile.path(), id, &version)
            }
            Request::CloudPut {
                id,
                version,
                path,
                resend,
                ..
            } => {
                let (response, file) = self.cloud.submit(
                    session,
                    profile.path(),
                    id,
                    &version,
                    &path,
                    resend.as_deref(),
                )?;
                if let Some(file) = file {
                    self.seen.insert(file.id, file);
                }
                Ok(response)
            }
            Request::CloudRelease { path, .. } => self.cloud.release(&path),
            Request::Locate { id, .. } => {
                let file = session.drive_info(id)?;
                files::validate_name(&file.name)?;
                let response = json!({"ok":true,"file":listed_file(session,&file)});
                self.seen.insert(file.id, file);
                Ok(response)
            }
            Request::UsedChats { skip } => {
                let used = session.drive_used_chats(&skip)?;
                let mut targets = Vec::new();
                let mut recent = Vec::new();
                for (target, documents) in used.recent {
                    let visible: Vec<_> = documents
                        .iter()
                        .filter(|file| file.mine && files::validate_name(&file.name).is_ok())
                        .map(display)
                        .collect();
                    if !visible.is_empty() {
                        targets.push(target_row(&target));
                        recent.push(json!({"chat":target.id,"files":visible}));
                    }
                }
                Ok(
                    json!({"ok":true,"targets":targets,"recent":recent,"checked":used.checked,"partial":used.partial}),
                )
            }
            Request::TreePage {
                chat,
                before,
                include_restricted,
            } => {
                let (documents, next) = session.restore_page(chat, before)?;
                let files: Vec<_> = documents
                    .iter()
                    .filter_map(|(author, file)| {
                        cloud::recovery_item(file, *author, include_restricted)
                    })
                    .collect();
                Ok(json!({"ok":true,"files":files,"next":next}))
            }
            Request::TreeGet { .. }
            | Request::TreeCopy(_)
            | Request::TreeRelease { .. }
            | Request::SetProxy { .. } => bail!("Недопустимая команда"),
            Request::Targets | Request::RestoreGroups => {
                let recovery = matches!(request, Request::RestoreGroups);
                let mut targets = Vec::new();
                let mut groups = Vec::new();
                for (target, writable) in session.drive_directory()? {
                    let row = target_row(&target);
                    if recovery || writable {
                        targets.push(row.clone());
                    }
                    if !recovery && target.id < 0 {
                        groups.push(row);
                    }
                }
                Ok(json!({"ok":true,"targets":targets,"recovery":groups}))
            }
            Request::CreateChat { title, channel } => {
                let target = session.drive_create_private(&title, channel)?;
                let mut row = target_row(&target);
                row["ok"] = json!(true);
                Ok(row)
            }
            // A directory page can be incomplete after wake. Validate this
            // exact destination without retargeting the visible library.
            Request::CheckTarget { chat } => session.with_drive_target_info(chat, |_, target| {
                target.require_write()?;
                let mut row = target_row(target);
                row["ok"] = json!(true);
                Ok(row)
            }),
            Request::Select { chat } => {
                let target = session.drive_select(chat)?;
                *self = Self {
                    recovery: std::mem::take(&mut self.recovery),
                    ..Self::default()
                };
                let mut row = target_row(&target);
                row["ok"] = json!(true);
                Ok(row)
            }
            Request::BackupPlan {
                rules,
                chat,
                folder,
                live_sqlite,
            } => {
                let job = backup::Job {
                    rules: rules.unwrap_or(sync::Rules::BACKUP),
                    live_sqlite,
                    pre_skipped: 0,
                    profile: profile.path(),
                    account: session.user_id(),
                    chat,
                    limit: session.drive_limit()?,
                };
                let mut plan = job.preview(&folder.resolve()?)?;
                if job.limit == tfs_telegram::FREE_LIMIT
                    && plan["maxParts"] != plan["premiumParts"]
                    && session.drive_premium_available()
                {
                    plan["premiumLimit"] = json!(tfs_telegram::PREMIUM_LIMIT);
                }
                Ok(plan)
            }
            Request::Backup {
                resume,
                rules,
                chat,
                folder,
                live_sqlite,
                verify,
                pre_skipped,
                key,
                key_mode,
                passphrase,
                token,
            } => {
                let key = key_mode.select(key, passphrase)?;
                let job = backup::Job {
                    rules: rules.unwrap_or(sync::Rules::BACKUP),
                    live_sqlite,
                    pre_skipped,
                    profile: profile.path(),
                    account: session.user_id(),
                    chat,
                    limit: session.drive_limit()?,
                };
                let recovery_key = verify.then(|| key.clone());
                let (mut result, root) = job.create_with_receipts(
                    session,
                    &folder.resolve()?,
                    key,
                    &token,
                    resume,
                    report,
                )?;
                // Publication is final even when the subsequent download fails or is cancelled.
                if let Some(key) = recovery_key {
                    let verified = job.verify(session, &root, key, report).is_ok();
                    result["verified"] = json!(verified);
                    if verified {
                        result["status"] = json!("contentVerified");
                    }
                }
                result["file"] = display(&root);
                self.seen.insert(root.id, root);
                Ok(result)
            }
            Request::RestoreBackup {
                step,
                decision,
                chat,
                id,
                key,
                key_mode,
                passphrase,
                dest,
            } => {
                let key = key_mode.select(key, passphrase)?;
                ensure!(
                    self.seen.contains_key(&id),
                    "Сначала обновите список файлов"
                );
                let root = session.drive_info(id)?;
                self.check(&root)?;
                let job = backup::Job {
                    rules: sync::Rules::BACKUP,
                    live_sqlite: false,
                    pre_skipped: 0,
                    profile: profile.path(),
                    account: session.user_id(),
                    chat,
                    // Downloads remain available even after a subscription expires.
                    limit: tfs_telegram::PREMIUM_LIMIT,
                };
                job.restore(
                    session,
                    &root,
                    key,
                    &dest,
                    backup::RestoreRequest { step, decision },
                    report,
                )
            }
            Request::RemoveFolders { .. } => removal::folders(session, profile.path()),
            Request::RemovePlan { root, .. } => {
                self.remover.preview(session, profile.path(), &root)
            }
            Request::RemoveCommit { root, token, .. } => {
                self.seen.clear();
                self.remover
                    .commit(session, profile.path(), &root, &token, report)
            }
            Request::RemoveKeep { root, .. } => self.remover.keep(session, profile.path(), &root),
            Request::ReconnectFolder { chat, folder } => {
                sync::reconnect(profile.path(), session.user_id(), chat, &folder.resolve()?)
            }
            Request::FolderStatus { chat, folder } => sync::folder_status(
                session,
                profile.path(),
                session.user_id(),
                chat,
                &folder.resolve()?,
            ),
            Request::ReviewFolder {
                folder,
                rules,
                backup,
                ..
            } => sync::review(
                profile.path(),
                session.user_id(),
                &folder.resolve()?,
                rules,
                backup,
            ),
            Request::CompareFolder {
                chat,
                folder,
                rules,
                paths,
            } => sync::compare(
                (&rules.unwrap_or_default(), paths.as_deref()),
                profile.path(),
                session.user_id(),
                chat,
                &folder.resolve()?,
                self.seen.values(),
                |f| session.drive_receipt(f),
            ),
            Request::CloudImport(request) => {
                sync::import(session, profile.path(), request, &mut self.seen, report)
            }
            Request::ShadowPlan {
                chat,
                folder,
                rules,
                paths,
            } => {
                let batch = sync::Shadow::prepare(
                    profile.path(),
                    session.user_id(),
                    chat,
                    &folder.resolve()?,
                    rules,
                    paths,
                )?;
                let response = batch.description();
                self.shadow = Some(batch);
                Ok(response)
            }
            Request::ShadowUpload { chat, token } => {
                ensure!(
                    self.shadow.as_ref().is_some_and(|s| s.token() == token),
                    "Проверьте папку и список занятых файлов."
                );
                let batch = self.shadow.take().context("Снимок недоступен")?;
                let account = session.user_id();
                let limit = session.drive_limit()?.saturating_mul(4096);
                let result = batch.publish(session, profile.path(), account, chat, limit, report);
                batch.close()?;
                result
            }
            Request::ShadowRelease { token, .. } => self.release_shadow(&token),
            Request::Sync(request) => sync::reconcile(session, profile.path(), request, report),
            Request::List { before, query, .. } => {
                let query = query.trim();
                ensure!(
                    query.encode_utf16().count() <= 256 && !query.chars().any(char::is_control),
                    "Проверьте поисковый запрос"
                );
                ensure!(before.is_none() || query == self.query, "Обновите список");
                let page = session.drive_catalog(before, query, false)?;
                if before.is_none() {
                    self.seen.clear();
                    query.clone_into(&mut self.query);
                }
                let mut files = Vec::with_capacity(page.files.len());
                for file in page.files {
                    // A damaged side record must not hide the whole chat.
                    if files::validate_name(&file.name).is_ok()
                        && !cloud::replaced(session, profile.path(), &file).unwrap_or(false)
                    {
                        files.push(listed_file(session, &file));
                        self.seen.insert(file.id, file);
                    }
                }
                Ok(json!({"ok":true,"files":files,"next":page.next}))
            }
            Request::Upload {
                path,
                confirmed_secret,
                ..
            } => {
                let (path, guard) = files::manual_source(&path, confirmed_secret.as_deref())?;
                let file = if guard.metadata()?.len() == 0 {
                    let caption = format!(
                        "#TFS1 {}\n{}",
                        blake3::hash(b""),
                        path.file_name()
                            .and_then(|v| v.to_str())
                            .context("Неверное имя документа")?
                    );
                    session.drive_send_sync(&path, &caption, &mut || Ok(()))?
                } else {
                    session.drive_send(&path)?
                };
                let response = json!({"ok":true,"file":listed_file(session,&file)});
                self.seen.insert(file.id, file);
                Ok(response)
            }
            Request::Open { id, .. } | Request::Save { id, .. } => {
                ensure!(
                    self.seen.contains_key(&id),
                    "Сначала обновите список файлов"
                );
                let current = session.drive_info(id)?;
                self.check(&current)?;
                let download = |dest: &std::path::Path| cloud::download(session, &current, dest);
                let path = if let Request::Save {
                    folder,
                    allow_restricted,
                    ..
                } = request
                {
                    ensure!(
                        allow_restricted || !cloud::restricted(&current),
                        "Подтвердите восстановление файла."
                    );
                    files::save(&folder, profile.path(), &current, download)?
                } else {
                    self.previews.open(profile.path(), &current, download)?
                };
                let local = path.to_str().context("Некорректный путь Windows")?;
                Ok(json!({"ok":true,"path":local.strip_prefix(r"\\?\").unwrap_or(local)}))
            }
            Request::Logout => {
                session.logout()?;
                Ok(json!({"ok":true}))
            }
            Request::Login { .. } | Request::CheckProxy { .. } => bail!("Сеанс уже открыт"),
        }
    }
}

// Called only after taking the exclusive SessionDir lock.
fn cleanup_profile(profile: &std::path::Path) -> bool {
    backup::cleanup_cache(profile);
    let staging_pending = sync::cleanup_staging(profile).is_err();
    tfs_agent::Restore::recover_pending(profile).is_err() || staging_pending
}

fn serve(test: bool, pipe: &mut Pipe<impl BufRead, impl Write>) -> Result<()> {
    let Some(first) = pipe.read()? else {
        return Ok(());
    };
    let (proxy, verify) = match first {
        Request::CheckProxy { proxy } => {
            return pipe.send(json!({"ok":true,"milliseconds":proxy.check()?}));
        }
        Request::Login { proxy, verify } => (proxy, verify),
        _ => bail!("Сначала войдите в Telegram"),
    };
    let path = paths::resolve(&telegram::profile_path(!test)?)?;
    let profile = SessionDir::open(&path)?;
    let cleanup_pending = cleanup_profile(profile.path());
    let mut login = LoginChannel { pipe, verify };
    let mut session = match &proxy {
        Some(route) => Session::connect_via(profile.path(), test, &mut login, route)?,
        None => Session::connect_ui(profile.path(), test, &mut login)?,
    };
    let (premium, limit) = session.drive_plan()?;
    let info = session.drive_profile().ok();
    pipe.send(json!({"ok":true,"account":session.user_id(),"limit":limit,"premium":premium,"profile":info,"cleanupPending":cleanup_pending}))?;
    let mut desktop = tfs_telegram::Desktop::new(session, profile.path(), test, proxy);
    let mut workers = HashMap::<i64, Library>::new();
    let mut library = Library::default();
    while let Some(request) = pipe.read()? {
        let logout = matches!(request, Request::Logout);
        // Keep cloud leases per chat across changes of the foreground selection.
        // Releasing local bytes never depends on network access or chat membership.
        let result = match request {
            Request::TreeRelease { path } => library.recovery.release(&path),
            Request::TreeGet {
                folder,
                chat,
                author,
                id,
                token,
                allow_restricted,
            } => recovery::Destination::open(&folder).and_then(|dest| {
                library.recovery.recover(
                    &mut desktop,
                    &dest,
                    (chat, author),
                    id,
                    &token,
                    allow_restricted,
                )
            }),
            Request::TreeCopy(job) => job.run(&mut desktop, pipe),
            Request::SetProxy { proxy, verify } => desktop.change_proxy(proxy).and_then(|()| {
                if verify {
                    desktop.verify_route()?;
                }
                Ok(json!({"ok":true}))
            }),
            Request::ShadowRelease { chat, token } => workers.get_mut(&chat).map_or_else(
                || Ok(json!({"ok":true})),
                |worker| worker.release_shadow(&token),
            ),
            other => desktop.session().and_then(|session| {
                let mut report = |event| pipe.report(event);
                if let Some(chat) = other.worker_chat() {
                    session.with_drive_target_info(chat, |target, selected| {
                        other.check_operation(selected)?;
                        workers.entry(chat).or_default().command(
                            target,
                            &profile,
                            other,
                            &mut report,
                        )
                    })
                } else {
                    library.command(session, &profile, other, &mut report)
                }
            }),
        };
        match result {
            Ok(response) => {
                pipe.send(response)?;
                if logout {
                    break;
                }
            }
            Err(error) => pipe.error(error)?,
        }
    }
    Ok(())
}

pub(super) fn run(test: bool) -> Result<()> {
    let mut pipe = Pipe {
        input: io::stdin().lock(),
        output: io::stdout(),
    };
    #[cfg(windows)]
    let result = transfers::run(|| serve(test, &mut pipe));
    #[cfg(not(windows))]
    let result = serve(test, &mut pipe);
    if let Err(error) = result {
        pipe.error(error)?;
    }
    Ok(())
}
