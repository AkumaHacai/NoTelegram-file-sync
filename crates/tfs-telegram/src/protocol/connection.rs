//! Telegram connections use TDLib's own proxy types. The desktop stores the user's
//! preference separately. A temporary TDLib entry belongs only to this client.
use super::{Client, kind, number};
use anyhow::{Context, Result, ensure};
use serde::Deserialize;
use serde_json::{Value, json};
use std::net::IpAddr;
use std::time::Duration;
#[cfg(any(windows, test))]
use std::time::Instant;
use zeroize::Zeroize;

const OWNER: &str = "NoTFS desktop connection";
const INVALID: &str = "Проверьте тип прокси, адрес, порт и данные доступа.";
const APPLY: &str = "Не удалось применить настройки подключения Telegram.";
#[cfg(any(windows, test))]
const UNAVAILABLE: &str = "Не удалось связаться с Telegram через прокси.";
const LOCAL: Duration = Duration::from_secs(5);

#[derive(Deserialize)]
#[serde(rename_all = "lowercase")]
enum Kind {
    Socks5,
    Http,
    Mtproto,
}

/// One validated route resolved by the desktop. Never put this value in logs or arguments.
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Proxy {
    kind: Kind,
    server: String,
    port: u16,
    #[serde(default)]
    username: String,
    #[serde(default)]
    password: String,
    #[serde(default)]
    secret: String,
}

impl Drop for Proxy {
    fn drop(&mut self) {
        self.username.zeroize();
        self.password.zeroize();
        self.secret.zeroize();
    }
}

fn host(server: &str) -> bool {
    server.parse::<IpAddr>().is_ok()
        || (server.len() <= 253
            && !server.bytes().all(|b| b.is_ascii_digit() || b == b'.')
            && server.split('.').all(|part| {
                (1..=63).contains(&part.len())
                    && !part.starts_with('-')
                    && !part.ends_with('-')
                    && part.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-')
            }))
}

impl Proxy {
    pub(crate) fn validate(&self) -> Result<()> {
        ensure!(host(&self.server) && self.port > 0, INVALID);
        match self.kind {
            Kind::Socks5 | Kind::Http => {
                let valid = |s: &str| s.len() <= 255 && !s.chars().any(char::is_control);
                ensure!(
                    valid(&self.username)
                        && valid(&self.password)
                        && self.secret.is_empty()
                        && (self.password.is_empty() || !self.username.is_empty()),
                    INVALID
                );
                if matches!(self.kind, Kind::Http) {
                    ensure!(!self.username.contains(':'), INVALID);
                }
            }
            Kind::Mtproto => {
                let s = &self.secret;
                ensure!(
                    self.username.is_empty()
                        && self.password.is_empty()
                        && s.bytes().all(|b| b.is_ascii_hexdigit())
                        && (s.len() == 32
                            || s.len() == 34 && s[..2].eq_ignore_ascii_case("dd")
                            || (36..=398).contains(&s.len())
                                && s.len().is_multiple_of(2)
                                && s[..2].eq_ignore_ascii_case("ee")),
                    INVALID
                );
            }
        }
        Ok(())
    }

    fn request(&self, mut message: Value) -> Result<Value> {
        self.validate()?;
        let mut route = json!({"@type":"proxy","server":self.server,"port":self.port});
        route["type"] = match self.kind {
            Kind::Http => {
                json!({"@type":"proxyTypeHttp","username":self.username,"password":self.password,"http_only":false})
            }
            Kind::Socks5 => {
                json!({"@type":"proxyTypeSocks5","username":self.username,"password":self.password})
            }
            Kind::Mtproto => json!({"@type":"proxyTypeMtproto","secret":self.secret}),
        };
        message["proxy"] = route;
        Ok(message)
    }

    fn matches_endpoint(&self, entry: &Value) -> bool {
        entry["server"]
            .as_str()
            .is_some_and(|s| s.eq_ignore_ascii_case(&self.server))
            && entry["port"] == self.port
    }

    /// Check Telegram's production transport without opening any local session,
    /// creating a profile or enrolling the proxy in TDLib.
    pub fn check(&self) -> Result<u64> {
        self.validate()?;
        #[cfg(windows)]
        {
            let mut client = crate::windows::new_client()?;
            client.check_proxy(self)
        }
        #[cfg(not(windows))]
        anyhow::bail!("адаптер TDLib поддерживает только Windows")
    }
}

pub(super) fn clear_proxy(message: &mut Value) {
    if let Some(fields) = message.get_mut("proxy").and_then(|p| p.get_mut("type")) {
        for name in ["username", "password", "secret"] {
            if let Some(Value::String(value)) = fields.get_mut(name) {
                value.zeroize();
            }
        }
    }
}

impl Client {
    pub(crate) fn verify_route(&mut self) -> Result<()> {
        // A successful HTTPS request to telegram.org does not prove that the
        // selected route can carry Telegram traffic. Keep this check bounded.
        let reply = self.call(json!({"@type":"testNetwork"}), Duration::from_secs(8))?;
        ensure!(kind(&reply) == "ok", APPLY);
        Ok(())
    }

    #[cfg(any(windows, test))]
    fn check_proxy(&mut self, proxy: &Proxy) -> Result<u64> {
        let request = proxy.request(json!({"@type":"testProxy","dc_id":2,"timeout":9.0}))?;
        let started = Instant::now();
        let reply = self
            .call(request, Duration::from_secs(12))
            .map_err(|_| anyhow::anyhow!(UNAVAILABLE))?;
        ensure!(kind(&reply) == "ok", UNAVAILABLE);
        Ok(started.elapsed().as_millis() as u64)
    }

    // setNetworkType is queued by TDLib until setTdlibParameters initializes the
    // connection manager. Send both before waiting, as responses can cross.
    #[cfg(any(windows, test))]
    pub(crate) fn desktop_parameters(
        &mut self,
        params: Value,
        proxy: Option<&Proxy>,
    ) -> Result<()> {
        self.logging_in = true;
        self.start(json!({"@type":"setNetworkType","type":{"@type":"networkTypeNone"}}))?;
        let network = self.seq;
        self.start(params)?;
        let parameters = self.seq;
        let end = Instant::now() + super::REQUEST;
        let (mut offline, mut initialized) = (false, false);
        while !offline || !initialized {
            let event = self.next(end)?;
            if event["@extra"] == network {
                ensure!(kind(&event) == "ok", APPLY);
                offline = true;
            } else if event["@extra"] == parameters {
                if kind(&event) == "error" {
                    return Err(super::error(&event, "Параметры Telegram"));
                }
                ensure!(kind(&event) == "ok", APPLY);
                initialized = true;
            }
        }
        self.select_route(proxy)
    }

    fn set_network(&mut self, state: &str) -> Result<()> {
        let result = self.call(
            json!({"@type":"setNetworkType","type":{"@type":state}}),
            LOCAL,
        )?;
        ensure!(kind(&result) == "ok", APPLY);
        Ok(())
    }

    fn clear_owned(&mut self, selected: Option<&Proxy>) -> Result<()> {
        let mut reply = self.call(json!({"@type":"getProxies"}), LOCAL)?;
        let entries = reply["proxies"].as_array_mut().context(APPLY)?;
        let mut owned = Vec::new();
        let mut foreign = false;
        for entry in entries {
            clear_proxy(entry);
            if entry["comment"] == OWNER {
                owned.push(number(entry, "id")?);
            } else if entry["is_enabled"] == true
                || selected.is_some_and(|p| p.matches_endpoint(&entry["proxy"]))
            {
                foreign = true;
            }
        }
        for id in owned {
            let removed = self.call(json!({"@type":"removeProxy","proxy_id":id}), LOCAL)?;
            ensure!(kind(&removed) == "ok", APPLY);
        }
        self.managed_proxy = false;
        ensure!(!foreign, APPLY);
        Ok(())
    }

    fn select_route(&mut self, selected: Option<&Proxy>) -> Result<()> {
        self.clear_owned(selected)?;
        if let Some(proxy) = selected {
            let request =
                proxy.request(json!({"@type":"addProxy","enable":true,"comment":OWNER}))?;
            let expected_type = kind(&request["proxy"]["type"]).to_owned();
            // If confirmation is lost, the profile may still contain this entry.
            self.managed_proxy = true;
            let mut entry = self.call(request, LOCAL).context(APPLY)?;
            clear_proxy(&mut entry);
            ensure!(
                kind(&entry) == "addedProxy"
                    && entry["is_enabled"] == true
                    && entry["comment"] == OWNER
                    && proxy.matches_endpoint(&entry["proxy"])
                    && kind(&entry["proxy"]["type"]) == expected_type
                    && number(&entry, "id")? > 0,
                APPLY
            );
        }
        self.set_network("networkTypeOther")
    }

    pub(crate) fn change_proxy(&mut self, proxy: Option<&Proxy>) -> Result<()> {
        if let Some(selected) = proxy {
            selected.validate()?;
        }
        self.set_network("networkTypeNone")?;
        self.select_route(proxy)
    }

    pub(super) fn release_proxy(&mut self) -> Result<()> {
        self.set_network("networkTypeNone")?;
        self.clear_owned(None)
    }
}

#[cfg(test)]
mod tests;
