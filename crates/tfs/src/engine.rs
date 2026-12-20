use crate::{Source, checkpoint};
use anyhow::{Context, Result, ensure};
use std::{
    collections::{HashMap, HashSet},
    fs::File,
    io::{Read, Write},
    path::Path,
    time::{Duration, UNIX_EPOCH},
};
use tfs_agent::{Restore, check_space, open_source, scan_excluding, validate_path};
use tfs_archive::{Archive, BLOCK_SIZE, BlockRef, Entry, Manifest};

pub(crate) fn validate(manifest: &Manifest) -> Result<()> {
    let mut paths = HashMap::new();
    for e in &manifest.entries {
        validate_path(&e.path)?;
        let name = e.path.to_uppercase();
        ensure!(
            paths.insert(name, e.directory).is_none(),
            "Конфликт имён внутри снимка"
        );
    }
    for e in &manifest.entries {
        if let Some((parent, _)) = e.path.rsplit_once('/') {
            ensure!(
                paths.get(&parent.to_uppercase()) == Some(&true),
                "Отсутствует родительский каталог"
            );
        }
    }
    Ok(())
}

fn total<'a>(mut entries: impl Iterator<Item = &'a Entry>) -> Result<u64> {
    entries.try_fold(0_u64, |sum, e| {
        sum.checked_add(e.size).context("Переполнение размера")
    })
}

fn unchanged(a: &Manifest, b: &Manifest) -> bool {
    a.entries.len() == b.entries.len()
        && a.entries.iter().zip(&b.entries).all(|(x, y)| {
            (x.directory, &x.path, x.size, x.modified_ns, &x.hash)
                == (y.directory, &y.path, y.size, y.modified_ns, &y.hash)
        })
}

fn check_file(file: &File, size: u64, modified: Option<u64>) -> Result<()> {
    let m = file.metadata()?;
    let mtime = m
        .modified()?
        .duration_since(UNIX_EPOCH)
        .ok()
        .and_then(|d| d.as_nanos().try_into().ok());
    ensure!(
        m.is_file() && m.len() == size && mtime == modified,
        "Файл изменился во время копирования"
    );
    Ok(())
}

pub fn backup(repo: &Path, archive: &Archive, src: &Source) -> Result<()> {
    let scan = || scan_excluding(&src.source, &src.excluded);
    let items = scan()?;
    let refs = items.iter().try_fold(0_u64, |count, item| {
        count
            .checked_add(item.size.div_ceil(BLOCK_SIZE as u64))
            .context("Слишком много блоков")
    })?;
    ensure!(refs <= 400_000, "Превышен лимит 400 000 блоков в снимке");
    let mut known = HashMap::<String, BlockRef>::new();
    let previous = archive
        .list()?
        .into_iter()
        .max()
        .map(|id| archive.load(id))
        .transpose()?;
    if let Some(manifest) = &previous {
        validate(manifest)?;
        for b in manifest.entries.iter().flat_map(|e| &e.blocks) {
            known.entry(b.hash.clone()).or_insert_with(|| b.clone());
        }
    }
    // Every old block reused in a new snapshot is authenticated once per run.
    // Re-create damaged blocks from the live source without rewriting history.
    let mut checked = HashSet::new();
    let mut added = 0_u64;
    let mut reused = 0_u64;
    let mut writer = archive.writer()?;
    let mut buf = vec![0; BLOCK_SIZE];
    let mut space_budget = 0_u64;
    let mut entries = Vec::with_capacity(items.len());
    for item in &items {
        checkpoint()?;
        let mut entry = Entry {
            path: item.path.clone(),
            directory: item.directory,
            size: item.size,
            hash: String::new(),
            blocks: vec![],
            modified_ns: item.modified_ns,
        };
        if !item.directory {
            let mut file = open_source(&src.source, item)?;
            check_file(&file, item.size, item.modified_ns)?;
            let mut hash = blake3::Hasher::new();
            let mut left = item.size;
            while left > 0 {
                checkpoint()?;
                let n = left.min(BLOCK_SIZE as u64) as usize;
                let bytes = &mut buf[..n];
                file.read_exact(bytes)?;
                hash.update(bytes);
                let digest = blake3::hash(bytes).to_hex().to_string();
                let existing = known.get(&digest).filter(|b| {
                    checked.contains(&digest) || archive.read(b).is_ok_and(|v| v == bytes)
                });
                let block = if let Some(b) = existing {
                    reused += 1;
                    b.clone()
                } else {
                    if known.contains_key(&digest) {
                        eprintln!(
                            "Не удалось прочитать старый блок. Пересоздаю его для нового снимка. Проверьте прежние версии."
                        );
                    }
                    // Bound space-query overhead on trees with many tiny files.
                    // A concurrent disk fill is still handled by write/sync errors.
                    let needed = n as u64 + 41;
                    if space_budget < needed {
                        space_budget = tfs_agent::available_space(repo)?.min(32 * 1024 * 1024);
                        ensure!(space_budget >= needed, "Недостаточно места для тома");
                    }
                    space_budget -= needed;
                    let b = writer.put(bytes)?;
                    known.insert(digest.clone(), b.clone());
                    added += 1;
                    b
                };
                checked.insert(digest);
                entry.blocks.push(block);
                left -= n as u64;
            }
            check_file(&file, item.size, item.modified_ns)?;
            entry.hash = hash.finalize().to_hex().to_string();
        }
        entries.push(entry);
    }
    let manifest = Manifest { entries };
    validate(&manifest)?;
    let bytes = total(manifest.entries.iter())?;
    checkpoint()?;
    ensure!(
        scan()? == items,
        "Состав или содержимое папки изменилось. Повторите копирование"
    );
    checkpoint()?;
    if added == 0 && previous.as_ref().is_some_and(|p| unchanged(p, &manifest)) {
        println!("Изменений нет. Новых блоков: 0");
    } else {
        let id = writer.commit(&manifest)?;
        println!(
            "Снимок {id} создан. Байт: {bytes}. Новых блоков: {added}. Повторно использовано: {reused}"
        );
    }
    Ok(())
}

pub fn list(archive: &Archive, files: bool, json: bool) -> Result<()> {
    let ids = archive.list()?;
    let mut summaries = Vec::new();
    if ids.is_empty() && !json {
        println!("Нет снимков");
    }
    for id in ids {
        let manifest = archive.load(id)?;
        validate(&manifest)?;
        if json {
            summaries.push(serde_json::json!({"id":id, "bytes":total(manifest.entries.iter())?, "entries":manifest.entries.len()}));
            continue;
        }
        println!(
            "Снимок {id}, записей {}, {} байт",
            manifest.entries.len(),
            total(manifest.entries.iter())?
        );
        if files {
            for entry in manifest.entries {
                println!(
                    "  {}\t{}",
                    if entry.directory {
                        "dir".to_string()
                    } else {
                        entry.size.to_string()
                    },
                    entry.path
                );
            }
        }
    }
    if json {
        serde_json::to_writer(std::io::stdout().lock(), &summaries)?;
    }
    Ok(())
}

/// Verify and restore share exactly the same authenticated read path.
pub fn read_snapshot(
    archive: &Archive,
    id: u64,
    output: Option<(&Path, &Path)>,
    only: Option<&str>,
) -> Result<()> {
    let manifest = archive.load(id)?;
    validate(&manifest)?;
    let mut entries = manifest
        .entries
        .iter()
        .filter(|e| {
            only.is_none_or(|path| {
                e.path == path
                    || e.path
                        .strip_prefix(path)
                        .is_some_and(|rest| rest.starts_with('/'))
            })
        })
        .collect::<Vec<_>>();
    ensure!(
        only.is_none() || !entries.is_empty(),
        "Путь не найден в снимке"
    );
    entries.sort_by_key(|e| &e.path);
    let bytes = total(entries.iter().copied())?;
    let output = if let Some((dest, profile)) = output {
        check_space(
            dest.parent().context("Требуется родительская папка")?,
            bytes,
        )?;
        let out = Restore::tracked(dest, profile)
            .context("Не удалось подготовить папку восстановления")?;
        if let Some(path) = only {
            for (end, _) in path.match_indices('/') {
                out.mkdir(&path[..end])?;
            }
        }
        Some(out)
    } else {
        None
    };
    for entry in entries {
        checkpoint()?;
        if entry.directory {
            if let Some(out) = &output {
                out.mkdir(&entry.path)
                    .context("Не удалось создать подкаталог")?;
            }
            continue;
        }
        let mut file = output
            .as_ref()
            .map(|out| out.create(&entry.path).context("Не удалось создать файл"))
            .transpose()?;
        let mut hash = blake3::Hasher::new();
        let mut remaining = entry.size;
        for block in &entry.blocks {
            checkpoint()?;
            let data = archive.read(block)?;
            remaining = remaining
                .checked_sub(data.len() as u64)
                .context("Лишние байты в файле")?;
            hash.update(&data);
            if let Some(f) = &mut file {
                f.write_all(&data)?;
            }
        }
        ensure!(
            remaining == 0 && hash.finalize().to_hex().as_str() == entry.hash,
            "Не совпадает размер или хеш файла"
        );
        if let Some(f) = file {
            if let Some(ns) = entry.modified_ns {
                f.set_modified(UNIX_EPOCH + Duration::from_nanos(ns))
                    .context("Не удалось восстановить время изменения")?;
            }
            f.sync_all()?;
        }
    }
    checkpoint()?;
    if let Some(out) = output {
        out.commit()
            .context("Не удалось опубликовать проверенную папку")?;
        println!("Восстановлено и проверено: {bytes} байт из снимка {id}");
    } else {
        println!("Снимок {id} проверен. Байт: {bytes}");
    }
    Ok(())
}
