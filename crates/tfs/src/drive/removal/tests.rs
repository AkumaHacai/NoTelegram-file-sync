use super::*;

use tfs_telegram::{RemovalDocument, RemovalPart};

const CHAT: i64 = -99;
const ROOT: &str = "Документы";

#[derive(Default)]
struct Fake {
    history: RemovalHistory,
    deletes: Vec<Vec<i64>>,
    deny: Option<i64>,
    fail: Option<usize>,
    late_reference: Option<i64>,
    uncertain_absence: bool,
}

fn original(id: i64, path: &str) -> RemovalDocument {
    let file = DriveFile {
        id,
        chat_id: CHAT,
        mine: true,
        caption: format!("#TFS1 {}\n{path}", blake3::hash(b"abc")),
        name: path.rsplit('/').next().unwrap().into(),
        size: 3,
        date: 123,
        unique_id: format!("uid-{id}"),
    };
    RemovalDocument {
        raw: file.clone(),
        logical: file,
        parts: Vec::new(),
    }
}
fn revision(id: i64, root: i64, prev: i64, path: Option<&str>) -> RemovalDocument {
    let mut doc = original(id, "a.txt");
    let hash = blake3::hash(format!("uid-{prev}").as_bytes());
    doc.logical.caption = format!(
        "#TFSVersion1_{root} {prev} {hash} {}{}",
        blake3::hash(b"new"),
        path.map_or(String::new(), |p| format!("\n{p}"))
    );
    doc.raw = doc.logical.clone();
    doc
}
fn scope(dir: &Path) -> Scope<'_> {
    Scope {
        profile: dir,
        chat: CHAT,
        account: 77,
    }
}
impl Fake {
    fn add(&mut self, doc: RemovalDocument) {
        self.history.documents.insert(doc.raw.id, doc);
    }
    fn joined(&mut self, id: i64, path: &str, ids: &[i64]) {
        let mut doc = original(id, path);
        doc.logical.size = ids.len() as u64 * 3;
        if ids.is_empty() {
            doc.logical.caption = format!("#TFS1 {}\n{path}", blake3::hash(b""));
        }
        doc.logical.unique_id = format!("tfsjoin1:uid-{id}");
        doc.raw.name = format!("{}.tfsjoin", blake3::hash(path.as_bytes()));
        doc.raw.caption = format!(
            "#TFSJoin1 {}\n{}\n{}",
            doc.logical.size, doc.logical.name, doc.logical.caption
        );
        for &piece in ids {
            let mut chunk = original(piece, &format!("{piece}.tfschunk")).raw;
            chunk.caption.clear();
            doc.parts.push(RemovalPart {
                id: piece,
                name: chunk.name.clone(),
                size: chunk.size,
            });
            self.history.chunks.insert(piece, chunk);
        }
        self.add(doc);
    }
}

impl Remote for Fake {
    fn history(&mut self, _: bool) -> Result<RemovalHistory> {
        Ok(RemovalHistory {
            documents: self.history.documents.clone(),
            chunks: self.history.chunks.clone(),
            protected: self.history.protected.clone(),
            uncertain: self.history.uncertain,
        })
    }
    fn check(&mut self, files: &[DriveFile]) -> Result<()> {
        ensure!(!files.is_empty() && files.len() <= BATCH, "size");
        for file in files {
            ensure!(Some(file.id) != self.deny, "rights");
            ensure!(
                self.history
                    .documents
                    .get(&file.id)
                    .map(|d| &d.raw)
                    .or_else(|| self.history.chunks.get(&file.id))
                    == Some(file),
                "changed"
            );
        }
        Ok(())
    }
    fn delete(&mut self, files: &[DriveFile]) -> Result<()> {
        self.check(files)?;
        if Some(self.deletes.len()) == self.fail {
            anyhow::bail!("FLOOD_WAIT_30")
        }
        self.deletes.push(files.iter().map(|f| f.id).collect());
        for file in files {
            self.history.documents.remove(&file.id);
            self.history.chunks.remove(&file.id);
        }
        if let Some(id) = self.late_reference.take() {
            self.history.protected.insert(id);
        }
        Ok(())
    }
    fn missing(&mut self, ids: &[i64]) -> Result<bool> {
        Ok(!self.uncertain_absence
            && ids.iter().all(|id| {
                !self.history.documents.contains_key(id) && !self.history.chunks.contains_key(id)
            }))
    }
}

#[test]
fn exact_root_removes_its_versions_and_not_neighbors_archive_keys_or_ordinary_uploads() -> Result<()>
{
    let dir = tempfile::tempdir()?;
    let profile = dir.path().canonicalize()?;
    let s = scope(&profile);
    let mut remote = Fake::default();
    let path = "Документы/проект/a.txt";
    remote.add(original(11, path));
    remote.add(original(12, "Документы 2/проект/a.txt"));
    remote.add(revision(13, 11, 11, None));
    remote.add(revision(14, 11, 13, Some(path)));
    remote.add(original(15, path));
    remote.add(original(16, "Документы/c.txt"));
    for (i, suffix) in [
        "tfspart",
        "tfsbackup",
        "tfswrapped",
        "tfskey",
        "tfsjoin",
        "tfschunk",
    ]
    .iter()
    .enumerate()
    {
        remote.add(original(20 + i as i64, &format!("Документы/key.{suffix}")));
    }
    let mut plain = original(29, path);
    plain.logical.caption.clear();
    plain.raw = plain.logical.clone();
    remote.add(plain);
    assert_eq!(
        list(&mut remote, s)?["roots"],
        json!(["Документы", "Документы 2"])
    );
    let mut remover = Remover::default();
    let preview = remover.review(&mut remote, s, ROOT)?;
    assert_eq!(preview["entries"], 2);
    assert_eq!(preview["versions"], 5);
    assert_eq!(
        preview["examples"],
        json!([
            {"path":"Документы/c.txt","versions":1},
            {"path":path,"versions":4}
        ])
    );
    assert_eq!(preview["bytes"], 15);
    assert!(remote.deletes.is_empty() && !s.journal().exists());
    let token = preview["token"].as_str().unwrap();
    let done = remover.execute(&mut remote, s, ROOT, token)?;
    assert_eq!(done["removed"], 5);
    assert_eq!(remote.deletes, [vec![16, 15, 14], vec![13], vec![11]]);
    assert!(!s.journal().exists());
    assert!(remover.execute(&mut remote, s, ROOT, token).is_err());
    Ok(())
}

#[test]
fn preview_examples_include_empty_folders_and_limit_paths_without_limiting_the_plan() -> Result<()>
{
    let dir = tempfile::tempdir()?;
    let profile = dir.path().canonicalize()?;
    let mut remote = Fake::default();
    remote.joined(1, &format!("{ROOT}/a/{}", sync::EMPTY_DIR), &[]);
    remote.joined(2, &format!("{ROOT}/b.txt"), &[]);
    for id in 3..=13 {
        remote.add(original(id, &format!("{ROOT}/b{id}.txt")));
    }
    let mut remover = Remover::default();
    let preview = remover.review(&mut remote, scope(&profile), ROOT)?;
    assert_eq!(preview["entries"], 13);
    assert_eq!(preview["versions"], 13);
    assert_eq!(preview["examples"].as_array().unwrap().len(), 10);
    assert_eq!(
        preview["examples"][0],
        json!({"path":"Документы/a/","versions":1})
    );
    assert_eq!(
        preview["examples"][1],
        json!({"path":"Документы/b.txt","versions":1})
    );
    assert!(remote.deletes.is_empty());
    let done = remover.execute(
        &mut remote,
        scope(&profile),
        ROOT,
        preview["token"].as_str().unwrap(),
    )?;
    assert_eq!(done["removed"], 13);
    assert!(remote.history.documents.is_empty());
    Ok(())
}

#[test]
fn malformed_or_unrelated_revision_cannot_authorize_deletion() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let mut remote = Fake::default();
    remote.add(original(1, "Документы/a.txt"));
    remote.add(original(2, "Other/a.txt"));
    for bad in [
        revision(3, 1, 1, Some("Other/a.txt")),
        revision(3, 1, 2, None),
        revision(3, 2, 2, Some("Документы/a.txt")),
    ] {
        remote.add(bad);
        assert!(prepare(&mut remote, scope(dir.path()), ROOT).is_err());
    }
    remote.add(revision(3, 1, 1, None));
    remote
        .history
        .documents
        .get_mut(&1)
        .unwrap()
        .logical
        .unique_id = "changed".into();
    assert!(prepare(&mut remote, scope(dir.path()), ROOT).is_err());
    assert!(remote.deletes.is_empty());
    Ok(())
}

#[test]
fn shared_ambiguous_and_newly_referenced_parts_are_never_removed() -> Result<()> {
    for uncertain in [false, true] {
        let dir = tempfile::tempdir()?;
        let path = dir.path().canonicalize()?;
        let s = scope(&path);
        let mut remote = Fake::default();
        remote.joined(20, "Документы/movie.mkv", &[1, 2, 3, 4, 5]);
        remote.joined(21, "Other/movie.mkv", &[2, 6]);
        remote.history.protected.insert(4);
        remote.history.uncertain = uncertain;
        remote.history.chunks.get_mut(&5).unwrap().size += 1;
        remote.late_reference = Some(3);
        let mut remover = Remover::default();
        let preview = remover.review(&mut remote, s, ROOT)?;
        assert_eq!(preview["parts"], if uncertain { 0 } else { 2 });
        let done = remover.execute(&mut remote, s, ROOT, preview["token"].as_str().unwrap())?;
        assert_eq!(done["retained"], if uncertain { 5 } else { 4 });
        assert_eq!(
            remote.deletes,
            if uncertain {
                vec![vec![20]]
            } else {
                vec![vec![20], vec![1]]
            }
        );
        assert!(remote.history.documents.contains_key(&21));
        assert!((2..=6).all(|id| remote.history.chunks.contains_key(&id)));
    }
    Ok(())
}

#[test]
fn changed_history_rights_or_scope_and_wrong_confirmation_invalidate_the_preview() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let mut remote = Fake::default();
    let s = scope(dir.path());
    remote.add(original(1, "Документы/a.txt"));
    let mut remover = Remover::default();
    for change in 0..7 {
        let preview = remover.review(&mut remote, s, ROOT)?;
        let mut token = preview["token"].as_str().unwrap();
        let mut now = s;
        let mut name = ROOT;
        match change {
            0 => now.chat = -11,
            1 => now.account = 999,
            2 => name = "Other",
            3 => token = "wrong",
            4 => remote.deny = Some(1),
            5 => remote.add(original(2, "Документы/b.txt")),
            _ => remote.history.documents.get_mut(&1).unwrap().raw.unique_id = "edited".into(),
        }
        assert!(remover.execute(&mut remote, now, name, token).is_err());
        assert!(remover.execute(&mut remote, s, ROOT, token).is_err());
        assert!(remote.deletes.is_empty() && !s.journal().exists());
        remote.deny = None;
    }
    Ok(())
}

struct Cancelled;
impl transfer::Monitor for Cancelled {
    fn cancelled(&self) -> bool {
        true
    }
    fn progress(&self, _: u64, _: u64, _: bool) -> Result<()> {
        Ok(())
    }
}

#[test]
fn unreadable_or_changed_journal_prevents_the_first_delete() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let path = dir.path().canonicalize()?;
    let s = scope(&path);
    let mut remote = Fake::default();
    remote.add(original(1, "Документы/a.txt"));
    let mut remover = Remover::default();
    let preview = remover.review(&mut remote, s, ROOT)?;
    fs::write(s.journal(), b"broken")?;
    assert!(
        remover
            .execute(&mut remote, s, ROOT, preview["token"].as_str().unwrap())
            .is_err()
    );
    assert!(remote.deletes.is_empty());
    assert_eq!(fs::read(s.journal())?, b"broken");
    assert!(list(&mut remote, s).is_err());
    Ok(())
}

#[test]
fn cancel_leaves_no_intent_and_no_side_effects() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let mut remote = Fake::default();
    let s = scope(dir.path());
    remote.add(original(1, "Документы/a.txt"));
    let mut remover = Remover::default();
    let preview = remover.review(&mut remote, s, ROOT)?;
    let result = transfer::monitored(Cancelled, || {
        remover.execute(&mut remote, s, ROOT, preview["token"].as_str().unwrap())
    });
    assert!(result.unwrap_err().is::<transfer::Cancelled>());
    assert!(remote.deletes.is_empty() && !s.journal().exists());
    Ok(())
}

#[test]
fn interrupted_batches_resume_after_restart_only_with_reapproval_and_verified_absence() -> Result<()>
{
    let dir = tempfile::tempdir()?;
    let path = dir.path().canonicalize()?;
    let s = scope(&path);
    let mut remote = Fake::default();
    for i in 1..=51 {
        remote.add(original(i, &format!("Документы/{i}.txt")));
    }
    let mut remover = Remover::default();
    let preview = remover.review(&mut remote, s, ROOT)?;
    remote.fail = Some(1);
    assert!(
        remover
            .execute(&mut remote, s, ROOT, preview["token"].as_str().unwrap())
            .is_err()
    );
    assert_eq!(remote.deletes.len(), 1);
    assert_eq!(remote.deletes[0].len(), 50);
    assert!(check_sync(&path, s.account, CHAT, ROOT).is_err());
    check_sync(&path, s.account, CHAT, "Другие")?;
    check_sync(&path, s.account, CHAT - 1, ROOT)?;
    check_sync(&path, s.account + 1, CHAT, ROOT)?;
    remote.fail = None;
    let mut restarted = Remover::default();
    let roots = list(&mut remote, s)?;
    assert_eq!(roots["pending"], true);
    assert_eq!(roots["roots"], json!([ROOT]));
    remote.uncertain_absence = true;
    assert!(restarted.review(&mut remote, s, ROOT).is_err());
    remote.uncertain_absence = false;
    remote.add(original(55, "Документы/late.txt"));
    assert!(restarted.review(&mut remote, s, ROOT).is_err());
    remote.history.documents.remove(&55);
    let plan = restarted.review(&mut remote, s, ROOT)?;
    assert_eq!(plan["versions"], 1);
    assert_eq!(plan["resuming"], true);
    assert_eq!(remote.deletes.len(), 1);
    restarted.execute(&mut remote, s, ROOT, plan["token"].as_str().unwrap())?;
    assert_eq!(remote.deletes[1], [1]);
    assert!(!s.journal().exists());
    Ok(())
}

#[test]
fn orphaned_parts_resume_without_using_unapproved_chunks() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let path = dir.path().canonicalize()?;
    let s = scope(&path);
    let mut remote = Fake::default();
    remote.joined(20, "Документы/a.mkv", &[1, 2]);
    remote.joined(30, "Other/b.mkv", &[3, 4]);
    remote.fail = Some(1);
    let mut remover = Remover::default();
    let preview = remover.review(&mut remote, s, ROOT)?;
    assert!(
        remover
            .execute(&mut remote, s, ROOT, preview["token"].as_str().unwrap())
            .is_err()
    );
    assert_eq!(remote.deletes, [vec![20]]);
    remote.fail = None;
    remote.history.protected.insert(2);
    let mut restarted = Remover::default();
    let preview = restarted.review(&mut remote, s, ROOT)?;
    assert_eq!(preview["versions"], 0);
    assert_eq!(preview["parts"], 1);
    restarted.execute(&mut remote, s, ROOT, preview["token"].as_str().unwrap())?;
    assert_eq!(remote.deletes, [vec![20], vec![1]]);
    assert!(remote.history.chunks.contains_key(&2));
    Ok(())
}

#[test]
fn desktop_removal_requests_cannot_supply_message_ids_or_switch_destinations() -> Result<()> {
    use super::super::Request;
    for mut value in [
        json!({"op":"removefolders","chat":CHAT}),
        json!({"op":"removeplan","chat":CHAT,"root":ROOT}),
        json!({"op":"removecommit","chat":CHAT,"root":ROOT,"token":"t"}),
        json!({"op":"removekeep","chat":CHAT,"root":ROOT}),
    ] {
        let request: Request = serde_json::from_value(value.clone())?;
        assert_eq!(request.worker_chat(), Some(CHAT));
        assert!(request.check_destination(CHAT - 1).is_err());
        value["message_ids"] = json!([22]);
        assert!(serde_json::from_value::<Request>(value).is_err());
    }
    Ok(())
}

#[test]
fn failed_progress_delivery_does_not_orphan_legacy_revisions_or_retry_a_batch() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let path = dir.path().canonicalize()?;
    let s = scope(&path);
    let mut remote = Fake::default();
    remote.add(original(1, "Документы/a.txt"));
    remote.add(revision(2, 1, 1, None));
    remote.add(revision(3, 1, 2, None));
    let mut remover = Remover::default();
    let preview = remover.review(&mut remote, s, ROOT)?;
    let result = remover.delete(
        &mut remote,
        s,
        ROOT,
        preview["token"].as_str().unwrap(),
        &mut |event| {
            assert_eq!(event, json!({"event":"removal","done":1,"total":3}));
            anyhow::bail!("lost connection")
        },
    );
    assert!(result.is_err());
    assert_eq!(remote.deletes, [vec![3]]);
    let mut restarted = Remover::default();
    let preview = restarted.review(&mut remote, s, ROOT)?;
    assert_eq!(preview["versions"], 2);
    let mut progress = Vec::new();
    restarted.delete(
        &mut remote,
        s,
        ROOT,
        preview["token"].as_str().unwrap(),
        &mut |event| {
            progress.push(event["done"].as_i64().unwrap());
            Ok(())
        },
    )?;
    assert_eq!(progress, [1, 2]);
    assert_eq!(remote.deletes, [vec![3], vec![2], vec![1]]);
    Ok(())
}
