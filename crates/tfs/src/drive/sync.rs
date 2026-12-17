//! A confirmed folder publishes ordinary documents. Only our own tagged messages
//! in Saved Messages are eligible for automatic downloads. No mirrored deletions.
use super::files;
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

#[cfg(test)]
mod tests;

const MAX_ENTRIES: usize = 100_000;
const MAX_CAPTION: usize = 1024;
const PREFIX: &str = "#TFS1 ";

pub(super) trait Drive {
    fn group_page(&mut self, before: Option<i64>) -> Result<DrivePage>;
    fn recent(&mut self) -> Result<Vec<DriveFile>>;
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
    fn recent(&mut self) -> Result<Vec<DriveFile>> {
        self.drive_recent()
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

// Watcher batches only publish stable, untracked relative paths. Reuse the
// sync journal and proof of delivery without changing the UI search or pulling
// other documents from Saved Messages into an existing cloud root.
pub(super) fn import(
    session: &mut Session,
    profile: &Path,
    chat: i64,
    folder: &Path,
    paths: Vec<String>,
    seen: &mut std::collections::HashMap<i64, DriveFile>,
    report: &mut dyn FnMut(Value) -> Result<()>,
) -> Result<Value> {
    ensure!(
        session.drive_target_id() == chat && (1..=64).contains(&paths.len()),
        "Проверьте папку и чат"
    );
    let account = session.user_id();
    let root = import_root(folder, profile, account)?;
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
            limit,
            retry: None,
            repair: true,
            approval: None,
            imports: Some(&mut batch),
        },
        report,
    )?;
    let mut files = Vec::new();
    for (relative, id) in batch {
        if id == 0 {
            continue;
        }
        let file = session.drive_info(id)?;
        if let Some(remote) = parse_in(label, chat, file)
            && remote.relative == relative
        {
            let doc = super::cloud::catalog_entry(&remote.file, chat);
            files.push(json!({"relative":relative,"doc":doc}));
            seen.insert(id, remote.file);
        }
    }
    Ok(
        json!({"ok":true,"files":files,"conflicts":result["conflicts"],"busy":result["busy"],"issues":result["issues"]}),
    )
}

struct Policy<'a> {
    retry: Option<&'a [String]>,
    imports: Option<&'a mut BTreeMap<String, i64>>,
    approval: Option<&'a str>,
    limit: u64,
    repair: bool,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Request {
    pub chat: i64,
    folder: PathBuf,
    #[serde(default)]
    repair: bool,
    approval: Option<String>,
    retry: Option<Vec<String>>,
}

pub(super) fn reconcile(
    session: &mut Session,
    profile: &Path,
    Request {
        chat,
        folder,
        repair,
        approval,
        retry,
    }: Request,
    report: &mut dyn FnMut(Value) -> Result<()>,
) -> Result<Value> {
    let folder = files::selection(&folder)?;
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
            limit,
            repair,
            approval: approval.as_deref(),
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
    #[serde(default)]
    deferred: bool,
    records: BTreeMap<String, Record>,
}

#[derive(Deserialize, Serialize, PartialEq)]
struct Record {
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
            index.records.len() <= MAX_ENTRIES && index.cursor >= 0,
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
        temp.persist(path).map_err(|e| e.error)?;
        Ok(())
    }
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

    fn save(&mut self, id: &str, record: &Record) -> Result<()> {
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
        file.write_all(&bytes)?;
        file.sync_all()?;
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

fn unsafe_meta(meta: &Metadata) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        // Hidden, system, reparse point, offline or recall-on-access.
        meta.file_attributes() & (0x2 | 0x4 | 0x400 | 0x1000 | 0x40000 | 0x400000) != 0
    }
    #[cfg(not(windows))]
    meta.is_symlink()
}

pub(super) fn allowed(name: &str) -> bool {
    exclusion(name, NamePolicy::Sync).is_none()
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum NamePolicy {
    Sync,
    BackupFile,
    BackupDirectory,
}

pub(super) fn backup_allowed(name: &str, directory: bool) -> bool {
    exclusion(
        name,
        if directory {
            NamePolicy::BackupDirectory
        } else {
            NamePolicy::BackupFile
        },
    )
    .is_none()
}

pub(super) fn script_extension(ext: &str) -> bool {
    matches!(
        ext,
        "bat" | "cmd" | "vbs" | "ps1" | "wsf" | "wsh" | "jse" | "vbe" | "psm1" | "sct" | "js"
    )
}

fn database_journal(name: &str) -> Option<&str> {
    let (base, suffix) = name.rsplit_once('-')?;
    let (_, ext) = base.rsplit_once('.')?;
    (matches!(
        suffix.to_ascii_lowercase().as_str(),
        "wal" | "shm" | "journal"
    ) && matches!(
        ext.to_ascii_lowercase().as_str(),
        "db" | "sqlite" | "db3" | "sqlite3"
    ))
    .then_some(base)
}

fn exclusion(name: &str, policy: NamePolicy) -> Option<&'static str> {
    if files::validate_name(name).is_err() {
        Some("name")
    } else if name.starts_with(['.', '~', '$']) {
        Some("service")
    } else if !allowed_name(name, policy) {
        Some("excluded")
    } else {
        None
    }
}

fn allowed_name(name: &str, policy: NamePolicy) -> bool {
    let lower = name.to_ascii_lowercase();
    if policy == NamePolicy::Sync && database_journal(&lower).is_some() {
        return false;
    }
    !matches!(
        lower.as_str(),
        "appdata"
            | "programdata"
            | "program files"
            | "program files (x86)"
            | "windows"
            | "system volume information"
            | "desktop.ini"
            | "thumbs.db"
            | "node_modules"
            | "tdata"
            | "tfs-desktop"
            | "tfs-agent"
            | "tfs-telegram"
            | "tfs-telegram-test"
            | "tdlib-prod"
            | "tdlib-test"
            | "id_rsa"
            | "id_dsa"
            | "id_ed25519"
            | "id_ecdsa"
            | "credentials"
            | "login data"
            | "login data-journal"
            | "cookies"
            | "cookies-journal"
            | "cookies.sqlite"
            | "signons.sqlite"
            | "key3.db"
            | "key4.db"
            | "web data"
            | "logins.json"
            | "secrets.json"
            | "credentials.json"
    ) && !lower.rsplit_once('.').is_some_and(|(_, ext)| {
        if matches!(ext, "sqlite" | "db") || script_extension(ext) {
            return policy != NamePolicy::BackupFile;
        }
        if matches!(
            ext,
            "sqlite3"
                | "db3"
                | "partial"
                | "swp"
                | "download"
                | "lock"
                | "lck"
                | "laccdb"
                | "ldb"
                | "dwl"
                | "dwl2"
                | "mdf"
                | "ldf"
                | "ndf"
                | "ibd"
        ) {
            return policy == NamePolicy::Sync;
        }
        matches!(
            ext,
            "key"
                | "pem"
                | "pfx"
                | "p12"
                | "kdbx"
                | "session"
                | "sqlite-wal"
                | "sqlite-shm"
                | "rdp"
                | "ovpn"
                | "ppk"
                | "dpapi"
                | "tdbinlog"
                | "tfskey"
                | "tfschunk"
                | "tfsjoin"
                | "tfspart"
                | "tfsbackup"
                | "tfslink"
                | "tfswrapped"
                | "tfs"
                | "tfs-lock"
                | "tmp"
                | "crdownload"
                | "part"
                | "lnk"
                | "url"
                | "exe"
                | "com"
                | "scr"
                | "msi"
                | "dll"
                | "msc"
                | "msix"
                | "appinstaller"
                | "gadget"
                | "application"
                | "chm"
                | "scf"
                | "hta"
                | "reg"
                | "library-ms"
                | "search-ms"
                | "website"
                | "pif"
                | "cpl"
        )
    })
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
        path.starts_with(root) && path.canonicalize()? == path,
        "Путь изменился"
    );
    Ok((path, pins))
}

fn key(name: &str) -> String {
    blake3::hash(name.to_uppercase().as_bytes())
        .to_hex()
        .to_string()
}

fn digest(mut file: File) -> Result<String> {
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
        || !path.split('/').all(allowed)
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
        || !relative.split('/').all(allowed)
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

fn index_path(profile: &Path, account: i64, chat: i64, root: &Path) -> Result<PathBuf> {
    let identity = key(&format!(
        "{account}/{chat}/{}",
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
    let scope = key(&format!("{account}/{chat}/{label}"));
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
    let root = checked_root(folder, profile, account)?;
    let _pin = pin(&root)?;
    let profile = paths::resolve(profile)?;
    if let Some(same) = binding(&profile, account, chat, &root, false)? {
        return Ok(json!({"ok":true,"state":if same {"known"} else {"conflict"}}));
    }
    let label = root
        .file_name()
        .and_then(|n| n.to_str())
        .context("Выберите папку")?;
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
    publish: impl FnOnce() -> Result<DriveFile>,
) -> Result<DriveFile> {
    const LOCAL: &str = "Сначала синхронизируйте файл. Правки на компьютере сохранены.";
    let Some(folder) = folder else {
        return publish();
    };
    let root = checked_root(folder, profile, account)?;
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
    let sent = publish()?;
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
    record.local.clone_from(&record.remote);
    record.size = size;
    record.modified = None;
    index.store(&path)?;
    drop(prior);
    fs::remove_file(original)?;
    drop(pin_staging);
    fs::remove_dir(saved)?;
    Ok(sent)
}

// Only idempotent reads may be repeated. Never reissue sendMessage here.
fn read_retry<T>(mut read: impl FnMut() -> Result<T>) -> Result<T> {
    match read() {
        Err(err)
            if err
                .downcast_ref::<tfs_telegram::SyncStop>()
                .is_some_and(|s| s.transient) =>
        {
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
            page.files.extend(read_retry(|| drive.recent())?);
        }
        for file in page.files {
            if let Some(item) = parse(root, file) {
                let id = key(&item.relative);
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

#[derive(Default)]
struct Stats {
    issues: Vec<Value>,
    unreadable: BTreeSet<String>,
    audited: i64,
    exclusions: Option<Vec<Exclusion>>,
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

impl Stats {
    fn issue(&mut self, relative: &str, reason: &str) {
        self.skipped += 1;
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

    fn skip(&mut self, path: String, meta: &Metadata, reason: &'static str) {
        self.skipped += 1;
        if let Some(items) = &mut self.exclusions {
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

fn scan(
    root: &Path,
    stats: &mut Stats,
    backup: bool,
    mut directory: impl FnMut(&str),
) -> Result<BTreeMap<String, Local>> {
    let mut found = BTreeMap::new();
    let mut dirs = vec![(root.to_path_buf(), String::new())];
    let mut count = 0;
    while let Some((path, parent)) = dirs.pop() {
        let _dir = pin(&path)?;
        ensure!(paths::resolve(&path)? == path, "Каталог изменился");
        for item in fs::read_dir(path)? {
            tfs_telegram::transfer::check()?;
            count += 1;
            ensure!(
                count <= MAX_ENTRIES,
                "Для синхронизации выберите папку до 100 000 элементов"
            );
            let item = item?;
            let leaf = item.file_name();
            let name = leaf.to_string_lossy();
            let meta = match item.metadata() {
                Ok(meta) => meta,
                Err(e) if backup => return Err(e.into()),
                Err(_) => {
                    let relative = if parent.is_empty() {
                        name.into_owned()
                    } else {
                        format!("{parent}/{name}")
                    };
                    stats.unreadable.insert(key(&relative));
                    stats.issue(&relative, "read");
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
            let reason = if leaf.to_str().is_none() {
                Some("name")
            } else if backup && meta.is_file() && database_journal(&name).is_some() {
                Some("database")
            } else if unsafe_meta(&meta) {
                Some("attributes")
            } else {
                exclusion(
                    &name,
                    if !backup {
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
            if let Some(reason) = reason {
                stats.skip(relative, &meta, reason);
            } else if relative.split('/').count() > 64 {
                stats.skip(relative, &meta, "depth");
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
                stats.skip(relative, &meta, "attributes");
            }
        }
    }
    Ok(found)
}

pub(super) fn checked_root(folder: &Path, profile: &Path, account: i64) -> Result<PathBuf> {
    check_root(files::selection(folder)?, profile, account)
}

fn import_root(folder: &Path, profile: &Path, account: i64) -> Result<PathBuf> {
    ensure!(folder.is_absolute(), "Выберите папку");
    // Only the confirmed CF root itself may have a cloud tag. All ancestors,
    // nested directories and new leaves must still be ordinary entries.
    let parent = paths::resolve(folder.parent().context("Выберите папку")?)?;
    let root = parent.join(folder.file_name().context("Выберите папку")?);
    let _guard = pin_directory(&root, true)?;
    ensure!(root.canonicalize()? == root, "Каталог изменился");
    check_root(files::validate_selection(root)?, profile, account)
}

fn check_root(root: PathBuf, profile: &Path, account: i64) -> Result<PathBuf> {
    paths::check_folder(&root)?;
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
    root: &Path,
    online: Option<&mut BTreeSet<String>>,
) -> Result<(Vec<tfs_agent::Item>, Vec<Exclusion>)> {
    let mut stats = Stats {
        exclusions: Some(Vec::new()),
        ..Stats::default()
    };
    let mut items = Vec::new();
    let mut files = scan(root, &mut stats, true, |path| {
        items.push(tfs_agent::Item {
            path: path.into(),
            directory: true,
            size: 0,
            modified_ns: None,
        })
    })?;
    ensure!(
        !stats.unresolved_cloud,
        "Копия остановлена. Подключите облачную папку в TFS или выберите папку без ссылок."
    );
    let mut exclusions = stats.exclusions.unwrap_or_default();
    if let Some(online) = online {
        let journals: BTreeSet<_> = exclusions
            .iter()
            .filter(|e| e.reason == "database")
            .map(|e| e.path.as_str())
            .collect();
        for path in &journals {
            if let Some(base) = path.strip_suffix("-wal")
                && journals.contains(format!("{base}-shm").as_str())
                && !journals.contains(format!("{base}-journal").as_str())
                && let Some(file) = files.get_mut(&key(base))
                && file.relative == base
            {
                file.size = file
                    .size
                    .saturating_add(fs::symlink_metadata(root.join(path))?.len());
                online.insert(base.to_owned());
            }
        }
        exclusions.retain(|e| {
            e.reason != "database" || !database_journal(&e.path).is_some_and(|p| online.contains(p))
        });
    }
    // A SQLite journal may contain committed data missing from the main file.
    for i in 0..exclusions.len() {
        if exclusions[i].reason == "database"
            && let Some(base) = database_journal(&exclusions[i].path)
            && let Some(file) = files.remove(&key(base))
        {
            exclusions.push(Exclusion {
                path: file.relative,
                directory: false,
                reason: "database",
            });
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
    profile: &Path,
    account: i64,
    chat: i64,
    folder: &Path,
    seen: impl Iterator<Item = &'a DriveFile>,
    receipt: impl Fn(&DriveFile) -> Option<String>,
) -> Result<Value> {
    let root = checked_root(folder, profile, account)?;
    let _pin = pin(&root)?;
    let label = root
        .file_name()
        .and_then(|n| n.to_str())
        .context("Выберите папку")?;
    let index = Index::load(&index_path(profile, account, chat, &root)?)?;
    let mut stats = Stats::default();
    let local = scan(&root, &mut stats, false, |_| {})?;
    let mut remote = BTreeMap::new();
    for file in seen.filter(|f| f.mine && f.chat_id == chat && f.id > 0 && allowed(&f.name)) {
        let mut hash = receipt(file);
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
        let entry = remote.entry(key(path)).or_insert((file, hash.clone()));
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
    Ok(json!({"ok":true,"entries":entries,"skipped":stats.skipped}))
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
            limit,
            repair: false,
            retry: None,
            approval: None,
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
            page.files.extend(read_retry(|| drive.recent())?);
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
            stats.conflicts += 1;
            stats.collisions.insert(k);
        }
    }
    Ok(tagged)
}

fn run_progress(
    drive: &mut impl Drive,
    profile: &Path,
    account: i64,
    chat: i64,
    folder: &Path,
    Policy {
        retry,
        limit,
        repair,
        approval,
        mut imports,
    }: Policy<'_>,
    report: &mut dyn FnMut(Value) -> Result<()>,
) -> Result<Value> {
    let root = if imports.is_some() {
        import_root(folder, profile, account)?
    } else {
        checked_root(folder, profile, account)?
    };
    let profile = paths::resolve(profile)?;
    let label = root
        .file_name()
        .and_then(|s| s.to_str())
        .context("Неверное имя папки")?;
    let _root = pin_directory(&root, imports.is_some())?;
    let path = index_path(&profile, account, chat, &root)?;
    let mut index = Index::load(&path)?;
    let mut journal = Journal::recover(&path, &mut index)?;
    let mut stats = Stats::default();
    // Enumerate and check the whole selection before any upload, including the first one.
    let mut local = if let Some(batch) = imports.as_deref() {
        let mut found = BTreeMap::new();
        for relative in batch.keys() {
            if relative.split('/').count() > 64 || !relative.split('/').all(allowed) {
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
    } else {
        scan(&root, &mut stats, false, |_| {})?
    };
    if let Some(paths) = retry {
        let wanted: BTreeSet<_> = paths.iter().collect();
        local.retain(|_, item| wanted.contains(&item.relative));
    }
    let mut oldest_edit = None;
    let pending = local
        .keys()
        .any(|id| index.records.get(id).is_some_and(|r| r.id == 0));
    let mut full = repair || pending;
    if !repair && imports.is_none() {
        let mut changed = 0;
        for (id, item) in &local {
            let Some(r) = index.records.get(id) else {
                full = true;
                continue;
            };
            if !r.conflict()
                && (item.modified.is_none() || r.modified != item.modified || r.size != item.size)
            {
                changed += 1;
                ensure!(
                    changed < 20,
                    "Одновременно изменились 20 или больше файлов. Проверьте папку и запустите синхронизацию вручную."
                );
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
    } else if chat == 0 {
        changes(drive, label, if full { 0 } else { index.cursor }, full)?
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
    let mut dirty = false;
    let mut retry_page = retry.is_some() || !stats.unreadable.is_empty();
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
    let mut busy = Vec::new();
    let mut published = BTreeMap::new();
    for (id, item) in local {
        tfs_telegram::transfer::check()?;
        if stats.collisions.contains(&id) {
            continue;
        }
        let relative = item.relative;
        let incoming = remote.remove(&id);
        if item.size > limit || item.size == 0 {
            stats.skipped += 1;
            retry_page |= incoming.is_some();
            continue;
        }
        let old = index.records.get(&id);
        let newer = incoming.filter(|item| {
            old.is_none_or(|r| {
                item.file.id > r.id || (item.file.id == r.id && item.hash != r.remote)
            })
        });
        // A missing search result is not proof that a send failed. This also
        // covers a local edit made while the original receipt was outstanding.
        if let Some(r) = old
            && r.id == 0
            && newer.as_ref().is_none_or(|n| n.hash != r.local)
        {
            stats.issue(&relative, "pending");
            continue;
        }
        if let Some(record) = old
            && imports.is_none()
            && (!repair || approval.is_some())
            && newer.is_none()
            && item.modified.is_some()
            && record.modified == item.modified
            && record.size == item.size
        {
            stats.conflicts += u64::from(record.conflict());
            continue;
        }
        let candidate = if imports.is_some() {
            import_path(&root, &relative)
        } else {
            destination(&root, &relative, false).map(|(dir, pins)| {
                (
                    dir.join(relative.rsplit('/').next().unwrap_or_default()),
                    pins,
                )
            })
        };
        let Ok((file, _pins)) = candidate else {
            stats.skipped += 1;
            retry_page |= newer.is_some();
            continue;
        };
        let Ok(meta) = fs::symlink_metadata(&file) else {
            stats.issue(&relative, "read");
            retry_page |= newer.is_some();
            continue;
        };
        if !meta.is_file()
            || unsafe_meta(&meta)
            || meta.len() == 0
            || meta.len() > limit
            || PREFIX.len() + 66 + label.encode_utf16().count() + relative.encode_utf16().count()
                > MAX_CAPTION
        {
            stats.skipped += 1;
            retry_page |= newer.is_some();
            continue;
        }
        let source = if imports.is_some() {
            files::checked_source(&file).map(|guard| (file, guard))
        } else {
            files::source(&file)
        };
        let (file, guard) = match files::available(source) {
            Ok(Some(source)) => source,
            other => {
                if matches!(other, Ok(None)) {
                    busy.push(relative);
                    stats.skipped += 1;
                } else {
                    stats.issue(&relative, "read");
                }
                retry_page |= newer.is_some();
                continue;
            }
        };
        ensure!(
            file.starts_with(&root),
            "Исходный файл вышел за пределы папки"
        );
        let checked = (|| -> Result<_> {
            let meta = guard.metadata()?;
            ensure!(
                !unsafe_meta(&meta) && super::cloud::single_link(&guard)?,
                "Недопустимый файл"
            );
            Ok((meta, digest(guard.try_clone()?)?))
        })();
        let (meta, local) = match checked {
            Ok(pair) => pair,
            Err(e) => {
                stats.failure(&relative, "read", e)?;
                retry_page |= newer.is_some();
                continue;
            }
        };
        if let Some(remote) = &newer
            && (remote.hash == local || old.is_some_and(|r| r.id == 0))
        {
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
                        id: 0,
                        remote: String::new(),
                        local,
                        size: meta.len(),
                        modified: timestamp(&meta),
                    };
                    journal.save(&id, &pending)?;
                    index.records.insert(id, pending);
                    dirty = true;
                }
                retry_page = true;
                continue;
            }
        }
        let mut record = Record {
            id: newer
                .as_ref()
                .map(|r| r.file.id)
                .or_else(|| old.map(|r| r.id))
                .unwrap_or(0),
            remote: newer
                .as_ref()
                .map(|r| r.hash.clone())
                .or_else(|| old.map(|r| r.remote.clone()))
                .unwrap_or_default(),
            local,
            size: meta.len(),
            modified: timestamp(&meta),
        };
        ensure!(
            old.is_some() || index.records.len() < MAX_ENTRIES,
            "Переполнен индекс синхронизации"
        );
        let conflict = newer.is_some() && old.is_none_or(|r| r.remote != record.remote)
            || old.is_some_and(|r| r.conflict() && (r.id != 0 || r.local == record.local));
        if record.remote != record.local && !conflict {
            // Checkpoint uncertainty first. Never send the same bytes automatically
            // if the process dies after Telegram accepted them but before the reply.
            record.id = 0;
            report(json!({"event":"sync","relative":relative,"stage":"sending"}))?;
            // A part is not a committed file. If staging or chunk transport
            // fails, allow a retry until the logical document is about to send.
            let mut pending = false;
            let mut journal_failed = false;
            let tag = caption(label, &relative, &record.local);
            let sent = drive.send(&file, &tag, &mut || {
                journal_failed = true;
                journal.save(&id, &record)?;
                journal_failed = false;
                pending = true;
                Ok(())
            });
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
                    if e.downcast_ref::<tfs_telegram::SyncStop>()
                        .is_some_and(|s| s.transient)
                    {
                        // Only probe the connection. The send may already have succeeded.
                        read_retry(|| drive.recent())?;
                        stats.issue(&relative, reason);
                    } else {
                        stats.failure(&relative, reason, e)?;
                    }
                    if pending {
                        // Keep the checkpoint in the final index before clearing the journal.
                        index.records.insert(id, record);
                        dirty = true;
                    }
                    continue;
                }
            };
            record.id = sent.id;
            record.remote.clone_from(&record.local);
            journal.save(&id, &record)?;
            if let Some(base) = old
                && base.id > 0
            {
                published.insert(id.clone(), (base.id, sent.id));
            }
            stats.uploaded += 1;
            report(json!({"event":"sync","relative":relative,"stage":"sent"}))?;
        } else if record.remote != record.local {
            stats.conflicts += 1;
        }
        if !record.conflict()
            && let Some(batch) = imports.as_deref_mut()
        {
            batch.insert(relative, record.id);
        }
        if old != Some(&record) {
            index.records.insert(id, record);
            dirty = true;
        }
    }
    ensure!(
        chat == 0 || remote.is_empty(),
        "Группа доступна только для отправки"
    );
    if !published.is_empty() {
        for file in read_retry(|| drive.recent())? {
            if let Some(item) = parse_in(label, chat, file) {
                let id = key(&item.relative);
                if let Some(&(base, sent)) = published.get(&id)
                    && item.file.id > base
                    && item.file.id != sent
                {
                    published.remove(&id);
                    stats.conflicts += 1;
                    if let Some(batch) = imports.as_deref_mut() {
                        batch.remove(&item.relative);
                    }
                }
            }
        }
    }
    // A delayed send must neither download unrelated files nor consume their cursor.
    if retry.is_some() {
        remote.clear();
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
    if chat == 0 && imports.is_none() {
        let deferred = (!restricted.is_empty() && !approved) || (!repair && index.deferred);
        dirty |= index.deferred != deferred;
        index.deferred = deferred;
    }
    for (id, item) in remote {
        tfs_telegram::transfer::check()?;
        let old = index.records.get(&id);
        if old.is_some_and(|r| r.id > item.file.id || (r.id == item.file.id && !r.conflict())) {
            continue; // A local removal is not a request to delete or re-download.
        }
        if !approved && super::cloud::restricted(&item.file) {
            stats.skipped += 1;
            continue;
        }
        ensure!(
            old.is_some() || index.records.len() < MAX_ENTRIES,
            "Переполнен индекс синхронизации"
        );
        let Ok((parent, _pins)) = destination(&root, &item.relative, true) else {
            stats.skipped += 1;
            retry_page = true;
            continue;
        };
        if fs::symlink_metadata(parent.join(&item.file.name)).is_ok() {
            stats.conflicts += 1;
            retry_page = true;
            continue;
        }
        let saved = files::save(&parent, &profile, &item.file, |part| {
            let digest = read_retry(|| drive.download(&item.file, part))?;
            ensure!(
                digest.to_hex().as_str() == item.hash,
                "Содержимое документа не совпадает с подписью TFS"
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
    if dirty || (!retry_page && cursor != index.cursor) {
        if !retry_page {
            index.cursor = cursor;
        }
        index.store(&path)?;
    }
    journal.clear()?;
    result["ok"] = json!(true);
    if !stats.issues.is_empty() {
        result["issues"] = Value::Array(stats.issues);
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
