//! Establish and verify the ACL on an empty file before writing the recovery key.
use std::ffi::c_void;
use std::fs::File;
use std::io;
use std::os::windows::{
    ffi::OsStrExt,
    io::{AsRawHandle, FromRawHandle},
};
use std::path::Path;
use std::ptr::null_mut;

use anyhow::{Result, ensure};
use tempfile::{Builder, NamedTempFile};
use windows_sys::Win32::{
    Foundation::{INVALID_HANDLE_VALUE, LocalFree},
    Security::{
        Authorization::{
            ConvertSecurityDescriptorToStringSecurityDescriptorW,
            ConvertStringSecurityDescriptorToSecurityDescriptorW, GetSecurityInfo, SDDL_REVISION_1,
            SE_FILE_OBJECT,
        },
        DACL_SECURITY_INFORMATION, SECURITY_ATTRIBUTES,
    },
    Storage::FileSystem::{
        CREATE_NEW, CreateFileW, FILE_ATTRIBUTE_NORMAL, FILE_GENERIC_READ, FILE_GENERIC_WRITE,
        FILE_SHARE_DELETE, GetVolumeInformationByHandleW,
    },
    System::SystemServices::FILE_PERSISTENT_ACLS,
};

// Protected DACL with two explicit full-access grants, owner rights and SYSTEM.
const DACL: &str = "D:P(A;;FA;;;OW)(A;;FA;;;SY)";

struct LocalBuffer(*mut c_void);

impl Drop for LocalBuffer {
    fn drop(&mut self) {
        // SAFETY: constructed only for successful Win32 calls returning LocalAlloc memory.
        unsafe { LocalFree(self.0) };
    }
}

pub fn create(parent: &Path) -> Result<NamedTempFile> {
    let sddl: Vec<_> = DACL.encode_utf16().chain([0]).collect();
    let mut descriptor = null_mut();
    // SAFETY: terminated SDDL and writable out-pointer, transferred into LocalBuffer.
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
    let descriptor = LocalBuffer(descriptor);
    let attrs = SECURITY_ATTRIBUTES {
        nLength: size_of::<SECURITY_ATTRIBUTES>() as u32,
        lpSecurityDescriptor: descriptor.0,
        bInheritHandle: 0,
    };
    let temp = Builder::new().make_in(parent, |path| {
        let mut wide: Vec<_> = path.as_os_str().encode_wide().collect();
        if wide.contains(&0) {
            return Err(io::ErrorKind::InvalidInput.into());
        }
        wide.push(0);
        // SAFETY: path, attrs and descriptor live through this call. CREATE_NEW
        // never opens a pre-existing file. Share-delete permits the final rename.
        let handle = unsafe {
            CreateFileW(
                wide.as_ptr(),
                FILE_GENERIC_READ | FILE_GENERIC_WRITE,
                FILE_SHARE_DELETE,
                &attrs,
                CREATE_NEW,
                FILE_ATTRIBUTE_NORMAL,
                null_mut(),
            )
        };
        if handle == INVALID_HANDLE_VALUE {
            return Err(io::Error::last_os_error());
        }
        // SAFETY: the successful call returned a fresh, uniquely owned file handle.
        Ok(unsafe { File::from_raw_handle(handle) })
    })?;
    verify(temp.as_file())?;
    Ok(temp)
}

fn verify(file: &File) -> Result<()> {
    let mut flags = 0;
    let handle = file.as_raw_handle();
    // SAFETY: handle is live and flags is writable. No optional names requested.
    if unsafe {
        GetVolumeInformationByHandleW(
            handle,
            null_mut(),
            0,
            null_mut(),
            null_mut(),
            &mut flags,
            null_mut(),
            0,
        )
    } == 0
    {
        return Err(io::Error::last_os_error().into());
    }
    ensure!(
        flags & FILE_PERSISTENT_ACLS != 0,
        "файловая система не сохраняет ACL"
    );

    let mut descriptor = null_mut();
    // SAFETY: the open handle has READ_CONTROL and the descriptor out-pointer is valid.
    let status = unsafe {
        GetSecurityInfo(
            handle,
            SE_FILE_OBJECT,
            DACL_SECURITY_INFORMATION,
            null_mut(),
            null_mut(),
            null_mut(),
            null_mut(),
            &mut descriptor,
        )
    };
    if status != 0 {
        return Err(io::Error::from_raw_os_error(status as i32).into());
    }
    let descriptor = LocalBuffer(descriptor);
    let (mut text, mut len) = (null_mut(), 0);
    // SAFETY: the descriptor is live and both output pointers are writable.
    if unsafe {
        ConvertSecurityDescriptorToStringSecurityDescriptorW(
            descriptor.0,
            SDDL_REVISION_1,
            DACL_SECURITY_INFORMATION,
            &mut text,
            &mut len,
        )
    } == 0
    {
        return Err(io::Error::last_os_error().into());
    }
    let _text = LocalBuffer(text.cast());
    // SAFETY: len is measured in UTF-16 units including the terminator.
    let units = unsafe { std::slice::from_raw_parts(text, len as usize) };
    ensure!(
        String::from_utf16_lossy(units).trim_end_matches('\0') == DACL,
        "права ключа отличаются от разрешений только владельцу и SYSTEM"
    );
    Ok(())
}

#[test]
fn published_key_retains_owner_and_system_only() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let key = dir.path().join("key");
    crate::init(&dir.path().join("archive"), &key)?;
    verify(&File::open(key)?)?;
    let backup = dir.path().join("backup.tfskey");
    crate::BackupCodec::create(&backup)?;
    verify(&File::open(backup)?)
}
