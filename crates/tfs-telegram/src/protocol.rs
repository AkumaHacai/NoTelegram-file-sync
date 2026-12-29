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

// Only skip inaccessible individual items during discovery. Session failures,
// timeouts, rate limits and malformed responses must still stop the operation.
#[derive(Debug)]
pub(crate) enum Unavailable {
    Chat,
    ColdChat,
    Document,
    SenderFilter,
    Request {
        code: i64,
        operation: &'static str,
        reason: &'static str,
    },
}

impl std::fmt::Display for Unavailable {
    fn fmt(&self, out: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::Chat => {
                out.write_str("Чат недоступен для документов. Проверьте права и автоудаление")
            }
            Self::ColdChat => out.write_str("Telegram ещё не загрузил чат."),
            Self::Document => out.write_str("Документ недоступен в выбранном чате"),
            Self::SenderFilter => {
                out.write_str("Telegram отклонил фильтр отправителя (TDLib 400).")
            }
            Self::Request {
                code,
                operation,
                reason,
            } => write!(out, "{operation} (TDLib {code}). {reason}"),
        }
    }
}

impl std::error::Error for Unavailable {}

// Only static labels are allowed. The request can contain paths, account IDs,
// captions and search terms. The server error may echo any of them.
const SENDER_SEARCH: &str = "Не удалось найти свои сообщения";
const OPEN_CHAT: &str = "Не удалось проверить доступ к чату";
const OPEN_MESSAGE: &str = "Не удалось открыть сообщение";

/// A failed access check for a chat or topic is not a missing backup part.
/// Keep the original TDLib classification for callers that require a 404.
#[derive(Debug)]
pub struct MissingMessage;
impl std::fmt::Display for MissingMessage {
    fn fmt(&self, out: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        out.write_str("Сообщение недоступно. Обновите список.")
    }
}
impl std::error::Error for MissingMessage {}

fn operation(request: &Value) -> &'static str {
    match kind(request) {
        "searchChatMessages" if !request["sender_id"].is_null() => SENDER_SEARCH,
        "searchChatMessages" if request["query"] == "" => "Не удалось получить список документов",
        "searchChatMessages" if request["filter"].is_null() => "Не удалось проверить версии файла",
        "searchChatMessages" => "Не удалось выполнить поиск документов",
        "getChatHistory" | "getForumTopicHistory" => "Не удалось получить историю чата",
        "getForumTopics" | "getForumTopic" => {
            "Не удалось проверить тему. Обновите список тем и выберите её заново."
        }
        "getMessageProperties" | "deleteMessages" => {
            "Не удалось подтвердить удаление. Проверьте права и обновите список."
        }
        "getChat" | "getSupergroup" | "getBasicGroup" => OPEN_CHAT,
        "getMessage" => OPEN_MESSAGE,
        "downloadFile" => "Не удалось загрузить документ",
        _ => "Telegram отклонил запрос",
    }
}

fn reason(message: &str) -> &'static str {
    match message {
        "INPUT_FILTER_INVALID"
        | "Filtering by sender is unsupported with the specified filter"
        | "Non-empty query is unsupported with the specified filter" => {
            "Telegram не поддерживает выбранные фильтры."
        }
        "SEARCH_QUERY_EMPTY" => "Telegram требует непустой запрос.",
        "FROM_PEER_INVALID" | "Invalid message sender specified" => {
            "Telegram отклонил фильтр отправителя."
        }
        "CHANNEL_PRIVATE"
        | "CHANNEL_INVALID"
        | "CHAT_ADMIN_REQUIRED"
        | "CHAT_ID_INVALID"
        | "PEER_ID_INVALID"
        | "Chat not found"
        | "Can't access the chat" => "Проверьте доступ к чату и права администратора.",
        "MSG_ID_INVALID"
        | "MESSAGE_ID_INVALID"
        | "Invalid value of parameter from_message_id specified"
        | "Parameter from_message_id must be identifier of a chat message or 0" => {
            "Сообщение недоступно. Обновите список."
        }
        _ => "Обновите список и повторите попытку.",
    }
}

// Preserve the sanitized user-facing error while allowing the folder worker
// to distinguish a session-wide failure from an individual rejected file.
#[derive(Debug)]
pub struct SyncStop {
    message: String,
    pub transient: bool,
    pub throttled: bool,
    refused: bool,
}
impl std::fmt::Display for SyncStop {
    fn fmt(&self, out: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        out.write_str(&self.message)
    }
}
impl std::error::Error for SyncStop {}

#[derive(Debug)]
struct InvalidPart;

impl std::fmt::Display for InvalidPart {
    fn fmt(&self, out: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        out.write_str("Telegram отклонил загруженную часть файла. Повторите попытку.")
    }
}

fn send_error(event: &Value) -> anyhow::Error {
    let failure = error(event, "Не удалось отправить документ");
    if event["code"] == 400 && event["message"] == "FILE_PART_INVALID" {
        return failure.context(InvalidPart);
    }
    if matches!(event["code"].as_i64(), Some(400 | 403))
        && event["message"] == "CHAT_WRITE_FORBIDDEN"
    {
        return failure.context(SyncStop::write_forbidden());
    }
    let mut failure = failure;
    if let Some(stop) = failure.downcast_mut::<SyncStop>() {
        stop.refused = stop.throttled;
    }
    failure
}

impl SyncStop {
    pub fn write_forbidden() -> Self {
        Self {
            refused: true,
            ..Self::destination("Нет прав на отправку файлов в этот чат.")
        }
    }

    pub fn retry_after(seconds: u64) -> Self {
        Self {
            message: format!("TDLib отклонила отправку. Повторите через {seconds} с"),
            transient: false,
            throttled: true,
            refused: true,
        }
    }

    pub(crate) fn destination(message: &str) -> Self {
        Self {
            message: message.into(),
            transient: false,
            throttled: false,
            refused: false,
        }
    }
    /// History can temporarily lag a message that Telegram already confirmed.
    pub fn cold_chat() -> Self {
        Self {
            transient: true,
            ..Self::destination("Telegram ещё не загрузил чат.")
        }
    }

    pub fn timeout() -> Self {
        Self {
            message: "истекло время ожидания TDLib".into(),
            transient: true,
            throttled: false,
            refused: false,
        }
    }

    pub fn is_transient(error: &anyhow::Error) -> bool {
        error
            .downcast_ref::<Self>()
            .is_some_and(|stop| stop.transient)
    }

    /// Only inspect the result of the marked send itself. A limit on a later
    /// lookup or verification says nothing about whether publication succeeded.
    pub fn refused_submission(error: &anyhow::Error) -> bool {
        error.is::<InvalidPart>()
            || error
                .downcast_ref::<Self>()
                .is_some_and(|stop| stop.refused && !stop.transient)
    }
}

pub fn stops_sync(error: &anyhow::Error) -> bool {
    error.is::<super::transfer::Cancelled>()
        || error.is::<SyncStop>()
        || matches!(error.downcast_ref::<Unavailable>(), Some(Unavailable::Chat))
}

fn error(event: &Value, operation: &'static str) -> anyhow::Error {
    let err = sanitized_error(event, operation);
    let code = event["code"].as_i64().unwrap_or(0);
    if matches!(code, 401 | 403 | 420 | 429 | 500..=599)
        || matches!(
            event["message"].as_str(),
            Some(
                "SESSION_REVOKED"
                    | "SESSION_EXPIRED"
                    | "AUTH_KEY_UNREGISTERED"
                    | "AUTH_KEY_INVALID"
                    | "CHAT_ADMIN_REQUIRED"
                    | "CHANNEL_PRIVATE"
                    | "CHANNEL_INVALID"
                    | "CHAT_ID_INVALID"
                    | "PEER_ID_INVALID"
                    | "CHAT_WRITE_FORBIDDEN"
            )
        )
    {
        let message = err.to_string();
        return err.context(SyncStop {
            message,
            transient: matches!(code, 500..=599),
            throttled: matches!(code, 420 | 429),
            refused: false,
        });
    }
    if operation == OPEN_MESSAGE
        && matches!(
            err.downcast_ref::<Unavailable>(),
            Some(Unavailable::Request { .. })
        )
        && (code == 404
            || code == 400
                && matches!(
                    event["message"].as_str(),
                    Some("Message not found" | "MESSAGE_ID_INVALID" | "MSG_ID_INVALID")
                ))
    {
        return err.context(MissingMessage);
    }
    err
}

fn sanitized_error(event: &Value, operation: &'static str) -> anyhow::Error {
    // Whitelist known labels. Never forward a TDLib message, even on login failure.
    let code = event["code"].as_i64().unwrap_or(0);
    let message = event["message"].as_str().unwrap_or_default();
    match (code, message) {
        (429, message)
            if message.starts_with("Too Many Requests") || message.starts_with("FLOOD_WAIT") =>
        {
            anyhow::anyhow!("Telegram временно ограничил запросы. Подождите и повторите позже.")
        }
        (400 | 403, "TOPIC_CLOSED" | "TOPIC_HIDDEN") => {
            SyncStop::destination(crate::topics::CLOSED).into()
        }
        (400 | 403 | 404, "TOPIC_DELETED" | "TOPIC_ID_INVALID" | "MESSAGE_THREAD_INVALID") => {
            anyhow::Error::new(Unavailable::Chat)
                .context(SyncStop::destination(crate::topics::INVALID))
        }
        (400, "Chat not found") if operation == OPEN_CHAT => Unavailable::ColdChat.into(),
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
        (
            400,
            "INPUT_FILTER_INVALID"
            | "Filtering by sender is unsupported with the specified filter"
            | "SEARCH_QUERY_EMPTY"
            | "FROM_PEER_INVALID"
            | "Invalid message sender specified",
        ) if operation == SENDER_SEARCH => Unavailable::SenderFilter.into(),
        (400 | 403 | 404, _) => Unavailable::Request {
            code,
            operation,
            reason: reason(message),
        }
        .into(),
        _ => anyhow::anyhow!("ошибка TDLib {code}"),
    }
}

pub struct Client {
    wire: Option<Box<dyn Wire>>,
    seq: u64,
    auth: Option<Value>,
    closed: bool,
    disconnected: bool,
    managed_proxy: bool,
    pub(crate) logging_in: bool,
}

pub(crate) mod connection;
mod monitored;

impl Client {
    #[cfg(any(windows, test))]
    pub fn new(wire: impl Wire + 'static) -> Self {
        Self {
            wire: Some(Box::new(wire)),
            seq: 0,
            auth: None,
            closed: false,
            disconnected: false,
            managed_proxy: false,
            logging_in: false,
        }
    }

    fn poll(&mut self, end: Instant, interval: Duration) -> Result<Option<Value>> {
        if self.logging_in {
            crate::transfer::check()?;
        }
        ensure!(
            !self.closed,
            SyncStop {
                message: "сессия TDLib закрыта".into(),
                transient: false,
                throttled: false,
                refused: false,
            }
        );
        let left = end.saturating_duration_since(Instant::now());
        ensure!(!left.is_zero(), SyncStop::timeout());
        let mut reply = self
            .wire
            .as_ref()
            .context("TDLib закрыта")?
            .receive(left.min(interval))?;
        if let Some(event) = &mut reply {
            match kind(event) {
                "updateAuthorizationState" => {
                    let state = event["authorization_state"].take();
                    self.closed = kind(&state) == "authorizationStateClosed";
                    self.auth = Some(state);
                }
                "updateConnectionState" => {
                    self.disconnected = matches!(
                        kind(&event["state"]),
                        "connectionStateWaitingForNetwork"
                            | "connectionStateConnectingToProxy"
                            | "connectionStateConnecting"
                    );
                }
                _ => {}
            }
        }
        Ok(reply)
    }

    fn next(&mut self, end: Instant) -> Result<Value> {
        loop {
            if let Some(event) = self.poll(end, Duration::from_secs(1))? {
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
        ensure!(
            !self.closed,
            SyncStop {
                message: "сессия TDLib закрыта".into(),
                transient: false,
                throttled: false,
                refused: false,
            }
        );
        self.seq += 1;
        request["@extra"] = json!(self.seq);
        let result = self.wire.as_ref().context("TDLib закрыта")?.send(&request);
        connection::clear_proxy(&mut request);
        #[cfg(windows)]
        for field in ["password", "api_hash", "database_encryption_key"] {
            if let Some(Value::String(secret)) = request.get_mut(field) {
                zeroize::Zeroize::zeroize(secret);
            }
        }
        result
    }

    pub fn call(&mut self, request: Value, timeout: Duration) -> Result<Value> {
        let label = operation(&request);
        self.start(request)?;
        let end = Instant::now() + timeout;
        loop {
            let event = self.next(end)?;
            if event["@extra"] == self.seq {
                if kind(&event) == "error" {
                    return Err(error(&event, label));
                }
                return Ok(event);
            }
        }
    }

    pub fn send_document(&mut self, request: Value, chat: i64) -> Result<Value> {
        // A pre-uploaded file only needs the message acknowledgement. On
        // timeout the durable intent remains, so the caller can only look up.
        let uploaded =
            kind(&request["input_message_content"]["document"]["document"]) == "inputFileId";
        self.start(request)?;
        let mut pending = None;
        let mut early = Vec::new();
        let end = Instant::now() + if uploaded { REQUEST } else { TRANSFER };
        loop {
            let mut event = self.next(end)?;
            if event["@extra"] == self.seq {
                if kind(&event) == "error" {
                    return Err(send_error(&event));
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
                    bail!(SyncStop::retry_after(retry.ceil() as u64));
                }
                return Err(send_error(&event["error"]));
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
                return Err(error(&event, "Не удалось закрыть сессию"));
            }
        }
        Ok(())
    }

    pub fn logout(&mut self) -> Result<()> {
        self.shutdown("logOut", REQUEST)
    }

    pub(crate) fn parked(&self) -> bool {
        self.wire.is_none()
    }

    // Release the native receiver and database before changing files_directory.
    // A close preserves the authorization. Never use logOut for a cache change.
    pub(crate) fn park(&mut self) -> Result<()> {
        if !self.closed {
            self.logging_in = false;
            if self.managed_proxy {
                let _ = self.release_proxy();
            }
            self.shutdown("close", Duration::from_secs(15))?;
        }
        self.wire = None;
        Ok(())
    }
}

impl Drop for Client {
    fn drop(&mut self) {
        // A cancelled login still needs a live client to remove its temporary entry.
        self.logging_in = false;
        if !self.closed {
            if self.managed_proxy {
                let _ = self.release_proxy();
            }
            let _ = self.shutdown("close", Duration::from_secs(5));
        }
    }
}

#[cfg(test)]
mod sync_tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn missing_backup_message_requires_a_message_lookup_and_a_specific_rejection() {
        for (request, code, message, missing) in [
            ("getMessage", 404, "Not Found", true),
            ("getMessage", 400, "Message not found", true),
            ("getMessage", 400, "MESSAGE_ID_INVALID", true),
            ("getMessage", 400, "malformed call", false),
            ("getMessage", 403, "CHANNEL_PRIVATE", false),
            ("getMessage", 500, "timeout", false),
            ("getForumTopic", 404, "TOPIC_DELETED", false),
            ("getChat", 404, "Not Found", false),
        ] {
            let err = error(
                &json!({"code":code,"message":message}),
                operation(&json!({"@type":request})),
            );
            assert_eq!(err.is::<MissingMessage>(), missing, "{request} {message}");
            if missing {
                assert!(
                    matches!(err.downcast_ref::<Unavailable>(),Some(Unavailable::Request{code:c,..}) if *c==code)
                );
            }
        }
    }
    #[test]
    fn only_a_rejected_send_releases_the_journal() {
        for (code, message) in [
            (400, "CHAT_WRITE_FORBIDDEN"),
            (403, "CHAT_WRITE_FORBIDDEN"),
            (429, "FLOOD_WAIT_60"),
        ] {
            let event = json!({"code":code,"message":message});
            let send = send_error(&event);
            assert!(stops_sync(&send));
            assert!(SyncStop::refused_submission(&send));
            for method in ["getChat", "getMessage", "getForumTopic"] {
                let read = error(&event, operation(&json!({"@type":method})));
                assert!(!SyncStop::refused_submission(&read));
            }
        }
        assert!(!SyncStop::refused_submission(&SyncStop::timeout().into()));
    }

    #[test]
    fn scope_of_sync_errors_does_not_depend_on_translated_text() {
        for (code, message, fatal, transient) in [
            (400, "FILE_PART_INVALID", false, false),
            (400, "CHAT_ADMIN_REQUIRED", true, false),
            (401, "SESSION_REVOKED", true, false),
            (420, "FLOOD_WAIT_30", true, false),
            (429, "FLOOD_WAIT_60", true, false),
            (503, "unavailable", true, true),
        ] {
            let err = error(&json!({"code":code,"message":message}), "send");
            assert_eq!(stops_sync(&err), fatal);
            assert_eq!(
                err.downcast_ref::<SyncStop>().is_some_and(|s| s.throttled),
                matches!(code, 420 | 429)
            );
            assert_eq!(SyncStop::is_transient(&err.context("upload")), transient);
        }
    }
}
