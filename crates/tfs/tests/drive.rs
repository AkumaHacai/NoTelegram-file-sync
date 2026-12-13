//! Exercise the real child process without credentials or network access.
use serde_json::Value;
use std::io::Write;
use std::process::{Command, Stdio};

#[test]
fn desktop_pipe_is_idle_until_login_and_isolates_profiles() {
    let dir = tempfile::tempdir().unwrap();
    let run = |test: bool, request: &str| {
        let mut cmd = Command::new(env!("CARGO_BIN_EXE_tfs"));
        cmd.arg("drive");
        if test {
            cmd.arg("--test");
        }
        let mut child = cmd
            .env("LOCALAPPDATA", dir.path())
            .env("HOME", dir.path())
            .env_remove("TFS_API_ID")
            .env_remove("TFS_API_HASH")
            .env_remove("TFS_TDJSON")
            .current_dir(dir.path())
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .spawn()
            .unwrap();
        child
            .stdin
            .take()
            .unwrap()
            .write_all(request.as_bytes())
            .unwrap();
        let reply = child.wait_with_output().unwrap();
        assert!(reply.status.success());
        assert!(reply.stderr.is_empty());
        String::from_utf8(reply.stdout).unwrap()
    };
    assert!(run(false, "").is_empty());
    let response: Value = serde_json::from_str(&run(false, "{\"op\":\"list\"}\r\n")).unwrap();
    assert_eq!(response["ok"], false);
    assert_eq!(dir.path().read_dir().unwrap().count(), 0);
    for test in [true, false] {
        let reply = run(test, "{\"op\":\"login\"}\r\n");
        let response: Value = serde_json::from_str(&reply).unwrap();
        assert_eq!(response["ok"], false);
        assert!(response["error"].as_str().is_some_and(|s| !s.is_empty()));
        assert!(
            dir.path()
                .join(if test {
                    "TFS-Telegram-Test"
                } else {
                    "TFS-Telegram"
                })
                .is_dir()
        );
        if test {
            assert!(!dir.path().join("TFS-Telegram").exists());
        }
    }
    assert_eq!(dir.path().read_dir().unwrap().count(), 2);
}
