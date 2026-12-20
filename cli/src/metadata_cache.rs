use std::fs::{self, File, Metadata};
use std::io;
use std::path::{Path, PathBuf};
use std::rc::Rc;
use std::time::SystemTime;

use clap::{Args, Subcommand};
use serde_json::json;

use crate::{
    AppContext, RenderedCommand, config::BYTES_PER_MIB, output::render_structured, toolchain,
};

#[derive(Debug, Clone, Args)]
pub struct CacheCommand {
    #[command(subcommand)]
    pub command: CacheSubcommand,
}

#[derive(Debug, Clone, Subcommand)]
pub enum CacheSubcommand {
    /// Remove generated metadata catalog files from the shared cache.
    Clean(CacheCleanArgs),
}

#[derive(Debug, Clone, Args)]
pub struct CacheCleanArgs {
    /// List candidate files and bytes without deleting anything.
    #[arg(long)]
    pub dry_run: bool,
}

pub(crate) fn handle_cache(command: CacheCommand, context: AppContext<'_>) -> RenderedCommand {
    let CacheSubcommand::Clean(args) = command.command;
    let managed = toolchain::resolve_managed_roots(context.config, &context.config_origin.base_dir);
    let result = prune(&managed.shared_cache_dir, None, args.dry_run);
    let ok = result.errors.is_empty();
    let payload = json!({
        "status": if ok { "ok" } else { "error" },
        "cacheDir": managed.shared_cache_dir.display().to_string(),
        "dryRun": args.dry_run,
        "fileCount": result.files.len(),
        "bytes": result.bytes,
        "files": result.files.into_iter().map(|(path, bytes)| json!({
            "path": path.display().to_string(),
            "bytes": bytes,
        })).collect::<Vec<_>>(),
        "errors": result.errors.into_iter().map(|(path, error)| json!({
            "path": path.display().to_string(),
            "message": error.to_string(),
        })).collect::<Vec<_>>(),
    });
    RenderedCommand {
        stdout: render_structured(&payload, context.json_output),
        exit_code: if ok { 0 } else { 5 },
    }
}

pub(crate) fn trim(cache_root: &Path, max_mib: u64) {
    if let Some(max_bytes) = max_mib
        .checked_mul(BYTES_PER_MIB)
        .filter(|&bytes| bytes > 0)
    {
        let _ = prune(cache_root, Some(max_bytes), false);
    }
}

#[derive(Default)]
struct Cleanup {
    files: Vec<(PathBuf, u64)>,
    bytes: u64,
    errors: Vec<(PathBuf, io::Error)>,
}

fn prune(cache_root: &Path, max_bytes: Option<u64>, dry_run: bool) -> Cleanup {
    let mut cleanup = Cleanup::default();
    let mut files = catalog_files(cache_root, &mut cleanup.errors);
    let mut remaining_bytes: u128 = files
        .iter()
        .map(|file| u128::from(file.metadata.len()))
        .sum();
    let within_limit = |bytes| max_bytes.is_some_and(|max| bytes <= u128::from(max));
    if within_limit(remaining_bytes) {
        return cleanup;
    }

    files.sort_unstable_by(|a, b| {
        a.modified
            .cmp(&b.modified)
            .then_with(|| a.path.cmp(&b.path))
    });
    for file in files {
        if within_limit(remaining_bytes) {
            break;
        }
        let bytes = file.metadata.len();
        match file.remove(dry_run) {
            Ok(Removal::Affected) => {
                remaining_bytes -= u128::from(bytes);
                if max_bytes.is_none() {
                    cleanup.bytes = cleanup.bytes.saturating_add(bytes);
                    cleanup.files.push((file.path, bytes));
                }
            }
            Ok(Removal::Missing) => remaining_bytes -= u128::from(bytes),
            Ok(Removal::Changed) => (),
            Err(error) => cleanup.errors.push((file.path, error)),
        }
    }
    cleanup
}

struct CachedFile {
    directory: Rc<CatalogDirectory>,
    name: String,
    path: PathBuf,
    modified: SystemTime,
    metadata: Metadata,
}

enum Removal {
    Affected,
    Missing,
    Changed,
}

impl CachedFile {
    fn remove(&self, dry_run: bool) -> io::Result<Removal> {
        let access_path = match self.directory.access_path() {
            Ok(directory) => directory.join(&self.name),
            Err(error) if error.kind() == io::ErrorKind::NotFound => return Ok(Removal::Changed),
            Err(error) => return Err(error),
        };
        let Some(metadata) = metadata_if_present(&access_path)? else {
            return Ok(Removal::Missing);
        };
        if !metadata.is_file() || is_link(&metadata) {
            return Ok(Removal::Missing);
        }
        // A helper may have published a fresh entry since enumeration.
        if !same_file(&self.metadata, &metadata)
            || metadata.len() != self.metadata.len()
            || metadata.modified()? != self.modified
        {
            return Ok(Removal::Changed);
        }
        if dry_run {
            return Ok(Removal::Affected);
        }
        match self.directory.unlink(&access_path, &self.name) {
            Ok(()) => Ok(Removal::Affected),
            Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(Removal::Missing),
            Err(error) => Err(error),
        }
    }
}

fn catalog_files(cache_root: &Path, errors: &mut Vec<(PathBuf, io::Error)>) -> Vec<CachedFile> {
    let mut files = Vec::new();
    let Some(shared) = CatalogDirectory::open(None, cache_root, errors) else {
        return files;
    };
    let Some(catalog) =
        CatalogDirectory::open(Some(&shared), Path::new("metadata-catalog"), errors)
    else {
        return files;
    };
    if let Some(declarations) =
        CatalogDirectory::open(Some(&catalog), Path::new("declarations"), errors)
    {
        declarations.collect(true, &mut files, errors);
        if let Some(assemblies) =
            CatalogDirectory::open(Some(&declarations), Path::new("assemblies"), errors)
        {
            assemblies.collect(false, &mut files, errors);
        }
    }
    if let Some(references) =
        CatalogDirectory::open(Some(&catalog), Path::new("references"), errors)
    {
        references.collect(false, &mut files, errors);
    }
    files
}

fn is_catalog_entry(name: &str, manifests: bool) -> bool {
    let key = if manifests {
        name.strip_prefix("manifest-")
            .and_then(|name| name.strip_suffix(".json"))
    } else {
        name.strip_suffix(".json.gz")
            .or_else(|| name.strip_suffix(".json"))
    };
    key.is_some_and(|key| {
        key.len() == 64
            && key
                .bytes()
                .all(|byte| byte.is_ascii_digit() || (b'a'..=b'f').contains(&byte))
    })
}

struct CatalogDirectory {
    path: PathBuf,
    handle: File,
    // Keep all parent directory handles alive while entries are in use.
    parent: Option<Rc<Self>>,
}

impl CatalogDirectory {
    fn open(
        parent: Option<&Rc<Self>>,
        name: &Path,
        errors: &mut Vec<(PathBuf, io::Error)>,
    ) -> Option<Rc<Self>> {
        let path = parent.map_or_else(|| name.to_owned(), |dir| dir.path.join(name));
        let open = || -> io::Result<Option<File>> {
            let access_path = match parent {
                Some(parent) => parent.access_path()?.join(name),
                None => path.clone(),
            };
            let metadata = metadata_if_present(&access_path)?;
            let Some(metadata) = metadata.filter(|meta| meta.is_dir() && !is_link(meta)) else {
                return Ok(None);
            };
            let handle = open_directory(&access_path)?;
            let opened = handle.metadata()?;
            Ok(
                (opened.is_dir() && !is_link(&opened) && same_file(&metadata, &opened))
                    .then_some(handle),
            )
        };
        match open() {
            Ok(Some(handle)) => Some(Rc::new(Self {
                path,
                handle,
                parent: parent.cloned(),
            })),
            Ok(None) => None,
            Err(error) if error.kind() == io::ErrorKind::NotFound => None,
            Err(error) => {
                errors.push((path, error));
                None
            }
        }
    }

    fn collect(
        self: &Rc<Self>,
        manifests: bool,
        files: &mut Vec<CachedFile>,
        errors: &mut Vec<(PathBuf, io::Error)>,
    ) {
        let entries = self.access_path().and_then(fs::read_dir);
        let entries = match entries {
            Ok(entries) => entries,
            Err(error) if error.kind() == io::ErrorKind::NotFound => return,
            Err(error) => {
                errors.push((self.path.clone(), error));
                return;
            }
        };
        for entry in entries {
            let name = match entry {
                Ok(entry) => entry.file_name(),
                Err(error) => {
                    errors.push((self.path.clone(), error));
                    continue;
                }
            };
            let Some(name) = name
                .to_str()
                .filter(|name| is_catalog_entry(name, manifests))
            else {
                continue;
            };
            let path = self.path.join(name);
            let metadata = self
                .access_path()
                .and_then(|dir| metadata_if_present(&dir.join(name)));
            match metadata {
                Ok(Some(metadata)) if metadata.is_file() && !is_link(&metadata) => {
                    match metadata.modified() {
                        Ok(modified) => files.push(CachedFile {
                            directory: Rc::clone(self),
                            name: name.to_owned(),
                            path,
                            modified,
                            metadata,
                        }),
                        Err(error) => errors.push((path, error)),
                    }
                }
                Ok(_) => (),
                Err(error) if error.kind() == io::ErrorKind::NotFound => (),
                Err(error) => errors.push((path, error)),
            }
        }
    }

    fn access_path(&self) -> io::Result<PathBuf> {
        #[cfg(target_os = "linux")]
        {
            use std::os::fd::AsRawFd;
            // Anchor lookups to the opened directory if its name is replaced concurrently.
            let fd_path = PathBuf::from("/proc/self/fd").join(self.handle.as_raw_fd().to_string());
            let opened = self.handle.metadata()?;
            if fs::metadata(&fd_path).is_ok_and(|target| same_file(&opened, &target)) {
                return Ok(fd_path);
            }
        }
        self.revalidate_path()?;
        Ok(self.path.clone())
    }

    fn revalidate_path(&self) -> io::Result<()> {
        if let Some(parent) = &self.parent {
            parent.revalidate_path()?;
        }
        let opened = self.handle.metadata()?;
        if metadata_if_present(&self.path)?.is_some_and(|current| {
            current.is_dir() && !is_link(&current) && same_file(&opened, &current)
        }) {
            Ok(())
        } else {
            Err(io::ErrorKind::NotFound.into())
        }
    }

    fn unlink(&self, path: &Path, name: &str) -> io::Result<()> {
        #[cfg(unix)]
        {
            use std::ffi::{CString, c_char, c_int};
            use std::os::fd::AsRawFd;

            unsafe extern "C" {
                fn unlinkat(dirfd: c_int, pathname: *const c_char, flags: c_int) -> c_int;
            }
            let name = CString::new(name).expect("validated catalog filename");
            let _ = path;
            // SAFETY: The directory handle and NUL-terminated single filename live through the call.
            if unsafe { unlinkat(self.handle.as_raw_fd(), name.as_ptr(), 0) } != 0 {
                return Err(io::Error::last_os_error());
            }
            Ok(())
        }
        #[cfg(not(unix))]
        {
            let _ = name;
            fs::remove_file(path)
        }
    }
}

fn metadata_if_present(path: &Path) -> io::Result<Option<Metadata>> {
    match fs::symlink_metadata(path) {
        Ok(metadata) => Ok(Some(metadata)),
        Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(None),
        Err(error) => Err(error),
    }
}

fn open_directory(path: &Path) -> io::Result<File> {
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        const SHARE_READ_WRITE: u32 = 0x0000_0003;
        const OPEN_REPARSE_POINT: u32 = 0x0020_0000;
        const BACKUP_SEMANTICS: u32 = 0x0200_0000;
        fs::OpenOptions::new()
            .read(true)
            // Keep the directory from being moved or replaced during cleanup.
            .share_mode(SHARE_READ_WRITE)
            .custom_flags(OPEN_REPARSE_POINT | BACKUP_SEMANTICS)
            .open(path)
    }
    #[cfg(not(windows))]
    File::open(path.join("."))
}

fn is_link(metadata: &Metadata) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        const REPARSE_POINT: u32 = 0x0000_0400;
        metadata.file_attributes() & REPARSE_POINT != 0
    }
    #[cfg(not(windows))]
    metadata.is_symlink()
}

fn same_file(a: &Metadata, b: &Metadata) -> bool {
    #[cfg(unix)]
    {
        use std::os::unix::fs::MetadataExt;
        a.dev() == b.dev() && a.ino() == b.ino()
    }
    #[cfg(not(unix))]
    {
        let _ = (a, b);
        true
    }
}
