use crate::{paths, telegram};
use anyhow::{Context, Result, ensure};
use std::collections::VecDeque;
use std::fs::{self, File, OpenOptions};
use std::io::Read;
use std::path::{Path, PathBuf};
use tfs_telegram::DriveFile;

pub(super) fn validate_name(name: &str) -> Result<()> {
    ensure!(!name.contains('/') && !name.chars().any(|c|matches!(c,'\u{061c}'|'\u{200b}'..='\u{200f}'|'\u{202a}'..='\u{202e}'|'\u{2066}'..='\u{2069}'|'\u{feff}')),
        "Недопустимое имя файла");
    tfs_agent::validate_path(name).context("Недопустимое имя файла Windows")
}

// A byte-range lock may first surface megabytes into a read. Check the
// entire file before streaming a single block or recording a pending send.
pub(super) fn available<T>(source: Result<(T, File)>) -> Result<Option<(T, File)>> {
    #[cfg(windows)]
    {
        use std::fs::TryLockError;
        use windows_sys::Win32::Foundation::{ERROR_LOCK_VIOLATION, ERROR_SHARING_VIOLATION};
        if let Err(error) = &source
            && let Some(code) = error
                .downcast_ref::<std::io::Error>()
                .and_then(|e| e.raw_os_error())
            && matches!(code as u32, ERROR_SHARING_VIOLATION | ERROR_LOCK_VIOLATION)
        {
            return Ok(None);
        }
        if let Ok((_, file)) = &source {
            match file.try_lock_shared() {
                Ok(()) => {}
                Err(TryLockError::WouldBlock) => return Ok(None),
                Err(TryLockError::Error(e)) => return Err(e.into()),
            }
        }
    }
    source.map(Some)
}

pub(super) fn selection(path: &Path) -> Result<PathBuf> {
    ensure!(path.is_absolute(), "Выберите локальный путь");
    validate_selection(paths::resolve(path)?)
}

pub(super) fn validate_selection(path: PathBuf) -> Result<PathBuf> {
    telegram::exclude_sessions(&path)?;
    let desktop = telegram::profile_path(true)?.with_file_name("TFS-Desktop");
    if desktop.try_exists()? {
        ensure!(
            !paths::overlaps(&path, &paths::resolve(&desktop)?),
            "Служебная папка NoTFS"
        );
    }
    Ok(path)
}

pub(super) fn guard(path: &Path) -> Result<File> {
    let mut options = OpenOptions::new();
    options.read(true);
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        // Prevent replacement or writes while reading the source.
        options.share_mode(1).custom_flags(0x0020_0000); // FILE_SHARE_READ, OPEN_REPARSE_POINT
    }
    let file = options
        .open(path)
        .context("Не удалось открыть файл для чтения")?;
    ensure!(file.metadata()?.is_file(), "Выберите обычный файл");
    Ok(file)
}

pub(super) fn source(path: &Path) -> Result<(PathBuf, File)> {
    selected_source(path, true, None)
}

pub(super) fn manual_source(
    path: &Path,
    confirmed_secret: Option<&str>,
) -> Result<(PathBuf, File)> {
    selected_source(path, false, confirmed_secret)
}

fn selected_source(
    path: &Path,
    automatic: bool,
    confirmed_secret: Option<&str>,
) -> Result<(PathBuf, File)> {
    let path = selection(path)?;
    let name = path
        .file_name()
        .and_then(|n| n.to_str())
        .context("Выберите файл")?;
    validate_name(name)?;
    ensure!(
        automatic || !super::sync::project_secret(name) || confirmed_secret == Some(name),
        "Проверьте правила выбора файлов."
    );
    ensure!(
        !matches!(
            path.extension()
                .and_then(|s| s.to_str())
                .map(str::to_ascii_lowercase)
                .as_deref(),
            Some("tfslink" | "tfswrapped")
        ),
        "Служебные файлы NoTFS нельзя отправлять вручную."
    );
    let reader = open_checked(&path, automatic)?;
    Ok((path, reader))
}

#[derive(Debug)]
pub(super) struct Database;
impl std::fmt::Display for Database {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("Для базы данных выберите зашифрованную копию")
    }
}
impl std::error::Error for Database {}

pub(super) fn checked_source(path: &Path) -> Result<File> {
    open_checked(path, true)
}

fn open_checked(path: &Path, automatic: bool) -> Result<File> {
    let name = path
        .file_name()
        .and_then(|n| n.to_str())
        .context("Выберите файл")?;
    let mut reader = guard(path)?;
    let size = reader.metadata()?.len();
    ensure!(size > 0, "Нельзя отправить пустой файл");
    let mut magic = [0; 16];
    if size >= 8 {
        reader.read_exact(&mut magic[..size.min(16) as usize])?;
    }
    // A changed extension must not send a SQLite database to a plain chat.
    // Test the existing prefix read, before hashing or allocating a local copy.
    if automatic && size >= 16 && &magic == b"SQLite format 3\0" {
        return Err(Database.into());
    }
    ensure!(
        !name.to_ascii_lowercase().ends_with(".tfskey") && !magic.starts_with(b"TFSKEY01"),
        "Ключ восстановления NoTFS нельзя отправлять в Telegram"
    );
    Ok(reader)
}

// Tag both preview and exported documents before exposing them by their real name.
pub(super) fn downloaded(path: &Path, size: u64) -> Result<()> {
    let meta = fs::symlink_metadata(path)?;
    ensure!(
        meta.is_file() && meta.len() == size,
        "Загрузка не завершена"
    );
    #[cfg(windows)]
    {
        let mut zone = path.as_os_str().to_owned();
        zone.push(":Zone.Identifier");
        fs::write(zone, b"[ZoneTransfer]\r\nZoneId=3\r\n")
            .context("Не удалось отметить источник файла. Используйте папку на NTFS")?;
    }
    Ok(())
}

pub(super) fn save(
    folder: &Path,
    profile: &Path,
    file: &DriveFile,
    download: impl FnOnce(&Path) -> Result<()>,
) -> Result<PathBuf> {
    validate_name(&file.name)?;
    let folder = selection(folder)?;
    paths::check_folder(&folder)?;
    save_in(&folder, profile, file, download)
}

// The sync root has already passed check_folder. Only a pinned child beneath
// that root may contain an opted-in project directory such as .config.
pub(super) fn save_synced(
    root: &Path,
    parent: &Path,
    profile: &Path,
    file: &DriveFile,
    download: impl FnOnce(&Path) -> Result<()>,
) -> Result<PathBuf> {
    validate_name(&file.name)?;
    let folder = selection(parent)?;
    ensure!(
        folder == parent && folder.starts_with(root),
        "Недопустимый путь"
    );
    save_in(&folder, profile, file, download)
}

fn save_in(
    folder: &Path,
    profile: &Path,
    file: &DriveFile,
    download: impl FnOnce(&Path) -> Result<()>,
) -> Result<PathBuf> {
    ensure!(folder.is_dir(), "Выберите папку");
    let dest = folder.join(&file.name);
    ensure!(
        !dest.try_exists()?,
        "Такой файл уже есть. Выберите другую папку"
    );
    tfs_agent::check_space(profile, file.size)?;
    tfs_agent::check_space(folder, file.size)?;
    let staging = tempfile::Builder::new()
        .prefix(".tfs-")
        .tempdir_in(folder)?;
    let part = staging.path().join("download.part");
    download(&part)?;
    downloaded(&part, file.size)?;
    tfs_telegram::transfer::check()?;
    tempfile::TempPath::try_from_path(part)?
        .persist_noclobber(&dest)
        .context("Не удалось сохранить файл без перезаписи")?;
    Ok(dest)
}

fn previewable(name: &str) -> bool {
    name.rsplit_once('.').is_some_and(|(stem, ext)| {
        !stem.is_empty()
            && matches!(
                ext.to_ascii_lowercase().as_str(),
                "txt"
                    | "pdf"
                    | "docx"
                    | "pptx"
                    | "xlsx"
                    | "jpg"
                    | "jpeg"
                    | "png"
                    | "webp"
                    | "bmp"
                    | "gif"
                    | "mp3"
                    | "wav"
                    | "flac"
                    | "ogg"
                    | "m4a"
                    | "mp4"
                    | "mkv"
                    | "mov"
                    | "webm"
            )
    })
}

struct Preview {
    file: DriveFile,
    path: PathBuf,
    reader: Option<File>,
    #[cfg(windows)]
    original: fs::Permissions,
}

impl Drop for Preview {
    fn drop(&mut self) {
        drop(self.reader.take());
        #[cfg(windows)]
        if let Ok(meta) = fs::symlink_metadata(&self.path)
            && meta.is_file()
        {
            let _ = fs::set_permissions(&self.path, self.original.clone());
        }
        let _ = fs::remove_file(&self.path);
        if let Some(parent) = self.path.parent() {
            let _ = fs::remove_dir(parent);
        }
    }
}

#[derive(Default)]
pub(super) struct Previews(VecDeque<Preview>);

impl Previews {
    pub(super) fn open(
        &mut self,
        profile: &Path,
        file: &DriveFile,
        download: impl FnOnce(&Path) -> Result<()>,
    ) -> Result<PathBuf> {
        validate_name(&file.name)?;
        tfs_telegram::transfer::check()?;
        ensure!(
            previewable(&file.name),
            "Для этого формата используйте «Сохранить». Открывайте только доверенные файлы"
        );
        if let Some(pos) = self.0.iter().position(|p| &p.file == file) {
            let preview = self.0.remove(pos).unwrap();
            let path = preview.path.clone();
            self.0.push_back(preview);
            return Ok(path);
        }
        // Keep at most eight small previews or a single large file.
        while !self.0.is_empty()
            && (self.0.len() >= 8
                || self.0.iter().map(|p| p.file.size).sum::<u64>() + file.size > 512 * 1024 * 1024)
        {
            self.0.pop_front();
        }
        tfs_agent::check_space(profile, file.size * 2)?;
        let folder = tempfile::Builder::new()
            .prefix("view-")
            .tempdir_in(profile)?;
        let path = folder.path().join(&file.name);
        download(&path)?;
        downloaded(&path, file.size)?;
        tfs_telegram::transfer::check()?;
        #[cfg(windows)]
        let original = {
            let original = fs::metadata(&path)?.permissions();
            let mut permissions = original.clone();
            permissions.set_readonly(true);
            fs::set_permissions(&path, permissions)?;
            original
        };
        let reader = guard(&path)?;
        let _ = folder.keep();
        self.0.push_back(Preview {
            file: file.clone(),
            path: path.clone(),
            reader: Some(reader),
            #[cfg(windows)]
            original,
        });
        Ok(path)
    }
}
