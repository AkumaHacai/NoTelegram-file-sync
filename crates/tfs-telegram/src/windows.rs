use std::ffi::{CStr, c_char};
use std::fs::{self, File, OpenOptions};
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use std::path::{Component, Path, PathBuf, Prefix};
use std::sync::{Mutex, MutexGuard, OnceLock};
use std::time::Duration;

use anyhow::{Context, Result, ensure};
use libloading::os::windows::Library;
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use windows_sys::Win32::Storage::FileSystem::{
    FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT,
    FILE_SHARE_READ,
};
use windows_sys::Win32::System::LibraryLoader::{
    LOAD_LIBRARY_SEARCH_APPLICATION_DIR, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR,
    LOAD_LIBRARY_SEARCH_SYSTEM32,
};
use zeroize::Zeroizing;

use super::protocol::{Client, Wire, kind};

pub(super) mod auth;

#[cfg(target_arch = "aarch64")]
const DLLS: [(&str, &str); 4] = [
    (
        "libcrypto-3-arm64.dll",
        "42f89ebfc7e18bf63604a002f13b1bb8184f198b97808f2c4f90b709f47f3423",
    ),
    (
        "libssl-3-arm64.dll",
        "f0c0a3f744e9eed76c042c21b0630aed1a7701bb886feb512e7a0714bf15e64d",
    ),
    (
        "libz.dll",
        "b1e4d98386ecb020cf4ba036f555be9a84ccd9b8ee2544cf17da461438f67d5a",
    ),
    (
        "tdjson.dll",
        "7314053b83d6d14f5c1272f8f19da5052edd39ea016aa4bd686e5e265b3c7737",
    ),
];

#[cfg(not(target_arch = "aarch64"))]
const DLLS: [(&str, &str); 4] = [
    (
        "tdjson.dll",
        "468a07d3d597f602d9fadf8233d7b95058320a018672f19b4b61e863bd3c9879",
    ),
    (
        "libcrypto-3-x64.dll",
        "4af95f1d619da2b541e8a4ad2a9536df7ecbb305d7c03d45757fa1994bdbe6cd",
    ),
    (
        "libssl-3-x64.dll",
        "950c90e9989068fbf471c474dffb2ce0dd9e2b49c5adbd6218430910c04abe43",
    ),
    (
        "libz.dll",
        "474a109ac4d001296e54b6a792d78f7b0aee11ec1b0cf5bed5411b15e6b4574b",
    ),
];

fn verified_bundle(path: &Path) -> Result<Vec<File>> {
    let dir = path.parent().context("неверный каталог TDLib")?;
    ensure!(
        path.file_name().is_some_and(|p| p == "tdjson.dll"),
        "ожидается tdjson.dll"
    );
    // Keep the directory and all four files pinned against writes and renames.
    let mut pinned = vec![
        OpenOptions::new()
            .read(true)
            .share_mode(FILE_SHARE_READ)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
            .open(dir)?,
    ];
    for entry in fs::read_dir(dir)? {
        let name = entry?.file_name();
        if Path::new(&name)
            .extension()
            .is_some_and(|ext| ext.eq_ignore_ascii_case("dll"))
        {
            ensure!(
                DLLS.iter().any(|(n, _)| name == *n),
                "посторонняя DLL в каталоге TDLib"
            );
        }
    }
    for (name, expected) in DLLS {
        let mut file = OpenOptions::new()
            .read(true)
            .share_mode(FILE_SHARE_READ)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
            .open(dir.join(name))?;
        let meta = file.metadata()?;
        ensure!(
            meta.is_file() && meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT == 0,
            "неверный файл TDLib"
        );
        let mut hash = Sha256::new();
        std::io::copy(&mut file, &mut hash)?;
        ensure!(
            format!("{:x}", hash.finalize()) == expected,
            "неверный SHA-256 файла {name}"
        );
        pinned.push(file);
    }
    Ok(pinned)
}

// td_receive serves all TDLib clients. Keep one receiver and never unload the DLL
// while TDLib may still own worker threads or thread-local state.
static SESSION: Mutex<()> = Mutex::new(());
static API: OnceLock<Api> = OnceLock::new();

struct Api {
    _library: Library,
    path: PathBuf,
    create: unsafe extern "C" fn() -> i32,
    send: unsafe extern "C" fn(i32, *const c_char),
    receive: unsafe extern "C" fn(f64) -> *const c_char,
    execute: unsafe extern "C" fn(*const c_char) -> *const c_char,
}

fn encode(request: &Value) -> Result<Zeroizing<Vec<u8>>> {
    let mut buf = Zeroizing::new(serde_json::to_vec(request)?);
    buf.push(0);
    Ok(buf)
}

impl Api {
    fn get() -> Result<&'static Self> {
        let path = PathBuf::from(std::env::var_os("TFS_TDJSON").context("задайте TFS_TDJSON")?);
        ensure!(
            path.is_absolute()
                && matches!(path.components().next(), Some(Component::Prefix(p))
                    if matches!(p.kind(), Prefix::Disk(_) | Prefix::VerbatimDisk(_)))
                && path
                    .file_name()
                    .is_some_and(|p| p.eq_ignore_ascii_case("tdjson.dll")),
            "TFS_TDJSON должен указывать на абсолютный путь к tdjson.dll"
        );
        let path = path.canonicalize()?;
        if let Some(api) = API.get() {
            ensure!(api.path == path, "для смены TDLib требуется перезапуск");
            return Ok(api);
        }
        let _pinned = verified_bundle(&path)?;
        // SAFETY: verified the pinned DLL bundle before loading.
        // Signatures match td_json_client.h. The Library lives as long as the symbols.
        let api = unsafe {
            let lib = Library::load_with_flags(
                &path,
                LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR
                    | LOAD_LIBRARY_SEARCH_APPLICATION_DIR
                    | LOAD_LIBRARY_SEARCH_SYSTEM32,
            )
            .context("не удалось загрузить TDLib и зависимости")?;
            Self {
                create: *lib.get(b"td_create_client_id\0")?,
                send: *lib.get(b"td_send\0")?,
                receive: *lib.get(b"td_receive\0")?,
                execute: *lib.get(b"td_execute\0")?,
                path,
                _library: lib,
            }
        };
        Ok(API.get_or_init(|| api))
    }

    fn execute(&self, request: Value) -> Result<Value> {
        let buf = encode(&request)?;
        // SAFETY: the request is NUL terminated. Parse the borrowed response
        // immediately, before the next synchronous TDLib call.
        let ptr = unsafe { (self.execute)(buf.as_ptr().cast()) };
        ensure!(!ptr.is_null(), "пустой ответ TDLib");
        // SAFETY: TDLib retains this C string until the next receive/execute.
        let raw = unsafe { CStr::from_ptr(ptr) };
        serde_json::from_slice(raw.to_bytes()).context("неверный ответ td_execute")
    }

    fn check(&self) -> Result<String> {
        for request in [
            json!({"@type":"setLogStream","log_stream":{"@type":"logStreamEmpty"}}),
            json!({"@type":"setLogVerbosityLevel","new_verbosity_level":0}),
        ] {
            ensure!(
                kind(&self.execute(request)?) == "ok",
                "не удалось отключить логи TDLib"
            );
        }
        let version = self.execute(json!({"@type":"getOption","name":"version"}))?;
        let commit = self.execute(json!({"@type":"getOption","name":"commit_hash"}))?;
        let version = version["value"].as_str().context("нет версии TDLib")?;
        let commit = commit["value"].as_str().context("нет ревизии TDLib")?;
        ensure!(
            matches!(
                (version, commit),
                ("1.8.71", "f10611ee1f03f91ddae8185483a1ccfd3d664668")
            ),
            "неподдерживаемая ревизия TDLib, проверьте docs/tdlib.md"
        );
        Ok(format!("TDLib {version} ({commit})"))
    }
}

struct Native {
    _guard: MutexGuard<'static, ()>,
    api: &'static Api,
    id: i32,
}

impl Wire for Native {
    fn send(&self, request: &Value) -> Result<()> {
        let buf = encode(request)?;
        // SAFETY: valid client ID and a NUL-terminated request for this call.
        unsafe { (self.api.send)(self.id, buf.as_ptr().cast()) };
        Ok(())
    }

    fn receive(&self, timeout: Duration) -> Result<Option<Value>> {
        // SAFETY: the process-wide receiver is exclusively held by _guard.
        let ptr = unsafe { (self.api.receive)(timeout.as_secs_f64()) };
        if ptr.is_null() {
            return Ok(None);
        }
        // SAFETY: TDLib retains this C string until the next receive/execute.
        let raw = unsafe { CStr::from_ptr(ptr) };
        let event: Value =
            serde_json::from_slice(raw.to_bytes()).context("неверное событие TDLib")?;
        Ok((event["@client_id"] == self.id).then_some(event))
    }
}

pub fn inspect() -> Result<String> {
    let _guard = SESSION.try_lock().ok().context("TDLib занята")?;
    Api::get()?.check()
}

#[test]
fn rejects_unknown_or_modified_dll_before_loading() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let path = dir.path().join("tdjson.dll");
    // ARM64 checks a dependency first. Every expected name must be present
    // so the test exercises the digest check regardless of iteration order.
    for (name, _) in DLLS {
        fs::write(dir.path().join(name), "invalid")?;
    }
    let error = verified_bundle(&path).unwrap_err().to_string();
    assert!(error.contains("SHA-256"), "{error}");
    fs::write(dir.path().join("extra.dll"), "unexpected")?;
    assert!(
        verified_bundle(&path)
            .unwrap_err()
            .to_string()
            .contains("посторонняя")
    );
    Ok(())
}

#[test]
#[ignore = "requires the pinned, verified TDLib Windows package"]
fn inspect_pinned_library() -> Result<()> {
    let version = inspect()?;
    assert_eq!(
        version,
        "TDLib 1.8.71 (f10611ee1f03f91ddae8185483a1ccfd3d664668)"
    );
    Ok(())
}

pub fn connect(
    profile: &Path,
    test_dc: bool,
    interactive: bool,
    ui: Option<&mut dyn crate::LoginUi>,
    proxy: Option<&crate::Proxy>,
) -> Result<(Client, PathBuf)> {
    let root = profile.join(if test_dc { "tdlib-test" } else { "tdlib-prod" });
    if !interactive {
        auth::require_session(&root)?;
    }
    let mut client = new_client()?;
    let (params, cache) = auth::parameters(profile, test_dc, interactive, None)?;
    if let Some(ui) = ui {
        auth::authorize_ui(&mut client, params, ui, proxy)?;
    } else {
        auth::authorize(&mut client, params, interactive)?;
    }
    Ok((client, cache))
}

pub(super) fn resume_desktop(
    profile: &Path,
    test_dc: bool,
    proxy: Option<&crate::Proxy>,
    downloads: Option<&Path>,
) -> Result<(Client, PathBuf)> {
    auth::require_session(&profile.join(if test_dc { "tdlib-test" } else { "tdlib-prod" }))?;
    let (params, cache) = auth::parameters(profile, test_dc, false, downloads)?;
    let mut client = new_client()?;
    auth::resume_desktop(&mut client, params, proxy)?;
    Ok((client, cache))
}

pub(super) fn new_client() -> Result<Client> {
    let guard = SESSION.try_lock().ok().context("TDLib занята")?;
    let api = Api::get()?;
    api.check()?;
    // SAFETY: symbols checked above, DLL is retained process-wide.
    let id = unsafe { (api.create)() };
    ensure!(id > 0, "ошибка создания клиента TDLib");
    Ok(Client::new(Native {
        _guard: guard,
        api,
        id,
    }))
}
