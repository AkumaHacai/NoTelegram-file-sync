use super::*;
use std::fs;

fn doc(id: i64, name: &str) -> DriveFile {
    DriveFile {
        id,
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
    pipe.show_qr(&[1, 2, 3])?;
    assert_eq!(pipe.password()?, "fake");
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
fn reject_keys_and_empty_files_before_transfer() -> Result<()> {
    let root = tempfile::tempdir()?;
    for (name, data) in [
        ("key.tfskey", "abc"),
        ("renamed.jpg", "TFSKEY01abc"),
        ("empty", ""),
    ] {
        let path = root.path().join(name);
        fs::write(&path, data)?;
        assert!(files::source(&path).is_err());
    }
    let path = root.path().join("мой файл.txt");
    fs::write(&path, b"ok")?;
    let (selected, _reader) = files::source(&path)?;
    assert_eq!(selected, path.canonicalize()?);
    Ok(())
}
