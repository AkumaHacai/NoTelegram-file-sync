//! A reader may outlive a failed Windows rename. Keep the original handles
//! until cleanup, never rediscover a restore by a path or a filename pattern.
use super::Restore;
use std::fs;
use std::sync::Mutex;
use std::time::{Duration, Instant};

struct Queue {
    pending: Vec<(Instant, Restore)>,
    running: bool,
}

static WAITING: Mutex<Queue> = Mutex::new(Queue {
    pending: Vec::new(),
    running: false,
});

fn clear(work: &Restore) -> std::io::Result<()> {
    // The pinned root itself is removed by TempDir as soon as the handles
    // are released. Delete unblocked siblings even if one reader persists.
    let mut result = Ok(());
    for entry in fs::read_dir(work.staging_path())? {
        let entry = entry?;
        let path = entry.path();
        let deletion = if entry.file_type()?.is_dir() {
            fs::remove_dir_all(path)
        } else {
            fs::remove_file(path)
        };
        result = result.and(deletion);
    }
    result
}

impl Queue {
    fn retry(&mut self) {
        self.pending
            .retain(|(until, work)| clear(work).is_err() && Instant::now() < *until);
    }
}

pub(super) fn retry() {
    WAITING.lock().unwrap_or_else(|e| e.into_inner()).retry();
}

fn worker() {
    loop {
        std::thread::sleep(Duration::from_secs(1));
        let mut queue = WAITING.lock().unwrap_or_else(|e| e.into_inner());
        queue.retry();
        if queue.pending.is_empty() {
            queue.running = false;
            return;
        }
    }
}

pub(super) fn defer(work: Restore) -> bool {
    if clear(&work).is_ok() {
        return false;
    }
    // Bound the time we can pin a user's parent directory. A new restore
    // also drains this queue synchronously before creating its own stage.
    let mut queue = WAITING.lock().unwrap_or_else(|e| e.into_inner());
    if queue.pending.len() >= 16 {
        return true;
    }
    if !queue.running {
        queue.running = std::thread::Builder::new()
            .name("restore-cleanup".into())
            .spawn(worker)
            .is_ok();
    }
    if queue.running {
        queue
            .pending
            .push((Instant::now() + Duration::from_secs(60), work));
    }
    true
}
