use std::time::{Duration, Instant};

use anyhow::{Context, Result, bail, ensure};
use serde_json::{Value, json};

use super::{REQUEST, TRANSFER};

pub trait Wire {
    fn send(&self, request: &Value) -> Result<()>;
    fn receive(&self, timeout: Duration) -> Result<Option<Value>>;
}

pub fn kind(value: &Value) -> &str {
    value["@type"].as_str().unwrap_or("")
}

pub fn number(event: &Value, field: &str) -> Result<i64> {
    event[field]
        .as_i64()
        .context("в ответе TDLib отсутствует число")
}

pub fn saved_id(chat: &Value, user: i64) -> Result<i64> {
    ensure!(
        kind(chat) == "chat"
            && kind(&chat["type"]) == "chatTypePrivate"
            && chat["type"]["user_id"] == user
            && chat["id"] == user
            && chat["message_auto_delete_time"] == 0,
        "требуется Избранное владельца без автоудаления"
    );
    Ok(user)
}

#[derive(Debug)]
pub(crate) struct PasswordRejected;

impl std::fmt::Display for PasswordRejected {
    fn fmt(&self, out: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        out.write_str("Неверный облачный пароль Telegram. Повторите вход.")
    }
}

impl std::error::Error for PasswordRejected {}

fn error(event: &Value) -> anyhow::Error {
    // Whitelist known labels. Never forward a TDLib message, even on login failure.
    let code = event["code"].as_i64().unwrap_or(0);
    let message = event["message"].as_str().unwrap_or_default();
    match (code, message) {
        (429, message)
            if message.starts_with("Too Many Requests") || message.starts_with("FLOOD_WAIT") =>
        {
            anyhow::anyhow!("Telegram временно ограничил запросы. Подождите и повторите позже.")
        }
        (400, "PASSWORD_HASH_INVALID") => PasswordRejected.into(),
        (400, "API_ID_INVALID" | "API_ID_PUBLISHED_FLOOD") => {
            anyhow::anyhow!("Telegram отклонил параметры приложения. Проверьте API ID и API Hash.")
        }
        (
            _,
            "AUTH_TOKEN_EXPIRED"
            | "AUTH_TOKEN_INVALID"
            | "AUTH_TOKEN_INVALID1"
            | "AUTH_TOKEN_ALREADY_ACCEPTED",
        ) => {
            anyhow::anyhow!("QR-код недействителен. Повторите вход с новым кодом.")
        }
        (
            _,
            "SESSION_REVOKED" | "SESSION_EXPIRED" | "AUTH_KEY_UNREGISTERED" | "AUTH_KEY_INVALID",
        ) => {
            anyhow::anyhow!("Сессия Telegram отозвана или истекла. Подключитесь заново.")
        }
        _ => anyhow::anyhow!("ошибка TDLib {code}"),
    }
}

pub struct Client {
    wire: Box<dyn Wire>,
    seq: u64,
    auth: Option<Value>,
    closed: bool,
}

impl Client {
    #[cfg(any(windows, test))]
    pub fn new(wire: impl Wire + 'static) -> Self {
        Self {
            wire: Box::new(wire),
            seq: 0,
            auth: None,
            closed: false,
        }
    }

    fn next(&mut self, end: Instant) -> Result<Value> {
        loop {
            ensure!(!self.closed, "сессия TDLib закрыта");
            let left = end.saturating_duration_since(Instant::now());
            ensure!(!left.is_zero(), "истекло время ожидания TDLib");
            if let Some(mut event) = self.wire.receive(left.min(Duration::from_secs(1)))? {
                if kind(&event) == "updateAuthorizationState" {
                    let state = event["authorization_state"].take();
                    self.closed = kind(&state) == "authorizationStateClosed";
                    self.auth = Some(state);
                }
                return Ok(event);
            }
        }
    }

    #[cfg(windows)]
    pub fn authorization(&mut self, end: Instant) -> Result<Value> {
        loop {
            if let Some(state) = self.auth.take() {
                return Ok(state);
            }
            self.next(end)?;
        }
    }

    fn start(&mut self, mut request: Value) -> Result<()> {
        ensure!(!self.closed, "сессия TDLib закрыта");
        self.seq += 1;
        request["@extra"] = json!(self.seq);
        let result = self.wire.send(&request);
        #[cfg(windows)]
        for field in ["password", "api_hash", "database_encryption_key"] {
            if let Some(Value::String(secret)) = request.get_mut(field) {
                zeroize::Zeroize::zeroize(secret);
            }
        }
        result
    }

    pub fn call(&mut self, request: Value, timeout: Duration) -> Result<Value> {
        self.start(request)?;
        let end = Instant::now() + timeout;
        loop {
            let event = self.next(end)?;
            if event["@extra"] == self.seq {
                if kind(&event) == "error" {
                    return Err(error(&event));
                }
                return Ok(event);
            }
        }
    }

    pub fn send_document(&mut self, request: Value, chat: i64) -> Result<Value> {
        self.start(request)?;
        let mut pending = None;
        let mut early = Vec::new();
        let end = Instant::now() + TRANSFER;
        loop {
            let mut event = self.next(end)?;
            if event["@extra"] == self.seq {
                if kind(&event) == "error" {
                    return Err(error(&event));
                }
                ensure!(
                    kind(&event) == "message" && event["chat_id"] == chat,
                    "неверный ответ отправки"
                );
                let id = number(&event, "id")?;
                pending = Some(id);
                let Some(queued) = early.drain(..).find(|e: &Value| e["old_message_id"] == id)
                else {
                    continue;
                };
                event = queued;
            }
            if kind(&event) == "updateDeleteMessages"
                && event["chat_id"] == chat
                && event["from_cache"] == false
                && pending.is_some_and(|id| {
                    event["message_ids"]
                        .as_array()
                        .is_some_and(|ids| ids.contains(&json!(id)))
                })
            {
                bail!("отправляемое сообщение удалено");
            }
            if !matches!(
                kind(&event),
                "updateMessageSendFailed" | "updateMessageSendSucceeded"
            ) || event["message"]["chat_id"] != chat
            {
                continue;
            }
            let Some(id) = pending else {
                ensure!(early.len() < 32, "слишком много событий отправки");
                early.push(event);
                continue;
            };
            if event["old_message_id"] != id {
                continue;
            }
            if kind(&event) == "updateMessageSendFailed" {
                let retry = event["message"]["sending_state"]["retry_after"]
                    .as_f64()
                    .unwrap_or(0.);
                if retry > 0. {
                    bail!(
                        "TDLib отклонила отправку. Повторите через {} с",
                        retry.ceil()
                    );
                }
                return Err(error(&event["error"]));
            }
            return Ok(event["message"].take());
        }
    }

    fn shutdown(&mut self, method: &str, timeout: Duration) -> Result<()> {
        self.start(json!({"@type":method}))?;
        let end = Instant::now() + timeout;
        while !self.closed {
            let event = self.next(end)?;
            if event["@extra"] == self.seq && kind(&event) == "error" {
                return Err(error(&event));
            }
        }
        Ok(())
    }

    pub fn logout(&mut self) -> Result<()> {
        self.shutdown("logOut", REQUEST)
    }
}

impl Drop for Client {
    fn drop(&mut self) {
        if !self.closed {
            let _ = self.shutdown("close", Duration::from_secs(5));
        }
    }
}
