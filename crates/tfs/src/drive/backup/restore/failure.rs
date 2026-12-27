use super::*;

/// Preserve the original cancellation/permission/timeout through anyhow's
/// context chain. A document lookup failure is not proof of corruption.
#[derive(Debug)]
pub(super) struct PartFailure {
    index: usize,
    kind: &'static str,
}

impl PartFailure {
    pub fn wrap(index: usize, error: anyhow::Error) -> anyhow::Error {
        let kind = if error.is::<tfs_telegram::transfer::Cancelled>() {
            "cancelled"
        } else if error.is::<tfs_telegram::MissingMessage>() {
            "missing"
        } else if tfs_telegram::SyncStop::is_transient(&error) {
            "network"
        } else if error
            .downcast_ref::<tfs_telegram::SyncStop>()
            .is_some_and(|s| s.throttled)
        {
            "throttled"
        } else if tfs_telegram::stops_sync(&error) {
            "access"
        } else {
            "unavailable"
        };
        error.context(Self { index, kind })
    }

    pub fn changed(index: usize) -> Self {
        Self {
            index,
            kind: "changed",
        }
    }

    pub fn corrupt(index: usize) -> Self {
        Self {
            index,
            kind: "corrupt",
        }
    }
}

impl std::fmt::Display for PartFailure {
    fn fmt(&self, out: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        let part = self.index + 1;
        match self.kind {
            "missing" => write!(out, "Часть №{part} не найдена."),
            "access" => write!(out, "Нет доступа к части №{part}."),
            "network" => write!(out, "Не удалось получить часть №{part}. Повторите попытку."),
            "changed" => write!(out, "Часть №{part} изменилась."),
            "corrupt" => write!(out, "Часть №{part} повреждена."),
            _ => write!(out, "Часть №{part} недоступна."),
        }
    }
}
impl std::error::Error for PartFailure {}

#[derive(Default, Debug, Clone, Copy, Serialize)]
pub(super) struct Progress {
    pub parts: u64,
    pub bytes: u64,
}

#[derive(Debug)]
pub(super) struct Interrupted {
    pub retained: Progress,
    pub cleanup_pending: bool,
    pub reason: String,
}

impl std::fmt::Display for Interrupted {
    fn fmt(&self, out: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        out.write_str(&self.reason)
    }
}
impl std::error::Error for Interrupted {}

pub(in crate::drive) fn report_failure(error: &anyhow::Error, reply: &mut Value) {
    if let Some(part) = error.downcast_ref::<PartFailure>() {
        reply["restoreFailure"] = json!(part.kind);
        reply["part"] = json!(part.index + 1);
    }
    if let Some(space) = error.downcast_ref::<space::Insufficient>() {
        reply["restoreFailure"] = json!("space");
        reply["space"] = json!(space.0);
    }
    if let Some(interruption) = error.downcast_ref::<Interrupted>() {
        reply["status"] = json!("interrupted");
        reply["retained"] = json!(interruption.retained);
        reply["cleanupPending"] = json!(interruption.cleanup_pending);
        reply["retry"] = json!("sameBackupAndParent");
    }
}
