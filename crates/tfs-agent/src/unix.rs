// Unix development builds use no-follow openat for each relative component.
use anyhow::{Result, ensure};
use rustix::fs::{self, CWD, Mode, OFlags};
use std::fs::{File, Metadata};
use std::os::unix::fs::PermissionsExt;
use std::path::{Component, Path, PathBuf};

pub fn link(md: &Metadata) -> bool {
    md.is_symlink()
}
pub fn equal(a: &str, b: &str) -> bool {
    a == b
}
pub fn available(dir: &Path) -> Result<u64> {
    let v = fs::statvfs(dir)?;
    Ok(v.f_bavail.saturating_mul(v.f_frsize))
}

pub struct Dir {
    path: PathBuf,
    file: File,
}

impl Dir {
    pub fn open(path: &Path) -> Result<Self> {
        let path = std::path::absolute(if path.as_os_str().is_empty() {
            Path::new(".")
        } else {
            path
        })?;
        let root = Self {
            path: PathBuf::from("/"),
            file: File::open("/")?,
        };
        root.child(path.strip_prefix("/")?)
    }

    pub fn stage(path: &Path) -> Result<Self> {
        let dir = Self::open(path)?;
        dir.file
            .set_permissions(std::fs::Permissions::from_mode(0o700))?;
        Ok(dir)
    }

    pub fn path(&self) -> &Path {
        &self.path
    }

    pub fn child(&self, relative: &Path) -> Result<Self> {
        let mut file = self.file.try_clone()?;
        for component in relative.components() {
            ensure!(
                matches!(component, Component::Normal(_)),
                "invalid relative path"
            );
            file = fs::openat(
                &file,
                component.as_os_str(),
                OFlags::RDONLY | OFlags::DIRECTORY | OFlags::NOFOLLOW | OFlags::CLOEXEC,
                Mode::empty(),
            )?
            .into();
        }
        Ok(Self {
            path: self.path.join(relative),
            file,
        })
    }

    pub fn mkdir(&self, name: &str) -> Result<()> {
        fs::mkdirat(&self.file, name, Mode::RWXU)?;
        Ok(())
    }

    pub fn private(&self, name: &str) -> Result<()> {
        match fs::mkdirat(&self.file, name, Mode::RWXU) {
            Ok(()) => (),
            Err(rustix::io::Errno::EXIST) => {
                let profile = self.child(Path::new(name))?;
                ensure!(
                    profile.file.metadata()?.permissions().mode() & 0o077 == 0,
                    "profile must be private"
                );
            }
            Err(e) => return Err(e.into()),
        }
        Ok(())
    }

    pub fn read(&self, name: &str) -> Result<File> {
        Ok(fs::openat(
            &self.file,
            name,
            OFlags::RDONLY | OFlags::CLOEXEC | OFlags::NOFOLLOW | OFlags::NONBLOCK,
            Mode::empty(),
        )?
        .into())
    }

    pub fn create(&self, name: &str) -> Result<File> {
        Ok(fs::openat(
            &self.file,
            name,
            OFlags::WRONLY | OFlags::CREATE | OFlags::EXCL | OFlags::CLOEXEC | OFlags::NOFOLLOW,
            Mode::RUSR | Mode::WUSR,
        )?
        .into())
    }

    pub fn lock_file(&self) -> Result<File> {
        Ok(fs::openat(
            &self.file,
            "agent.lock",
            OFlags::RDWR | OFlags::CREATE | OFlags::CLOEXEC | OFlags::NOFOLLOW,
            Mode::RUSR | Mode::WUSR,
        )?
        .into())
    }

    pub fn publish(&self, dest: &Path) -> Result<()> {
        #[cfg(any(target_os = "linux", target_os = "macos"))]
        {
            fs::renameat_with(CWD, &self.path, CWD, dest, fs::RenameFlags::NOREPLACE)?;
            Ok(())
        }
        #[cfg(not(any(target_os = "linux", target_os = "macos")))]
        anyhow::bail!("atomic publish is unsupported on this platform")
    }
}
