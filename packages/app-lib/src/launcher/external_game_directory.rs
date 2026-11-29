use std::{
    fs,
    path::{Path, PathBuf},
};

use anyhow::{Context, ensure};
use serde::{Deserialize, Serialize};
use sqlx::{Sqlite, SqlitePool, Transaction};

use crate::{State, api::instance::archive_io::path_is_link, state::content_store};

#[derive(Deserialize, Serialize)]
pub(crate) struct LinkedGameDirectory {
    path: PathBuf,
    identity: (u64, u64),
}

impl LinkedGameDirectory {
    pub(crate) fn capture(path: PathBuf) -> anyhow::Result<Self> {
        let metadata = fs::symlink_metadata(&path)?;
        ensure!(metadata.is_dir() && !path_is_link(&metadata), "Invalid original game directory");
        ensure!(path == fs::canonicalize(&path)?, "Original game directory changed its location");
        let identity = directory_identity(&path)
            .with_context(|| format!("Identifying original game directory {}", path.display()))?;
        Ok(Self { path, identity })
    }

    fn validate(self) -> anyhow::Result<PathBuf> {
        let current = Self::capture(self.path.clone()).with_context(|| {
            format!("The original game directory is unavailable: {}", self.path.display())
        })?;
        ensure!(current.identity == self.identity, "The original game directory has been replaced: {}", self.path.display());
        Ok(self.path)
    }
}

#[cfg(unix)]
fn directory_identity(path: &Path) -> anyhow::Result<(u64, u64)> {
    use std::os::unix::fs::MetadataExt;
    let metadata = fs::metadata(path)?;
    Ok((metadata.dev(), metadata.ino()))
}

#[cfg(windows)]
fn directory_identity(path: &Path) -> anyhow::Result<(u64, u64)> {
    use std::os::windows::{fs::OpenOptionsExt, io::AsRawHandle};
    use windows::Win32::{
        Foundation::HANDLE,
        Storage::FileSystem::{
            BY_HANDLE_FILE_INFORMATION, FILE_FLAG_BACKUP_SEMANTICS,
            GetFileInformationByHandle,
        },
    };
    let directory = fs::OpenOptions::new()
        .access_mode(0)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS.0)
        .open(path)?;
    let mut info = BY_HANDLE_FILE_INFORMATION::default();
    unsafe { GetFileInformationByHandle(HANDLE(directory.as_raw_handle()), &mut info) }?;
    let index = (u64::from(info.nFileIndexHigh) << 32) | u64::from(info.nFileIndexLow);
    ensure!(index != 0, "The file system does not provide a directory identity");
    Ok((u64::from(info.dwVolumeSerialNumber), index))
}

fn setting_key(instance_id: &str) -> String {
    format!("launcher-external-game-directory/{instance_id}")
}

pub(crate) async fn remember(
    instance_id: &str,
    directory: &LinkedGameDirectory,
    state: &State,
) -> crate::Result<()> {
    let value = serde_json::to_string(directory)?;
    content_store::set_setting(&state.pool, &setting_key(instance_id), &value).await
}

pub(crate) async fn forget(instance_id: &str, tx: &mut Transaction<'_, Sqlite>) -> crate::Result<()> {
    sqlx::query("DELETE FROM app_metadata WHERE key = ?")
        .bind(setting_key(instance_id))
        .execute(&mut **tx)
        .await?;
    Ok(())
}

async fn stored(instance_id: &str, pool: &SqlitePool) -> crate::Result<Option<LinkedGameDirectory>> {
    let value = content_store::setting(pool, &setting_key(instance_id)).await?;
    Ok(value.as_deref().map(serde_json::from_str).transpose()?)
}

pub(crate) async fn is_linked(instance_id: &str, pool: &SqlitePool) -> crate::Result<bool> {
    Ok(content_store::setting(pool, &setting_key(instance_id)).await?.is_some())
}

pub(crate) async fn recorded_path(instance_id: &str, pool: &SqlitePool) -> crate::Result<Option<PathBuf>> {
    Ok(stored(instance_id, pool).await?.map(|directory| dunce::simplified(&directory.path).to_path_buf()))
}

pub(crate) async fn validated_path(instance_id: &str, pool: &SqlitePool) -> crate::Result<Option<PathBuf>> {
    let Some(directory) = stored(instance_id, pool).await? else {
        return Ok(None);
    };
    Ok(Some(tokio::task::spawn_blocking(move || directory.validate()).await??))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn replacing_a_linked_directory_is_detected_without_touching_contents() -> anyhow::Result<()> {
        let temporary = tempfile::tempdir()?;
        let source = temporary.path().join("game");
        fs::create_dir(&source)?;
        let marker = source.join("options.txt");
        fs::write(&marker, b"source contents")?;
        let canonical = fs::canonicalize(&source)?;
        let saved = serde_json::to_string(&LinkedGameDirectory::capture(canonical.clone())?)?;
        let read = || serde_json::from_str::<LinkedGameDirectory>(&saved);
        assert_eq!(read()?.validate()?, canonical);
        let relocated = temporary.path().join("original");
        fs::rename(&source, &relocated)?;
        assert!(read()?.validate().is_err());
        fs::create_dir(&source)?;
        assert!(read()?.validate().is_err());
        assert_eq!(fs::read(relocated.join("options.txt"))?, b"source contents");
        Ok(())
    }
}
