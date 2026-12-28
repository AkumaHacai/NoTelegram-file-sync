use super::*;

mod forum;

const GROUP: i64 = -1_000_000_000_011;
const CAPTION: &str = "#TFS1 folder/file";
const WRAPPED: &str = "Backup-1234567890abcdef1234567890abcdef.tfswrapped";

fn wrapped(id: i64) -> Value {
    let mut m = message(id);
    m["content"]["document"]["file_name"] = json!(WRAPPED);
    m["content"]["document"]["document"]["size"] = json!(152);
    m
}

#[test]
fn wrapped_key_uses_saved_without_changing_group_and_only_downloads_exact_own_original()
-> Result<()> {
    let dir = tempfile::tempdir()?;
    let path = dir.path().join(WRAPPED);
    let dest = dir.path().join("download");
    let mut bytes = [0u8; 152];
    bytes[..8].copy_from_slice(b"TFSWRP01");
    fs::write(&path, bytes)?;
    let mut loaded = complete(&path);
    loaded["size"] = json!(152);
    let mut foreign = wrapped(81);
    foreign["sender_id"]["user_id"] = json!(456);
    let mut forwarded = wrapped(80);
    forwarded["forward_info"] = json!({"@type":"messageForwardInfo"});
    let mut wrong_name = wrapped(79);
    wrong_name["content"]["document"]["file_name"] = json!(format!("{WRAPPED}.txt"));
    let mut oversized = wrapped(78);
    oversized["content"]["document"]["document"]["size"] = json!(153);
    let (mut client, sent) = fake(vec![
        supergroup(),
        admin(),
        supergroup(),
        admin(),
        json!({"@type":"optionValueBoolean","value":false}),
        saved(),
        json!({"@type":"message","chat_id":ME,"id":2}),
        json!({"@type":"updateMessageSendSucceeded","old_message_id":2,"message":wrapped(77)}),
        supergroup(),
        admin(),
        saved(),
        json!({"@type":"foundChatMessages","messages":[foreign,forwarded,wrong_name,oversized],"next_from_message_id":77}),
        saved(),
        json!({"@type":"foundChatMessages","messages":[wrapped(77)],"next_from_message_id":0}),
        saved(),
        wrapped(77),
        saved(),
        loaded,
        saved(),
        supergroup(),
        member(),
    ]);
    client.drive_select(GROUP)?;
    let result = client.drive_send_wrapped(true, &path, &bytes)?;
    assert!(result.mine);
    assert_eq!(result.chat_id, 0);
    assert_eq!(client.drive_target_id(), GROUP);
    client.drive_fetch_wrapped(true, WRAPPED, None, &dest)?;
    assert_eq!(fs::read(dest)?, bytes);
    assert!(
        client
            .drive_fetch_wrapped(true, WRAPPED, Some(77), &dir.path().join("denied"))
            .is_err()
    );
    assert_eq!(client.drive_target_id(), GROUP);
    let sent = sent.borrow();
    assert!(
        sent.iter()
            .filter(|q| matches!(kind(q), "sendMessage" | "searchChatMessages" | "getMessage"))
            .all(|q| q["chat_id"] == ME)
    );
    assert!(
        sent.iter()
            .filter(|q| kind(q) == "searchChatMessages")
            .all(|q| q["query"] == WRAPPED)
    );
    assert_eq!(
        sent.iter().find(|q| kind(q) == "getMessage").unwrap()["message_id"],
        77
    );
    assert_eq!(sent.iter().filter(|q| kind(q) == "downloadFile").count(), 1);
    Ok(())
}

#[test]
fn backup_receipt_rejects_foreign_and_forwarded_parts_and_keeps_the_selected_chat() -> Result<()> {
    let name = "Backup-1234567890abcdef1234567890abcdef-0001.tfspart";
    let mut original = message(32);
    original["chat_id"] = json!(GROUP);
    original["content"]["document"]["file_name"] = json!(name);
    let mut foreign = original.clone();
    foreign["sender_id"]["user_id"] = json!(456);
    let mut forwarded = original.clone();
    forwarded["forward_info"] = json!({"@type":"messageForwardInfo"});
    let mut elsewhere = original.clone();
    elsewhere["chat_id"] = json!(ME);
    let (mut client, sent) = fake(vec![
        supergroup(),
        admin(),
        supergroup(),
        admin(),
        json!({"@type":"foundChatMessages","messages":[foreign,forwarded,elsewhere],"next_from_message_id":32}),
        supergroup(),
        admin(),
        json!({"@type":"foundChatMessages","messages":[original],"next_from_message_id":0}),
        supergroup(),
        admin(),
        original,
        supergroup(),
        admin(),
        saved(),
        json!({"@type":"foundChatMessages","messages":[wrapped(77)],"next_from_message_id":0}),
    ]);
    client.drive_select(GROUP)?;
    assert!(client.drive_backup_receipt(true, name, None).is_err());
    let found = client.drive_backup_receipt(false, name, None)?.unwrap();
    assert_eq!(found.chat_id, GROUP);
    assert_eq!(found.id, 32);
    assert!(found.mine);
    assert_eq!(
        client.drive_backup_receipt(false, name, Some(32))?,
        Some(found)
    );
    let key = client.drive_backup_receipt(true, WRAPPED, None)?.unwrap();
    assert_eq!((key.chat_id, key.id), (0, 77));
    assert_eq!(client.drive_target_id(), GROUP);
    let requests = sent.borrow();
    assert!(!requests.iter().any(|q| kind(q) == "sendMessage"));
    let pages: Vec<_> = requests
        .iter()
        .filter(|q| kind(q) == "searchChatMessages")
        .collect();
    assert_eq!(pages.len(), 3);
    assert!(
        pages
            .iter()
            .take(2)
            .all(|q| q["chat_id"] == GROUP && q["query"] == name)
    );
    assert_eq!(pages[2]["chat_id"], ME);
    Ok(())
}

#[test]
fn confirmed_key_id_does_not_depend_on_search_indexing() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let source = dir.path().join("key");
    let dest = dir.path().join("copy");
    fs::write(&source, [7u8; 152])?;
    let mut loaded = complete(&source);
    loaded["size"] = json!(152);
    let (mut client, sent) = fake(vec![
        supergroup(),
        admin(),
        supergroup(),
        admin(),
        saved(),
        wrapped(77),
        saved(),
        loaded,
        saved(),
    ]);
    client.cache = dir.path().canonicalize()?;
    client.drive_select(GROUP)?;
    client.drive_fetch_wrapped(true, WRAPPED, Some(77), &dest)?;
    assert_eq!(fs::read(dest)?, [7u8; 152]);
    assert_eq!(client.drive_target_id(), GROUP);
    let sent = sent.borrow();
    assert!(!sent.iter().any(|q| kind(q) == "searchChatMessages"));
    let lookup = sent.iter().find(|q| kind(q) == "getMessage").unwrap();
    assert_eq!(lookup["chat_id"], ME);
    assert_eq!(lookup["message_id"], 77);
    Ok(())
}

#[test]
fn stale_key_id_falls_back_to_exact_name_without_downloading_the_hint() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let source = dir.path().join("key");
    fs::write(&source, [7u8; 152])?;
    let mut loaded = complete(&source);
    loaded["size"] = json!(152);
    let mut other = wrapped(80);
    other["chat_id"] = json!(GROUP);
    let mut foreign = wrapped(80);
    foreign["sender_id"]["user_id"] = json!(567);
    let mut wrong_name = wrapped(80);
    wrong_name["content"]["document"]["file_name"] = json!(format!("old-{WRAPPED}"));
    let mut wrong_size = wrapped(80);
    wrong_size["content"]["document"]["document"]["size"] = json!(151);
    let missing = json!({"@type":"error","code":404,"message":"Not Found"});
    for (i, hint) in [other, foreign, wrong_name, wrong_size, missing]
        .into_iter()
        .enumerate()
    {
        let (mut client, sent) = fake(vec![
            saved(),
            hint,
            saved(),
            json!({"@type":"foundChatMessages","messages":[wrapped(77)],"next_from_message_id":0}),
            saved(),
            wrapped(77),
            saved(),
            loaded.clone(),
            saved(),
        ]);
        client.cache = dir.path().canonicalize()?;
        let dest = dir.path().join(i.to_string());
        client.drive_fetch_wrapped(false, WRAPPED, Some(80), &dest)?;
        assert_eq!(fs::read(dest)?, [7u8; 152]);
        let sent = sent.borrow();
        assert_eq!(sent[1]["message_id"], 80);
        assert_eq!(sent[3]["query"], WRAPPED);
        assert_eq!(sent[5]["message_id"], 77);
        assert_eq!(sent.iter().filter(|q| kind(q) == "downloadFile").count(), 1);
    }
    Ok(())
}

#[test]
fn group_discovery_continues_after_unavailable_entries_and_stops_on_rate_limit() -> Result<()> {
    let basic = chat(-7, json!({"@type":"chatTypeBasicGroup","basic_group_id":7}));
    let owner = json!({"@type":"basicGroup","id":7,"is_active":true,"status":{"@type":"chatMemberStatusCreator","is_member":true,"is_anonymous":false}});
    let list = vec![
        saved(),
        json!({"@type":"chats","total_count":3,"chat_ids":[-8,-7,GROUP]}),
        json!({"@type":"error","code":404,"message":"Chat not found"}),
        basic.clone(),
        owner.clone(),
        supergroup(),
        admin(),
        json!({"@type":"chats","total_count":0,"chat_ids":[]}),
        basic,
        owner,
    ];
    let (mut limited, _) = fake(
        [
            list.clone(),
            vec![json!({"@type":"error","code":429,"message":"FLOOD_WAIT_2"})],
        ]
        .concat(),
    );
    assert!(limited.drive_used_chats(&[]).is_err());
    let (mut client, _) = fake(
        [
            list,
            vec![
                json!({"@type":"error","code":403,"message":"CHANNEL_PRIVATE"}),
                supergroup(),
                admin(),
                json!({"@type":"foundChatMessages","messages":[post()],"next_from_message_id":0}),
            ],
        ]
        .concat(),
    );
    let result = client.drive_used_chats(&[])?;
    assert_eq!(result.checked, [-7, GROUP]);
    assert_eq!(result.recent.len(), 1);
    assert_eq!(result.recent[0].0.id, GROUP);
    Ok(())
}

#[test]
fn used_chats_skips_known_groups_and_returns_only_own_originals_without_selecting() -> Result<()> {
    let mut foreign = post();
    foreign["id"] = json!(78);
    foreign["sender_id"]["user_id"] = json!(345);
    let mut forwarded = post();
    forwarded["id"] = json!(79);
    forwarded["forward_info"] = json!({"@type":"messageForwardInfo"});
    let (mut client, sent) = fake(vec![
        saved(),
        json!({"@type":"chats","total_count":3,"chat_ids":[-7,44,GROUP]}),
        chat(-7, json!({"@type":"chatTypeBasicGroup","basic_group_id":7})),
        json!({"@type":"basicGroup","id":7,"is_active":true,"status":{"@type":"chatMemberStatusCreator","is_member":true,"is_anonymous":false}}),
        supergroup(),
        admin(),
        json!({"@type":"chats","total_count":0,"chat_ids":[]}),
        supergroup(),
        admin(),
        json!({"@type":"foundChatMessages","messages":[forwarded,foreign,post()],"next_from_message_id":5}),
    ]);
    let used = client.drive_used_chats(&[-7])?;
    assert_eq!(client.drive_target_id(), 0);
    assert_eq!(used.checked, [GROUP]);
    assert!(!used.partial);
    assert_eq!(used.recent.len(), 1);
    let (target, files) = &used.recent[0];
    assert_eq!(target.id, GROUP);
    assert_eq!(files.len(), 1);
    assert!(files[0].mine);
    assert_eq!(files[0].id, 77);
    let sent = sent.borrow();
    let queries = sent
        .iter()
        .filter(|q| kind(q) == "searchChatMessages")
        .collect::<Vec<_>>();
    assert_eq!(queries.len(), 1);
    assert_eq!(queries[0]["sender_id"]["user_id"], ME);
    assert_eq!(queries[0]["chat_id"], GROUP);
    Ok(())
}

fn chat(id: i64, ty: Value) -> Value {
    json!({
        "@type":"chat","id":id,"type":ty,"title":"Документы",
        "chat_lists":[{"@type":"chatListMain"}],"message_auto_delete_time":0,
        "has_protected_content":false,"permissions":{"@type":"chatPermissions","can_send_documents":true}
    })
}

fn supergroup() -> Value {
    chat(
        GROUP,
        json!({"@type":"chatTypeSupergroup","supergroup_id":11,"is_channel":false}),
    )
}

fn admin() -> Value {
    json!({"@type":"supergroup","id":11,"is_channel":false,"is_forum":false,"is_direct_messages_group":false,
        "is_broadcast_group":false,"paid_message_star_count":0,
        "status":{"@type":"chatMemberStatusAdministrator",
            "rights":{"@type":"chatAdministratorRights","is_anonymous":false}}})
}

fn member() -> Value {
    let mut group = admin();
    group["status"] = json!({"@type":"chatMemberStatusMember"});
    group
}

fn captioned(id: i64) -> Value {
    let mut m = message(id);
    m["content"]["caption"] = json!({"@type":"formattedText","text":CAPTION});
    m
}

fn post() -> Value {
    let mut m = captioned(77);
    m["chat_id"] = json!(GROUP);
    m
}

fn private_chat(channel: bool) -> (Value, Value) {
    let mut chat = supergroup();
    chat["type"]["is_channel"] = json!(channel);
    chat["message_sender_id"] = json!({"@type":"messageSenderUser","user_id":ME});
    let mut owner = admin();
    owner["status"] =
        json!({"@type":"chatMemberStatusCreator","is_member":true,"is_anonymous":false});
    owner["is_channel"] = json!(channel);
    owner["sign_messages"] = json!(channel);
    owner["show_message_sender"] = json!(channel);
    owner["has_location"] = json!(false);
    owner["has_linked_chat"] = json!(false);
    (chat, owner)
}

#[test]
fn create_private_then_select_and_send_as_account_only() -> Result<()> {
    for channel in [false, true] {
        let dir = tempfile::tempdir()?;
        let path = dir.path().join(NAME);
        fs::write(&path, b"abc")?;
        let (chat, owner) = private_chat(channel);
        let mut fresh = chat.clone();
        fresh["message_sender_id"] = Value::Null;
        let mut replies = vec![fresh];
        if channel {
            let mut unsigned = owner.clone();
            unsigned["sign_messages"] = json!(false);
            unsigned["show_message_sender"] = json!(false);
            replies.push(unsigned);
            replies.extend([json!({"@type":"ok"}), json!({"@type":"ok"})]);
        }
        let mut public = owner.clone();
        public["usernames"] = json!({"active_usernames":["published"]});
        let mut transferred = owner.clone();
        transferred["status"] = admin()["status"].clone();
        transferred["status"]["rights"]["can_post_messages"] = json!(true);
        let mut sent_post = post();
        sent_post["is_channel_post"] = json!(channel);
        replies.extend([
            chat.clone(),
            owner.clone(),
            chat.clone(),
            owner.clone(),
            json!({"@type":"optionValueBoolean","value":false}),
            chat.clone(),
            owner.clone(),
            json!({"@type":"message","chat_id":GROUP,"id":2}),
            json!({"@type":"updateMessageSendSucceeded","old_message_id":2,"message":sent_post}),
            chat.clone(),
            owner,
            sent_post,
            chat.clone(),
            public,
            chat,
            transferred,
        ]);
        let (mut client, sent) = fake(replies);
        client.cache = dir.path().join("cache");
        let target = client.drive_create_private(" Документы ", channel)?;
        assert_eq!(target.id, GROUP);
        assert_eq!(
            target.kind,
            if channel { "private_channel" } else { "group" }
        );
        assert_eq!(client.drive_target_id(), 0);
        {
            let requests = sent.borrow();
            assert_eq!(requests.len(), if channel { 6 } else { 3 });
            assert_eq!(kind(&requests[0]), "createNewSupergroupChat");
            assert_eq!(requests[0]["is_channel"], channel);
            assert_eq!(requests[0]["title"], "Документы");
            assert_eq!(requests[0]["message_auto_delete_time"], 0);
            assert!(requests[0]["location"].is_null());
            if channel {
                assert_eq!(kind(&requests[1]), "getSupergroup");
                assert_eq!(kind(&requests[2]), "toggleSupergroupSignMessages");
                assert_eq!(requests[2]["show_message_sender"], true);
                assert_eq!(kind(&requests[3]), "setChatMessageSender");
                assert_eq!(requests[3]["message_sender_id"]["user_id"], ME);
            }
        }
        assert_eq!(client.drive_select(GROUP)?, target);
        let file = client.drive_send_caption(&path, CAPTION)?;
        assert!(file.mine);
        assert_eq!(client.drive_info(77)?, file);
        assert!(client.drive_validate_target().is_err());
        assert!(client.drive_validate_target().is_err());
        let requests = sent.borrow();
        let mut writes = requests.iter().filter(|q| kind(q) == "sendMessage");
        assert_eq!(writes.next().unwrap()["chat_id"], GROUP);
        assert!(writes.next().is_none());
    }
    Ok(())
}

#[test]
fn existing_private_channel_requires_posting_as_self_and_rechecks_rights() -> Result<()> {
    let (chat, mut group) = private_chat(true);
    group["status"] = admin()["status"].clone();
    group["status"]["rights"]["can_post_messages"] = json!(true);
    let mut revoked = group.clone();
    revoked["status"]["rights"]["can_post_messages"] = json!(false);
    let mut public = group.clone();
    public["usernames"] = json!({"active_usernames":["published"]});
    let mut anonymous = group.clone();
    anonymous["status"]["rights"]["is_anonymous"] = json!(true);
    let (mut client, sent) = fake(vec![
        chat.clone(),
        group.clone(),
        chat.clone(),
        revoked,
        chat.clone(),
        public,
        chat,
        anonymous,
    ]);
    let dir = tempfile::tempdir()?;
    client.cache = dir.path().join("cache");
    assert_eq!(client.drive_select(GROUP)?.kind, "private_channel");
    assert!(client.drive_validate_target().is_err());
    assert!(client.drive_select(GROUP).is_err());
    assert!(client.drive_select(GROUP).is_err());
    assert!(
        sent.borrow()
            .iter()
            .all(|q| matches!(kind(q), "getChat" | "getSupergroup"))
    );
    Ok(())
}

#[test]
fn scheduled_target_probe_is_scoped_and_never_switches_the_active_library() -> Result<()> {
    let (chat, owner) = private_chat(false);
    let (mut client, sent) = fake(vec![chat, owner]);
    let previous = client.drive_target_id();
    let checked = client.with_drive_target_info(GROUP, |session, target| {
        target.require_write()?;
        assert_eq!(session.drive_target_id(), GROUP);
        Ok(target.id)
    })?;
    assert_eq!(checked, GROUP);
    assert_eq!(client.drive_target_id(), previous);
    assert_eq!(
        sent.borrow().iter().map(kind).collect::<Vec<_>>(),
        ["getChat", "getSupergroup"]
    );
    Ok(())
}

// Review: the first chat list may fail after login. The scheduled probe must
// warm the list for any saved group, not only for groups created by NoTFS.
#[test]
fn review_scheduled_probe_survives_a_cold_directory() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let (chat, owner) = private_chat(false);
    let (mut client, sent) = fake(vec![
        json!({"@type":"error","code":400,"message":"Chat not found"}),
        json!({"@type":"chats","total_count":1,"chat_ids":[GROUP]}),
        chat,
        owner,
    ]);
    client.cache = dir.path().join("cache");
    let checked = client.with_drive_target_info(GROUP, |_, target| Ok(target.id))?;
    assert_eq!(checked, GROUP);
    assert_eq!(
        sent.borrow().iter().map(kind).collect::<Vec<_>>(),
        ["getChat", "getChats", "getChat", "getSupergroup"]
    );
    Ok(())
}

#[test]
fn newly_created_group_can_join_a_late_chat_list_without_creating_twice() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let (chat, owner) = private_chat(false);
    let mut unlisted = chat.clone();
    unlisted["chat_lists"] = json!([]);
    let page = json!({"@type":"chats","total_count":1,"chat_ids":[GROUP]});
    let (mut client, sent) = fake(vec![
        unlisted.clone(),
        unlisted,
        page.clone(),
        chat.clone(),
        owner.clone(),
        json!({"@type":"error","code":400,"message":"Chat not found"}),
        page,
        chat,
        owner,
    ]);
    client.cache = dir.path().join("cache");
    let created = client.drive_create_private("Документы", false)?;
    assert_eq!(created.id, GROUP);
    assert_eq!(client.drive_target_id(), 0);
    assert_eq!(client.drive_select(GROUP)?.id, GROUP);
    let calls = sent.borrow();
    let operations: Vec<_> = calls.iter().map(kind).collect();
    assert_eq!(
        operations,
        [
            "createNewSupergroupChat",
            "getChat",
            "getChats",
            "getChat",
            "getSupergroup",
            "getChat",
            "getChats",
            "getChat",
            "getSupergroup"
        ]
    );
    for call in calls.iter().filter(|q| kind(q) == "getChat") {
        assert_eq!(call["chat_id"], GROUP);
    }
    Ok(())
}

#[test]
fn late_chat_list_never_grants_write_access_or_retries_denied_requests() -> Result<()> {
    let (chat, mut owner) = private_chat(false);
    owner["usernames"] = json!({"active_usernames":["published"]});
    let mut unlisted = chat.clone();
    unlisted["chat_lists"] = json!([]);
    let page = json!({"@type":"chats","total_count":1,"chat_ids":[GROUP]});
    for after in [vec![unlisted.clone()], vec![chat.clone(), owner]] {
        let dir = tempfile::tempdir()?;
        let mut replies = vec![chat.clone(), unlisted.clone(), page.clone()];
        replies.extend(after);
        let (mut client, sent) = fake(replies);
        client.cache = dir.path().join("cache");
        assert!(client.drive_create_private("Документы", false).is_err());
        assert_eq!(client.drive_target_id(), 0);
        let calls = sent.borrow();
        assert_eq!(calls.iter().filter(|q| kind(q) == "getChats").count(), 1);
        assert!(calls[1..].iter().all(|q| kind(q).starts_with("get")));
    }
    for code in [403, 429, 500] {
        let dir = tempfile::tempdir()?;
        let (mut client, sent) = fake(vec![
            chat.clone(),
            json!({"@type":"error","code":code,"message":"denied"}),
        ]);
        client.cache = dir.path().join("cache");
        assert!(client.drive_create_private("Документы", false).is_err());
        assert_eq!(sent.borrow().len(), 2);
    }
    Ok(())
}

#[test]
fn failed_creation_never_retries_or_redirects_uploads() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let (mut client, sent) = fake(vec![
        json!({"@type":"error","code":500,"message":"timeout"}),
    ]);
    client.cache = dir.path().join("cache");
    for title in [" ", "bad\nname", "a\u{202e}b", &"📁".repeat(65)] {
        assert!(client.drive_create_private(title, false).is_err());
    }
    assert!(sent.borrow().is_empty());
    assert!(client.drive_create_private("Документы", true).is_err());
    assert_eq!(sent.borrow().len(), 1);
    assert_eq!(client.drive_target_id(), 0);
    let (chat, mut owner) = private_chat(true);
    owner["status"] = admin()["status"].clone();
    let (mut client, sent) = fake(vec![chat.clone(), owner]);
    client.cache = dir.path().join("cache");
    assert!(client.drive_create_private("Документы", true).is_err());
    assert_eq!(sent.borrow().len(), 2);
    let mut anonymous = chat;
    anonymous["message_sender_id"] = json!({"@type":"messageSenderChat","chat_id":GROUP});
    let (mut client, _) = fake(vec![anonymous]);
    assert!(client.drive_select(GROUP).is_err());
    for field in [
        "sign_messages",
        "show_message_sender",
        "has_linked_chat",
        "has_location",
    ] {
        let (chat, mut owner) = private_chat(true);
        owner[field] = json!(field.starts_with("has_"));
        let (mut client, _) = fake(vec![chat, owner]);
        assert!(client.drive_select(GROUP).is_err());
    }
    Ok(())
}

#[test]
fn lists_only_saved_and_managed_groups_skipping_private_ids_before_lookup() -> Result<()> {
    let mut archived = supergroup();
    archived["chat_lists"] = json!([{"@type":"chatListArchive"}]);
    let (mut client, sent) = fake(vec![
        saved(),
        json!({"@type":"chats","total_count":8,"chat_ids":[ME,-99,-7,55,-66,-8,777000,44]}),
        chat(
            -99,
            json!({"@type":"chatTypeSupergroup","supergroup_id":99,"is_channel":true}),
        ),
        chat(-7, json!({"@type":"chatTypeBasicGroup","basic_group_id":7})),
        json!({"@type":"basicGroup","id":7,"is_active":true,
            "status":{"@type":"chatMemberStatusCreator","is_member":true,"is_anonymous":false}}),
        chat(-66, json!({"@type":"chatTypeSecret"})),
        chat(-8, json!({"@type":"chatTypeBasicGroup","basic_group_id":8})),
        json!({"@type":"basicGroup","id":8,"is_active":true,"status":{"@type":"chatMemberStatusMember"}}),
        json!({"@type":"chats","total_count":2,"chat_ids":[-7,GROUP]}),
        archived,
        admin(),
    ]);
    let targets = client.drive_targets()?;
    assert_eq!(
        targets
            .iter()
            .map(|t| (t.id, t.kind.as_str()))
            .collect::<Vec<_>>(),
        [(0, "saved"), (-7, "group"), (GROUP, "group")]
    );
    assert_eq!(client.drive_target_id(), 0);
    let sent = sent.borrow();
    assert!(sent.iter().all(|q| matches!(
        kind(q),
        "getChats" | "getChat" | "getSupergroup" | "getBasicGroup"
    )));
    assert!(
        sent.iter()
            .skip(1)
            .filter(|q| kind(q) == "getChat")
            .all(|q| q["chat_id"].as_i64().unwrap() < 0)
    );
    Ok(())
}

#[test]
fn direct_selection_does_not_bypass_chat_type_listing_or_sender_checks() {
    let (mut client, sent) = fake(vec![]);
    for id in [ME, 44, 777000, i64::MAX] {
        assert!(client.drive_select(id).is_err());
    }
    assert!(sent.borrow().is_empty());
    let mut blocked = Vec::new();
    for (field, value) in [
        ("has_protected_content", json!(true)),
        ("chat_lists", json!([])),
        ("message_auto_delete_time", json!(30)),
        ("type", json!({"@type":"chatTypePrivate","user_id":44})),
        ("type", json!({"@type":"chatTypeSecret"})),
        (
            "type",
            json!({"@type":"chatTypeSupergroup","supergroup_id":11,"is_channel":true}),
        ),
        (
            "message_sender_id",
            json!({"@type":"messageSenderChat","chat_id":GROUP}),
        ),
        (
            "message_sender_id",
            json!({"@type":"messageSenderChat","chat_id":GROUP-1}),
        ),
        (
            "message_sender_id",
            json!({"@type":"messageSenderUser","user_id":77}),
        ),
    ] {
        let mut target = supergroup();
        target[field] = value;
        blocked.push(target);
    }
    let count = blocked.len();
    let (mut client, sent) = fake(blocked);
    for _ in 0..count {
        assert!(client.drive_select(GROUP).is_err());
        assert_eq!(client.drive_target_id(), 0);
    }
    assert_eq!(sent.borrow().len(), count);
    assert!(sent.borrow().iter().all(|q| kind(q) == "getChat"));
}

#[test]
fn rejects_unapproved_roles_and_nonstandard_supergroups_even_for_administrators() {
    let mut blocked = Vec::new();
    for (field, value) in [
        ("is_channel", json!(true)),
        ("is_broadcast_group", json!(true)),
        ("is_direct_messages_group", json!(true)),
        ("paid_message_star_count", json!(10)),
        ("status", json!({"@type":"chatMemberStatusMember"})),
        (
            "status",
            json!({"@type":"chatMemberStatusRestricted","is_member":true}),
        ),
        (
            "status",
            json!({"@type":"chatMemberStatusCreator","is_member":false,"is_anonymous":false}),
        ),
        (
            "status",
            json!({"@type":"chatMemberStatusCreator","is_member":true,"is_anonymous":true}),
        ),
        (
            "status",
            json!({"@type":"chatMemberStatusAdministrator","rights":{"@type":"chatAdministratorRights","is_anonymous":true}}),
        ),
        ("status", json!({"@type":"chatMemberStatusAdministrator"})),
    ] {
        let mut group = admin();
        group[field] = value;
        blocked.extend([supergroup(), group]);
    }
    let count = blocked.len();
    let (mut client, sent) = fake(blocked);
    for _ in 0..count / 2 {
        assert!(client.drive_select(GROUP).is_err());
        assert_eq!(client.drive_target_id(), 0);
    }
    assert_eq!(sent.borrow().len(), count);
}

#[test]
fn changing_target_isolates_messages_and_receipts_but_archive_stays_in_saved() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let path = dir.path().join(NAME);
    let copy = dir.path().join("copy");
    fs::write(&path, b"abc")?;
    let (mut client, sent) = fake(vec![
        supergroup(),
        admin(),
        json!({"@type":"optionValueBoolean","value":false}),
        supergroup(),
        admin(),
        json!({"@type":"message","chat_id":GROUP,"id":2}),
        json!({"@type":"updateMessageSendSucceeded","old_message_id":2,"message":post()}),
        supergroup(),
        admin(),
        json!({"@type":"foundChatMessages","messages":[post(),message(77)],"next_from_message_id":0}),
        supergroup(),
        admin(),
        post(),
        supergroup(),
        admin(),
        post(),
        supergroup(),
        admin(),
        complete(&path),
        supergroup(),
        admin(),
        json!({"@type":"messages","messages":[]}),
        saved(),
        saved(),
        message(77),
        saved(),
        message(77),
        saved(),
        complete(&path),
    ]);
    assert_eq!(client.drive_select(GROUP)?.kind, "group");
    assert!(client.drive_sync_page(None).is_err());
    let file = client.drive_send_caption(&path, CAPTION)?;
    assert_eq!(file.chat_id, GROUP);
    assert_eq!(
        client.drive_receipt(&file),
        Some(blake3::hash(b"abc").to_string())
    );
    assert_eq!(client.drive_page(None)?.files, std::slice::from_ref(&file));
    assert_eq!(client.drive_info(77)?, file);
    client.drive_download(&file, &copy)?;
    assert_eq!(fs::read(copy)?, b"abc");
    assert!(client.documents("tfs-")?.is_empty());
    assert_eq!(client.drive_select(0)?.kind, "saved");
    assert_eq!(client.drive_receipt(&file), None);
    let other = dir.path().join("other");
    assert!(client.drive_download(&file, &other).is_err());
    let saved = client.drive_info(77)?;
    assert_eq!(saved.chat_id, 0);
    // Same ID and unique_id in another chat cannot authorize a local file.
    assert!(client.drive_download(&saved, &other).is_err());
    assert!(!other.exists());
    let sent = sent.borrow();
    assert_eq!(sent[5]["input_message_content"]["caption"]["text"], CAPTION);
    assert_eq!(sent[5]["chat_id"], GROUP);
    assert_eq!(
        sent.iter().find(|q| kind(q) == "getChatHistory").unwrap()["chat_id"],
        ME
    );
    Ok(())
}

#[test]
fn revoked_role_blocks_validation_search_listing_reads_download_and_upload_without_fallback()
-> Result<()> {
    let dir = tempfile::tempdir()?;
    let path = dir.path().join(NAME);
    fs::write(&path, b"abc")?;
    let (mut client, sent) = fake(vec![
        supergroup(),
        admin(),
        supergroup(),
        member(),
        supergroup(),
        member(),
        supergroup(),
        member(),
        supergroup(),
        member(),
        supergroup(),
        member(),
        json!({"@type":"optionValueBoolean","value":false}),
        supergroup(),
        member(),
    ]);
    client.drive_select(GROUP)?;
    let file = client.drive_document(GROUP, &post()).unwrap();
    assert!(client.drive_validate_target().is_err());
    assert!(client.drive_page(None).is_err());
    assert!(client.drive_search(None, "Смета").is_err());
    assert!(client.drive_info(77).is_err());
    assert!(
        client
            .drive_download(&file, &dir.path().join("copy"))
            .is_err()
    );
    assert!(client.drive_send_caption(&path, &"📁".repeat(513)).is_err());
    assert!(client.drive_send(&path).is_err());
    assert_eq!(client.drive_target_id(), GROUP);
    let sent = sent.borrow();
    assert_eq!(sent.len(), 15);
    assert!(sent.iter().all(|q| match kind(q) {
        "getChat" => q["chat_id"] == GROUP,
        "getSupergroup" | "getOption" => true,
        _ => false,
    }));
    Ok(())
}

#[test]
fn role_loss_between_metadata_and_download_or_before_publication_blocks_copy() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let source = dir.path().join(NAME);
    let dest = dir.path().join("copy");
    fs::write(&source, b"abc")?;
    let (mut client, sent) = fake(vec![
        supergroup(),
        admin(),
        supergroup(),
        admin(),
        post(),
        supergroup(),
        member(),
        supergroup(),
        admin(),
        post(),
        supergroup(),
        admin(),
        complete(&source),
        supergroup(),
        member(),
    ]);
    client.cache = dir.path().canonicalize()?;
    client.drive_select(GROUP)?;
    let file = client.drive_document(GROUP, &post()).unwrap();
    assert!(client.drive_download(&file, &dest).is_err());
    assert!(!sent.borrow().iter().any(|q| kind(q) == "downloadFile"));
    assert!(client.drive_download(&file, &dest).is_err());
    assert_eq!(
        sent.borrow()
            .iter()
            .filter(|q| kind(q) == "downloadFile")
            .count(),
        1
    );
    assert!(!dest.exists());
    Ok(())
}

#[test]
fn cloud_group_lists_documents_without_sender_and_checks_plain_text_heads() -> Result<()> {
    let mut own = post();
    let cursor = 17 * FIRST_SERVER_MESSAGE;
    own["id"] = json!(cursor);
    let mut guest = own.clone();
    guest["sender_id"]["user_id"] = json!(777);
    let mut forwarded = own.clone();
    forwarded["forward_info"] = json!({"@type":"messageForwardInfo"});
    let docs = json!([guest, forwarded, message(77), own]);
    let (mut client, sent) = fake(vec![
        supergroup(),
        admin(),
        supergroup(),
        admin(),
        json!({"@type":"foundChatMessages","messages":docs,"next_from_message_id":cursor}),
        supergroup(),
        admin(),
        json!({"@type":"messages","messages":docs}),
        supergroup(),
        admin(),
        json!({"@type":"foundChatMessages","messages":[],"next_from_message_id":cursor}),
        supergroup(),
        admin(),
        json!({"@type":"foundChatMessages","messages":docs,"next_from_message_id":0}),
        supergroup(),
        member(),
    ]);
    client.drive_select(GROUP)?;
    let page = client.drive_own_page(None, "")?;
    assert_eq!(page.next, Some(cursor));
    assert_eq!(page.files.len(), 1);
    assert!(page.files[0].mine);
    assert_eq!(client.drive_recent()?, page.files);
    assert_eq!(client.drive_own_page(page.next, "")?.next, None);
    let query = "#TFSVersion1_17825792";
    assert_eq!(client.drive_own_page(None, query)?.files, page.files);
    assert!(client.drive_own_page(None, query).is_err());
    let sent = sent.borrow();
    let searches = sent
        .iter()
        .filter(|q| kind(q) == "searchChatMessages")
        .collect::<Vec<_>>();
    assert_eq!(searches.len(), 3);
    assert!(
        searches
            .iter()
            .all(|q| q["chat_id"] == GROUP && q["sender_id"].is_null())
    );
    assert_eq!(kind(&searches[0]["filter"]), "searchMessagesFilterDocument");
    assert_eq!(searches[0]["query"], "");
    assert_eq!(searches[1]["from_message_id"], cursor);
    assert_eq!(searches[2]["query"], query);
    assert!(searches[2]["filter"].is_null());
    let history = sent.iter().find(|q| kind(q) == "getChatHistory").unwrap();
    assert_eq!(history["chat_id"], GROUP);
    assert_eq!(history["from_message_id"], 0);
    assert_eq!(history["offset"], 0);
    assert_eq!(history["limit"], 50);
    assert_eq!(history["only_local"], false);
    Ok(())
}

#[test]
fn empty_basic_group_stops_at_terminal_boundaries_without_switching_chat() -> Result<()> {
    let basic = chat(-7, json!({"@type":"chatTypeBasicGroup","basic_group_id":7}));
    let owner = json!({"@type":"basicGroup","id":7,"is_active":true,"status":{"@type":"chatMemberStatusCreator","is_member":true,"is_anonymous":false}});
    for terminal in [0, 1, FIRST_SERVER_MESSAGE] {
        let (mut client, sent) = fake(vec![
            basic.clone(),
            owner.clone(),
            basic.clone(),
            owner.clone(),
            json!({"@type":"foundChatMessages","messages":[],"next_from_message_id":terminal}),
            basic.clone(),
            owner.clone(),
            json!({"@type":"messages","messages":[]}),
        ]);
        client.drive_select(-7)?;
        let page = client.drive_own_page(None, "")?;
        assert!(page.files.is_empty() && page.next.is_none());
        assert!(client.drive_recent()?.is_empty());
        assert!(
            sent.borrow()
                .iter()
                .filter(|q| matches!(kind(q), "searchChatMessages" | "getChatHistory"))
                .all(|q| q["chat_id"] == -7 && q["from_message_id"] == 0)
        );
    }
    Ok(())
}

#[test]
fn invalid_search_cursor_cannot_hide_older_heads_or_move_backwards() -> Result<()> {
    let cursor = 12 * FIRST_SERVER_MESSAGE;
    let earlier = message(cursor - FIRST_SERVER_MESSAGE);
    let (mut client, _) = fake(vec![
        saved(),
        json!({"@type":"foundChatMessages","messages":[earlier],"next_from_message_id":cursor}),
        saved(),
        json!({"@type":"foundChatMessages","messages":[],"next_from_message_id":cursor+FIRST_SERVER_MESSAGE}),
        saved(),
        json!({"@type":"foundChatMessages","messages":[message(cursor)],"next_from_message_id":cursor}),
    ]);
    for _ in 0..2 {
        assert!(
            client
                .drive_own_page(Some(cursor), "#TFSVersion1_1")
                .is_err()
        );
    }
    assert!(client.drive_own_page(Some(cursor), "")?.next.is_none());
    Ok(())
}

#[test]
fn cloud_errors_identify_the_operation_without_echoing_request_or_tdlib_data() {
    let sensitive = json!({"@type":"error","code":400,"message":"secret user 987654321"});
    let (mut client, _) = fake(vec![
        saved(),
        sensitive.clone(),
        saved(),
        sensitive.clone(),
        saved(),
        sensitive,
        saved(),
        json!({"@type":"error","code":400,"message":"INPUT_FILTER_INVALID"}),
    ]);
    for (failure, label) in [
        (
            client.drive_own_page(None, "").unwrap_err(),
            "список документов",
        ),
        (client.drive_recent().unwrap_err(), "историю чата"),
        (
            client.drive_own_page(None, "secret_123").unwrap_err(),
            "версии файла",
        ),
        (client.drive_own_page(None, "").unwrap_err(), "фильтры"),
    ] {
        let text = format!("{failure:#}");
        assert!(text.contains(label) && text.contains("TDLib 400"));
        assert!(!text.contains("secret") && !text.contains("987654321") && !text.contains("123"));
    }
}

#[test]
fn discovery_retries_unsupported_sender_filter_and_revalidates_ownership() -> Result<()> {
    let mut guest = post();
    guest["sender_id"]["user_id"] = json!(778);
    let (mut client, sent) = fake(vec![
        saved(),
        json!({"@type":"chats","total_count":1,"chat_ids":[GROUP]}),
        supergroup(),
        admin(),
        json!({"@type":"chats","total_count":0,"chat_ids":[]}),
        supergroup(),
        admin(),
        json!({"@type":"error","code":400,"message":"INPUT_FILTER_INVALID"}),
        supergroup(),
        admin(),
        json!({"@type":"foundChatMessages","messages":[guest, post()],"next_from_message_id":0}),
    ]);
    let used = client.drive_used_chats(&[])?;
    assert_eq!(used.recent.len(), 1);
    assert_eq!(used.recent[0].1.len(), 1);
    assert!(used.recent[0].1[0].mine);
    assert_eq!(client.drive_target_id(), 0);
    let sent = sent.borrow();
    assert_eq!(sent[7]["sender_id"]["user_id"], ME);
    assert_eq!(kind(&sent[9]), "getSupergroup");
    assert!(sent[10]["sender_id"].is_null());
    assert_eq!(sent[10]["chat_id"], GROUP);
    Ok(())
}

#[test]
fn search_uses_selected_group_and_paginates_matches_without_caption_prefix() -> Result<()> {
    let mut doc = message(32);
    doc["chat_id"] = json!(GROUP);
    doc["sender_id"]["user_id"] = json!(456);
    let page =
        json!({"@type":"foundChatMessages","next_from_message_id":31,"messages":[doc,message(32)]});
    let (mut client, sent) = fake(vec![
        supergroup(),
        admin(),
        supergroup(),
        admin(),
        page.clone(),
        supergroup(),
        admin(),
        page.clone(),
        supergroup(),
        admin(),
        page,
    ]);
    client.drive_select(GROUP)?;
    let result = client.drive_search(Some(33), "Смета")?;
    assert_eq!(result.next, Some(31));
    assert_eq!(result.files.len(), 1);
    assert_eq!(result.files[0].chat_id, GROUP);
    assert!(result.files[0].caption.is_empty());
    assert_eq!(
        client.drive_search(None, "")?.files,
        client.drive_page(None)?.files
    );
    let sent = sent.borrow();
    let queries = sent
        .iter()
        .filter(|q| kind(q) == "searchChatMessages")
        .collect::<Vec<_>>();
    assert_eq!(queries[0]["query"], "Смета");
    assert_eq!(queries[0]["from_message_id"], 33);
    assert_eq!(queries[1]["query"], "");
    assert!(
        queries
            .iter()
            .all(|q| q["chat_id"] == GROUP && kind(&q["filter"]) == "searchMessagesFilterDocument")
    );
    Ok(())
}

#[test]
fn sync_requires_self_authored_originals_but_ordinary_search_keeps_other_documents() -> Result<()> {
    let mut guest = captioned(6);
    guest["sender_id"]["user_id"] = json!(44);
    let mut forwarded = captioned(5);
    forwarded["forward_info"] = json!({"@type":"messageForwardInfo"});
    let mut bot = captioned(4);
    bot["via_bot_user_id"] = json!(55);
    let page = json!({"@type":"foundChatMessages","next_from_message_id":1,
        "messages":[guest,forwarded,bot,message(3),captioned(2)]});
    let mut revision = captioned(7);
    revision["content"]["caption"]["text"] = json!("#TFSVersion1_2 2 previous hash");
    let versions =
        json!({"@type":"foundChatMessages","next_from_message_id":0,"messages":[revision]});
    let (mut client, sent) = fake(vec![
        saved(),
        page.clone(),
        saved(),
        versions,
        saved(),
        page,
    ]);
    let sync = client.drive_sync_page(None)?;
    assert_eq!(sync.next, Some(1));
    assert_eq!(sync.files.len(), 2);
    assert_eq!(sync.files[0].id, 7);
    assert_eq!(sync.files[1].caption, CAPTION);
    assert_eq!(sync.files[1].id, 2);
    let all = client.drive_page(None)?;
    assert_eq!(all.files.len(), 5);
    assert!(all.files[..4].iter().all(|f| f.caption.is_empty()));
    assert_eq!(sent.borrow()[1]["query"], "#TFS1");
    assert!(sent.borrow()[1]["filter"].is_null());
    assert_eq!(sent.borrow()[3]["query"], "#TFSVersion1");
    assert_eq!(sent.borrow()[5]["query"], "");
    Ok(())
}

#[test]
fn shared_download_verifies_author_and_membership_without_switching_chats() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let cache = dir.path().join("cache");
    fs::create_dir(&cache)?;
    let path = cache.join(NAME);
    fs::write(&path, b"abc")?;
    let mut doc = message(7);
    doc["chat_id"] = json!(GROUP);
    doc["sender_id"]["user_id"] = json!(456);
    doc["content"]["caption"] =
        json!({"text":format!("#TFS1 {}\nTest/{NAME}",blake3::hash(b"abc"))});
    let mut left = member();
    left["status"] = json!({"@type":"chatMemberStatusLeft"});
    let (mut client, sent) = fake(vec![
        supergroup(),
        member(),
        doc.clone(),
        supergroup(),
        member(),
        doc.clone(),
        supergroup(),
        member(),
        doc,
        supergroup(),
        member(),
        complete(&path),
        supergroup(),
        member(),
        json!({"@type":"ok"}),
        supergroup(),
        left,
    ]);
    client.cache = cache.canonicalize()?;
    let info = client.restore_info(GROUP, 456, 7)?;
    assert!(!info.mine);
    let dest = dir.path().join("result");
    assert_eq!(
        client.restore_read(456, &info, &dest)?,
        blake3::hash(b"abc")
    );
    assert_eq!(fs::read(dest)?, b"abc");
    assert!(
        client
            .restore_read(456, &info, &dir.path().join("denied"))
            .is_err()
    );
    assert_eq!(client.drive_target_id(), 0);
    assert_eq!(
        sent.borrow()
            .iter()
            .filter(|r| kind(r) == "downloadFile")
            .count(),
        1
    );
    Ok(())
}

#[test]
fn restored_documents_must_come_from_the_selected_cache() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let profile = dir.path().join("profile");
    let chosen = dir.path().join("selected");
    fs::create_dir(&profile)?;
    fs::create_dir(&chosen)?;
    for fallback in [false, true] {
        let path = if fallback { &profile } else { &chosen }.join(NAME);
        fs::write(&path, b"abc")?;
        let mut doc = message(7);
        doc["chat_id"] = json!(GROUP);
        doc["sender_id"]["user_id"] = json!(456);
        doc["content"]["caption"] =
            json!({"text":format!("#TFS1 {}\nTest/{NAME}",blake3::hash(b"abc"))});
        let mut replies = Vec::new();
        for _ in 0..3 {
            replies.extend([supergroup(), member(), doc.clone()]);
        }
        replies.extend([
            supergroup(),
            member(),
            complete(&path),
            supergroup(),
            member(),
            json!({"@type":"ok"}),
        ]);
        let (mut client, sent) = fake(replies);
        client.cache = profile.canonicalize()?;
        client.recovery_cache = Some(chosen.canonicalize()?);
        let info = client.restore_info(GROUP, 456, 7)?;
        let dest = chosen.join(if fallback { "wrong" } else { "result" });
        let restored = client.restore_read(456, &info, &dest);
        if fallback {
            assert!(restored.is_err() && !dest.exists());
            assert!(sent.borrow().iter().all(|q| kind(q) != "deleteFile"));
        } else {
            assert_eq!(restored?, blake3::hash(b"abc"));
            assert_eq!(fs::read(dest)?, b"abc");
        }
    }
    Ok(())
}

#[test]
fn shared_join_requires_every_chunk_to_have_the_catalog_author() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let profile = dir.path().join("profile");
    fs::create_dir(&profile)?;
    let cache = dir.path().join("cache");
    fs::create_dir(&cache)?;
    // Cross multiple read buffers, including a one-byte tail on the last piece.
    let mut expected = vec![0x21; 8 * 1024 * 1024];
    expected.extend(std::iter::repeat_n(0x42, 4 * 1024 * 1024 + 1));
    let size = expected.len();
    let (left, right) = expected.split_at(8 * 1024 * 1024);
    let hash = blake3::hash(&expected);
    let caption = format!("#TFS1 {hash}\nTest/sub/{NAME}");
    let parts = [
        (11, left.len(), blake3::hash(left).to_string()),
        (12, right.len(), blake3::hash(right).to_string()),
    ];
    let data = serde_json::to_vec(&(NAME, &caption, size, parts))?;
    let artifact = |id: i64, name: String, text: String, bytes: &[u8]| -> Result<(Value, Value)> {
        let path = cache.join(&name);
        fs::write(&path, bytes)?;
        let mut m = post();
        m["id"] = json!(id);
        m["sender_id"]["user_id"] = json!(456);
        m["content"]["caption"]["text"] = json!(text);
        m["content"]["document"]["file_name"] = json!(name);
        m["content"]["document"]["document"]["size"] = json!(bytes.len());
        let mut downloaded = complete(&path);
        downloaded["size"] = json!(bytes.len());
        Ok((m, downloaded))
    };
    // A verified, zero-chunk catalog is sufficient for a real zero-byte file.
    let empty_caption = format!("#TFS1 {}\nTest/{NAME}", blake3::hash(b""));
    let empty_data = serde_json::to_vec(&(NAME, &empty_caption, 0, Vec::<u8>::new()))?;
    let (msg, loaded) = artifact(
        13,
        format!("{}.tfsjoin", blake3::hash(&empty_data)),
        format!("#TFSJoin1 0\n{NAME}\n{empty_caption}"),
        &empty_data,
    )?;
    let mut replies = vec![];
    for _ in 0..4 {
        replies.extend([supergroup(), member(), msg.clone()]);
    }
    replies.extend([
        supergroup(),
        member(),
        loaded,
        supergroup(),
        member(),
        json!({"@type":"ok"}),
    ]);
    let (mut reader, _) = fake(replies);
    reader.cache = profile.canonicalize()?;
    reader.recovery_cache = Some(cache.canonicalize()?);
    let zero = reader.restore_info(GROUP, 456, 13)?;
    let output = dir.path().join("empty.txt");
    assert_eq!(reader.restore_read(456, &zero, &output)?, blake3::hash(b""));
    assert_eq!(fs::metadata(output)?.len(), 0);
    let (catalog, loaded) = artifact(
        13,
        format!("{}.tfsjoin", blake3::hash(&data)),
        format!("#TFSJoin1 {size}\n{NAME}\n{caption}"),
        &data,
    )?;
    let (a, first) = artifact(11, format!("{hash}.tfschunk"), String::new(), left)?;
    let (b, last) = artifact(
        12,
        format!("{}_0001.tfschunk", &hash.to_string()[..56]),
        String::new(),
        right,
    )?;
    for mixed in [false, true] {
        let mut replies = vec![];
        for _ in 0..3 {
            replies.extend([supergroup(), member(), catalog.clone()]);
        }
        let mut end = b.clone();
        if mixed {
            end["sender_id"]["user_id"] = json!(999);
        }
        for (msg, file) in [(&catalog, &loaded), (&a, &first), (&end, &last)] {
            if msg["id"] != 13 {
                replies.extend([supergroup(), member(), msg.clone()]);
            }
            replies.extend([
                supergroup(),
                member(),
                msg.clone(),
                supergroup(),
                member(),
                file.clone(),
                supergroup(),
                member(),
                json!({"@type":"ok"}),
            ]);
        }
        let (mut client, _) = fake(replies);
        client.cache = profile.canonicalize()?;
        client.recovery_cache = Some(cache.canonicalize()?);
        let info = client.restore_info(GROUP, 456, 13)?;
        let dest = dir.path().join(if mixed { "unsafe" } else { "restored" });
        let result = client.restore_read(456, &info, &dest);
        assert_eq!(fs::read_dir(&profile)?.count(), 0);
        if mixed {
            assert!(result.is_err() && !dest.exists());
        } else {
            assert_eq!(result?, hash);
            assert!(fs::read(dest)? == expected);
        }
    }
    Ok(())
}

#[test]
fn background_target_is_scoped_even_on_failure() -> Result<()> {
    let (mut client, _) = fake(vec![
        supergroup(),
        admin(),
        supergroup(),
        admin(),
        supergroup(),
        member(),
    ]);
    assert_eq!(
        client.with_drive_target(GROUP, |s| Ok(s.drive_target_id()))?,
        GROUP
    );
    assert_eq!(client.drive_target_id(), 0);
    assert!(
        client
            .with_drive_target::<()>(GROUP, |_| anyhow::bail!("interrupted"))
            .is_err()
    );
    assert_eq!(client.drive_target_id(), 0);
    assert!(client.with_drive_target(GROUP, |_| Ok(())).is_err());
    assert!(client.with_drive_target(55, |_| Ok(())).is_err());
    assert_eq!(client.drive_target_id(), 0);
    Ok(())
}

#[test]
fn profile_photo_accepts_only_the_image_directory_or_cache() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let root = dir.path().canonicalize()?;
    let photos = root.join("db").join("profile_photos");
    std::fs::create_dir_all(&photos)?;
    for (path, allowed) in [
        (photos.join("small.jpg"), true),
        (root.join("db").join("data.jpg"), false),
    ] {
        std::fs::write(&path, [0xff, 0xd8, 0xff, 0x01])?;
        let (mut client, _) = fake(vec![
            json!({"@type":"user","id":ME,"first_name":"Demo","profile_photo":{"small":{"id":17}}}),
            json!({"@type":"file","id":17,"local":{"is_downloading_completed":true,"path":path}}),
        ]);
        client.cache = root.join("cache");
        let info = client.drive_profile()?;
        assert_eq!(info["name"], "Demo");
        assert_eq!(info["avatar"].is_string(), allowed);
    }
    Ok(())
}

#[test]
fn directory_classifies_once_without_granting_write_access_to_members() -> Result<()> {
    let (mut client, sent) = fake(vec![
        saved(),
        json!({"@type":"chats","total_count":4,"chat_ids":[-7,44,GROUP,-8]}),
        chat(-7, json!({"@type":"chatTypeBasicGroup","basic_group_id":7})),
        json!({"@type":"basicGroup","id":7,"is_active":true,"status":{"@type":"chatMemberStatusMember"}}),
        supergroup(),
        admin(),
        chat(
            -8,
            json!({"@type":"chatTypeSupergroup","supergroup_id":8,"is_channel":true}),
        ),
        json!({"@type":"chats","total_count":1,"chat_ids":[-7]}),
    ]);
    let rows = client.drive_directory()?;
    assert_eq!(
        rows.iter().map(|(t, w)| (t.id, *w)).collect::<Vec<_>>(),
        [(0, true), (-7, false), (GROUP, true)]
    );
    assert_eq!(
        sent.borrow()
            .iter()
            .filter(|q| kind(q) == "getChat")
            .count(),
        4
    );
    Ok(())
}

#[test]
fn scheduled_access_retries_reads_once_but_never_assumes_permission() -> Result<()> {
    let (mut empty, _) = private_chat(false);
    empty["chat_lists"] = json!([]);
    let page = json!({"@type":"chats","total_count":0,"chat_ids":[]});
    for cold in [
        empty,
        json!({"@type":"error","code":400,"message":"Chat not found"}),
    ] {
        let (mut client, sent) = fake(vec![cold.clone(), page.clone(), cold]);
        let error = client
            .with_drive_target_info(GROUP, |_, _| -> Result<()> {
                panic!("cold directory granted access")
            })
            .unwrap_err();
        assert!(crate::SyncStop::is_transient(&error));
        assert_eq!(
            sent.borrow().iter().map(kind).collect::<Vec<_>>(),
            ["getChat", "getChats", "getChat"]
        );
        assert_eq!(client.drive_target_id(), 0);
    }
    for (code, message) in [
        (400, "CHANNEL_PRIVATE"),
        (400, "bad request"),
        (403, "denied"),
        (429, "FLOOD_WAIT_2"),
        (503, "unavailable"),
    ] {
        let (mut client, sent) = fake(vec![json!({"@type":"error","code":code,"message":message})]);
        assert!(client.with_drive_target_info(GROUP, |_, _| Ok(())).is_err());
        assert_eq!(sent.borrow().len(), 1);
    }
    Ok(())
}
