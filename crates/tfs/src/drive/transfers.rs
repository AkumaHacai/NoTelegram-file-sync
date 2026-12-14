use super::*;
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use tfs_telegram::transfer;
use windows_sys::Win32::{
    Foundation::WAIT_TIMEOUT,
    System::Threading::{OpenEventW, SYNCHRONIZATION_SYNCHRONIZE, WaitForSingleObject},
};

struct Desktop(OwnedHandle);

impl Desktop {
    fn open(name: &str) -> Result<Self> {
        ensure!(
            name.strip_prefix(r"Local\TfsCancel-")
                .is_some_and(|id| id.len() == 32 && id.bytes().all(|b| b.is_ascii_hexdigit())),
            "Неверное имя события отмены"
        );
        let wide: Vec<u16> = name.encode_utf16().chain([0]).collect();
        // SAFETY: the name is NUL-terminated. Open an existing event with wait
        // rights only. The GUI exclusively owns setting and resetting it.
        let handle = unsafe { OpenEventW(SYNCHRONIZATION_SYNCHRONIZE, 0, wide.as_ptr()) };
        ensure!(!handle.is_null(), "Не удалось открыть событие отмены");
        // SAFETY: OpenEventW returned a new, non-null, owned kernel handle.
        Ok(Self(unsafe { OwnedHandle::from_raw_handle(handle) }))
    }
}

impl transfer::Monitor for Desktop {
    fn cancelled(&self) -> bool {
        // SAFETY: self keeps the event alive. Fail closed if waiting fails.
        unsafe { WaitForSingleObject(self.0.as_raw_handle(), 0) != WAIT_TIMEOUT }
    }

    fn progress(&self, bytes: u64, total: u64, sending: bool) -> Result<()> {
        let mut output = io::stdout().lock();
        writeln!(
            output,
            "{}",
            json!({"event":"transfer","bytes":bytes,"total":total,"sending":sending})
        )?;
        output.flush()?;
        Ok(())
    }
}

pub(super) fn run(start: impl FnOnce() -> Result<()>) -> Result<()> {
    let Some(name) = std::env::var_os("TFS_CANCEL_EVENT") else {
        return start();
    };
    let event = Desktop::open(name.to_str().context("Неверное имя события отмены")?)?;
    transfer::monitored(event, start)
}

#[cfg(test)]
mod tests {
    use super::*;
    use transfer::Monitor;
    use windows_sys::Win32::System::Threading::{CreateEventW, SetEvent};

    #[test]
    fn desktop_only_observes_manual_reset_signal_and_reports_one_terminal_event() -> Result<()> {
        assert!(Desktop::open("Global\\TfsCancel-00000000000000000000000000000000").is_err());
        assert!(Desktop::open(r"Local\TfsCancel-1234").is_err());
        let unique = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)?
            .as_nanos();
        let name = format!(r"Local\TfsCancel-{unique:032x}");
        let wide: Vec<_> = name.encode_utf16().chain([0]).collect();
        // SAFETY: NUL-terminated unique name and default security attributes.
        let raw = unsafe { CreateEventW(std::ptr::null(), 1, 0, wide.as_ptr()) };
        assert!(!raw.is_null());
        // SAFETY: this test owns the newly created event.
        let owner = unsafe { OwnedHandle::from_raw_handle(raw) };
        let event = Desktop::open(&name)?;
        assert!(!event.cancelled());
        // SAFETY: the owner keeps the handle valid until the end of the test.
        assert_ne!(unsafe { SetEvent(owner.as_raw_handle()) }, 0);
        assert!(event.cancelled() && event.cancelled());
        let error = transfer::monitored(event, crate::checkpoint)
            .context("private path")
            .unwrap_err();
        let mut pipe = Pipe {
            input: io::empty(),
            output: Vec::new(),
        };
        pipe.error(error)?;
        let response: Value = serde_json::from_slice(&pipe.output)?;
        assert_eq!(
            response,
            json!({"ok":false,"cancelled":true,"error":"Передача отменена"})
        );
        assert!(transfer::check().is_ok());
        Ok(())
    }
}
