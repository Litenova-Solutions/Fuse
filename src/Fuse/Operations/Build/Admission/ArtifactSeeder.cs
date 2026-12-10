using System.Runtime.InteropServices;
using System.Xml;
using System.Xml.Linq;
using Fuse.Paths;
using Fuse.Protocol.Swarm;
namespace Fuse.Operations.Build.Admission;

/// <summary>
///     Seeds the upstream build output of a single leaf <c>.csproj</c> build into its isolated
///     <c>--artifacts-path</c> slot, so the build can pass <c>-p:BuildProjectReferences=false</c> and MSBuild
///     compiles only the leaf project. Seeding happens only when the engine confirms that every upstream project
///     reference declares the same as HEAD and every upstream project has valid compiled output on disk; then each
///     upstream project's warm <c>bin</c> and <c>obj</c> output is mirrored into the slot's artifacts layout with
///     hardlinks where the operating system supports them, falling back to copies across filesystems, the same
///     fallback the shadow mirror uses. Whenever any upstream reference changed declarations, any upstream output
///     is missing, or the arguments already decide the build's shape, seeding is skipped, no argument is added,
///     and the caller builds normally under <see cref="BuildAdmissionGate"/>.
/// </summary>
/// <remarks>
///     All upstream outputs are checked before any file is seeded, so a refusal leaves the slot untouched. A file
///     that fails to seed mid-way leaves the files already seeded in the slot; they are warm HEAD outputs, and the
///     normal build that follows overwrites them, so the refusal still adds no argument. Assemblies and program
///     databases are linked where possible because the leaf build reads and copies them but does not write them in
///     place; every other file is copied, because MSBuild writes intermediate text and cache files in place and a
///     write through a link would land in the warm output. Each new entry is prepared under a temporary name and
///     moved over its destination, so a link already in the slot is replaced instead of written through.
/// </remarks>
internal static class ArtifactSeeder
{
    /// <summary>The argument that stops MSBuild from building project references, passed only after a successful seed.</summary>
    internal const string SkipProjectReferencesArgument = "-p:BuildProjectReferences=false";

    /// <summary>The configuration a build uses when its arguments name none.</summary>
    internal const string DefaultConfiguration = "Debug";

    /// <summary>One upstream project whose warm output may be seeded into an isolated slot.</summary>
    /// <param name="ProjectPath">The full path of the upstream project file.</param>
    /// <param name="Name">The folder name the artifacts layout holds the project's output under.</param>
    /// <param name="SourceBinDirectory">The project's warm build output folder in the repository.</param>
    /// <param name="SourceObjDirectory">The project's warm intermediate output folder in the repository.</param>
    /// <param name="DestinationBinDirectory">The slot folder the build output is seeded into.</param>
    /// <param name="DestinationObjDirectory">The slot folder the intermediate output is seeded into.</param>
    internal sealed record UpstreamProject(
        string ProjectPath,
        string Name,
        string SourceBinDirectory,
        string SourceObjDirectory,
        string DestinationBinDirectory,
        string DestinationObjDirectory)
    {
        /// <summary>
        ///     The upstream project at <paramref name="projectPath"/> for one <paramref name="configuration"/> and
        ///     <paramref name="framework"/>: its warm output in the repository folders beside its project file, and
        ///     its destination in the artifacts layout under <paramref name="artifactsPath"/>. The folder name is
        ///     <paramref name="projectName"/>, or the project file name without its extension when none is given.
        /// </summary>
        /// <param name="projectPath">The upstream project file, absolute or relative.</param>
        /// <param name="artifactsPath">The isolated artifacts slot folder.</param>
        /// <param name="configuration">The build configuration, such as <c>Debug</c> or <c>Release</c>.</param>
        /// <param name="framework">The target framework folder name, such as <c>net10.0</c>.</param>
        /// <param name="projectName">The folder name to use when it differs from the project file name.</param>
        public static UpstreamProject Create(string projectPath, string artifactsPath, string configuration, string framework, string? projectName = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
            ArgumentException.ThrowIfNullOrWhiteSpace(artifactsPath);
            ArgumentException.ThrowIfNullOrWhiteSpace(configuration);
            ArgumentException.ThrowIfNullOrWhiteSpace(framework);
            var fullProjectPath = Path.GetFullPath(projectPath);
            var name = string.IsNullOrWhiteSpace(projectName) ? Path.GetFileNameWithoutExtension(fullProjectPath) : projectName.Trim();
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("an upstream project needs a name.", nameof(projectPath));
            return new UpstreamProject(
                fullProjectPath,
                name,
                DefaultBinDirectory(fullProjectPath, configuration, framework),
                DefaultObjDirectory(fullProjectPath, configuration, framework),
                ArtifactsBinDirectory(artifactsPath, name, configuration, framework),
                ArtifactsObjDirectory(artifactsPath, name, configuration, framework));
        }
    }

    /// <summary>The outcome of one seeding attempt: whether the slot was seeded, and the arguments the build runs with.</summary>
    /// <param name="Seeded">True when every upstream output was seeded and <paramref name="Arguments"/> skips project references.</param>
    /// <param name="Reason">Why seeding was skipped, or null when it seeded.</param>
    /// <param name="FilesSeeded">How many files were linked or copied into the slot.</param>
    /// <param name="FilesLinked">How many of the seeded files are hardlinks to warm output.</param>
    /// <param name="FilesCopied">How many of the seeded files are copies of warm output.</param>
    /// <param name="Arguments">The build arguments, with <see cref="SkipProjectReferencesArgument"/> added only when seeded.</param>
    internal sealed record SeedResult(
        bool Seeded,
        string? Reason,
        int FilesSeeded,
        int FilesLinked,
        int FilesCopied,
        IReadOnlyList<string> Arguments);

    /// <summary>How one hardlink attempt ended.</summary>
    internal enum HardLinkResult
    {
        /// <summary>The link was created.</summary>
        Created,

        /// <summary>The link failed for this file only; copying this file is the fallback and later files may still link.</summary>
        PerFileFallback,

        /// <summary>Hardlinks are unsupported here, as across filesystems; every later file is copied without trying again.</summary>
        Unsupported,
    }

    /// <summary>Creates a hardlink at <paramref name="newLinkPath"/> to <paramref name="existingSourcePath"/>.</summary>
    /// <param name="existingSourcePath">The warm output file to link.</param>
    /// <param name="newLinkPath">The temporary slot file to create as the link.</param>
    internal delegate HardLinkResult HardLinkCreator(string existingSourcePath, string newLinkPath);

    /// <summary>The slot folder holding <paramref name="projectName"/>'s build output for one configuration and framework in the artifacts layout.</summary>
    /// <param name="artifactsPath">The isolated artifacts slot folder.</param>
    /// <param name="projectName">The project file name without its extension, or the assembly name the layout uses.</param>
    /// <param name="configuration">The build configuration folder name.</param>
    /// <param name="framework">The target framework folder name.</param>
    internal static string ArtifactsBinDirectory(string artifactsPath, string projectName, string configuration, string framework) =>
        Path.Combine(artifactsPath, "bin", projectName, configuration, framework);

    /// <summary>The slot folder holding <paramref name="projectName"/>'s intermediate output for one configuration and framework in the artifacts layout.</summary>
    /// <param name="artifactsPath">The isolated artifacts slot folder.</param>
    /// <param name="projectName">The project file name without its extension, or the assembly name the layout uses.</param>
    /// <param name="configuration">The build configuration folder name.</param>
    /// <param name="framework">The target framework folder name.</param>
    internal static string ArtifactsObjDirectory(string artifactsPath, string projectName, string configuration, string framework) =>
        Path.Combine(artifactsPath, "obj", projectName, configuration, framework);

    /// <summary>The folder beside <paramref name="projectPath"/> a warm build writes its output to for one configuration and framework.</summary>
    /// <param name="projectPath">The project file whose output folder is named.</param>
    /// <param name="configuration">The build configuration folder name.</param>
    /// <param name="framework">The target framework folder name.</param>
    internal static string DefaultBinDirectory(string projectPath, string configuration, string framework) =>
        Path.Combine(ProjectDirectory(projectPath), "bin", configuration, framework);

    /// <summary>The folder beside <paramref name="projectPath"/> a warm build writes its intermediate output to for one configuration and framework.</summary>
    /// <param name="projectPath">The project file whose intermediate output folder is named.</param>
    /// <param name="configuration">The build configuration folder name.</param>
    /// <param name="framework">The target framework folder name.</param>
    internal static string DefaultObjDirectory(string projectPath, string configuration, string framework) =>
        Path.Combine(ProjectDirectory(projectPath), "obj", configuration, framework);

    /// <summary>The configuration <paramref name="arguments"/> name through <c>-c</c> or <c>--configuration</c>, or <see cref="DefaultConfiguration"/>.</summary>
    /// <param name="arguments">The arguments for <c>dotnet build</c>.</param>
    internal static string ConfigurationFromArguments(IReadOnlyList<string> arguments)
    {
        var configuration = SwitchValue(arguments, "c", "configuration");
        return string.IsNullOrWhiteSpace(configuration) ? DefaultConfiguration : configuration;
    }

    /// <summary>The target framework <paramref name="arguments"/> name through <c>-f</c> or <c>--framework</c>, or null when they name none.</summary>
    /// <param name="arguments">The arguments for <c>dotnet build</c>.</param>
    internal static string? FrameworkFromArguments(IReadOnlyList<string> arguments) => SwitchValue(arguments, "f", "framework");

    /// <summary>
    ///     Seeds every upstream project's warm <c>bin</c> and <c>obj</c> output into <paramref name="artifactsPath"/>
    ///     and returns <paramref name="arguments"/> with <see cref="SkipProjectReferencesArgument"/> added, when
    ///     <paramref name="leafProjects"/> holds the one leaf <c>.csproj</c> being built and
    ///     <paramref name="upstreamDeclarationsUnchanged"/> is the engine's confirmation that every upstream
    ///     reference declares the same as HEAD. Any refusal returns the arguments unchanged and says why in
    ///     <see cref="SeedResult.Reason"/>, so the caller builds normally under <see cref="BuildAdmissionGate"/>.
    /// </summary>
    /// <param name="artifactsPath">The isolated artifacts slot created for the leaf build, or null when none was created.</param>
    /// <param name="leafProjects">The project files being built; seeding applies to exactly one <c>.csproj</c>.</param>
    /// <param name="arguments">The arguments for <c>dotnet build</c>, unchanged on a refusal.</param>
    /// <param name="upstreamDeclarationsUnchanged">True when the engine confirmed every upstream declaration matches HEAD.</param>
    /// <param name="upstreamProjects">Every project reference of the leaf project, with its warm output folders.</param>
    /// <param name="log">Receives the refusal reason, or the seeded summary on success.</param>
    internal static SeedResult TrySeed(
        string? artifactsPath,
        IReadOnlyList<string> leafProjects,
        IReadOnlyList<string> arguments,
        bool upstreamDeclarationsUnchanged,
        IReadOnlyList<UpstreamProject> upstreamProjects,
        Action<string>? log = null) =>
        TrySeed(artifactsPath, leafProjects, arguments, upstreamDeclarationsUnchanged, upstreamProjects, log, hardLinkCreator: null);

    /// <summary>
    ///     Seeds from the engine's build verification metadata: <paramref name="report"/> must confirm that every
    ///     upstream reference declares the same as HEAD, or seeding is skipped and the build runs normally.
    /// </summary>
    /// <param name="artifactsPath">The isolated artifacts slot created for the leaf build, or null when none was created.</param>
    /// <param name="leafProjects">The project files being built; seeding applies to exactly one <c>.csproj</c>.</param>
    /// <param name="arguments">The arguments for <c>dotnet build</c>, unchanged on a refusal.</param>
    /// <param name="report">The engine's verification answer, or null when the engine gave none.</param>
    /// <param name="upstreamProjects">Every project reference of the leaf project, with its warm output folders.</param>
    /// <param name="log">Receives the refusal reason, or the seeded summary on success.</param>
    internal static SeedResult TrySeedForVerifyReport(
        string? artifactsPath,
        IReadOnlyList<string> leafProjects,
        IReadOnlyList<string> arguments,
        BuildVerifyReport? report,
        IReadOnlyList<UpstreamProject> upstreamProjects,
        Action<string>? log = null) =>
        TrySeed(
            artifactsPath,
            leafProjects,
            arguments,
            upstreamDeclarationsUnchanged: report is { UpstreamDeclarationsUnchanged: true },
            upstreamProjects,
            log);

    /// <summary>
    ///     Seeds with <paramref name="hardLinkCreator"/>, or the operating system's hardlinks when it is null, so
    ///     tests exercise linking and the copy fallback without depending on the host filesystems.
    /// </summary>
    /// <param name="artifactsPath">The isolated artifacts slot created for the leaf build, or null when none was created.</param>
    /// <param name="leafProjects">The project files being built; seeding applies to exactly one <c>.csproj</c>.</param>
    /// <param name="arguments">The arguments for <c>dotnet build</c>, unchanged on a refusal.</param>
    /// <param name="upstreamDeclarationsUnchanged">True when the engine confirmed every upstream declaration matches HEAD.</param>
    /// <param name="upstreamProjects">Every project reference of the leaf project, with its warm output folders.</param>
    /// <param name="log">Receives the refusal reason, or the seeded summary on success.</param>
    /// <param name="hardLinkCreator">Creates hardlinks, or null for the operating system's own.</param>
    internal static SeedResult TrySeed(
        string? artifactsPath,
        IReadOnlyList<string> leafProjects,
        IReadOnlyList<string> arguments,
        bool upstreamDeclarationsUnchanged,
        IReadOnlyList<UpstreamProject> upstreamProjects,
        Action<string>? log,
        HardLinkCreator? hardLinkCreator)
    {
        SeedResult Skip(string reason)
        {
            log?.Invoke(reason);
            return new SeedResult(false, reason, 0, 0, 0, [.. arguments]);
        }

        if (string.IsNullOrWhiteSpace(artifactsPath))
            return Skip("artifact seeding skipped: no isolated artifacts slot was created");
        if (leafProjects.Count != 1)
            return Skip($"artifact seeding skipped: seeding applies to a single leaf project, not {leafProjects.Count} project(s)");
        var leafProject = leafProjects[0];
        if (string.IsNullOrWhiteSpace(leafProject) || !leafProject.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            return Skip($"artifact seeding skipped: {leafProject} is not a .csproj leaf project");

        var namedArtifactsPath = SwitchValue(arguments, "artifacts-path");
        if (namedArtifactsPath is not null
            && !PathRules.SamePath(namedArtifactsPath.Trim(), artifactsPath.Trim()))
            return Skip($"artifact seeding skipped: the arguments already name the artifacts path {namedArtifactsPath}, not the seeded slot {artifactsPath}");

        var properties = PropertiesIn(arguments);
        if (properties.Any(property => property.Name.Equals("BuildProjectReferences", StringComparison.OrdinalIgnoreCase)))
            return Skip("artifact seeding skipped: the arguments already set BuildProjectReferences, so the caller's value stands");
        if (properties.Count > 0)
            return Skip($"artifact seeding skipped: custom MSBuild properties ({string.Join(", ", properties.Select(property => property.Name))}) can redirect upstream output, so the build runs normally");

        var targets = TargetsIn(arguments);
        if (targets.Count > 0 && !(targets.Count == 1 && targets[0].Equals("Build", StringComparison.OrdinalIgnoreCase)))
            return Skip($"artifact seeding skipped: the target is {string.Join(";", targets)}, not Build, so upstream output must not be seeded");

        if (!upstreamDeclarationsUnchanged)
            return Skip("artifact seeding skipped: an upstream project declares differently from HEAD or has no valid output, as the engine reported");

        var pathComparer = PathRules.FileSystemComparer;
        var upstream = new List<UpstreamProject>();
        var seenProjects = new HashSet<string>(pathComparer);
        try
        {
            var leafFullPath = Path.GetFullPath(leafProject);
            foreach (var candidate in upstreamProjects)
            {
                var candidateFullPath = Path.GetFullPath(candidate.ProjectPath);
                if (pathComparer.Equals(candidateFullPath, leafFullPath))
                    return Skip($"artifact seeding skipped: {candidate.Name} is the leaf project itself, not an upstream reference");
                if (seenProjects.Add(candidateFullPath))
                    upstream.Add(candidate);
            }

            if (upstream.Count == 0)
                return Skip("artifact seeding skipped: the leaf project has no upstream project references to seed");

            foreach (var project in upstream)
            {
                if (MissingOutputReason(project) is { } missing)
                    return Skip($"artifact seeding skipped: {missing}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Skip($"artifact seeding skipped: upstream output could not be checked: {e.Message}");
        }

        HardLinkCreator createLink = hardLinkCreator ?? TryCreateHardLink;
        var hardlinksUnsupported = false;
        var filesSeeded = 0;
        var filesLinked = 0;
        var filesCopied = 0;
        try
        {
            foreach (var project in upstream)
            {
                filesSeeded += SeedDirectory(project.SourceBinDirectory, project.DestinationBinDirectory, createLink, ref hardlinksUnsupported, ref filesLinked, ref filesCopied);
                filesSeeded += SeedDirectory(project.SourceObjDirectory, project.DestinationObjDirectory, createLink, ref hardlinksUnsupported, ref filesLinked, ref filesCopied);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Skip($"artifact seeding skipped: seeding {artifactsPath} failed: {e.Message}");
        }

        log?.Invoke($"artifact seeding: seeded {filesSeeded} file(s) from {upstream.Count} upstream project(s) into {artifactsPath} and passing {SkipProjectReferencesArgument} so MSBuild compiles only the leaf project");
        return new SeedResult(true, null, filesSeeded, filesLinked, filesCopied, [.. arguments, SkipProjectReferencesArgument]);
    }

    /// <summary>
    ///     Why <paramref name="project"/>'s warm output cannot be seeded, or null when its build output folder holds
    ///     a compiled assembly and its intermediate output folder exists. Any assembly file counts, so a project
    ///     whose assembly name differs from its project file name still seeds.
    /// </summary>
    /// <param name="project">One upstream project to check before any file is seeded.</param>
    private static string? MissingOutputReason(UpstreamProject project)
    {
        if (!Directory.Exists(project.SourceBinDirectory))
            return $"{project.Name}: no build output was found at {project.SourceBinDirectory}";
        var holdsAssembly = Directory.EnumerateFiles(project.SourceBinDirectory)
            .Any(file => Path.GetExtension(file).Equals(".dll", StringComparison.OrdinalIgnoreCase)
                || Path.GetExtension(file).Equals(".exe", StringComparison.OrdinalIgnoreCase));
        if (!holdsAssembly)
            return $"{project.Name}: no compiled assembly was found in {project.SourceBinDirectory}";
        if (!Directory.Exists(project.SourceObjDirectory))
            return $"{project.Name}: no intermediate output was found at {project.SourceObjDirectory}";
        return null;
    }

    /// <summary>
    ///     Mirrors <paramref name="source"/> onto <paramref name="destination"/> for files whose size or time
    ///     differ, returning how many were seeded. Assemblies and program databases are linked where the operating
    ///     system supports it, falling back to copies across filesystems; every other file is copied. Each new
    ///     entry is prepared under a temporary name and moved over its destination, so a hardlink already there is
    ///     replaced instead of written through into warm output.
    /// </summary>
    /// <param name="source">The warm output folder to seed from.</param>
    /// <param name="destination">The slot folder to seed into.</param>
    /// <param name="createLink">Creates hardlinks, and says how each attempt ended.</param>
    /// <param name="hardlinksUnsupported">Set once linking proves unsupported, so later files copy without trying again.</param>
    /// <param name="filesLinked">Counts the files seeded as hardlinks.</param>
    /// <param name="filesCopied">Counts the files seeded as copies.</param>
    private static int SeedDirectory(
        string source,
        string destination,
        HardLinkCreator createLink,
        ref bool hardlinksUnsupported,
        ref int filesLinked,
        ref int filesCopied)
    {
        var seeded = 0;
        var createdDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var target = Path.Combine(destination, relative);
            var from = new FileInfo(file);
            var to = new FileInfo(target);
            if (to.Exists && to.Length == from.Length && to.LastWriteTimeUtc == from.LastWriteTimeUtc)
                continue;
            var directory = Path.GetDirectoryName(target) ?? throw new InvalidOperationException("seeded artifact path has no directory.");
            if (createdDirectories.Add(directory))
                Directory.CreateDirectory(directory);
            var temp = target + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            try
            {
                if (!hardlinksUnsupported && IsLinkable(file))
                {
                    var linkResult = createLink(file, temp);
                    if (linkResult == HardLinkResult.Created)
                    {
                        MoveOver(temp, target);
                        filesLinked++;
                        seeded++;
                        continue;
                    }

                    if (linkResult == HardLinkResult.Unsupported)
                        hardlinksUnsupported = true;
                }

                File.Copy(file, temp);
                File.SetLastWriteTimeUtc(temp, from.LastWriteTimeUtc);
                MoveOver(temp, target);
                filesCopied++;
                seeded++;
            }
            finally
            {
                TryDeleteTempFile(temp);
            }
        }

        return seeded;
    }

    /// <summary>True when a seeded file may be hardlinked instead of copied: an assembly or a program database, which the leaf build reads and copies but does not write in place.</summary>
    /// <param name="path">The warm output file to judge.</param>
    private static bool IsLinkable(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".pdb", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Replaces <paramref name="destination"/> with <paramref name="temp"/>, a file in the same folder. The move
    ///     replaces the directory entry, so a hardlink into warm output that is still there keeps the file it shares
    ///     untouched, and a reader never sees the destination missing. A read-only entry is cleared first, because
    ///     Windows cannot replace one otherwise.
    /// </summary>
    /// <param name="temp">The seeded file under its temporary name.</param>
    /// <param name="destination">The slot file it replaces.</param>
    private static void MoveOver(string temp, string destination)
    {
        try
        {
            File.Move(temp, destination, overwrite: true);
        }
        catch (UnauthorizedAccessException)
        {
            File.SetAttributes(destination, FileAttributes.Normal);
            File.Delete(destination);
            File.Move(temp, destination);
        }
    }

    /// <summary>Deletes a temporary seeded file when one is left; a failure to delete never fails the seed.</summary>
    /// <param name="temp">The temporary file path.</param>
    private static void TryDeleteTempFile(string temp)
    {
        try
        {
            File.Delete(temp);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    ///     Creates a hardlink at <paramref name="newLinkPath"/> to <paramref name="existingSourcePath"/> with the
    ///     operating system's own call. A cross-filesystem or unsupported answer ends linking for the whole seed;
    ///     any other failure falls back to a copy for that file only.
    /// </summary>
    /// <param name="existingSourcePath">The warm output file to link.</param>
    /// <param name="newLinkPath">The temporary slot file to create as the link.</param>
    private static HardLinkResult TryCreateHardLink(string existingSourcePath, string newLinkPath)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (Native.CreateHardLinkW(newLinkPath, existingSourcePath, 0))
                    return HardLinkResult.Created;
                var error = Marshal.GetLastPInvokeError();
                // 1: ERROR_INVALID_FUNCTION, 5: ERROR_ACCESS_DENIED, 17: ERROR_NOT_SAME_DEVICE, 50: ERROR_NOT_SUPPORTED.
                return error is 1 or 5 or 17 or 50 ? HardLinkResult.Unsupported : HardLinkResult.PerFileFallback;
            }

            if (Native.link(existingSourcePath, newLinkPath) == 0)
                return HardLinkResult.Created;
            var errno = Marshal.GetLastPInvokeError();
            // 1: EPERM, 13: EACCES, 18: EXDEV, 45/95/102: ENOTSUP/EOPNOTSUPP across Linux and macOS.
            return errno is 1 or 13 or 18 or 45 or 95 or 102 ? HardLinkResult.Unsupported : HardLinkResult.PerFileFallback;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return HardLinkResult.Unsupported;
        }
    }

    /// <summary>
    ///     Discovers the transitive <c>ProjectReference</c> projects of <paramref name="leafProject"/> and builds one
    ///     <see cref="UpstreamProject"/> per upstream reference whose warm output directory can be inferred for the
    ///     requested configuration and target framework. Returns an empty list when any reference uses dynamic MSBuild
    ///     expressions or when a target framework cannot be resolved unambiguously.
    /// </summary>
    internal static IReadOnlyList<UpstreamProject> DiscoverUpstreamProjects(
        string leafProject,
        string artifactsPath,
        IReadOnlyList<string> arguments)
    {
        if (string.IsNullOrWhiteSpace(leafProject) || string.IsNullOrWhiteSpace(artifactsPath))
            return [];
        var configuration = ConfigurationFromArguments(arguments);
        var explicitFramework = FrameworkFromArguments(arguments);
        var visited = new HashSet<string>(PathRules.FileSystemComparer);
        var queue = new Queue<string>();
        var leafFull = Path.GetFullPath(leafProject);
        visited.Add(leafFull);
        queue.Enqueue(leafFull);

        var discovered = new List<UpstreamProject>();
        while (queue.Count > 0 && discovered.Count < 256)
        {
            var current = queue.Dequeue();
            foreach (var include in ReadProjectReferences(current))
            {
                if (include.Contains('$') || include.Contains('*'))
                    return [];
                var resolved = ResolveRelativeProject(current, include);
                if (resolved is null || !visited.Add(resolved))
                    continue;
                var framework = explicitFramework ?? InferTargetFramework(resolved, configuration);
                if (framework is null)
                    return [];
                discovered.Add(UpstreamProject.Create(resolved, artifactsPath, configuration, framework));
                queue.Enqueue(resolved);
            }
        }

        return discovered;
    }

    private static IReadOnlyList<string> ReadProjectReferences(string projectPath)
    {
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var stream = File.OpenRead(projectPath);
            using var reader = XmlReader.Create(stream, settings);
            var doc = XDocument.Load(reader);
            return [.. doc.Descendants()
                .Where(element => element.Name.LocalName == "ProjectReference")
                .Select(element => element.Attribute("Include")?.Value)
                .OfType<string>()
                .Where(include => !string.IsNullOrWhiteSpace(include))
                .Select(include => include.Trim())];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException)
        {
            return [];
        }
    }

    private static string? ResolveRelativeProject(string projectPath, string include)
    {
        if (!include.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            var dir = Path.GetDirectoryName(projectPath) ?? "";
            var combined = Path.IsPathRooted(include) ? include : Path.Combine(dir, include.Replace('\\', Path.DirectorySeparatorChar));
            return Path.GetFullPath(combined);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    private static string? InferTargetFramework(string projectPath, string configuration)
    {
        try
        {
            var binConfig = Path.Combine(ProjectDirectory(projectPath), "bin", configuration);
            if (!Directory.Exists(binConfig))
                return null;
            var frameworks = Directory.EnumerateDirectories(binConfig).ToList();
            return frameworks.Count == 1 ? Path.GetFileName(frameworks[0]) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The folder holding <paramref name="projectPath"/>, full when the project path names none.</summary>
    /// <param name="projectPath">The project file whose folder is named.</param>
    private static string ProjectDirectory(string projectPath)
    {
        var directory = Path.GetDirectoryName(projectPath);
        if (!string.IsNullOrEmpty(directory))
            return directory;
        return Path.GetDirectoryName(Path.GetFullPath(projectPath)) ?? throw new InvalidOperationException("project path has no directory.");
    }

    /// <summary>The MSBuild properties <paramref name="arguments"/> set, in argument order, from every <c>-p</c> spelling.</summary>
    /// <param name="arguments">The arguments for <c>dotnet build</c>.</param>
    private static List<(string Name, string Value)> PropertiesIn(IReadOnlyList<string> arguments)
    {
        var properties = new List<(string Name, string Value)>();
        for (var i = 0; i < arguments.Count; i++)
        {
            if (!TrySplitSwitch(arguments[i], out var name, out var rest))
                continue;
            if (!name.Equals("p", StringComparison.OrdinalIgnoreCase) && !name.Equals("property", StringComparison.OrdinalIgnoreCase))
                continue;
            var values = new List<string>();
            if (rest is not null)
                values.Add(rest);
            else if (i + 1 < arguments.Count)
                values.Add(arguments[++i]);
            foreach (var item in values)
            {
                foreach (var part in item.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var equals = part.IndexOf('=');
                    if (equals > 0)
                        properties.Add((part[..equals].Trim(), part[(equals + 1)..]));
                    else if (part.Length > 0)
                        properties.Add((part.Trim(), ""));
                }
            }
        }

        return properties;
    }

    /// <summary>The targets <paramref name="arguments"/> name through <c>-t</c> or <c>--target</c>, in argument order.</summary>
    /// <param name="arguments">The arguments for <c>dotnet build</c>.</param>
    private static List<string> TargetsIn(IReadOnlyList<string> arguments)
    {
        var targets = new List<string>();
        for (var i = 0; i < arguments.Count; i++)
        {
            if (!TrySplitSwitch(arguments[i], out var name, out var rest))
                continue;
            if (!name.Equals("t", StringComparison.OrdinalIgnoreCase) && !name.Equals("target", StringComparison.OrdinalIgnoreCase))
                continue;
            string? value = rest;
            if (value is null && i + 1 < arguments.Count)
                value = arguments[++i];
            if (value is null)
                continue;
            foreach (var target in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                targets.Add(target);
        }

        return targets;
    }

    /// <summary>The first value <paramref name="arguments"/> give a switch named in <paramref name="names"/>, or null when they name none.</summary>
    /// <param name="arguments">The arguments for <c>dotnet build</c>.</param>
    /// <param name="names">The switch names without dashes, in any short or long spelling.</param>
    private static string? SwitchValue(IReadOnlyList<string> arguments, params string[] names)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            if (!TrySplitSwitch(arguments[i], out var name, out var rest))
                continue;
            if (!names.Any(candidate => candidate.Equals(name, StringComparison.OrdinalIgnoreCase)))
                continue;
            if (rest is not null)
                return rest;
            return i + 1 < arguments.Count ? arguments[i + 1] : null;
        }

        return null;
    }

    /// <summary>
    ///     Splits <paramref name="argument"/> into its switch <paramref name="name"/> and the value after its first
    ///     <c>:</c> or <c>=</c>, when it is a switch at all. A positional path is never a switch, so a path holding
    ///     a colon or an equals sign cannot be mistaken for one.
    /// </summary>
    /// <param name="argument">One argument for <c>dotnet build</c>.</param>
    /// <param name="name">The switch name without dashes, or empty when the argument is no switch.</param>
    /// <param name="rest">The value after the separator, or null when the switch carries none.</param>
    private static bool TrySplitSwitch(string argument, out string name, out string? rest)
    {
        name = "";
        rest = null;
        if (argument.Length < 2 || (argument[0] != '-' && argument[0] != '/'))
            return false;
        var trimmed = argument.TrimStart('-', '/');
        if (trimmed.Length == 0)
            return false;
        var separator = trimmed.AsSpan().IndexOfAny(':', '=');
        if (separator < 0)
        {
            name = trimmed;
            return true;
        }

        name = trimmed[..separator];
        rest = trimmed[(separator + 1)..];
        return name.Length > 0;
    }

    /// <summary>Hardlink calls for <see cref="TryCreateHardLink"/>.</summary>
    private static class Native
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, nint lpSecurityAttributes);

        [DllImport("libc", EntryPoint = "link", SetLastError = true)]
#pragma warning disable CA2101, SYSLIB1054 // UTF-8 marshalling is what libc expects.
        public static extern int link([MarshalAs(UnmanagedType.LPUTF8Str)] string oldpath, [MarshalAs(UnmanagedType.LPUTF8Str)] string newpath);
#pragma warning restore CA2101, SYSLIB1054
    }
}
