use crate::os;
use anyhow::{Context, Result, bail, ensure};
use rusqlite::{Connection, OpenFlags, params};
use std::fs::{self, File};
use std::path::Path;

fn state_root(state: &Path) -> Result<os::Dir> {
    let path = std::path::absolute(state)?;
    let mut existing = path.as_path();
    let mut missing = vec![];
    while !existing.try_exists()? {
        let name = existing
            .file_name()
            .and_then(|v| v.to_str())
            .context("invalid state path")?;
        super::validate_name(name)?;
        missing.push(name);
        existing = existing.parent().context("missing state parent")?;
    }
    // Validate the existing prefix before creating anything below it. Keep
    // every parent open across the next create/open pair.
    let mut guards = vec![os::Dir::open(existing)?];
    for name in missing.into_iter().rev() {
        let parent = guards.last().unwrap();
        parent.private(name)?;
        guards.push(parent.child(Path::new(name))?);
    }
    os::Dir::open(&path)
}

/// A separate private directory and inter-process lock for the TDLib database.
pub struct SessionDir {
    _lock: File,
    root: os::Dir,
}

impl SessionDir {
    pub fn open(path: &Path) -> Result<Self> {
        let root = state_root(path)?;
        #[cfg(windows)]
        root.check_acl()?;
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            ensure!(
                fs::metadata(root.path())?.permissions().mode() & 0o077 == 0,
                "Небезопасный профиль"
            );
        }
        let file = root.lock_file().context("Профиль Telegram занят")?;
        file.try_lock().context("Профиль Telegram занят")?;
        Ok(Self { _lock: file, root })
    }
    pub fn path(&self) -> &Path {
        self.root.path()
    }
}

pub struct Agent {
    db: Connection,
    _lock: File,
    profile: os::Dir,
    _root: os::Dir,
}

impl Agent {
    pub fn open(state: &Path) -> Result<Self> {
        let root = state_root(state)?;
        for entry in fs::read_dir(root.path())? {
            ensure!(
                entry?.file_name() == "profile",
                "state must be a dedicated NoTFS directory"
            );
        }
        root.private("profile")?;
        let profile = root.child(Path::new("profile"))?;
        #[cfg(windows)]
        profile.check_acl()?;
        for entry in fs::read_dir(profile.path())? {
            let entry = entry?;
            let md = entry.metadata()?;
            ensure!(md.is_file() && !os::link(&md), "unsafe profile entry");
            #[cfg(windows)]
            if entry
                .file_name()
                .to_str()
                .is_some_and(crate::recovery::is_ticket)
            {
                continue;
            }
            ensure!(
                matches!(
                    entry.file_name().to_str(),
                    Some(
                        "agent.lock"
                            | "jobs.sqlite3"
                            | "jobs.sqlite3-journal"
                            | "jobs.sqlite3-wal"
                            | "jobs.sqlite3-shm"
                    )
                ),
                "unexpected file in profile"
            );
        }
        let lock = profile
            .lock_file()
            .context("cannot open agent lock, profile may be busy")?;
        lock.try_lock().context("profile already in use")?;
        let mut db = Connection::open_with_flags(
            profile.path().join("jobs.sqlite3"),
            OpenFlags::SQLITE_OPEN_READ_WRITE
                | OpenFlags::SQLITE_OPEN_CREATE
                | OpenFlags::SQLITE_OPEN_NOFOLLOW,
        )?;
        db.execute_batch("PRAGMA trusted_schema=OFF; PRAGMA synchronous=FULL;")?;
        let tx = db.transaction()?;
        match tx.pragma_query_value(None, "user_version", |r| r.get::<_, i64>(0))? {
            0 => tx.execute_batch("
                CREATE TABLE jobs (
                    id INTEGER PRIMARY KEY,
                    operation TEXT NOT NULL CHECK(operation IN ('init','backup','restore','verify','watch','list')),
                    status TEXT NOT NULL CHECK(status IN ('running','completed','failed','interrupted')),
                    started_at INTEGER NOT NULL DEFAULT (unixepoch()),
                    finished_at INTEGER
                ) STRICT;
                PRAGMA user_version=1;
            ")?,
            1 => {}
            _ => bail!("unsupported NoTFS journal schema"),
        }
        tx.execute(
            "UPDATE jobs SET status='interrupted', finished_at=unixepoch() WHERE status='running'",
            [],
        )?;
        tx.commit()?;
        Ok(Self {
            db,
            _lock: lock,
            profile,
            _root: root,
        })
    }

    pub fn profile(&self) -> &Path {
        self.profile.path()
    }

    pub fn start(&mut self, operation: &str) -> Result<i64> {
        self.db.execute(
            "INSERT INTO jobs(operation,status) VALUES (?1,'running')",
            [operation],
        )?;
        Ok(self.db.last_insert_rowid())
    }

    pub fn finish(&mut self, id: i64, success: bool) -> Result<()> {
        let status = if success { "completed" } else { "failed" };
        let changed = self.db.execute(
            "UPDATE jobs SET status=?1,finished_at=unixepoch() WHERE id=?2 AND status='running'",
            params![status, id],
        )?;
        ensure!(changed == 1, "unknown or already finished job");
        Ok(())
    }
}
