//! Windows restart cleanup. Only the private profile is enumerated for tickets.
//! A ticket names one exact stage. An entry has to match its recorded name,
//! volume, file ID, kind and creation time before we can remove it by handle.
use crate::{os, validate_name};
use anyhow::{Context, Result, ensure};
use std::collections::HashSet;
use std::fs::{self, File, OpenOptions};
use std::io::{self, Read, Seek, Write};
use std::os::windows::{
    fs::{MetadataExt, OpenOptionsExt},
    io::AsRawHandle,
};
use std::path::{Path, PathBuf};
use std::ptr::{null, null_mut};
use windows_sys::Win32::{
    Foundation::LocalFree,
    Security::Cryptography::{
        CRYPT_INTEGER_BLOB, CRYPTPROTECT_UI_FORBIDDEN, CryptProtectData, CryptUnprotectData,
    },
    Storage::FileSystem::*,
};
use zeroize::{Zeroize, Zeroizing};

const MAGIC: &[u8] = b"NoTFS restore cleanup v1\0";
const INVALID: &str = "restore cleanup identity mismatch";
// Largest local snapshot plus the ancestors of a selected subtree.
const LIMIT: usize = 200_064;
const HEADER_LIMIT: usize = 256 * 1024;
type Proof = [u8; 32];

pub(super) fn is_ticket(name: &str) -> bool {
    name.starts_with(".tfs-restore-") && name.ends_with(".dpapi") && validate_name(name).is_ok()
}

fn protect(input: &mut [u8], seal: bool) -> Result<Zeroizing<Vec<u8>>> {
    let source = CRYPT_INTEGER_BLOB {
        cbData: input.len().try_into()?,
        pbData: input.as_mut_ptr(),
    };
    let mut output = CRYPT_INTEGER_BLOB::default();
    // SAFETY: Both blobs remain live throughout this synchronous user-scope call.
    let ok = unsafe {
        if seal {
            CryptProtectData(
                &source,
                null(),
                null(),
                null(),
                null(),
                CRYPTPROTECT_UI_FORBIDDEN,
                &mut output,
            )
        } else {
            CryptUnprotectData(
                &source,
                null_mut(),
                null(),
                null(),
                null(),
                CRYPTPROTECT_UI_FORBIDDEN,
                &mut output,
            )
        }
    };
    if ok == 0 {
        return Err(io::Error::last_os_error().into());
    }
    ensure!(!output.pbData.is_null(), "{INVALID}");
    // SAFETY: DPAPI returned cbData bytes allocated by LocalAlloc.
    unsafe {
        let bytes = std::slice::from_raw_parts_mut(output.pbData, output.cbData as usize);
        let copy = Zeroizing::new(bytes.to_vec());
        bytes.zeroize();
        LocalFree(output.pbData.cast());
        Ok(copy)
    }
}

fn proof(key: &Proof, name: &str, file: &File) -> Result<Proof> {
    let md = file.metadata()?;
    ensure!(!os::link(&md), "{INVALID}");
    let mut id = FILE_ID_INFO::default();
    let mut info = FILE_STANDARD_INFO::default();
    // SAFETY: The handle stays open and each output has the requested layout.
    unsafe {
        if GetFileInformationByHandleEx(
            file.as_raw_handle(),
            FileIdInfo,
            (&raw mut id).cast(),
            size_of_val(&id) as u32,
        ) == 0
            || GetFileInformationByHandleEx(
                file.as_raw_handle(),
                FileStandardInfo,
                (&raw mut info).cast(),
                size_of_val(&info) as u32,
            ) == 0
        {
            return Err(io::Error::last_os_error().into());
        }
    }
    ensure!(
        !info.DeletePending
            && (info.Directory || info.NumberOfLinks == 1)
            && id.FileId.Identifier != [0; 16],
        "{INVALID}"
    );
    let mut hash = blake3::Hasher::new_keyed(key);
    hash.update(&id.VolumeSerialNumber.to_le_bytes())
        .update(&id.FileId.Identifier)
        .update(&md.creation_time().to_le_bytes())
        .update(&[u8::from(info.Directory)])
        .update(name.as_bytes());
    Ok(*hash.finalize().as_bytes())
}

fn dispose(file: &File) -> Result<()> {
    let info = FILE_DISPOSITION_INFO { DeleteFile: true };
    // SAFETY: The DELETE handle is the same one whose identity we validated.
    if unsafe {
        SetFileInformationByHandle(
            file.as_raw_handle(),
            FileDispositionInfo,
            (&raw const info).cast(),
            size_of_val(&info) as u32,
        )
    } == 0
    {
        return Err(io::Error::last_os_error().into());
    }
    Ok(())
}

pub(super) struct Ticket {
    log: File,
    key: Zeroizing<Proof>,
    stage: Proof,
    start: u64,
}

fn open_log(path: &Path, new: bool) -> Result<File> {
    let access = FILE_GENERIC_READ | DELETE | if new { FILE_GENERIC_WRITE } else { 0 };
    Ok(OpenOptions::new()
        .write(new)
        .access_mode(access)
        .share_mode(0)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
        .create_new(new)
        .open(path)?)
}

impl Ticket {
    pub fn start(profile: &Path, stage: &os::Dir) -> Result<Self> {
        let profile = os::Dir::open(profile)?;
        let path = stage.path().to_str().context(INVALID)?;
        let name = stage.path().file_name().context(INVALID)?;
        let mut key = Zeroizing::new([0; 32]);
        getrandom::fill(&mut *key)?;
        let stage = proof(&key, path, stage.stage_handle())?;
        let mut log = open_log(&profile.path().join(name).with_extension("dpapi"), true)?;
        let mut plain = Zeroizing::new(MAGIC.to_vec());
        plain.extend_from_slice(&*key);
        plain.extend_from_slice(&stage);
        let mut write_header = || -> Result<u64> {
            plain.extend_from_slice(&proof(&key, "ticket", &log)?);
            plain.extend_from_slice(path.as_bytes());
            let sealed = protect(&mut plain, true)?;
            ensure!(sealed.len() <= HEADER_LIMIT, "{INVALID}");
            log.write_all(&(sealed.len() as u32).to_le_bytes())?;
            log.write_all(&sealed)?;
            log.sync_data()?;
            Ok(sealed.len() as u64 + 4)
        };
        let start = write_header().inspect_err(|_| {
            // The new stage is still empty. A full disk should not leave a
            // broken ticket that causes warnings on every future sign-in.
            let _ = dispose(&log);
        })?;
        Ok(Self {
            log,
            key,
            stage,
            start,
        })
    }

    fn load(path: &Path) -> Result<(Self, PathBuf)> {
        let mut log = open_log(path, false)?;
        let mut length = [0; 4];
        log.read_exact(&mut length)?;
        let size = u32::from_le_bytes(length) as usize;
        ensure!((1..=HEADER_LIMIT).contains(&size), "{INVALID}");
        let mut sealed = vec![0; size];
        log.read_exact(&mut sealed)?;
        let data = protect(&mut sealed, false)?;
        let raw = data.strip_prefix(MAGIC).context(INVALID)?;
        ensure!(raw.len() > 96, "{INVALID}");
        let key = Zeroizing::new(raw[..32].try_into()?);
        let stage = raw[32..64].try_into()?;
        ensure!(proof(&key, "ticket", &log)? == raw[64..96], "{INVALID}");
        let root = PathBuf::from(std::str::from_utf8(&raw[96..])?);
        ensure!(
            root.is_absolute() && root.file_name() == path.file_stem(),
            "{INVALID}"
        );
        Ok((
            Self {
                log,
                key,
                stage,
                start: size as u64 + 4,
            },
            root,
        ))
    }

    // One fixed-size write before we hand the file back to the decoder.
    // A crash cannot make an incomplete trailing record authorize deletion.
    pub fn record(&self, name: &str, file: &File) -> Result<()> {
        (&self.log).write_all(&proof(&self.key, name, file)?)?;
        Ok(())
    }

    pub fn retire(self) -> Result<()> {
        dispose(&self.log)
    }

    pub fn clear(&self, root: &Path, guard: &File) -> Result<()> {
        ensure!(
            proof(&self.key, root.to_str().context(INVALID)?, guard)? == self.stage,
            "{INVALID}"
        );
        let bytes = self
            .log
            .metadata()?
            .len()
            .checked_sub(self.start)
            .context(INVALID)?;
        ensure!(bytes <= (LIMIT * 32) as u64, "{INVALID}");
        let mut data = vec![0; bytes as usize];
        let mut log = &self.log;
        log.seek(io::SeekFrom::Start(self.start))?;
        log.read_exact(&mut data)?;
        let known: HashSet<&[u8]> = data.chunks_exact(32).collect();
        clear_children(root, &self.key, &known)
    }

    pub fn finish(self, root: &Path, guard: &File) -> Result<()> {
        self.clear(root, guard)?;
        dispose(guard)?;
        self.retire()
    }

    fn recover(path: &Path) -> Result<()> {
        let (ticket, root) = Self::load(path)?;
        let _parent = os::Dir::open(root.parent().context(INVALID)?)?;
        // A crash just after publication leaves a ticket with no stage.
        // Never follow the directory to its new name.
        if matches!(fs::symlink_metadata(&root), Err(e) if e.kind() == io::ErrorKind::NotFound) {
            return ticket.retire();
        }
        let guard = os::pin(&root, DELETE | FILE_LIST_DIRECTORY)?;
        ticket.finish(&root, &guard)
    }
}

// Hold all parent handles until the child is gone. An unrecorded directory
// must not even be traversed. A locked child must not strand its siblings.
fn clear_children(root: &Path, key: &Proof, known: &HashSet<&[u8]>) -> Result<()> {
    let mut stack = vec![(fs::read_dir(root)?, None)];
    let mut pending = false;
    let mut budget = LIMIT;
    while let Some((entries, _)) = stack.last_mut() {
        let Some(entry) = entries.next() else {
            if let Some((_, Some(dir))) = stack.pop() {
                pending |= dispose(&dir).is_err();
            }
            continue;
        };
        budget = budget.checked_sub(1).context(INVALID)?;
        let visit = || -> Result<Option<(fs::ReadDir, Option<File>)>> {
            let path = entry?.path();
            let relative = path
                .strip_prefix(root)?
                .to_str()
                .context(INVALID)?
                .replace('\\', "/");
            crate::validate_path(&relative)?;
            let child = OpenOptions::new()
                .access_mode(DELETE | FILE_READ_ATTRIBUTES)
                .share_mode(FILE_SHARE_READ)
                .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS)
                .open(&path)?;
            ensure!(
                known.contains(proof(key, &relative, &child)?.as_slice()),
                "{INVALID}"
            );
            if child.metadata()?.is_dir() {
                return Ok(Some((fs::read_dir(path)?, Some(child))));
            }
            dispose(&child)?;
            Ok(None)
        };
        match visit() {
            Ok(Some(next)) => stack.push(next),
            Ok(None) => {}
            Err(_) => pending = true,
        }
    }
    ensure!(!pending, "restore cleanup pending");
    Ok(())
}

pub(super) fn recover(profile: &Path) -> Result<()> {
    let profile = os::Dir::open(profile)?;
    let mut pending = false;
    for entry in fs::read_dir(profile.path())? {
        let entry = entry?;
        if entry.file_name().to_str().is_some_and(is_ticket) {
            pending |= Ticket::recover(&entry.path()).is_err();
        }
    }
    ensure!(!pending, "restore cleanup pending");
    Ok(())
}
