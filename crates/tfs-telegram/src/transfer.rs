//! A single synchronous worker owns TDLib, local I/O and its JSONL output.
//! Monitoring is scoped to its serving loop. Ordinary CLI clients keep their
//! original wire protocol and never emit unsolicited output.
use anyhow::Result;
use std::{
    cell::RefCell,
    io::{Read, Write},
    time::{Duration, Instant},
};

pub trait Monitor {
    fn cancelled(&self) -> bool;
    fn progress(&self, bytes: u64, total: u64, sending: bool) -> Result<()>;
}

thread_local! {
    static ACTIVE: RefCell<Option<Box<dyn Monitor>>> = const { RefCell::new(None) };
}

pub fn monitored<T>(monitor: impl Monitor + 'static, run: impl FnOnce() -> T) -> T {
    struct Restore(Option<Box<dyn Monitor>>);
    impl Drop for Restore {
        fn drop(&mut self) {
            ACTIVE.replace(self.0.take());
        }
    }
    let _scope = Restore(ACTIVE.replace(Some(Box::new(monitor))));
    run()
}

pub(crate) fn enabled() -> bool {
    ACTIVE.with_borrow(Option::is_some)
}

#[derive(Debug)]
pub struct Cancelled;

impl std::fmt::Display for Cancelled {
    fn fmt(&self, out: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        out.write_str("Передача отменена")
    }
}

impl std::error::Error for Cancelled {}

pub fn check() -> Result<()> {
    if ACTIVE.with_borrow(|m| m.as_ref().is_some_and(|m| m.cancelled())) {
        return Err(Cancelled.into());
    }
    Ok(())
}

pub(crate) struct Progress {
    total: u64,
    sending: bool,
    last: Option<(u64, Instant)>,
}

impl Progress {
    pub(crate) fn new(total: u64, sending: bool) -> Result<Self> {
        check()?;
        let mut progress = Self {
            total,
            sending,
            last: None,
        };
        progress.update(0)?;
        Ok(progress)
    }

    pub(crate) fn update(&mut self, bytes: u64) -> Result<()> {
        let bytes = bytes.min(self.total);
        if let Some((previous, tick)) = self.last
            && (bytes <= previous
                || (previous != 0
                    && bytes < self.total
                    && tick.elapsed() < Duration::from_millis(150)))
        {
            return Ok(());
        }
        self.last = Some((bytes, Instant::now()));
        ACTIVE.with_borrow(|m| {
            m.as_ref()
                .map_or(Ok(()), |m| m.progress(bytes, self.total, self.sending))
        })
    }
}

pub fn copy(mut input: impl Read, mut output: impl Write) -> Result<u64> {
    if !enabled() {
        return Ok(std::io::copy(&mut input, &mut output)?);
    }
    let mut buffer = vec![0; 256 * 1024];
    let mut total = 0;
    loop {
        check()?;
        let n = input.read(&mut buffer)?;
        if n == 0 {
            return Ok(total);
        }
        output.write_all(&buffer[..n])?;
        total += n as u64;
    }
}
