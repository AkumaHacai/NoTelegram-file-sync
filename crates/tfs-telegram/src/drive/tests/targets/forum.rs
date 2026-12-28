use super::*;

fn forum() -> Value {
    let mut group = admin();
    group["is_forum"] = json!(true);
    group
}

fn topic(n: i32) -> Value {
    json!({"@type":"forumTopic","info":{"@type":"forumTopicInfo","chat_id":GROUP,
        "forum_topic_id":n,"name":if n==1{"General"}else{"Work"},"is_general":n==1,
        "is_closed":false,"is_hidden":false}})
}

fn listing(items: &[i32], next: i32) -> Value {
    json!({"@type":"forumTopics","topics":items.iter().map(|n|topic(*n)).collect::<Vec<_>>(),
        "next_offset_date":next, "next_offset_message_id":next, "next_offset_forum_topic_id":next})
}

fn tagged(id: i64, n: i32) -> Value {
    let mut m = post();
    m["id"] = json!(id);
    m["topic_id"] = json!({"@type":"messageTopicForum","forum_topic_id":n});
    m
}

#[test]
fn separate_topics_general_and_legacy_view_isolate_identical_files() -> Result<()> {
    let mut replies = vec![
        supergroup(),
        forum(),
        listing(&[1, 2], 2),
        listing(&[2, 3], 0),
    ];
    for n in 1..=3 {
        replies.extend([supergroup(),forum(),topic(n),supergroup(),forum(),topic(n),
            json!({"@type":"foundChatMessages","messages":[tagged(79,1),tagged(78,2),tagged(77,3),post()],"next_from_message_id":0}),
            supergroup(),forum(),topic(n),tagged(80,n+1),
            supergroup(),forum(),topic(n),json!({"@type":"messages","messages":[tagged(82,n)]})]);
    }
    replies.extend([supergroup(), forum(), supergroup(), forum()]);
    let (mut client, sent) = fake(replies);
    let list = client.drive_topics(GROUP, false)?;
    assert_eq!(list.len(), 3);
    assert_eq!(list[0].topic_name.as_deref(), Some("General"));
    assert_eq!(list[1].topic_name.as_deref(), Some("Work"));
    assert_eq!(list[1].topic_name, list[2].topic_name);
    assert_ne!(list[1].id, list[2].id);
    for t in list {
        assert_eq!(t.group_id, GROUP);
        assert!(t.id <= -(1 << 62));
        client.drive_select(t.id)?;
        let page = client.drive_page(None)?;
        assert_eq!(page.files.len(), 1);
        assert_eq!(page.files[0].chat_id, t.id);
        assert_eq!(page.files[0].id, 80 - i64::from(t.topic_id));
        assert!(client.drive_info(80).is_err());
        let (files, _) = client.restore_page(t.id, None)?;
        assert_eq!(files[0].1.chat_id, t.id);
    }
    assert!(client.drive_select(GROUP)?.forum);
    assert!(client.drive_require_write().is_err());
    let sent = sent.borrow();
    assert_eq!(sent[3]["offset_forum_topic_id"], 2);
    assert!(
        sent.iter()
            .all(|q| q["chat_id"].is_null() || q["chat_id"] == GROUP)
    );
    for (i, q) in sent
        .iter()
        .filter(|q| kind(q) == "searchChatMessages")
        .enumerate()
    {
        assert_eq!(
            q["topic_id"],
            json!({"@type":"messageTopicForum","forum_topic_id":i+1})
        );
    }
    assert_eq!(
        sent.iter()
            .filter(|q| kind(q) == "getForumTopicHistory")
            .map(|q| q["forum_topic_id"].as_i64().unwrap())
            .collect::<Vec<_>>(),
        [1, 2, 3]
    );
    Ok(())
}

#[test]
fn only_selected_topic_is_persisted_and_renames_do_not_redirect_sends() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let path = dir.path().join(NAME);
    let cache = dir.path().join("cache");
    fs::write(&path, b"abc")?;
    let (mut first, _) = fake(vec![
        supergroup(),
        forum(),
        listing(&[1, 2], 0),
        supergroup(),
        forum(),
        topic(2),
    ]);
    first.topics = crate::topics::TopicBook::load(&cache, ME)?;
    let choices = first.drive_topics(GROUP, false)?;
    let key = choices[1].id;
    first.drive_select(key)?;
    let mut renamed = topic(2);
    renamed["info"]["name"] = json!("Renamed › 新");
    let mut closed = renamed.clone();
    closed["info"]["is_closed"] = json!(true);
    let mut hidden = renamed.clone();
    hidden["info"]["is_hidden"] = json!(true);
    let (mut client, sent) = fake(vec![
        supergroup(),
        forum(),
        renamed.clone(),
        json!({"@type":"optionValueBoolean","value":false}),
        supergroup(),
        forum(),
        renamed,
        json!({"@type":"message","chat_id":GROUP,"id":2}),
        json!({"@type":"updateMessageSendSucceeded","old_message_id":2,"message":tagged(77,2)}),
        supergroup(),
        forum(),
        closed,
        supergroup(),
        forum(),
        hidden,
        supergroup(),
        member(),
        supergroup(),
        forum(),
        json!({"@type":"error","code":404,"message":"TOPIC_DELETED"}),
    ]);
    client.topics = crate::topics::TopicBook::load(&cache, ME + 1)?;
    assert!(client.drive_select(key).is_err());
    client.topics = crate::topics::TopicBook::load(&cache, ME)?;
    assert!(client.drive_select(choices[0].id).is_err());
    let selected = client.drive_select(key)?;
    assert_eq!(selected.topic_name.as_deref(), Some("Renamed › 新"));
    assert_eq!(selected.title, supergroup()["title"]);
    assert_eq!(client.drive_send_caption(&path, CAPTION)?.chat_id, key);
    for _ in 0..4 {
        let error = client.drive_require_write().unwrap_err();
        assert!(crate::stops_sync(&error), "{error}");
        assert_eq!(client.drive_target_id(), key);
    }
    let sent = sent.borrow();
    let messages: Vec<_> = sent.iter().filter(|q| kind(q) == "sendMessage").collect();
    assert_eq!(messages.len(), 1);
    assert_eq!(messages[0]["chat_id"], GROUP);
    assert_eq!(
        messages[0]["topic_id"],
        json!({"@type":"messageTopicForum","forum_topic_id":2})
    );
    Ok(())
}

#[test]
fn general_requires_an_explicit_forum_receipt_and_never_resends_on_mismatch() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let path = dir.path().join(NAME);
    fs::write(&path, b"abc")?;
    // TDLib's MessageTopic normalizes General to forum topic 1 in a known forum.
    // A missing descriptor cannot prove which topic received the document.
    let mut missing = tagged(77, 1);
    missing["topic_id"] = Value::Null;
    for (receipt, valid) in [
        (tagged(77, 1), true),
        (missing, false),
        (tagged(77, 2), false),
    ] {
        let (mut client, sent) = fake(vec![
            supergroup(),
            forum(),
            listing(&[1, 2], 0),
            supergroup(),
            forum(),
            topic(1),
            json!({"@type":"optionValueBoolean","value":false}),
            supergroup(),
            forum(),
            topic(1),
            json!({"@type":"message","chat_id":GROUP,"id":2}),
            json!({"@type":"updateMessageSendSucceeded","old_message_id":2,"message":receipt}),
        ]);
        let key = client.drive_topics(GROUP, false)?[0].id;
        client.drive_select(key)?;
        let result = client.drive_send_caption(&path, CAPTION);
        if valid {
            let file = result?;
            assert_eq!((file.chat_id, file.id), (key, 77));
        } else {
            assert!(
                result
                    .unwrap_err()
                    .to_string()
                    .contains("отправленный документ")
            );
        }
        let mut elsewhere = tagged(77, 1);
        elsewhere["chat_id"] = json!(GROUP - 1);
        assert!(client.drive_document(key, &elsewhere).is_none());
        let sent = sent.borrow();
        let sends: Vec<_> = sent.iter().filter(|q| kind(q) == "sendMessage").collect();
        assert_eq!(sends.len(), 1);
        assert_eq!(sends[0]["chat_id"], GROUP);
        assert_eq!(sends[0]["topic_id"], tagged(77, 1)["topic_id"]);
        assert!(!sent.iter().any(|q| kind(q) == "deleteMessages"));
    }
    Ok(())
}

#[test]
fn wrong_group_and_repeated_topic_cursor_cannot_produce_a_picker() {
    let mut wrong = listing(&[2], 0);
    wrong["topics"][0]["info"]["chat_id"] = json!(-123);
    for pages in [vec![wrong], vec![listing(&[2], 2), listing(&[2], 2)]] {
        let mut replies = vec![supergroup(), forum()];
        replies.extend(pages);
        let (mut client, _) = fake(replies);
        assert!(client.drive_topics(GROUP, false).is_err());
        assert_eq!(client.drive_target_id(), 0);
    }
}

fn original(id: i64, n: i32) -> Value {
    let mut m = tagged(id, n);
    m["content"]["caption"]["text"] = json!(format!("#TFS1 {}\nWork/{NAME}", blake3::hash(b"abc")));
    m
}

fn properties(all: bool) -> Value {
    json!({"@type":"messageProperties","can_be_deleted_for_all_users":all,
        "can_be_deleted_only_for_self":!all})
}

fn scoped(extra: Vec<Value>) -> Result<(Session, Sent)> {
    let mut replies = vec![
        supergroup(),
        forum(),
        listing(&[2], 0),
        supergroup(),
        forum(),
        topic(2),
    ];
    replies.extend(extra);
    let (mut client, sent) = fake(replies);
    let key = client.drive_topics(GROUP, false)?[0].id;
    client.drive_select(key)?;
    Ok((client, sent))
}

#[test]
fn deletion_history_excludes_forwards_other_authors_and_sibling_topics() -> Result<()> {
    let mut foreign = original(79, 2);
    foreign["sender_id"]["user_id"] = json!(456);
    let mut forward = original(78, 2);
    forward["forward_info"] = json!({"@type":"messageForwardInfo"});
    let (mut client, sent) = scoped(vec![
        supergroup(),
        forum(),
        topic(2),
        json!({"@type":"messages","messages":[original(81,1),original(80,3),foreign,forward]}),
        json!({"@type":"messages","messages":[forward,original(77,2)]}),
        json!({"@type":"messages","messages":[]}),
    ])?;
    let history = client.drive_removal_history(true)?;
    assert_eq!(history.documents.keys().copied().collect::<Vec<_>>(), [77]);
    assert_eq!(history.documents[&77].raw.chat_id, client.drive_target_id());
    let sent = sent.borrow();
    assert_eq!(
        sent.iter()
            .filter(|q| kind(q) == "getChatHistory" && q["chat_id"] == GROUP)
            .map(|q| q["from_message_id"].as_i64().unwrap())
            .collect::<Vec<_>>(),
        [0, 78, 77]
    );
    assert!(!sent.iter().any(|q| kind(q) == "deleteMessages"));
    Ok(())
}

#[test]
fn removal_checks_item_permissions_topic_and_identity_before_every_batch() -> Result<()> {
    let mut edited = original(77, 2);
    edited["content"]["document"]["document"]["remote"]["unique_id"] = json!("another");
    for extra in [
        vec![original(77, 1)],
        vec![edited],
        vec![original(77, 2), properties(false)],
        vec![original(77, 2), properties(true), supergroup(), member()],
    ] {
        let mut replies = vec![supergroup(), forum(), topic(2)];
        replies.extend(extra);
        let (mut client, sent) = scoped(replies)?;
        let file = client
            .drive_document(client.drive_chat, &original(77, 2))
            .unwrap();
        assert!(client.drive_remove_batch(&[file]).is_err());
        assert!(!sent.borrow().iter().any(|q| kind(q) == "deleteMessages"));
    }
    Ok(())
}

#[test]
fn delete_is_revoked_for_group_and_only_a_direct_404_confirms_it() -> Result<()> {
    for confirmed in [false, true] {
        let (mut client, sent) = scoped(vec![
            supergroup(),
            forum(),
            topic(2),
            original(77, 2),
            properties(true),
            supergroup(),
            forum(),
            topic(2),
            json!({"@type":"ok"}),
            supergroup(),
            forum(),
            topic(2),
            json!({"@type":"messages","messages":[null]}),
            if confirmed {
                json!({"@type":"error","code":404,"message":"Not found"})
            } else {
                original(77, 2)
            },
        ])?;
        let file = client
            .drive_document(client.drive_chat, &original(77, 2))
            .unwrap();
        assert_eq!(client.drive_remove_batch(&[file]).is_ok(), confirmed);
        let sent = sent.borrow();
        let calls: Vec<_> = sent
            .iter()
            .filter(|q| kind(q) == "deleteMessages")
            .collect();
        assert_eq!(calls.len(), 1);
        assert_eq!(calls[0]["chat_id"], GROUP);
        assert_eq!(calls[0]["message_ids"], json!([77]));
        assert_eq!(calls[0]["revoke"], true);
    }
    Ok(())
}

#[test]
fn flood_wait_stops_saved_removal_without_replaying_the_write() -> Result<()> {
    let mut msg = original(77, 2);
    msg["chat_id"] = json!(ME);
    msg["topic_id"] = Value::Null;
    let (mut client, sent) = fake(vec![
        saved(),
        msg.clone(),
        properties(false),
        saved(),
        json!({"@type":"error","code":429,"message":"FLOOD_WAIT_30"}),
    ]);
    let file = client.drive_document(ME, &msg).unwrap();
    let err = client.drive_remove_batch(&[file]).unwrap_err();
    assert!(crate::stops_sync(&err));
    let sent = sent.borrow();
    let calls: Vec<_> = sent
        .iter()
        .filter(|q| kind(q) == "deleteMessages")
        .collect();
    assert_eq!(calls.len(), 1);
    assert_eq!(calls[0]["revoke"], false);
    Ok(())
}

fn joined_message(id: i64, topic_id: i32, path: &str) -> Result<(Value, Vec<u8>)> {
    joined_document(id, topic_id, path, 71, b"abcdef")
}

fn joined_document(
    id: i64,
    topic_id: i32,
    path: &str,
    first: i64,
    bytes: &[u8; 6],
) -> Result<(Value, Vec<u8>)> {
    let full = blake3::hash(bytes);
    let caption = format!("#TFS1 {full}\n{path}/{NAME}");
    let parts = vec![
        (first, 3, blake3::hash(&bytes[..3]).to_string()),
        (first + 1, 3, blake3::hash(&bytes[3..]).to_string()),
    ];
    let data = serde_json::to_vec(&(NAME, &caption, 6, parts))?;
    let mut m = tagged(id, topic_id);
    m["content"]["document"]["file_name"] = json!(format!("{}.tfsjoin", blake3::hash(&data)));
    m["content"]["document"]["document"]["size"] = json!(data.len());
    m["content"]["caption"]["text"] = json!(format!("#TFSJoin1 6\n{NAME}\n{caption}"));
    Ok((m, data))
}

fn chunk(id: i64, n: i32, index: usize) -> Value {
    let mut m = tagged(id, n);
    m["content"]["document"]["file_name"] =
        json!(multipart::chunk_name(blake3::hash(b"abcdef"), index));
    m["content"]["caption"]["text"] = json!("");
    m
}

fn cache_manifest(path: &Path, data: &[u8]) -> Result<Value> {
    fs::write(path, data)?;
    let mut loaded = complete(path);
    loaded["size"] = json!(data.len());
    loaded["local"]["can_be_deleted"] = json!(false);
    Ok(loaded)
}

#[test]
fn removal_checks_real_manifests_across_topics_without_downloading_payloads() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let (a, bytes) = joined_message(74, 2, "Work")?;
    let (b, other) = joined_message(73, 3, "Archive")?;
    let first = cache_manifest(&dir.path().join("first"), &bytes)?;
    let second = cache_manifest(&dir.path().join("second"), &other)?;
    let (mut client, sent) = scoped(vec![
        supergroup(),
        forum(),
        topic(2),
        json!({"@type":"messages","messages":[a,b,chunk(72,3,1),chunk(71,2,0)]}),
        supergroup(),
        forum(),
        topic(2),
        a,
        supergroup(),
        forum(),
        topic(2),
        first,
        supergroup(),
        forum(),
        topic(2),
        supergroup(),
        forum(),
        b,
        supergroup(),
        forum(),
        second,
        supergroup(),
        forum(),
        json!({"@type":"messages","messages":[]}),
    ])?;
    client.cache = dir.path().canonicalize()?;
    let history = client.drive_removal_history(true)?;
    assert!(!history.uncertain);
    assert_eq!(history.documents.keys().copied().collect::<Vec<_>>(), [74]);
    assert_eq!(history.documents[&74].parts.len(), 2);
    assert_eq!(history.documents[&74].logical.name, NAME);
    assert_eq!(history.chunks.keys().copied().collect::<Vec<_>>(), [71]);
    assert_eq!(history.protected.into_iter().collect::<Vec<_>>(), [71, 72]);
    assert_eq!(
        sent.borrow()
            .iter()
            .filter(|q| kind(q) == "downloadFile")
            .count(),
        2
    );
    assert!(!sent.borrow().iter().any(|q| kind(q) == "deleteMessages"));
    Ok(())
}

#[test]
fn restore_after_restart_reassembles_same_name_in_general_and_neighbor() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let cache = dir.path().join("cache");
    fs::create_dir(&cache)?;
    let (mut first, _) = fake(vec![
        supergroup(),
        forum(),
        listing(&[1, 2], 0),
        supergroup(),
        forum(),
        topic(1),
        supergroup(),
        forum(),
        topic(2),
    ]);
    first.topics = crate::topics::TopicBook::load(&cache, ME)?;
    let targets = first.drive_topics(GROUP, false)?;
    for target in &targets {
        first.drive_select(target.id)?;
    }
    drop(first);

    let mut replies = Vec::new();
    let cases = [(1, 71, b"ABC123"), (2, 81, b"xyz456")];
    for (n, start, bytes) in cases {
        let (catalog, data) = joined_document(start + 2, n, "Фото", start, bytes)?;
        let scope = || [supergroup(), forum(), topic(n)];
        replies.extend(scope());
        replies.push(json!({"@type":"messages","messages":[catalog]}));
        replies.extend(scope());
        replies.push(catalog.clone());
        let mut documents = vec![(catalog, data.as_slice())];
        for (i, part) in bytes.as_chunks::<3>().0.iter().enumerate() {
            let mut item = chunk(start + i as i64, n, i);
            item["content"]["document"]["file_name"] =
                json!(multipart::chunk_name(blake3::hash(bytes), i));
            documents.push((item, part));
        }
        for (doc, payload) in documents {
            let file = cache.join(format!("document-{}", doc["id"]));
            for _ in 0..2 {
                replies.extend(scope());
                replies.push(doc.clone());
            }
            replies.extend(scope());
            replies.push(cache_manifest(&file, payload)?);
            replies.extend(scope());
        }
    }
    let (mut client, sent) = fake(replies);
    client.cache = cache.canonicalize()?;
    client.topics = crate::topics::TopicBook::load(&cache, ME)?;
    assert_eq!(targets.len(), cases.len());
    for (target, (n, _, expected)) in targets.iter().zip(cases) {
        let (items, _) = client.restore_page(target.id, None)?;
        let [(author, file)] = items.as_slice() else {
            panic!("expected one document in topic {n}")
        };
        assert_eq!(
            (*author, file.chat_id, file.name.as_str()),
            (ME, target.id, NAME)
        );
        let folder = dir.path().join(n.to_string());
        fs::create_dir(&folder)?;
        let path = folder.join(NAME);
        assert_eq!(
            client.restore_read(*author, file, &path)?,
            blake3::hash(expected)
        );
        assert_eq!(fs::read(path)?, expected);
    }
    let sent = sent.borrow();
    assert_eq!(
        sent.iter()
            .filter(|q| kind(q) == "getForumTopicHistory")
            .map(|q| q["forum_topic_id"].as_i64().unwrap())
            .collect::<Vec<_>>(),
        [1, 2]
    );
    assert_eq!(sent.iter().filter(|q| kind(q) == "downloadFile").count(), 6);
    assert!(
        !sent
            .iter()
            .any(|q| matches!(kind(q), "sendMessage" | "deleteMessages"))
    );
    Ok(())
}

#[test]
fn multipart_reader_rejects_part_from_neighbor_even_if_name_and_size_match() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let (a, bytes) = joined_message(74, 2, "Work")?;
    let data = cache_manifest(&dir.path().join("first"), &bytes)?;
    let (mut client, sent) = scoped(vec![
        supergroup(),
        forum(),
        topic(2),
        a.clone(),
        supergroup(),
        forum(),
        topic(2),
        a.clone(),
        supergroup(),
        forum(),
        topic(2),
        data,
        supergroup(),
        forum(),
        topic(2),
        supergroup(),
        forum(),
        topic(2),
        chunk(71, 3, 0),
    ])?;
    client.cache = dir.path().canonicalize()?;
    let logical =
        multipart::project(client.drive_document(client.drive_chat, &a).unwrap()).unwrap();
    let dest = dir.path().join("result");
    assert!(client.drive_download_for_read(&logical, &dest).is_err());
    assert!(!dest.exists());
    let sent = sent.borrow();
    assert_eq!(sent.iter().filter(|q| kind(q) == "downloadFile").count(), 1);
    assert!(
        sent.iter()
            .any(|q| kind(q) == "getMessage" && q["message_id"] == 71)
    );
    Ok(())
}

#[test]
fn partial_history_and_unknown_forum_status_fail_closed() -> Result<()> {
    let mut unknown = admin();
    unknown["is_forum"] = Value::Null;
    let (mut client, _) = fake(vec![supergroup(), unknown]);
    assert!(client.drive_select(GROUP).is_err());
    let (mut client, sent) = scoped(vec![
        supergroup(),
        forum(),
        topic(2),
        json!({"@type":"messages","messages":[original(77,2),original(76,2)]}),
        json!({"@type":"messages","messages":[original(77,2),original(76,2)]}),
    ])?;
    assert!(client.drive_removal_history(true).is_err());
    assert!(!sent.borrow().iter().any(|q| kind(q) == "deleteMessages"));
    Ok(())
}

#[test]
fn explicit_general_and_other_topic_route_all_backup_parts_and_catalogs() -> Result<()> {
    for number in [1, 2] {
        let temp = tempfile::tempdir()?;
        let mut replies = vec![
            supergroup(),
            forum(),
            listing(&[1, 2], 0),
            supergroup(),
            forum(),
            topic(number),
        ];
        let names = [
            "Backup-1234567890abcdef1234567890abcdef-0001.tfspart",
            "Backup-1234567890abcdef1234567890abcdef-0002.tfspart",
            "Backup-1234567890abcdef1234567890abcdef.tfsbackup",
        ];
        for (i, name) in names.iter().enumerate() {
            fs::write(temp.path().join(name), b"abc")?;
            let mut receipt = tagged(77 + i as i64, number);
            receipt["content"]["document"]["file_name"] = json!(name);
            receipt["content"]["caption"]["text"] = json!("");
            replies.extend([
                json!({"@type":"optionValueBoolean","value":false}),
                supergroup(),
                forum(),
                topic(number),
                json!({"@type":"message","chat_id":GROUP,"id":2}),
                json!({"@type":"updateMessageSendSucceeded","old_message_id":2,"message":receipt}),
            ]);
        }
        let (mut client, sent) = fake(replies);
        let target = client
            .drive_topics(GROUP, false)?
            .into_iter()
            .find(|t| t.topic_id == number)
            .unwrap();
        client.drive_select(target.id)?;
        let mut receipts = 0;
        for name in names {
            let file = client.drive_send_backup(&temp.path().join(name), "", None, &mut |_| {
                receipts += 1;
                Ok(())
            })?;
            assert_eq!(file.chat_id, target.id);
        }
        let sent = sent.borrow();
        assert_eq!(receipts, 3);
        assert_eq!(
            sent.iter()
                .filter(|q| kind(q) == "sendMessage"
                    && q["chat_id"] == GROUP
                    && q["topic_id"]
                        == json!({"@type":"messageTopicForum","forum_topic_id":number}))
                .count(),
            3
        );
    }
    Ok(())
}

#[test]
fn member_recovers_only_the_chosen_topic_and_never_gains_write_access() -> Result<()> {
    let mut group = member();
    group["is_forum"] = json!(true);
    let mut m = original(77, 2);
    m["sender_id"]["user_id"] = json!(456);
    let (mut client, sent) = fake(vec![
        supergroup(),
        group.clone(),
        listing(&[1, 2], 0),
        supergroup(),
        group.clone(),
        topic(2),
        json!({"@type":"messages","messages":[m]}),
        supergroup(),
        group.clone(),
        supergroup(),
        group.clone(),
        saved(),
        json!({"@type":"chats","chat_ids":[GROUP],"total_count":1}),
        supergroup(),
        group,
        json!({"@type":"chats","chat_ids":[],"total_count":0}),
        topic(2),
    ]);
    let t = client.drive_topics(GROUP, true)?[1].clone();
    let (files, _) = client.restore_page(t.id, None)?;
    assert_eq!(files[0].0, 456);
    assert!(!files[0].1.mine);
    assert_eq!(files[0].1.chat_id, t.id);
    assert!(client.drive_select(t.id).is_err());
    assert!(client.drive_topics(GROUP, false).is_err());
    assert_eq!(client.drive_target_id(), 0);
    let rows = client.drive_directory()?;
    assert_eq!(
        rows.iter()
            .map(|(item, write)| (item.id, *write))
            .collect::<Vec<_>>(),
        [(0, true), (GROUP, false), (t.id, false)]
    );
    assert!(
        !sent
            .borrow()
            .iter()
            .any(|q| matches!(kind(q), "sendMessage" | "deleteMessages"))
    );
    Ok(())
}

#[test]
fn existing_group_converted_to_forum_requires_reselection_before_send() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let path = dir.path().join(NAME);
    fs::write(&path, b"abc")?;
    let (mut client, sent) = fake(vec![
        supergroup(),
        admin(),
        json!({"@type":"optionValueBoolean","value":false}),
        supergroup(),
        forum(),
    ]);
    client.drive_select(GROUP)?;
    let error = client.drive_send(&path).unwrap_err();
    assert!(crate::stops_sync(&error));
    assert_eq!(error.to_string(), crate::topics::CHOOSE);
    assert!(!sent.borrow().iter().any(|q| kind(q) == "sendMessage"));
    Ok(())
}

#[test]
fn damaged_topic_cache_cannot_redirect_a_saved_job_or_block_other_chats() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let cache = dir.path().join("cache");
    let path = dir.path().join(format!(
        "forum-scopes-{}.json",
        blake3::hash(ME.to_string().as_bytes())
    ));
    fs::write(&path, b"broken")?;
    let (mut client, sent) = fake(vec![saved(), supergroup(), admin()]);
    client.topics = crate::topics::TopicBook::open(&cache, ME);
    assert!(client.drive_select(-6_000_000_000_000_000_003).is_err());
    assert!(client.drive_topics(GROUP, false).is_err());
    assert!(sent.borrow().is_empty());
    assert_eq!(client.drive_select(0)?.id, 0);
    assert_eq!(client.drive_select(GROUP)?.id, GROUP);
    assert_eq!(fs::read(path)?, b"broken");
    Ok(())
}

#[test]
fn cold_scheduled_topics_are_rechecked_by_id_including_general() -> Result<()> {
    for n in [1, 2, 3] {
        for closed in [true, false] {
            let mut selected = topic(n);
            selected["info"]["is_closed"] = json!(closed);
            let (mut client, sent) = fake(vec![
                supergroup(),
                forum(),
                listing(&[1, 2, 3], 0),
                json!({"@type":"error","code":400,"message":"Chat not found"}),
                json!({"@type":"chats","total_count":1,"chat_ids":[GROUP]}),
                supergroup(),
                forum(),
                selected,
            ]);
            let target = client
                .drive_topics(GROUP, false)?
                .into_iter()
                .find(|t| t.topic_id == n)
                .unwrap();
            let result = client.with_drive_target_info(target.id, |session, live| {
                live.require_write()?;
                assert_eq!(session.drive_target_id(), target.id);
                assert_eq!((live.group_id, live.topic_id), (GROUP, n));
                Ok(())
            });
            assert_eq!(result.is_err(), closed, "{result:?}");
            assert_eq!(client.drive_target_id(), 0);
            let calls = sent.borrow();
            assert_eq!(calls.iter().filter(|q| kind(q) == "getChats").count(), 1);
            assert!(calls.iter().all(|q| kind(q).starts_with("get")));
            assert_eq!(calls.last().unwrap()["forum_topic_id"], n);
        }
    }
    Ok(())
}

#[test]
fn general_keeps_its_topic_but_omits_the_empty_query_document_filter() -> Result<()> {
    // TDLib 1.8.71 returned no rows with this combination even when the
    // document was visible in the history and in a nonempty filename search.
    for (n, term) in [(1, ""), (1, "report"), (2, "")] {
        let (mut client, sent) = fake(vec![
            supergroup(),
            forum(),
            listing(&[1, 2], 0),
            supergroup(),
            forum(),
            topic(n),
            supergroup(),
            forum(),
            topic(n),
            json!({"@type":"foundChatMessages","messages":[tagged(79,1),tagged(78,2),post()],"next_from_message_id":0}),
        ]);
        let target = client.drive_topics(GROUP, false)?[(n - 1) as usize].clone();
        client.drive_select(target.id)?;
        let result = client.drive_search(None, term)?;
        assert_eq!(result.files.len(), 1);
        assert_eq!(result.files[0].id, 80 - i64::from(n));
        let sent = sent.borrow();
        let request = sent.last().unwrap();
        assert_eq!(kind(request), "searchChatMessages");
        assert_eq!(request["chat_id"], GROUP);
        assert_eq!(
            request["topic_id"],
            json!({"@type":"messageTopicForum","forum_topic_id":n})
        );
        assert_eq!(request["query"], term);
        if n == 1 && term.is_empty() {
            assert!(
                request["filter"].is_null(),
                "General drops documents with the empty search filter"
            );
        } else {
            assert_eq!(kind(&request["filter"]), "searchMessagesFilterDocument");
        }
    }
    Ok(())
}

#[test]
fn general_catalog_paginates_past_text_and_filters_neighbors_and_other_authors() -> Result<()> {
    let boundary = 8 << 20;
    let mut text = tagged(11 << 20, 1);
    text["content"] = json!({"@type":"messageText","text":{"text":"report"}});
    let mut other = tagged(6 << 20, 1);
    other["sender_id"]["user_id"] = json!(ME + 1);
    for own in [false, true] {
        let (mut client, sent) = fake(vec![
            supergroup(),
            forum(),
            listing(&[1], 0),
            supergroup(),
            forum(),
            topic(1),
            supergroup(),
            forum(),
            topic(1),
            json!({"@type":"foundChatMessages","messages":[text,tagged(10<<20,2),post()],"next_from_message_id":boundary}),
            supergroup(),
            forum(),
            topic(1),
            json!({"@type":"foundChatMessages","messages":[tagged(7<<20,1),other,tagged(5<<20,2)],"next_from_message_id":0}),
        ]);
        let target = client.drive_topics(GROUP, false)?[0].id;
        client.drive_select(target)?;
        let first = client.drive_catalog(None, "", own)?;
        assert!(first.files.is_empty());
        assert_eq!(first.next, Some(boundary));
        let last = client.drive_catalog(first.next, "", own)?;
        assert_eq!(last.next, None);
        assert_eq!(last.files.len(), if own { 1 } else { 2 });
        assert!(last.files.iter().all(|f| f.chat_id == target));
        assert_eq!(last.files[0].id, 7 << 20);
        assert!(last.files[0].mine);
        if !own {
            assert!(!last.files[1].mine && last.files[1].caption.is_empty());
        }
        let sent = sent.borrow();
        let requests: Vec<_> = sent
            .iter()
            .filter(|q| kind(q) == "searchChatMessages")
            .collect();
        assert_eq!(requests.len(), 2);
        assert_eq!(requests[1]["from_message_id"], boundary);
        assert!(requests.iter().all(|r| r["chat_id"] == GROUP
            && r["topic_id"]["forum_topic_id"] == 1
            && r["filter"].is_null()));
    }
    Ok(())
}
