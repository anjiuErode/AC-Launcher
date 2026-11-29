use std::{
    collections::BTreeSet,
    fs::{self, File, Metadata},
    io::{self, Read},
    path::{Component, Path, PathBuf},
};

use anyhow::{Context, bail, ensure};
use serde::{Deserialize, Serialize};

use crate::{
    launcher::external_game_directory::LinkedGameDirectory, state::ModLoader,
};

use super::external::InstanceSpec;

const GAME_DIRS: &[&str] = &[
    "saves", "mods", "config", "defaultconfigs", "resourcepacks", "shaderpacks",
    "datapacks", "screenshots", "schematics", "kubejs", "scripts",
];
const GAME_FILES: &[&str] = &[
    "options.txt", "optionsof.txt", "optionsshaders.txt", "servers.dat", "hotbar.nbt",
];

#[derive(Clone, Copy, Debug, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum LauncherDirectoryType {
    Pcl2,
    PclCe,
    Hmcl,
}

#[derive(Clone, Copy, Debug, Deserialize, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub enum FolderLayout {
    Shared,
    Isolated,
}

#[derive(Clone, Copy, Debug, Default, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum DirectoryImportMode {
    #[default]
    Copy,
    Link,
}

#[derive(Clone, Copy, Serialize)]
#[serde(rename_all = "camelCase")]
enum DetectedLayout {
    Shared,
    Isolated,
    Custom,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct LauncherVersionPreview {
    pub id: String,
    pub spec: Option<InstanceSpec>,
    pub error: Option<String>,
    pub suggested_layout: Option<FolderLayout>,
    detected_layout: Option<DetectedLayout>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct LauncherContentPreview {
    pub source_path: PathBuf,
    pub saves: usize,
    pub mods: usize,
    pub config_files: usize,
    pub missing_paths: Vec<&'static str>,
}

struct LauncherRoot {
    root: PathBuf,
    selected_version: Option<String>,
}

pub(super) struct PreparedDirectory {
    pub spec: InstanceSpec,
    pub assets: Option<PathBuf>,
    pub linked_directory: Option<LinkedGameDirectory>,
}

#[derive(Default, Deserialize)]
#[serde(rename_all = "camelCase")]
struct VersionMetadata {
    id: Option<String>,
    version: Option<String>,
    inherits_from: Option<String>,
    client_version: Option<String>,
    jar: Option<String>,
    main_class: Option<String>,
    #[serde(default)]
    libraries: Vec<VersionLibrary>,
    #[serde(default)]
    patches: Vec<VersionMetadata>,
}

#[derive(Deserialize)]
struct VersionLibrary {
    name: String,
}

pub async fn inspect_versions(
    path: PathBuf,
    launcher: LauncherDirectoryType,
) -> crate::Result<Vec<LauncherVersionPreview>> {
    Ok(tokio::task::spawn_blocking(move || {
        let root = launcher_root(&path)?;
        let mut output = Vec::new();
        for entry in fs::read_dir(root.root.join("versions"))? {
            let entry = entry?;
            let Some(id) = entry.file_name().into_string().ok() else {
                continue;
            };
            if root.selected_version.as_ref().is_some_and(|name| name != &id)
                || !entry.file_type()?.is_dir()
            {
                continue;
            }
            let version = entry.path();
            let result = version_spec(&root.root, &id).and_then(|spec| {
                let detected = configured_source(&root.root, &version, launcher)?;
                let suggested = if detected.is_none() { suggest_layout(&version)? } else { None };
                Ok((spec, detected.map(|path| detected_layout(&root.root, &version, &path)), suggested))
            });
            let (spec, detected_layout, suggested_layout, error) = match result {
                Ok((spec, detected, suggested)) => (Some(spec), detected, suggested, None),
                Err(error) => (None, None, None, Some(error.to_string())),
            };
            output.push(LauncherVersionPreview { id, spec, error, suggested_layout, detected_layout });
        }
        output.sort_by(|a, b| a.id.cmp(&b.id));
        ensure!(!output.is_empty(), "No Java Edition versions found in the selected directory.");
        Ok::<_, anyhow::Error>(output)
    }).await??)
}

pub async fn inspect_content(
    path: PathBuf,
    launcher: LauncherDirectoryType,
    version_id: String,
    layout: Option<FolderLayout>,
    layout_override: Option<FolderLayout>,
) -> crate::Result<LauncherContentPreview> {
    Ok(tokio::task::spawn_blocking(move || {
        let (_, source) = resolve_source(&path, launcher, &version_id, layout, layout_override)?;
        let mut preview = LauncherContentPreview {
            source_path: dunce::simplified(&source).to_path_buf(),
            saves: 0,
            mods: 0,
            config_files: 0,
            missing_paths: Vec::new(),
        };
        for name in ["saves", "mods", "config", "options.txt"] {
            let path = source.join(name);
            if metadata_if_present(&path)?.is_none() {
                preview.missing_paths.push(name);
                continue;
            }
            match name {
                "saves" => preview.saves = fs::read_dir(&path)?.try_fold(0, |count, entry| {
                    let metadata = checked_metadata(&entry?.path())?;
                    Ok::<_, anyhow::Error>(count + usize::from(metadata.is_dir()))
                })?,
                "mods" => preview.mods = fs::read_dir(&path)?.try_fold(0, |count, entry| {
                    let metadata = checked_metadata(&entry?.path())?;
                    Ok::<_, anyhow::Error>(count + usize::from(metadata.is_file()))
                })?,
                "config" => preview.config_files = visit_files(&path, &path, &mut |_, _| Ok(()))?,
                _ => continue,
            }
        }
        Ok::<_, anyhow::Error>(preview)
    }).await??)
}

#[allow(clippy::too_many_arguments)]
pub(super) async fn prepare(
    path: PathBuf,
    launcher: LauncherDirectoryType,
    version_id: String,
    layout: Option<FolderLayout>,
    layout_override: Option<FolderLayout>,
    expected_source_path: Option<PathBuf>,
    import_mode: DirectoryImportMode,
    instances: PathBuf,
    staging: PathBuf,
) -> crate::Result<PreparedDirectory> {
    Ok(tokio::task::spawn_blocking(move || {
        let (root, source) = resolve_source(&path, launcher, &version_id, layout, layout_override)?;
        ensure!(expected_source_path.as_deref().is_none_or(|expected| expected == dunce::simplified(&source)),
            "The source game data directory changed. Open the import page and check the updated preview.");
        let instances = fs::canonicalize(instances)?;
        ensure_disjoint_instance_data(&source, &instances)?;
        let staging_dir = fs::canonicalize(staging.parent().context("Missing import staging parent directory")?)?;
        ensure_disjoint_instance_data(&source, &staging_dir)?;
        let spec = version_spec(&root, &version_id)?;
        let assets = root.join("assets");
        let assets = checked_metadata(&assets).is_ok_and(|entry| entry.is_dir()).then_some(assets);
        let linked_directory = match import_mode {
            DirectoryImportMode::Copy => {
                fs::create_dir(&staging)?;
                copy_game_data(&source, &staging)?;
                None
            }
            DirectoryImportMode::Link => Some(LinkedGameDirectory::capture(source)?),
        };
        Ok::<_, anyhow::Error>(PreparedDirectory { spec, assets, linked_directory })
    }).await??)
}

fn resolve_source(
    path: &Path,
    launcher: LauncherDirectoryType,
    version_id: &str,
    layout: Option<FolderLayout>,
    layout_override: Option<FolderLayout>,
) -> anyhow::Result<(PathBuf, PathBuf)> {
    ensure!(is_single_name(version_id), "Invalid Minecraft version directory name.");
    let root = launcher_root(path)?;
    ensure!(root.selected_version.is_none_or(|id| id == version_id), "The selected Minecraft version changed.");
    let version = root.root.join("versions").join(version_id);
    ensure!(checked_metadata(&version)?.is_dir(), "Missing Minecraft version directory.");
    let configured = if layout_override.is_none() {
        configured_source(&root.root, &version, launcher)?
    } else {
        None
    };
    let source = if let Some(configured) = configured {
        configured
    } else {
        match layout_override.or(layout).context("Select the game data directory used by the source launcher.")? {
            FolderLayout::Shared => root.root.clone(),
            FolderLayout::Isolated => version,
        }
    };
    Ok((root.root, fs::canonicalize(source)?))
}

fn ensure_disjoint_instance_data(source: &Path, instances: &Path) -> anyhow::Result<()> {
    const OVERLAP: &str = "The game data directory overlaps the ACL instances directory. Select a separate game data directory.";
    ensure!(!source.starts_with(instances), "{OVERLAP}");
    if instances.starts_with(source) {
        for name in GAME_DIRS.iter().chain(GAME_FILES) {
            let candidate = source.join(name);
            if metadata_if_present(&candidate)?.is_some() {
                let candidate = fs::canonicalize(candidate)?;
                ensure!(!instances.starts_with(&candidate) && !candidate.starts_with(instances), "{OVERLAP}");
            }
        }
    }
    Ok(())
}

fn launcher_root(path: &Path) -> anyhow::Result<LauncherRoot> {
    ensure!(checked_metadata(path)?.is_dir(), "Select a launcher directory.");
    let path = fs::canonicalize(path)?;
    let parent = path.parent();
    let (root, selected_version) = if let Some(parent) = parent
        && parent.file_name().is_some_and(|part| part.eq_ignore_ascii_case("versions"))
    {
        checked_metadata(parent)?;
        (parent.parent().context("Missing Minecraft root.")?.to_path_buf(), Some(path.file_name().and_then(|name| name.to_str()).context("Invalid version name.")?.to_owned()))
    } else if path.file_name().is_some_and(|part| part.eq_ignore_ascii_case("versions")) {
        (parent.context("Missing Minecraft root.")?.to_path_buf(), None)
    } else if metadata_if_present(&path.join("versions"))?.is_some() {
        (path, None)
    } else {
        let minecraft = path.join(".minecraft");
        ensure!(checked_metadata(&minecraft)?.is_dir(), "No .minecraft directory found.");
        (minecraft, None)
    };
    ensure!(checked_metadata(&root.join("versions"))?.is_dir(), "No versions directory found.");
    Ok(LauncherRoot {root, selected_version})
}

fn version_spec(root: &Path, version_id: &str) -> anyhow::Result<InstanceSpec> {
    let mut visited = BTreeSet::new();
    let mut next = Some(version_id.to_owned());
    let mut game_version = None;
    let mut forge_game_version = None;
    let mut loader = None;
    while let Some(id) = next {
        ensure!(is_single_name(&id) && visited.insert(id.clone()) && visited.len() <= 16, "Invalid Minecraft version inheritance.");
        let directory = root.join("versions").join(&id);
        let json = directory.join(format!("{id}.json"));
        if id != version_id && metadata_if_present(&directory)?.is_none() {
            ensure!(is_game_version_id(&id), "Missing inherited Minecraft version {id}.");
            game_version.get_or_insert(id);
            break;
        }
        ensure!(checked_metadata(&directory)?.is_dir(), "Invalid Minecraft version directory {id}.");
        let bytes = read_small_file(&json).with_context(|| format!("Missing or unreadable {id}.json"))?;
        let metadata: VersionMetadata = serde_json::from_slice(bytes.strip_prefix(&[0xef, 0xbb, 0xbf]).unwrap_or(&bytes))
            .with_context(|| format!("Invalid launch metadata for {id}"))?;
        let mut profiles = vec![&metadata];
        profiles.extend(&metadata.patches);
        for profile in profiles {
            if profile.main_class.as_deref().is_some_and(|class| class.to_ascii_lowercase().contains("optifine")) {
                bail!("The OptiFine client must be installed separately before migration.");
            }
            for library in &profile.libraries {
                let mut parts = library.name.split(':');
                let (Some(group), Some(artifact), Some(version)) = (parts.next(), parts.next(), parts.next()) else { continue };
                let found = match (group, artifact) {
                    ("net.fabricmc", "fabric-loader") => ModLoader::Fabric,
                    ("org.quiltmc", "quilt-loader") => ModLoader::Quilt,
                    ("net.minecraftforge", "forge" | "fmlloader" | "minecraftforge") => ModLoader::Forge,
                    ("net.neoforged", "neoforge" | "forge") => ModLoader::NeoForge,
                    ("optifine" | "com.mumfrey" | "net.legacyfabric", _) => bail!("This version uses an unsupported library ({group}:{artifact})."),
                    _ => continue,
                };
                if loader.as_ref().is_some_and(|(existing, _)| *existing != found) {
                    bail!("This version contains more than one mod loader.");
                }
                if found == ModLoader::Forge {
                    if let Some((minecraft, _)) = version.split_once('-')
                        && is_game_version_id(minecraft)
                    {
                        forge_game_version.get_or_insert_with(|| minecraft.to_owned());
                    }
                }
                loader.get_or_insert((found, version.to_owned()));
            }
            for candidate in [
                profile.client_version.as_ref(),
                (profile.id.as_deref() == Some("game")).then_some(profile.version.as_ref()).flatten(),
                profile.jar.as_ref(),
            ].into_iter().flatten() {
                if is_game_version_id(candidate) {
                    game_version.get_or_insert_with(|| candidate.clone());
                }
            }
        }
        next = metadata.inherits_from;
        if next.is_none() && is_game_version_id(&id) {
            game_version.get_or_insert(id);
        }
    }
    let game_version = game_version.or(forge_game_version)
        .context("Could not identify the original Minecraft version from this profile.")?;
    let (loader, loader_version) = match loader {
        Some((loader, version)) => {
            let version = super::external::normalize_loader_version(loader, &game_version, &version);
            ensure!(version.chars().any(|character| character.is_ascii_digit()), "The original mod loader version is missing.");
            (loader, Some(version))
        }
        None => (ModLoader::Vanilla, None),
    };
    Ok(InstanceSpec { name: version_id.to_owned(), game_version, loader, loader_version })
}

fn is_game_version_id(value: &str) -> bool {
    is_single_name(value)
        && (value.split_once('.').is_some_and(|(major, rest)| {
            !major.is_empty() && major.bytes().all(|byte| byte.is_ascii_digit())
                && rest.starts_with(|c: char| c.is_ascii_digit())
                && !rest.chars().any(char::is_whitespace)
        }) || value.as_bytes().get(2) == Some(&b'w')
            && value.as_bytes()[..2].iter().all(u8::is_ascii_digit))
}

fn detected_layout(root: &Path, version: &Path, source: &Path) -> DetectedLayout {
    if source == root {
        DetectedLayout::Shared
    } else if source == version {
        DetectedLayout::Isolated
    } else {
        DetectedLayout::Custom
    }
}

fn configured_source(root: &Path, version: &Path, launcher: LauncherDirectoryType) -> anyhow::Result<Option<PathBuf>> {
    match launcher {
        LauncherDirectoryType::Pcl2 | LauncherDirectoryType::PclCe => {
            if let Some(bytes) = read_optional_settings(version, &["PCL", "Setup.ini"])? {
                let text = String::from_utf8_lossy(&bytes);
                let setting = |key: &str| {
                    text.trim_start_matches('\u{feff}').lines()
                        .filter_map(|line| line.split_once([':', '=']))
                        .find(|(name, _)| name.trim().eq_ignore_ascii_case(key))
                        .map(|(_, value)| value.trim())
                };
                match setting("VersionArgumentIndieV2").map(str::to_ascii_lowercase).as_deref() {
                    Some("true") => return Ok(Some(version.to_path_buf())),
                    Some("false") => return Ok(Some(root.to_path_buf())),
                    _ => {}
                }
                match setting("VersionArgumentIndie") {
                    Some("1") => return Ok(Some(version.to_path_buf())),
                    Some("2") => return Ok(Some(root.to_path_buf())),
                    _ => {}
                }
            }
        }
        LauncherDirectoryType::Hmcl => return hmcl_source(root, version),
    }
    Ok(None)
}

fn hmcl_source(root: &Path, version: &Path) -> anyhow::Result<Option<PathBuf>> {
    if metadata_if_present(&version.join("modpack.cfg"))?.is_some_and(|entry| entry.is_file()) {
        return Ok(Some(version.to_path_buf()));
    }

    let workspace = root.parent().filter(|_| root.file_name().is_some_and(|name| name.eq_ignore_ascii_case(".minecraft"))).unwrap_or(root);
    let settings = read_optional_json(version, &[".hmcl", "config", "instance-game-settings.json"])?;
    if let Some(settings) = &settings {
        let directory = settings.get("runningDirectory").and_then(serde_json::Value::as_str).unwrap_or_default();
        let overrides = settings.get("overrideProperties").and_then(serde_json::Value::as_array)
            .is_some_and(|properties| properties.iter().any(|property| property.as_str() == Some("runningDirectory")));
        if overrides || !directory.trim().is_empty() {
            return Ok(Some(hmcl_running_directory(workspace, version, directory)?));
        }
    }

    if settings.is_none()
        && let Some(legacy) = read_optional_json(version, &["hmclversion.cfg"])?
        && legacy.get("usesGlobal").and_then(serde_json::Value::as_bool) != Some(true)
    {
        let mode = legacy.get("gameDirType");
        return match (mode.and_then(serde_json::Value::as_str), mode.and_then(serde_json::Value::as_u64)) {
            (Some("VERSION_FOLDER" | "1"), _) | (_, Some(1)) => Ok(Some(version.to_path_buf())),
            (Some("ROOT_FOLDER" | "0"), _) | (_, Some(0)) => Ok(Some(root.to_path_buf())),
            (Some("CUSTOM" | "2"), _) | (_, Some(2)) => {
                let directory = legacy.get("gameDir").and_then(serde_json::Value::as_str).unwrap_or_default();
                Ok(Some(hmcl_running_directory(workspace, version, directory)?))
            }
            _ => Ok(None),
        };
    }

    if let Some(config) = read_optional_json(workspace, &[".hmcl", "config", "game-settings.json"])? {
        let launcher = read_optional_json(workspace, &[".hmcl", "config", "launcher-settings.json"])?;
        let default_preset = launcher.as_ref().and_then(|settings| settings.get("defaultGameSettingsPreset"));
        let parent = settings.as_ref().and_then(|settings| settings.get("parent"));
        let presets = config.get("presets").and_then(serde_json::Value::as_array);
        let preset = presets.and_then(|presets| {
            let find = |id: &serde_json::Value| presets.iter().find(|preset| preset.get("id") == Some(id));
            parent.and_then(find).or_else(|| default_preset.and_then(find)).or_else(|| presets.first())
        });
        let directory = preset.and_then(|preset| preset.get("runningDirectory")).and_then(serde_json::Value::as_str).unwrap_or_default();
        return Ok(Some(hmcl_running_directory(workspace, root, directory)?));
    }

    Ok(None)
}

fn hmcl_running_directory(workspace: &Path, fallback: &Path, directory: &str) -> anyhow::Result<PathBuf> {
    if directory.trim().is_empty() {
        return Ok(fallback.to_path_buf());
    }
    let path = workspace.join(directory);
    ensure!(checked_metadata(&path).is_ok_and(|entry| entry.is_dir()), "HMCL's custom game directory is unavailable: {}", path.display());
    Ok(fs::canonicalize(path)?)
}

fn read_optional_settings(root: &Path, parts: &[&str]) -> anyhow::Result<Option<Vec<u8>>> {
    let mut path = root.to_path_buf();
    for part in parts {
        path.push(part);
        if metadata_if_present(&path)?.is_none() {
            return Ok(None);
        }
    }
    read_small_file(&path).map(Some)
}

fn read_optional_json(root: &Path, parts: &[&str]) -> anyhow::Result<Option<serde_json::Value>> {
    read_optional_settings(root, parts)?.map(|bytes| {
        serde_json::from_slice(bytes.strip_prefix(&[0xef, 0xbb, 0xbf]).unwrap_or(&bytes))
            .with_context(|| format!("Invalid launcher settings in {}", root.join(parts.join("/")).display()))
    }).transpose()
}

fn suggest_layout(version: &Path) -> anyhow::Result<Option<FolderLayout>> {
    for name in ["mods", "saves"] {
        let directory = version.join(name);
        if metadata_if_present(&directory)?.is_some_and(|entry| entry.is_dir()) {
            for entry in fs::read_dir(directory)? {
                let file_type = entry?.file_type()?;
                if (name == "mods" && file_type.is_file()) || (name == "saves" && file_type.is_dir()) {
                    return Ok(Some(FolderLayout::Isolated));
                }
            }
        }
    }
    Ok(None)
}

fn copy_game_data(source: &Path, target: &Path) -> anyhow::Result<()> {
    for name in GAME_DIRS.iter().chain(GAME_FILES) {
        let candidate = source.join(name);
        if metadata_if_present(&candidate)?.is_none() { continue; }
        visit_files(source, &candidate, &mut |source, relative| {
            let target = target.join(relative);
            fs::create_dir_all(target.parent().context("Invalid migration destination.")?)?;
            fs::copy(source, target)?;
            Ok(())
        })?;
    }
    Ok(())
}

fn visit_files(root: &Path, path: &Path, visitor: &mut impl FnMut(&Path, &Path) -> anyhow::Result<()>) -> anyhow::Result<usize> {
    let mut pending = vec![path.to_path_buf()];
    let mut count = 0;
    while let Some(path) = pending.pop() {
        let metadata = checked_metadata(&path)?;
        if metadata.is_dir() {
            for entry in fs::read_dir(&path)? { pending.push(entry?.path()); }
        } else if metadata.is_file() {
            if path.file_name().is_some_and(|name| name.eq_ignore_ascii_case("session.lock")) { continue; }
            visitor(&path, path.strip_prefix(root)?)?;
            count += 1;
        } else {
            bail!("Unsupported file in migration source: {}", path.display());
        }
    }
    Ok(count)
}

pub(super) fn is_single_name(value: &str) -> bool {
    !value.is_empty() && !value.contains(['/', '\\', ':', '\0']) && value != "." && value != ".."
        && matches!(Path::new(value).components().next(), Some(Component::Normal(_)))
}

pub(super) fn checked_metadata(path: &Path) -> anyhow::Result<Metadata> {
    let metadata = fs::symlink_metadata(path)?;
    ensure!(!crate::api::instance::archive_io::path_is_link(&metadata), "Linked paths are unsupported: {}", path.display());
    Ok(metadata)
}

pub(super) fn metadata_if_present(path: &Path) -> anyhow::Result<Option<Metadata>> {
    match checked_metadata(path) {
        Ok(metadata) => Ok(Some(metadata)),
        Err(error) if error.downcast_ref::<io::Error>().is_some_and(|error| error.kind() == io::ErrorKind::NotFound) => Ok(None),
        Err(error) => Err(error),
    }
}

fn read_small_file(path: &Path) -> anyhow::Result<Vec<u8>> {
    const MAX_BYTES: u64 = 4 * 1024 * 1024;
    let metadata = checked_metadata(path)?;
    ensure!(metadata.is_file() && metadata.len() <= MAX_BYTES, "Unsupported metadata file: {}", path.display());
    let mut bytes = Vec::new();
    File::open(path)?.take(MAX_BYTES + 1).read_to_end(&mut bytes)?;
    ensure!(bytes.len() as u64 <= MAX_BYTES, "Metadata file is too large: {}", path.display());
    Ok(bytes)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn migration_reads_selected_layout_and_preserves_source() -> anyhow::Result<()> {
        let scratch = tempfile::tempdir()?;
        let root = scratch.path().join(".minecraft");
        let version = root.join("versions/instance");
        fs::create_dir_all(version.join("mods"))?;
        fs::create_dir_all(root.join("saves/world"))?;
        fs::write(root.join("launcher_accounts.json"), "source only")?;
        fs::write(root.join("saves/world/level.dat"), b"world")?;
        fs::write(version.join("mods/mod.jar"), b"mod")?;
        fs::write(version.join("instance.json"), r#"{"inheritsFrom":"1.20.1","libraries":[{"name":"net.fabricmc:fabric-loader:0.15.11"}]}"#)?;
        let spec = version_spec(&root, "instance")?;
        assert_eq!(spec.game_version, "1.20.1");
        assert_eq!(spec.loader, ModLoader::Fabric);
        let shared = scratch.path().join("shared");
        let isolated = scratch.path().join("isolated");
        copy_game_data(&resolve_source(&root, LauncherDirectoryType::Pcl2, "instance", Some(FolderLayout::Shared), None)?.1, &shared)?;
        copy_game_data(&resolve_source(&version, LauncherDirectoryType::Pcl2, "instance", Some(FolderLayout::Isolated), None)?.1, &isolated)?;
        assert_eq!(fs::read(shared.join("saves/world/level.dat"))?, b"world");
        assert_eq!(fs::read(isolated.join("mods/mod.jar"))?, b"mod");
        assert!(!shared.join("versions").exists());
        assert!(!shared.join("launcher_accounts.json").exists());
        assert!(!isolated.join("saves").exists());
        assert_eq!(fs::read(version.join("mods/mod.jar"))?, b"mod");
        assert_eq!(fs::read(root.join("saves/world/level.dat"))?, b"world");
        Ok(())
    }

    #[test]
    fn pcli_and_hmcl_layout_metadata_is_recognized() -> anyhow::Result<()> {
        let scratch = tempfile::tempdir()?;
        let root = fs::canonicalize(scratch.path())?;
        let version = root.join("versions/instance");
        fs::create_dir_all(&version)?;
        fs::create_dir(version.join("PCL"))?;
        fs::write(version.join("PCL/Setup.ini"), "VersionArgumentIndie:1\nVersionArgumentIndieV2:False\n")?;
        assert_eq!(configured_source(&root, &version, LauncherDirectoryType::PclCe)?, Some(root.clone()));
        fs::write(version.join("PCL/Setup.ini"), "VersionArgumentIndie:2\nVersionArgumentIndieV2:True\n")?;
        assert_eq!(resolve_source(&root, LauncherDirectoryType::Pcl2, "instance", Some(FolderLayout::Shared), None)?.1, version);
        fs::create_dir_all(version.join(".hmcl/config"))?;
        fs::write(version.join(".hmcl/config/instance-game-settings.json"), r#"{"overrideProperties":["runningDirectory"],"runningDirectory":""}"#)?;
        assert_eq!(configured_source(&root, &version, LauncherDirectoryType::Hmcl)?, Some(version.clone()));
        let custom = root.join("custom");
        fs::create_dir(&custom)?;
        fs::write(version.join(".hmcl/config/instance-game-settings.json"), r#"{"runningDirectory":"custom"}"#)?;
        assert_eq!(configured_source(&root, &version, LauncherDirectoryType::Hmcl)?, Some(custom));
        fs::write(version.join("modpack.cfg"), "{}")?;
        assert_eq!(configured_source(&root, &version, LauncherDirectoryType::Hmcl)?, Some(version));
        Ok(())
    }

    #[tokio::test]
    async fn isolated_migration_allows_acl_instances_under_the_same_root() -> anyhow::Result<()> {
        let scratch = tempfile::tempdir()?;
        let root = scratch.path();
        let versions = root.join("versions");
        let source = versions.join("isolated-pack");
        let instances = root.join("ACL/profiles");
        let staging = root.join("ACL/payload");
        fs::create_dir_all(source.join("mods"))?;
        fs::create_dir_all(&instances)?;
        fs::write(
            source.join("isolated-pack.json"),
            r#"{"clientVersion":"26.2","libraries":[{"name":"net.fabricmc:fabric-loader:0.19.5"}]}"#,
        )?;
        fs::write(source.join("mods/example.jar"), b"fixture")?;

        let spec = prepare(
            source.clone(),
            LauncherDirectoryType::Pcl2,
            "isolated-pack".into(),
            Some(FolderLayout::Isolated),
            None,
            None,
            DirectoryImportMode::Copy,
            instances.clone(),
            staging.clone(),
        ).await?;
        assert_eq!(spec.spec.game_version, "26.2");
        assert_eq!(fs::read(staging.join("mods/example.jar"))?, b"fixture");
        assert_eq!(fs::read(source.join("mods/example.jar"))?, b"fixture");

        let mods_instances = root.join("mods/ACL/profiles");
        fs::create_dir_all(&mods_instances)?;
        for (layout, instances) in [(FolderLayout::Shared, mods_instances), (FolderLayout::Isolated, versions)] {
            let staging = root.join("rejected-payload");
            let result = prepare(
                source.clone(),
                LauncherDirectoryType::Pcl2,
                "isolated-pack".into(),
                Some(layout),
                None,
                None,
                DirectoryImportMode::Copy,
                instances,
                staging.clone(),
            ).await;
            let Err(error) = result else { panic!("overlapping game data must be rejected") };
            assert!(format!("{error:#}").contains("game data directory overlaps"));
            assert!(!staging.exists());
        }
        let preview = inspect_content(source.clone(), LauncherDirectoryType::Pcl2, "isolated-pack".into(), Some(FolderLayout::Isolated), None).await?;
        fs::create_dir(source.join("PCL"))?;
        fs::write(source.join("PCL/Setup.ini"), "VersionArgumentIndieV2:False")?;
        let staging = root.join("changed-payload");
        let result = prepare(source, LauncherDirectoryType::Pcl2, "isolated-pack".into(), Some(FolderLayout::Isolated), None, Some(preview.source_path), DirectoryImportMode::Copy, root.join("ACL/profiles"), staging.clone()).await;
        assert!(format!("{:#}", result.err().context("changed game data directory was accepted")?).contains("source game data directory changed"));
        assert!(!staging.exists());
        Ok(())
    }

    #[tokio::test]
    async fn manual_shared_import_uses_root_with_sibling_acl_instances() -> anyhow::Result<()> {
        let scratch = tempfile::tempdir()?;
        let root = scratch.path();
        let version = root.join("versions/FO");
        let instances = root.join("ACL/profiles");
        fs::create_dir_all(version.join("PCL"))?;
        fs::create_dir_all(version.join("mods"))?;
        fs::create_dir_all(root.join("saves/world"))?;
        fs::create_dir_all(&instances)?;
        fs::write(version.join("FO.json"), r#"{"inheritsFrom":"1.20.1"}"#)?;
        fs::write(version.join("PCL/Setup.ini"), "VersionArgumentIndieV2:True")?;
        fs::write(version.join("mods/isolated.jar"), b"isolated")?;
        fs::write(root.join("saves/world/level.dat"), b"shared")?;
        fs::write(instances.join("existing.txt"), b"ACL")?;

        let auto = inspect_content(
            version.clone(), LauncherDirectoryType::Pcl2, "FO".into(),
            Some(FolderLayout::Shared), None,
        ).await?;
        assert_eq!(auto.source_path, dunce::canonicalize(&version)?);
        let manual = inspect_content(
            version.clone(), LauncherDirectoryType::Pcl2, "FO".into(),
            None, Some(FolderLayout::Shared),
        ).await?;
        assert_eq!(manual.source_path, dunce::canonicalize(root)?);
        assert_eq!(manual.saves, 1);
        assert_eq!(manual.mods, 0);

        let staging = root.join("ACL/payload");
        prepare(
            version, LauncherDirectoryType::Pcl2, "FO".into(),
            None, Some(FolderLayout::Shared), Some(manual.source_path.clone()),
            DirectoryImportMode::Copy,
            instances.clone(), staging.clone(),
        ).await?;
        assert_eq!(fs::read(staging.join("saves/world/level.dat"))?, b"shared");
        assert!(!staging.join("mods/isolated.jar").exists());
        assert!(!staging.join("ACL").exists());
        assert_eq!(fs::read(root.join("saves/world/level.dat"))?, b"shared");
        assert_eq!(fs::read(instances.join("existing.txt"))?, b"ACL");

        let linked_staging = root.join("ACL/linked-payload");
        let linked = prepare(
            root.to_path_buf(), LauncherDirectoryType::Pcl2, "FO".into(),
            None, Some(FolderLayout::Shared), Some(manual.source_path),
            DirectoryImportMode::Link, instances.clone(), linked_staging.clone(),
        ).await?;
        assert!(linked.linked_directory.is_some());
        assert!(!linked_staging.exists());
        assert_eq!(fs::read(root.join("saves/world/level.dat"))?, b"shared");
        assert_eq!(fs::read(instances.join("existing.txt"))?, b"ACL");
        Ok(())
    }
}
