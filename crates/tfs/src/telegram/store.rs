//! Saved Messages protocol. Document names are lookup hints only.
use crate::{checkpoint, engine};
use anyhow::{Context, Result, ensure};
use std::{
    collections::{BTreeMap, HashMap},
    fs::{self, File},
    io::{Read, Seek, SeekFrom, Write},
    path::{Path, PathBuf},
};
use tfs_agent::Restore;
use tfs_archive::{Archive, BlockRef, Manifest};

pub(super) trait Mailbox {
    fn send(&mut self, file: &Path) -> Result<i64>;
    fn download(&mut self, id: i64, dest: &Path) -> Result<()>;
}

pub(super) type History = HashMap<String, i64>;

// Only include records reachable from the selected snapshot. Uploading the whole
// source volume could disclose unrelated versions or unverified trailing bytes.
struct Volume<'a> {
    id: &'a str,
    blocks: Vec<&'a BlockRef>,
    name: String,
    bytes: u64,
}

fn volumes<'a>(tag: &str, manifest: &'a Manifest) -> Result<Vec<Volume<'a>>> {
    engine::validate(manifest)?;
    let mut groups = BTreeMap::<&str, BTreeMap<u64, &BlockRef>>::new();
    for b in manifest.entries.iter().flat_map(|e| &e.blocks) {
        if let Some(other) = groups.entry(&b.volume).or_default().insert(b.offset, b) {
            ensure!(
                (&other.hash, other.len, other.stored_len) == (&b.hash, b.len, b.stored_len),
                "Противоречивые ссылки на одну запись"
            );
        }
    }
    groups
        .into_iter()
        .map(|(id, records)| {
            let mut bytes = 0;
            let mut end = 0;
            let mut identity = blake3::Hasher::new();
            identity.update(b"TFS-saved-v1");
            identity.update(id.as_bytes());
            for b in records.values() {
                ensure!(b.offset >= end, "Пересечение записей в томе");
                end = b.offset + b.stored_len;
                bytes += b.stored_len;
                identity.update(&b.offset.to_le_bytes());
                identity.update(&b.stored_len.to_le_bytes());
            }
            let name = format!("tfs-{tag}-v-{}.bin", identity.finalize().to_hex());
            Ok(Volume {
                id,
                blocks: records.into_values().collect(),
                name,
                bytes,
            })
        })
        .collect()
}

fn root_name(tag: &str, id: u64) -> String {
    format!("tfs-{tag}-s-{id}.bin")
}

pub(super) fn probe(
    session: &mut tfs_telegram::Session,
    tag: &str,
    history: &History,
    archive: &Archive,
    id: u64,
) -> Result<()> {
    let manifest = archive.load(id)?;
    let volume = volumes(tag, &manifest)?
        .into_iter()
        .max_by_key(|v| v.bytes)
        .context("Нет данных")?;
    let message = *history
        .get(&volume.name)
        .context("Том не найден в Избранном")?;
    let n = volume.blocks.len();
    ensure!(
        n >= 3,
        "Для замера нужны хотя бы три разные записи в одном томе"
    );
    for (label, idx) in [("Начало", 0), ("Середина", n / 2), ("Конец", n - 1)] {
        let offset = volume.blocks[..idx].iter().map(|b| b.stored_len).sum();
        let expected = archive.export_record(volume.blocks[idx])?;
        let sample = session.probe(message, &volume.name, offset, &expected)?;
        println!(
            "{label}, смещение {offset}, запрос {} Б за {} мс, входящий трафик сессии {} Б, кэш до запроса {} Б, после {} Б",
            expected.len(),
            sample.elapsed.as_millis(),
            sample.session_bytes,
            sample.cached_before,
            sample.cached_after
        );
    }
    Ok(())
}

pub(super) fn candidates(tag: &str, history: &History) -> Vec<u64> {
    let prefix = format!("tfs-{tag}-s-");
    let mut ids = history
        .keys()
        .filter_map(|s| {
            let n = s
                .strip_prefix(&prefix)?
                .strip_suffix(".bin")?
                .parse::<u64>()
                .ok()?;
            (n > 0 && s == &root_name(tag, n)).then_some(n)
        })
        .collect::<Vec<_>>();
    ids.sort_unstable();
    ids
}

fn digest(path: &Path) -> Result<blake3::Hash> {
    let mut hash = blake3::Hasher::new();
    hash.update_reader(File::open(path)?)?;
    Ok(hash.finalize())
}

pub(super) struct Transfer<'a, M> {
    pub mailbox: &'a mut M,
    pub history: &'a History,
    pub profile: &'a Path,
    pub account: i64,
    pub tag: &'a str,
}

impl<M: Mailbox> Transfer<'_, M> {
    /// Fetch to a fresh directory. Never use a path supplied by a message.
    fn fetch(&mut self, name: &str, dir: &Path) -> Result<PathBuf> {
        checkpoint()?;
        let id = self
            .history
            .get(name)
            .context("В Избранном отсутствует документ снимка")?;
        let path = dir.join(name);
        self.mailbox.download(*id, &path)?;
        Ok(path)
    }

    fn publish(&mut self, name: &str, path: &Path, retry: bool) -> Result<bool> {
        checkpoint()?;
        let pending = self
            .profile
            .join(format!("{}-{name}.pending", self.account));
        let sent = if self.history.contains_key(name) {
            // Reconcile an unknown send outcome by content, never by name alone.
            let tmp = tempfile::tempdir_in(self.profile)?;
            let candidate = self.fetch(name, tmp.path())?;
            ensure!(
                digest(&candidate)? == digest(path)?,
                "Содержимое одноимённого документа отличается. Отправка остановлена"
            );
            false
        } else {
            if pending.try_exists()? {
                ensure!(
                    retry,
                    "Статус прежней отправки неизвестен. Проверьте Избранное перед --retry-uncertain"
                );
            } else {
                let mut file = File::create_new(&pending)?;
                file.write_all(digest(path)?.as_bytes())?;
                file.sync_all()?;
            }
            let id = self.mailbox.send(path)?;
            ensure!(id > 0, "Нет подтверждения отправки");
            true
        };
        if pending.try_exists()? {
            fs::remove_file(pending)?;
        }
        Ok(sent)
    }

    pub fn push(
        &mut self,
        archive: &Archive,
        id: u64,
        confirm: bool,
        retry: bool,
    ) -> Result<usize> {
        let (manifest, root) = archive.export_root(id)?;
        let groups = volumes(self.tag, &manifest)?;
        let bytes = groups.iter().map(|v| v.bytes).sum::<u64>() + root.len() as u64;
        println!(
            "Избранное (аккаунт {}), снимок {id}, {} документов, {bytes} байт до сверки",
            self.account,
            groups.len() + 1
        );
        if !confirm {
            println!("Предпросмотр. Для отправки повторите с --confirm.");
            return Ok(0);
        }
        // Confirm whole-file integrity before issuing the first send request.
        engine::read_snapshot(archive, id, None, None)?;
        let root_name = root_name(self.tag, id);
        let root_dir = tempfile::tempdir_in(self.profile)?;
        let root_path = root_dir.path().join(&root_name);
        fs::write(&root_path, root)?;
        let committed = self.history.contains_key(&root_name);
        if committed {
            self.publish(&root_name, &root_path, retry)?;
        }
        let mut count = 0;
        for group in groups {
            let dir = tempfile::tempdir_in(self.profile)?;
            let file = dir.path().join(&group.name);
            let mut out = File::create_new(&file)?;
            for block in group.blocks {
                checkpoint()?;
                out.write_all(&archive.export_record(block)?)?;
            }
            out.sync_all()?;
            drop(out);
            count += usize::from(self.publish(&group.name, &file, retry)?);
        }
        if !committed {
            count += usize::from(self.publish(&root_name, &root_path, retry)?);
        }
        println!(
            "Снимок {id} опубликован. Отправлено документов: {count}. Для проверки восстановления используйте pull."
        );
        Ok(count)
    }

    pub fn pull(&mut self, key: &Path, id: u64, dest: &Path) -> Result<()> {
        let stage = Restore::tracked(dest, self.profile)?;
        stage.mkdir("volumes")?;
        stage.mkdir("snapshots")?;
        {
            let tmp = tempfile::tempdir_in(self.profile)?;
            let path = self.fetch(&root_name(self.tag, id), tmp.path())?;
            let mut input = File::open(path)?;
            ensure!(
                (80..=64 * 1024 * 1024 + 80).contains(&input.metadata()?.len()),
                "Неверный размер корня"
            );
            let mut header = [0u8; 40];
            input.read_exact(&mut header)?;
            let mut file = stage.create("archive.tfs")?;
            file.write_all(&header)?;
            file.sync_all()?;
            let mut snapshot = stage.create(&format!("snapshots/{id:020}.tfs"))?;
            std::io::copy(&mut input, &mut snapshot)?;
            snapshot.sync_all()?;
        }
        let archive = Archive::open(stage.staging_path(), key)?;
        let manifest = archive.load(id)?;
        let groups = volumes(self.tag, &manifest)?;
        let needed = groups
            .iter()
            .filter_map(|v| v.blocks.last())
            .map(|b| b.offset + b.stored_len)
            .sum();
        tfs_agent::check_space(dest.parent().context("Укажите папку")?, needed)?;
        for group in groups {
            let tmp = tempfile::tempdir_in(self.profile)?;
            let mut input = File::open(self.fetch(&group.name, tmp.path())?)?;
            ensure!(
                input.metadata()?.len() == group.bytes,
                "Размер загруженного тома не совпадает"
            );
            let mut file = stage.create(&format!("volumes/{}.tfs", group.id))?;
            for block in group.blocks {
                checkpoint()?;
                file.seek(SeekFrom::Start(block.offset))?;
                let copied = std::io::copy(&mut (&mut input).take(block.stored_len), &mut file)?;
                ensure!(copied == block.stored_len, "Том усечён");
            }
            file.sync_all()?;
        }
        engine::read_snapshot(&archive, id, None, None)?;
        stage.commit()?;
        println!("Зашифрованный архив сохранён. Для извлечения файлов используйте restore.");
        Ok(())
    }
}
