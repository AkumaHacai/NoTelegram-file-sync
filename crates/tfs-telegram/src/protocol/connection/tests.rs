use super::*;
use crate::{protocol::Wire, transfer};
use std::cell::{Cell, RefCell};
use std::collections::VecDeque;
use std::rc::Rc;

fn route() -> Proxy {
    serde_json::from_value(json!({"kind":"socks5","server":"127.0.0.1","port":1080,
        "username":"demo","password":"fixture-password"}))
    .unwrap()
}

#[test]
fn rejects_ambiguous_hosts_and_invalid_credentials_without_echoing_them() {
    let mut p = route();
    for host in [
        "localhost",
        "proxy.example",
        "127.0.0.1",
        "::1",
        "2001:db8::1",
    ] {
        p.server = host.into();
        assert!(p.validate().is_ok());
    }
    for host in [
        "",
        "http://host",
        "u:p@host",
        "test:80",
        "127.1",
        "999.1.1.1",
        "-proxy",
        "name..invalid",
        "a ",
        "bad\nname",
        "a/b",
        "[::1]",
        &"a".repeat(64),
    ] {
        p.server = host.into();
        assert_eq!(p.validate().unwrap_err().to_string(), INVALID);
    }
    p.server = "proxy.example".into();
    p.port = 0;
    assert!(p.validate().is_err());
    p.port = 65535;
    p.username.clear();
    assert!(p.validate().is_err());
    p.username = "u:ser".into();
    p.kind = Kind::Http;
    assert!(p.validate().is_err());
    p.username = "test".into();
    for s in ["a\nb", &"ю".repeat(128)] {
        p.password = s.into();
        assert!(p.validate().is_err());
    }
    p.password.clear();
    p.secret = "hidden".into();
    assert!(p.validate().is_err());
    for bad in [
        json!({"kind":"system","server":"host","port":80}),
        json!({"kind":"http","server":"host","port":65536}),
        json!({"kind":"http","server":"host","port":80,"command":"bad"}),
    ] {
        assert!(serde_json::from_value::<Proxy>(bad).is_err());
    }
}

#[test]
fn wire_types_match_tdlib_and_secrets_are_scrubbed() -> Result<()> {
    let mut p = route();
    for (kind, name) in [
        (Kind::Socks5, "proxyTypeSocks5"),
        (Kind::Http, "proxyTypeHttp"),
    ] {
        p.kind = kind;
        let mut data = p.request(json!({}))?;
        let fields = &data["proxy"]["type"];
        assert_eq!(fields["@type"], name);
        assert_eq!(fields["password"], "fixture-password");
        if name == "proxyTypeHttp" {
            assert_eq!(fields["http_only"], false);
        }
        clear_proxy(&mut data);
        assert!(!data.to_string().contains("fixture-password"));
        assert!(!data.to_string().contains("demo"));
    }
    p.kind = Kind::Mtproto;
    p.secret = "ab".repeat(16);
    assert!(p.validate().is_err());
    p.password.clear();
    p.username.clear();
    for prefix in ["", "DD", "ee"] {
        p.secret = format!(
            "{}{}{}",
            prefix,
            "ab".repeat(16),
            if prefix == "ee" { "61" } else { "" }
        );
        let mut data = p.request(json!({}))?;
        assert_eq!(data["proxy"]["type"]["@type"], "proxyTypeMtproto");
        assert_eq!(data["proxy"]["type"]["secret"], p.secret);
        clear_proxy(&mut data);
        assert!(!data.to_string().contains(&p.secret));
    }
    for secret in [
        "ee".to_owned(),
        "gg".repeat(16),
        "aa".repeat(17),
        format!("ee{}", "cc".repeat(16)),
        format!("ee{}", "cc".repeat(199)),
    ] {
        p.secret = secret;
        assert!(p.validate().is_err());
    }
    Ok(())
}

#[derive(Default)]
struct State {
    sent: Vec<String>,
    proxies: Vec<Value>,
    replies: VecDeque<Value>,
    fail: &'static str,
    reverse: bool,
}

#[derive(Clone, Default)]
struct Script(Rc<RefCell<State>>);

impl Script {
    fn history(&self) -> Vec<String> {
        self.0.borrow().sent.clone()
    }
    fn client(&self) -> Client {
        Client::new(self.clone())
    }
}

impl Wire for Script {
    fn send(&self, req: &Value) -> Result<()> {
        let mut s = self.0.borrow_mut();
        let method = kind(req);
        s.sent.push(if method == "setNetworkType" {
            kind(&req["type"]).to_owned()
        } else {
            method.to_owned()
        });
        let mut reply = if method == "addProxy" && s.fail == "temporaryAdd" {
            json!({"@type":"error","code":503,"message":"fixture-password"})
        } else if method == s.fail {
            json!({"@type":"error","code":400,"message":"fixture-password"})
        } else {
            match method {
                "getProxies" => json!({"@type":"addedProxies","proxies":s.proxies}),
                "addProxy" => {
                    assert_eq!(req["enable"], true);
                    assert_eq!(req["comment"], OWNER);
                    let mut entry = json!({"@type":"addedProxy","id":9,"is_enabled":true,"comment":OWNER,"proxy":req["proxy"]});
                    if s.fail == "differentEndpoint" {
                        entry["proxy"]["port"] = json!(1234);
                    }
                    if s.fail == "differentProtocol" {
                        entry["proxy"]["type"]["@type"] = json!("proxyTypeHttp");
                    }
                    s.proxies.push(entry.clone());
                    entry
                }
                "removeProxy" => {
                    s.proxies.retain(|p| p["id"] != req["proxy_id"]);
                    json!({"@type":"ok"})
                }
                "close" => {
                    json!({"@type":"updateAuthorizationState","authorization_state":{"@type":"authorizationStateClosed"}})
                }
                "testProxy" => {
                    assert_eq!(req["dc_id"], 2);
                    assert_eq!(req["proxy"]["type"]["@type"], "proxyTypeSocks5");
                    assert!(req.get("api_hash").is_none());
                    json!({"@type":"ok"})
                }
                "setTdlibParameters" | "setNetworkType" | "testNetwork" => json!({"@type":"ok"}),
                _ => anyhow::bail!("unexpected request"),
            }
        };
        reply["@extra"] = req["@extra"].clone();
        if s.reverse && method == "setTdlibParameters" {
            s.replies.push_front(reply);
        } else {
            s.replies.push_back(reply);
        }
        Ok(())
    }

    fn receive(&self, _: Duration) -> Result<Option<Value>> {
        self.0
            .borrow_mut()
            .replies
            .pop_front()
            .map(Some)
            .context("missing scripted reply")
    }
}

#[test]
fn selected_route_needs_a_telegram_response() -> Result<()> {
    let sim = Script::default();
    let mut client = sim.client();
    client.verify_route()?;
    sim.0.borrow_mut().fail = "testNetwork";
    let error = client.verify_route().unwrap_err();
    assert!(!error.to_string().contains("fixture-password"));
    assert_eq!(sim.history(), ["testNetwork", "testNetwork"]);
    Ok(())
}

#[test]
fn probe_has_no_session_or_persistence_and_filters_errors() -> Result<()> {
    let sim = Script::default();
    let mut c = sim.client();
    c.check_proxy(&route())?;
    sim.0.borrow_mut().fail = "testProxy";
    assert_eq!(
        c.check_proxy(&route()).unwrap_err().to_string(),
        UNAVAILABLE
    );
    drop(c);
    assert_eq!(sim.history(), ["testProxy", "testProxy", "close"]);
    Ok(())
}

#[test]
fn desktop_starts_offline_applies_before_connect_and_cleans_only_its_entry() -> Result<()> {
    for reverse in [true, false] {
        let sim = Script::default();
        let other = json!({"id":4,"comment":"other app","is_enabled":false,"proxy":{"server":"host","port":8888}});
        sim.0.borrow_mut().proxies.push(other.clone());
        sim.0.borrow_mut().reverse = reverse;
        let mut c = sim.client();
        c.desktop_parameters(json!({"@type":"setTdlibParameters"}), Some(&route()))?;
        assert_eq!(
            sim.history(),
            [
                "networkTypeNone",
                "setTdlibParameters",
                "getProxies",
                "addProxy",
                "networkTypeOther"
            ]
        );
        assert_eq!(sim.0.borrow().proxies.len(), 2);
        if reverse {
            c.park()?;
            assert!(c.parked());
        }
        drop(c);
        assert_eq!(
            &sim.history()[5..],
            ["networkTypeNone", "getProxies", "removeProxy", "close"]
        );
        assert_eq!(sim.0.borrow().proxies, vec![other]);
    }
    Ok(())
}

#[test]
fn rejected_proxy_never_reenables_the_network() {
    for failure in [
        "setNetworkType",
        "setTdlibParameters",
        "addProxy",
        "getProxies",
        "differentEndpoint",
        "differentProtocol",
    ] {
        let sim = Script::default();
        sim.0.borrow_mut().fail = failure;
        let mut c = sim.client();
        let error = c
            .desktop_parameters(json!({"@type":"setTdlibParameters"}), Some(&route()))
            .unwrap_err();
        assert!(!error.to_string().contains("fixture-password"));
        drop(c);
        assert!(!sim.history().iter().any(|name| name == "networkTypeOther"));
    }
}

#[test]
fn user_proxies_are_not_overwritten_or_disabled() {
    for (enabled, host) in [(true, "other"), (false, "127.0.0.1")] {
        let sim = Script::default();
        let other = json!({"id":8,"comment":"external","is_enabled":enabled,"proxy":{"server":host,"port":1080}});
        sim.0.borrow_mut().proxies.push(other.clone());
        let mut c = sim.client();
        assert!(c.change_proxy(Some(&route())).is_err());
        drop(c);
        assert_eq!(sim.history(), ["networkTypeNone", "getProxies", "close"]);
        assert_eq!(sim.0.borrow().proxies, vec![other]);
    }
}

#[test]
fn switching_routes_removes_stale_entries_and_requires_explicit_direct() -> Result<()> {
    let sim = Script::default();
    sim.0
        .borrow_mut()
        .proxies
        .push(json!({"id":11,"comment":OWNER,"is_enabled":true}));
    let mut c = sim.client();
    c.change_proxy(Some(&route()))?;
    assert_eq!(
        sim.history(),
        [
            "networkTypeNone",
            "getProxies",
            "removeProxy",
            "addProxy",
            "networkTypeOther"
        ]
    );
    let mut invalid = route();
    invalid.port = 0;
    assert!(c.change_proxy(Some(&invalid)).is_err());
    assert_eq!(sim.history().len(), 5);
    c.change_proxy(None)?;
    drop(c);
    assert_eq!(
        &sim.history()[5..],
        [
            "networkTypeNone",
            "getProxies",
            "removeProxy",
            "networkTypeOther",
            "close"
        ]
    );
    assert!(sim.0.borrow().proxies.is_empty());
    Ok(())
}

#[test]
fn retry_after_route_failure_uses_only_the_new_selection() -> Result<()> {
    let sim = Script::default();
    let mut c = sim.client();
    let a = route();
    let b = serde_json::from_value(json!({"kind":"http","server":"127.0.0.1","port":3128}))?;
    c.change_proxy(Some(&a))?;
    assert_eq!(sim.0.borrow().proxies[0]["proxy"]["port"], 1080);
    sim.0.borrow_mut().fail = "temporaryAdd";
    let cause = c.change_proxy(Some(&a)).unwrap_err();
    assert!(crate::SyncStop::is_transient(&cause));
    assert!(!format!("{cause:#}").contains("fixture-password"));
    assert!(sim.0.borrow().proxies.is_empty());
    assert_eq!(
        &sim.history()[4..],
        ["networkTypeNone", "getProxies", "removeProxy", "addProxy"]
    );
    sim.0.borrow_mut().fail = "";
    for _ in 0..2 {
        c.change_proxy(Some(&b))?;
        let state = sim.0.borrow();
        assert_eq!(state.proxies.len(), 1);
        assert_eq!(state.proxies[0]["proxy"]["port"], 3128);
        assert_eq!(state.proxies[0]["proxy"]["type"]["@type"], "proxyTypeHttp");
        assert_eq!(state.sent.last().unwrap(), "networkTypeOther");
    }
    assert_eq!(
        sim.history()
            .iter()
            .filter(|item| *item == "networkTypeOther")
            .count(),
        3
    );
    Ok(())
}

#[test]
fn cancelling_a_login_allows_cleanup() -> Result<()> {
    struct Monitor(Rc<Cell<bool>>);
    impl transfer::Monitor for Monitor {
        fn cancelled(&self) -> bool {
            self.0.get()
        }
        fn progress(&self, _: u64, _: u64, _: bool) -> Result<()> {
            Ok(())
        }
    }
    let cancel = Rc::new(Cell::new(false));
    let sim = Script::default();
    transfer::monitored(Monitor(cancel.clone()), || -> Result<()> {
        let mut c = sim.client();
        c.desktop_parameters(json!({"@type":"setTdlibParameters"}), Some(&route()))?;
        cancel.set(true);
        assert!(
            c.next(Instant::now() + LOCAL)
                .unwrap_err()
                .is::<transfer::Cancelled>()
        );
        Ok(())
    })?;
    assert!(sim.0.borrow().proxies.is_empty());
    assert_eq!(
        &sim.history()[5..],
        ["networkTypeNone", "getProxies", "removeProxy", "close"]
    );
    Ok(())
}
