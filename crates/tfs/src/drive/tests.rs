use super::*;
use std::fs;

#[test]
fn backup_checkpoint_blocks_until_the_desktop_confirms_storage() -> Result<()> {
    for (input, stored) in [
        ("{\"stored\":true}\n", true),
        ("{\"stored\":false}\n", false),
        ("{\"stored\":true,\"op\":\"sync\"}\n", false),
        ("{\"ok\":true}\n", false),
        ("{\"stored\":true}", false),
        ("", false),
    ] {
        let mut pipe = Pipe {
            input: input.as_bytes(),
            output: Vec::new(),
        };
        pipe.report(json!({"event":"backup","stage":"pack"}))?;
        assert_eq!(pipe.input.len(), input.len());
        let res = pipe.report(json!({"event":"backupCheckpoint","state":{}}));
        assert_eq!(res.is_ok(), stored);
        assert_eq!(String::from_utf8(pipe.output)?.lines().count(), 2);
    }
    Ok(())
}

#[test]
fn desktop_proxy_commands_are_strict_and_do_not_echo_credentials() -> Result<()> {
    assert!(serde_json::from_value::<Request>(json!({"op":"setproxy"})).is_err());
    assert!(matches!(
        serde_json::from_value(json!({"op":"setproxy","proxy":null}))?,
        Request::SetProxy {
            proxy: None,
            verify: false
        }
    ));
    let login: Request = serde_json::from_value(json!({"op":"login"}))?;
    assert!(matches!(
        login,
        Request::Login {
            proxy: None,
            verify: false
        }
    ));
    for op in ["login", "setproxy"] {
        let value = json!({"op":op,"proxy":null,"verify":true});
        assert!(matches!(
            serde_json::from_value::<Request>(value)?,
            Request::Login { verify: true, .. } | Request::SetProxy { verify: true, .. }
        ));
        assert!(serde_json::from_value::<Request>(json!({"op":op,"verify":"yes"})).is_err());
    }
    for op in ["login", "checkproxy", "setproxy"] {
        let valid = json!({"op":op,"proxy":{"kind":"http","server":"localhost","port":8080}});
        let request: Request = serde_json::from_value(valid.clone())?;
        assert!(request.worker_chat().is_none());
        let mut malformed = valid;
        malformed["proxy"]["secret"] = json!("fixture-password");
        malformed["proxy"]["unexpected"] = json!(true);
        let input = format!("{malformed}\n");
        let mut pipe = Pipe {
            input: input.as_bytes(),
            output: Vec::new(),
        };
        let error = serve(false, &mut pipe).unwrap_err();
        pipe.error(error)?;
        let reply = String::from_utf8(pipe.output)?;
        assert!(!reply.contains("fixture-password"));
        assert!(reply.contains("Неверная команда NoTFS"));
    }
    let mut pipe = Pipe {
        input: &br#"{"op":"checkproxy","proxy":{"kind":"http","server":"bad/host","port":1}}
"#[..],
        output: Vec::new(),
    };
    let error = serve(false, &mut pipe).unwrap_err();
    assert!(error.to_string().contains("тип прокси"));
    Ok(())
}

#[test]
fn create_chat_requires_explicit_kind_and_no_recipient_or_files() -> Result<()> {
    let mut request = json!({"op":"createchat","title":"Photos"});
    assert!(serde_json::from_value::<Request>(request.clone()).is_err());
    request["channel"] = json!(false);
    let parsed: Request = serde_json::from_value(request.clone())?;
    assert!(matches!(parsed, Request::CreateChat { channel: false, .. }));
    assert!(parsed.worker_chat().is_none());
    for key in ["folder", "chat", "users"] {
        let mut bad = request.clone();
        bad[key] = json!(1);
        assert!(serde_json::from_value::<Request>(bad).is_err());
    }
    Ok(())
}

#[test]
fn recovery_requires_explicit_consent_for_restricted_files() -> Result<()> {
    let restore =
        json!({"op":"restoreversion","chat":-7,"id":2,"version":"v2","source":1,"previous":"v1"});
    assert!(matches!(
        serde_json::from_value(restore)?,
        Request::RestoreVersion {
            allow_restricted: false,
            ..
        }
    ));
    let mut request = json!({"op":"treeget","chat":-7,"author":1,"id":2,"token":"v"});
    assert!(serde_json::from_value::<Request>(request.clone()).is_err());
    request["folder"] = json!("D:\\Projects");
    assert!(matches!(
        serde_json::from_value(request.clone())?,
        Request::TreeGet {
            allow_restricted: false,
            ..
        }
    ));
    request["allow_restricted"] = json!(true);
    assert!(matches!(
        serde_json::from_value(request)?,
        Request::TreeGet {
            allow_restricted: true,
            ..
        }
    ));
    Ok(())
}

#[test]
fn cloudget_only_relaxes_freshness_on_explicit_false() -> Result<()> {
    let mut request = json!({"op":"cloudget","chat":0,"id":9,"version":"uid"});
    assert!(matches!(
        serde_json::from_value(request.clone())?,
        Request::CloudGet { fresh: true, .. }
    ));
    for selected in [true, false] {
        request["fresh"] = json!(selected);
        assert!(
            matches!(serde_json::from_value(request.clone())?, Request::CloudGet {fresh, ..} if fresh == selected)
        );
    }
    for bad in [Value::Null, json!(0), json!("false")] {
        request["fresh"] = bad;
        assert!(serde_json::from_value::<Request>(request.clone()).is_err());
    }
    Ok(())
}

#[test]
fn reading_or_sending_requires_the_selected_destination() -> Result<()> {
    for mut json in [
        json!({"op":"cloudlist","before":null}),
        json!({"op":"folderstatus","folder":"example"}),
        json!({"op":"history","id":9,"version":"uid"}),
        json!({"op":"restoreversion","id":9,"version":"uid","source":4,"previous":"old"}),
        json!({"op":"cloudget","id":9,"version":"uid"}),
        json!({"op":"cloudstage","id":9,"version":"uid"}),
        json!({"op":"cloudput","id":9,"version":"uid","path":"staging"}),
        json!({"op":"cloudrelease","path":"staging"}),
        json!({"op":"locate","id":9}),
        json!({"op":"open","id":9}),
        json!({"op":"save","id":9,"folder":"dir"}),
        json!({"op":"list","query":"план","before":null}),
        json!({"op":"upload","path":"doc"}),
        json!({"op":"sync","folder":"dir"}),
        json!({"op":"backupplan","folder":"dir"}),
        json!({"op":"backup","folder":"dir","key":"key","token":"preview"}),
        json!({"op":"restorebackup","id":9,"key":"key","dest":"dir"}),
    ] {
        json["chat"] = json!(-8);
        let request: Request = serde_json::from_value(json.clone())?;
        assert_eq!(request.worker_chat(), Some(-8));
        request.check_destination(-8)?;
        assert!(request.check_destination(-7).is_err());
        assert!(request.check_destination(0).is_err());
        json["chat"] = json!(9);
        let private: Request = serde_json::from_value(json)?;
        assert!(private.check_destination(9).is_err());
    }
    assert!(Request::Select { chat: 123 }.check_destination(0).is_err());
    let probe: Request = serde_json::from_value(json!({"op":"checktarget","chat":-55}))?;
    assert!(matches!(probe, Request::CheckTarget { chat: -55 }));
    assert_eq!(probe.worker_chat(), None);
    probe.check_destination(-99)?;
    assert!(
        Request::CheckTarget { chat: 7 }
            .check_destination(0)
            .is_err()
    );
    assert!(
        serde_json::from_value::<Request>(
            json!({"op":"checktarget","chat":-55,"folder":"unexpected"})
        )
        .is_err()
    );
    Ok(())
}

fn doc(id: i64, name: &str) -> DriveFile {
    DriveFile {
        id,
        chat_id: 0,
        mine: true,
        caption: String::new(),
        name: name.into(),
        size: 3,
        date: 123,
        unique_id: format!("private-{id}"),
    }
}

#[test]
fn login_channel_never_echoes_credentials_or_unsolicited_commands() -> Result<()> {
    let mut pipe = Pipe {
        input: &b"{\"op\":\"password\",\"value\":\"fake\"}\r\n"[..],
        output: Vec::new(),
    };
    let mut channel = LoginChannel {
        pipe: &mut pipe,
        verify: true,
    };
    assert!(channel.verify_route());
    channel.show_qr(&[1, 2, 3])?;
    assert_eq!(channel.password()?, "fake");
    assert_eq!(
        String::from_utf8(pipe.output)?,
        "{\"event\":\"qr\",\"png\":\"AQID\"}\n{\"event\":\"password\"}\n"
    );
    for line in [
        "{\"op\":\"password\",\"value\":\"fake\"}\n",
        "{\"op\":\"upload\",\"path\":\"fake\"}\n",
        "{\"op\":\"login\"}",
    ] {
        let mut pipe = Pipe {
            input: line.as_bytes(),
            output: Vec::new(),
        };
        let err = serve(false, &mut pipe).unwrap_err();
        assert!(!err.to_string().contains("fake"));
        assert!(pipe.output.is_empty());
    }
    Ok(())
}

#[test]
fn edited_document_requires_refresh() {
    let mut library = Library::default();
    let mut file = doc(1, "тест.JPG");
    assert!(library.check(&file).is_err());
    library.seen.insert(file.id, file.clone());
    assert!(library.check(&file).is_ok());
    assert!(!display(&file).to_string().contains("private"));
    file.unique_id.push('2');
    assert!(library.check(&file).is_err());
}

#[test]
fn block_unsafe_names_and_direct_execution() -> Result<()> {
    let root = tempfile::tempdir()?;
    let mut cache = files::Previews::default();
    for name in [
        "CON.txt",
        "../data.pdf",
        "dir/data.txt",
        r"..\data.jpg",
        "data:more.png",
        "data.txt.",
        "exe\u{202e}.txt",
        "foo\n.txt",
    ] {
        assert!(files::validate_name(name).is_err(), "{name:?}");
    }
    for name in [
        "фото.png.exe",
        "data.cmd",
        "form.hta",
        "x.html",
        "abc.ps1",
        "go.lnk",
        "addr.url",
        "book.xlsm",
        "icon.svg",
        "foo.zip",
        "no_extension",
    ] {
        assert!(
            cache
                .open(root.path(), &doc(1, name), |_| panic!())
                .is_err()
        );
    }
    Ok(())
}

#[test]
fn opening_reuses_verified_preview_and_releases_it() -> Result<()> {
    let root = tempfile::tempdir()?;
    let mut cache = files::Previews::default();
    let file = doc(10, "счёт.PdF");
    let path = cache.open(root.path(), &file, |dest| Ok(fs::write(dest, b"abc")?))?;
    assert_eq!(fs::read(&path)?, b"abc");
    #[cfg(windows)]
    {
        assert!(fs::metadata(&path)?.permissions().readonly());
        assert!(fs::write(&path, b"xyz").is_err());
    }
    assert_eq!(cache.open(root.path(), &file, |_| panic!())?, path);
    for id in 11..19 {
        cache.open(root.path(), &doc(id, "note.txt"), |dest| {
            Ok(fs::write(dest, b"123")?)
        })?;
    }
    assert!(!path.exists());
    assert_eq!(fs::read_dir(root.path())?.count(), 8);
    drop(cache);
    assert_eq!(fs::read_dir(root.path())?.count(), 0);
    Ok(())
}

#[test]
fn save_checks_length_keeps_zone_and_never_replaces() -> Result<()> {
    let root = tempfile::tempdir()?;
    let dir = root.path();
    let file = doc(42, "план.txt");
    let dest = dir.join(&file.name);
    assert!(files::save(dir, dir, &file, |part| Ok(fs::write(part, b"a")?)).is_err());
    assert!(!dest.exists());
    let saved = files::save(dir, dir, &file, |part| Ok(fs::write(part, b"abc")?))?;
    assert_eq!(fs::read(&saved)?, b"abc");
    #[cfg(windows)]
    {
        let mut zone = saved.as_os_str().to_owned();
        zone.push(":Zone.Identifier");
        assert!(fs::read_to_string(zone)?.contains("ZoneId=3"));
    }
    assert!(files::save(dir, dir, &file, |_| panic!()).is_err());
    let other = doc(43, "race.txt");
    let user = dir.join(&other.name);
    assert!(
        files::save(dir, dir, &other, |temp| {
            fs::write(&user, b"user")?;
            Ok(fs::write(temp, b"abc")?)
        })
        .is_err()
    );
    assert_eq!(fs::read(user)?, b"user");
    assert_eq!(fs::read_dir(dir)?.count(), 2);
    Ok(())
}

#[test]
fn reject_keys_and_allow_empty_files_before_transfer() -> Result<()> {
    let root = tempfile::tempdir()?;
    for (name, data) in [
        ("key.tfskey", "abc"),
        ("key.TFSWRAPPED", "abc"),
        ("doc.tfslink", "abc"),
        ("doc.TFSJOIN", ""),
        ("doc.tfschunk", ""),
        ("renamed.jpg", "TFSKEY01abc"),
    ] {
        let path = root.path().join(name);
        fs::write(&path, data)?;
        assert!(files::source(&path).is_err());
    }
    let empty = root.path().join("empty.txt");
    fs::write(&empty, [])?;
    assert_eq!(files::source(&empty)?.1.metadata()?.len(), 0);
    let path = root.path().join("мой файл.txt");
    fs::write(&path, b"ok")?;
    let (selected, _reader) = files::source(&path)?;
    assert_eq!(selected, path.canonicalize()?);
    Ok(())
}

#[test]
fn backup_request_key_modes_are_exclusive_and_count_unicode_scalars() -> Result<()> {
    fn select(value: Value) -> Result<backup::key::Key> {
        let Request::Backup {
            key_mode,
            key,
            passphrase,
            ..
        } = serde_json::from_value(value)?
        else {
            unreachable!()
        };
        key_mode.select(key, passphrase)
    }
    let mut req =
        json!({"op":"backup","chat":0,"folder":"dir","key":"backup.tfskey","token":"preview"});
    assert!(matches!(select(req.clone())?, backup::key::Key::Local(_)));
    req["passphrase"] = json!("🌐".repeat(12));
    assert!(select(req.clone()).is_err());
    req["key_mode"] = json!("saved");
    assert!(select(req.clone()).is_err());
    req["key"] = json!("");
    assert!(matches!(
        select(req.clone())?,
        backup::key::Key::Cloud { saved: true, .. }
    ));
    req["key_mode"] = json!("chat");
    req["passphrase"] = json!("🌐".repeat(256));
    assert!(matches!(
        select(req.clone())?,
        backup::key::Key::Cloud { saved: false, .. }
    ));
    for n in [0, 11, 257] {
        req["passphrase"] = json!("🌐".repeat(n));
        assert!(select(req.clone()).is_err());
    }
    let mut file = doc(1, "Backup-a.tfsbackup");
    file.caption = "#TFSBackup1 saved".into();
    assert_eq!(display(&file)["key_mode"], "saved");
    file.caption = "#TFSBackup1 chat 934281".into();
    assert_eq!(display(&file)["key_mode"], "chat");
    assert!(!display(&file).to_string().contains("934281"));
    file.mine = false;
    assert_eq!(display(&file)["key_mode"], "local");
    assert_eq!(display(&file)["mine"], false);
    Ok(())
}

#[test]
fn legacy_forum_selection_is_read_only_and_closed_topics_keep_read_access() -> Result<()> {
    let group = tfs_telegram::DriveTarget {
        id: -5,
        title: "Work".into(),
        kind: "group".into(),
        forum: true,
        ..Default::default()
    };
    let selected = tfs_telegram::DriveTarget {
        id: -6_000_000_000_000_000_002,
        group_id: -5,
        topic_id: 2,
        topic_name: Some("Team › Files".into()),
        ..group.clone()
    };
    let closed = tfs_telegram::DriveTarget {
        closed: true,
        ..selected.clone()
    };
    let ordinary = tfs_telegram::DriveTarget {
        forum: false,
        ..group.clone()
    };
    let list: Request = serde_json::from_value(json!({"op":"list","chat":-5,"before":null}))?;
    list.check_operation(&group)?;
    list.check_operation(&closed)?;
    let history: Request =
        serde_json::from_value(json!({"op":"history","chat":-5,"id":2,"version":"v"}))?;
    assert!(history.check_operation(&group).is_err());
    history.check_operation(&closed)?;
    for value in [
        json!({"op":"upload","path":"abc","chat":-5}),
        json!({"op":"sync","folder":"abc","chat":-5}),
        json!({"op":"removecommit","root":"Work","token":"t","chat":-5}),
        json!({"op":"reconnectfolder","folder":"abc","chat":-5}),
    ] {
        let request: Request = serde_json::from_value(value)?;
        assert!(tfs_telegram::stops_sync(
            &request.check_operation(&group).unwrap_err()
        ));
        assert!(tfs_telegram::stops_sync(
            &request.check_operation(&closed).unwrap_err()
        ));
        request.check_operation(&ordinary)?;
        request.check_operation(&selected)?;
    }
    let row = target_row(&selected);
    assert_eq!(row["groupId"], group.id);
    assert_eq!(row["topicId"], 2);
    assert_eq!(row["title"], "Work");
    assert_eq!(row["topicName"], "Team › Files");
    assert_eq!(row["id"], selected.id);
    assert_eq!(row["closed"], false);
    assert!(serde_json::from_value::<Request>(json!({"op":"forumtopics","chat":-5})).is_err());
    Ok(())
}
