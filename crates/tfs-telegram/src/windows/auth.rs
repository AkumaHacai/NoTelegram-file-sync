use std::fs;
use std::io::{self, IsTerminal, Write};
use std::os::windows::fs::MetadataExt;
use std::path::{Path, PathBuf};
use std::ptr::{null, null_mut};
use std::time::{Duration, Instant};

use anyhow::{Context, Result, bail, ensure};
use base64::{Engine, engine::general_purpose::STANDARD};
use qrcode::{Color, QrCode, render::unicode::Dense1x2};
use serde_json::{Value, json};
use tempfile::NamedTempFile;
use windows_sys::Win32::{
    Foundation::LocalFree,
    Security::Cryptography::{
        CRYPT_INTEGER_BLOB, CRYPTPROTECT_UI_FORBIDDEN, CryptProtectData, CryptUnprotectData,
    },
};
use zeroize::{Zeroize, Zeroizing};

use super::{Client, kind};
use crate::{LoginUi, REQUEST, protocol::PasswordRejected, text};

fn dpapi(input: &mut [u8], protect: bool) -> Result<Zeroizing<Vec<u8>>> {
    let data = CRYPT_INTEGER_BLOB {
        cbData: input.len().try_into()?,
        pbData: input.as_mut_ptr(),
    };
    let mut output = CRYPT_INTEGER_BLOB::default();
    // SAFETY: the source slice is live, output points to a writable blob.
    // Current user scope only. Windows allocates the result with LocalAlloc.
    let ok = unsafe {
        if protect {
            CryptProtectData(
                &data,
                null(),
                null(),
                null(),
                null(),
                CRYPTPROTECT_UI_FORBIDDEN,
                &mut output,
            )
        } else {
            CryptUnprotectData(
                &data,
                null_mut(),
                null(),
                null(),
                null(),
                CRYPTPROTECT_UI_FORBIDDEN,
                &mut output,
            )
        }
    };
    if ok == 0 {
        return Err(io::Error::last_os_error()).context("ошибка DPAPI профиля TDLib");
    }
    ensure!(!output.pbData.is_null(), "пустой ответ DPAPI");
    // SAFETY: success guarantees cbData bytes. Copy once then erase and release.
    unsafe {
        let slice = std::slice::from_raw_parts_mut(output.pbData, output.cbData as usize);
        let owned = Zeroizing::new(slice.to_vec());
        slice.zeroize();
        LocalFree(output.pbData.cast());
        Ok(owned)
    }
}

fn require_directory(path: &Path) -> Result<()> {
    let meta = fs::symlink_metadata(path)?;
    ensure!(
        meta.is_dir() && meta.file_attributes() & 0x400 == 0,
        "небезопасный путь TDLib"
    );
    Ok(())
}

const LOGIN_REQUIRED: &str =
    "Нет активной сессии. Подключите Telegram заново или выполните telegram login.";

pub fn require_session(root: &Path) -> Result<()> {
    ensure!(
        root.join("db.dpapi").is_file()
            && root.join("db").is_dir()
            && root.join("cache").is_dir()
            && fs::read_dir(root.join("db"))?.next().transpose()?.is_some(),
        LOGIN_REQUIRED
    );
    Ok(())
}

fn directory(parent: &Path, name: &str, create: bool) -> Result<PathBuf> {
    let path = parent.join(name);
    if !path.try_exists()? {
        ensure!(create, LOGIN_REQUIRED);
        fs::create_dir(&path)?;
    }
    require_directory(&path)?;
    Ok(path)
}

fn key(root: &Path, create: bool) -> Result<Zeroizing<Vec<u8>>> {
    let path = root.join("db.dpapi");
    if path.try_exists()? {
        let md = fs::symlink_metadata(&path)?;
        ensure!(
            md.is_file() && md.file_attributes() & 0x400 == 0 && (1..=4096).contains(&md.len()),
            "повреждён ключ TDLib"
        );
        let plain = dpapi(&mut fs::read(&path)?, false)?;
        ensure!(plain.len() == 32, "неверный ключ TDLib");
        return Ok(plain);
    }
    ensure!(create, LOGIN_REQUIRED);
    ensure!(
        fs::read_dir(root)?.next().is_none(),
        "отсутствует ключ существующей базы TDLib"
    );
    let mut plain = Zeroizing::new(vec![0; 32]);
    getrandom::fill(&mut plain)?;
    let mut temp = NamedTempFile::new_in(root)?;
    temp.write_all(&dpapi(&mut plain, true)?)?;
    temp.as_file().sync_all()?;
    temp.persist_noclobber(path).map_err(|e| e.error)?;
    Ok(plain)
}

pub fn parameters(
    profile: &Path,
    test_dc: bool,
    create: bool,
    downloads: Option<&Path>,
) -> Result<(Value, PathBuf)> {
    let id = std::env::var("TFS_API_ID")
        .ok()
        .and_then(|v| v.parse::<i32>().ok())
        .filter(|&id| id > 0)
        .context("задайте TFS_API_ID")?;
    let hash = Zeroizing::new(
        std::env::var("TFS_API_HASH")
            .ok()
            .context("задайте TFS_API_HASH")?,
    );
    ensure!(
        hash.len() == 32 && hash.bytes().all(|b| b.is_ascii_hexdigit()),
        "проверьте TFS_API_HASH"
    );
    require_directory(profile)?;
    let root = directory(
        profile,
        if test_dc { "tdlib-test" } else { "tdlib-prod" },
        create,
    )?;
    let secret = key(&root, create)?;
    let db = directory(&root, "db", create)?;
    let cache = match downloads {
        Some(path) => {
            require_directory(path)?;
            let path = path.canonicalize()?;
            ensure!(
                !path.starts_with(&root) && path.is_dir() && fs::read_dir(&path)?.next().is_none(),
                "Выберите пустой временный каталог для загрузки"
            );
            path
        }
        None => directory(&root, "cache", create)?,
    };
    let params = json!({
        "@type":"setTdlibParameters", "use_test_dc":test_dc,
        "database_directory":text(&db)?, "files_directory":text(&cache)?,
        "database_encryption_key":STANDARD.encode(&*secret),
        "use_file_database":false, "use_chat_info_database":false,
        "use_message_database":false, "use_secret_chats":false,
        "api_id":id, "api_hash":hash.as_str(),
        "system_language_code":"ru", "device_model":"NoTFS",
        "system_version":"Windows", "application_version":env!("CARGO_PKG_VERSION")
    });
    Ok((params, cache.canonicalize()?))
}

fn qr_png(qr: &QrCode) -> Result<Zeroizing<Vec<u8>>> {
    const BORDER: usize = 4;
    const SCALE: usize = 8;
    let width = (qr.width() + 2 * BORDER) * SCALE;
    let mut image = Zeroizing::new(vec![255u8; width * width]);
    for y in 0..qr.width() {
        for x in 0..qr.width() {
            if qr[(x, y)] == Color::Dark {
                let top = (y + BORDER) * SCALE;
                let left = (x + BORDER) * SCALE;
                for row in top..top + SCALE {
                    let start = row * width + left;
                    image[start..start + SCALE].fill(0);
                }
            }
        }
    }
    let mut bytes = Zeroizing::new(Vec::new());
    let width = u32::try_from(width)?;
    let mut encoder = png::Encoder::new(&mut *bytes, width, width);
    encoder.set_color(png::ColorType::Grayscale);
    encoder.set_depth(png::BitDepth::Eight);
    let mut writer = encoder.write_header()?;
    writer.write_image_data(&image)?;
    writer.finish()?;
    Ok(bytes)
}

enum Prompts<'a> {
    Silent,
    Terminal,
    Window(&'a mut dyn LoginUi),
}

impl Prompts<'_> {
    fn show(&mut self, link: &str) -> Result<()> {
        ensure!(
            link.strip_prefix("tg://login?token=").is_some_and(|s| {
                (1..=512).contains(&s.len())
                    && s.bytes()
                        .all(|c| c.is_ascii_alphanumeric() || matches!(c, b'_' | b'-' | b'='))
            }),
            "Неверный формат QR-кода Telegram."
        );
        let qr = QrCode::new(link.as_bytes())?;
        match self {
            Self::Window(ui) => ui.show_qr(&qr_png(&qr)?),
            Self::Terminal => {
                ensure!(io::stderr().is_terminal(), "QR доступен только в терминале");
                let rendered = Zeroizing::new(
                    qr.render::<Dense1x2>()
                        .dark_color(Dense1x2::Light)
                        .light_color(Dense1x2::Dark)
                        .build(),
                );
                eprintln!(
                    "На телефоне откройте настройки Telegram. В разделе «Устройства» нажмите «Подключить устройство». Не показывайте QR-код другим.\n{}",
                    rendered.as_str()
                );
                Ok(())
            }
            Self::Silent => bail!(LOGIN_REQUIRED),
        }
    }

    fn password(&mut self, retry: bool) -> Result<Zeroizing<String>> {
        let password = match self {
            Self::Window(ui) => ui.password()?,
            Self::Terminal => {
                ensure!(
                    io::stderr().is_terminal() && io::stdin().is_terminal(),
                    "для 2FA требуется локальный терминал"
                );
                if retry {
                    eprintln!("Неверный облачный пароль. Попробуйте ещё раз.");
                }
                rpassword::prompt_password("Облачный пароль Telegram (2FA): ")?
            }
            Self::Silent => bail!(LOGIN_REQUIRED),
        };
        let password = Zeroizing::new(password);
        ensure!(!password.is_empty(), "Вход отменён. Пароль не введён.");
        Ok(password)
    }
}

pub fn authorize(client: &mut Client, params: Value, interactive: bool) -> Result<()> {
    let prompts = if interactive {
        Prompts::Terminal
    } else {
        Prompts::Silent
    };
    authenticate(client, params, prompts, None, false)
}

pub(super) fn authorize_ui(
    client: &mut Client,
    params: Value,
    ui: &mut dyn LoginUi,
    proxy: Option<&crate::Proxy>,
) -> Result<()> {
    authenticate(client, params, Prompts::Window(ui), proxy, true)
}

pub(super) fn resume_desktop(
    client: &mut Client,
    params: Value,
    proxy: Option<&crate::Proxy>,
) -> Result<()> {
    authenticate(client, params, Prompts::Silent, proxy, true)
}

fn authenticate(
    client: &mut Client,
    params: Value,
    mut prompts: Prompts<'_>,
    proxy: Option<&crate::Proxy>,
    desktop: bool,
) -> Result<()> {
    // Start the asynchronous update stream before consuming authorization states.
    client.call(json!({"@type":"getOption","name":"version"}), REQUEST)?;
    let mut params = Some(params);
    let end = Instant::now() + Duration::from_secs(300);
    let mut attempts = 0;
    loop {
        let mut state = client.authorization(end)?;
        let request = match kind(&state) {
            "authorizationStateWaitTdlibParameters" => {
                let parameters = params.take().context("повторная инициализация TDLib")?;
                if desktop {
                    client.desktop_parameters(parameters, proxy)?;
                    if matches!(&prompts, Prompts::Window(ui) if ui.verify_route()) {
                        client.verify_route()?;
                    }
                    continue;
                }
                parameters
            }
            "authorizationStateReady" => return Ok(()),
            _ if matches!(prompts, Prompts::Silent) => bail!(LOGIN_REQUIRED),
            "authorizationStateWaitPhoneNumber" => {
                ensure!(
                    !matches!(prompts, Prompts::Terminal)
                        || (io::stderr().is_terminal() && io::stdin().is_terminal()),
                    "для входа по QR требуется локальный терминал"
                );
                json!({"@type":"requestQrCodeAuthentication","other_user_ids":[]})
            }
            "authorizationStateWaitOtherDeviceConfirmation" => {
                let Value::String(link) = state["link"].take() else {
                    bail!("Telegram не вернул QR-код.");
                };
                prompts.show(&Zeroizing::new(link))?;
                continue;
            }
            "authorizationStateWaitPassword" => {
                loop {
                    ensure!(attempts < 3, "Неверный пароль. Повторите вход позже.");
                    let password = prompts.password(attempts > 0)?;
                    ensure!(
                        Instant::now() < end,
                        "Истекло время входа. Повторите подключение."
                    );
                    attempts += 1;
                    let request = json!({"@type":"checkAuthenticationPassword", "password":password.as_str()});
                    drop(password);
                    match client.call(request, REQUEST) {
                        Err(error) if error.is::<PasswordRejected>() && attempts < 3 => continue,
                        result => {
                            result?;
                            break;
                        }
                    }
                }
                continue;
            }
            "authorizationStateClosed"
            | "authorizationStateClosing"
            | "authorizationStateLoggingOut" => {
                bail!("Сессия Telegram закрыта. Подключитесь заново.")
            }
            _ => bail!("состояние входа TDLib не поддерживается. Доступны QR и 2FA"),
        };
        client.call(request, REQUEST)?;
    }
}

#[test]
fn dpapi_round_trip_and_corruption() -> Result<()> {
    let profile = tempfile::tempdir()?;
    let one = key(profile.path(), true)?;
    let two = key(profile.path(), false)?;
    assert!(*one == *two);
    fs::write(profile.path().join("db.dpapi"), b"broken")?;
    assert!(key(profile.path(), false).is_err());
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::protocol::Wire;
    use std::{cell::RefCell, collections::VecDeque, io::Cursor};

    struct Script(RefCell<VecDeque<Value>>);

    impl Wire for Script {
        fn send(&self, request: &Value) -> Result<()> {
            if kind(request) == "checkAuthenticationPassword" {
                assert_eq!(request["password"], "test-password");
            }
            Ok(())
        }

        fn receive(&self, _: Duration) -> Result<Option<Value>> {
            Ok(Some(
                self.0
                    .borrow_mut()
                    .pop_front()
                    .unwrap_or_else(|| state("Closed")),
            ))
        }
    }

    #[derive(Default)]
    struct Window {
        images: Vec<Vec<u8>>,
        attempts: usize,
        cancel: bool,
    }

    impl LoginUi for Window {
        fn show_qr(&mut self, png: &[u8]) -> Result<()> {
            ensure!(!self.cancel, "отменено");
            self.images.push(png.to_vec());
            Ok(())
        }

        fn password(&mut self) -> Result<String> {
            ensure!(!self.cancel, "отменено");
            self.attempts += 1;
            Ok("test-password".into())
        }
    }

    fn state(name: &str) -> Value {
        json!({"@type":"updateAuthorizationState", "authorization_state":{
            "@type":format!("authorizationState{name}")
        }})
    }

    fn qr(link: &str) -> Value {
        let mut event = state("WaitOtherDeviceConfirmation");
        event["authorization_state"]["link"] = json!(link);
        event
    }

    fn login(ui: &mut Window, events: Vec<Value>) -> Result<()> {
        let mut script = VecDeque::from([
            state("WaitTdlibParameters"),
            json!({"@type":"optionValueString","@extra":1,"value":"1.8.71"}),
            json!({"@type":"ok","@extra":2}),
            json!({"@type":"ok","@extra":3}),
            json!({"@type":"addedProxies","proxies":[],"@extra":4}),
            json!({"@type":"ok","@extra":5}),
        ]);
        script.extend(events.into_iter().map(|mut event| {
            if let Some(seq) = event["@extra"].as_u64() {
                event["@extra"] = json!(seq + 3);
            }
            event
        }));
        let mut client = Client::new(Script(RefCell::new(script)));
        authorize_ui(&mut client, json!({"@type":"setTdlibParameters"}), ui, None)
    }

    #[test]
    fn native_login_refreshes_and_renders_png_then_retries_password() -> Result<()> {
        let mut window = Window::default();
        let link = "tg://login?token=test-token_2";
        login(
            &mut window,
            vec![
                state("WaitPhoneNumber"),
                json!({"@type":"ok","@extra":3}),
                qr("tg://login?token=test-token_1"),
                qr(link),
                state("WaitPassword"),
                json!({"@type":"error","@extra":4,"code":400,"message":"PASSWORD_HASH_INVALID"}),
                state("Ready"),
                json!({"@type":"ok","@extra":5}),
            ],
        )?;
        assert_eq!(window.attempts, 2);
        assert_eq!(window.images.len(), 2);
        assert!(window.images[0] != window.images[1]);

        let mut reader = png::Decoder::new(Cursor::new(&window.images[1])).read_info()?;
        let mut pixels = vec![0; reader.output_buffer_size().unwrap()];
        let frame = reader.next_frame(&mut pixels)?;
        assert_eq!(frame.color_type, png::ColorType::Grayscale);
        let qr = QrCode::new(link)?;
        let width = frame.width as usize;
        assert_eq!(width, (qr.width() + 8) * 8);
        assert_eq!(frame.width, frame.height);
        for (i, &pixel) in pixels.iter().enumerate() {
            let x = i % width / 8;
            let y = i / width / 8;
            let inner = 4..qr.width() + 4;
            let dark =
                inner.contains(&x) && inner.contains(&y) && qr[(x - 4, y - 4)] == Color::Dark;
            assert_eq!(pixel, if dark { 0 } else { 255 });
        }
        Ok(())
    }

    #[test]
    fn login_stops_after_three_rejections_or_immediately_on_rate_limit() {
        let mut window = Window::default();
        let mut events = vec![state("WaitPassword")];
        events.extend((3..=5).map(
            |id| json!({"@type":"error","@extra":id,"code":400,"message":"PASSWORD_HASH_INVALID"}),
        ));
        let err = login(&mut window, events).unwrap_err();
        assert!(err.is::<PasswordRejected>());
        assert_eq!(window.attempts, 3);

        let mut window = Window::default();
        let err = login(
            &mut window,
            vec![
                state("WaitPassword"),
                json!({"@type":"error","@extra":3,"code":429,"message":"FLOOD_WAIT_20 secret"}),
            ],
        )
        .unwrap_err();
        assert_eq!(window.attempts, 1);
        assert!(!format!("{err:#}").contains("secret"));
    }

    #[test]
    fn ready_session_needs_no_prompts_and_window_can_cancel_each_prompt() -> Result<()> {
        let mut window = Window {
            cancel: true,
            ..Window::default()
        };
        login(&mut window, vec![state("Ready")])?;
        for event in [qr("tg://login?token=test-token"), state("WaitPassword")] {
            let err = login(&mut window, vec![event]).unwrap_err();
            assert_eq!(err.to_string(), "отменено");
        }
        Ok(())
    }

    #[test]
    fn native_login_rejects_bad_qr_and_handles_expired_session_without_prompts() {
        let mut window = Window::default();
        let err = login(&mut window, vec![qr("https://example.invalid/secret")]).unwrap_err();
        assert!(!format!("{err:#}").contains("secret"));
        let err = login(
            &mut window,
            vec![
                state("WaitPhoneNumber"),
                json!({"@type":"error","@extra":3,"code":401,"message":"SESSION_REVOKED"}),
            ],
        )
        .unwrap_err();
        assert!(err.to_string().contains("заново"));
        assert_eq!(window.attempts, 0);
        assert!(window.images.is_empty());
    }
}
