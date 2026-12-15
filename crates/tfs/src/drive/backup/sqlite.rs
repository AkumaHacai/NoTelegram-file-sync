use super::*;
use rusqlite::{
    Connection, ErrorCode, OpenFlags,
    backup::{Backup, StepResult},
};

const FAILED: &str = "Не удалось создать снимок SQLite. Закройте программу или экспортируйте базу.";

pub(super) fn snapshot(root: &Path, relative: &str, tmp: &Path) -> Result<Option<File>> {
    let result = copy(root, relative, tmp);
    if let Err(e) = &result
        && e.downcast_ref::<rusqlite::Error>()
            .and_then(|e| e.sqlite_error_code())
            .is_some_and(|code| matches!(code, ErrorCode::DatabaseBusy | ErrorCode::DatabaseLocked))
    {
        return Ok(None);
    }
    result.context(FAILED)
}

fn copy(root: &Path, relative: &str, tmp: &Path) -> Result<Option<File>> {
    let (parent, _pins) = sync::destination(root, relative, false)?;
    let name = relative.rsplit('/').next().context(INVALID)?;
    // Let SQLite writers keep working but prevent path replacement while its VFS reopens the files.
    let mut guards = Vec::new();
    for suffix in ["", "-wal", "-shm"] {
        let path = parent.join(format!("{name}{suffix}"));
        let mut options = File::options();
        options.read(true);
        #[cfg(windows)]
        {
            use std::os::windows::fs::OpenOptionsExt;
            use windows_sys::Win32::Storage::FileSystem::{
                FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_READ, FILE_SHARE_WRITE,
            };
            options
                .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE)
                .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT);
        }
        let handle = match options.open(&path) {
            #[cfg(windows)]
            Err(e) if matches!(e.raw_os_error(), Some(32 | 33)) => return Ok(None),
            other => other?,
        };
        ensure!(
            handle.metadata()?.is_file()
                && paths::resolve(&path)? == path
                && super::super::cloud::single_link(&handle)?,
            "{CHANGED}"
        );
        guards.push(handle);
    }
    let mut source =
        Connection::open_with_flags(parent.join(name), OpenFlags::SQLITE_OPEN_READ_ONLY)?;
    source.busy_timeout(std::time::Duration::ZERO)?;
    let tx = source.transaction()?;
    // Establish the WAL read snapshot before stepping so a hot writer cannot restart the backup.
    let mode: String = tx.query_row("PRAGMA journal_mode", [], |row| row.get(0))?;
    ensure!(mode == "wal", "{FAILED}");
    let pages: u32 = tx.query_row("PRAGMA page_count", [], |row| row.get(0))?;
    let page_size: u32 = tx.query_row("PRAGMA page_size", [], |row| row.get(0))?;
    let size = u64::from(pages) * u64::from(page_size);
    ensure!(size > 0, "{FAILED}");
    tfs_agent::check_space(tmp, size).context(SPACE)?;
    let path = tempfile::NamedTempFile::new_in(tmp)?.into_temp_path();
    let mut target = Connection::open_with_flags(&path, OpenFlags::SQLITE_OPEN_READ_WRITE)?;
    {
        let backup = Backup::new(&tx, &mut target)?;
        loop {
            checkpoint()?;
            match backup.step(256)? {
                StepResult::Done => break,
                StepResult::More => continue,
                StepResult::Busy | StepResult::Locked => return Ok(None),
                _ => anyhow::bail!("{FAILED}"),
            }
        }
    }
    tx.commit()?;
    let mode: String = target.query_row("PRAGMA journal_mode=DELETE", [], |row| row.get(0))?;
    ensure!(mode == "delete", "{FAILED}");
    drop(target);
    let file = File::open(&path)?;
    ensure!(file.metadata()?.len() == size, "{FAILED}");
    Ok(Some(file))
}
