use super::*;
use crate::transfer::{self, Monitor};

#[derive(Clone, Default)]
struct Observer {
    events: Rc<RefCell<Vec<(u64, u64, bool)>>>,
    stop: Option<u64>,
    after_send: Option<Sent>,
}

impl Monitor for Observer {
    fn cancelled(&self) -> bool {
        self.stop
            .is_some_and(|limit| self.events.borrow().iter().any(|e| e.0 >= limit))
            || self
                .after_send
                .as_ref()
                .is_some_and(|q| q.borrow().iter().any(|v| kind(v) == "sendMessage"))
    }

    fn progress(&self, bytes: u64, total: u64, sending: bool) -> Result<()> {
        self.events.borrow_mut().push((bytes, total, sending));
        Ok(())
    }
}

fn upload(bytes: u64) -> Value {
    json!({"@type":"file","id":43,"size":3,"remote":{
        "is_uploading_active":bytes < 3,"is_uploading_completed":false,"uploaded_size":bytes}})
}

#[test]
fn cancels_only_preliminary_upload_without_journaling_or_posting() -> Result<()> {
    let tmp = tempfile::tempdir()?;
    let path = tmp.path().join(NAME);
    fs::write(&path, b"abc")?;
    let (mut client, sent) = fake(vec![
        json!({"@type":"optionValueBoolean","value":false}),
        json!({"@type":"optionValueBoolean","value":false}),
        saved(),
        upload(0),
        json!({"@type":"updateFile","file":{"id":99,"remote":{"uploaded_size":3}}}),
        json!({"@type":"updateFile","file":upload(1)}),
        json!({"@type":"ok"}),
    ]);
    let observer = Observer {
        stop: Some(1),
        ..Observer::default()
    };
    let failure = transfer::monitored(observer.clone(), || {
        client.drive_send_sync(&path, "", &mut || panic!("cancelled before commit"))
    })
    .unwrap_err();
    assert!(failure.is::<transfer::Cancelled>());
    assert_eq!(*observer.events.borrow(), [(0, 3, true), (1, 3, true)]);
    let sent = sent.borrow();
    assert_eq!(sent.len(), 5);
    assert_eq!(kind(&sent[3]), "preliminaryUploadFile");
    assert_eq!(kind(&sent[4]), "cancelPreliminaryUploadFile");
    assert_eq!(sent[4]["file_id"], 43);
    assert_eq!(fs::read(path)?, b"abc");
    assert!(!transfer::enabled());
    Ok(())
}

#[test]
fn late_cancel_after_send_keeps_confirmation_and_receipt() -> Result<()> {
    let tmp = tempfile::tempdir()?;
    let path = tmp.path().join(NAME);
    fs::write(&path, b"abc")?;
    let (mut client, sent) = fake(vec![
        json!({"@type":"optionValueBoolean","value":false}),
        saved(),
        upload(0),
        json!({"@type":"updateFile","file":upload(1)}),
        json!({"@type":"updateFile","file":upload(1)}),
        json!({"@type":"updateFile","file":upload(3)}),
        saved(),
        json!({"@type":"message","chat_id":ME,"id":2}),
        json!({"@type":"updateMessageSendSucceeded","old_message_id":2,"message":message(77)}),
    ]);
    let observer = Observer {
        after_send: Some(sent.clone()),
        ..Observer::default()
    };
    let doc = transfer::monitored(observer.clone(), || client.drive_send(&path))?;
    assert!(observer.cancelled());
    assert_eq!(
        client.drive_receipt(&doc),
        Some(blake3::hash(b"abc").to_string())
    );
    assert_eq!(
        *observer.events.borrow(),
        [(0, 3, true), (1, 3, true), (3, 3, true)]
    );
    let sent = sent.borrow();
    assert_eq!(sent.len(), 5);
    assert_eq!(kind(&sent[3]), "getChat");
    assert_eq!(kind(&sent[4]), "sendMessage");
    assert_eq!(
        sent[4]["input_message_content"]["document"]["document"],
        json!({"@type":"inputFileId","id":43})
    );
    Ok(())
}

#[test]
fn active_download_is_cancelled_by_id_and_leaves_no_partial_file() -> Result<()> {
    let tmp = tempfile::tempdir()?;
    let dest = tmp.path().join(NAME);
    let (mut client, sent) = fake(vec![
        saved(),
        message(77),
        saved(),
        json!({"@type":"updateFile","file":{"id":99,"local":{"downloaded_size":3}}}),
        json!({"@type":"updateFile","file":{"id":44,"local":{"downloaded_size":2}}}),
        json!({"@type":"ok"}),
        saved(),
    ]);
    let doc = client.drive_document(ME, &message(77)).unwrap();
    let observer = Observer {
        stop: Some(2),
        ..Observer::default()
    };
    let err =
        transfer::monitored(observer.clone(), || client.drive_download(&doc, &dest)).unwrap_err();
    assert!(err.is::<transfer::Cancelled>());
    assert_eq!(*observer.events.borrow(), [(0, 3, false), (2, 3, false)]);
    assert_eq!(fs::read_dir(tmp.path())?.count(), 0);
    client.drive_validate_target()?;
    let sent = sent.borrow();
    assert_eq!(kind(&sent[3]), "downloadFile");
    assert_eq!(kind(&sent[4]), "cancelDownloadFile");
    assert_eq!(sent[4]["file_id"], 44);
    assert_eq!(sent[4]["only_if_pending"], false);
    Ok(())
}

#[test]
fn successful_download_emits_final_bytes_and_never_resets_progress() -> Result<()> {
    let tmp = tempfile::tempdir()?;
    let source = tmp.path().join("cached");
    fs::write(&source, b"abc")?;
    let dest = tmp.path().join(NAME);
    let (mut client, _) = fake(vec![
        saved(),
        message(77),
        saved(),
        json!({"@type":"updateFile","file":{"id":44,"local":{"downloaded_size":2}}}),
        json!({"@type":"updateFile","file":{"id":44,"local":{"downloaded_size":1}}}),
        complete(&source),
        saved(),
        json!({"@type":"ok"}),
    ]);
    client.cache = tmp.path().canonicalize()?;
    let doc = client.drive_document(ME, &message(77)).unwrap();
    let observer = Observer::default();
    transfer::monitored(observer.clone(), || client.drive_download(&doc, &dest))?;
    assert_eq!(
        *observer.events.borrow(),
        [(0, 3, false), (2, 3, false), (3, 3, false)]
    );
    assert_eq!(fs::read(dest)?, b"abc");
    Ok(())
}
