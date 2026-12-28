use zed_extension_api::{self as zed, Result};

struct FuseExtension;

impl zed::Extension for FuseExtension {
    fn new() -> Self {
        Self
    }

    fn language_server_command(
        &mut self,
        _language_server_id: &zed::LanguageServerId,
        worktree: &zed::Worktree,
    ) -> Result<zed::Command> {
        let binary_path = worktree
            .which("fuse")
            .ok_or_else(|| {
                "Could not find `fuse` on PATH. Install it with `dotnet tool install -g Fuse` and ensure ~/.dotnet/tools is on PATH.".to_string()
            })?;

        Ok(zed::Command {
            command: binary_path,
            args: vec!["lsp".to_string()],
            env: worktree.shell_env(),
        })
    }
}

zed::register_extension!(FuseExtension);
