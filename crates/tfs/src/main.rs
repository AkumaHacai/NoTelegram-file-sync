//! NoTFS. The native drive and the optional backup CLI share TDLib.
mod drive;
mod engine;
mod paths;
mod telegram;

use anyhow::{Context, Result, bail, ensure};
use clap::{Args, Parser, Subcommand};
use std::{
    fs::File,
    io::{self, IsTerminal},
    path::{Path, PathBuf},
    sync::{
        atomic::{AtomicBool, Ordering},
        mpsc::RecvTimeoutError,
    },
    time::{Duration, Instant},
};
use tfs_agent::Agent;
use tfs_archive::Archive;

#[derive(Parser)]
#[command(
    name = "tfs",
    version,
    about = "Неофициальный файловый менеджер NoTFS для Telegram с резервным копированием"
)]
struct Options {
    /// Каталог независимого архива
    #[arg(long, global = true)]
    repo: Option<PathBuf>,
    /// Отдельный файл восстановления. Храните его отдельно от архива
    #[arg(long, global = true)]
    key: Option<PathBuf>,
    /// Папка журнала NoTFS. По умолчанию %LOCALAPPDATA%/TFS-agent
    #[arg(long)]
    state: Option<PathBuf>,
    #[command(subcommand)]
    command: Command,
}

struct Cli {
    repo: PathBuf,
    key: PathBuf,
    state: Option<PathBuf>,
    command: Command,
}

#[derive(Args)]
struct Source {
    /// Корень обычных локальных файлов
    source: PathBuf,
    /// Пропустить относительный путь (через /). Можно повторить
    #[arg(long = "exclude", value_name = "PATH")]
    excluded: Vec<String>,
}

#[derive(Subcommand)]
enum Command {
    /// Протокол нативного окна для документов в Избранном
    Drive {
        /// Использовать отдельный профиль тестовой сети Telegram
        #[arg(long)]
        test: bool,
    },
    /// Явное подключение Telegram. По умолчанию тестовая сеть
    Telegram(telegram::Options),
    /// Создать новый архив и ключ. Оба пути должны быть свободны
    Init,
    /// Создать снимок папки
    Backup(Source),
    /// Сделать первый снимок и повторять при изменениях до Ctrl+C
    Watch(Source),
    /// Показать номера и размер снимков. С --files показать состав
    List {
        #[arg(long, conflicts_with = "json")]
        files: bool,
        /// Вывести массив снимков для нативного окна
        #[arg(long)]
        json: bool,
    },
    /// Проверить каждую запись снимка. По умолчанию последний
    Verify {
        #[arg(long)]
        snapshot: Option<u64>,
    },
    /// Восстановить в новую папку. По умолчанию последний снимок
    Restore {
        dest: PathBuf,
        #[arg(long)]
        snapshot: Option<u64>,
        /// Выбрать один файл или подкаталог. Относительный путь через /
        #[arg(long)]
        only: Option<String>,
    },
}

static CANCEL: AtomicBool = AtomicBool::new(false);
static PAUSE: AtomicBool = AtomicBool::new(false);

fn controls() -> Result<()> {
    ctrlc::set_handler(|| CANCEL.store(true, Ordering::Relaxed))?;
    if io::stdin().is_terminal() {
        eprintln!("Для паузы или продолжения нажмите P и Enter, для остановки Ctrl+C.");
        std::thread::spawn(|| {
            for line in io::stdin().lines().map_while(Result::ok) {
                if line.trim().eq_ignore_ascii_case("p") {
                    if PAUSE.fetch_xor(true, Ordering::Relaxed) {
                        eprintln!("Продолжение");
                    } else {
                        eprintln!("Пауза при следующей проверке");
                    }
                }
            }
        });
    }
    Ok(())
}

fn checkpoint() -> Result<()> {
    tfs_telegram::transfer::check()?;
    while PAUSE.load(Ordering::Relaxed) && !CANCEL.load(Ordering::Relaxed) {
        std::thread::sleep(Duration::from_millis(100));
    }
    ensure!(!CANCEL.load(Ordering::Relaxed), "Задание отменено");
    Ok(())
}

fn job(agent: &mut Agent, op: &str, run: impl FnOnce() -> Result<()>) -> Result<()> {
    let id = agent.start(op)?;
    let result = run();
    let recorded = agent.finish(id, result.is_ok());
    result?;
    recorded.context("Операция выполнена, но журнал не обновлён")
}

fn watch(agent: &mut Agent, repo: &Path, archive: &Archive, source: &Source) -> Result<()> {
    // Start watching first so edits during the baseline snapshot aren't missed.
    let events = tfs_agent::watch(&source.source)?;
    let mut due = Instant::now();
    let mut dirty = true;
    let mut retries = 0;
    loop {
        if CANCEL.load(Ordering::Relaxed) {
            return Ok(());
        }
        checkpoint()?;
        if Instant::now() >= due {
            if let Err(error) = job(agent, "watch", || engine::backup(repo, archive, source)) {
                if CANCEL.load(Ordering::Relaxed) {
                    return Ok(());
                }
                if retries == 3 {
                    return Err(error.context("Наблюдение остановлено после трёх повторов"));
                }
                let delay = 2_u64 << retries;
                eprintln!("Не удалось создать снимок: {error:#}. Повтор через {delay} с.");
                retries += 1;
                dirty = true;
                due = Instant::now() + Duration::from_secs(delay);
                continue;
            }
            retries = 0;
            dirty = false;
            // Periodic reconciliation also covers missed notifications.
            due = Instant::now() + Duration::from_secs(3600);
        }
        match events.rx.recv_timeout(Duration::from_millis(250)) {
            Ok(()) if !dirty => {
                dirty = true;
                due = Instant::now() + Duration::from_secs(2);
            }
            Ok(()) | Err(RecvTimeoutError::Timeout) => {}
            Err(RecvTimeoutError::Disconnected) => bail!("Наблюдение прервано"),
        }
    }
}

fn run(options: Options) -> Result<()> {
    if let Command::Drive { test } = options.command {
        ensure!(
            options.repo.is_none() && options.key.is_none() && options.state.is_none(),
            "Для Избранного параметры архива не нужны"
        );
        return drive::run(test);
    }
    if let Command::Telegram(args) = options.command {
        ensure!(
            options.state.is_none(),
            "Профиль Telegram изолирован от --state"
        );
        return telegram::run(args, options.repo, options.key);
    }
    let mut cli = Cli {
        repo: options.repo.context("Укажите --repo")?,
        key: options.key.context("Укажите --key")?,
        state: options.state,
        command: options.command,
    };
    let state = paths::prepare(&mut cli)?;
    let mut agent = Agent::open(&state).context("Не удалось открыть журнал профиля NoTFS")?;
    let profile = agent.profile().to_owned();
    if tfs_agent::Restore::recover_pending(&profile).is_err() {
        eprintln!("Не удалось удалить все временные файлы восстановления.");
    }
    if matches!(cli.command, Command::Init) {
        return job(&mut agent, "init", || {
            tfs_archive::init(&cli.repo, &cli.key)?;
            Archive::open(&cli.repo, &cli.key)?;
            println!("Архив создан. Сохраните ключ отдельно. Без него восстановление невозможно.");
            Ok(())
        });
    }
    let archive = Archive::open(&cli.repo, &cli.key).context("Проверьте архив и ключ")?;
    if !matches!(cli.command, Command::List { .. }) {
        controls()?;
    }
    let latest = |id: Option<u64>| -> Result<u64> {
        match id {
            Some(id) => Ok(id),
            None => archive
                .list()?
                .into_iter()
                .max()
                .context("В архиве нет снимков"),
        }
    };
    match cli.command {
        Command::Init | Command::Telegram(_) | Command::Drive { .. } => unreachable!(),
        Command::Backup(ref src) | Command::Watch(ref src) => {
            let lock = File::open(cli.repo.join("archive.tfs"))?;
            lock.try_lock().context("Архив занят другим процессом")?;
            if matches!(cli.command, Command::Watch(_)) {
                watch(&mut agent, &cli.repo, &archive, src)
            } else {
                job(&mut agent, "backup", || {
                    engine::backup(&cli.repo, &archive, src)
                })
            }
        }
        Command::List { files, json } => {
            job(&mut agent, "list", || engine::list(&archive, files, json))
        }
        Command::Verify { snapshot } => job(&mut agent, "verify", || {
            engine::read_snapshot(&archive, latest(snapshot)?, None, None)
        }),
        Command::Restore {
            snapshot,
            dest,
            only,
        } => job(&mut agent, "restore", || {
            engine::read_snapshot(
                &archive,
                latest(snapshot)?,
                Some((&dest, &profile)),
                only.as_deref(),
            )
        }),
    }
}

fn main() -> std::process::ExitCode {
    if let Err(error) = run(Options::parse()) {
        eprintln!("Ошибка NoTFS: {error:#}");
        std::process::ExitCode::FAILURE
    } else {
        std::process::ExitCode::SUCCESS
    }
}
