mod store;
#[cfg(test)]
mod tests;

use crate::paths;
use anyhow::{Context, Result, ensure};
use clap::{Args, Subcommand};
use std::path::{Path, PathBuf};
use store::{History, Mailbox, Transfer};
use tfs_agent::SessionDir;
use tfs_archive::{Archive, vault_tag};
use tfs_telegram::Session;

#[derive(Args)]
pub(super) struct Options {
    /// Использовать основной Telegram вместо тестовой сети
    #[arg(long)]
    production: bool,
    #[command(subcommand)]
    action: Action,
}

#[derive(Subcommand)]
enum Action {
    /// Локально проверить TDLib. Без сети и авторизации
    Inspect,
    /// Войти по QR или показать ID уже подключённого аккаунта
    Login,
    /// Завершить сессию этого приложения
    Logout,
    /// Проверить три диапазона крупнейшего тома по локальному снимку
    Probe {
        #[arg(long)]
        account: i64,
        #[arg(long)]
        snapshot: u64,
    },
    /// Найти номера снимков по ключу. Содержимое проверяется в pull
    List {
        #[arg(long)]
        account: i64,
    },
    /// Предпросмотр отправки в своё Избранное
    Push {
        #[arg(long)]
        account: i64,
        #[arg(long)]
        snapshot: u64,
        /// Явное согласие на отправку зашифрованных документов
        #[arg(long)]
        confirm: bool,
        /// Разрешить повтор при неизвестном результате предыдущей отправки
        #[arg(long, requires = "confirm")]
        retry_uncertain: bool,
    },
    /// Загрузить проверенный архив в новую папку --repo
    Pull {
        #[arg(long)]
        account: i64,
        #[arg(long)]
        snapshot: u64,
    },
}

impl Mailbox for Session {
    fn send(&mut self, path: &Path) -> Result<i64> {
        Session::send(self, path)
    }
    fn download(&mut self, id: i64, path: &Path) -> Result<()> {
        Session::download(self, id, path)
    }
}

pub(crate) fn profile_path(production: bool) -> Result<PathBuf> {
    let appdata = std::env::var_os(if cfg!(windows) {
        "LOCALAPPDATA"
    } else {
        "HOME"
    })
    .context("Нет локального профиля")?;
    Ok(PathBuf::from(appdata).join(if production {
        "TFS-Telegram"
    } else {
        "TFS-Telegram-Test"
    }))
}

/// Keep session files out of the selected data tree, even if --state is elsewhere.
pub(crate) fn exclude_sessions(path: &Path) -> Result<()> {
    for network in [true, false] {
        let session = profile_path(network)?;
        if session.try_exists()? {
            ensure!(
                !paths::overlaps(path, &paths::resolve(&session)?),
                "Выбранная папка пересекается с профилем Telegram"
            );
        }
    }
    Ok(())
}

fn require_account(expected: i64, actual: i64) -> Result<()> {
    ensure!(
        expected > 0 && expected == actual,
        "Аккаунт изменился. Проверьте ID через telegram login"
    );
    Ok(())
}

pub(super) fn run(opts: Options, repo: Option<PathBuf>, key: Option<PathBuf>) -> Result<()> {
    if matches!(opts.action, Action::Inspect) {
        println!("{}", Session::inspect()?);
        return Ok(());
    }
    let path = paths::resolve(&profile_path(opts.production)?)?;
    let key = key.as_deref().map(paths::resolve).transpose()?;
    let repo = repo.as_deref().map(paths::resolve).transpose()?;
    let account = match opts.action {
        Action::Login | Action::Logout => None,
        Action::Inspect => unreachable!(),
        Action::Probe { account, .. }
        | Action::Push { account, .. }
        | Action::Pull { account, .. }
        | Action::List { account } => Some(account),
    };
    let mut tag = None;
    if account.is_some() {
        let key = key.as_deref().context("Укажите --key")?;
        ensure!(
            !paths::overlaps(&path, key),
            "Ключ должен находиться вне профиля Telegram"
        );
        tag = Some(vault_tag(key)?);
        if !matches!(opts.action, Action::List { .. }) {
            let repo = repo.as_deref().context("Укажите --repo")?;
            ensure!(
                !paths::overlaps(key, repo) && !paths::overlaps(&path, repo),
                "Укажите непересекающиеся пути"
            );
            if matches!(opts.action, Action::Pull { .. }) {
                ensure!(!repo.try_exists()?, "Для pull укажите новую папку --repo");
            } else {
                Archive::open(repo, key)?;
            }
        }
    }
    let profile = SessionDir::open(&path)?;
    if tfs_agent::Restore::recover_pending(profile.path()).is_err() {
        eprintln!("Не удалось удалить все временные файлы восстановления.");
    }
    let network = if opts.production {
        "основная"
    } else {
        "тестовая"
    };
    eprintln!(
        "NoTFS использует Telegram API ({network} сеть). У сессии есть права аккаунта. Архивы хранятся в личном Избранном."
    );
    let mut session = if matches!(opts.action, Action::Login) {
        Session::connect(profile.path(), !opts.production)?
    } else {
        Session::resume(profile.path(), !opts.production)?
    };
    if matches!(opts.action, Action::Logout) {
        session.logout()?;
        println!("Сессия завершена.");
        return Ok(());
    }
    let Some(account) = account else {
        println!("Подключено. ID аккаунта: {}", session.user_id());
        return Ok(());
    };
    require_account(account, session.user_id())?;
    let tag = tag.context("Нет идентификатора архива")?;
    let docs = session.documents(&format!("tfs-{tag}-"))?;
    let mut history = History::new();
    for doc in docs {
        history
            .entry(doc.name)
            .and_modify(|id| *id = (*id).max(doc.message_id))
            .or_insert(doc.message_id);
    }
    if let Action::Probe { snapshot, .. } = opts.action {
        let archive = Archive::open(
            repo.as_deref().context("Укажите --repo")?,
            key.as_deref().context("Укажите --key")?,
        )?;
        return store::probe(&mut session, &tag, &history, &archive, snapshot);
    }
    let mut transfer = Transfer {
        mailbox: &mut session,
        history: &history,
        profile: profile.path(),
        account,
        tag: &tag,
    };
    match opts.action {
        Action::List { .. } => {
            println!("Номера по именам документов. Подлинность проверяется при загрузке.");
            for id in store::candidates(&tag, &history) {
                println!("{id}");
            }
        }
        Action::Push {
            snapshot,
            confirm,
            retry_uncertain,
            ..
        } => {
            let archive = Archive::open(
                repo.as_deref().context("Укажите --repo")?,
                key.as_deref().context("Укажите --key")?,
            )?;
            transfer.push(&archive, snapshot, confirm, retry_uncertain)?;
        }
        Action::Pull { snapshot, .. } => {
            transfer.pull(
                key.as_deref().context("Укажите --key")?,
                snapshot,
                repo.as_deref().context("Укажите --repo")?,
            )?;
        }
        _ => unreachable!(),
    }
    Ok(())
}
