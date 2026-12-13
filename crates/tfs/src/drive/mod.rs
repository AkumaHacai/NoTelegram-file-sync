//! One child process per WinUI window. No listening socket, no account supplied by the UI.
mod files;
#[cfg(test)]
mod tests;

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

#[derive(Deserialize)]
#[serde(tag = "op", rename_all = "lowercase", deny_unknown_fields)]
enum Request {
    Login,
    List { before: Option<i64> },
    Upload { path: PathBuf },
    Open { id: i64 },
    Save { id: i64, folder: PathBuf },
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
            .map_err(|_| anyhow::anyhow!("Неверная команда TFS"))
    }

    fn send(&mut self, value: Value) -> Result<()> {
        serde_json::to_writer(&mut self.output, &value)?;
        self.output.write_all(b"\n")?;
        self.output.flush()?;
        Ok(())
    }

    fn error(&mut self, error: anyhow::Error) -> Result<()> {
        self.send(json!({"ok":false,"error":error.to_string()}))
    }
}

impl<R: BufRead, W: Write> LoginUi for Pipe<R, W> {
    fn show_qr(&mut self, png: &[u8]) -> Result<()> {
        self.send(json!({"event":"qr","png":STANDARD.encode(png)}))
    }
    fn password(&mut self) -> Result<String> {
        #[derive(Deserialize)]
        #[serde(tag = "op", rename_all = "lowercase", deny_unknown_fields)]
        enum Reply {
            Password { value: String },
        }
        self.send(json!({"event":"password"}))?;
        let Some(Reply::Password { value }) = self.read()? else {
            bail!("Вход отменён")
        };
        ensure!(!value.is_empty(), "Введите облачный пароль");
        Ok(value)
    }
}

fn display(file: &DriveFile) -> Value {
    json!({"id":file.id,"name":file.name,"size":file.size,"date":file.date})
}

#[derive(Default)]
struct Library {
    seen: HashMap<i64, DriveFile>,
    previews: files::Previews,
}

impl Library {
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
    ) -> Result<Value> {
        match request {
            Request::List { before } => {
                let page = session.drive_page(before)?;
                if before.is_none() {
                    self.seen.clear();
                }
                let mut files = Vec::with_capacity(page.files.len());
                for file in page.files {
                    if files::validate_name(&file.name).is_ok() {
                        files.push(display(&file));
                        self.seen.insert(file.id, file);
                    }
                }
                Ok(json!({"ok":true,"files":files,"next":page.next}))
            }
            Request::Upload { path } => {
                let (path, _guard) = files::source(&path)?;
                let file = session.drive_send(&path)?;
                let response = json!({"ok":true,"file":display(&file)});
                self.seen.insert(file.id, file);
                Ok(response)
            }
            Request::Open { id } | Request::Save { id, .. } => {
                ensure!(
                    self.seen.contains_key(&id),
                    "Сначала обновите список файлов"
                );
                let current = session.drive_info(id)?;
                self.check(&current)?;
                let download = |dest: &std::path::Path| session.drive_download(&current, dest);
                let path = if let Request::Save { folder, .. } = request {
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
            Request::Login => bail!("Сеанс уже открыт"),
        }
    }
}

fn serve(test: bool, pipe: &mut Pipe<impl BufRead, impl Write>) -> Result<()> {
    let Some(first) = pipe.read()? else {
        return Ok(());
    };
    ensure!(
        matches!(first, Request::Login),
        "Сначала войдите в Telegram"
    );
    let path = paths::resolve(&telegram::profile_path(!test)?)?;
    let profile = SessionDir::open(&path)?;
    let mut session = Session::connect_ui(profile.path(), test, pipe)?;
    pipe.send(json!({"ok":true,"account":session.user_id(),"limit":session.drive_limit()?}))?;
    let mut library = Library::default();
    while let Some(request) = pipe.read()? {
        let logout = matches!(request, Request::Logout);
        match library.command(&mut session, &profile, request) {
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
        output: io::stdout().lock(),
    };
    if let Err(error) = serve(test, &mut pipe) {
        pipe.error(error)?;
    }
    Ok(())
}
