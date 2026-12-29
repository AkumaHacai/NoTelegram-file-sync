//! A confirmed folder publishes ordinary documents. Only our own tagged messages
//! in Saved Messages are eligible for automatic downloads. No mirrored deletions.
use super::{cloud::Restore, files};
use crate::paths;
use anyhow::{Context, Result, ensure};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::collections::{BTreeMap, BTreeSet};
use std::fs::{self, File, Metadata};
use std::io::{BufRead, BufReader, BufWriter, Seek, Write};
use std::path::{Path, PathBuf};
use std::time::UNIX_EPOCH;
use tfs_telegram::{DriveFile, DrivePage, Session};

mod reviews;
mod rules;
mod shadow;
mod staging;
use rules::{NamePolicy, journal_base};
pub(super) use rules::{
    Rules, allowed, backup_allowed, project_secret, script_extension, server_data,
};
pub(super) use shadow::Shadow;
pub(super) use staging::{backup_scratch, cleanup as cleanup_staging};
#[cfg(test)]
mod tests;

// Logical zero-length leaf in a verified catalog. Never materialize it on disk.
pub(super) const EMPTY_DIR: &str = "NoTFS-empty-directory.tfsdir";

fn reserved_leaf(path: &str) -> bool {
    path.rsplit('/')
        .next()
        .is_some_and(|leaf| leaf.eq_ignore_ascii_case(EMPTY_DIR))
}

fn directory_entry(path: &str, size: u64) -> bool {
    size == 0 && path.rsplit('/').next() == Some(EMPTY_DIR)
}

const MAX_ENTRIES: usize = 100_000;
const MAX_CAPTION: usize = 1024;
const PREFIX: &str = "#TFS1 ";

pub(super) trait Drive {
    fn group_page(&mut self, before: Option<i64>) -> Result<DrivePage>;
    fn history(&mut self, chat: i64, before: Option<i64>) -> Result<(DrivePage, usize)>;
    fn missing(&mut self, ids: &[i64]) -> Result<BTreeSet<i64>>;
    fn page(&mut self, before: Option<i64>) -> Result<DrivePage>;
    fn send(
        &mut self,
        path: &Path,
        caption: &str,
        checkpoint: &mut dyn FnMut() -> Result<()>,
    ) -> Result<DriveFile>;
    fn verify(&mut self, file: &DriveFile) -> Result<()>;
    fn download(&mut self, file: &DriveFile, dest: &Path) -> Result<blake3::Hash>;
}

impl Drive for Session {
    fn group_page(&mut self, before: Option<i64>) -> Result<DrivePage> {
        self.drive_catalog(before, "", true)
    }
    fn history(&mut self, chat: i64, before: Option<i64>) -> Result<(DrivePage, usize)> {
        ensure!(
            self.drive_target_id() == chat,
            "Изменился получатель синхронизации"
        );
        // The restoration cursor follows physical messages in the exact topic,
        // even when a page contains only text, other authors or file parts.
        let ((documents, next), scanned) = self.restore_page_counted(chat, before)?;
        let files = documents
            .into_iter()
            .map(|(_, file)| file)
            .filter(|file| file.mine)
            .collect();
        Ok((DrivePage { files, next }, scanned))
    }
    fn missing(&mut self, ids: &[i64]) -> Result<BTreeSet<i64>> {
        self.drive_missing(ids)
    }
    fn page(&mut self, before: Option<i64>) -> Result<DrivePage> {
        self.drive_sync_page(before)
    }

    fn send(
        &mut self,
        path: &Path,
        caption: &str,
        checkpoint: &mut dyn FnMut() -> Result<()>,
    ) -> Result<DriveFile> {
        self.drive_send_sync(path, caption, checkpoint)
    }

    fn verify(&mut self, file: &DriveFile) -> Result<()> {
        self.drive_verify_sync(file)
    }

    fn download(&mut self, file: &DriveFile, dest: &Path) -> Result<blake3::Hash> {
        self.drive_download_for_read(file, dest)
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Resend {
    relative: String,
    ticket: String,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct ImportRequest {
    pub chat: i64,
    folder: PathBuf,
    paths: Vec<String>,
    #[serde(default)]
    repair: bool,
    resend: Option<Resend>,
}

// Watcher batches only publish stable, untracked relative paths. Reuse the
// sync journal and proof of delivery without changing the UI search or pulling
// other documents from Saved Messages into an existing cloud root.
pub(super) fn import(
    session: &mut Session,
    profile: &Path,
    ImportRequest {
        chat,
        folder,
        paths,
        repair,
        resend,
    }: ImportRequest,
    seen: &mut std::collections::HashMap<i64, DriveFile>,
    report: &mut dyn FnMut(Value) -> Result<()>,
) -> Result<Value> {
    ensure!(
        session.drive_target_id() == chat && (1..=64).contains(&paths.len()),
        "Проверьте папку и чат"
    );
    let account = session.user_id();
    let root = import_root(&folder, profile, account)?;
    let label = root
        .file_name()
        .and_then(|n| n.to_str())
        .context("Выберите папку")?;
    let mut batch: BTreeMap<String, i64> = paths.into_iter().map(|p| (p, 0)).collect();
    let limit = session.drive_limit()?.saturating_mul(4096);
    let result = run_progress(
        session,
        profile,
        account,
        chat,
        &root,
        Policy {
            receive: false,
            snapshot: None,
            rules: &Rules::SYNC,
            limit,
            retry: None,
            repair,
            approval: None,
            resend: resend.as_ref(),
            imports: Some(&mut batch),
        },
        report,
    )?;
    let info = |id| session.drive_info(id);
    import_reply((label, chat), batch, &result, seen, info)
}

// Confirmed files are already in the index. Losing the connection here must
// not hide an uncertain delivery or let the desktop start another batch.
fn import_reply(
    (label, chat): (&str, i64),
    batch: BTreeMap<String, i64>,
    result: &Value,
    seen: &mut std::collections::HashMap<i64, DriveFile>,
    mut info: impl FnMut(i64) -> Result<DriveFile>,
) -> Result<Value> {
    let mut retry = result["retryConnection"] == true;
    let mut files = Vec::new();
    for (relative, id) in batch {
        if id == 0 {
            continue;
        }
        let file = match info(id) {
            Ok(file) => file,
            Err(e) if tfs_telegram::SyncStop::is_transient(&e) => {
                retry = true;
                break;
            }
            Err(e) => return Err(e),
        };
        if let Some(remote) = parse_in(label, chat, file)
            && remote.relative == relative
        {
            let doc = super::cloud::catalog_entry(&remote.file, chat);
            files.push(json!({"relative":relative,"doc":doc}));
            seen.insert(id, remote.file);
        }
    }
    Ok(
        json!({"ok":true,"files":files,"conflicts":result["conflicts"],"busy":result["busy"],"issues":result["issues"],"retryConnection":retry}),
    )
}

struct Policy<'a> {
    receive: bool,
    snapshot: Option<&'a Path>,
    rules: &'a Rules,
    retry: Option<&'a [String]>,
    imports: Option<&'a mut BTreeMap<String, i64>>,
    approval: Option<&'a str>,
    resend: Option<&'a Resend>,
    limit: u64,
    repair: bool,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Request {
    pub chat: i64,
    folder: super::SourceFolder,
    #[serde(default)]
    receive: bool,
    #[serde(default)]
    repair: bool,
    approval: Option<String>,
    resend: Option<Resend>,
    retry: Option<Vec<String>>,
    #[serde(default)]
    rules: Rules,
}

pub(super) fn reconcile(
    session: &mut Session,
    profile: &Path,
    Request {
        chat,
        folder,
        receive,
        repair,
        approval,
        resend,
        retry,
        rules,
    }: Request,
    report: &mut dyn FnMut(Value) -> Result<()>,
) -> Result<Value> {
    let folder = folder.resolve()?;
    ensure!(
        folder.is_dir() && folder.parent().is_some(),
        "Выберите папку"
    );
    if let Some(paths) = &retry {
        ensure!(
            !repair && approval.is_none() && (1..=64).contains(&paths.len()),
            "Проверьте папку и чат"
        );
    }
    ensure!(
        session.drive_target_id() == chat,
        "Изменился получатель синхронизации"
    );
    let account = session.user_id();
    let limit = session.drive_limit()?.saturating_mul(4096);
    run_progress(
        session,
        profile,
        account,
        chat,
        &folder,
        Policy {
            receive,
            snapshot: None,
            rules: &rules,
            limit,
            repair,
            approval: approval.as_deref(),
            resend: resend.as_ref(),
            retry: retry.as_deref(),
            imports: None,
        },
        report,
    )
}

#[derive(Default, Deserialize, Serialize)]
struct Index {
    // Independent of sent IDs: a successful upload may not yet be searchable.
    cursor: i64,
    // Outbound comparisons can skip remote-only paths below this cursor.
    #[serde(default)]
    outbound_only: bool,
    #[serde(default)]
    deferred: bool,
    #[serde(default)]
    last_audit: u64,
    #[serde(default, skip_serializing_if = "BTreeSet::is_empty")]
    blocked: BTreeSet<String>,
    records: BTreeMap<String, Record>,
}

#[derive(Deserialize, Serialize, PartialEq)]
struct Record {
    // A verified send and its unfinished conflict check survive the same crash.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    review_from: Option<i64>,
    // Older indexes only know the chat boundary. The original document can
    // predate it when the first history page was short and search lagged.
    // A lost reply keeps only this field until the check has finished,
    // including when 0.9.2 already found the receipt.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    review_base: Option<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    stamp: Option<(u32, u64, i64)>,
    id: i64,
    remote: String,
    local: String,
    size: u64,
    modified: Option<u64>,
}

impl Record {
    fn conflict(&self) -> bool {
        self.local != self.remote || self.id == 0
    }
}

fn timestamp(meta: &Metadata) -> Option<u64> {
    meta.modified()
        .ok()?
        .duration_since(UNIX_EPOCH)
        .ok()?
        .as_nanos()
        .try_into()
        .ok()
}

impl Index {
    fn load(path: &Path) -> Result<Self> {
        let meta = match fs::symlink_metadata(path) {
            Ok(meta) => meta,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(Self::default()),
            Err(e) => return Err(e.into()),
        };
        ensure!(
            meta.is_file() && !unsafe_meta(&meta) && meta.len() <= 64 * 1024 * 1024,
            "Недопустимый индекс синхронизации"
        );
        let index: Self = serde_json::from_reader(BufReader::new(File::open(path)?))
            .context("Повреждён индекс синхронизации. Передача приостановлена")?;
        ensure!(
            index.records.len() <= MAX_ENTRIES
                && index.blocked.len() <= MAX_ENTRIES
                && index.cursor >= 0,
            "Недопустимый индекс синхронизации"
        );
        Ok(index)
    }

    fn store(&self, path: &Path) -> Result<()> {
        let mut temp = tempfile::NamedTempFile::new_in(path.parent().context("Нет профиля")?)?;
        {
            let mut writer = BufWriter::new(temp.as_file_mut());
            serde_json::to_writer(&mut writer, self)?;
            writer.flush()?;
        }
        temp.as_file().sync_all()?;
        replace_file(temp, path)?;
        Ok(())
    }
}

// Antivirus or backup software can briefly hold a file without sharing its
// deletion. Repeat only the local step, never a send. A lasting lock still fails.
fn retry_locked<T>(mut commit: impl FnMut() -> std::io::Result<T>) -> std::io::Result<T> {
    for delay in [15, 30, 60, 120] {
        match commit() {
            // Access denied, sharing violation, lock violation.
            Err(e) if cfg!(windows) && matches!(e.raw_os_error(), Some(5 | 32 | 33)) => {
                std::thread::sleep(std::time::Duration::from_millis(delay));
            }
            result => return result,
        }
    }
    commit()
}

fn replace_file(temp: tempfile::NamedTempFile, path: &Path) -> std::io::Result<File> {
    let mut temp = Some(temp);
    retry_locked(|| {
        let ready = temp.take().ok_or(std::io::ErrorKind::NotFound)?;
        ready.persist(path).map_err(|e| {
            temp = Some(e.file);
            e.error
        })
    })
}

// Two small durable lines per upload avoid rewriting the whole index for every
// document in a large folder. A torn final line never proves delivery.
struct Journal {
    path: PathBuf,
    file: Option<File>,
}

impl Journal {
    fn recover(path: &Path, index: &mut Index) -> Result<Self> {
        let journal = Self {
            path: path.with_extension("log"),
            file: None,
        };
        if journal.path.try_exists()? {
            let meta = fs::symlink_metadata(&journal.path)?;
            ensure!(
                meta.is_file() && !unsafe_meta(&meta) && meta.len() <= 128 * 1024 * 1024,
                "Недопустимый журнал синхронизации"
            );
            if meta.len() > 0 {
                let mut reader = BufReader::new(File::open(&journal.path)?);
                let mut line = Vec::new();
                while reader.read_until(b'\n', &mut line)? > 0 && line.ends_with(b"\n") {
                    let (id, record): (String, Record) =
                        serde_json::from_slice(&line).context("Повреждён журнал синхронизации")?;
                    index.records.insert(id, record);
                    ensure!(
                        index.records.len() <= MAX_ENTRIES,
                        "Переполнен индекс синхронизации"
                    );
                    line.clear();
                }
                index.store(path)?;
                File::create(&journal.path)?.sync_all()?;
            }
        }
        Ok(journal)
    }

    fn save(&mut self, id: &str, record: &Record) -> Result<u64> {
        if self.file.is_none() {
            self.file = Some(
                fs::OpenOptions::new()
                    .create(true)
                    .write(true)
                    .truncate(true)
                    .open(&self.path)?,
            );
        }
        let file = self.file.as_mut().context("Нет журнала синхронизации")?;
        let mut bytes = serde_json::to_vec(&(id, record))?;
        bytes.push(b'\n');
        let start = file.stream_position()?;
        file.write_all(&bytes)?;
        file.sync_all()?;
        Ok(start)
    }

    fn verified(
        &mut self,
        reviews: &mut reviews::Reviews<'_>,
        id: &str,
        record: &Record,
    ) -> Result<()> {
        // Even a failed companion write must not lose a verified receipt.
        let review = reviews.remember(id, record);
        self.save(id, record)?;
        review?;
        Ok(())
    }

    fn clear(self) -> Result<()> {
        if let Some(file) = self.file {
            file.set_len(0)?;
            file.sync_all()?;
        }
        Ok(())
    }
}

// Nothing else is appended during sendMessage. Remove only the last intent
// on an explicit rejection, retaining all earlier successful records.
fn rollback_line(file: Option<&mut File>, start: u64) -> Result<()> {
    let file = file.context("Нет журнала синхронизации")?;
    file.set_len(start)?;
    file.seek(std::io::SeekFrom::Start(start))?;
    file.sync_all()?;
    Ok(())
}

pub(super) fn unsafe_meta(meta: &Metadata) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        // Hidden, system, reparse point, offline or recall-on-access.
        meta.file_attributes() & (0x2 | 0x4 | 0x400 | 0x1000 | 0x40000 | 0x400000) != 0
    }
    #[cfg(not(windows))]
    meta.is_symlink()
}

// Keep each directory component pinned across a send or save. Never traverse a
// junction while constructing the subdirectories named in an untrusted caption.
pub(super) fn pin(dir: &Path) -> Result<File> {
    pin_directory(dir, false)
}

#[cfg(windows)]
fn is_cloud_directory(file: &File) -> bool {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_ATTRIBUTE_TAG_INFO, FileAttributeTagInfo, GetFileInformationByHandleEx,
    };
    let mut tag = FILE_ATTRIBUTE_TAG_INFO::default();
    // SAFETY: the handle stays open and tag is a correctly sized output buffer.
    let ok = unsafe {
        GetFileInformationByHandleEx(
            file.as_raw_handle(),
            FileAttributeTagInfo,
            (&raw mut tag).cast(),
            std::mem::size_of_val(&tag) as u32,
        )
    };
    ok != 0
        && tag.FileAttributes & 0x410 == 0x410
        && tag.FileAttributes & 6 == 0
        && tag.ReparseTag & 0xffff0fff == 0x9000001a
}

#[cfg(not(windows))]
fn is_cloud_directory(_: &File) -> bool {
    false
}

fn pin_directory(dir: &Path, allow_cloud: bool) -> Result<File> {
    let mut options = fs::OpenOptions::new();
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        // FILE_READ_ATTRIBUTES, FILE_SHARE_READ, BACKUP_SEMANTICS | OPEN_REPARSE_POINT.
        options
            .access_mode(0x80)
            .share_mode(1)
            .custom_flags(0x0200_0000 | 0x0020_0000);
    }
    #[cfg(not(windows))]
    options.read(true);
    let handle = options.open(dir)?;
    let meta = handle.metadata()?;
    ensure!(
        meta.is_dir() && (!unsafe_meta(&meta) || allow_cloud && is_cloud_directory(&handle)),
        "Недоступная или скрытая папка"
    );
    Ok(handle)
}

pub(super) fn destination(
    root: &Path,
    relative: &str,
    create: bool,
) -> Result<(PathBuf, Vec<File>)> {
    let mut path = root.to_path_buf();
    let mut pins = Vec::new();
    if let Some((parent, _)) = relative.rsplit_once('/') {
        for component in parent.split('/') {
            path.push(component);
            if create && !path.try_exists()? {
                fs::create_dir(&path)?;
            }
            pins.push(pin(&path)?);
            ensure!(
                paths::resolve(&path)? == path,
                "Неоднозначный путь синхронизации"
            );
        }
    }
    Ok((path, pins))
}

// Delayed retries and Cloud Files imports do not enumerate siblings. Recheck
// server markers under the same parent pins before reading these paths.
fn plain_parents(root: &Path, file: &Path) -> bool {
    file.ancestors()
        .skip(1)
        .take_while(|p| p.starts_with(root))
        .all(|p| {
            ["PG_VERSION", "ibdata1", "aria_log_control"]
                .iter()
                .all(|n| matches!(p.join(n).try_exists(), Ok(false)))
        })
}

fn import_path(root: &Path, relative: &str) -> Result<(PathBuf, Vec<File>)> {
    let mut pins = Vec::new();
    let mut path = root.to_path_buf();
    let mut components = relative.split('/').peekable();
    while let Some(component) = components.next() {
        ensure!(allowed(component), "Недопустимый путь");
        path.push(component);
        if components.peek().is_some() {
            pins.push(pin(&path)?);
        }
    }
    ensure!(
        path.starts_with(root)
            && path.canonicalize()? == path
            && plain_parents(root, &path)
            && !rules::sidecar(
                path.parent().context("Путь изменился")?,
                relative.rsplit('/').next().unwrap_or_default()
            ),
        "Путь изменился"
    );
    Ok((path, pins))
}

fn key(name: &str) -> String {
    blake3::hash(name.to_uppercase().as_bytes())
        .to_hex()
        .to_string()
}

pub(super) fn digest(mut file: File) -> Result<String> {
    // files::source checks a magic prefix, leaving the cursor past it.
    file.rewind()?;
    let mut hash = blake3::Hasher::new();
    tfs_telegram::transfer::copy(file, &mut hash)?;
    Ok(hash.finalize().to_string())
}

fn caption(root: &str, relative: &str, hash: &str) -> String {
    format!("{PREFIX}{hash}\n{root}/{relative}")
}

struct Remote {
    relative: String,
    hash: String,
    file: DriveFile,
}

// Expose the authenticated tree as display metadata only. Never resolve a
// caption against the user's filesystem when rendering or renaming a file.
pub(super) fn tree_path(file: &DriveFile) -> Option<&str> {
    if !file.mine {
        return None;
    }
    recovery_path(file)
}

pub(super) fn recovery_path(file: &DriveFile) -> Option<&str> {
    let (header, path) = file.caption.split_once('\n')?;
    if !(header.starts_with(PREFIX) || header.starts_with("#TFSVersion1_"))
        || header
            .split_whitespace()
            .next_back()
            .is_none_or(|s| blake3::Hash::from_hex(s).is_err())
        || !path.contains('/')
        || path.rsplit('/').next()? != file.name
        || path.split('/').count() > 65
        || !Rules::history_path(path.split_once('/')?.1)
        || !allowed(path.split_once('/')?.0)
    {
        return None;
    }
    Some(path)
}

fn parse(root: &str, file: DriveFile) -> Option<Remote> {
    parse_in(root, 0, file)
}

fn parse_in(root: &str, chat: i64, file: DriveFile) -> Option<Remote> {
    let (header, path) = file.caption.split_once('\n')?;
    let hash = if let Some(hash) = header.strip_prefix(PREFIX) {
        hash
    } else {
        super::cloud::version_digest(&file, chat)?;
        header.rsplit_once(' ')?.1
    };
    let (folder, relative) = path.split_once('/')?;
    if file.chat_id != chat
        || !file.mine
        || file.id <= 0
        || file.caption.encode_utf16().count() > MAX_CAPTION
        || folder != root
        || relative.rsplit('/').next()? != file.name
        || !Rules::history_path(relative)
        || relative.split('/').count() > 64
        || hash.len() != 64
        || !hash
            .bytes()
            .all(|c| c.is_ascii_hexdigit() && !c.is_ascii_uppercase())
    {
        return None;
    }
    Some(Remote {
        relative: relative.into(),
        hash: hash.into(),
        file,
    })
}

fn generation_path(profile: &Path, account: i64, chat: i64, label: &str) -> PathBuf {
    let scope = key(&format!("{account}/{chat}/{label}"));
    profile.join(format!("removed-{scope}.generation"))
}

fn generation(profile: &Path, account: i64, chat: i64, label: &str) -> Result<String> {
    let path = generation_path(profile, account, chat, label);
    if !path.try_exists()? {
        return Ok(String::new());
    }
    let meta = fs::symlink_metadata(&path)?;
    ensure!(
        meta.is_file() && !unsafe_meta(&meta) && meta.len() == 64 && paths::resolve(&path)? == path,
        TAKEN
    );
    let nonce = fs::read_to_string(path)?;
    ensure!(blake3::Hash::from_hex(&nonce).is_ok(), TAKEN);
    Ok(format!("/{nonce}"))
}

// An explicit removal retires the previous local binding and index without
// touching a source file. Only a deliberate reconnection can claim the new one.
pub(super) fn retire(
    profile: &Path,
    account: i64,
    chat: i64,
    label: &str,
    nonce: &str,
) -> Result<()> {
    let previous = generation(profile, account, chat, label)?;
    let next = blake3::hash(format!("{previous}/{nonce}").as_bytes());
    let mut tmp = tempfile::NamedTempFile::new_in(profile)?;
    tmp.write_all(next.to_string().as_bytes())?;
    tmp.as_file().sync_all()?;
    tmp.persist(generation_path(profile, account, chat, label))?;
    Ok(())
}

pub(super) fn reconnect(profile: &Path, account: i64, chat: i64, folder: &Path) -> Result<Value> {
    let root = checked_source(folder, profile, account)?;
    let label = root.file_name().and_then(|v| v.to_str()).context(TAKEN)?;
    let _pin = pin(&root)?;
    super::removal::check_sync(profile, account, chat, label)?;
    ensure!(
        !generation(profile, account, chat, label)?.is_empty()
            && binding(profile, account, chat, &root, true)? != Some(false),
        TAKEN
    );
    Ok(json!({"ok":true}))
}

fn index_path(profile: &Path, account: i64, chat: i64, root: &Path) -> Result<PathBuf> {
    let label = root.file_name().and_then(|v| v.to_str()).context(TAKEN)?;
    let epoch = generation(profile, account, chat, label)?;
    let identity = key(&format!(
        "{account}/{chat}{epoch}/{}",
        root.to_str().context("Неверный путь папки")?
    ));
    Ok(profile.join(format!("sync-v1-{identity}.json")))
}

// Telegram stores the leaf folder name. Bind that name to one canonical
// local root per account/chat, including after stopping sync or restarting.
const TAKEN: &str = "В этом чате уже есть другая папка с таким именем. Создайте отдельный чат или переименуйте папку.";

fn binding(
    profile: &Path,
    account: i64,
    chat: i64,
    root: &Path,
    claim: bool,
) -> Result<Option<bool>> {
    let label = root
        .file_name()
        .and_then(|n| n.to_str())
        .context("Выберите папку")?;
    let epoch = generation(profile, account, chat, label)?;
    let scope = key(&format!("{account}/{chat}/{label}{epoch}"));
    let path = profile.join(format!("folder-{scope}.root"));
    let identity = key(root.to_str().context("Выберите папку")?);
    if path.try_exists()? {
        let meta = fs::symlink_metadata(&path)?;
        ensure!(
            meta.is_file()
                && !unsafe_meta(&meta)
                && meta.len() == 64
                && paths::resolve(&path)? == path,
            "{TAKEN}"
        );
        return Ok(Some(fs::read_to_string(path)? == identity));
    }
    if claim {
        let mut temp = tempfile::NamedTempFile::new_in(profile)?;
        temp.write_all(identity.as_bytes())?;
        temp.as_file().sync_all()?;
        temp.persist_noclobber(path).context(TAKEN)?;
    }
    Ok(None)
}

pub(super) fn folder_status(
    drive: &mut impl Drive,
    profile: &Path,
    account: i64,
    chat: i64,
    folder: &Path,
) -> Result<Value> {
    let root = checked_source(folder, profile, account)?;
    let _pin = pin(&root)?;
    let profile = paths::resolve(profile)?;
    let name = root.file_name().and_then(|s| s.to_str()).context(TAKEN)?;
    super::removal::check_sync(&profile, account, chat, name)?;
    if let Some(same) = binding(&profile, account, chat, &root, false)? {
        return Ok(json!({"ok":true,"state":if same {"known"} else {"conflict"}}));
    }
    let label = root
        .file_name()
        .and_then(|n| n.to_str())
        .context("Выберите папку")?;
    if !generation(&profile, account, chat, label)?.is_empty() {
        return Ok(json!({"ok":true,"state":"removed"}));
    }
    let folded = label.to_uppercase();
    let mut before = None;
    let mut shared = false;
    for _ in 0..10_000 {
        tfs_telegram::transfer::check()?;
        let page = drive.group_page(before)?;
        for file in page.files {
            if file.chat_id != chat {
                continue;
            }
            let Some((name, _)) = tree_path(&file).and_then(|p| p.split_once('/')) else {
                continue;
            };
            if name.to_uppercase() == folded {
                return Ok(
                    json!({"ok":true,"state":if name==label {"existing"} else {"conflict"}}),
                );
            }
            shared = true;
        }
        let Some(next) = page.next else {
            return Ok(json!({"ok":true,"state":if shared {"shared"} else {"new"}}));
        };
        ensure!(
            next > 0 && before.is_none_or(|old| next < old),
            "Повтор страницы Telegram"
        );
        before = Some(next);
    }
    anyhow::bail!("Не удалось проверить всю историю чата.")
}

#[cfg(windows)]
fn replace_with_backup(dest: &Path, replacement: &Path, backup: &Path) -> std::io::Result<()> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::Storage::FileSystem::ReplaceFileW;
    let wide = |p: &Path| p.as_os_str().encode_wide().chain([0]).collect::<Vec<_>>();
    // SAFETY: all three NUL-terminated buffers live through the synchronous call.
    if unsafe {
        ReplaceFileW(
            wide(dest).as_ptr(),
            wide(replacement).as_ptr(),
            wide(backup).as_ptr(),
            0,
            std::ptr::null(),
            std::ptr::null(),
        )
    } == 0
    {
        return Err(std::io::Error::last_os_error());
    }
    Ok(())
}

#[cfg(not(windows))]
fn replace_with_backup(dest: &Path, replacement: &Path, backup: &Path) -> std::io::Result<()> {
    fs::hard_link(dest, backup)?;
    fs::rename(replacement, dest)
}

// Only a previously synchronized, unchanged file can be replaced. A caption
// alone never authorizes writing into the selected folder.
pub(super) fn restore_version(
    folder: Option<&Path>,
    profile: &Path,
    account: i64,
    current: &DriveFile,
    stage: &Path,
    hash: blake3::Hash,
    publish: impl FnOnce() -> Result<Restore>,
) -> Result<Restore> {
    const LOCAL: &str = "Сначала синхронизируйте файл. Правки на компьютере сохранены.";
    let Some(folder) = folder else {
        return publish();
    };
    ensure!(!project_secret(&current.name), "{LOCAL}");
    let root = writable_root(folder, profile, account)?;
    let _root = pin(&root)?;
    ensure!(
        binding(
            &paths::resolve(profile)?,
            account,
            current.chat_id,
            &root,
            false
        )? != Some(false),
        "{TAKEN}"
    );
    let label = root.file_name().and_then(|s| s.to_str()).context(LOCAL)?;
    let item = parse_in(label, current.chat_id, current.clone()).context(LOCAL)?;
    let path = index_path(profile, account, current.chat_id, &root)?;
    let mut index = Index::load(&path)?;
    Journal::recover(&path, &mut index)?;
    let id = key(&item.relative);
    let record = index.records.get_mut(&id).context(LOCAL)?;
    ensure!(
        !record.conflict() && record.id == current.id && record.remote == item.hash,
        "{LOCAL}"
    );
    let (parent, _pins) = destination(&root, &item.relative, false)?;
    let dest = parent.join(&current.name);
    let unchanged = |path: &Path| -> Result<File> {
        ensure!(
            !unsafe_meta(&fs::symlink_metadata(path)?) && paths::resolve(path)? == path,
            "{LOCAL}"
        );
        let reader = files::checked_source(path)?;
        ensure!(
            super::cloud::single_link(&reader)? && digest(reader.try_clone()?)? == item.hash,
            "{LOCAL}"
        );
        Ok(reader)
    };
    drop(unchanged(&dest)?);
    let size = fs::metadata(stage)?.len();
    tfs_agent::check_space(&parent, size)?;
    let staging = tempfile::Builder::new()
        .prefix(".tfs-")
        .tempdir_in(&parent)?;
    let pin_staging = pin(staging.path())?;
    let replacement = staging.path().join("download.part");
    let mut output = File::create_new(&replacement)?;
    tfs_telegram::transfer::copy(File::open(stage)?, &mut output)?;
    output.sync_all()?;
    drop(output);
    files::downloaded(&replacement, size)?;
    ensure!(
        digest(File::open(&replacement)?)? == hash.to_string(),
        "{LOCAL}"
    );
    let guard = files::checked_source(&replacement)?;
    let result = publish()?;
    let Restore::Published(sent) = &result else {
        return Ok(result);
    };
    let changed = "Версия сохранена в Telegram. Файл на компьютере изменился. Проверьте папку.";
    drop(unchanged(&dest).context(changed)?);
    // Retain a racing editor save even if it replaced the path just after
    // the final check. Only discard the backup after verifying its bytes.
    drop(guard);
    let saved = staging.keep();
    let original = saved.join("original.bak");
    replace_with_backup(&dest, &replacement, &original).context(changed)?;
    let prior =
        unchanged(&original).with_context(|| format!("{changed} {}", original.display()))?;
    record.id = sent.id;
    record.remote = hash.to_string();
    record.review_base = None;
    record.review_from = None;
    record.local.clone_from(&record.remote);
    record.size = size;
    record.modified = None;
    index.store(&path)?;
    drop(prior);
    fs::remove_file(original)?;
    drop(pin_staging);
    fs::remove_dir(saved)?;
    Ok(result)
}

// Only idempotent reads may be repeated. Never reissue sendMessage here.
fn read_retry<T>(mut read: impl FnMut() -> Result<T>) -> Result<T> {
    match read() {
        Err(err) if tfs_telegram::SyncStop::is_transient(&err) => {
            for _ in 0..10 {
                tfs_telegram::transfer::check()?;
                std::thread::sleep(std::time::Duration::from_millis(100));
            }
            read()
        }
        result => result,
    }
}

fn changes(
    drive: &mut impl Drive,
    root: &str,
    cursor: i64,
    recent: bool,
    local_only: Option<&BTreeMap<String, Local>>,
    stats: &mut Stats,
) -> Result<(i64, BTreeMap<String, Remote>)> {
    let mut changes = BTreeMap::<String, Remote>::new();
    let mut high = cursor;
    let mut before = None;
    loop {
        let mut page = read_retry(|| drive.page(before))?;
        // The recent history can be ahead of the search index. Only advance
        // the search cursor from actual search results.
        high = high.max(page.files.iter().map(|f| f.id).max().unwrap_or(0));
        if recent && before.is_none() {
            stats.add_history(drive, 0, &mut page)?;
        }
        for file in page.files {
            if let Some(item) = parse(root, file) {
                let id = key(&item.relative);
                if local_only.is_some_and(|paths| !paths.contains_key(&id)) {
                    continue;
                }
                if changes
                    .get(&id)
                    .is_none_or(|older| older.file.id < item.file.id)
                {
                    changes.insert(id, item);
                    ensure!(
                        changes.len() <= MAX_ENTRIES,
                        "Слишком много документов в папке"
                    );
                }
            }
        }
        // Revisit a whole page so slightly delayed search indexing is harmless.
        let Some(next) = page.next.filter(|&n| n > cursor) else {
            break;
        };
        ensure!(
            before.is_none_or(|old| next < old),
            "Повтор страницы Telegram"
        );
        before = Some(next);
    }
    Ok((high, changes))
}

// TDLib may keep a temporary copy of the current file while we write the
// destination. Reserve the whole incoming batch plus one such copy if both
// paths are on the same drive. Keep the per-file checks for concurrent writes.
fn downloads_fit(root: &Path, profile: &Path, remote: &BTreeMap<String, Remote>) -> Result<bool> {
    let mut total = 0u64;
    let mut largest = 0;
    for item in remote.values() {
        let Some(next) = total.checked_add(item.file.size) else {
            return Ok(false);
        };
        total = next;
        largest = largest.max(item.file.size);
    }
    let available = tfs_agent::available_space(root)?;
    if root.ancestors().last() == profile.ancestors().last() {
        Ok(total
            .checked_add(largest)
            .is_some_and(|needed| needed <= available))
    } else {
        Ok(total <= available && largest <= tfs_agent::available_space(profile)?)
    }
}

#[derive(Default)]
struct Review {
    dots: Vec<String>,
    secrets: Vec<String>,
}

// Reuse the scanner's path, link, attribute, database and mask checks.
// This operation reads metadata only and never creates a chat binding.
pub(super) fn review(
    profile: &Path,
    account: i64,
    folder: &Path,
    mut rules: Rules,
    backup: bool,
) -> Result<Value> {
    rules.validate(backup)?;
    let root = checked_source(folder, profile, account)?;
    rules.dot_names = true;
    rules.environment_files = false;
    rules.approved_secrets.clear();
    let mut stats = Stats {
        review: Some(Review::default()),
        ..Stats::default()
    };
    scan(&rules, &root, &mut stats, backup, |_| {})?;
    let mut review = stats.review.context("Проверьте правила выбора файлов.")?;
    review.dots.sort_unstable();
    review.secrets.sort_unstable();
    Ok(json!({"ok":true, "dots":review.dots, "secrets":review.secrets}))
}

#[derive(Default)]
struct Stats {
    empty_dirs: Option<Vec<String>>,
    review: Option<Review>,
    unconfirmed: bool,
    issues: Vec<Value>,
    notices: Vec<[u8; 32]>,
    retry_connection: bool,
    unreadable: BTreeSet<String>,
    audited: i64,
    history_floor: i64,
    exclusions: Option<Vec<Exclusion>>,
    excluded_count: usize,
    unresolved_cloud: bool,
    collisions: BTreeSet<String>,
    uploaded: u64,
    downloaded: u64,
    conflicts: u64,
    skipped: u64,
}

#[derive(Serialize, PartialEq, Eq)]
pub(super) struct Exclusion {
    path: String,
    directory: bool,
    reason: &'static str,
}

impl Exclusion {
    pub(super) fn server_marker(&self) -> bool {
        !self.directory && rules::server_marker(self.path.rsplit('/').next().unwrap_or_default())
    }
}

impl Stats {
    // Keep a physical boundary even if none of these messages are documents.
    // A busy group can have years of conversation after our previous upload.
    fn add_history(
        &mut self,
        drive: &mut impl Drive,
        chat: i64,
        page: &mut DrivePage,
    ) -> Result<()> {
        let (head, _) = read_retry(|| drive.history(chat, None))?;
        self.history_floor = head.next.unwrap_or_default();
        page.files.extend(head.files);
        Ok(())
    }

    // The UI only receives bounded examples. Hash every path/reason pair so
    // changing the last omitted item is still a new warning. Order is irrelevant.
    fn notice(&mut self, relative: &str, reason: &str) {
        let mut hash = blake3::Hasher::new();
        hash.update(reason.as_bytes());
        hash.update(b"\0");
        hash.update(relative.as_bytes());
        self.notices.push(*hash.finalize().as_bytes());
    }

    fn warning_key(&mut self) -> Option<String> {
        if self.notices.is_empty() {
            return None;
        }
        self.notices.sort_unstable();
        Some(blake3::hash(self.notices.as_flattened()).to_string())
    }

    fn conflict(&mut self, id: &str) {
        self.conflicts += 1;
        self.notice(id, "conflict");
    }

    fn skipped(&mut self, relative: &str, reason: &str) {
        self.skipped += 1;
        self.notice(relative, reason);
    }

    fn issue(&mut self, relative: &str, reason: &str) {
        self.skipped(relative, reason);
        if reason == "pending" && !self.unconfirmed {
            self.unconfirmed = true;
            // Older clients rely on this example to request reconciliation.
            if self.issues.len() == 64 {
                self.issues.pop();
            }
        }
        if self.issues.len() < 64 {
            self.issues
                .push(json!({"relative":relative,"reason":reason}));
        }
    }

    fn failure(&mut self, relative: &str, reason: &str, error: anyhow::Error) -> Result<()> {
        if tfs_telegram::stops_sync(&error) {
            return Err(error);
        }
        self.issue(relative, reason);
        Ok(())
    }

    fn skip(&mut self, path: String, meta: &Metadata, reason: &'static str, backup: bool) {
        self.skipped += 1;
        if !backup {
            self.notice(&path, reason);
        }
        self.excluded_count += 1;
        if let Some(items) = &mut self.exclusions
            && (backup || items.len() < 200)
        {
            items.push(Exclusion {
                path,
                directory: meta.is_dir(),
                reason,
            });
        }
    }
}

struct Local {
    relative: String,
    size: u64,
    modified: Option<u64>,
}

// Remember only the path hash. A policy skip is never trusted by timestamp
// or name: prove the current reason on each sweep, under pinned parents.
fn blocked_reason(root: &Path, label: &str, item: &Local, limit: u64) -> Option<&'static str> {
    if item.size > limit {
        return Some("size");
    }
    if caption_too_long(label, &item.relative) {
        return Some("path");
    }
    if directory_entry(&item.relative, item.size) {
        return None;
    }
    let (parent, _pins) = destination(root, &item.relative, false).ok()?;
    let path = parent.join(item.relative.rsplit('/').next()?);
    files::source(&path)
        .err()
        .filter(|e| e.is::<files::Database>())
        .map(|_| "databaseType")
}

fn caption_too_long(label: &str, relative: &str) -> bool {
    PREFIX.len() + 66 + label.encode_utf16().count() + relative.encode_utf16().count() > MAX_CAPTION
}

fn read_reason(error: &anyhow::Error) -> &'static str {
    use std::io::ErrorKind;
    if error.is::<files::Database>() {
        return "databaseType";
    }
    match error.downcast_ref::<std::io::Error>().map(|e| e.kind()) {
        Some(ErrorKind::NotFound | ErrorKind::NotADirectory) => "missing",
        Some(ErrorKind::PermissionDenied) => "denied",
        Some(ErrorKind::StorageFull) => "space",
        _ => "read",
    }
}

// A delayed send is scoped to the original names. Do not enumerate unrelated
// trees or create missing parents. Pin each parent again before opening a file.
fn retry_items(
    rules: &Rules,
    root: &Path,
    paths: &[String],
    stats: &mut Stats,
) -> Result<BTreeMap<String, Local>> {
    let mut found = BTreeMap::new();
    for relative in paths {
        tfs_telegram::transfer::check()?;
        // Editors create owner and swap files on open. They aren't failed saves.
        if reserved_leaf(relative) {
            continue;
        }
        if let Some(reason) = rules.sync_exclusion(relative) {
            if reason != "service" {
                stats.issue(relative, "rules");
            }
            continue;
        }
        let id = key(relative);
        if let Some(item) = found.get(&id) {
            let item: &Local = item;
            ensure!(
                item.relative == *relative,
                "Имена файлов неоднозначны для Windows"
            );
            continue;
        }
        let mut inspect = || -> Result<Option<Metadata>> {
            let (dir, _pins) = destination(root, relative, false)?;
            let file = root.join(relative);
            if !plain_parents(root, &file) {
                stats.issue(relative, "server");
                return Ok(None);
            }
            if rules::sidecar(&dir, relative.rsplit('/').next().unwrap_or_default()) {
                stats.issue(relative, "databaseType");
                return Ok(None);
            }
            Ok(Some(fs::symlink_metadata(&file)?))
        };
        match inspect() {
            Ok(None) => continue,
            Ok(Some(meta)) if meta.is_file() && !unsafe_meta(&meta) => {
                found.insert(
                    id,
                    Local {
                        relative: relative.clone(),
                        size: meta.len(),
                        modified: timestamp(&meta),
                    },
                );
            }
            Ok(_) => stats.issue(relative, "rules"),
            Err(e) => stats.issue(relative, read_reason(&e)),
        }
    }
    Ok(found)
}

fn scan(
    rules: &Rules,
    root: &Path,
    stats: &mut Stats,
    backup: bool,
    mut directory: impl FnMut(&str),
) -> Result<BTreeMap<String, Local>> {
    let mut found = BTreeMap::<String, Local>::new();
    let mut dirs = vec![(root.to_path_buf(), String::new())];
    let mut count = 0;
    while let Some((path, parent)) = dirs.pop() {
        let _dir = pin(&path)?;
        ensure!(paths::resolve(&path)? == path, "Каталог изменился");
        let siblings = dirs.len();
        let before = count;
        for item in fs::read_dir(&path)? {
            tfs_telegram::transfer::check()?;
            count += 1;
            ensure!(
                count <= MAX_ENTRIES,
                "Для синхронизации выберите папку до 100 000 элементов"
            );
            let item = item?;
            let leaf = item.file_name();
            let name = leaf.to_string_lossy();
            // SQL data directories also contain numeric or extensionless files.
            // Suppress the whole subtree, even if its marker is enumerated last.
            if rules::server_marker(&name) && (!backup || !rules.databases) {
                ensure!(
                    !parent.is_empty(),
                    "Для папки серверной базы используйте экспорт базы данных."
                );
                dirs.truncate(siblings);
                let prefix = format!("{parent}/");
                found.retain(|_, f| !f.relative.starts_with(&prefix));
                if let Some(review) = &mut stats.review {
                    review.secrets.retain(|name| !name.starts_with(&prefix));
                    review
                        .dots
                        .retain(|name| name != &parent && !name.starts_with(&prefix));
                }
                stats.unreadable.insert(key(&parent));
                stats.skip(parent.clone(), &_dir.metadata()?, "server", backup);
                break;
            }
            let meta = match item.metadata() {
                Ok(meta) => meta,
                Err(e) if backup => return Err(e.into()),
                Err(e) => {
                    let relative = if parent.is_empty() {
                        name.into_owned()
                    } else {
                        format!("{parent}/{name}")
                    };
                    stats.unreadable.insert(key(&relative));
                    stats.issue(&relative, read_reason(&e.into()));
                    continue;
                }
            };
            #[cfg(windows)]
            {
                use std::os::windows::fs::MetadataExt;
                // A cloud placeholder may already be hydrated, but the
                // ordinary reader still cannot safely follow its reparse tag.
                stats.unresolved_cloud |=
                    meta.file_attributes() & (0x400 | 0x1000 | 0x40000 | 0x400000) != 0;
            }
            if !backup && meta.is_file() && rules::editor_file(&name) {
                continue;
            }
            let mut reason = if leaf.to_str().is_none() {
                Some("name")
            } else if meta.is_file() && rules::sidecar(&path, &name) {
                Some(if backup { "database" } else { "databaseType" })
            } else if unsafe_meta(&meta) {
                Some("attributes")
            } else {
                rules.exclusion(
                    &name,
                    if !backup && meta.is_dir() {
                        NamePolicy::SyncDirectory
                    } else if !backup {
                        NamePolicy::Sync
                    } else if meta.is_file() {
                        NamePolicy::BackupFile
                    } else {
                        NamePolicy::BackupDirectory
                    },
                )
            };
            let relative = if parent.is_empty() {
                name.into_owned()
            } else {
                format!("{parent}/{name}")
            };
            if !backup && meta.is_file() && reserved_leaf(&relative) {
                stats.skip(relative, &meta, "service", backup);
                continue;
            }
            if relative.split('/').count() > 64 {
                stats.skip(relative, &meta, "depth", backup);
                continue;
            }
            if !matches!(
                reason,
                Some("attributes" | "name" | "database" | "databaseType")
            ) {
                let name = relative.rsplit('/').next().unwrap_or_default();
                let secret = meta.is_file() && reason.is_some() && rules.can_review(name);
                if let Some(review) = &mut stats.review {
                    if secret {
                        review.secrets.push(relative.clone());
                    } else if reason.is_none() && name.starts_with('.') {
                        review.dots.push(relative.clone());
                    }
                }
                if secret {
                    reason = (!rules.approved_secrets.contains(&relative)).then_some("sensitive");
                }
            }
            // A preview never needs the full sync index or file timestamps.
            if stats.review.is_some() && !meta.is_dir() {
                continue;
            }
            if let Some(reason) = reason {
                stats.skip(relative, &meta, reason, backup);
            } else if meta.is_dir() {
                directory(&relative);
                dirs.push((item.path(), relative));
            } else if meta.is_file() {
                ensure!(
                    found
                        .insert(
                            key(&relative),
                            Local {
                                relative,
                                size: meta.len(),
                                modified: timestamp(&meta),
                            }
                        )
                        .is_none(),
                    "Имена файлов неоднозначны для Windows"
                );
            } else {
                stats.skip(relative, &meta, "attributes", backup);
            }
        }
        // Only physically empty directories count. Filtered or unreadable
        // children must never make a directory appear empty.
        if before == count
            && let Some(entries) = &mut stats.empty_dirs
        {
            entries.push(parent);
        }
    }
    Ok(found)
}

pub(super) fn checked_source(folder: &Path, profile: &Path, account: i64) -> Result<PathBuf> {
    let root = files::selection(folder)?;
    paths::check_source(&root)?;
    check_root(root, profile, account)
}

fn writable_root(folder: &Path, profile: &Path, account: i64) -> Result<PathBuf> {
    let root = files::selection(folder)?;
    paths::check_folder(&root)?;
    check_root(root, profile, account)
}

fn import_root(folder: &Path, profile: &Path, account: i64) -> Result<PathBuf> {
    ensure!(folder.is_absolute(), "Выберите папку");
    // Only the confirmed CF root itself may have a cloud tag. All ancestors,
    // nested directories and new leaves must still be ordinary entries.
    let parent = paths::resolve(folder.parent().context("Выберите папку")?)?;
    let root = parent.join(folder.file_name().context("Выберите папку")?);
    let _guard = pin_directory(&root, true)?;
    ensure!(root.canonicalize()? == root, "Каталог изменился");
    paths::check_folder(&root)?;
    check_root(files::validate_selection(root)?, profile, account)
}

fn check_root(root: PathBuf, profile: &Path, account: i64) -> Result<PathBuf> {
    let profile = paths::resolve(profile)?;
    root.file_name()
        .and_then(|s| s.to_str())
        .filter(|s| allowed(s))
        .context("Выберите отдельную папку с документами")?;
    ensure!(
        account > 0 && !paths::overlaps(&root, &profile),
        "Проверьте аккаунт и папку"
    );
    Ok(root)
}

pub(super) fn backup_items(
    rules: &Rules,
    root: &Path,
    online: Option<&mut BTreeSet<String>>,
) -> Result<(Vec<tfs_agent::Item>, Vec<Exclusion>)> {
    let mut stats = Stats {
        exclusions: Some(Vec::new()),
        ..Stats::default()
    };
    let mut items = Vec::new();
    rules.validate(true)?;
    let mut files = scan(rules, root, &mut stats, true, |path| {
        items.push(tfs_agent::Item {
            path: path.into(),
            directory: true,
            size: 0,
            modified_ns: None,
        })
    })?;
    ensure!(
        !stats.unresolved_cloud,
        "Копия остановлена. Подключите облачную папку в NoTFS или выберите папку без ссылок."
    );
    let mut exclusions = stats.exclusions.unwrap_or_default();
    for dir in exclusions
        .iter()
        .filter(|e| e.directory && e.reason == "server")
    {
        let prefix = format!("{}/", dir.path);
        items.retain(|i| i.path != dir.path && !i.path.starts_with(&prefix));
    }
    let detect_idle = online.is_none() && rules.databases;
    if let Some(online) = online.filter(|_| rules.databases) {
        let journals: BTreeSet<_> = exclusions
            .iter()
            .filter(|e| e.reason == "database")
            .map(|e| e.path.as_str())
            .collect();
        let other_names = journals
            .iter()
            .filter_map(|path| journal_base(path))
            .collect::<BTreeSet<_>>();
        let previously_captured = std::mem::take(online);
        for file in files.values_mut() {
            if previously_captured.contains(&file.relative) {
                online.insert(file.relative.clone());
                continue;
            }
            if !rules::sqlite_name(&file.relative) && !other_names.contains(file.relative.as_str())
            {
                continue;
            }
            tfs_telegram::transfer::check()?;
            let base = &file.relative;
            let wal = format!("{base}-wal");
            let has_wal = journals.contains(wal.as_str());
            let has_shm = journals.contains(format!("{base}-shm").as_str());
            let rollback = journals.contains(format!("{base}-journal").as_str());
            if has_wal != has_shm || has_wal && rollback {
                continue;
            }
            if super::backup::sqlite::active(root, base, has_wal, rollback).unwrap_or(false) {
                if has_wal {
                    file.size = file
                        .size
                        .saturating_add(fs::symlink_metadata(root.join(wal))?.len());
                }
                online.insert(base.to_owned());
            }
        }
        exclusions.retain(|e| {
            e.reason != "database" || !journal_base(&e.path).is_some_and(|p| online.contains(p))
        });
    }
    // A SQLite journal may contain committed data missing from the main file.
    for i in 0..exclusions.len() {
        if exclusions[i].reason == "database"
            && let Some(base) = journal_base(&exclusions[i].path)
            && let Some(file) = files.remove(&key(base))
        {
            exclusions.push(Exclusion {
                path: file.relative,
                directory: false,
                reason: "database",
            });
        }
    }
    if detect_idle {
        // Declining online snapshots must not remove closed databases from
        // this job. A writable rollback-mode database may have no journal
        // between transactions, so check the remaining SQLite candidates.
        for file in files.values() {
            if rules::sqlite_name(&file.relative) {
                tfs_telegram::transfer::check()?;
                if super::backup::sqlite::active(root, &file.relative, false, false)
                    .unwrap_or(false)
                {
                    exclusions.push(Exclusion {
                        path: file.relative.clone(),
                        directory: false,
                        reason: "database",
                    });
                }
            }
        }
        for item in exclusions.iter().filter(|e| e.reason == "database") {
            files.remove(&key(&item.path));
        }
    }
    if files.is_empty() && exclusions.iter().any(|e| e.reason == "database") {
        anyhow::bail!(
            "База данных пропущена. Закройте программу и повторите попытку или экспортируйте данные."
        );
    }
    ensure!(
        !files.is_empty() || exclusions.is_empty(),
        "В папке нет доступных данных для Backup."
    );
    items.extend(files.into_values().map(|f| tfs_agent::Item {
        path: f.relative,
        directory: false,
        size: f.size,
        modified_ns: f.modified,
    }));
    items.sort_unstable_by(|a, b| a.path.cmp(&b.path));
    exclusions.sort_unstable_by(|a, b| a.path.cmp(&b.path));
    Ok((items, exclusions))
}

// Compare only the selected account's own documents already seen in the
// current chat. A filename/size match on its own does not prove delivery.
pub(super) fn compare<'a>(
    (rules, paths): (&Rules, Option<&[String]>),
    profile: &Path,
    account: i64,
    chat: i64,
    folder: &Path,
    seen: impl Iterator<Item = &'a DriveFile>,
    receipt: impl Fn(&DriveFile) -> Option<String>,
) -> Result<Value> {
    let root = checked_source(folder, profile, account)?;
    let _pin = pin(&root)?;
    let label = root
        .file_name()
        .and_then(|n| n.to_str())
        .context("Выберите папку")?;
    let index = Index::load(&index_path(profile, account, chat, &root)?)?;
    let mut stats = Stats::default();
    rules.validate(false)?;
    let local = match paths {
        Some(paths) => {
            ensure!((1..=64).contains(&paths.len()), "Проверьте папку и чат");
            retry_items(rules, &root, paths, &mut stats)?
        }
        None => scan(rules, &root, &mut stats, false, |_| {})?,
    };
    let mut remote = BTreeMap::new();
    for file in seen.filter(|f| {
        f.mine
            && f.chat_id == chat
            && f.id > 0
            && (rules.sync_path(&f.name) || project_secret(&f.name))
    }) {
        let mut hash = None;
        let mut path = file.name.as_str();
        if let Some(tag) = file.caption.strip_prefix(PREFIX) {
            let Some((sum, full)) = tag.split_once('\n') else {
                continue;
            };
            let Some((base, relative)) = full.split_once('/') else {
                continue;
            };
            if base != label
                || relative.rsplit('/').next() != Some(&file.name)
                || blake3::Hash::from_hex(sum).is_err()
            {
                continue;
            }
            path = relative;
            hash = Some(sum.to_owned());
        } else if file.caption.starts_with("#TFSVersion1_")
            && let Some(sum) = file
                .caption
                .lines()
                .next()
                .and_then(|line| line.split_whitespace().next_back())
            && blake3::Hash::from_hex(sum).is_ok()
        {
            if let Some(full) = tree_path(file) {
                let Some((base, relative)) = full.split_once('/') else {
                    continue;
                };
                if base != label {
                    continue;
                }
                path = relative;
            }
            hash = Some(sum.to_owned());
        }
        let id = key(path);
        if !local.contains_key(&id) || !rules.sync_path(path) {
            continue;
        }
        let hash = hash.or_else(|| receipt(file));
        let entry = remote.entry(id).or_insert((file, hash.clone()));
        if file.id > entry.0.id {
            *entry = (file, hash);
        }
    }
    let mut entries = Vec::new();
    for (id, item) in local {
        tfs_telegram::transfer::check()?;
        let mut message = 0;
        let mut state = match index.records.get(&id) {
            Some(record) if !record.conflict() => "indexed",
            Some(_) => "unknown",
            None => "local",
        };
        if let Some((file, hash)) = remote.get(&id) {
            message = file.id;
            state = if index.records.get(&id).is_some_and(|r| r.id == 0) {
                "unknown"
            } else if item.size != file.size {
                "changed"
            } else if let Some(expected) = hash {
                let read = || -> Result<String> {
                    let (parent, _pins) = destination(&root, &item.relative, false)?;
                    let (path, input) = files::source(&parent.join(&file.name))?;
                    ensure!(path.starts_with(&root), "Путь изменился");
                    digest(input)
                };
                match read() {
                    Ok(actual) if &actual == expected => "synced",
                    Ok(_) => "changed",
                    Err(_) => "unknown",
                }
            } else {
                "similar"
            };
        }
        entries.push(
            json!({"relative":item.relative,"size":item.size,"message":message,"state":state,
            "date":item.modified.unwrap_or_default()/1_000_000_000}),
        );
    }
    Ok(json!({"ok":true,"entries":entries,"skipped":stats.skipped,"lastAudit":index.last_audit}))
}

#[cfg(test)]
fn run(
    drive: &mut impl Drive,
    profile: &Path,
    account: i64,
    chat: i64,
    folder: &Path,
    limit: u64,
) -> Result<Value> {
    run_progress(
        drive,
        profile,
        account,
        chat,
        folder,
        Policy {
            receive: true,
            snapshot: None,
            rules: &Rules::SYNC,
            limit,
            repair: false,
            retry: None,
            approval: None,
            resend: None,
            imports: None,
        },
        &mut |_| Ok(()),
    )
}

// A group is push-only. Never pass group documents to the download loop.
// Look for replacement messages even if the local index is stale or lost.
fn audit_group(
    drive: &mut impl Drive,
    chat: i64,
    label: &str,
    local: &BTreeMap<String, Local>,
    index: &mut Index,
    stats: &mut Stats,
    since: Option<i64>,
) -> Result<BTreeMap<String, Remote>> {
    let mut before = None;
    let mut tagged = BTreeMap::<String, Remote>::new();
    let mut complete = true;
    let mut other = BTreeSet::new();
    let mut pages = 0;
    loop {
        pages += 1;
        ensure!(pages <= 10_000, "Не удалось проверить всю историю чата.");
        let mut page = read_retry(|| drive.group_page(before))?;
        if before.is_none() {
            stats.add_history(drive, chat, &mut page)?;
        }
        for file in page.files {
            if file.chat_id != chat || !file.mine || file.id <= 0 {
                continue;
            }
            stats.audited = stats.audited.max(file.id);
            if file.caption.starts_with(PREFIX) || file.caption.starts_with("#TFSVersion1_") {
                if let Some(item) = parse_in(label, chat, file) {
                    let k = key(&item.relative);
                    if !local.contains_key(&k) {
                        if index.records.get(&k).is_some_and(|r| r.id < item.file.id) {
                            complete = false;
                        }
                    } else if tagged.get(&k).is_none_or(|x| x.file.id < item.file.id) {
                        tagged.insert(k, item);
                    }
                }
            } else {
                let k = key(&file.name);
                if local.get(&k).is_some_and(|x| x.size == file.size) {
                    other.insert(k);
                }
            }
        }
        let Some(next) = page.next else { break };
        ensure!(
            next > 0 && before.is_none_or(|old| next < old),
            "Повтор страницы Telegram"
        );
        if since.is_some_and(|id| next <= id) {
            complete &= next <= index.cursor || index.records.values().all(|r| r.id >= next);
            break;
        }
        before = Some(next);
    }
    // A folder-wide cursor must not hide a missing file's revision or a skipped page.
    if !complete {
        stats.audited = index.cursor;
    }
    // A partial scan can prove a newer version exists, never that a file is missing.
    if since.is_some() {
        return Ok(tagged);
    }
    let ids: Vec<_> = index
        .records
        .iter()
        .filter(|(k, r)| {
            local.contains_key(*k)
                && !r.conflict()
                && tagged.get(*k).is_none_or(|item| item.file.id < r.id)
        })
        .map(|(_, r)| r.id)
        .collect();
    let missing = if ids.is_empty() {
        BTreeSet::new()
    } else {
        read_retry(|| drive.missing(&ids))?
    };
    // Remove stale links only in memory. An upload must be acknowledged
    // and checkpointed before replacing the persisted index entry.
    index
        .records
        .retain(|k, r| !local.contains_key(k) || !missing.contains(&r.id) || r.conflict());
    for k in other {
        if !tagged.contains_key(&k) && !index.records.contains_key(&k) {
            // An untagged same-size file may be a manual upload. No hash proof:
            // flag the collision instead of guessing or silently duplicating it.
            stats.conflict(&k);
            stats.collisions.insert(k);
        }
    }
    Ok(tagged)
}

const STALE_RESEND: &str = "Файл изменился. Перед повтором проверьте историю версий.";

fn retry_ticket(
    index: &Path,
    relative: &str,
    pending: &Record,
    current: &str,
    import: bool,
    previous: Option<&Remote>,
) -> Result<String> {
    // The index path includes account, chat or topic, root and generation.
    let prior = previous.map(|r| (r.file.id, &r.file.unique_id, &r.hash));
    Ok(blake3::hash(&serde_json::to_vec(&(
        "sync-resend-1",
        index,
        relative,
        pending,
        current,
        import,
        prior,
    ))?)
    .to_string())
}

// Inspect edits during a batch so that a rival for a waiting file can still
// stop the send. This interval is independent of the Telegram history page size.
const RIVAL_CHECK: usize = 40;

struct Rivals {
    since: i64,
    waiting: BTreeSet<String>,
    published: BTreeMap<String, (i64, i64)>,
    unseen: BTreeSet<i64>,
}

impl Rivals {
    fn track(&mut self, id: &str, base: i64, sent: i64) {
        self.published.insert(id.to_owned(), (base, sent));
        self.unseen.insert(sent);
    }

    fn check(
        &mut self,
        drive: &mut impl Drive,
        (label, chat): (&str, i64),
        remote: &mut BTreeMap<String, Remote>,
        stats: &mut Stats,
        mut imports: Option<&mut BTreeMap<String, i64>>,
    ) -> Result<()> {
        let mut before = None;
        let mut high = self.since;
        let mut scanned = 0;
        for _ in 0..10_000 {
            tfs_telegram::transfer::check()?;
            let (page, count) = read_retry(|| drive.history(chat, before))?;
            scanned += count;
            // Even after the sent document was seen, an empty reply before
            // the lower boundary can hide another version. Accept this end
            // of history only if Telegram confirms the boundary was deleted.
            if page.next.is_none() && page.files.is_empty() {
                if self.since > 0 && before.is_none_or(|id| id > self.since) {
                    self.unseen.insert(self.since);
                } else if let Some(cursor) = before {
                    self.unseen.extend(
                        self.published
                            .values()
                            .filter_map(|&(base, _)| (base < cursor).then_some(base)),
                    );
                }
            }
            for file in page.files {
                if file.chat_id != chat || !file.mine {
                    continue;
                }
                high = high.max(file.id);
                self.unseen.remove(&file.id);
                let Some(item) = parse_in(label, chat, file) else {
                    continue;
                };
                let id = key(&item.relative);
                if let Some(&(base, sent)) = self.published.get(&id) {
                    if item.file.id > base && item.file.id != sent {
                        self.published.remove(&id);
                        self.waiting.remove(&id);
                        stats.conflict(&id);
                        stats.collisions.insert(id);
                        if let Some(batch) = imports.as_deref_mut() {
                            batch.remove(&item.relative);
                        }
                    }
                } else if item.file.id > self.since
                    && self.waiting.contains(&id)
                    && remote.get(&id).is_none_or(|r| r.file.id < item.file.id)
                {
                    remote.insert(id, item);
                }
            }
            if let Some(next) = page.next {
                ensure!(
                    next > 0 && before.is_none_or(|old| next < old),
                    "Повтор страницы Telegram"
                );
                // Always reach the prior boundary. If the first response was
                // short, also cover the most recent 100 physical messages or
                // the originals of all published files, whichever comes first.
                if next > self.since
                    || scanned < 100 && self.published.values().any(|&(base, _)| base < next)
                {
                    before = Some(next);
                    continue;
                }
            }
            // A short or empty page is not proof of completion if a confirmed
            // message still exists but was missing from this history walk.
            if !self.unseen.is_empty() {
                let ids: Vec<_> = self.unseen.iter().copied().collect();
                ensure!(
                    read_retry(|| drive.missing(&ids))? == self.unseen,
                    tfs_telegram::SyncStop::cold_chat()
                );
                self.unseen.clear();
            }
            self.since = high;
            return Ok(());
        }
        anyhow::bail!("Не удалось проверить всю историю чата.")
    }
}

// A send without a reply never had its history check. Look for another version
// between its base and the receipt, at most 100 messages back like the check above.
fn hidden_rival(
    drive: &mut impl Drive,
    (label, chat): (&str, i64),
    id: &str,
    base: i64,
    sent: i64,
) -> Result<bool> {
    let mut before = sent;
    let mut scanned = 0;
    while before > base && scanned < 100 {
        tfs_telegram::transfer::check()?;
        let (page, count) = read_retry(|| drive.history(chat, Some(before)))?;
        scanned += count;
        for file in page.files {
            if file.id > base
                && file.id < sent
                && parse_in(label, chat, file).is_some_and(|item| key(&item.relative) == id)
            {
                return Ok(true);
            }
        }
        let Some(next) = page.next else {
            // An empty reply above an existing base is incomplete history.
            ensure!(
                !read_retry(|| drive.missing(&[base]))?.is_empty(),
                tfs_telegram::SyncStop::cold_chat()
            );
            break;
        };
        ensure!(next > 0 && next < before, "Повтор страницы Telegram");
        before = next;
    }
    Ok(false)
}

fn run_progress(
    drive: &mut impl Drive,
    profile: &Path,
    account: i64,
    chat: i64,
    folder: &Path,
    Policy {
        receive,
        snapshot,
        rules,
        retry,
        limit,
        repair,
        approval,
        resend,
        mut imports,
    }: Policy<'_>,
    report: &mut dyn FnMut(Value) -> Result<()>,
) -> Result<Value> {
    rules.validate(false)?;
    if let Some(choice) = resend {
        ensure!(
            repair
                && snapshot.is_none()
                && retry.is_none()
                && approval.is_none()
                && !receive
                && choice.ticket.len() == 64
                && imports
                    .as_ref()
                    .is_none_or(|batch| batch.len() == 1 && batch.contains_key(&choice.relative)),
            "{STALE_RESEND}"
        );
    }
    let saved_folder =
        chat == 0 && imports.is_none() && retry.is_none() && snapshot.is_none() && resend.is_none();
    let receive = receive && saved_folder;
    let root = if imports.is_some() {
        import_root(folder, profile, account)?
    } else if receive {
        writable_root(folder, profile, account)?
    } else {
        checked_source(folder, profile, account)?
    };
    let profile = paths::resolve(profile)?;
    let label = root
        .file_name()
        .and_then(|s| s.to_str())
        .context("Неверное имя папки")?;
    let _root = pin_directory(&root, imports.is_some())?;
    super::removal::check_sync(&profile, account, chat, label)?;
    ensure!(
        generation(&profile, account, chat, label)?.is_empty()
            || binding(&profile, account, chat, &root, false)? == Some(true),
        "Эта папка удалена из Telegram. Чтобы загрузить её снова, подключите папку вручную."
    );
    let path = index_path(&profile, account, chat, &root)?;
    let mut index = Index::load(&path)?;
    let mut journal = Journal::recover(&path, &mut index)?;
    let mut reviews = reviews::Reviews::recover(&path, &mut index)?;
    let mut stats = Stats::default();
    let source_root = snapshot.unwrap_or(&root);
    let mut local = if let Some(paths) = retry {
        let mut batch = retry_items(rules, source_root, paths, &mut stats)?;
        if snapshot.is_some() {
            for item in batch.values_mut() {
                item.modified = None;
            }
        }
        batch
    } else if let Some(batch) = imports.as_deref() {
        let mut found = BTreeMap::new();
        for relative in batch.keys() {
            if reserved_leaf(relative)
                || relative.split('/').count() > 64
                || !relative.split('/').all(allowed)
            {
                continue;
            }
            let Ok((file, _pins)) = import_path(&root, relative) else {
                continue;
            };
            let Ok(meta) = fs::symlink_metadata(&file) else {
                continue;
            };
            if meta.is_file() && !unsafe_meta(&meta) {
                found.insert(
                    key(relative),
                    Local {
                        relative: relative.clone(),
                        size: meta.len(),
                        modified: timestamp(&meta),
                    },
                );
            }
        }
        found
    } else if let Some(choice) = resend.filter(|r| !reserved_leaf(&r.relative)) {
        // A manual retry belongs to exactly one path. Only an empty directory
        // marker needs the full scan to establish that it is still empty.
        retry_items(
            rules,
            source_root,
            std::slice::from_ref(&choice.relative),
            &mut stats,
        )?
    } else {
        stats.exclusions = Some(Vec::new());
        stats.empty_dirs = Some(Vec::new());
        let mut files = scan(rules, &root, &mut stats, false, |_| {})?;
        for dir in stats.empty_dirs.take().unwrap_or_default() {
            if dir.is_empty()
                && !index.records.is_empty()
                && !index.records.contains_key(&key(EMPTY_DIR))
            {
                continue;
            }
            let relative = if dir.is_empty() {
                EMPTY_DIR.into()
            } else {
                format!("{dir}/{EMPTY_DIR}")
            };
            if !rules.sync_path(&relative) {
                stats.issue(&relative, "rules");
                continue;
            }
            files.insert(
                key(&relative),
                Local {
                    relative,
                    size: 0,
                    modified: Some(0),
                },
            );
        }
        files
    };
    // Restrict an approved retry before examining the remote side. Keep the
    // normal safety rules, including sidecars and empty directory markers.
    if let Some(choice) = resend {
        local.retain(|_, item| item.relative == choice.relative);
        ensure!(local.len() == 1, "{STALE_RESEND}");
    }
    let mut oldest_edit = None;
    let pending = local
        .keys()
        .any(|id| index.records.get(id).is_some_and(|r| r.id == 0));
    let mut full = repair || pending || (receive && index.outbound_only);
    let mut busy = Vec::new();
    let mut dirty = false;
    let mut rehash = BTreeSet::new();
    let now = std::time::SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs();
    let complete_scan = retry.is_none()
        && imports.is_none()
        && approval.is_none()
        && snapshot.is_none()
        && resend.is_none();
    let audit = complete_scan
        && (repair
            || now
                .checked_sub(index.last_audit)
                .is_none_or(|elapsed| elapsed >= 86_400));
    let mut blocked = BTreeSet::new();
    if !repair && imports.is_none() {
        for (id, item) in &local {
            if complete_scan
                && index.blocked.contains(id)
                && index.records.get(id).is_none_or(|r| r.id > 0)
            {
                tfs_telegram::transfer::check()?;
                if let Some(reason) = blocked_reason(&root, label, item, limit) {
                    stats.issue(&item.relative, reason);
                    blocked.insert(id.clone());
                    continue;
                }
                // A changed policy, replacement or unreadable file needs a
                // real reconciliation, even when size and mtime match.
                full = true;
                rehash.insert(id.clone());
            }
            let Some(r) = index.records.get(id) else {
                full = true;
                continue;
            };
            // The editor may preserve size and last-write time. For a queued
            // retry consult group history even if those fields match.
            if retry.is_some() && r.id > 0 {
                oldest_edit = Some(r.id.min(oldest_edit.unwrap_or(r.id)));
            }
            // Windows change time and file identity survive a last-write
            // timestamp reset. A daily byte audit covers missing/weak stamps.
            if !r.conflict()
                && r.id > 0
                && item.size == r.size
                && item.modified == r.modified
                && retry.is_none()
                && !directory_entry(&item.relative, item.size)
                && (audit
                    || r.stamp.is_some_and(|stamp| {
                        let Ok((parent, _pins)) = destination(&root, &item.relative, false) else {
                            return true;
                        };
                        let name = item.relative.rsplit('/').next().unwrap_or_default();
                        files::guard(&parent.join(name))
                            .ok()
                            .and_then(|f| staging::stamp(&f))
                            .is_some_and(|current| current != stamp)
                    }))
            {
                rehash.insert(id.clone());
                oldest_edit = Some(r.id.min(oldest_edit.unwrap_or(r.id)));
            } else if !r.conflict()
                && (item.modified.is_none() || r.modified != item.modified || r.size != item.size)
            {
                oldest_edit = Some(r.id.min(oldest_edit.unwrap_or(r.id)));
            }
        }
    }
    let (cursor, mut remote) = if imports.is_some() {
        let tagged = if local.is_empty() {
            BTreeMap::new()
        } else {
            audit_group(drive, chat, label, &local, &mut index, &mut stats, None)?
        };
        (index.cursor, tagged)
    } else if chat == 0 && !receive && local.is_empty() {
        (index.cursor, BTreeMap::new())
    } else if chat == 0 {
        // Even outbound-only jobs need evidence for a lost send receipt or a conflict.
        changes(
            drive,
            label,
            if full { 0 } else { index.cursor },
            full || oldest_edit.is_some(),
            (!receive).then_some(&local),
            &mut stats,
        )?
    } else {
        let tagged = if full || oldest_edit.is_some() {
            let since = oldest_edit.filter(|_| !full).map(|id| id.max(index.cursor));
            audit_group(drive, chat, label, &local, &mut index, &mut stats, since)?
        } else {
            BTreeMap::new()
        };
        (index.cursor.max(stats.audited), tagged)
    };
    ensure!(
        binding(&profile, account, chat, &root, true)? != Some(false),
        "{TAKEN}"
    );
    remote.retain(|_, item| rules.sync_path(&item.relative));
    // When receiving, an existing descendant already represents its folder.
    // In particular, do not echo a marker after a local removal.
    if receive && !remote.is_empty() {
        let parents: BTreeSet<_> = remote
            .values()
            .flat_map(|item| {
                item.relative
                    .match_indices('/')
                    .map(|(i, _)| &item.relative[..i])
            })
            .collect();
        local.retain(|id, item| {
            remote.contains_key(id)
                || !directory_entry(&item.relative, item.size)
                || item
                    .relative
                    .rsplit_once('/')
                    .is_some_and(|(dir, _)| !parents.contains(dir))
        });
    }
    let mut retry_page = retry.is_some() || resend.is_some() || !stats.unreadable.is_empty();
    if !stats.unreadable.is_empty() {
        // An unreadable entry is not a missing file. Don't restore over it
        // or into an uninspected subtree.
        remote.retain(|_, item| {
            let mut path = item.relative.as_str();
            loop {
                if stats.unreadable.contains(&key(path)) {
                    return false;
                }
                let Some((parent, _)) = path.rsplit_once('/') else {
                    return true;
                };
                path = parent;
            }
        });
    }
    let mut revisit = Vec::new();
    let mut deferred = Vec::new();
    let mut buffer = Vec::new();
    // Keep this boundary separate from the search watermark. Search can lag
    // confirmed deliveries, and advancing it here could skip incoming files.
    let mut rivals = Rivals {
        since: cursor
            .max(stats.history_floor)
            .max(index.records.values().map(|r| r.id).max().unwrap_or(0)),
        waiting: local.keys().cloned().collect(),
        published: BTreeMap::new(),
        unseen: BTreeSet::new(),
    };
    for (id, record) in &mut index.records {
        if let Some(from) = record.review_from.take() {
            let base = record.review_base.take().unwrap_or(from);
            ensure!(
                base > 0 && base <= from && from < record.id,
                "Недопустимый индекс синхронизации"
            );
            rivals.since = rivals.since.min(from);
            rivals.track(id, base, record.id);
            dirty = true;
        } else if record.id > 0
            && let Some(base) = record.review_base.take()
        {
            // An older version verified a send after the reply was lost.
            // Do not advance the chat cursor or use this as upload approval.
            ensure!(
                base > 0 && base < record.id && !record.conflict(),
                "Недопустимый индекс синхронизации"
            );
            if hidden_rival(drive, (label, chat), id, base, record.id)? {
                stats.conflict(id);
            }
            dirty = true;
        }
    }
    if !rivals.published.is_empty() {
        // A previous run verified delivery but didn't finish reading history.
        // Leave the disk checkpoints intact until the whole pass commits.
        rivals.check(
            drive,
            (label, chat),
            &mut remote,
            &mut stats,
            imports.as_deref_mut(),
        )?;
        rivals.published.clear();
    }
    let mut unchecked = 0;
    for (id, item) in local {
        tfs_telegram::transfer::check()?;
        if unchecked == RIVAL_CHECK {
            unchecked = 0;
            rivals.check(
                drive,
                (label, chat),
                &mut remote,
                &mut stats,
                imports.as_deref_mut(),
            )?;
        }
        rivals.waiting.remove(&id);
        let incoming = remote.remove(&id);
        if stats.collisions.contains(&id) {
            continue;
        }
        let relative = item.relative;
        if blocked.contains(&id) {
            continue;
        }
        if item.size > limit {
            stats.issue(&relative, "size");
            if complete_scan && index.records.get(&id).is_none_or(|r| r.id > 0) {
                blocked.insert(id);
            } else {
                retry_page |= incoming.is_some();
            }
            continue;
        }
        let old = index.records.get(&id);
        let newer = incoming.filter(|item| {
            old.is_none_or(|r| {
                item.file.id > r.id || (item.file.id == r.id && item.hash != r.remote)
            })
        });
        let pending = old.filter(|r| r.id == 0);
        ensure!(resend.is_none() || pending.is_some(), "{STALE_RESEND}");
        // A → B → A can leave the first A as the only searchable match.
        // Matching bytes from before B cannot acknowledge the last send.
        let missing = pending.filter(|r| {
            newer.as_ref().is_none_or(|n| {
                n.hash != r.local || r.review_base.is_some_and(|base| n.file.id <= base)
            })
        });
        if let Some(r) = missing
            && (!repair
                || approval.is_some()
                || snapshot.is_some()
                || newer.as_ref().is_some_and(|n| n.hash != r.remote))
        {
            // Search can lag delivery. Neither an automatic job nor an
            // unrelated revision gives us permission to publish again.
            stats.issue(&relative, "pending");
            continue;
        }
        if let Some(record) = old
            && imports.is_none()
            && retry.is_none()
            && !rehash.contains(&id)
            && (!repair || approval.is_some())
            && newer.is_none()
            && item.modified.is_some()
            && record.modified == item.modified
            && record.size == item.size
        {
            if record.conflict() {
                stats.conflict(&id);
            }
            continue;
        }
        let candidate = if imports.is_some() {
            import_path(&root, &relative)
        } else {
            destination(source_root, &relative, false).map(|(dir, pins)| {
                (
                    dir.join(relative.rsplit('/').next().unwrap_or_default()),
                    pins,
                )
            })
        };
        let Ok((file, _pins)) = candidate else {
            stats.issue(&relative, "read");
            retry_page |= newer.is_some();
            continue;
        };
        let is_dir = directory_entry(&relative, item.size);
        let marker;
        let file = if is_dir {
            ensure!(retry.is_none() && imports.is_none(), "Служебное имя NoTFS");
            let parent = file.parent().context("Нет папки")?;
            if fs::read_dir(parent)?.next().transpose()?.is_some() {
                continue;
            }
            marker = tempfile::tempdir_in(&profile)?;
            let empty = marker.path().join(EMPTY_DIR);
            File::create_new(&empty)?;
            empty
        } else {
            file
        };
        let meta = match fs::symlink_metadata(&file) {
            Ok(meta) => meta,
            Err(e) => {
                stats.issue(&relative, read_reason(&e.into()));
                retry_page |= newer.is_some();
                continue;
            }
        };
        let reason = if !meta.is_file() || unsafe_meta(&meta) {
            Some("read")
        } else if meta.len() > limit {
            Some("size")
        } else if caption_too_long(label, &relative) {
            Some("path")
        } else {
            None
        };
        if let Some(reason) = reason {
            stats.issue(&relative, reason);
            if complete_scan && matches!(reason, "size" | "path") {
                blocked.insert(id);
            } else {
                retry_page |= newer.is_some();
            }
            continue;
        }
        let source = if imports.is_some() || snapshot.is_some() {
            files::checked_source(&file).map(|guard| (file, guard))
        } else {
            files::source(&file)
        };
        let (file, guard) = match files::available(source) {
            Ok(Some(source)) => source,
            other => {
                if let Err(e) = other {
                    stats.issue(&relative, read_reason(&e));
                    if complete_scan && e.is::<files::Database>() {
                        blocked.insert(id);
                        continue;
                    }
                } else {
                    stats.skipped(&relative, "busy");
                    busy.push(relative);
                }
                retry_page |= newer.is_some();
                continue;
            }
        };
        ensure!(
            file.starts_with(if is_dir { &profile } else { source_root }),
            "Исходный файл вышел за пределы папки"
        );
        // A complete manual audit can offer one specific document. Hash
        // without staging for a prompt. Recompute from the staged bytes after
        // consent, rechecking delivery and rejecting any intervening changes.
        let recovered = pending.is_some() && missing.is_none();
        let conflict = pending.is_none()
            && (newer
                .as_ref()
                .is_some_and(|item| old.is_none_or(|r| r.remote != item.hash))
                || old.is_some_and(Record::conflict));
        let base = newer
            .as_ref()
            .map(|r| r.hash.as_str())
            .or_else(|| old.map(|r| r.remote.as_str()))
            .unwrap_or_default();
        let captured = if snapshot.is_some() {
            staging::prepared(&file, guard, (!conflict).then_some(base), limit)
        } else {
            staging::capture(
                &file,
                guard,
                &profile,
                if missing.is_some() {
                    resend.map(|_| "")
                } else {
                    (!conflict).then_some(base)
                },
                newer.is_none()
                    && old.is_some_and(|r| r.modified != item.modified || r.size != item.size),
                limit,
                &mut buffer,
            )
        };
        let capture = match captured {
            Ok(capture) => capture,
            Err(e) => {
                let reason = if e.is::<staging::Space>() {
                    "space"
                } else {
                    read_reason(&e)
                };
                if reason == "space" {
                    deferred.push(relative.clone());
                }
                stats.failure(&relative, reason, e)?;
                retry_page |= newer.is_some();
                continue;
            }
        };
        let meta = &capture.meta;
        let local = &capture.hash;
        if let Some(r) = missing {
            let ticket = retry_ticket(
                &path,
                &relative,
                r,
                local,
                imports.is_some(),
                newer.as_ref(),
            )?;
            if let Some(choice) = resend {
                ensure!(choice.ticket == ticket, "{STALE_RESEND}");
            } else {
                stats.issue(&relative, "pending");
                if let Some(issue) = stats
                    .issues
                    .last_mut()
                    .filter(|i| i["relative"] == relative && i["reason"] == "pending")
                {
                    issue["ticket"] = json!(ticket);
                }
                continue;
            }
        }
        let mut recheck = false;
        if let Some(remote) = &newer
            && missing.is_none()
            && (&remote.hash == local || recovered)
        {
            recheck = true;
            let expected = old.filter(|r| r.id == 0).map_or(meta.len(), |r| r.size);
            let verified = (|| -> Result<()> {
                ensure!(remote.file.size == expected, "Неверный размер документа");
                read_retry(|| drive.verify(&remote.file))
            })();
            if let Err(e) = verified {
                stats.failure(&relative, "verify", e)?;
                if old.is_none_or(|r| r.id != 0) {
                    // The message exists but its contents were not proven. Don't
                    // repost it if Telegram search temporarily loses the result.
                    ensure!(
                        old.is_some() || index.records.len() < MAX_ENTRIES,
                        "Переполнен индекс синхронизации"
                    );
                    let pending = Record {
                        review_from: None,
                        review_base: None,
                        stamp: None,
                        id: 0,
                        remote: String::new(),
                        local: local.clone(),
                        size: meta.len(),
                        modified: timestamp(meta),
                    };
                    journal.save(&id, &pending)?;
                    index.records.insert(id, pending);
                    dirty = true;
                }
                retry_page = true;
                continue;
            }
        }
        if recovered
            && let Some(base) = old.and_then(|r| r.review_base)
            && let Some(item) = &newer
            && hidden_rival(drive, (label, chat), &id, base, item.file.id)?
        {
            // Both versions stay in the chat. Adopting the receipt below
            // replaces the base, so this is reported once.
            stats.conflict(&id);
        }
        let mut record = Record {
            review_from: None,
            review_base: None,
            stamp: capture.stamp,
            id: newer
                .as_ref()
                .map(|r| r.file.id)
                .or_else(|| old.map(|r| r.id))
                .unwrap_or(0),
            remote: base.to_owned(),
            local: local.clone(),
            size: meta.len(),
            modified: timestamp(meta),
        };
        ensure!(
            old.is_some() || index.records.len() < MAX_ENTRIES,
            "Переполнен индекс синхронизации"
        );
        if let Some(staged) = &capture.upload {
            recheck = true;
            // Checkpoint uncertainty first. Never send the same bytes automatically
            // if the process dies after Telegram accepted them but before the reply.
            let base_id = record.id;
            record.id = 0;
            record.review_base = (base_id > 0 && missing.is_none()).then_some(base_id);
            report(json!({"event":"sync","relative":relative,"stage":"sending"}))?;
            // A part is not a committed file. If staging or chunk transport
            // fails, allow a retry until the logical document is about to send.
            let mut intent = None;
            let mut journal_failed = false;
            let tag = caption(label, &relative, &record.local);
            let sent = drive.send(&staged.path, &tag, &mut || {
                journal_failed = true;
                // Save the independent boundary first. Without a matching
                // intent in the main log this row cannot prove a delivery.
                let review = if missing.is_some_and(|r| r.review_base.is_some()) {
                    // This is a new, explicitly approved attempt. A delayed
                    // first send must not be reported as a competing edit.
                    Some(reviews.supersede(&id, &record)?)
                } else {
                    reviews.remember(&id, &record)?
                };
                intent = Some((journal.save(&id, &record)?, review));
                journal_failed = false;
                Ok(())
            });
            if let Some((start, review)) = intent
                && let Err(error) = &sent
                && tfs_telegram::SyncStop::refused_submission(error)
            {
                rollback_line(journal.file.as_mut(), start)?;
                reviews.rollback(review)?;
                intent = None;
            }
            let pending = intent.is_some();
            let mut reason = if pending { "pending" } else { "send" };
            let checked = sent.and_then(|sent| {
                reason = "verify";
                ensure!(
                    sent.chat_id == chat
                        && sent.id > 0
                        && sent.mine
                        && sent.caption == tag
                        && sent.name == relative.rsplit('/').next().unwrap_or_default()
                        && sent.size == record.size,
                    "Проверьте отправленный документ"
                );
                read_retry(|| drive.verify(&sent))?;
                Ok(sent)
            });
            let sent = match checked {
                Ok(sent) => sent,
                Err(e) if journal_failed => return Err(e),
                Err(e) => {
                    if tfs_telegram::SyncStop::is_transient(&e) {
                        // Leave the cursor untouched. Further reads and sends on
                        // this connection could time out once per remaining file.
                        stats.retry_connection = true;
                        retry_page = true;
                        stats.issue(&relative, reason);
                    } else {
                        stats.failure(&relative, reason, e)?;
                    }
                    if pending {
                        // Keep the checkpoint in the final index before clearing the journal.
                        index.records.insert(id, record);
                        dirty = true;
                    }
                    if stats.retry_connection {
                        break;
                    }
                    continue;
                }
            };
            record.id = sent.id;
            record.remote.clone_from(&record.local);
            if base_id > 0 {
                let from = rivals.since.max(base_id);
                ensure!(sent.id > from, "Проверьте отправленный документ");
                record.review_from = Some(from);
                record.review_base = (base_id < from).then_some(base_id);
                rivals.track(&id, base_id, sent.id);
            }
        } else if record.remote != record.local {
            stats.conflict(&id);
        }
        // Snapshot timestamps never describe the original. Leave the live wait in place,
        // even on exact byte matches, until the writer actually releases the file.
        let edited = snapshot.is_some()
            || recheck && !staging::same_source(&file, &capture, local).unwrap_or(false);
        if edited {
            tfs_telegram::transfer::check()?;
            record.modified = None;
            if snapshot.is_none() {
                revisit.push(relative.clone());
            }
        } else {
            record.modified = if is_dir { Some(0) } else { timestamp(meta) };
            if is_dir {
                record.stamp = None;
            }
        }
        if capture.upload.is_some() {
            // Until this final checkpoint the pending entry still prevents
            // resends. Preserve verified timestamps to avoid reprocessing
            // acknowledged versions on the next pass.
            journal.verified(&mut reviews, &id, &record)?;
            stats.uploaded += 1;
            unchecked += 1;
            report(json!({"event":"sync","relative":relative,"stage":"sent"}))?;
        }
        if !edited
            && !record.conflict()
            && let Some(batch) = imports.as_deref_mut()
        {
            batch.insert(relative, record.id);
        }
        if old != Some(&record) {
            index.records.insert(id, record);
            dirty = true;
        }
    }
    // On an interrupted batch, later local items may still have remote
    // matches. Leave those matches and the folder cursor for the next scan.
    if stats.retry_connection {
        remote.clear();
    }
    ensure!(
        chat == 0 || remote.is_empty(),
        "Группа доступна только для отправки"
    );
    if !stats.retry_connection {
        if !rivals.published.is_empty() {
            rivals.check(drive, (label, chat), &mut remote, &mut stats, imports)?;
        }
        if stats.uploaded > 0 {
            for record in index.records.values_mut().filter(|r| r.id > 0) {
                record.review_from = None;
                record.review_base = None;
            }
        }
    }
    // No implicit downloads from a manual repair, a delayed send or a stale approval.
    if !receive {
        remote.clear();
    } else {
        // Permission to publish an exact secret is never permission to
        // install a file with that name on an unattended machine.
        remote.retain(|_, item| !project_secret(&item.file.name));
    }
    let restricted: Vec<_> = remote
        .iter()
        .filter(|(id, item)| {
            super::cloud::restricted(&item.file)
                && index
                    .records
                    .get(*id)
                    .is_none_or(|r| r.id < item.file.id || r.id == item.file.id && r.conflict())
        })
        .map(|(_, item)| {
            (
                &item.relative,
                item.file.id,
                &item.file.unique_id,
                &item.hash,
            )
        })
        .collect();
    let mut result = json!({});
    let mut approved = false;
    if !restricted.is_empty() {
        let token =
            blake3::hash(&serde_json::to_vec(&(account, chat, &root, &restricted))?).to_string();
        approved = repair && approval == Some(token.as_str());
        if !approved && repair {
            result["restricted"] = json!(restricted.iter().map(|r| r.0).collect::<Vec<_>>());
            result["token"] = json!(token);
        }
    }
    if receive {
        let deferred = (!restricted.is_empty() && !approved) || (!repair && index.deferred);
        dirty |= index.deferred != deferred;
        index.deferred = deferred;
    }
    remote.retain(|id, item| {
        let old = index.records.get(id);
        if old.is_some_and(|r| r.id > item.file.id || (r.id == item.file.id && !r.conflict())) {
            return false; // A local removal is not a request to delete or re-download.
        }
        if !approved && super::cloud::restricted(&item.file) {
            stats.skipped(&item.relative, "restricted");
            return false;
        }
        true
    });
    if !remote.is_empty() && !downloads_fit(&root, &profile, &remote)? {
        for item in remote.values() {
            stats.issue(&item.relative, "space");
        }
        retry_page = true;
        remote.clear();
    }
    for (id, item) in remote {
        tfs_telegram::transfer::check()?;
        ensure!(
            index.records.contains_key(&id) || index.records.len() < MAX_ENTRIES,
            "Переполнен индекс синхронизации"
        );
        if directory_entry(&item.relative, item.file.size) {
            if let Err(e) = read_retry(|| drive.verify(&item.file))
                .and_then(|_| destination(&root, &item.relative, true).map(drop))
            {
                stats.failure(&item.relative, "download", e)?;
                retry_page = true;
                continue;
            }
            let record = Record {
                review_from: None,
                review_base: None,
                stamp: None,
                id: item.file.id,
                local: item.hash.clone(),
                remote: item.hash,
                size: 0,
                modified: Some(0),
            };
            journal.save(&id, &record)?;
            index.records.insert(id, record);
            dirty = true;
            stats.downloaded += 1;
            continue;
        }
        let Ok((parent, _pins)) = destination(&root, &item.relative, true) else {
            stats.skipped(&item.relative, "destination");
            retry_page = true;
            continue;
        };
        if fs::symlink_metadata(parent.join(&item.file.name)).is_ok() {
            stats.conflict(&id);
            retry_page = true;
            continue;
        }
        let saved = files::save_synced(&root, &parent, &profile, &item.file, |part| {
            let digest = read_retry(|| drive.download(&item.file, part))?;
            ensure!(
                digest.to_hex().as_str() == item.hash,
                "Содержимое документа не совпадает с подписью NoTFS"
            );
            Ok(())
        })
        .and_then(|path| Ok(fs::metadata(path)?));
        let meta = match saved {
            Ok(meta) => meta,
            Err(e) => {
                stats.failure(&item.relative, "download", e)?;
                retry_page = true;
                continue;
            }
        };
        let record = Record {
            review_from: None,
            review_base: None,
            stamp: files::guard(&parent.join(&item.file.name))
                .ok()
                .and_then(|f| staging::stamp(&f)),
            id: item.file.id,
            local: item.hash.clone(),
            remote: item.hash,
            size: meta.len(),
            modified: timestamp(&meta),
        };
        // A later download may be cancelled before the final index is written.
        journal.save(&id, &record)?;
        index.records.insert(id, record);
        dirty = true;
        stats.downloaded += 1;
    }
    // Keep the old watermark when a local lock prevented us from checking a
    // corresponding remote version. A later pass must see the conflict too.
    if complete_scan && index.blocked != blocked {
        index.blocked = blocked;
        dirty = true;
    }
    if saved_folder && !retry_page && index.outbound_only == receive {
        index.outbound_only = !receive;
        dirty = true;
    }
    if audit
        && !retry_page
        && !stats.retry_connection
        && !stats.unconfirmed
        && stats.skipped == (stats.excluded_count + index.blocked.len()) as u64
        && busy.is_empty()
        && revisit.is_empty()
    {
        index.last_audit = now;
        dirty = true;
    }
    // A skipped path is not a receipt. Keep the remote watermark until
    // it has been checked or disappears from this folder.
    retry_page |= !index.blocked.is_empty();
    if dirty || (!retry_page && cursor != index.cursor) {
        if !retry_page {
            index.cursor = cursor;
        }
        index.store(&path)?;
    }
    journal.clear()?;
    reviews.finish(&index)?;
    result["ok"] = json!(true);
    if let Some(key) = stats.warning_key() {
        result["warningKey"] = json!(key);
    }
    if let Some(excluded) = stats.exclusions
        && !excluded.is_empty()
    {
        result["excludedCount"] = json!(stats.excluded_count);
        result["exclusions"] = json!(excluded);
    }
    if !stats.issues.is_empty() {
        result["issues"] = Value::Array(stats.issues);
    }
    if stats.retry_connection {
        result["retryConnection"] = json!(true);
    }
    if stats.unconfirmed {
        result["unconfirmed"] = json!(true);
    }
    if !deferred.is_empty() {
        result["deferred"] = json!(deferred);
    }
    if !revisit.is_empty() {
        result["revisit"] = json!(revisit);
    }
    result["uploaded"] = json!(stats.uploaded);
    result["downloaded"] = json!(stats.downloaded);
    result["conflicts"] = json!(stats.conflicts);
    result["skipped"] = json!(stats.skipped);
    if !busy.is_empty() {
        result["busy"] = json!(busy);
    }
    Ok(result)
}
