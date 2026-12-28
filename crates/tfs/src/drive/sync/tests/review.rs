use super::*;

fn send(
    drive: &mut Fake,
    profile: &Path,
    root: &Path,
    rules: &Rules,
    retry: Option<&[String]>,
) -> Result<Value> {
    run_progress(
        drive,
        profile,
        41,
        0,
        root,
        Policy {
            resend: None,
            receive: true,
            snapshot: None,
            rules,
            retry,
            limit: 100,
            repair: true,
            approval: None,
            imports: None,
        },
        &mut |_| Ok(()),
    )
}

#[test]
fn preview_names_only_and_approve_one_exact_file() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    for name in [
        ".gitignore",
        ".env",
        "nested/.env",
        "nested/private.pem",
        "masked.key",
        ".ssh/id_rsa",
        ".git/secret.key",
        ".env.exe",
        ".env.tfskey",
        "certificate.tfskey",
        "tdata/secret.pem",
        ".project/credentials.json",
        "ordinary.txt",
    ] {
        let path = root.join(name);
        fs::create_dir_all(path.parent().unwrap())?;
        fs::write(path, format!("fixture:{name}"))?;
    }
    let mut rules = Rules {
        exclude: vec!["masked.*".into()],
        ..Rules::SYNC
    };
    let preview = review(&profile, 41, &root, rules.clone(), false)?;
    assert_eq!(
        preview["secrets"],
        json!([
            ".env",
            ".project/credentials.json",
            "nested/.env",
            "nested/private.pem"
        ])
    );
    assert_eq!(preview["dots"], json!([".gitignore", ".project"]));
    assert!(!preview.to_string().contains("fixture:"));
    assert_eq!(
        fs::read_dir(&profile)?.count(),
        0,
        "metadata review created a binding"
    );
    let mut drive = Fake::default();
    let first = send(&mut drive, &profile, &root, &rules, None)?;
    assert_eq!(first["uploaded"], 1, "{first}");
    assert_eq!(drive.messages[0].0.name, "ordinary.txt");
    rules.approved_secrets.insert("nested/.env".into());
    rules.dot_names = true;
    let approved = send(&mut drive, &profile, &root, &rules, None)?;
    assert_eq!(approved["uploaded"], 2, "{approved}");
    assert!(
        drive
            .messages
            .iter()
            .any(|(file, data)| file.name == ".env" && data == b"fixture:nested/.env")
    );
    assert!(
        drive
            .messages
            .iter()
            .any(|(file, _)| file.name == ".gitignore")
    );
    let secret = &drive
        .messages
        .iter()
        .find(|(f, _)| f.name == ".env")
        .unwrap()
        .0;
    assert_eq!(tree_path(secret), Some("Работа/nested/.env"));
    assert!(super::super::super::cloud::restricted(secret));
    assert_eq!(drive.messages.len(), 3);
    fs::write(root.join("nested/.env.new"), b"new file")?;
    fs::write(root.join("nested/.env"), b"changed selected file")?;
    let result = send(&mut drive, &profile, &root, &rules, None)?;
    assert_eq!(result["uploaded"], 1, "{result}");
    assert_eq!(drive.messages.last().unwrap().1, b"changed selected file");
    let result = send(
        &mut drive,
        &profile,
        &root,
        &rules,
        Some(&["nested/.env.new".into(), ".env".into()]),
    )?;
    assert_eq!(result["uploaded"], 0);
    assert_eq!(drive.messages.len(), 4);
    assert_eq!(drive.downloads, 0);
    Ok(())
}

#[test]
fn secret_upload_consent_does_not_authorize_receive_or_import() -> Result<()> {
    let (_temp, profile, root) = folder()?;
    let mut drive = Fake::default();
    drive.add("private.pem", b"remote fixture");
    drive.add(".env", b"remote fixture");
    drive.add("ordinary.txt", b"ordinary");
    let rules = Rules {
        approved_secrets: ["private.pem".into(), ".env".into()].into(),
        ..Rules::SYNC
    };
    let result = send(&mut drive, &profile, &root, &rules, None)?;
    assert_eq!(result["downloaded"], 1);
    assert_eq!(fs::read(root.join("ordinary.txt"))?, b"ordinary");
    assert!(!root.join("private.pem").exists() && !root.join(".env").exists());
    fs::write(root.join(".env"), b"local fixture")?;
    assert!(import_path(&root.canonicalize()?, ".env").is_err());
    assert!(files::manual_source(&root.join(".env"), None).is_err());
    assert!(files::manual_source(&root.join(".env"), Some("other.env")).is_err());
    assert!(files::manual_source(&root.join(".env"), Some(".env")).is_ok());
    fs::write(root.join(".env"), b"TFSKEY01synthetic")?;
    assert!(files::manual_source(&root.join(".env"), Some(".env")).is_err());
    Ok(())
}

#[test]
fn explicit_paths_do_not_override_protected_names_masks_or_parent_rules() -> Result<()> {
    let wire = json!({"Scripts":false,"Programs":false,"DotNames":false,"Databases":false,"EnvironmentFiles":false,
        "Exclude":["ignored.*"],"ApprovedSecrets":["nested/.env"]});
    let mut implicit = wire.clone();
    implicit["EnvironmentFiles"] = json!(true);
    assert!(serde_json::from_value::<Rules>(implicit).is_err());
    let rules: Rules = serde_json::from_value(wire)?;
    rules.validate(false)?;
    assert!(rules.sync_path("nested/.env"));
    for name in [".envrc", ".ENVRC.local", "id_ed25519", "server.pfx"] {
        assert!(project_secret(name));
        assert!(!Rules::READ_SYNC.sync_path(name));
    }
    for forbidden in [
        "nested/.ENV",
        ".env",
        "other/.env",
        "nested/.env.dev",
        "nested/.env.tfskey",
    ] {
        assert!(!rules.sync_path(forbidden));
    }
    for forbidden in [
        "../.env",
        "/private.pem",
        "x\\key.pem",
        "X:foo.env",
        "plain.txt",
        "stolen.tfskey",
        ".env.tfskey",
        ".env.exe",
        ".env.db",
        "work.session",
        "secret.lnk",
        "tdata/secret.key",
        ".ssh/id_rsa",
        ".git/private.pem",
        "ignored.pem",
        ".hidden/one.env",
        "~hidden.pem",
    ] {
        let invalid = Rules {
            approved_secrets: [forbidden.into()].into(),
            ..rules.clone()
        };
        assert!(invalid.validate(false).is_err(), "{forbidden}");
        assert!(
            !invalid.sync_path(forbidden) || forbidden == "plain.txt",
            "{forbidden}"
        );
    }
    assert!(
        serde_json::to_value(Rules::SYNC)?
            .get("ApprovedSecrets")
            .is_none()
    );
    Ok(())
}
