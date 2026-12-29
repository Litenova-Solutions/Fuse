using Fuse.Graph;
using Fuse.Paths;
using Fuse.Workspace.Blueprints.Projects;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
namespace Fuse.Workspace.Blueprints;

/// <summary>
///     Captures one opened Roslyn project into a <see cref="CompilationBlueprint.BlueprintProject"/>: its documents,
///     references and analyzers, its compiler settings, and its identity. A document in build output is captured
///     inline with the repository root masked, as the stored blueprint holds no path outside its source root.
/// </summary>
internal sealed class BlueprintProjectCapture
{
    internal async Task<CompilationBlueprint.BlueprintProject?> CaptureAsync(
        RepoRoot root,
        Solution solution,
        Project project,
        ProjectNode? node,
        CancellationToken cancellationToken,
        HashSet<RepoPath>? extractionPaths = null)
    {
        if (project.FilePath is null)
            return null;
        var projectDir = Path.GetDirectoryName(project.FilePath) ?? root.Path;

        var compile = await CaptureDocumentsAsync(root, projectDir, project.Documents, cancellationToken).ConfigureAwait(false);

        var additional = await CaptureDocumentsAsync(root, projectDir, project.AdditionalDocuments, cancellationToken).ConfigureAwait(false);

        var analyzerConfigs = await CaptureDocumentsAsync(root, projectDir, project.AnalyzerConfigDocuments, cancellationToken).ConfigureAwait(false);

        var referencePaths = new List<string>();
        foreach (var reference in project.MetadataReferences)
        {
            if (reference is PortableExecutableReference pe && !string.IsNullOrEmpty(pe.FilePath))
                referencePaths.Add(CompilationBlueprint.StorePath(root, pe.FilePath));
        }

        var analyzers = new List<string>();
        foreach (var reference in project.AnalyzerReferences)
        {
            if (reference is AnalyzerFileReference file && !string.IsNullOrEmpty(file.FullPath))
                analyzers.Add(CompilationBlueprint.StorePath(root, file.FullPath));
        }

        var projectRefs = new List<CompilationBlueprint.BlueprintProjectReference>();
        foreach (var pr in project.ProjectReferences)
        {
            if (solution.GetProject(pr.ProjectId) is { FilePath: not null } target)
            {
                projectRefs.Add(new CompilationBlueprint.BlueprintProjectReference(
                    CompilationBlueprint.StorePath(root, target.FilePath),
                    target.Name,
                    [.. pr.Aliases],
                    pr.EmbedInteropTypes));
            }
        }

        // A parallel extraction opens disjoint shares in disjoint workspaces, so a reference whose target
        // another workspace opened is absent from this solution: the graph names it, and the target is part
        // of this extraction, so the captured reference is restored from the graph (aliases and interop
        // embedding default, as an unopened target has none recorded here).
        if (node is not null && extractionPaths is not null)
        {
            var capturedReferences = new HashSet<string>(projectRefs.Select(reference => reference.TargetProjectPath), StringComparer.Ordinal);
            foreach (var reference in node.References)
            {
                var stored = CompilationBlueprint.StorePath(root, reference.Absolute);
                if (extractionPaths.Contains(reference) && capturedReferences.Add(stored))
                    projectRefs.Add(new CompilationBlueprint.BlueprintProjectReference(stored, Path.GetFileNameWithoutExtension(reference.Absolute), [], false));
            }
        }

        var csharpOptions = project.CompilationOptions as CSharpCompilationOptions;
        var csharpParse = project.ParseOptions as CSharpParseOptions;
        var specific = csharpOptions is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : csharpOptions.SpecificDiagnosticOptions.ToDictionary(kv => kv.Key, kv => kv.Value.ToString(), StringComparer.Ordinal);
        var features = csharpParse is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : csharpParse.Features.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

        string? cryptoKeyFile = null;
        if (!string.IsNullOrEmpty(csharpOptions?.CryptoKeyFile))
        {
            // MSBuild spells the key against the project directory without normalizing (eng\..\key.snk), so it is
            // resolved first; the stored spelling then matches what the load resolves it to.
            cryptoKeyFile = CompilationBlueprint.StorePath(root, Path.GetFullPath(Path.Combine(projectDir, csharpOptions.CryptoKeyFile)));
        }

        string? tfm = null;
        if (project.AnalyzerOptions.AnalyzerConfigOptionsProvider.GlobalOptions.TryGetValue("build_property.TargetFramework", out var buildTfm) && !string.IsNullOrWhiteSpace(buildTfm))
            tfm = buildTfm;
        else
            tfm = InferTargetFrameworkFromName(project.Name);
        if (string.IsNullOrWhiteSpace(tfm) && node?.TargetFrameworks is [var singleTfm])
            tfm = singleTfm;

        string? cryptoPublicKey = null;
        if (csharpOptions is not null && !csharpOptions.CryptoPublicKey.IsDefault)
            cryptoPublicKey = Convert.ToHexString(csharpOptions.CryptoPublicKey.AsSpan());

        var identity = new ProjectIdentity(
            CompilationBlueprint.StorePath(root, project.FilePath),
            project.Name,
            project.AssemblyName,
            tfm,
            node?.IsTest ?? false,
            node?.Framework ?? TestFramework.Unknown);
        var settings = new CompilerSettings(
            csharpParse is null ? [] : [.. csharpParse.PreprocessorSymbolNames],
            (csharpParse?.LanguageVersion ?? LanguageVersion.Default).ToString(),
            (csharpOptions?.OutputKind ?? OutputKind.DynamicallyLinkedLibrary).ToString(),
            (csharpOptions?.NullableContextOptions ?? NullableContextOptions.Disable).ToString(),
            csharpOptions?.AllowUnsafe ?? false,
            specific,
            (csharpOptions?.GeneralDiagnosticOption ?? ReportDiagnostic.Default).ToString(),
            csharpOptions?.WarningLevel ?? 4,
            csharpOptions?.CheckOverflow ?? false,
            csharpOptions?.Deterministic ?? true,
            (csharpOptions?.Platform ?? Platform.AnyCpu).ToString(),
            (csharpOptions?.OptimizationLevel ?? OptimizationLevel.Debug).ToString(),
            (csharpOptions?.MetadataImportOptions ?? MetadataImportOptions.Public).ToString(),
            (csharpParse?.DocumentationMode ?? DocumentationMode.Parse).ToString(),
            features,
            csharpOptions is null ? [] : [.. csharpOptions.Usings],
            csharpOptions?.ModuleName,
            csharpOptions?.MainTypeName,
            csharpOptions?.ScriptClassName,
            csharpOptions?.CryptoKeyContainer,
            csharpOptions?.DelaySign,
            cryptoPublicKey,
            csharpOptions?.StrongNameProvider?.GetType().FullName);
        var paths = new ProjectPaths(
            compile,
            referencePaths,
            analyzers,
            additional,
            analyzerConfigs,
            string.IsNullOrEmpty(project.OutputFilePath) ? null : CompilationBlueprint.StorePath(root, project.OutputFilePath),
            string.IsNullOrEmpty(project.OutputRefFilePath) ? null : CompilationBlueprint.StorePath(root, project.OutputRefFilePath),
            cryptoKeyFile);
        return new CompilationBlueprint.BlueprintProject(identity, settings, paths, new ProjectReferences(projectRefs));
    }

    private static async Task<List<CompilationBlueprint.BlueprintDocument>> CaptureDocumentsAsync(
        RepoRoot root,
        string projectDir,
        IEnumerable<TextDocument> documents,
        CancellationToken cancellationToken)
    {
        var captured = new List<CompilationBlueprint.BlueprintDocument>();
        foreach (var doc in documents)
        {
            if (string.IsNullOrEmpty(doc.FilePath))
                continue;
            string? inline = null;
            if (PathRules.IsBuildOutput(projectDir, doc.FilePath))
            {
                var text = await doc.GetTextAsync(cancellationToken).ConfigureAwait(false);
                inline = CompilationBlueprint.MaskRootText(root, text.ToString());
            }

            captured.Add(new CompilationBlueprint.BlueprintDocument(
                CompilationBlueprint.StorePath(root, doc.FilePath),
                [.. doc.Folders],
                inline));
        }

        return captured;
    }

    internal string? InferTargetFrameworkFromName(string projectName)
    {
        var open = projectName.LastIndexOf('(');
        var close = projectName.LastIndexOf(')');
        if (open > 0 && close > open + 1 && close == projectName.Length - 1)
            return projectName[(open + 1)..close].Trim();
        return null;
    }
}
