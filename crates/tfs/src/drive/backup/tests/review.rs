use super::*;

#[test]
fn encrypted_copy_restores_only_selected_secrets_and_asks_before_writing() -> Result<()> {
    let dir = tempdir()?;
    let profile = dir.path().join("profile");
    let mut writer = job(&profile)?;
    let root = dir.path().join("Project");
    fs::create_dir_all(root.join("sub"))?;
    for name in [
        "notes.txt",
        ".env",
        "sub/.env",
        "server.pem",
        "credentials.json",
        "session.session",
        "no.tfskey",
    ] {
        fs::write(root.join(name), format!("fixture:{name}"))?;
    }
    let before = writer.preview(&root)?;
    assert_eq!(before["files"], 1);
    writer.rules.approved_secrets = ["sub/.env".into(), "server.pem".into()].into();
    let plan = writer.preview(&root)?;
    assert_eq!(plan["files"], 3, "{plan}");
    assert_ne!(before["token"], plan["token"]);
    let key = || key::Key::Local(dir.path().join("restore.tfskey"));
    let mut store = Store::default();
    let token = plan["token"].as_str().unwrap();
    let mut changed = writer.clone();
    changed.rules.approved_secrets.insert(".env".into());
    assert!(
        changed
            .create(&mut store, &root, key(), token, &mut |_| Ok(()))
            .is_err()
    );
    assert!(store.files.is_empty());
    let (_, catalog) = writer.create(&mut store, &root, key(), token, &mut |_| Ok(()))?;
    assert!(
        store
            .files
            .iter()
            .all(|(f, _)| !f.name.contains("server.pem") && !f.caption.contains("server.pem"))
    );
    let dst = dir.path().join("restored");
    let prompt = writer.restore(&mut store, &catalog, key(), &dst, None, &mut |_| Ok(()))?;
    let restricted = prompt["restricted"].as_array().unwrap();
    assert!(restricted.contains(&json!("sub/.env")) && restricted.contains(&json!("server.pem")));
    assert!(!dst.exists());
    for allow in [false, true] {
        let path = dir.path().join(if allow { "allow" } else { "decline" });
        let decision = super::super::super::Decision {
            allow,
            token: prompt["token"].as_str().unwrap().into(),
        };
        let result = writer.restore(
            &mut store,
            &catalog,
            key(),
            &path,
            Some(decision),
            &mut |_| Ok(()),
        )?;
        assert_eq!(result["files"], if allow { 3 } else { 1 });
        for name in ["sub/.env", "server.pem"] {
            assert_eq!(path.join(name).exists(), allow);
            if allow {
                assert_eq!(fs::read(path.join(name))?, fs::read(root.join(name))?);
            }
        }
        for name in [".env", "credentials.json", "session.session", "no.tfskey"] {
            assert!(!path.join(name).exists(), "{name}");
        }
    }
    Ok(())
}
