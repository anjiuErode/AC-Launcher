use crate::state::State;
use crate::util::io;
use std::path::PathBuf;

#[tracing::instrument]
pub async fn get_full_path(instance_id: &str) -> crate::Result<PathBuf> {
    let state = State::get().await?;
    let path =
        crate::state::instances::adapters::sqlite::instance_rows::get_instance_path_by_id(
            instance_id,
            &state.pool,
        )
        .await?
        .ok_or(crate::ErrorKind::InputError("unknown instance".to_string()))?;

    Ok(io::canonicalize(
        state.directories.instances_dir().join(path),
    )?)
}

#[tracing::instrument]
pub async fn get_mod_full_path(
    instance_id: &str,
    project_path: &str,
) -> crate::Result<PathBuf> {
    Ok(get_full_path(instance_id).await?.join(project_path))
}

pub async fn get_original_game_directory(
    instance_id: &str,
    validate: bool,
) -> crate::Result<Option<PathBuf>> {
    let state = State::get().await?;
    if validate {
        Ok(crate::launcher::external_game_directory::validated_path(instance_id, &state.pool)
            .await?
            .map(|path| dunce::simplified(&path).to_path_buf()))
    } else {
        crate::launcher::external_game_directory::recorded_path(instance_id, &state.pool).await
    }
}
