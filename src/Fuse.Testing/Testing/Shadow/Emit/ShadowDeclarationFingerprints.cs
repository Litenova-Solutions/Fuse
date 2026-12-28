using System.Security.Cryptography;
using System.Text;
using Fuse.Changes;
using Fuse.Workspace.Generations;
using Microsoft.CodeAnalysis;
namespace Fuse.Testing.Shadow;

/// <summary>Compares and records the declaration fingerprints kept dependents were emitted against.</summary>
internal sealed class ShadowDeclarationFingerprints
{
    private readonly RepoWorkspace _workspace;
    private readonly Solution? _baseline;
    private readonly ShadowEmitCaches _shared;

    /// <param name="workspace">The repository projects, for the baseline fallback.</param>
    /// <param name="baseline">The generation baseline declarations compare against, or null for the workspace baseline.</param>
    /// <param name="shared">The shared emitted-image and fingerprint state.</param>
    public ShadowDeclarationFingerprints(RepoWorkspace workspace, Solution? baseline, ShadowEmitCaches shared)
    {
        _workspace = workspace;
        _baseline = baseline;
        _shared = shared;
    }

    /// <summary>
    ///     True when <paramref name="project"/> declares anything HEAD does not: a declaration added, removed or changed,
    ///     or a parameter list that reads differently, whose names and defaults callers can name or inline although the
    ///     surface leaves them out. Anything undecidable counts as a change, so the project's dependents are emitted again.
    /// </summary>
    /// <param name="project">A project of the generation the plan pinned.</param>
    /// <param name="cancellationToken">Cancels reading file contents.</param>
    internal async Task<bool> DeclaresChangeAsync(Project project, CancellationToken cancellationToken)
    {
        try
        {
            var baseline = _baseline ?? _workspace.Baseline;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var document in project.Documents)
            {
                if (document.FilePath is null)
                    return true;
                seen.Add(document.FilePath);
                if (await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is not { } current)
                    return true;
                var before = baseline.GetDocument(document.Id)
                    ?? baseline.GetDocumentIdsWithFilePath(document.FilePath).Select(baseline.GetDocument).FirstOrDefault(d => d is not null && d.Project.Id == document.Project.Id);
                if (before is null || await before.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is not { } head)
                    return true;
                var beforeDeclarations = FileDeclarations.Of(head);
                var currentDeclarations = FileDeclarations.Of(current);
                if (SurfaceDiff.Compare(beforeDeclarations, currentDeclarations).Changes.Count > 0)
                    return true;
                if (ParameterListsDiffer(beforeDeclarations, currentDeclarations))
                    return true;
            }

            if (baseline.GetProject(project.Id) is not { } baselineProject)
                return true;
            foreach (var document in baselineProject.Documents)
            {
                if (document.FilePath is not null && !seen.Contains(document.FilePath))
                    return true;
            }

            return false;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return true;
        }
    }

    /// <summary>True when a method-like declaration both versions declare has a parameter list that reads differently.</summary>
    private static bool ParameterListsDiffer(FileDeclarations before, FileDeclarations after)
    {
        foreach (var declaration in after.All)
        {
            if (before.Find(declaration.Key) is not { } previous)
                continue;
            if (!string.Equals(FileDeclarations.FlatParameters(previous.Node), FileDeclarations.FlatParameters(declaration.Node), StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>
    ///     True when every project in <paramref name="dependedOn"/> declares the same as when
    ///     <paramref name="dependent"/>'s image was written. A missing record, or a fingerprint that cannot be read,
    ///     means the image is written again.
    /// </summary>
    internal async Task<bool> FingerprintsMatchAsync(Project dependent, IReadOnlyList<ProjectId> dependedOn, Solution solution, Dictionary<ProjectId, string?> current, CancellationToken cancellationToken)
    {
        if (!_shared.Fingerprints.TryGetValue(dependent.Id, out var recorded))
            return false;
        foreach (var id in dependedOn)
        {
            if (!current.TryGetValue(id, out var fingerprint))
            {
                fingerprint = solution.GetProject(id) is { } referenced ? await FingerprintAsync(referenced, cancellationToken).ConfigureAwait(false) : null;
                current[id] = fingerprint;
            }

            if (fingerprint is null || !recorded.TryGetValue(id, out var written) || written != fingerprint)
                return false;
        }

        return true;
    }

    /// <summary>Records the declaration fingerprint of each project <paramref name="project"/> references, as it is now.</summary>
    internal async Task RecordFingerprintsAsync(Project project, Solution solution, CancellationToken cancellationToken)
    {
        var recorded = new Dictionary<ProjectId, string>();
        foreach (var reference in project.ProjectReferences)
        {
            if (solution.GetProject(reference.ProjectId) is { } referenced
                && await FingerprintAsync(referenced, cancellationToken).ConfigureAwait(false) is { } fingerprint)
                recorded[reference.ProjectId] = fingerprint;
        }

        lock (_shared.FingerprintGate)
        {
            _shared.Fingerprints[project.Id] = recorded;
            _shared.FingerprintOrder.Remove(project.Id);
            _shared.FingerprintOrder.Add(project.Id);
            while (_shared.Fingerprints.Count > ShadowEmitter.MaxFingerprintEntries && _shared.FingerprintOrder.Count > 0)
            {
                var oldest = _shared.FingerprintOrder[0];
                _shared.FingerprintOrder.RemoveAt(0);
                _shared.Fingerprints.TryRemove(oldest, out _);
            }
        }
    }

    /// <summary>
    ///     The declarations <paramref name="project"/> holds now: every declaration's identity, surface and parameter
    ///     lists, over every document in path order, hashed. A default value or a constant is part of it, because callers
    ///     inline them. Null when the declarations cannot be read, which the caller treats as changed.
    /// </summary>
    private static async Task<string?> FingerprintAsync(Project project, CancellationToken cancellationToken)
    {
        try
        {
            var builder = new StringBuilder();
            foreach (var document in project.Documents.OrderBy(d => d.FilePath, StringComparer.OrdinalIgnoreCase))
            {
                if (document.FilePath is null)
                    return null;
                if (await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is not { } root)
                    return null;
                foreach (var declaration in FileDeclarations.Of(root).All)
                {
                    builder.Append(declaration.Key).Append('\n');
                    builder.Append(declaration.Surface ?? "<none>").Append('\n');
                    foreach (var part in declaration.Parts)
                        builder.Append(FileDeclarations.FlatParameters(part)).Append('\n');
                }

                builder.Append('\0');
            }

            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
    }
}
