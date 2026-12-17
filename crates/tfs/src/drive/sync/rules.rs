//! Filters apply to the current selection. Storage readers validate the widest
//! supported format independently, then require consent before writing risky names.
use super::files;
use anyhow::{Result, ensure};
use serde::{Deserialize, Serialize};

#[derive(Clone, Debug, Default, PartialEq, Eq, Deserialize, Serialize)]
#[serde(deny_unknown_fields, rename_all = "PascalCase")]
pub(crate) struct Rules {
    pub scripts: bool,
    pub programs: bool,
    pub dot_names: bool,
    pub databases: bool,
    pub environment_files: bool,
    #[serde(deserialize_with = "read_masks")]
    pub exclude: Vec<String>,
}

// Normalize once at the protocol boundary, not for each file and mask.
fn read_masks<'de, D: serde::Deserializer<'de>>(
    input: D,
) -> std::result::Result<Vec<String>, D::Error> {
    let masks = Vec::<String>::deserialize(input)?;
    Ok(masks.into_iter().map(|m| m.to_lowercase()).collect())
}

impl Rules {
    pub const SYNC: Self = Self::defaults(false, false);
    pub const BACKUP: Self = Self::defaults(true, false);
    pub const READ_SYNC: Self = Self::defaults(false, true);
    pub const READ_BACKUP: Self = Self::defaults(true, true);

    const fn defaults(backup: bool, extended: bool) -> Self {
        Self {
            scripts: backup || extended,
            programs: extended,
            dot_names: extended,
            databases: backup,
            environment_files: backup && extended,
            exclude: Vec::new(),
        }
    }

    pub fn validate(&self, backup: bool) -> Result<()> {
        ensure!(
            (backup || !self.databases && !self.environment_files)
                && self.exclude.len() <= 32
                && self.exclude.iter().all(|m| !m.is_empty()
                    && m.encode_utf16().count() <= 128
                    && m.trim() == m
                    && !m
                        .chars()
                        .any(|c| c.is_control() || r#"<>:"/\|?,"#.contains(c))),
            "Проверьте правила выбора файлов."
        );
        Ok(())
    }

    pub(crate) fn sync_path(&self, path: &str) -> bool {
        let mut parts = path.split('/').rev();
        let Some(name) = parts.next() else {
            return false;
        };
        self.exclusion(name, NamePolicy::Sync).is_none()
            && parts.enumerate().all(|(i, part)| {
                i < 63 && self.exclusion(part, NamePolicy::SyncDirectory).is_none()
            })
    }

    pub(super) fn exclusion(&self, name: &str, policy: NamePolicy) -> Option<&'static str> {
        if files::validate_name(name).is_err() {
            return Some("name");
        }
        let lower = name.to_lowercase();
        let lower = lower.as_str();
        let env = lower == ".env" || lower.starts_with(".env.") || lower.ends_with(".env");
        if env && !(self.environment_files && policy == NamePolicy::BackupFile) {
            return Some("sensitive");
        }
        if name.starts_with(['~', '$']) || name.starts_with('.') && !self.dot_names && !env {
            return Some("service");
        }
        if policy.sync() && (lower.ends_with("-wal") || lower.ends_with("-shm")) {
            return Some("databaseType");
        }
        if (policy.sync() || !self.databases) && server_data(lower) {
            return Some(if policy.sync() { "server" } else { "excluded" });
        }
        if policy.sync()
            && lower.rsplit_once('.').is_some_and(|(_, ext)| {
                matches!(
                    ext,
                    "db" | "db3"
                        | "sqlite"
                        | "sqlite3"
                        | "s3db"
                        | "sl3"
                        | "mdb"
                        | "accdb"
                        | "mdf"
                        | "ndf"
                        | "ldf"
                        | "ibd"
                )
            })
        {
            return Some("databaseType");
        }
        if !allowed_name(lower, policy, self) {
            return Some("excluded");
        }
        if self.exclude.iter().any(|m| matches_mask(lower, m)) {
            return Some("mask");
        }
        None
    }
}

// Patterns match one component, including directories. No recursion, regular
// expressions or path normalization. Split at '*' so matches stay linear.
fn matches_mask(mut name: &str, pattern: &str) -> bool {
    let Some((head, tail)) = pattern.split_once('*') else {
        return name == pattern;
    };
    let Some(rest) = name.strip_prefix(head) else {
        return false;
    };
    name = rest;
    let mut pieces = tail.split('*');
    let Some(rest) = name.strip_suffix(pieces.next_back().unwrap_or_default()) else {
        return false;
    };
    name = rest;
    for part in pieces {
        let Some((_, rest)) = name.split_once(part) else {
            return false;
        };
        name = rest;
    }
    true
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) enum NamePolicy {
    Sync,
    SyncDirectory,
    BackupFile,
    BackupDirectory,
}

impl NamePolicy {
    fn sync(self) -> bool {
        matches!(self, Self::Sync | Self::SyncDirectory)
    }

    fn directory(self) -> bool {
        matches!(self, Self::SyncDirectory | Self::BackupDirectory)
    }
}

pub(crate) fn allowed(name: &str) -> bool {
    Rules::SYNC.exclusion(name, NamePolicy::Sync).is_none()
}

pub(crate) fn backup_allowed(name: &str, directory: bool, extended: bool) -> bool {
    // v1 accepted a few names we no longer select automatically. New
    // exclusion defaults cannot invalidate the rest of an existing archive.
    if !extended && !name.starts_with(['.', '~', '$']) {
        let lower = name.to_ascii_lowercase();
        let db_folder = directory
            && lower.rsplit_once('.').is_some_and(|(_, ext)| {
                matches!(ext, "sqlite3" | "db3" | "s3db" | "sl3" | "mdb" | "accdb")
            });
        let old_sidecar = journal_base(&lower)
            .is_some_and(|base| base.ends_with(".s3db") || base.ends_with(".sl3"));
        if db_folder
            || old_sidecar
            || lower.ends_with(".env")
            || matches!(lower.as_str(), "gcloud" | "_netrc")
        {
            return files::validate_name(name).is_ok();
        }
    }
    let rules = if extended {
        Rules::READ_BACKUP
    } else {
        Rules::BACKUP
    };
    rules
        .exclusion(
            name,
            if directory {
                NamePolicy::BackupDirectory
            } else {
                NamePolicy::BackupFile
            },
        )
        .is_none()
        && database_journal(name).is_none()
}

pub(crate) fn script_extension(ext: &str) -> bool {
    matches!(
        ext,
        "bat" | "cmd" | "vbs" | "ps1" | "wsf" | "wsh" | "jse" | "vbe" | "psm1" | "sct" | "js"
    )
}

pub(super) fn server_marker(name: &str) -> bool {
    name.eq_ignore_ascii_case("PG_VERSION")
        || name.eq_ignore_ascii_case("ibdata1")
        || name.eq_ignore_ascii_case("aria_log_control")
}

pub(crate) fn server_data(path: &str) -> bool {
    let name = path.rsplit('/').next().unwrap_or_default();
    server_marker(name)
        || name.rsplit_once('.').is_some_and(|(_, ext)| {
            matches!(
                ext.to_ascii_lowercase().as_str(),
                "mdf" | "ndf" | "ldf" | "ibd" | "myd" | "myi" | "frm"
            )
        })
}

pub(super) fn sqlite_name(name: &str) -> bool {
    name.rsplit_once('.').is_some_and(|(_, ext)| {
        matches!(
            ext.to_ascii_lowercase().as_str(),
            "db" | "sqlite" | "db3" | "sqlite3" | "s3db" | "sl3"
        )
    })
}

pub(super) fn journal_base(name: &str) -> Option<&str> {
    let (base, suffix) = name.rsplit_once('-')?;
    (suffix.eq_ignore_ascii_case("wal")
        || suffix.eq_ignore_ascii_case("shm")
        || suffix.eq_ignore_ascii_case("journal"))
    .then_some(base)
}

fn database_journal(name: &str) -> Option<&str> {
    journal_base(name).filter(|base| sqlite_name(base))
}

// SQLite allows any file name. Pair possible sidecars with a sibling, so a
// standalone document called "my-journal" remains an ordinary document.
pub(super) fn sidecar(parent: &std::path::Path, name: &str) -> bool {
    journal_base(name).is_some_and(|base| {
        sqlite_name(base) || files::validate_name(base).is_err()
            || !matches!(std::fs::symlink_metadata(parent.join(base)), Err(e) if e.kind()==std::io::ErrorKind::NotFound)
    })
}

fn allowed_name(lower: &str, policy: NamePolicy, rules: &Rules) -> bool {
    if database_journal(lower).is_some() {
        return false;
    }
    !matches!(
        lower,
        ".git"
            | ".notfs-stage"
            | ".svn"
            | ".hg"
            | ".ssh"
            | ".gnupg"
            | ".aws"
            | ".azure"
            | ".docker"
            | ".npmrc"
            | ".netrc"
            | "_netrc"
            | ".pypirc"
            | ".git-credentials"
            | ".gitconfig"
            | ".codex"
            | ".claude"
            | ".op"
            | ".vault"
            | ".kube"
            | "gcloud"
            | ".password-store"
            | ".bash_history"
            | ".zsh_history"
            | "appdata"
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
        if script_extension(ext) {
            return !rules.scripts || policy.directory();
        }
        if ext == "exe" {
            return !rules.programs || policy.directory();
        }
        if matches!(
            ext,
            "sqlite" | "db" | "db3" | "sqlite3" | "s3db" | "sl3" | "mdb" | "accdb"
        ) {
            return !rules.databases || policy != NamePolicy::BackupFile;
        }
        if matches!(
            ext,
            "partial"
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
                | "pst"
                | "ost"
        ) {
            return policy.sync();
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
