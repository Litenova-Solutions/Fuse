use zed_extension_api::{self as zed, settings::LspSettings, Result};

struct FuseExtension;

impl zed::Extension for FuseExtension {
    fn new() -> Self {
        Self
    }

    fn language_server_command(
        &mut self,
        language_server_id: &zed::LanguageServerId,
        worktree: &zed::Worktree,
    ) -> Result<zed::Command> {
        let lsp_settings = LspSettings::for_worktree(language_server_id.as_ref(), worktree).ok();
        let binary_settings = lsp_settings.as_ref().and_then(|s| s.binary.as_ref());

        let command = if let Some(path) = binary_settings.and_then(|b| b.path.clone()) {
            path
        } else {
            worktree.which("fuse").ok_or_else(|| {
                "Could not find `fuse` on PATH. Install Fuse 9.0.0+ (`dotnet tool install -g Fuse`) or set `lsp.fuse.binary.path` in Zed settings.json."
                    .to_string()
            })?
        };

        let args = binary_settings
            .and_then(|b| b.arguments.clone())
            .unwrap_or_else(|| vec!["lsp".to_string()]);

        let mut env = worktree.shell_env();
        if let Some(extra_env) = binary_settings.and_then(|b| b.env.as_ref()) {
            for (key, value) in extra_env {
                env.push((key.clone(), value.clone()));
            }
        }

        Ok(zed::Command { command, args, env })
    }

    fn language_server_initialization_options(
        &mut self,
        language_server_id: &zed::LanguageServerId,
        worktree: &zed::Worktree,
    ) -> Result<Option<zed::serde_json::Value>> {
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
        let settings = LspSettings::for_worktree(language_server_id.as_ref(), worktree)
            .ok()
            .and_then(|s| s.settings);
        Ok(settings)
    }
}

zed::register_extension!(FuseExtension);
