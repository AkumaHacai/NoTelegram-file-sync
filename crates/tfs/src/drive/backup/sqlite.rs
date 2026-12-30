use super::*;
use rusqlite::{
    Connection, ErrorCode, OpenFlags,
    backup::{Backup, StepResult},
};

const FAILED: &str = "Не удалось создать снимок SQLite. Закройте программу или экспортируйте базу.";

pub(super) fn snapshot(root: &Path, relative: &str, tmp: &Path) -> Result<Option<File>> {
    let start = std::time::Instant::now();
    snapshot_with_elapsed(root, relative, tmp, || start.elapsed())
}

pub(super) fn snapshot_with_elapsed(
    root: &Path,
    relative: &str,
    tmp: &Path,
    mut elapsed: impl FnMut() -> std::time::Duration,
) -> Result<Option<File>> {
    // A COMMIT can briefly lock the database or its journal even before
    // SQLite's busy handler runs. Drop every handle and revalidate the paths
    // on retry. Never retry a changed file or a non-lock error.
    loop {
        let result = try_snapshot(root, relative, tmp)?;
        if result.is_some() || elapsed() >= std::time::Duration::from_secs(1) {
            return Ok(result);
        }
        std::thread::sleep(std::time::Duration::from_millis(25));
        checkpoint()?;
    }
}

fn try_snapshot(root: &Path, relative: &str, tmp: &Path) -> Result<Option<File>> {
    let result = copy(root, relative, tmp);
    if let Err(e) = &result
        && (e
            .downcast_ref::<std::io::Error>()
            .is_some_and(|io| matches!(io.raw_os_error(), Some(32 | 33)))
            || e.downcast_ref::<rusqlite::Error>()
                .and_then(|e| e.sqlite_error_code())
                .is_some_and(|code| {
                    matches!(code, ErrorCode::DatabaseBusy | ErrorCode::DatabaseLocked)
                }))
    {
        return Ok(None);
    }
    result.context(FAILED)
}

fn open_guard(path: &Path) -> Result<File> {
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
    let handle = options.open(path)?;
    let meta = handle.metadata()?;
    ensure!(
        meta.is_file()
            && !sync::unsafe_meta(&meta)
            && paths::resolve(path)? == path
            && super::super::cloud::single_link(&handle)?,
        "{CHANGED}"
    );
    Ok(handle)
}

// A rollback journal can vanish on any COMMIT. A guard denying DELETE
// would make our reader interfere with the writer. Only inspect metadata.
fn check_journal(path: &Path) -> Result<()> {
    let mut options = File::options();
    options.read(true);
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::{
            FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_DELETE, FILE_SHARE_READ, FILE_SHARE_WRITE,
        };
        options
            .access_mode(0)
            .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT);
    }
    for _ in 0..3 {
        let handle = match options.open(path) {
            Ok(handle) => handle,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(()),
            Err(e) => return Err(e.into()),
        };
        let meta = handle.metadata()?;
        ensure!(meta.is_file() && !sync::unsafe_meta(&meta), "{CHANGED}");
        if super::super::cloud::single_link(&handle)? {
            return Ok(());
        }
        // A concurrent COMMIT may have just unlinked this handle.
        // Re-open by name. A persistent hard link is still rejected.
    }
    anyhow::bail!("{CHANGED}")
}

// Only inspect SQLite candidates, never every file in a large project. This
// path does not open a SQL connection or start a transaction before consent.
pub(crate) fn active(root: &Path, relative: &str, wal: bool, journal: bool) -> Result<bool> {
    let (_parent, _pins) = sync::destination(root, relative, false)?;
    let path = root.join(relative);
    if !wal && !journal {
        #[cfg(not(windows))]
        return Ok(false);
        #[cfg(windows)]
        {
            use std::os::windows::fs::OpenOptionsExt;
            match File::options()
                .read(true)
                .share_mode(1)
                .custom_flags(0x0020_0000)
                .open(&path)
            {
                Err(e) if matches!(e.raw_os_error(), Some(32 | 33)) => {}
                _ => return Ok(false),
            }
        }
    }
    let mut guard = open_guard(&path)?;
    let mut header = [0; 20];
    guard.read_exact(&mut header)?;
    Ok(header.starts_with(b"SQLite format 3\0")
        && if wal {
            header[18..] == [2, 2]
        } else {
            header[18..] == [1, 1]
        })
}

fn copy(root: &Path, relative: &str, tmp: &Path) -> Result<Option<File>> {
    let (parent, _pins) = sync::destination(root, relative, false)?;
    let name = relative.rsplit('/').next().context(INVALID)?;
    // Pin the main file and existing WAL pair. Never hold a rollback journal
    // open while the writer might delete it as part of COMMIT.
    let mut main = open_guard(&parent.join(name))?;
    let mut header = [0; 20];
    main.read_exact(&mut header)?;
    ensure!(header.starts_with(b"SQLite format 3\0"), "{FAILED}");
    let wal = header[18..] == [2, 2];
    let mut guards = vec![main];
    if wal {
        for suffix in ["-wal", "-shm"] {
            guards.push(open_guard(&parent.join(format!("{name}{suffix}")))?);
        }
    } else {
        ensure!(header[18..] == [1, 1], "{FAILED}");
        check_journal(&parent.join(format!("{name}-journal")))
            .context("Проверьте журнал SQLite.")?;
    }
    let mut source =
        Connection::open_with_flags(parent.join(name), OpenFlags::SQLITE_OPEN_READ_ONLY)?;
    // Give an in-flight COMMIT time to release the write lock without
    // stalling an entire folder on a long-running exclusive transaction.
    source.busy_timeout(std::time::Duration::from_millis(100))?;
    source.execute_batch("PRAGMA trusted_schema=OFF; PRAGMA query_only=ON;")?;
    let tx = source.transaction()?;
    // Pin one committed view. A rollback-mode writer may wait during this
    // local copy. Always release the transaction before compression or network I/O.
    let mode: String = tx.query_row("PRAGMA journal_mode", [], |row| row.get(0))?;
    ensure!(
        if wal {
            mode == "wal"
        } else {
            matches!(mode.as_str(), "delete" | "truncate" | "persist")
        },
        "{FAILED}"
    );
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
    drop(source);
    drop(guards);
    let mode: String = target.query_row("PRAGMA journal_mode=DELETE", [], |row| row.get(0))?;
    ensure!(mode == "delete", "{FAILED}");
    drop(target);
    let file = File::open(&path)?;
    ensure!(file.metadata()?.len() == size, "{FAILED}");
    Ok(Some(file))
}
