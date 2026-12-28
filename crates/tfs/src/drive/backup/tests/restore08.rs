//! Restore-side regressions. None of these fixtures contacts TDLib or uses
//! the user's profile. The transport logs metadata separately from payloads.
use super::*;
use crate::drive::{Decision, Pipe};
use sha2::{Digest, Sha256};
use std::io::BufRead;
use std::process::{Command, Stdio};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Event {
    Envelope(bool),
    Catalog,
    Info(i64),
    Part(i64),
}

#[derive(Clone, Copy)]
enum Fault {
    Missing,
    Cancelled,
    Access,
    Timeout,
    Replaced,
    OtherTopic,
    WrongAuthor,
    Renamed,
    ChangedSize,
}

#[derive(Default)]
struct Remote {
    store: Store,
    log: Vec<Event>,
    fault: Option<(i64, usize, Fault)>,
    network_at: Option<&'static str>,
    fail_during: Option<i64>,
    corrupt: Option<i64>,
    kill_during: Option<i64>,
    swap_parent: Option<PathBuf>,
}

impl Remote {
    fn payloads(&self) -> Vec<i64> {
        self.log
            .iter()
            .filter_map(|e| {
                if let Event::Part(id) = e {
                    Some(*id)
                } else {
                    None
                }
            })
            .collect()
    }
}

impl Transport for Remote {
    fn submit(
        &mut self,
        _: &Upload<'_>,
        _: &mut dyn FnMut(blake3::Hash) -> Result<()>,
    ) -> Result<DriveFile> {
        panic!("no uploads during recovery")
    }
    fn fetch_wrapped(
        &mut self,
        saved: bool,
        name: &str,
        hint: Option<i64>,
        dest: &Path,
    ) -> Result<()> {
        self.log.push(Event::Envelope(saved));
        if self.network_at == Some("key") {
            anyhow::bail!(tfs_telegram::SyncStop::timeout());
        }
        self.store.fetch_wrapped(saved, name, hint, dest)
    }
    fn info(&mut self, id: i64) -> Result<DriveFile> {
        self.log.push(Event::Info(id));
        if let Some(dir) = self.swap_parent.take() {
            fs::rename(&dir, dir.with_extension("original"))?;
            fs::create_dir(&dir)?;
            fs::write(dir.join("user.txt"), b"keep")?;
        }
        let mut file = self.store.info(id)?;
        if let Some((wanted, occurrence, issue)) = self.fault
            && id == wanted
            && self.log.iter().filter(|e| **e == Event::Info(id)).count() == occurrence
        {
            match issue {
                Fault::Cancelled => anyhow::bail!(tfs_telegram::transfer::Cancelled),
                Fault::Missing => anyhow::bail!(tfs_telegram::MissingMessage),
                Fault::Access => {
                    let mut denial = tfs_telegram::SyncStop::timeout();
                    denial.transient = false;
                    anyhow::bail!(denial);
                }
                Fault::Timeout => anyhow::bail!(tfs_telegram::SyncStop::timeout()),
                Fault::Replaced => file.unique_id.push('x'),
                Fault::OtherTopic => file.chat_id -= 1,
                Fault::WrongAuthor => file.mine = false,
                Fault::Renamed => file.name.push('x'),
                Fault::ChangedSize => file.size += 1,
            }
        }
        Ok(file)
    }

    fn download(&mut self, file: &DriveFile, dest: &Path) -> Result<()> {
        if file.name.ends_with(".tfsbackup") {
            self.log.push(Event::Catalog);
            if self.network_at == Some("catalog") {
                anyhow::bail!(tfs_telegram::SyncStop::timeout());
            }
        } else {
            self.log.push(Event::Part(file.id));
            if self.fail_during == Some(file.id) || self.kill_during == Some(file.id) {
                let bytes = &self.store.files[file.id as usize - 1].1;
                fs::write(dest, &bytes[..bytes.len() / 2])?;
                if self.kill_during.is_some() {
                    wait_for_kill();
                }
                anyhow::bail!(tfs_telegram::SyncStop::timeout());
            }
        }
        self.store.download(file, dest)?;
        if self.corrupt == Some(file.id) {
            let mut payload = fs::read(dest)?;
            payload[10] ^= 1;
            fs::write(dest, payload)?;
        }
        Ok(())
    }
}

struct Sample {
    dir: tempfile::TempDir,
    key: key::Key,
    root: DriveFile,
    remote: Remote,
    dest: PathBuf,
    profile: PathBuf,
    original: PathBuf,
}

fn reader(profile: &Path) -> Job<'_> {
    Job {
        rules: sync::Rules::BACKUP,
        live_sqlite: false,
        pre_skipped: 0,
        profile,
        chat: -15,
        account: 42,
        limit: PREMIUM_LIMIT,
    }
}

fn check() -> RestoreRequest {
    RestoreRequest {
        step: RestoreStep::Check,
        decision: None,
    }
}

fn confirm(preview: &Value) -> RestoreRequest {
    RestoreRequest {
        step: RestoreStep::Confirm(preview["plan"].as_str().unwrap().into()),
        decision: None,
    }
}

fn reply(error: anyhow::Error) -> Value {
    let mut pipe = Pipe {
        input: std::io::empty(),
        output: Vec::new(),
    };
    pipe.error(error).unwrap();
    serde_json::from_slice(&pipe.output).unwrap()
}

impl Sample {
    fn new(saved: Option<bool>, large: bool) -> Result<Self> {
        let dir = tempdir()?;
        let source = dir.path().join("source");
        fs::create_dir_all(source.join("空/пусто"))?;
        fs::write(source.join("空/ноль.txt"), [])?;
        let original = source.join("тест-🚀.bin");
        let mut data = vec![0; if large { 2 * BLOCK_SIZE + 59 } else { 82 }];
        blake3::Hasher::new()
            .update(b"0.8 restore")
            .finalize_xof()
            .fill(&mut data);
        fs::write(&original, &data)?;
        let profile = dir.path().join("clean");
        fs::create_dir(&profile)?;
        let key = saved
            .map(cloud)
            .unwrap_or_else(|| key::Key::Local(dir.path().join("local.tfskey")));
        let writer_profile = dir.path().join("publisher");
        let writer = job(&writer_profile)?;
        let mut remote = Remote::default();
        let token = writer.preview(&source)?;
        let (created, root) = writer.create(
            &mut remote.store,
            &source,
            key.clone(),
            token["token"].as_str().unwrap(),
            &mut |_| Ok(()),
        )?;
        assert_eq!(created["parts"], if large { 3 } else { 1 });
        let dest = dir.path().join("out").join("restored");
        fs::create_dir(dest.parent().unwrap())?;
        fs::write(
            dest.parent().unwrap().join("untouched.txt"),
            b"already here",
        )?;
        Ok(Self {
            dir,
            key,
            root,
            remote,
            dest,
            profile,
            original,
        })
    }

    fn run(&mut self, request: impl Into<RestoreRequest>) -> Result<Value> {
        reader(&self.profile).restore(
            &mut self.remote,
            &self.root,
            self.key.clone(),
            &self.dest,
            request,
            &mut |_| Ok(()),
        )
    }

    fn no_result(&self) -> Result<()> {
        assert!(!self.dest.try_exists()?);
        assert_eq!(
            fs::read(self.dest.parent().unwrap().join("untouched.txt"))?,
            b"already here"
        );
        assert_eq!(fs::read_dir(self.dest.parent().unwrap())?.count(), 1);
        Ok(())
    }

    fn verify(&self, result: &Value) -> Result<()> {
        assert_eq!(result["status"], "restored");
        assert_eq!(result["files"], 2);
        assert_eq!(result["bytes"], self.original.metadata()?.len());
        assert_eq!(fs::read_dir(&self.dest)?.count(), 2);
        assert_eq!(fs::read_dir(self.dest.join("空"))?.count(), 2);
        assert_eq!(fs::read_dir(self.dest.join("空/пусто"))?.count(), 0);
        assert_eq!(fs::metadata(self.dest.join("空/ноль.txt"))?.len(), 0);
        assert_eq!(
            Sha256::digest(fs::read(&self.original)?),
            Sha256::digest(fs::read(self.dest.join("тест-🚀.bin"))?)
        );
        assert_eq!(
            fs::read(self.dest.parent().unwrap().join("untouched.txt"))?,
            b"already here"
        );
        Ok(())
    }
}

#[test]
fn check_probes_every_document_before_any_volume_for_all_key_locations() -> Result<()> {
    for mode in [None, Some(true), Some(false)] {
        let mut f = Sample::new(mode, true)?;
        let plan = f.run(check())?;
        let mut expected = Vec::new();
        if let Some(saved) = mode {
            expected.push(Event::Envelope(saved));
        }
        expected.extend([
            Event::Catalog,
            Event::Info(1),
            Event::Info(2),
            Event::Info(3),
        ]);
        assert_eq!(f.remote.log, expected);
        assert_eq!(plan["status"], "partsAvailable");
        assert_eq!(plan["parts"], 3);
        assert_eq!(plan["bytes"], 2 * BLOCK_SIZE + 59);
        let size = |i: usize| f.remote.store.files[i].0.size;
        let download = size(0) + size(1) + size(2);
        assert_eq!(plan["transferBytes"], download);
        assert_eq!(plan["temporaryBytes"], size(0) + 2 * size(1));
        assert_eq!(plan["space"]["ready"], true);
        let disks = plan["space"]["disks"].as_array().unwrap();
        assert_eq!(disks.len(), 1);
        assert_eq!(disks[0]["role"], "both");
        assert!(disks[0]["required"].as_u64().unwrap() >= download + 2 * BLOCK_SIZE as u64 + 59);
        assert_eq!(fs::read_dir(&f.profile)?.count(), 0);
        f.no_result()?;
        f.remote.log.clear();
        let result = f.run(confirm(&plan))?;
        assert_eq!(f.remote.log[..expected.len()], expected);
        assert_eq!(f.remote.payloads(), [1, 2, 3]);
        for id in 1..=3 {
            let i = f
                .remote
                .log
                .iter()
                .position(|e| *e == Event::Part(id))
                .unwrap();
            assert_eq!(f.remote.log[i - 1], Event::Info(id));
        }
        f.verify(&result)?;
        assert_eq!(fs::read_dir(&f.profile)?.count(), 0);
    }
    Ok(())
}

#[test]
fn cli_check_and_confirmation_are_distinct_and_fail_closed_on_malformed_requests() -> Result<()> {
    use crate::drive::Request;
    let mut command =
        json!({"op":"restorebackup","id":9,"key":"local.tfskey","dest":"folder","chat":-15});
    let parse = |value: &Value| serde_json::from_value::<Request>(value.clone());
    assert!(matches!(
        parse(&command)?,
        Request::RestoreBackup {
            step: RestoreStep::Restore,
            ..
        }
    ));
    command["step"] = json!("check");
    assert!(matches!(
        parse(&command)?,
        Request::RestoreBackup {
            step: RestoreStep::Check,
            ..
        }
    ));
    let token = "b".repeat(64);
    command["step"] = json!({"confirm":token});
    assert!(
        matches!(parse(&command)?,Request::RestoreBackup {step:RestoreStep::Confirm(t),..} if t==token)
    );
    for malformed in [
        json!("preview"),
        json!({"confirm":false}),
        json!({"confirm":token,"check":true}),
        Value::Null,
    ] {
        command["step"] = malformed;
        assert!(parse(&command).is_err());
    }
    Ok(())
}

#[test]
fn cancellation_after_last_part_reuses_all_data_and_verification_is_independent() -> Result<()> {
    let mut f = Sample::new(None, true)?;
    f.remote.fault = Some((1, 1, Fault::Cancelled));
    let response = reply(f.run(check()).unwrap_err());
    assert_eq!(response["cancelled"], true);
    assert_ne!(response["restoreFailure"], "access");
    f.remote.fault = None;
    let err = reader(&f.profile)
        .restore(
            &mut f.remote,
            &f.root,
            f.key.clone(),
            &f.dest,
            None,
            &mut |event| {
                if event["stage"] == "restore" && event["parts"] == 3 {
                    anyhow::bail!(tfs_telegram::transfer::Cancelled)
                }
                Ok(())
            },
        )
        .unwrap_err();
    let cancelled = reply(err);
    assert_eq!(cancelled["cancelled"], true);
    assert_eq!(cancelled["cleanupPending"], false);
    assert_eq!(cancelled["retained"]["parts"], 3);
    f.no_result()?;
    f.remote.log.clear();
    reader(&f.profile).verify(&mut f.remote, &f.root, f.key.clone(), &mut |e| {
        assert_eq!(e["stage"], "verify");
        Ok(())
    })?;
    assert_eq!(f.remote.payloads(), [1, 2, 3]);
    f.remote.log.clear();
    let plan = f.run(check())?;
    assert_eq!(plan["transferBytes"], 0);
    assert_eq!(plan["retained"]["parts"], 3);
    let result = f.run(confirm(&plan))?;
    f.verify(&result)?;
    assert!(f.remote.payloads().is_empty());
    assert_eq!(fs::read_dir(&f.profile)?.count(), 0);
    Ok(())
}

#[test]
fn existing_tree_created_during_transfer_wins_publication_race() -> Result<()> {
    let mut f = Sample::new(None, false)?;
    let collision = f.dest.clone();
    let result = reader(&f.profile).restore(
        &mut f.remote,
        &f.root,
        f.key.clone(),
        &f.dest,
        None,
        &mut |event| {
            if event["stage"] == "restore" && event["parts"] == 1 {
                fs::create_dir(&collision)?;
                fs::write(collision.join("user.txt"), b"newer")?;
            }
            Ok(())
        },
    );
    let report = reply(result.unwrap_err());
    assert_eq!(report["retained"]["parts"], 1);
    assert_eq!(fs::read_dir(&collision)?.count(), 1);
    assert_eq!(fs::read(collision.join("user.txt"))?, b"newer");
    f.dest.set_file_name("retry");
    f.remote.log.clear();
    let restored = f.run(None)?;
    assert!(f.remote.payloads().is_empty());
    f.verify(&restored)?;
    assert_eq!(fs::read(collision.join("user.txt"))?, b"newer");
    Ok(())
}

#[test]
fn part_removed_externally_after_last_use_is_not_pending_cleanup() -> Result<()> {
    let mut f = Sample::new(None, true)?;
    let profile = f.profile.clone();
    let mut removed = false;
    let result = reader(&f.profile).restore(
        &mut f.remote,
        &f.root,
        f.key.clone(),
        &f.dest,
        None,
        &mut |event| {
            if !removed && event["stage"] == "restore" && event["parts"] == 3 {
                for item in fs::read_dir(&profile)? {
                    let item = item?;
                    if item
                        .file_name()
                        .to_string_lossy()
                        .starts_with("restore-part-")
                    {
                        fs::remove_file(item.path())?;
                        removed = true;
                        break;
                    }
                }
            }
            Ok(())
        },
    )?;
    assert!(removed);
    f.verify(&result)?;
    // The folder is published and nothing is left to clean up.
    assert!(result.get("retained").is_none(), "{result}");
    Ok(())
}

#[test]
fn cache_is_bound_to_physical_parent_and_ignores_hard_linked_files() -> Result<()> {
    let mut f = Sample::new(None, true)?;
    f.remote.fail_during = Some(2);
    assert!(f.run(None).is_err());
    let original = f.dest.clone();
    let elsewhere = f.dir.path().join("elsewhere");
    fs::create_dir(&elsewhere)?;
    f.dest = elsewhere.join("restore");
    assert_eq!(f.run(check())?["retained"]["parts"], 0);
    f.dest = original;
    assert_eq!(f.run(check())?["retained"]["parts"], 1);
    let cached = fs::read_dir(&f.profile)?.next().unwrap()?.path();
    let link = f.dir.path().join("linked");
    fs::hard_link(&cached, &link)?;
    f.remote.fail_during = None;
    f.remote.log.clear();
    let preview = f.run(check())?;
    assert_eq!(preview["retained"]["parts"], 0);
    let result = f.run(confirm(&preview))?;
    assert_eq!(f.remote.payloads(), [1, 2, 3]);
    f.verify(&result)?;
    for path in [cached, link] {
        assert_eq!(fs::read(path)?, f.remote.store.files[0].1);
    }
    Ok(())
}

#[cfg(windows)]
#[test]
fn interruption_reports_a_blocked_stage_and_preserves_a_foreign_file() -> Result<()> {
    let mut f = Sample::new(None, false)?;
    let mut foreign = None;
    let error = reader(&f.profile)
        .restore(
            &mut f.remote,
            &f.root,
            f.key.clone(),
            &f.dest,
            None,
            &mut |event| {
                if event["stage"] == "restore" && event["parts"] == 1 {
                    let stage = fs::read_dir(f.dest.parent().unwrap())?
                        .filter_map(Result::ok)
                        .find(|e| e.file_name().to_string_lossy().starts_with(".tfs-restore-"))
                        .unwrap();
                    let path = stage.path().join("foreign.txt");
                    fs::write(&path, b"user data")?;
                    foreign = Some(path);
                    anyhow::bail!(tfs_telegram::transfer::Cancelled)
                }
                Ok(())
            },
        )
        .unwrap_err();
    let report = reply(error);
    assert_eq!(report["cleanupPending"], true);
    assert_eq!(report["retained"]["parts"], 1);
    assert!(!f.dest.exists());
    let path = foreign.unwrap();
    assert!(Restore::recover_pending(&f.profile).is_err());
    assert_eq!(fs::read(&path)?, b"user data");
    fs::rename(&path, f.dir.path().join("taken-back.txt"))?;
    Restore::recover_pending(&f.profile)?;
    assert!(!Restore::cleanup_pending(&f.profile)?);
    f.no_result()?;
    f.remote.log.clear();
    let result = f.run(None)?;
    assert!(f.remote.payloads().is_empty());
    f.verify(&result)
}

#[test]
fn empty_snapshot_and_protected_empty_directory_do_not_report_false_success() -> Result<()> {
    let mut f = Sample::new(None, false)?;
    // Older v1 catalogs allowed an empty restricted directory.
    let key::Key::Local(path) = &f.key else {
        unreachable!()
    };
    let codec = BackupCodec::open(path)?;
    let mut c: Catalog = serde_json::from_slice(&codec.open_catalog(&f.remote.store.files[1].1)?)?;
    c.version = 1;
    c.entries.retain(|e| e.size == 0);
    c.entries.push(Entry {
        path: "gcloud".into(),
        directory: true,
        size: 0,
        blocks: vec![],
    });
    c.parts.clear();
    let bytes = codec.seal_catalog(&serde_json::to_vec(&c)?)?;
    f.root.size = bytes.len() as u64;
    f.remote.store.files[1] = (f.root.clone(), bytes);
    let p = f.run(check())?;
    assert_eq!(p["parts"], 0);
    assert_eq!(p["transferBytes"], 0);
    assert_eq!(p["temporaryBytes"], 0);
    let mut request = confirm(&p);
    request.decision = Some(Decision {
        token: p["token"].as_str().unwrap().into(),
        allow: false,
    });
    let result = f.run(request)?;
    assert_eq!(result["status"], "restoredWithSkips");
    assert_eq!(result["declinedPaths"], json!(["gcloud"]));
    assert_eq!(result["files"], 1);
    assert_eq!(result["bytes"], 0);
    assert!(!f.dest.join("gcloud").exists());
    assert!(f.dest.join("空/пусто").is_dir());
    assert!(f.dest.join("空/ноль.txt").is_file());
    assert!(f.remote.payloads().is_empty());
    Ok(())
}

#[test]
fn invalid_hash_in_authenticated_catalog_is_rejected_before_fetching_payloads() -> Result<()> {
    let mut f = Sample::new(None, false)?;
    let key::Key::Local(path) = &f.key else {
        unreachable!()
    };
    let codec = BackupCodec::open(path)?;
    let mut c: Catalog = serde_json::from_slice(&codec.open_catalog(&f.remote.store.files[1].1)?)?;
    let block = c
        .entries
        .iter_mut()
        .flat_map(|e| e.blocks.iter_mut())
        .next()
        .unwrap();
    block.hash = "x".repeat(64);
    let bytes = codec.seal_catalog(&serde_json::to_vec(&c)?)?;
    f.root.size = bytes.len() as u64;
    f.remote.store.files[1] = (f.root.clone(), bytes);
    assert!(f.run(check()).is_err());
    assert!(f.remote.payloads().is_empty());
    f.no_result()
}

#[test]
fn incorrect_credentials_unavailable_key_and_foreign_accounts_never_fetch_payloads() -> Result<()> {
    for location in [None, Some(true), Some(false)] {
        let mut f = Sample::new(location, false)?;
        let correct = f.key.clone();
        if let key::Key::Cloud {
            ref mut password, ..
        } = f.key
        {
            password.push('x');
        } else {
            let path = f.dir.path().join("other.tfskey");
            BackupCodec::create(&path)?;
            f.key = key::Key::Local(path);
        }
        assert!(f.run(check()).is_err());
        assert!(f.remote.payloads().is_empty());
        f.key = correct;
        let mut other = reader(&f.profile);
        other.account += 1;
        assert!(
            other
                .restore(
                    &mut f.remote,
                    &f.root,
                    f.key.clone(),
                    &f.dest,
                    check(),
                    &mut |_| Ok(())
                )
                .is_err()
        );
        other.account -= 1;
        other.chat -= 1;
        assert!(
            other
                .restore(
                    &mut f.remote,
                    &f.root,
                    f.key.clone(),
                    &f.dest,
                    check(),
                    &mut |_| Ok(())
                )
                .is_err()
        );
        if let Some(saved) = location {
            f.remote.store.files[1].0.mine = false;
            f.remote.log.clear();
            assert!(f.run(check()).is_err());
            assert_eq!(f.remote.log, [Event::Envelope(saved)]);
        }
        f.no_result()?;
        assert!(f.remote.payloads().is_empty());
        assert_eq!(fs::read_dir(&f.profile)?.count(), 0);
    }
    Ok(())
}

#[test]
fn unavailable_last_volume_preserves_reason_before_first_download() -> Result<()> {
    let mut f = Sample::new(Some(true), true)?;
    for (fault, reason) in [
        (Fault::Missing, "missing"),
        (Fault::Timeout, "network"),
        (Fault::Access, "access"),
        (Fault::Replaced, "changed"),
        (Fault::OtherTopic, "changed"),
        (Fault::WrongAuthor, "changed"),
        (Fault::Renamed, "changed"),
        (Fault::ChangedSize, "changed"),
    ] {
        f.remote.log.clear();
        f.remote.fault = Some((3, 1, fault));
        let error = reply(f.run(None).unwrap_err());
        assert_eq!(error["restoreFailure"], reason);
        assert_eq!(error["part"], 3);
        assert_eq!(error["transient"], reason == "network");
        assert_eq!(f.remote.log.last(), Some(&Event::Info(3)));
        assert!(f.remote.payloads().is_empty());
        f.no_result()?;
    }
    f.remote.fault = None;
    let result = f.run(None)?;
    f.verify(&result)
}

#[test]
fn failed_preflight_after_resume_reports_only_revalidated_parts() -> Result<()> {
    let mut f = Sample::new(None, true)?;
    f.remote.fail_during = Some(2);
    assert!(f.run(None).is_err());
    f.remote.fail_during = None;
    let plan = f.run(check())?;
    assert_eq!(plan["retained"]["parts"], 1);
    for (fault, reason) in [(Fault::Timeout, "network"), (Fault::Missing, "missing")] {
        f.remote.log.clear();
        f.remote.fault = Some((2, 1, fault));
        let err = reply(f.run(confirm(&plan)).unwrap_err());
        assert_eq!(err["restoreFailure"], reason);
        assert_eq!(err["status"], "interrupted");
        assert_eq!(err["retry"], "sameBackupAndParent");
        assert_eq!(err["retained"], plan["retained"]);
        assert!(f.remote.payloads().is_empty());
        f.no_result()?;
    }
    f.remote.log.clear();
    f.remote.fault = None;
    let result = f.run(confirm(&plan))?;
    assert_eq!(f.remote.payloads(), [2, 3]);
    f.verify(&result)
}

#[cfg(windows)]
#[test]
fn a_busy_ciphertext_is_not_classified_as_corrupt_or_redownloaded() -> Result<()> {
    use std::os::windows::fs::OpenOptionsExt;
    let mut f = Sample::new(None, true)?;
    f.remote.fail_during = Some(2);
    assert!(f.run(None).is_err());
    f.remote.fail_during = None;
    f.remote.log.clear();
    let part = fs::read_dir(&f.profile)?.next().unwrap()?.path();
    let held = fs::OpenOptions::new()
        .write(true)
        .share_mode(0)
        .open(&part)?;
    let busy = f.run(check()).unwrap_err();
    assert_eq!(busy.to_string(), "Файл занят другой программой");
    assert!(f.remote.payloads().is_empty() && part.is_file());
    drop(held);
    let lock = File::open(&part)?;
    lock.try_lock()?;
    let busy = f.run(check()).unwrap_err();
    assert_eq!(busy.to_string(), "Файл занят другой программой");
    assert!(f.remote.payloads().is_empty() && part.is_file());
    drop(lock);
    let plan = f.run(check())?;
    assert_eq!(plan["retained"]["parts"], 1);
    let result = f.run(confirm(&plan))?;
    assert_eq!(f.remote.payloads(), [2, 3]);
    f.verify(&result)
}

#[test]
fn startup_expires_only_inactive_receipts_and_resume_renews_verified_parts() -> Result<()> {
    use crate::drive::cleanup_profile;
    use std::time::{Duration, SystemTime};
    let mut f = Sample::new(None, true)?;
    let mut interrupt = |parent: &str| -> Result<PathBuf> {
        let before = fs::read_dir(&f.profile)?
            .map(|entry| entry.map(|e| e.path()))
            .collect::<std::io::Result<Vec<_>>>()?;
        f.dest = f.dir.path().join(parent).join("restored");
        fs::create_dir(f.dest.parent().unwrap())?;
        fs::write(
            f.dest.parent().unwrap().join("untouched.txt"),
            b"already here",
        )?;
        f.remote.fail_during = Some(2);
        assert_eq!(reply(f.run(None).unwrap_err())["retained"]["parts"], 1);
        fs::read_dir(&f.profile)?
            .flatten()
            .map(|e| e.path())
            .find(|path| !before.contains(path))
            .context("missing receipt")
    };
    let old = interrupt("old")?;
    let recent = interrupt("recent")?;
    let linked = interrupt("linked")?;
    let locked = interrupt("locked")?;
    let changed = interrupt("replaced")?;
    let renewed = interrupt("renewed")?;
    let other = f.dir.path().join("another-link");
    fs::hard_link(&linked, &other)?;
    // Keep the original under another name so its ID cannot be reused.
    fs::rename(&changed, f.dir.path().join("original"))?;
    fs::write(&changed, b"unrelated file")?;
    let lookalike = f.profile.join("restore-part-backup-0-invalid.part");
    fs::write(&lookalike, b"keep")?;
    let now = SystemTime::now();
    let day = Duration::from_secs(86_400);
    let age = |path: &Path, days| -> Result<()> {
        File::options()
            .write(true)
            .open(path)?
            .set_modified(now - day * days)?;
        Ok(())
    };
    for path in [&old, &linked, &locked, &changed, &lookalike] {
        age(path, 7)?;
    }
    age(&recent, 6)?;
    age(&renewed, 6)?;
    let lock = File::open(&locked)?;
    lock.try_lock()?;
    f.remote.fail_during = None;
    let plan = f.run(check())?;
    assert_eq!(plan["retained"]["parts"], 1);
    assert!(!cleanup_profile(&f.profile));
    assert!(!old.try_exists()?);
    assert!(fs::metadata(&renewed)?.modified()? >= now - Duration::from_secs(1));
    for path in [
        &recent, &renewed, &linked, &other, &changed, &locked, &lookalike,
    ] {
        assert!(path.is_file(), "{path:?}");
    }
    assert_eq!(fs::read(&changed)?, b"unrelated file");
    assert_eq!(fs::read(&lookalike)?, b"keep");
    drop(lock);
    assert!(!cleanup_profile(&f.profile));
    assert!(!locked.try_exists()?);
    f.remote.log.clear();
    let result = f.run(confirm(&plan))?;
    assert_eq!(f.remote.payloads(), [2, 3]);
    assert!(!renewed.try_exists()?);
    f.verify(&result)
}

#[test]
fn changes_between_check_confirmation_and_download_do_not_publish() -> Result<()> {
    let mut f = Sample::new(None, true)?;
    let plan = f.run(check())?;
    f.remote.log.clear();
    f.remote.fault = Some((3, 1, Fault::Replaced));
    let err = reply(f.run(confirm(&plan)).unwrap_err());
    assert_eq!(err["restoreFailure"], "changed");
    assert!(f.remote.payloads().is_empty());
    f.remote.log.clear();
    f.remote.fault = Some((1, 2, Fault::Replaced));
    let err = reply(f.run(confirm(&plan)).unwrap_err());
    assert_eq!(err["restoreFailure"], "changed");
    assert!(f.remote.payloads().is_empty());
    f.no_result()?;
    f.remote.fault = None;
    f.remote.corrupt = Some(2);
    let corrupt = reply(f.run(confirm(&plan)).unwrap_err());
    assert_eq!(corrupt["status"], "interrupted");
    assert_eq!(corrupt["part"], 2);
    assert_eq!(corrupt["restoreFailure"], "corrupt");
    assert_eq!(corrupt["retained"]["parts"], 1);
    assert_eq!(f.remote.payloads(), [1, 2]);
    f.no_result()?;
    f.remote.corrupt = None;
    f.remote.log.clear();
    assert!(f.run(confirm(&plan)).is_err(), "stale transfer plan");
    assert!(f.remote.payloads().is_empty());
    let fresh = f.run(check())?;
    assert_eq!(fresh["retained"]["parts"], 1);
    let result = f.run(confirm(&fresh))?;
    assert_eq!(f.remote.payloads(), [2, 3]);
    f.verify(&result)
}

#[test]
fn parent_substitution_existing_dest_and_confirmation_for_another_path_stop_before_transfer()
-> Result<()> {
    let mut f = Sample::new(None, false)?;
    let plan = f.run(check())?;
    let old = f.dest.clone();
    f.dest.set_file_name("new-leaf");
    assert!(f.run(confirm(&plan)).is_err());
    f.dest = old;
    fs::create_dir(&f.dest)?;
    fs::write(f.dest.join("user.txt"), b"newer")?;
    assert!(f.run(confirm(&plan)).is_err());
    assert_eq!(fs::read(f.dest.join("user.txt"))?, b"newer");
    let parent = f.dest.parent().unwrap().to_path_buf();
    fs::rename(&parent, parent.with_extension("before"))?;
    fs::create_dir(&parent)?;
    assert!(f.run(confirm(&plan)).is_err());
    f.remote.swap_parent = Some(parent.clone());
    assert!(f.run(None).is_err());
    assert!(f.remote.payloads().is_empty());
    assert!(!f.dest.exists());
    assert_eq!(fs::read(parent.join("user.txt"))?, b"keep");
    assert_eq!(
        fs::read(parent.with_extension("before").join("restored/user.txt"))?,
        b"newer"
    );
    Ok(())
}

#[test]
fn interrupted_encrypted_parts_revalidate_before_reuse_and_never_store_a_password() -> Result<()> {
    let mut f = Sample::new(Some(false), true)?;
    f.remote.fail_during = Some(3);
    let err = reply(f.run(None).unwrap_err());
    assert_eq!(err["status"], "interrupted");
    assert_eq!(err["retry"], "sameBackupAndParent");
    assert_eq!(err["restoreFailure"], "network");
    assert_eq!(err["retained"]["parts"], 2);
    assert_eq!(
        err["retained"]["bytes"],
        f.remote.store.files[0].0.size + f.remote.store.files[1].0.size
    );
    f.no_result()?;
    let mut saved = fs::read_dir(&f.profile)?
        .map(|e| e.map(|e| e.path()))
        .collect::<std::io::Result<Vec<_>>>()?;
    saved.sort();
    assert_eq!(saved.len(), 2);
    for (i, path) in saved.iter().enumerate() {
        assert!(
            path.file_name()
                .unwrap()
                .to_string_lossy()
                .starts_with("restore-part-")
        );
        assert_eq!(
            fs::read(path)?,
            f.remote.store.files[i].1,
            "only authenticated ciphertext may persist"
        );
    }
    f.remote.fail_during = None;
    f.remote.log.clear();
    f.dest.set_file_name("TFS-Restore-another-random-suffix");
    let good = f.run(check())?;
    assert_eq!(good["retained"]["parts"], 2);
    assert_eq!(good["transferBytes"], f.remote.store.files[2].0.size);
    let mut data = fs::read(&saved[0])?;
    data[1] ^= 0x20;
    fs::write(&saved[0], &data)?;
    assert!(f.run(confirm(&good)).is_err());
    let next = f.run(check())?;
    assert_eq!(next["retained"]["parts"], 1);
    assert_eq!(
        next["transferBytes"],
        f.remote.store.files[0].0.size + f.remote.store.files[2].0.size
    );
    assert!(f.remote.payloads().is_empty());
    assert_eq!(
        fs::read(&saved[0])?,
        data,
        "preview never writes to the cache"
    );
    let result = f.run(confirm(&next))?;
    assert_eq!(f.remote.payloads(), [1, 3]);
    assert_eq!(result["reused"]["parts"], 1);
    f.verify(&result)?;
    assert_eq!(fs::read_dir(&f.profile)?.count(), 0);
    Ok(())
}

#[test]
fn replaced_local_file_and_changed_catalog_can_never_claim_previous_progress() -> Result<()> {
    let mut f = Sample::new(None, true)?;
    f.remote.fail_during = Some(2);
    assert!(f.run(None).is_err());
    let interrupted = f.run(check())?;
    let original = fs::read_dir(&f.profile)?.next().unwrap()?.path();
    f.remote.log.clear();
    let key::Key::Local(path) = &f.key else {
        unreachable!()
    };
    let codec = BackupCodec::open(path)?;
    let bytes = f.remote.store.files.last().unwrap().1.clone();
    let mut catalog: Catalog = serde_json::from_slice(&codec.open_catalog(&bytes)?)?;
    catalog.version = if catalog.version == 1 { 2 } else { 1 };
    let other = codec.seal_catalog(&serde_json::to_vec(&catalog)?)?;
    assert_eq!(bytes.len(), other.len());
    f.remote.store.files.last_mut().unwrap().1 = other;
    assert!(f.run(confirm(&interrupted)).is_err());
    assert_eq!(f.run(check())?["retained"]["parts"], 0);
    f.remote.store.files.last_mut().unwrap().1 = bytes;
    let mut other = reader(&f.profile);
    other.account += 1;
    assert!(
        other
            .restore(
                &mut f.remote,
                &f.root,
                f.key.clone(),
                &f.dest,
                check(),
                &mut |_| Ok(())
            )
            .is_err()
    );
    assert_eq!(f.run(check())?["retained"]["parts"], 1);
    fs::rename(&original, f.dir.path().join("moved"))?;
    fs::write(&original, b"belongs to user")?;
    assert_eq!(f.run(check())?["retained"]["parts"], 0);
    assert!(f.remote.payloads().is_empty());
    f.remote.fail_during = None;
    let result = f.run(None)?;
    assert_eq!(f.remote.payloads(), [1, 2, 3]);
    f.verify(&result)?;
    assert_eq!(fs::read(&original)?, b"belongs to user");
    Ok(())
}

#[test]
fn restricted_paths_stay_pending_until_an_explicit_bound_decision() -> Result<()> {
    let mut f = Sample::new(None, false)?;
    let directory = f.original.parent().unwrap();
    fs::write(directory.join("setup.ps1"), b"fixture only")?;
    let profile = f.dir.path().join("publisher");
    let writer = reader(&profile);
    let token = writer.preview(directory)?;
    let mut store = Store::default();
    let key = key::Key::Local(f.dir.path().join("restricted.tfskey"));
    let (_, root) = writer.create(
        &mut store,
        directory,
        key.clone(),
        token["token"].as_str().unwrap(),
        &mut |_| Ok(()),
    )?;
    f.remote.store = store;
    f.root = root;
    f.key = key;
    let preview = f.run(check())?;
    assert_eq!(preview["restricted"], json!(["setup.ps1"]));
    let prompted = f.run(confirm(&preview))?;
    assert_eq!(prompted["token"], preview["token"]);
    f.no_result()?;
    let mut request = confirm(&preview);
    request.decision = Some(Decision {
        token: "f".repeat(64),
        allow: true,
    });
    assert!(f.run(request).is_err());
    assert!(f.remote.payloads().is_empty());
    let mut request = confirm(&preview);
    request.decision = Some(Decision {
        token: preview["token"].as_str().unwrap().into(),
        allow: false,
    });
    let result = f.run(request)?;
    assert_eq!(result["status"], "restoredWithSkips");
    assert_eq!(result["declinedPaths"], json!(["setup.ps1"]));
    assert_eq!(result["declined"], 1);
    assert_eq!(result["files"], 2);
    assert_eq!(result["bytes"], 82);
    assert!(!f.dest.join("setup.ps1").exists());
    Ok(())
}

#[cfg(windows)]
#[test]
fn long_profile_keeps_verified_volumes_across_restart() -> Result<()> {
    let mut f = Sample::new(None, true)?;
    f.profile = f.dir.path().join("профиль".repeat(18));
    fs::create_dir(&f.profile)?;
    f.remote.fail_during = Some(2);
    let error = reply(f.run(None).unwrap_err());
    assert_eq!(error["retained"]["parts"], 1, "{error}");
    let part = fs::read_dir(&f.profile)?.next().unwrap()?.path();
    assert!(part.to_string_lossy().encode_utf16().count() > 260);
    f.remote.fail_during = None;
    f.remote.log.clear();
    let plan = f.run(check())?;
    assert_eq!(plan["retained"]["parts"], 1);
    let result = f.run(confirm(&plan))?;
    assert_eq!(f.remote.payloads(), [2, 3]);
    f.verify(&result)?;
    assert_eq!(fs::read_dir(&f.profile)?.count(), 0);
    Ok(())
}

const CHILD: &str = "NOTFS_TEST_ENCRYPTED_RESTORE_CHILD";
const BETWEEN: &str = "NOTFS_TEST_ENCRYPTED_RESTORE_BETWEEN";

fn wait_for_kill() -> ! {
    println!("encrypted-restore-ready");
    std::io::stdout().flush().unwrap();
    std::thread::sleep(std::time::Duration::from_secs(30));
    panic!("expected parent to stop the child");
}

fn child(root: &Path) -> Result<()> {
    // The test transport reads a real, independent snapshot out of a private
    // test directory. No state is shared by the child and parent processes.
    let mut files = fs::read_dir(root.join("documents"))?
        .map(|entry| entry.map(|e| e.path()))
        .collect::<std::io::Result<Vec<_>>>()?;
    files.sort();
    let mut remote = Remote::default();
    for path in files {
        let data = fs::read(&path)?;
        let file = DriveFile {
            id: remote.store.files.len() as i64 + 1,
            chat_id: -15,
            mine: true,
            caption: String::new(),
            name: path.file_name().unwrap().to_str().unwrap().to_owned(),
            size: data.len() as u64,
            date: 1,
            unique_id: blake3::hash(&data).to_string(),
        };
        remote.store.files.push((file, data));
    }
    let catalog = remote.store.files.last().unwrap().0.clone();
    assert!(catalog.name.ends_with(".tfsbackup"));
    let between = std::env::var_os(BETWEEN).is_some();
    if !between {
        remote.kill_during = Some(2);
    }
    reader(&root.join("clean")).restore(
        &mut remote,
        &catalog,
        key::Key::Local(root.join("local.tfskey")),
        &root.join("out/first"),
        None,
        &mut |event| {
            if between && event["stage"] == "restore" && event["parts"] == 1 {
                wait_for_kill();
            }
            Ok(())
        },
    )?;
    anyhow::bail!("missed interruption point")
}

#[test]
fn process_death_between_and_inside_volumes_reuses_only_verified_ciphertext() -> Result<()> {
    if let Some(root) = std::env::var_os(CHILD) {
        return child(Path::new(&root));
    }
    for between in [false, true] {
        let mut f = Sample::new(None, true)?;
        let documents = f.dir.path().join("documents");
        fs::create_dir(&documents)?;
        for (file, data) in &f.remote.store.files {
            fs::write(documents.join(&file.name), data)?;
        }
        let mut command = Command::new(std::env::current_exe()?);
        command.args(["--exact","drive::backup::tests::restore08::process_death_between_and_inside_volumes_reuses_only_verified_ciphertext","--nocapture"])
            .env(CHILD,f.dir.path()).env_remove(BETWEEN).stdout(Stdio::piped());
        if between {
            command.env(BETWEEN, "1");
        }
        let mut process = command.spawn()?;
        let ready = BufReader::new(process.stdout.take().unwrap())
            .lines()
            .map_while(Result::ok)
            .any(|s| s.contains("encrypted-restore-ready"));
        if ready {
            process.kill()?;
        }
        let status = process.wait()?;
        assert!(
            ready && !status.success(),
            "fixture did not reach checkpoint"
        );
        assert!(!f.dest.with_file_name("first").exists());
        // Exactly the order used while opening an exclusive desktop session.
        sync::cleanup_staging(&f.profile)?;
        Restore::recover_pending(&f.profile)?;
        #[cfg(windows)]
        f.no_result()?;
        let plan = f.run(check())?;
        assert_eq!(plan["retained"]["parts"], 1);
        assert!(f.remote.payloads().is_empty());
        let result = f.run(confirm(&plan))?;
        f.verify(&result)?;
        assert_eq!(f.remote.payloads(), [2, 3]);
        assert_eq!(fs::read_dir(&f.profile)?.count(), 0);
    }
    Ok(())
}

#[test]
fn metadata_disconnects_are_not_key_or_catalog_corruption() -> Result<()> {
    for mode in ["catalog", "key"] {
        let mut f = Sample::new((mode == "key").then_some(true), true)?;
        f.remote.fail_during = Some(2);
        assert!(f.run(None).is_err());
        f.remote.fail_during = None;
        let plan = f.run(check())?;
        assert_eq!(plan["retained"]["parts"], 1);
        f.remote.log.clear();
        f.remote.network_at = Some(mode);
        for request in [check(), confirm(&plan)] {
            let response = reply(f.run(request).unwrap_err());
            assert_eq!(response["transient"], true);
            assert_eq!(response["restoreStage"], mode);
            assert_eq!(response["restoreFailure"], "network");
            assert!(response.get("retained").is_none());
            assert_eq!(
                response["error"],
                "Telegram не ответил. Проверьте сеть и прокси."
            );
            assert!(f.remote.payloads().is_empty());
            f.no_result()?;
        }
        f.remote.network_at = None;
        let result = f.run(confirm(&plan))?;
        assert_eq!(f.remote.payloads(), [2, 3]);
        f.verify(&result)?;
    }
    Ok(())
}

#[test]
fn every_failed_download_reports_its_own_part_and_actual_cache_progress() -> Result<()> {
    for number in 1..=3 {
        let mut f = Sample::new(None, true)?;
        let plan = f.run(check())?;
        f.remote.fail_during = Some(number);
        let response = reply(f.run(confirm(&plan)).unwrap_err());
        assert_eq!(response["restoreFailure"], "network");
        assert_eq!(response["restoreStage"], "part");
        assert_eq!(response["part"], number);
        assert_eq!(response["retained"]["parts"], number - 1);
        f.no_result()?;
        f.remote.fail_during = None;
        f.remote.log.clear();
        let plan = f.run(check())?;
        let result = f.run(confirm(&plan))?;
        assert_eq!(f.remote.payloads(), (number..=3).collect::<Vec<_>>());
        f.verify(&result)?;
    }
    Ok(())
}

#[test]
fn one_unreadable_cached_volume_is_refetched_only_after_confirmation() -> Result<()> {
    use crate::drive::backup::restore::TEST_CACHE_READ;
    let mut f = Sample::new(None, true)?;
    f.remote.fail_during = Some(3);
    assert!(f.run(None).is_err());
    f.remote.fail_during = None;
    f.remote.log.clear();
    let good = f.run(check())?;
    assert_eq!(good["retained"]["parts"], 2);
    let fail = |attempts| {
        TEST_CACHE_READ.with(|state| state.set((0, attempts, std::io::ErrorKind::Other)))
    };
    fail(1);
    let retry = f.run(check())?;
    assert_eq!(retry["retained"]["parts"], 2);
    assert!(retry.get("cacheReadPart").is_none());
    fail(2);
    assert!(
        f.run(confirm(&good)).is_err(),
        "recalculate space and obtain new confirmation"
    );
    fail(2);
    let plan = f.run(check())?;
    assert_eq!(plan["retained"]["parts"], 1);
    assert_eq!(plan["cacheReadPart"], 1);
    assert_eq!(
        plan["transferBytes"],
        f.remote.store.files[0].0.size + f.remote.store.files[2].0.size
    );
    assert_eq!(fs::read_dir(&f.profile)?.count(), 2);
    assert!(f.remote.payloads().is_empty());
    f.no_result()?;
    // A failed replacement must not delete the unreadable receipt or its neighbour.
    f.remote.fail_during = Some(1);
    fail(2);
    assert!(f.run(confirm(&plan)).is_err());
    assert_eq!(fs::read_dir(&f.profile)?.count(), 2);
    f.no_result()?;
    f.remote.fail_during = None;
    f.remote.log.clear();
    fail(2);
    let result = f.run(confirm(&plan))?;
    f.verify(&result)?;
    assert_eq!(f.remote.payloads(), [1, 3]);
    assert_eq!(fs::read_dir(&f.profile)?.count(), 0);
    Ok(())
}

#[test]
fn permissions_and_locks_never_discard_a_volume() -> Result<()> {
    use crate::drive::backup::restore::TEST_CACHE_READ;
    use std::io::ErrorKind;
    let mut f = Sample::new(None, true)?;
    f.remote.fail_during = Some(2);
    assert!(f.run(None).is_err());
    f.remote.fail_during = None;
    f.remote.log.clear();
    for kind in [ErrorKind::PermissionDenied, ErrorKind::WouldBlock] {
        TEST_CACHE_READ.with(|state| state.set((0, 1, kind)));
        let failure = reply(f.run(check()).unwrap_err());
        assert_ne!(
            failure["error"],
            "Локальные части копии изменились. Повторите проверку."
        );
        assert_eq!(fs::read_dir(&f.profile)?.count(), 1);
        assert!(f.remote.payloads().is_empty());
    }
    let plan = f.run(check())?;
    assert_eq!(plan["retained"]["parts"], 1);
    let result = f.run(confirm(&plan))?;
    f.verify(&result)?;
    assert_eq!(f.remote.payloads(), [2, 3]);
    Ok(())
}

#[cfg(windows)]
#[test]
fn repeated_network_losses_and_a_busy_cache_do_not_restart_the_whole_restore() -> Result<()> {
    use std::os::windows::fs::OpenOptionsExt;

    for mode in [None, Some(true), Some(false)] {
        let mut f = Sample::new(mode, true)?;
        let plan = f.run(check())?;
        f.remote.fail_during = Some(2);
        let first = reply(f.run(confirm(&plan)).unwrap_err());
        assert_eq!(first["restoreFailure"], "network");
        assert_eq!(first["retained"]["parts"], 1);
        assert_eq!(f.remote.payloads(), [1, 2]);
        f.no_result()?;

        f.remote.fail_during = None;
        f.remote.log.clear();
        let resume = f.run(check())?;
        assert_eq!(resume["retained"]["parts"], 1);

        // A timeout before inspecting the cache is not a new check of its contents.
        for stage in ["key", "catalog"] {
            if mode.is_none() && stage == "key" {
                continue;
            }
            f.remote.network_at = Some(stage);
            let offline = reply(f.run(confirm(&resume)).unwrap_err());
            assert_eq!(offline["transient"], true);
            assert_eq!(offline["restoreFailure"], "network");
            assert_eq!(offline["restoreStage"], stage);
            assert!(offline.get("retained").is_none());
        }
        f.remote.network_at = None;
        let part = fs::read_dir(&f.profile)?.next().unwrap()?.path();
        let held = fs::OpenOptions::new()
            .write(true)
            .share_mode(0)
            .open(&part)?;
        let busy = f.run(check()).unwrap_err();
        assert_eq!(busy.to_string(), "Файл занят другой программой");
        assert!(f.remote.payloads().is_empty() && part.is_file());
        f.no_result()?;
        drop(held);

        let resume = f.run(check())?;
        assert_eq!(resume["retained"]["parts"], 1);
        f.remote.fail_during = Some(3);
        let second = reply(f.run(confirm(&resume)).unwrap_err());
        assert_eq!(second["restoreFailure"], "network");
        assert_eq!(second["part"], 3);
        assert_eq!(second["retained"]["parts"], 2);
        assert_eq!(f.remote.payloads(), [2, 3]);
        f.no_result()?;

        f.remote.fail_during = None;
        f.remote.log.clear();
        let last = f.run(check())?;
        assert_eq!(last["retained"]["parts"], 2);
        assert_eq!(last["transferBytes"], f.remote.store.files[2].0.size);
        let result = f.run(confirm(&last))?;
        assert_eq!(f.remote.payloads(), [3]);
        f.verify(&result)?;
        assert_eq!(fs::read_dir(&f.profile)?.count(), 0);
    }
    Ok(())
}
