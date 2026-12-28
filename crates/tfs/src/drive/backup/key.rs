use super::*;
use tfs_archive::WRAPPED_KEY_SIZE;
use zeroize::Zeroizing;

const BAD_PASSWORD: &str = "Пароль ключа должен содержать от 12 до 256 символов.";
const PLACE: &str = "Проверьте место хранения ключа.";
const UPLOAD: &str = "Не удалось подтвердить отправку защищённого ключа.";
const MISSING: &str = "Защищённый ключ не найден. Проверьте место хранения и доступ к чату.";
const PASSWORD: &str = "Неверный пароль или повреждённый ключ.";
const SAVED: &str = "#TFSBackup1 saved";
const CHAT: &str = "#TFSBackup1 chat";

#[derive(Default, Deserialize)]
#[serde(rename_all = "lowercase")]
pub(in crate::drive) enum KeyMode {
    #[default]
    Local,
    Saved,
    Chat,
}

pub(in crate::drive) fn passphrase<'de, D: serde::Deserializer<'de>>(
    d: D,
) -> Result<Option<Zeroizing<String>>, D::Error> {
    String::deserialize(d).map(|s| Some(Zeroizing::new(s)))
}

#[derive(Clone)]
pub(in crate::drive) enum Key {
    Local(PathBuf),
    Cloud {
        saved: bool,
        password: Zeroizing<String>,
    },
}

impl KeyMode {
    pub(in crate::drive) fn select(
        self,
        path: PathBuf,
        secret: Option<Zeroizing<String>>,
    ) -> Result<Key> {
        match self {
            Self::Local => {
                ensure!(!path.as_os_str().is_empty() && secret.is_none(), "{PLACE}");
                Ok(Key::Local(path))
            }
            Self::Saved | Self::Chat => {
                ensure!(path.as_os_str().is_empty(), "{PLACE}");
                let password = secret.context(BAD_PASSWORD)?;
                ensure!(
                    (12..=256).contains(&password.chars().count()),
                    "{BAD_PASSWORD}"
                );
                Ok(Key::Cloud {
                    saved: matches!(self, Self::Saved),
                    password,
                })
            }
        }
    }
}

// Captions are editable. A message ID is only a lookup hint in the explicitly
// selected key location. Older captions contain the location alone.
fn key_hint(file: &DriveFile) -> Option<(bool, Option<i64>)> {
    if !file.mine || !file.name.ends_with(".tfsbackup") {
        return None;
    }
    let mut fields = file.caption.split(' ');
    if fields.next()? != "#TFSBackup1" {
        return None;
    }
    let saved = match fields.next()? {
        "saved" => true,
        "chat" => false,
        _ => return None,
    };
    let id = fields
        .next()
        .filter(|v| v.bytes().all(|c| c.is_ascii_digit()))
        .and_then(|v| v.parse::<i64>().ok())
        .filter(|&v| v > 0);
    if fields.next().is_some() {
        return None;
    }
    Some((saved, id))
}

pub(in crate::drive) fn displayed_mode(file: &DriveFile) -> &'static str {
    match key_hint(file) {
        Some((true, _)) => "saved",
        Some((false, _)) => "chat",
        None => "local",
    }
}

pub(super) enum Publication {
    Local(PathBuf),
    Cloud {
        saved: bool,
        name: String,
        bytes: Vec<u8>,
    },
}

impl Key {
    pub(super) fn prepare(
        self,
        folder: &Path,
    ) -> Result<(
        BackupCodec,
        String,
        Publication,
        Option<tfs_archive::PendingKey>,
    )> {
        match self {
            Key::Local(path) => {
                let key = files::selection(&path).context(KEY)?;
                paths::check_folder(key.parent().context(KEY)?)?;
                ensure!(
                    !paths::overlaps(folder, &key) && !key.try_exists()?,
                    "{KEY}"
                );
                let (codec, pending) = BackupCodec::prepare(&key).context(KEY)?;
                let tag = match key
                    .file_stem()
                    .and_then(|s| s.to_str())
                    .and_then(|s| s.strip_prefix("Backup-"))
                {
                    Some(id) if valid_tag(id) => id.to_owned(),
                    _ => pending.tag(),
                };
                Ok((codec, tag, Publication::Local(key), Some(pending)))
            }
            Key::Cloud { saved, password } => {
                let (codec, name, bytes) =
                    BackupCodec::create_wrapped(&password).context(UPLOAD)?;
                let tag = tag(&name, ".tfswrapped")?.to_owned();
                Ok((codec, tag, Publication::Cloud { saved, name, bytes }, None))
            }
        }
    }

    pub(super) fn open(
        self,
        transport: &mut impl Transport,
        root: &DriveFile,
        tmp: &Path,
    ) -> Result<BackupCodec> {
        match self {
            Key::Local(path) => {
                BackupCodec::open(&files::selection(&path).context(WRONG_KEY)?).context(WRONG_KEY)
            }
            Key::Cloud { saved, password } => {
                ensure!(root.mine, "{TARGET}");
                let id = tag(&root.name, ".tfsbackup")?;
                let name = format!("Backup-{id}.tfswrapped");
                let path = tmp.join(&name);
                let hint = key_hint(root)
                    .filter(|(location, _)| *location == saved)
                    .and_then(|(_, id)| id);
                checkpoint()?;
                transport
                    .fetch_wrapped(saved, &name, hint, &path)
                    .map_err(|error| restore::metadata_failure(error, "key", MISSING))?;
                ensure!(
                    fs::metadata(&path)?.len() == WRAPPED_KEY_SIZE as u64,
                    "{MISSING}"
                );
                let mut envelope = [0u8; WRAPPED_KEY_SIZE];
                File::open(&path)?.read_exact(&mut envelope)?;
                checkpoint()?;
                BackupCodec::open_wrapped(&name, &envelope, &password).context(PASSWORD)
            }
        }
    }
}

pub(super) fn valid_tag(id: &str) -> bool {
    id.len() == 32 && id.bytes().all(|c| c.is_ascii_hexdigit())
}

fn tag<'a>(name: &'a str, suffix: &str) -> Result<&'a str> {
    name.strip_prefix("Backup-")
        .and_then(|s| s.strip_suffix(suffix))
        .filter(|s| valid_tag(s))
        .context(TARGET)
}

impl Publication {
    /// Return the public caption only after the key has been confirmed.
    pub(super) fn confirm(
        self,
        transport: &mut impl Transport,
        tmp: &Path,
        chat: i64,
        catalog: &[u8],
        delivery: &mut Delivery,
        report: &mut Report<'_>,
    ) -> Result<String> {
        match self {
            Self::Local(key) => {
                BackupCodec::open(&key)
                    .and_then(|saved| saved.open_catalog(catalog))
                    .context(WRONG_KEY)?;
                Ok(String::new())
            }
            Self::Cloud { saved, name, bytes } => {
                let path = tmp.join(&name);
                let mut output = File::create_new(&path).context(SPACE)?;
                output.write_all(&bytes).context(SPACE)?;
                drop(output);
                checkpoint()?;
                let sent = delivery.publish(
                    transport,
                    Upload {
                        path: &path,
                        caption: "",
                        wrapped: Some((saved, &bytes)),
                    },
                    blake3::hash(&bytes),
                    report,
                )?;
                ensure!(
                    sent.mine
                        && sent.id > 0
                        && sent.chat_id == if saved { 0 } else { chat }
                        && sent.name == name
                        && sent.size == WRAPPED_KEY_SIZE as u64
                        && !sent.unique_id.is_empty(),
                    "{UPLOAD}"
                );
                let prefix = if saved { SAVED } else { CHAT };
                Ok(format!("{prefix} {}", sent.id))
            }
        }
    }
}
