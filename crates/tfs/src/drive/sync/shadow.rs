//! A single-use batch for a previously confirmed sync root. The UI can request
//! only a subset of locked originals. It cannot pick the upload source directory.
use super::*;

const LIMIT: u64 = 8 * 1024 * 1024 * 1024;
const INVALID: &str = "Проверьте папку и список занятых файлов.";
const EMPTY: &str = "Подходящих занятых файлов нет. Ожидание продолжится.";

pub(crate) struct Shadow {
    _root: File,
    root: PathBuf,
    account: i64,
    chat: i64,
    rules: Rules,
    paths: Vec<String>,
    bytes: u64,
    dir: staging::Scratch,
}

fn eligible(rules: &Rules, relative: &str) -> bool {
    let lower = relative.to_ascii_lowercase();
    !reserved_leaf(relative)
        && Rules::SYNC.sync_path(relative)
        && rules.sync_path(relative)
        && !super::super::cloud::restricted_path(relative)
        && !lower.ends_with('~')
        && !["-wal", "-shm", "-journal"]
            .iter()
            .any(|s| lower.ends_with(s))
        && !matches!(
            lower.rsplit_once('.').map(|(_, e)| e),
            Some(
                "bak"
                    | "sql"
                    | "dbf"
                    | "dbs"
                    | "dump"
                    | "frm"
                    | "myd"
                    | "myi"
                    | "log"
                    | "edb"
                    | "dbx"
                    | "sdf"
                    | "vhd"
                    | "vhdx"
                    | "avhdx"
                    | "vmdk"
                    | "vdi"
                    | "qcow2"
                    | "vmem"
                    | "vmsn"
            )
        )
}

fn locked_size(root: &Path, relative: &str) -> Result<Option<u64>> {
    let (_parent, _pins) = destination(root, relative, false)?;
    let path = root.join(relative);
    if !plain_parents(root, &path) {
        return Ok(None);
    }
    let meta = fs::symlink_metadata(&path)?;
    if !meta.is_file() || unsafe_meta(&meta) {
        return Ok(None);
    }
    Ok(files::available(files::source(&path))?
        .is_none()
        .then_some(meta.len()))
}

impl Shadow {
    pub(crate) fn prepare(
        profile: &Path,
        account: i64,
        chat: i64,
        folder: &Path,
        rules: Rules,
        paths: Vec<String>,
    ) -> Result<Self> {
        ensure!((1..=64).contains(&paths.len()) && chat <= 0, "{INVALID}");
        rules.validate(false)?;
        let root = checked_source(folder, profile, account)?;
        let pin = pin(&root)?;
        let profile = paths::resolve(profile)?;
        ensure!(
            binding(&profile, account, chat, &root, false)? == Some(true),
            "{INVALID}"
        );
        let mut selected = Vec::new();
        let mut ids = BTreeSet::new();
        let mut bytes = 0;
        for path in paths {
            tfs_telegram::transfer::check()?;
            if !eligible(&rules, &path) || !ids.insert(key(&path)) {
                continue;
            }
            let Ok(Some(size)) = locked_size(&root, &path) else {
                continue;
            };
            if size > LIMIT - bytes {
                continue;
            }
            bytes += size;
            selected.push(path);
        }
        ensure!(!selected.is_empty(), "{EMPTY}");
        tfs_agent::check_space(&profile, bytes).context(staging::Space)?;
        Ok(Self {
            _root: pin,
            root,
            account,
            chat,
            rules,
            paths: selected,
            bytes,
            dir: staging::scratch(&profile)?,
        })
    }

    pub(crate) fn token(&self) -> &str {
        self.dir
            .path()
            .file_name()
            .and_then(|n| n.to_str())
            .expect("ASCII scratch name")
    }

    pub(crate) fn description(&self) -> Value {
        json!({"ok":true,"token":self.token(),"marker":self.dir.path().join(staging::MARKER),
            "paths":self.paths,"bytes":self.bytes})
    }

    pub(crate) fn publish(
        &self,
        drive: &mut impl Drive,
        profile: &Path,
        account: i64,
        chat: i64,
        limit: u64,
        report: &mut dyn FnMut(Value) -> Result<()>,
    ) -> Result<Value> {
        ensure!(
            self.account == account
                && self.chat == chat
                && self.dir.path().parent() == Some(paths::resolve(profile)?.as_path()),
            "{INVALID}"
        );
        let _dir = pin(self.dir.path())?;
        let mut paths = Vec::new();
        let mut left = self.bytes;
        for name in &self.paths {
            tfs_telegram::transfer::check()?;
            let Ok(Some(live_size)) = locked_size(&self.root, name) else {
                continue;
            };
            let (_dir, _pins) = destination(self.dir.path(), name, false)?;
            let Ok(meta) = fs::symlink_metadata(self.dir.path().join(name)) else {
                continue;
            };
            // An interrupted staging copy must not truncate an existing document.
            ensure!(
                meta.is_file()
                    && !unsafe_meta(&meta)
                    && meta.len() <= left
                    && (meta.len() == 0) == (live_size == 0),
                "{INVALID}"
            );
            left -= meta.len();
            paths.push(name.clone());
        }
        ensure!(!paths.is_empty(), "{EMPTY}");
        let mut result = run_progress(
            drive,
            profile,
            account,
            chat,
            &self.root,
            Policy {
                resend: None,
                receive: false,
                rules: &self.rules,
                snapshot: Some(self.dir.path()),
                retry: Some(&paths),
                imports: None,
                approval: None,
                repair: false,
                limit,
            },
            report,
        )?;
        let missing = self.paths.len() - paths.len();
        if missing > 0 {
            result["skipped"] =
                json!(result["skipped"].as_u64().unwrap_or_default() + missing as u64);
        }
        Ok(result)
    }

    pub(crate) fn close(self) -> Result<()> {
        self.dir
            .close()
            .context("Не удалось удалить временную копию.")
    }
}
