use std::env;
use std::fs;
use std::io;
use std::os::windows::fs::MetadataExt;
use std::path::{Path, PathBuf};
use std::sync::OnceLock;

pub(super) const ACL_IDENTIFIER: &str = "com.anjiu.acl";
const INSTALL_DATA_FOLDER: &str = "ACLData";
const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x400;

pub(super) struct SettingsDirectory {
	pub path: PathBuf,
	pub layout: SettingsLayout,
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) enum SettingsLayout {
	InstallLocal,
	Legacy,
	Explicit,
}

pub(super) fn get() -> io::Result<&'static SettingsDirectory> {
	static SELECTED: OnceLock<SettingsDirectory> = OnceLock::new();
	if let Some(directory) = SELECTED.get() {
		return Ok(directory);
	}
	let override_path = env::var_os("THESEUS_CONFIG_DIR").map(PathBuf::from);
	let directory = if let Some(path) = override_path {
		SettingsDirectory {
			path: std::path::absolute(path)?,
			layout: SettingsLayout::Explicit,
		}
	} else {
		let executable = env::current_exe()?;
		let legacy = dirs::data_dir().map(|root| root.join(ACL_IDENTIFIER));
		select(&executable, legacy.as_deref())?
	};
	Ok(SELECTED.get_or_init(|| directory))
}

fn select(executable: &Path, legacy: Option<&Path>) -> io::Result<SettingsDirectory> {
	let install = executable.parent().ok_or_else(|| {
		io::Error::new(io::ErrorKind::InvalidInput, "ACL.exe has no parent directory")
	})?;
	let local = install.join(INSTALL_DATA_FOLDER);
	match fs::symlink_metadata(&local) {
		Ok(metadata) => {
			if !metadata.is_dir()
				|| metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0
			{
				return Err(io::Error::new(
					io::ErrorKind::InvalidInput,
					format!("{} must be a regular directory", local.display()),
				));
			}
		}
		Err(error) if error.kind() == io::ErrorKind::NotFound => {}
		Err(error) => return Err(error),
	}
	if !has_database(&local)?
		&& let Some(legacy) = legacy
		&& has_legacy_settings(legacy)?
	{
		return Ok(SettingsDirectory {
			path: legacy.to_owned(),
			layout: SettingsLayout::Legacy,
		});
	}
	Ok(SettingsDirectory { path: local, layout: SettingsLayout::InstallLocal })
}

fn has_database(directory: &Path) -> io::Result<bool> {
	Ok(has_nonempty_file(&directory.join("app.db"))?
		|| has_nonempty_file(&directory.join("app.db-wal"))?)
}

fn has_legacy_settings(directory: &Path) -> io::Result<bool> {
	if has_database(directory)? {
		return Ok(true);
	}
	for name in [
		"gpu.json",
		"proxy.json",
		"guild_session.json",
		"guild_prefs.json",
		"app-window-state.json",
	] {
		if has_nonempty_file(&directory.join(name))? {
			return Ok(true);
		}
	}
	Ok(false)
}

fn has_nonempty_file(path: &Path) -> io::Result<bool> {
	match fs::symlink_metadata(path) {
		Ok(metadata)
			if metadata.is_file()
				&& metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT == 0 =>
		{
			Ok(metadata.len() != 0)
		}
		Ok(_) => Err(io::Error::new(
			io::ErrorKind::InvalidInput,
			format!("{} must be a file", path.display()),
		)),
		Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(false),
		Err(error) => Err(error),
	}
}

#[cfg(test)]
mod tests {
	use super::*;

	#[test]
	fn fresh_settings_follow_the_executable() -> io::Result<()> {
		let scratch = tempfile::tempdir()?;
		let executable = scratch.path().join("installed ACL/ACL.exe");
		let legacy = scratch.path().join("legacy");
		fs::create_dir(&legacy)?;
		let selected = select(&executable, Some(&legacy))?;
		assert!(selected.layout == SettingsLayout::InstallLocal);
		assert_eq!(selected.path, scratch.path().join("installed ACL/ACLData"));
		Ok(())
	}

	#[test]
	fn empty_local_directory_keeps_legacy_settings() -> io::Result<()> {
		let scratch = tempfile::tempdir()?;
		let executable = scratch.path().join("ACL.exe");
		let local = scratch.path().join(INSTALL_DATA_FOLDER);
		let legacy = scratch.path().join("legacy");
		fs::create_dir(&local)?;
		fs::create_dir(&legacy)?;
		fs::write(local.join("app.db"), b"")?;
		fs::write(legacy.join("app.db"), b"legacy")?;

		let selected = select(&executable, Some(&legacy))?;
		assert!(selected.layout == SettingsLayout::Legacy);
		assert_eq!(selected.path, legacy);

		fs::write(local.join("app.db"), b"local")?;
		let selected = select(&executable, Some(&legacy))?;
		assert!(selected.layout == SettingsLayout::InstallLocal);
		assert_eq!(selected.path, local);
		Ok(())
	}

	#[test]
	fn occupied_install_data_path_reports_an_error() -> io::Result<()> {
		let scratch = tempfile::tempdir()?;
		fs::write(scratch.path().join(INSTALL_DATA_FOLDER), b"occupied")?;
		assert_eq!(
			select(&scratch.path().join("ACL.exe"), None).err().unwrap().kind(),
			io::ErrorKind::InvalidInput,
		);
		Ok(())
	}
}
