use std::cell::RefCell;
use std::collections::VecDeque;
use std::fs;
use std::rc::Rc;

use super::protocol::Wire;
use super::*;

const PREFIX: &str = "tfs-0123456789abcdef0123456789abcdef-";
const NAME: &str = "tfs-0123456789abcdef0123456789abcdef-s-42.bin";
const ME: i64 = 12345;
type Sent = Rc<RefCell<Vec<Value>>>;

struct Fake {
    replies: RefCell<VecDeque<Value>>,
    sent: Sent,
}

impl Wire for Fake {
    fn send(&self, request: &Value) -> Result<()> {
        self.sent.borrow_mut().push(request.clone());
        Ok(())
    }

    fn receive(&self, _timeout: Duration) -> Result<Option<Value>> {
        Ok(Some(self.replies.borrow_mut().pop_front()
            .unwrap_or_else(||json!({"@type":"updateAuthorizationState","authorization_state":{"@type":"authorizationStateClosed"}}))))
    }
}

fn session(replies: Vec<Value>) -> (Session, Sent) {
    let sent = Sent::default();
    let wire = Fake {
        replies: RefCell::new(replies.into()),
        sent: sent.clone(),
    };
    (
        Session {
            client: Client::new(wire),
            user: ME,
            saved: ME,
            drive_chat: ME,
            topics: Default::default(),
            cache: PathBuf::new(),
            recovery_cache: None,
            sent_files: Default::default(),
        },
        sent,
    )
}

fn chat() -> Value {
    json!({"@type":"chat","@extra":1,"id":ME,"type":{"@type":"chatTypePrivate","user_id":ME},"message_auto_delete_time":0})
}

#[test]
fn desktop_cache_switch_closes_without_logout_and_rechecks_the_owner() -> Result<()> {
    let (mut original, old) = session(vec![]);
    original.drive_chat = -42;
    original.cache = PathBuf::from("profile-cache");
    original.client.park()?;
    original.client.park()?;
    assert!(original.client.parked());
    assert_eq!(old.borrow().len(), 1);
    assert_eq!(kind(&old.borrow()[0]), "close");
    let mut desktop = Desktop::new(original, Path::new("profile"), false, None);
    for different_user in [true, false] {
        let mut saved = chat();
        saved["@extra"] = json!(2);
        saved["id"] = json!(ME + 1);
        let (wrong, requests) = session(vec![
            json!({"@type":"user","id":if different_user {ME+1} else {ME},"@extra":1}),
            saved,
        ]);
        assert!(
            desktop
                .attach(wrong.client, Some("selected".into()))
                .is_err()
        );
        assert!(
            requests
                .borrow()
                .iter()
                .all(|q| matches!(kind(q), "getMe" | "createPrivateChat" | "close"))
        );
    }

    let mut saved = chat();
    saved["@extra"] = json!(2);
    let (connected, requests) = session(vec![
        json!({"@type":"user","id":ME,"@extra":1}),
        saved,
        json!({"@type":"chats","total_count":600,"@extra":3}),
        json!({"@type":"chats","total_count":601,"@extra":4}),
        json!({"@type":"chats","total_count":1,"@extra":5}),
    ]);
    desktop.attach(connected.client, None)?;
    let current = desktop.session()?;
    assert_eq!(current.drive_target_id(), -42);
    assert_eq!(current.cache, Path::new("profile-cache"));
    current.client.park()?;
    let calls = requests.borrow();
    assert_eq!(calls[2]["chat_list"]["@type"], "chatListMain");
    assert_eq!(calls[3]["limit"], 600);
    assert_eq!(calls[4]["chat_list"]["@type"], "chatListArchive");
    assert_eq!(kind(&calls[5]), "close");
    Ok(())
}

fn message(id: i64) -> Value {
    json!({
        "@type":"message","id":id,"chat_id":ME,"sender_id":{"@type":"messageSenderUser","user_id":ME},
        "auto_delete_in":0.0,"self_destruct_in":0.0,
        "content":{"@type":"messageDocument","document":{"@type":"document","file_name":NAME,
            "document":{"@type":"file","id":44,"size":3}}}
    })
}

#[test]
fn history_continues_short_pages_and_skips_foreign_ttl_forwarded_and_duplicates() -> Result<()> {
    let mut other = message(7);
    other["sender_id"]["user_id"] = json!(999);
    let mut ttl = message(6);
    ttl["auto_delete_in"] = json!(10);
    let mut forwarded = message(5);
    forwarded["forward_info"] = json!({});
    let mut wrong = message(4);
    wrong["content"]["document"]["file_name"] = json!(NAME.replace("0123", "1234"));
    let (mut client, sent) = session(vec![
        json!({"@type":"messages","@extra":1,"messages":[message(8)]}),
        json!({"@type":"messages","@extra":2,"messages":[message(8),other,ttl,forwarded,wrong,message(3)]}),
        json!({"@type":"messages","@extra":3,"messages":[]}),
    ]);
    let docs = client.documents(PREFIX)?;
    assert_eq!(
        docs.iter().map(|d| d.message_id).collect::<Vec<_>>(),
        [8, 3]
    );
    let sent = sent.borrow();
    assert_eq!(sent[1]["from_message_id"], 8);
    assert_eq!(sent[2]["from_message_id"], 3);
    assert!(
        sent.iter()
            .all(|q| q["chat_id"] == ME && q["only_local"] == false)
    );
    Ok(())
}

#[test]
fn send_waits_for_matching_saved_message_even_when_event_precedes_reply() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let path = dir.path().join(NAME);
    fs::write(&path, b"abc")?;
    let (mut client, sent) = session(vec![
        chat(),
        json!({"@type":"updateMessageSendAcknowledged","chat_id":ME,"message_id":19}),
        json!({"@type":"updateMessageSendSucceeded","old_message_id":18,"message":message(80)}),
        json!({"@type":"updateMessageSendSucceeded","old_message_id":19,"message":message(81)}),
        json!({"@type":"message","@extra":2,"chat_id":ME,"id":19}),
    ]);
    assert_eq!(client.send(&path)?, 81);
    let sent = sent.borrow();
    assert_eq!(sent[1]["chat_id"], ME);
    let doc = &sent[1]["input_message_content"]["document"];
    assert_eq!(kind(doc), "inputDocument");
    assert_eq!(kind(&doc["document"]), "inputFileLocal");
    assert_eq!(doc["disable_content_type_detection"], true);
    #[cfg(windows)]
    assert!(
        !doc["document"]["path"]
            .as_str()
            .unwrap()
            .starts_with(r"\\?\")
    );
    Ok(())
}

#[cfg(windows)]
#[test]
fn resume_never_creates_a_profile_or_requests_qr() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let err = Session::resume(dir.path(), true).err().unwrap();
    assert!(err.to_string().contains("telegram login"));
    assert_eq!(fs::read_dir(dir.path())?.count(), 0);

    let (mut client, sent) = session(vec![
        json!({"@type":"updateAuthorizationState","authorization_state":{"@type":"authorizationStateWaitTdlibParameters"}}),
        json!({"@extra":1,"@type":"optionValueString","value":"1.8.71"}),
        json!({"@type":"updateAuthorizationState","authorization_state":{"@type":"authorizationStateWaitPhoneNumber"}}),
        json!({"@extra":2,"@type":"ok"}),
    ]);
    let err = windows::auth::authorize(
        &mut client.client,
        json!({"@type":"setTdlibParameters"}),
        false,
    )
    .unwrap_err();
    assert!(err.to_string().contains("telegram login"));
    assert_eq!(sent.borrow().len(), 2);
    assert_eq!(kind(&sent.borrow()[1]), "setTdlibParameters");
    Ok(())
}

#[test]
fn invalid_destination_or_name_never_sends() -> Result<()> {
    let mut spoof = chat();
    spoof["type"]["user_id"] = json!(77);
    let (mut client, sent) = session(vec![spoof]);
    let dir = tempfile::tempdir()?;
    for name in ["tfs-password.bin", NAME] {
        let path = dir.path().join(name);
        fs::write(&path, b"abc")?;
        assert!(client.send(&path).is_err());
    }
    assert_eq!(sent.borrow().len(), 1);
    assert_eq!(kind(&sent.borrow()[0]), "getChat");
    Ok(())
}

#[test]
fn status_failure_and_timeouts_are_redacted() -> Result<()> {
    let (mut client, _) = session(vec![
        json!({"@type":"message","@extra":1,"chat_id":ME,"id":19}),
        json!({"@type":"updateMessageSendFailed","old_message_id":19,"message":message(1),
            "error":{"@type":"error","code":429,"message":"private secret"}}),
    ]);
    let failure = client
        .client
        .send_document(json!({"@type":"sendMessage"}), ME)
        .unwrap_err();
    assert_eq!(failure.to_string(), "ошибка TDLib 429");
    assert!(
        client
            .client
            .call(json!({"@type":"getMe"}), Duration::ZERO)
            .is_err()
    );
    Ok(())
}

#[test]
fn rejects_oversized_download_before_requesting_bytes() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let mut reply = message(1);
    reply["@extra"] = json!(1);
    reply["content"]["document"]["document"]["size"] = json!(MAX_FILE + 1);
    let (mut client, sent) = session(vec![reply]);
    let dest = dir.path().join("download");
    assert!(client.download(1, &dest).is_err());
    assert_eq!(sent.borrow().len(), 1);
    assert!(!dest.exists());
    Ok(())
}

#[test]
fn download_requires_complete_cached_bytes_and_never_clobbers() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let cache = dir.path().join("cache");
    fs::create_dir(&cache)?;
    let local = cache.join("file");
    fs::write(&local, b"abc")?;
    let mut reply = message(1);
    reply["@extra"] = json!(1);
    let (mut client, sent) = session(vec![
        reply,
        json!({"@type":"file","@extra":2,"id":44,"size":3,"local":{
            "path":local,"is_downloading_completed":true,"can_be_deleted":true}}),
        json!({"@type":"ok","@extra":3}),
    ]);
    client.cache = cache.canonicalize()?;
    let dest = dir.path().join("download");
    client.download(1, &dest)?;
    assert!(client.download(1, &dest).is_err());
    assert_eq!(fs::read(dest)?, b"abc");
    assert_eq!(sent.borrow()[1]["limit"], 3);
    assert_eq!(kind(&sent.borrow()[2]), "deleteFile");
    Ok(())
}

#[test]
fn explicit_logout_is_distinct_from_close() -> Result<()> {
    let (mut client, sent) = session(vec![json!({"@type":"ok","@extra":1})]);
    client.logout()?;
    drop(client);
    assert_eq!(sent.borrow().len(), 1);
    assert_eq!(kind(&sent.borrow()[0]), "logOut");
    let (other, sent) = session(vec![]);
    drop(other);
    assert_eq!(kind(&sent.borrow()[0]), "close");
    Ok(())
}

#[test]
fn range_probe_checks_offset_prefix_and_traffic_counters() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let local = dir.path().join("partial");
    fs::write(&local, b"abc")?;
    let mut reply = message(7);
    reply["@extra"] = json!(1);
    reply["content"]["document"]["document"]["local"] = json!({"downloaded_size":0});
    let (mut client, sent) = session(vec![
        reply,
        json!({"@type":"networkStatistics","@extra":2,"entries":[{"received_bytes":3}]}),
        json!({"@type":"file","@extra":3,"id":44,"size":3,"local":{"path":local,"downloaded_size":2}}),
        json!({"@type":"fileDownloadedPrefixSize","@extra":4,"size":2}),
        json!({"@type":"networkStatistics","@extra":5,"entries":[{"received_bytes":5},{"received_bytes":4}]}),
    ]);
    client.cache = dir.path().canonicalize()?;
    let result = client.probe(7, NAME, 1, b"bc")?;
    assert_eq!(sent.borrow()[2]["offset"], 1);
    assert_eq!(sent.borrow()[2]["limit"], 2);
    assert_eq!(result.session_bytes, 6);
    assert_eq!((result.cached_before, result.cached_after), (0, 2));
    Ok(())
}
