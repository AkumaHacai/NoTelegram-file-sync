//! TDLib fixes files_directory at initialization. Serialize cache changes with
//! the foreground command and always keep the login database in its profile.
#[cfg(any(windows, test))]
use super::{Client, REQUEST, kind, number, protocol};
use super::{Proxy, Session, transfer};
use anyhow::Result;
#[cfg(any(windows, test))]
use anyhow::ensure;
#[cfg(any(windows, test))]
use serde_json::json;
use std::path::{Path, PathBuf};

pub struct Desktop {
    session: Session,
    profile: PathBuf,
    test_dc: bool,
    route: Option<Proxy>,
}

impl Desktop {
    pub fn new(session: Session, profile: &Path, test_dc: bool, route: Option<Proxy>) -> Self {
        Self {
            session,
            profile: profile.into(),
            test_dc,
            route,
        }
    }

    pub fn change_proxy(&mut self, route: Option<Proxy>) -> Result<()> {
        if let Some(selected) = route.as_ref() {
            selected.validate()?;
        }
        self.finish_recovery()?;
        if self.session.client.parked() {
            // The previous proxy may be offline. Never require a connection
            // through that route before the user can switch to a working one.
            let previous = std::mem::replace(&mut self.route, route);
            if let Err(error) = self.reopen(None) {
                self.route = previous;
                return Err(error);
            }
        } else {
            self.session.change_proxy(route.as_ref())?;
            self.route = route;
        }
        Ok(())
    }

    /// Confirm the actual TDLib connection before committing an automatic choice.
    pub fn verify_route(&mut self) -> Result<()> {
        self.session.client.verify_route()
    }

    fn finish_recovery(&mut self) -> Result<()> {
        if self.session.recovery_cache.is_some() {
            self.session.client.park()?;
            self.session.recovery_cache = None;
        }
        Ok(())
    }

    // Re-open lazily so cancellation, unplugging a disk, or losing the network
    // cannot make a completed copy look like a failed transfer.
    pub fn session(&mut self) -> Result<&mut Session> {
        self.finish_recovery()?;
        if self.session.client.parked() {
            self.reopen(None)?;
        }
        Ok(&mut self.session)
    }

    pub fn with_recovery_cache<T>(
        &mut self,
        cache: &Path,
        run: impl FnOnce(&mut Session) -> Result<T>,
    ) -> Result<T> {
        transfer::check()?;
        self.session.client.park()?;
        self.session.recovery_cache = None;
        self.reopen(Some(cache))?;
        let result = run(&mut self.session);
        self.finish_recovery()?;
        result
    }

    fn reopen(&mut self, downloads: Option<&Path>) -> Result<()> {
        #[cfg(windows)]
        {
            let (client, cache) = crate::windows::resume_desktop(
                &self.profile,
                self.test_dc,
                self.route.as_ref(),
                downloads,
            )?;
            let expected = downloads.unwrap_or(&self.session.cache);
            ensure!(cache == expected, "Изменился каталог загрузки Telegram");
            self.attach(client, downloads.map(PathBuf::from))
        }
        #[cfg(not(windows))]
        {
            let _ = (&self.profile, self.test_dc, downloads);
            anyhow::bail!("адаптер TDLib поддерживает только Windows")
        }
    }

    #[cfg(any(windows, test))]
    pub(super) fn attach(&mut self, mut client: Client, cache: Option<PathBuf>) -> Result<()> {
        let me = client.call(json!({"@type":"getMe"}), REQUEST)?;
        ensure!(
            kind(&me) == "user" && number(&me, "id")? == self.session.user,
            "Изменился аккаунт Telegram. Повторите вход."
        );
        let chat = client.call(
            json!({"@type":"createPrivateChat","user_id":self.session.user,"force":false}),
            REQUEST,
        )?;
        ensure!(
            protocol::saved_id(&chat, self.session.user)? == self.session.saved,
            "Изменился аккаунт Telegram. Повторите вход."
        );
        // Chat information is intentionally not persisted by NoTFS. Warm up both
        // lists again before getChat revalidates the reader's membership.
        for list in ["chatListMain", "chatListArchive"] {
            let mut limit = 256;
            loop {
                transfer::check()?;
                let (_, next) = client.chat_page(list, limit)?;
                let Some(next) = next else {
                    break;
                };
                limit = next;
            }
        }
        client.logging_in = false;
        self.session.client = client;
        self.session.recovery_cache = cache;
        Ok(())
    }
}
