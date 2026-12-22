namespace Fuse.Paths;

/// <summary>
///     Which files are sources, project inputs or build output. The client applies these rules to the files a hook
///     reports as edited before it asks the engine anything, and the engine applies the same rules to what its file
///     watcher sees, so both sides agree on which files a check covers. How two paths compare is
///     <see cref="RepoPath"/>'s.
/// </summary>
internal static class PathRules
{
    private static readonly string[] SourceExtensions = [".cs", ".razor", ".cshtml"];
    private static readonly string[] ProjectExtensions = [".csproj", ".props", ".targets", ".sln", ".slnx", ".editorconfig", ".globalconfig"];
    private static readonly string[] SvelteModuleExtensions = [".svelte.ts", ".svelte.js", ".svelte.mts", ".svelte.mjs"];
    private static readonly string[] FrontendSourceExtensions = [".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs", ".svelte"];
    private static readonly string[] FrontendLockFileNames = ["package-lock.json", "pnpm-lock.yaml", "yarn.lock", "bun.lockb", "bun.lock"];

    /// <summary>True for files the compiler reads as sources: C#, Razor components and Razor views.</summary>
    public static bool IsSource(string path) =>
        SourceExtensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    ///     True for Razor components and Razor views, which the Razor SDK compiles from <c>Content</c>, <c>None</c> and
    ///     <c>RazorComponent</c> items. A <c>.cs</c> file in those items is shipped or copied, not compiled.
    /// </summary>
    public static bool IsRazorSource(string path) =>
        path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     True for a Svelte 5 rune module (<c>.svelte.ts</c> and its JavaScript spellings), which holds runes outside a
    ///     component and compiles through the Svelte compiler before TypeScript reads it.
    /// </summary>
    public static bool IsSvelteModule(string path) =>
        SvelteModuleExtensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    ///     True for a frontend source: TypeScript, JavaScript, a Svelte component, or a Svelte rune module. A
    ///     declaration file (<c>.d.ts</c>) is one, as the TypeScript compiler reads it as a source.
    /// </summary>
    public static bool IsFrontendSource(string path) =>
        IsSvelteModule(path) || FrontendSourceExtensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    ///     True for a file that says how a frontend package is checked, tested or linted: <c>package.json</c>, a
    ///     <c>tsconfig*.json</c> or <c>jsconfig.json</c>, a Svelte, ESLint, Vitest or Vite configuration file, a
    ///     workspace file, or a package manager lockfile. The decision reads the file name, so it holds in any folder.
    /// </summary>
    public static bool IsFrontendProjectFile(string path)
    {
        var name = Path.GetFileName(path);
        return name.Equals("package.json", StringComparison.OrdinalIgnoreCase)
               || name.Equals("jsconfig.json", StringComparison.OrdinalIgnoreCase)
               || name.Equals("pnpm-workspace.yaml", StringComparison.OrdinalIgnoreCase)
               || (name.StartsWith("tsconfig", StringComparison.OrdinalIgnoreCase)
                   && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
               || name.StartsWith("svelte.config.", StringComparison.OrdinalIgnoreCase)
               || name.StartsWith("eslint.config.", StringComparison.OrdinalIgnoreCase)
               || name.StartsWith("vitest.config.", StringComparison.OrdinalIgnoreCase)
               || name.StartsWith("vite.config.", StringComparison.OrdinalIgnoreCase)
               || FrontendLockFileNames.Any(n => name.Equals(n, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True for a file the compiler or a frontend backend reads as a source, C# and Razor included.</summary>
    public static bool IsAnySource(string path) => IsSource(path) || IsFrontendSource(path);

    /// <summary>True for files that change how projects evaluate.</summary>
    public static bool IsProjectFile(string path)
    {
        var name = Path.GetFileName(path);
        return ProjectExtensions.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase))
               || name.Equals("global.json", StringComparison.OrdinalIgnoreCase)
               || name.Equals("packages.lock.json", StringComparison.OrdinalIgnoreCase)
               || name.Equals(FuseIgnore.FileName, StringComparison.Ordinal);
    }

    /// <summary>True when <paramref name="path"/> lies in a <c>bin</c> or <c>obj</c> folder under <paramref name="directory"/>.</summary>
    public static bool IsBuildOutput(string directory, string path)
    {
        var relative = Path.GetRelativePath(directory, path);
        return relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(s => s.Equals("bin", StringComparison.OrdinalIgnoreCase) || s.Equals("obj", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True when repository-relative <paramref name="path"/> lies under a <c>bin</c> or <c>obj</c> folder.</summary>
    public static bool IsBuildOutputPath(RepoPath path) =>
        path.Relative.Split('/')
            .Any(s => s.Equals("bin", StringComparison.OrdinalIgnoreCase) || s.Equals("obj", StringComparison.OrdinalIgnoreCase));

    /// <summary>Comparer for normalized file-system paths outside a <see cref="RepoPath"/> collection.</summary>
    public static StringComparer FileSystemComparer { get; } = StringComparer.FromComparison(RepoPath.Comparison);

    /// <summary>True when <paramref name="left"/> and <paramref name="right"/> name the same file-system path.</summary>
    public static bool SamePath(string left, string right) =>
        string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            RepoPath.Comparison);

    /// <summary>
    ///     The part of <paramref name="location"/> under <paramref name="root"/> with forward slashes, or null when it
    ///     is not under the root. Either separator spells the paths, because output Fuse reads, such as a stack frame,
    ///     names them in the spelling of the operating system that produced it, with text such as <c>:line 8</c> after
    ///     the path, which stays in the result.
    /// </summary>
    public static string? UnderRoot(string root, string location)
    {
        var prefix = root.Replace('\\', '/').TrimEnd('/') + "/";
        var normalized = location.Replace('\\', '/');
        return normalized.StartsWith(prefix, RepoPath.Comparison) ? normalized[prefix.Length..] : null;
    }
}
