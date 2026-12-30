use std::env;
use std::fs;
use std::path::Path;
use zed_extension_api::{self as zed, settings::LspSettings, Result};

const LANGUAGE_SERVER_ID: &str = "fuse";
const GITHUB_REPO: &str = "Litenova-Solutions/Fuse";

#[derive(Clone)]
enum FuseLaunch {
    Binary(String),
    DotnetDll(String),
}

impl FuseLaunch {
    fn rel_path(&self) -> &str {
        match self {
            Self::Binary(path) | Self::DotnetDll(path) => path,
        }
    }
}

struct FuseExtension {
    cached_launch: Option<FuseLaunch>,
}

impl FuseExtension {
    fn absolute_path(rel_path: &str) -> Result<String> {
        let cwd = env::current_dir()
            .map_err(|e| format!("failed to resolve extension working directory: {e}"))?;
        Ok(cwd.join(rel_path).to_string_lossy().into_owned())
    }

    fn first_subdir(dir: &str) -> Result<String> {
        let entries = fs::read_dir(dir)
            .map_err(|e| format!("failed to read downloaded tools directory '{dir}': {e}"))?;
        let mut subdirs: Vec<String> = entries
            .filter_map(|entry| {
                let entry = entry.ok()?;
                if entry.file_type().ok()?.is_dir() {
                    entry.file_name().into_string().ok()
                } else {
                    None
                }
            })
            .collect();
        subdirs.sort();
        subdirs
            .into_iter()
            .next()
            .ok_or_else(|| format!("no target framework directory found inside '{dir}'"))
    }

    fn remove_stale_versions(version_dir: &str) {
        if let Ok(entries) = fs::read_dir(".") {
            for entry in entries.flatten() {
                if let Ok(name) = entry.file_name().into_string() {
                    if name.starts_with("fuse-")
                        && name != version_dir
                        && entry.file_type().is_ok_and(|t| t.is_dir())
                    {
                        fs::remove_dir_all(entry.path()).ok();
                    }
                }
            }
        }
    }

    fn build_cached_command(
        &self,
        launch: &FuseLaunch,
        worktree: &zed::Worktree,
        args: Vec<String>,
        env: zed::EnvVars,
    ) -> Result<zed::Command> {
        match launch {
            FuseLaunch::Binary(rel_path) => Ok(zed::Command {
                command: Self::absolute_path(rel_path)?,
                args,
                env,
            }),
            FuseLaunch::DotnetDll(rel_path) => {
                let dotnet = worktree.which("dotnet").ok_or_else(|| {
                    "Could not find `dotnet` on PATH. Install the .NET 11 SDK or set `lsp.fuse.binary.path` in Zed settings.json."
                        .to_string()
                })?;
                let mut full_args = vec!["exec".to_string(), Self::absolute_path(rel_path)?];
                full_args.extend(args);
                Ok(zed::Command {
                    command: dotnet,
                    args: full_args,
                    env,
                })
            }
        }
    }

    fn resolve_launch(
        platform: zed::Os,
        arch: zed::Architecture,
        version: &str,
        version_dir: &str,
    ) -> Result<(&'static str, String, FuseLaunch)> {
        let (rid, is_native_unix, is_win_shim) = match (platform, arch) {
            (zed::Os::Linux, zed::Architecture::X8664) => ("linux-x64", true, false),
            (zed::Os::Linux, zed::Architecture::Aarch64) => ("linux-arm64", true, false),
            (zed::Os::Mac, zed::Architecture::Aarch64) => ("osx-arm64", true, false),
            (zed::Os::Windows, zed::Architecture::X8664) => ("win-x64", false, true),
            (zed::Os::Mac, zed::Architecture::X8664)
            | (zed::Os::Windows, zed::Architecture::Aarch64) => ("any", false, false),
            (_, zed::Architecture::X86) => {
                return Err(
                    "32-bit x86 is not supported by Fuse; install Fuse manually or set lsp.fuse.binary.path in Zed settings.json."
                        .to_string(),
                );
            }
        };

        let asset_name = format!("Litenova.Fuse.{rid}.{version}.nupkg");
        if is_native_unix {
            let rel_path = format!("{version_dir}/tools/any/{rid}/fuse");
            return Ok((rid, asset_name, FuseLaunch::Binary(rel_path)));
        }

        // We only know the exact <tfm> folder after extraction unless already on disk; return placeholder here and finalize after extraction.
        let tools_dir = format!("{version_dir}/tools");
        let existing_launch = if Path::new(&tools_dir).is_dir() {
            if let Ok(tfm) = Self::first_subdir(&tools_dir) {
                if is_win_shim {
                    Some(FuseLaunch::Binary(format!(
                        "{tools_dir}/{tfm}/win-x64/fuse.exe"
                    )))
                } else {
                    Some(FuseLaunch::DotnetDll(format!(
                        "{tools_dir}/{tfm}/any/fuse.dll"
                    )))
                }
            } else {
                None
            }
        } else {
            None
        };

        let placeholder = existing_launch.unwrap_or_else(|| {
            if is_win_shim {
                FuseLaunch::Binary(String::new())
            } else {
                FuseLaunch::DotnetDll(String::new())
            }
        });
        Ok((rid, asset_name, placeholder))
    }

    fn finalize_extracted_launch(rid: &str, version_dir: &str) -> Result<FuseLaunch> {
        let tools_dir = format!("{version_dir}/tools");
        match rid {
            "linux-x64" | "linux-arm64" | "osx-arm64" => {
                let rel_path = format!("{tools_dir}/any/{rid}/fuse");
                if !fs::metadata(&rel_path).is_ok_and(|m| m.is_file()) {
                    return Err(format!(
                        "downloaded Fuse package is missing expected executable at '{rel_path}'"
                    ));
                }
                zed::make_file_executable(&rel_path)
                    .map_err(|e| format!("failed to make '{rel_path}' executable: {e}"))?;
                Ok(FuseLaunch::Binary(rel_path))
            }
            "win-x64" => {
                let tfm = Self::first_subdir(&tools_dir)?;
                let target_exe = format!("{tools_dir}/{tfm}/win-x64/fuse.exe");
                if !fs::metadata(&target_exe).is_ok_and(|m| m.is_file()) {
                    let shim_exe = format!("{tools_dir}/{tfm}/win-x64/shims/win-x64/fuse.exe");
                    if !fs::metadata(&shim_exe).is_ok_and(|m| m.is_file()) {
                        return Err(format!(
                            "downloaded Fuse win-x64 package is missing expected executable at '{shim_exe}'"
                        ));
                    }
                    fs::copy(&shim_exe, &target_exe).map_err(|e| {
                        format!("failed to copy '{shim_exe}' to '{target_exe}': {e}")
                    })?;
                }
                Ok(FuseLaunch::Binary(target_exe))
            }
            _ => {
                let tfm = Self::first_subdir(&tools_dir)?;
                let dll_path = format!("{tools_dir}/{tfm}/any/fuse.dll");
                if !fs::metadata(&dll_path).is_ok_and(|m| m.is_file()) {
                    return Err(format!(
                        "downloaded Fuse package is missing expected assembly at '{dll_path}'"
                    ));
                }
                Ok(FuseLaunch::DotnetDll(dll_path))
            }
        }
    }

    fn install_from_github(
        &mut self,
        language_server_id: &zed::LanguageServerId,
    ) -> Result<FuseLaunch> {
        zed::set_language_server_installation_status(
            language_server_id,
            &zed::LanguageServerInstallationStatus::CheckingForUpdate,
        );

        let release = zed::latest_github_release(
            GITHUB_REPO,
            zed::GithubReleaseOptions {
                require_assets: true,
                pre_release: false,
            },
        )
        .map_err(|e| {
            format!(
                "Failed to fetch latest Fuse release from GitHub ({GITHUB_REPO}): {e}. Install Fuse manually (`dotnet tool install -g Fuse`) or set `lsp.fuse.binary.path` in Zed settings.json."
            )
        })?;

        let version = release
            .version
            .strip_prefix('v')
            .unwrap_or(&release.version);
        let version_dir = format!("fuse-{version}");
        let (platform, arch) = zed::current_platform();
        let (rid, asset_name, existing_candidate) =
            Self::resolve_launch(platform, arch, version, &version_dir)?;

        let existing_path = existing_candidate.rel_path();
        if !existing_path.is_empty() && fs::metadata(existing_path).is_ok_and(|m| m.is_file()) {
            zed::set_language_server_installation_status(
                language_server_id,
                &zed::LanguageServerInstallationStatus::None,
            );
            self.cached_launch = Some(existing_candidate.clone());
            return Ok(existing_candidate);
        }

        let asset = release
            .assets
            .iter()
            .find(|a| a.name == asset_name)
            .ok_or_else(|| {
                format!(
                    "Release {} in {GITHUB_REPO} does not contain asset '{asset_name}'.",
                    release.version
                )
            })?;

        zed::set_language_server_installation_status(
            language_server_id,
            &zed::LanguageServerInstallationStatus::Downloading,
        );

        let launch_result = (|| -> Result<FuseLaunch> {
            zed::download_file(&asset.download_url, &version_dir, zed::DownloadedFileType::Zip)
                .map_err(|e| format!("Failed to download {asset_name}: {e}"))?;
            Self::finalize_extracted_launch(rid, &version_dir)
        })();

        let launch = match launch_result {
            Ok(launch) => launch,
            Err(err) => {
                fs::remove_dir_all(&version_dir).ok();
                return Err(err);
            }
        };

        Self::remove_stale_versions(&version_dir);
        zed::set_language_server_installation_status(
            language_server_id,
            &zed::LanguageServerInstallationStatus::None,
        );
        self.cached_launch = Some(launch.clone());
        Ok(launch)
    }
}

impl zed::Extension for FuseExtension {
    fn new() -> Self {
        Self {
            cached_launch: None,
        }
    }

    fn language_server_command(
        &mut self,
        language_server_id: &zed::LanguageServerId,
        worktree: &zed::Worktree,
    ) -> Result<zed::Command> {
        if language_server_id.as_ref() != LANGUAGE_SERVER_ID {
            return Err(format!(
                "unknown language server: {}",
                language_server_id.as_ref()
            ));
        }

        let lsp_settings = LspSettings::for_worktree(LANGUAGE_SERVER_ID, worktree).ok();
        let binary_settings = lsp_settings.as_ref().and_then(|s| s.binary.as_ref());

        let args = binary_settings
            .and_then(|b| b.arguments.clone())
            .unwrap_or_else(|| vec!["lsp".to_string()]);

        let mut env = worktree.shell_env();
        if let Some(extra_env) = binary_settings.and_then(|b| b.env.as_ref()) {
            for (key, value) in extra_env {
                env.push((key.clone(), value.clone()));
            }
        }

        if let Some(path) = binary_settings.and_then(|b| b.path.clone()) {
            return Ok(zed::Command {
                command: path,
                args,
                env,
            });
        }

        if let Some(path) = worktree.which("fuse") {
            return Ok(zed::Command {
                command: path,
                args,
                env,
            });
        }

        if let Some(ref launch) = self.cached_launch {
            if fs::metadata(launch.rel_path()).is_ok_and(|m| m.is_file()) {
                return self.build_cached_command(launch, worktree, args, env);
            }
        }

        let launch = match self.install_from_github(language_server_id) {
            Ok(launch) => launch,
            Err(err) => {
                zed::set_language_server_installation_status(
                    language_server_id,
                    &zed::LanguageServerInstallationStatus::Failed(err.clone()),
                );
                return Err(err);
            }
        };

        self.build_cached_command(&launch, worktree, args, env)
    }

    fn language_server_initialization_options(
        &mut self,
        language_server_id: &zed::LanguageServerId,
        worktree: &zed::Worktree,
    ) -> Result<Option<zed::serde_json::Value>> {
        if language_server_id.as_ref() != LANGUAGE_SERVER_ID {
            return Ok(None);
        }

        let options = LspSettings::for_worktree(language_server_id.as_ref(), worktree)
            .ok()
            .and_then(|s| s.initialization_options);
        Ok(options)
    }

    fn language_server_workspace_configuration(
        &mut self,
        language_server_id: &zed::LanguageServerId,
        worktree: &zed::Worktree,
    ) -> Result<Option<zed::serde_json::Value>> {
        if language_server_id.as_ref() != LANGUAGE_SERVER_ID {
            return Ok(None);
        }

        let settings = LspSettings::for_worktree(language_server_id.as_ref(), worktree)
            .ok()
            .and_then(|s| s.settings);
        Ok(settings)
    }
}

zed::register_extension!(FuseExtension);
