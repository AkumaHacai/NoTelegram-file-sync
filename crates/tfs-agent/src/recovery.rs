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
    io::{AsRawHandle, FromRawHandle, OwnedHandle},
};
use std::path::{Path, PathBuf};
use std::ptr::{null, null_mut};
use windows_sys::Win32::{
    Foundation::{ERROR_FILE_NOT_FOUND, ERROR_INVALID_PARAMETER, INVALID_HANDLE_VALUE, LocalFree},
    Security::Cryptography::{
        CRYPT_INTEGER_BLOB, CRYPTPROTECT_UI_FORBIDDEN, CryptProtectData, CryptUnprotectData,
    },
    Storage::FileSystem::*,
};
use zeroize::{Zeroize, Zeroizing};

const LEGACY: &[u8] = b"NoTFS restore cleanup v1\0";
const MAGIC: &[u8] = b"NoTFS restore cleanup v2\0";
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

pub(super) fn file_id(file: &File) -> io::Result<FILE_ID_INFO> {
    let mut id = FILE_ID_INFO::default();
    // SAFETY: The file stays open and the output has the requested layout.
    if unsafe {
        GetFileInformationByHandleEx(
            file.as_raw_handle(),
            FileIdInfo,
            (&raw mut id).cast(),
            size_of_val(&id) as u32,
        )
    } == 0
    {
        return Err(io::Error::last_os_error());
    }
    Ok(id)
}

fn checked_info(file: &File) -> Result<FILE_STANDARD_INFO> {
    ensure!(!os::link(&file.metadata()?), "{INVALID}");
    let mut info = FILE_STANDARD_INFO::default();
    // SAFETY: The file stays open and the output has the requested layout.
    if unsafe {
        GetFileInformationByHandleEx(
            file.as_raw_handle(),
            FileStandardInfo,
            (&raw mut info).cast(),
            size_of_val(&info) as u32,
        )
    } == 0
    {
        return Err(io::Error::last_os_error().into());
    }
    ensure!(
        !info.DeletePending && (info.Directory || info.NumberOfLinks == 1),
        "{INVALID}"
    );
    Ok(info)
}

fn proof(key: &Proof, name: &str, file: &File) -> Result<Proof> {
    let md = file.metadata()?;
    let info = checked_info(file)?;
    let id = file_id(file)?;
    ensure!(id.FileId.Identifier != [0; 16], "{INVALID}");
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

pub(super) fn discard_part(
    path: &Path,
    expected: super::FileIdentity,
    expired_by: Option<std::time::SystemTime>,
) -> Result<()> {
    let file = OpenOptions::new()
        .access_mode(DELETE | FILE_READ_ATTRIBUTES)
        .share_mode(if expired_by.is_some() {
            0
        } else {
            FILE_SHARE_READ
        })
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)?;
    ensure!(
        file.metadata()?.is_file() && super::file_identity(&file)? == expected,
        "{INVALID}"
    );
    checked_info(&file)?;
    // On startup, check age on the same exclusive handle used for deletion.
    if let Some(limit) = expired_by
        && file.metadata()?.modified()? > limit
    {
        return Ok(());
    }
    dispose(&file)
}

// A lookup by ID is only an existence check. Never read or remove data through
// this handle. In particular, do not follow a stage moved by the user.
fn probe_id(volume: &File, id: FILE_ID_128) -> io::Result<()> {
    let descriptor = FILE_ID_DESCRIPTOR {
        dwSize: size_of::<FILE_ID_DESCRIPTOR>() as u32,
        Type: ExtendedFileIdType,
        Anonymous: FILE_ID_DESCRIPTOR_0 { ExtendedFileId: id },
    };
    // SAFETY: The volume and descriptor are live for the duration of the call.
    let handle = unsafe {
        OpenFileById(
            volume.as_raw_handle(),
            &descriptor,
            0,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            null(),
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
        )
    };
    if handle == INVALID_HANDLE_VALUE {
        return Err(io::Error::last_os_error());
    }
    // SAFETY: OpenFileById returned a new, valid handle owned by this scope.
    drop(unsafe { OwnedHandle::from_raw_handle(handle) });
    Ok(())
}

fn ntfs(volume: &File) -> bool {
    let mut name = [0u16; 32];
    // SAFETY: Only the filesystem name is requested, in a writable UTF-16 buffer.
    let success = unsafe {
        GetVolumeInformationByHandleW(
            volume.as_raw_handle(),
            null_mut(),
            0,
            null_mut(),
            null_mut(),
            null_mut(),
            name.as_mut_ptr(),
            name.len() as u32,
        )
    };
    success != 0 && name[..5].iter().copied().eq("NTFS\0".encode_utf16())
}

struct Location {
    id: FILE_ID_INFO,
    destination: String,
}

impl Location {
    fn capture(stage: &File, destination: &str) -> Result<Self> {
        let mut id = file_id(stage)?;
        // Never infer deletion from a descriptor we couldn't open while live.
        if probe_id(stage, id.FileId).is_err() {
            id.FileId.Identifier = [0; 16];
        }
        Ok(Self {
            id,
            destination: destination.to_owned(),
        })
    }

    fn deleted(&self, root: &Path) -> Result<bool> {
        let volume = os::pin(root.ancestors().last().context(INVALID)?, 0)?;
        let disk = file_id(&volume)?;
        // A missing disk, a different disk at the same drive letter or a
        // filesystem without usable ID lookup cannot prove deletion.
        ensure!(
            self.id.FileId.Identifier != [0; 16]
                && disk.VolumeSerialNumber == self.id.VolumeSerialNumber,
            "{INVALID}"
        );
        // NTFS also reports a stale file reference as INVALID_PARAMETER. Only
        // consider that case for a proven descriptor on a working NTFS volume.
        let Err(error) = probe_id(&volume, self.id.FileId) else {
            return Ok(false);
        };
        probe_id(&volume, disk.FileId)?;
        Ok(error.raw_os_error() == Some(ERROR_FILE_NOT_FOUND as i32)
            || error.raw_os_error() == Some(ERROR_INVALID_PARAMETER as i32) && ntfs(&volume))
    }
}

pub(super) struct Ticket {
    log: File,
    key: Zeroizing<Proof>,
    stage: Proof,
    location: Option<Location>,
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
    pub fn start(profile: &Path, stage: &os::Dir, dest: &Path) -> Result<Self> {
        let profile = os::Dir::open(profile)?;
        let path = stage.path().to_str().context(INVALID)?;
        let name = stage.path().file_name().context(INVALID)?;
        let location = Location::capture(
            stage.stage_handle(),
            dest.file_name().and_then(|n| n.to_str()).context(INVALID)?,
        )?;
        let mut key = Zeroizing::new([0; 32]);
        getrandom::fill(&mut *key)?;
        let stage = proof(&key, path, stage.stage_handle())?;
        let mut log = open_log(&profile.path().join(name).with_extension("dpapi"), true)?;
        let mut plain = Zeroizing::new(MAGIC.to_vec());
        plain.extend_from_slice(&*key);
        plain.extend_from_slice(&stage);
        let mut write_header = || -> Result<u64> {
            plain.extend_from_slice(&proof(&key, "ticket", &log)?);
            plain.extend_from_slice(&location.id.VolumeSerialNumber.to_le_bytes());
            plain.extend_from_slice(&location.id.FileId.Identifier);
            plain.extend_from_slice(location.destination.as_bytes());
            plain.push(0);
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
            location: Some(location),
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
        let raw = data
            .strip_prefix(MAGIC)
            .or_else(|| data.strip_prefix(LEGACY))
            .context(INVALID)?;
        ensure!(raw.len() > 96, "{INVALID}");
        let key = Zeroizing::new(raw[..32].try_into()?);
        let stage = raw[32..64].try_into()?;
        ensure!(proof(&key, "ticket", &log)? == raw[64..96], "{INVALID}");
        let (location, path_bytes) = if data.starts_with(MAGIC) {
            let (id, names) = raw[96..].split_at_checked(24).context(INVALID)?;
            let (destination, root) = std::str::from_utf8(names)?
                .split_once('\0')
                .context(INVALID)?;
            validate_name(destination)?;
            let id = FILE_ID_INFO {
                VolumeSerialNumber: u64::from_le_bytes(id[..8].try_into()?),
                FileId: FILE_ID_128 {
                    Identifier: id[8..].try_into()?,
                },
            };
            (
                Some(Location {
                    id,
                    destination: destination.to_owned(),
                }),
                root,
            )
        } else {
            (None, std::str::from_utf8(&raw[96..])?)
        };
        let root = PathBuf::from(path_bytes);
        ensure!(
            root.is_absolute() && root.file_name() == path.file_stem(),
            "{INVALID}"
        );
        Ok((
            Self {
                log,
                key,
                stage,
                location,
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
        let (records, _) = data.as_chunks::<32>();
        let known = records.iter().collect();
        clear_children(root, &self.key, &known)
    }

    pub fn finish(self, root: &Path, guard: &File) -> Result<()> {
        self.clear(root, guard)?;
        dispose(guard)?;
        self.retire()
    }

    fn recover(path: &Path) -> Result<()> {
        let (ticket, root) = Self::load(path)?;
        let parent = root.parent().context(INVALID)?;
        let missing = |e: &anyhow::Error| {
            e.downcast_ref::<io::Error>()
                .is_some_and(|e| e.kind() == io::ErrorKind::NotFound)
        };
        match os::Dir::open(parent) {
            Ok(_parent) => match os::pin(&root, DELETE | FILE_LIST_DIRECTORY) {
                Ok(guard) => return ticket.finish(&root, &guard),
                Err(e) if missing(&e) => {
                    // A crash between publishing and retiring the ticket is
                    // harmless only if this exact directory was published.
                    let location = ticket.location.as_ref().context(INVALID)?;
                    if let Ok(dest) = os::pin(&parent.join(&location.destination), 0)
                        && proof(&ticket.key, root.to_str().context(INVALID)?, &dest)?
                            == ticket.stage
                    {
                        return ticket.retire();
                    }
                }
                Err(e) => return Err(e),
            },
            Err(e) if missing(&e) => {}
            Err(e) => return Err(e),
        }
        // A path disappearing is not evidence that plaintext is gone. Legacy
        // tickets can still clear an exact stage but cannot prove deletion.
        ensure!(
            ticket.location.as_ref().context(INVALID)?.deleted(&root)?,
            "{INVALID}"
        );
        ticket.retire()
    }
}

// Hold all parent handles until the child is gone. An unrecorded directory
// must not even be traversed. A locked child must not strand its siblings.
fn clear_children(root: &Path, key: &Proof, known: &HashSet<&Proof>) -> Result<()> {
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
            ensure!(known.contains(&proof(key, &relative, &child)?), "{INVALID}");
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

#[test]
fn directory_id_survives_rename_but_not_deletion() -> Result<()> {
    let temp = tempfile::tempdir()?;
    let root = temp.path().join("stage");
    fs::create_dir(&root)?;
    let mut location = Location::capture(&os::pin(&root, 0)?, "result")?;
    let moved = temp.path().join("moved");
    fs::rename(&root, &moved)?;
    assert!(!location.deleted(&root).context("renamed")?);
    fs::remove_dir(&moved)?;
    assert!(location.deleted(&root).context("deleted")?);
    location.id.VolumeSerialNumber ^= 1;
    assert!(location.deleted(&root).is_err());
    location.id.VolumeSerialNumber ^= 1;
    location.id.FileId.Identifier = [0; 16];
    assert!(location.deleted(&root).is_err());
    Ok(())
}

#[test]
fn legacy_receipt_waits_for_the_original_stage() -> Result<()> {
    let temp = tempfile::tempdir()?;
    let profile = temp.path().join("profile");
    let root = temp.path().join(".tfs-restore-legacy");
    let moved = temp.path().join("elsewhere");
    fs::create_dir(&profile)?;
    fs::create_dir(&root)?;
    let path = profile.join(".tfs-restore-legacy.dpapi");
    let key = [42; 32];
    {
        let mut log = open_log(&path, true)?;
        let name = root.to_str().context(INVALID)?;
        let mut plain = Zeroizing::new(LEGACY.to_vec());
        plain.extend_from_slice(&key);
        plain.extend_from_slice(&proof(&key, name, &os::pin(&root, 0)?)?);
        plain.extend_from_slice(&proof(&key, "ticket", &log)?);
        plain.extend_from_slice(name.as_bytes());
        let sealed = protect(&mut plain, true)?;
        log.write_all(&(sealed.len() as u32).to_le_bytes())?;
        log.write_all(&sealed)?;
    }
    fs::rename(&root, &moved)?;
    assert!(recover(&profile).is_err() && path.exists());
    fs::rename(moved, &root)?;
    recover(&profile)?;
    assert!(!root.exists() && !path.exists());
    Ok(())
}
