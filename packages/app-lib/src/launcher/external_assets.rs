use std::{
    collections::HashSet,
    fs::{self, File, Metadata},
    io::Read,
    path::{Path, PathBuf},
};

use anyhow::{Context, ensure};
use minecraft_meta_manifest::minecraft::{AssetIndex, AssetsIndex, VersionManifest};
use serde::Deserialize;
use sqlx::{Sqlite, SqlitePool, Transaction};

use crate::{State, api::instance::archive_io::path_is_link, state::content_store};

fn setting_key(instance_id: &str) -> String {
    format!("launcher-external-assets/{instance_id}")
}

pub(crate) async fn remember(instance_id: &str, root: &Path, state: &State) -> crate::Result<()> {
    if let Some(root) = root.to_str() {
        content_store::set_setting(&state.pool, &setting_key(instance_id), root).await?;
    }
    Ok(())
}

pub(crate) async fn forget(instance_id: &str, tx: &mut Transaction<'_, Sqlite>) -> crate::Result<()> {
    sqlx::query("DELETE FROM app_metadata WHERE key = ?")
        .bind(setting_key(instance_id))
        .execute(&mut **tx)
        .await?;
    Ok(())
}

pub(super) async fn source(instance_id: &str, pool: &SqlitePool) -> crate::Result<Option<PathBuf>> {
    Ok(content_store::setting(pool, &setting_key(instance_id)).await?.map(PathBuf::from))
}

pub(super) struct VerifiedAssets {
    pub root: PathBuf,
    pub index_bytes: Vec<u8>,
}

pub(super) async fn verify_source(
    root: PathBuf,
    version: &VersionManifest,
    config_dir: &Path,
) -> Option<VerifiedAssets> {
    if version.assets == "legacy" || version.minecraft_arguments.is_some() {
        return None;
    }
    let index = version.asset_index.clone();
    let config_dir = config_dir.to_path_buf();
    tokio::task::spawn_blocking(move || {
        let result = (|| {
            let config_dir = fs::canonicalize(config_dir)?;
            ensure!(root == fs::canonicalize(&root)?, "External assets directory no longer resolves to its original location");
            ensure!(!root.starts_with(&config_dir) && !config_dir.starts_with(&root), "External assets overlap the ACL data directory");
            verify(&root, &index)
        })();
        match result {
            Ok(index_bytes) => Some(VerifiedAssets { root, index_bytes }),
            Err(error) => {
                tracing::debug!(%error, root = %root.display(), "Using ACL's own Minecraft assets cache");
                None
            }
        }
    }).await.ok().flatten()
}

#[derive(Deserialize)]
struct IndexFile {
    #[serde(default, rename = "virtual")]
    is_virtual: bool,
    #[serde(default, alias = "mapToResources")]
    map_to_resources: bool,
    #[serde(flatten)]
    index: AssetsIndex,
}

fn verify(root: &Path, expected: &AssetIndex) -> anyhow::Result<Vec<u8>> {
    ensure!(root.is_absolute() && checked_metadata(root)?.is_dir(), "Invalid Minecraft assets directory");
    ensure!(checked_metadata(&root.join("indexes"))?.is_dir(), "Missing indexes directory");
    let objects = root.join("objects");
    ensure!(checked_metadata(&objects)?.is_dir(), "Missing objects directory");
    ensure!(expected.id.bytes().all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'.' | b'-' | b'_')) && !expected.id.is_empty(), "Invalid Minecraft assets index ID");
    let path = root.join("indexes").join(format!("{}.json", expected.id));
    let file = verified_file(&path, u64::from(expected.size))?;
    let mut bytes = Vec::new();
    file.take(u64::from(expected.size) + 1).read_to_end(&mut bytes)?;
    ensure!(bytes.len() == expected.size as usize, "Minecraft assets index size changed");
    let hash = sha1_smol::Sha1::from(&bytes).digest();
    ensure!(hash.bytes() == expected.sha1.0, "Minecraft assets index SHA-1 mismatch");
    let index: IndexFile = serde_json::from_slice(&bytes)?;
    ensure!(!index.is_virtual && !index.map_to_resources, "Minecraft assets require a writable mapped directory");

    let mut buckets = HashSet::new();
    let mut checked = HashSet::new();
    let mut buffer = [0; 64 * 1024];
    for asset in index.index.objects.values() {
        if !checked.insert((asset.hash, asset.size)) {
            continue;
        }
        let hash = asset.hash.to_string();
        let bucket = &hash[..2];
        if buckets.insert(asset.hash.0[0]) {
            ensure!(checked_metadata(&objects.join(bucket))?.is_dir(), "Missing Minecraft assets object directory");
        }
        let path = objects.join(bucket).join(hash);
        let mut file = verified_file(&path, u64::from(asset.size))?.take(u64::from(asset.size) + 1);
        let mut sha1 = sha1_smol::Sha1::new();
        let mut size = 0;
        loop {
            let count = file.read(&mut buffer)?;
            if count == 0 {
                break;
            }
            sha1.update(&buffer[..count]);
            size += count as u64;
        }
        ensure!(size == u64::from(asset.size) && sha1.digest().bytes() == asset.hash.0, "Minecraft asset failed verification: {}", path.display());
    }
    Ok(bytes)
}

fn checked_metadata(path: &Path) -> anyhow::Result<Metadata> {
    let metadata = fs::symlink_metadata(path).with_context(|| format!("Reading {}", path.display()))?;
    ensure!(!path_is_link(&metadata), "External assets cannot use a linked path: {}", path.display());
    Ok(metadata)
}

fn verified_file(path: &Path, size: u64) -> anyhow::Result<File> {
    let metadata = checked_metadata(path)?;
    ensure!(metadata.is_file() && metadata.len() == size, "Invalid Minecraft assets file: {}", path.display());
    Ok(File::open(path)?)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn verifies_complete_unmapped_assets_without_writing_to_source() -> anyhow::Result<()> {
        let scratch = tempfile::tempdir()?;
        let root = scratch.path();
        let asset = b"asset file";
        let hash = sha1_smol::Sha1::from(asset).hexdigest();
        let objects = root.join("objects").join(&hash[..2]);
        fs::create_dir_all(&objects)?;
        fs::create_dir(root.join("indexes"))?;
        let asset_path = objects.join(&hash);
        fs::write(&asset_path, asset)?;
        let index = serde_json::json!({ "objects": { "sound.ogg": { "hash": hash, "size": asset.len() } } });
        let index_path = root.join("indexes/test.json");
        let index_description = |index: &serde_json::Value| -> anyhow::Result<AssetIndex> {
            let bytes = serde_json::to_vec(index)?;
            fs::write(&index_path, &bytes)?;
            let sha1 = sha1_smol::Sha1::from(&bytes).digest().bytes();
            Ok(AssetIndex {
                id: "test".into(),
                sha1: minecraft_meta_manifest::util::Sha1(sha1),
                size: bytes.len().try_into()?,
                total_size: asset.len().try_into()?,
                url: "https://example.com/assets.json".parse()?,
            })
        };
        let expected = index_description(&index)?;
        verify(root, &expected)?;
        assert_eq!(fs::read(&asset_path)?, asset);
        fs::write(&asset_path, b"other file")?;
        assert!(verify(root, &expected).is_err());
        fs::remove_file(&asset_path)?;
        assert!(verify(root, &expected).is_err());
        fs::write(&asset_path, asset)?;

        let mut mapped = index;
        mapped["map_to_resources"] = true.into();
        let mapped_expected = index_description(&mapped)?;
        assert!(verify(root, &mapped_expected).is_err());
        assert!(verify(root, &expected).is_err());
        Ok(())
    }
}
