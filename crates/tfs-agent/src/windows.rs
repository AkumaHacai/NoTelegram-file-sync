use anyhow::{Context, Result, ensure};
use std::ffi::OsStr;
use std::fs::{File, Metadata, OpenOptions};
use std::io;
use std::mem::{offset_of, size_of};
use std::os::windows::{
    ffi::OsStrExt,
    fs::{MetadataExt, OpenOptionsExt},
    io::AsRawHandle,
};
use std::path::{Component, Path, PathBuf, Prefix};
use std::ptr::{copy_nonoverlapping, null_mut};
use windows_sys::Win32::{
    Foundation::{ERROR_ACCESS_DENIED, ERROR_LOCK_VIOLATION, ERROR_SHARING_VIOLATION, LocalFree},
    Globalization::{CSTR_EQUAL, CompareStringOrdinal},
    Security::{Authorization::*, *},
    Storage::FileSystem::*,
};

pub fn link(md: &Metadata) -> bool {
    md.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0
}

pub fn equal(a: &str, b: &str) -> bool {
    let a: Vec<_> = a.encode_utf16().collect();
    let b: Vec<_> = b.encode_utf16().collect();
    // SAFETY: validated relative paths are bounded to 32766 UTF-16 units.
    unsafe {
        CompareStringOrdinal(a.as_ptr(), a.len() as i32, b.as_ptr(), b.len() as i32, 1)
            == CSTR_EQUAL
    }
}

fn wide(path: &OsStr) -> Result<Vec<u16>> {
    let mut name: Vec<_> = path.encode_wide().collect();
    ensure!(
        !name.contains(&0) && name.len() < 32767,
        "invalid Windows path"
    );
    name.push(0);
    Ok(name)
}

pub fn available(dir: &Path) -> Result<u64> {
    let path = wide(dir.as_os_str())?;
    let mut bytes = 0;
    // SAFETY: path is terminated, bytes lives through this synchronous call.
    if unsafe { GetDiskFreeSpaceExW(path.as_ptr(), &mut bytes, null_mut(), null_mut()) } == 0 {
        return Err(io::Error::last_os_error().into());
    }
    Ok(bytes)
}

// Protected ACL. OWNER RIGHTS and SYSTEM only, inherited by files and folders.
const PROFILE_ACL: &str = "D:P(A;OICI;FA;;;OW)(A;OICI;FA;;;SY)";
struct Descriptor(PSECURITY_DESCRIPTOR);
impl Descriptor {
    fn new() -> Result<Self> {
        let sddl = wide(OsStr::new(PROFILE_ACL))?;
        let mut descriptor = null_mut();
        // SAFETY: output is initialized on success and released by Drop.
        if unsafe {
            ConvertStringSecurityDescriptorToSecurityDescriptorW(
                sddl.as_ptr(),
                SDDL_REVISION_1,
                &mut descriptor,
                null_mut(),
            )
        } == 0
        {
            return Err(io::Error::last_os_error().into());
        }
        Ok(Self(descriptor))
    }

    fn protect(&self, file: &File) -> Result<()> {
        let (mut present, mut acl, mut defaulted) = (0, null_mut(), 0);
        // SAFETY: acl borrows the live descriptor. The handle has WRITE_DAC.
        unsafe {
            ensure!(
                GetSecurityDescriptorDacl(self.0, &mut present, &mut acl, &mut defaulted) != 0
                    && present != 0
                    && !acl.is_null(),
                "invalid profile ACL"
            );
            let status = SetSecurityInfo(
                file.as_raw_handle(),
                SE_FILE_OBJECT,
                DACL_SECURITY_INFORMATION | PROTECTED_DACL_SECURITY_INFORMATION,
                null_mut(),
                null_mut(),
                acl,
                null_mut(),
            );
            if status != 0 {
                return Err(io::Error::from_raw_os_error(status as i32).into());
            }
        }
        Ok(())
    }
}
impl Drop for Descriptor {
    fn drop(&mut self) {
        // SAFETY: the conversion API allocates with LocalAlloc.
        unsafe {
            LocalFree(self.0);
        }
    }
}

pub struct Dir {
    path: PathBuf,
    // Pin each path component against replacement for the duration of the operation.
    guards: Vec<File>,
}

pub(super) fn pin(path: &Path, access: u32) -> Result<File> {
    let file = OpenOptions::new()
        .access_mode(FILE_READ_ATTRIBUTES | access)
        .share_mode(FILE_SHARE_READ)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS)
        .open(path)
        .with_context(|| format!("cannot pin directory {path:?}"))?;
    let md = file.metadata()?;
    ensure!(
        !link(&md) && md.is_dir(),
        "expected a local directory, rejected link or reparse point: {path:?}"
    );
    Ok(file)
}

impl Dir {
    pub fn open(path: &Path) -> Result<Self> {
        let path = std::path::absolute(if path.as_os_str().is_empty() {
            Path::new(".")
        } else {
            path
        })?;
        let mut components = path.components();
        ensure!(
            matches!(components.next(), Some(Component::Prefix(p)) if matches!(p.kind(), Prefix::Disk(_) | Prefix::VerbatimDisk(_))),
            "only local disk paths are supported"
        );
        ensure!(
            matches!(components.next(), Some(Component::RootDir)),
            "expected an absolute path"
        );
        let mut guards = vec![];
        let mut current = path.ancestors().last().context("missing drive")?.to_owned();
        for part in components {
            ensure!(matches!(part, Component::Normal(_)), "ambiguous directory");
            super::validate_name(part.as_os_str().to_str().context("non-Unicode directory")?)?;
            current.push(part);
            guards.push(pin(&current, 0)?);
        }
        Ok(Self { path, guards })
    }

    pub fn stage(path: &Path) -> Result<Self> {
        let file = pin(
            path,
            DELETE | WRITE_DAC | READ_CONTROL | FILE_LIST_DIRECTORY,
        )?;
        Descriptor::new()?.protect(&file)?;
        Ok(Self {
            path: path.to_owned(),
            guards: vec![file],
        })
    }

    pub fn path(&self) -> &Path {
        &self.path
    }

    pub(super) fn stage_handle(&self) -> &File {
        &self.guards[0]
    }

    // The base Dir stays alive in the caller until operations on this child finish.
    pub fn child(&self, relative: &Path) -> Result<Self> {
        let mut path = self.path.clone();
        let mut guards = vec![];
        for part in relative.components() {
            ensure!(
                matches!(part, Component::Normal(_)),
                "invalid relative path"
            );
            path.push(part);
            guards.push(pin(&path, 0)?);
        }
        Ok(Self { path, guards })
    }

    pub fn mkdir(&self, name: &str) -> Result<()> {
        std::fs::create_dir(self.path.join(name))?;
        Ok(())
    }

    pub fn private(&self, name: &str) -> Result<()> {
        let path = wide(self.path.join(name).as_os_str())?;
        let descriptor = Descriptor::new()?;
        let attrs = SECURITY_ATTRIBUTES {
            nLength: size_of::<SECURITY_ATTRIBUTES>() as u32,
            lpSecurityDescriptor: descriptor.0,
            bInheritHandle: 0,
        };
        // SAFETY: both inputs are alive for the duration of the call.
        if unsafe { CreateDirectoryW(path.as_ptr(), &attrs) } == 0 {
            let e = io::Error::last_os_error();
            if e.kind() != io::ErrorKind::AlreadyExists {
                return Err(e.into());
            }
        }
        Ok(())
    }

    // Refuse to adopt a profile that was created without our protected ACL.
    // Do not change permissions of pre-existing user directories.
    pub fn check_acl(&self) -> Result<()> {
        let file = pin(&self.path, READ_CONTROL)?;
        let mut descriptor = null_mut();
        let mut text = null_mut();
        let mut length = 0;
        // SAFETY: both returned buffers are LocalAlloc allocations, valid until
        // released below. The converted string length includes its terminator.
        unsafe {
            let status = GetSecurityInfo(
                file.as_raw_handle(),
                SE_FILE_OBJECT,
                DACL_SECURITY_INFORMATION,
                null_mut(),
                null_mut(),
                null_mut(),
                null_mut(),
                &mut descriptor,
            );
            if status != 0 {
                return Err(io::Error::from_raw_os_error(status as i32).into());
            }
            let descriptor = Descriptor(descriptor);
            if ConvertSecurityDescriptorToStringSecurityDescriptorW(
                descriptor.0,
                SDDL_REVISION_1,
                DACL_SECURITY_INFORMATION,
                &mut text,
                &mut length,
            ) == 0
            {
                return Err(io::Error::last_os_error().into());
            }
            let acl = String::from_utf16_lossy(std::slice::from_raw_parts(text, length as usize));
            LocalFree(text.cast());
            ensure!(
                acl.trim_end_matches('\0') == PROFILE_ACL,
                "profile permissions must allow only owner and SYSTEM"
            );
        }
        Ok(())
    }

    pub fn read(&self, name: &str) -> Result<File> {
        Ok(OpenOptions::new()
            .read(true)
            .share_mode(FILE_SHARE_READ)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_SEQUENTIAL_SCAN)
            .open(self.path.join(name))?)
    }

    pub fn create(&self, name: &str) -> Result<File> {
        Ok(OpenOptions::new()
            .write(true)
            .create_new(true)
            .share_mode(0)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
            .open(self.path.join(name))?)
    }

    pub fn lock_file(&self) -> Result<File> {
        Ok(OpenOptions::new()
            .read(true)
            .write(true)
            .create(true)
            .truncate(false)
            .share_mode(0)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
            .open(self.path.join("agent.lock"))?)
    }

    pub fn publish(&self, dest: &Path) -> Result<()> {
        let name = wide(dest.as_os_str())?;
        let bytes = (name.len() - 1) * 2;
        let size = size_of::<FILE_RENAME_INFO>() + bytes;
        // Zero-initialized, pointer-aligned storage leaves ReplaceIfExists false.
        let mut storage = vec![0usize; size.div_ceil(size_of::<usize>())];
        let info = storage.as_mut_ptr().cast::<FILE_RENAME_INFO>();
        // SAFETY: allocation covers the structure and UTF-16 tail. The live stage
        // handle has DELETE access, and the parent remains pinned across rename.
        unsafe {
            (*info).FileNameLength = bytes as u32;
            copy_nonoverlapping(
                name.as_ptr(),
                storage
                    .as_mut_ptr()
                    .cast::<u8>()
                    .add(offset_of!(FILE_RENAME_INFO, FileName))
                    .cast::<u16>(),
                name.len(),
            );
        }
        // A brief reader of a newly restored child can block the directory
        // rename with ACCESS_DENIED. Keep the same pinned handles and the
        // no-replace operation. Never retry by copying into the destination.
        let mut delays = [20, 40, 80, 160, 320].into_iter();
        loop {
            // SAFETY: storage and both directory handles live across every call.
            let renamed = unsafe {
                SetFileInformationByHandle(
                    self.guards[0].as_raw_handle(),
                    FileRenameInfo,
                    info.cast(),
                    size as u32,
                )
            };
            if renamed != 0 {
                return Ok(());
            }
            let error = io::Error::last_os_error();
            let locked = matches!(
                error.raw_os_error().map(|code| code as u32),
                Some(ERROR_ACCESS_DENIED | ERROR_SHARING_VIOLATION | ERROR_LOCK_VIOLATION)
            );
            let Some(ms) = delays.next() else {
                return Err(error.into());
            };
            if !locked
                || !matches!(std::fs::symlink_metadata(dest), Err(e) if e.kind()==io::ErrorKind::NotFound)
            {
                return Err(error.into());
            }
            std::thread::sleep(std::time::Duration::from_millis(ms));
        }
    }
}
