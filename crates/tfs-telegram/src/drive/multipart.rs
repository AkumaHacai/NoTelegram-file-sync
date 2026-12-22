//! Publish the catalog last. Only original, same-chat messages can be members.
//! The catalog filename commits to its bytes. No remote path is used for staging.
use super::*;
#[cfg(test)]
use std::io;
use std::io::{Seek, SeekFrom};

const MARK: &str = "#TFSJoin1 ";
const VERSION: &str = "tfsjoin1:";
const MAX_CHUNKS: u64 = 4096;
const MAX_MANIFEST: u64 = 2 * 1024 * 1024;
const INVALID: &str = "Не удалось проверить все части файла. Оригинал сохранён.";

pub(super) fn project(mut file: DriveFile) -> Option<DriveFile> {
    if file.name.ends_with(".tfschunk") {
        return None;
    }
    let Some(tag) = file.name.strip_suffix(".tfsjoin") else {
        return Some(file);
    };
    if !file.mine || file.size > MAX_MANIFEST || blake3::Hash::from_hex(tag).is_err() {
        return None;
    }
    let (size, body) = file.caption.strip_prefix(MARK)?.split_once('\n')?;
    let (name, caption) = body.split_once('\n')?;
    let size = size.parse::<u64>().ok()?;
    if size > MAX_CHUNKS * PREMIUM_LIMIT
        || size == 0 && hash_in_caption(caption).ok()? != blake3::hash(b"")
        || name.is_empty()
        || name.contains(['/', '\\', ':'])
        || name.chars().any(char::is_control)
        || name.ends_with(".tfsjoin")
        || name.ends_with(".tfschunk")
        || hash_in_caption(caption).is_err()
    {
        return None;
    }
    file.unique_id = format!("{VERSION}{tag}:{}", file.unique_id);
    file.name = name.to_owned();
    file.caption = caption.to_owned();
    file.size = size;
    Some(file)
}

pub(super) fn joined(file: &DriveFile) -> bool {
    file.unique_id.starts_with(VERSION)
}

// A newly published catalog was validated against the digests of all its
// parts. Bind that proof to this session's exact physical message.
pub(super) fn confirmed_join(file: &DriveFile, receipt: &Receipt) -> bool {
    joined(file) && file.unique_id == format!("{VERSION}{}:{}", receipt.digest, receipt.unique_id)
}

pub(super) fn hash_in_caption(caption: &str) -> Result<blake3::Hash> {
    let hex = if let Some(tag) = caption.strip_prefix("#TFS1 ") {
        tag.split_once('\n').context(INVALID)?.0
    } else {
        caption
            .strip_prefix("#TFSVersion1_")
            .and_then(|s| s.lines().next()?.split_whitespace().next_back())
            .context(INVALID)?
    };
    blake3::Hash::from_hex(hex).context(INVALID)
}

pub(super) fn chunk_name(hash: blake3::Hash, n: usize) -> String {
    // Telegram can truncate the stem to 64 characters. Keep the index inside it.
    if n == 0 {
        format!("{hash}.tfschunk")
    } else {
        format!("{}_{n:04}.tfschunk", &hash.to_string()[..56])
    }
}

pub(super) fn validate_catalog(
    data: &[u8],
    raw: &DriveFile,
    file: &DriveFile,
) -> Result<Vec<(i64, u64, String)>> {
    ensure!(
        raw.name == format!("{}.tfsjoin", blake3::hash(data)),
        INVALID
    );
    let (name, caption, size, parts): (String, String, u64, Vec<(i64, u64, String)>) =
        serde_json::from_slice(data).context(INVALID)?;
    ensure!(
        name == file.name
            && caption == file.caption
            && size == file.size
            && if size == 0 {
                parts.is_empty() && hash_in_caption(&caption)? == blake3::hash(b"")
            } else {
                (2..=MAX_CHUNKS as usize).contains(&parts.len())
            },
        INVALID
    );
    let mut previous = 0;
    let mut sum = 0;
    for (id, len, hash) in &parts {
        ensure!(
            *id > previous
                && *id < file.id
                && (1..=PREMIUM_LIMIT).contains(len)
                && blake3::Hash::from_hex(hash).is_ok(),
            INVALID
        );
        previous = *id;
        sum += len;
    }
    ensure!(sum == size, INVALID);
    Ok(parts)
}

fn write_chunk(
    input: &mut impl Read,
    output: &mut impl Write,
    size: u64,
    limit: u64,
    total: &mut blake3::Hasher,
    buf: &mut [u8],
) -> Result<blake3::Hasher> {
    let mut hash = blake3::Hasher::new();
    let mut left = limit.min(size - total.count());
    while left > 0 {
        transfer::check()?;
        let n = left.min(buf.len() as u64) as usize;
        input.read_exact(&mut buf[..n])?;
        output.write_all(&buf[..n])?;
        total.update(&buf[..n]);
        hash.update(&buf[..n]);
        left -= n as u64;
    }
    Ok(hash)
}

impl Session {
    /// The caller supplies a private staging file, never the editor's live path.
    /// The physical per-document cap still applies inside send_at.
    pub fn drive_send_sync(
        &mut self,
        path: &Path,
        caption: &str,
        checkpoint: &mut dyn FnMut() -> Result<()>,
    ) -> Result<DriveFile> {
        let limit = self.drive_limit()?;
        #[cfg(debug_assertions)]
        let limit = std::env::var("TFS_DEBUG_SYNC_PART_BYTES")
            .ok()
            .and_then(|v| v.parse::<u64>().ok())
            .filter(|n| *n >= 65536 && *n < limit)
            .unwrap_or(limit);
        let mut source = regular_file(path)?;
        let size = source.metadata()?.len();
        if size > 0 && size <= limit {
            // Sync supplies its own immutable staging path after releasing
            // the editor's file. Cloud revisions are already staged as well.
            drop(source);
            return self.send_at(self.drive_chat, path, caption, None, &mut |_| checkpoint());
        }
        let full = hash_in_caption(caption)?;
        let name = path.file_name().and_then(|v| v.to_str()).context(INVALID)?;
        ensure!(!name_ok(name), "Служебное имя архива NoTFS");
        let header = format!("{MARK}{size}\n{name}\n{caption}");
        ensure!(
            !name.chars().any(char::is_control)
                && header.encode_utf16().count() <= 1024
                && size.div_ceil(limit) <= MAX_CHUNKS,
            "Слишком длинный путь или слишком много частей файла"
        );
        // An empty document has a real, content-addressed catalog and no chunks.
        // Never send padding or a zero-byte physical document to Telegram.
        if size == 0 {
            ensure!(
                full == blake3::hash(b"") && !name.to_ascii_lowercase().ends_with(".tfskey"),
                INVALID
            );
            return self.publish_catalog(name, caption, size, &[], &header, checkpoint);
        }
        let mut first = [0; 8];
        source.read_exact(&mut first)?;
        ensure!(
            &first != b"TFSKEY01" && !name.to_ascii_lowercase().ends_with(".tfskey"),
            INVALID
        );
        source.seek(SeekFrom::Start(0))?;
        let temp = tempfile::Builder::new()
            .prefix("join-")
            .tempdir_in(&self.cache)?;
        let mut recent = self.recent_physical()?;
        recent.extend(
            self.drive_own_page(None, "")?
                .files
                .into_iter()
                .filter(|f| f.mine),
        );
        let mut parts: Vec<(i64, u64, String)> = Vec::new();
        let mut total = blake3::Hasher::new();
        let mut buf = vec![0; 256 * 1024];
        while total.count() < size {
            let path = temp.path().join(chunk_name(full, parts.len()));
            let mut out = File::create_new(&path)?;
            let hash = write_chunk(&mut source, &mut out, size, limit, &mut total, &mut buf)?;
            out.sync_all()?;
            drop(out);
            // An interrupted send can leave parts but no catalog. Reuse an
            // original only after verifying its bytes and increasing message ID.
            let prior = parts.last().map_or(0, |p| p.0);
            let existing = recent.iter().find(|f| {
                f.id > prior
                    && f.chat_id == self.drive_target_id()
                    && f.name == chunk_name(full, parts.len())
                    && f.size == hash.count()
                    && f.caption.is_empty()
            });
            let part = if let Some(found) = existing {
                let check = temp.path().join("check");
                ensure!(
                    self.read_physical(found, &check, Download::ForRead)? == hash.finalize(),
                    INVALID
                );
                fs::remove_file(check)?;
                found.clone()
            } else {
                self.drive_send_caption(&path, "")?
            };
            ensure!(
                part.mine && part.size == hash.count() && part.chat_id == self.drive_target_id(),
                INVALID
            );
            parts.push((part.id, part.size, hash.finalize().to_string()));
            fs::remove_file(path)?;
        }
        ensure!(
            source.metadata()?.len() == size && total.finalize() == full,
            INVALID
        );
        self.publish_catalog(name, caption, size, &parts, &header, checkpoint)
    }

    fn publish_catalog(
        &mut self,
        name: &str,
        caption: &str,
        size: u64,
        parts: &[(i64, u64, String)],
        header: &str,
        checkpoint: &mut dyn FnMut() -> Result<()>,
    ) -> Result<DriveFile> {
        let temp = tempfile::tempdir_in(&self.cache)?;
        let data = serde_json::to_vec(&(name, caption, size, parts))?;
        ensure!(data.len() as u64 <= MAX_MANIFEST, INVALID);
        let path = temp.path().join(format!("{}.tfsjoin", blake3::hash(&data)));
        fs::write(&path, &data)?;
        let raw = self.send_at(self.drive_chat, &path, header, None, &mut |_| checkpoint())?;
        let logical = project(raw.clone()).context(INVALID)?;
        validate_catalog(&data, &raw, &logical)?;
        Ok(logical)
    }

    pub(super) fn join_file(
        &mut self,
        file: &DriveFile,
        dest: &Path,
        mode: Download,
    ) -> Result<blake3::Hash> {
        let chat = if matches!(mode, Download::Restore(_)) {
            if file.chat_id == 0 {
                self.saved
            } else {
                file.chat_id
            }
        } else {
            ensure!(file.chat_id == self.drive_target_id(), INVALID);
            self.drive_chat
        };
        ensure!(file.mine && !dest.try_exists()?, INVALID);
        ensure!(!self.topics.whole(chat), crate::topics::CHOOSE);
        let raw = self.message_for(chat, file.id, mode)?.0;
        ensure!(project(raw.clone()).as_ref() == Some(file), INVALID);
        let full = hash_in_caption(&file.caption)?;
        let parent = dest.parent().context(INVALID)?;
        let dir = tempfile::tempdir_in(parent)?;
        let piece = dir.path().join("piece");
        self.read_physical(&raw, &piece, mode)?;
        let parts = validate_catalog(&fs::read(&piece)?, &raw, file)?;
        fs::remove_file(&piece)?;
        let mut output = NamedTempFile::new_in(parent)?;
        let mut total = blake3::Hasher::new();
        let mut buffer = vec![0; 256 * 1024];
        for (i, (id, len, digest)) in parts.into_iter().enumerate() {
            transfer::check()?;
            let chunk = self.message_for(chat, id, mode)?.0;
            ensure!(
                chunk.mine
                    && chunk.chat_id == file.chat_id
                    && chunk.name == chunk_name(full, i)
                    && chunk.size == len
                    && chunk.caption.is_empty(),
                INVALID
            );
            let actual = self.read_physical(&chunk, &piece, mode)?;
            ensure!(actual.to_string() == digest, INVALID);
            let mut input = File::open(&piece)?;
            loop {
                transfer::check()?;
                let n = input.read(&mut buffer)?;
                if n == 0 {
                    break;
                }
                total.update(&buffer[..n]);
                output.write_all(&buffer[..n])?;
            }
            drop(input);
            fs::remove_file(&piece)?;
        }
        ensure!(
            total.count() == file.size && total.finalize() == full,
            INVALID
        );
        output.as_file().sync_all()?;
        transfer::check()?;
        output.persist_noclobber(dest).context(INVALID)?;
        Ok(full)
    }

    fn read_physical(
        &mut self,
        file: &DriveFile,
        dest: &Path,
        mode: Download,
    ) -> Result<blake3::Hash> {
        if mode == Download::Fresh {
            self.fresh_physical(file, dest)
        } else {
            let chat = if file.chat_id == 0 {
                self.saved
            } else {
                file.chat_id
            };
            let read = if matches!(mode, Download::Restore(_)) {
                mode
            } else {
                Download::ForRead
            };
            self.download_at(chat, file, dest, read)?.context(INVALID)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn sample(ids: &[i64]) -> (DriveFile, Vec<u8>) {
        let hash = blake3::hash(b"abab");
        let caption = format!("#TFS1 {hash}\nfolder/demo.bin");
        let parts: Vec<_> = ids
            .iter()
            .map(|id| (*id, 2, blake3::hash(b"ab").to_string()))
            .collect();
        let data = serde_json::to_vec(&("demo.bin", &caption, 4, &parts)).unwrap();
        (
            DriveFile {
                id: 9,
                chat_id: -40,
                mine: true,
                caption: format!("{MARK}4\ndemo.bin\n{caption}"),
                name: format!("{}.tfsjoin", blake3::hash(&data)),
                size: data.len() as u64,
                date: 1,
                unique_id: "v".into(),
            },
            data,
        )
    }
    #[test]
    fn catalog_sizes_survive_both_limits_and_33_gib() -> Result<()> {
        for limit in [FREE_LIMIT, PREMIUM_LIMIT] {
            for size in [
                limit + 1,
                2 * limit - 1,
                2 * limit,
                2 * limit + 1,
                33u64 << 30,
            ] {
                let (mut raw, _) = sample(&[]);
                let hash = blake3::hash(b"metadata only");
                let caption = format!("#TFS1 {hash}\nWork/movie.mkv");
                let parts: Vec<_> = (0..size.div_ceil(limit))
                    .map(|i| (i + 1, limit.min(size - i * limit), hash.to_string()))
                    .collect();
                let data = serde_json::to_vec(&("movie.mkv", &caption, size, &parts))?;
                raw.id = 100;
                raw.size = data.len() as u64;
                raw.name = format!("{}.tfsjoin", blake3::hash(&data));
                raw.caption = format!("{MARK}{size}\nmovie.mkv\n{caption}");
                let file = project(raw.clone()).unwrap();
                assert_eq!(file.size, size);
                assert_eq!(validate_catalog(&data, &raw, &file)?.len(), parts.len());
            }
        }
        Ok(())
    }

    #[test]
    fn empty_catalog_is_bound_to_the_exact_name_and_digest() -> Result<()> {
        let (mut raw, _) = sample(&[]);
        let caption = format!("#TFS1 {}\nWork/zero.txt", blake3::hash(b""));
        let data = serde_json::to_vec(&("zero.txt", &caption, 0, Vec::<u8>::new()))?;
        raw.name = format!("{}.tfsjoin", blake3::hash(&data));
        raw.size = data.len() as u64;
        raw.caption = format!("{MARK}0\nzero.txt\n{caption}");
        let mut logical = project(raw.clone()).unwrap();
        assert_eq!(logical.size, 0);
        assert!(validate_catalog(&data, &raw, &logical)?.is_empty());
        logical.name = "wrong.txt".into();
        assert!(validate_catalog(&data, &raw, &logical).is_err());
        raw.caption = format!(
            "{MARK}0\nzero.txt\n#TFS1 {}\nWork/zero.txt",
            blake3::hash(b"wrong")
        );
        assert!(project(raw).is_none());
        Ok(())
    }

    #[test]
    fn one_logical_file_with_checked_order_and_size() {
        let (raw, mut data) = sample(&[1, 2]);
        let file = project(raw.clone()).unwrap();
        assert_eq!(file.name, "demo.bin");
        assert!(joined(&file));
        assert_eq!(file.size, 4);
        assert_eq!(validate_catalog(&data, &raw, &file).unwrap().len(), 2);
        data[0] ^= 1;
        assert!(validate_catalog(&data, &raw, &file).is_err());
        for ids in [&[2, 1][..], &[2, 2], &[1], &[1, 9], &[1, 2, 3]] {
            let (raw, data) = sample(ids);
            assert!(validate_catalog(&data, &raw, &project(raw.clone()).unwrap()).is_err());
        }
    }
    #[test]
    fn only_own_valid_catalogs_are_visible() {
        let (mut raw, _) = sample(&[1, 2]);
        raw.mine = false;
        assert!(project(raw.clone()).is_none());
        raw.mine = true;
        raw.caption = raw.caption.replace("demo.bin", "../bad");
        assert!(project(raw.clone()).is_none());
        for n in [0, 1, 4095] {
            raw.name = chunk_name(blake3::hash(b"ab"), n);
            assert!(raw.name.split('.').next().unwrap().len() <= 64);
            assert!(project(raw.clone()).is_none());
        }
        let hash = blake3::hash(b"ab");
        assert_eq!(
            hash_in_caption(&format!("#TFSVersion1_1 2 {hash} {hash}")).unwrap(),
            hash
        );
    }

    #[test]
    #[ignore = "streams 16 GiB into a sink, no Telegram or disk I/O"]
    fn sync_stream_over_8_gib() -> Result<()> {
        let size = (8_u64 << 30) + 1;
        let mut buf = vec![0; 256 * 1024];
        let mut previous = None;
        for (limit, expected) in [(FREE_LIMIT, 5), (PREMIUM_LIMIT, 3)] {
            let mut total = blake3::Hasher::new();
            let mut input = io::repeat(0xa6).take(size);
            let mut count = 0;
            while total.count() < size {
                let part = write_chunk(
                    &mut input,
                    &mut io::sink(),
                    size,
                    limit,
                    &mut total,
                    &mut buf,
                )?;
                assert!((1..=limit).contains(&part.count()));
                assert!(part.count() == limit || total.count() == size);
                count += 1;
            }
            assert_eq!(input.limit(), 0);
            assert_eq!(count, expected);
            assert_eq!(total.count(), size);
            let digest = total.finalize();
            assert!(previous.is_none_or(|h| h == digest));
            previous = Some(digest);
        }
        Ok(())
    }
}
