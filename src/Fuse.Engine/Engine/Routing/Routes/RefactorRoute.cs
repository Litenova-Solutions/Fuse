using System.Diagnostics;
using Fuse.Check.Diagnostics;
using Fuse.Check.Sessions;
using Fuse.Engine.Server;
using Fuse.Failures;
using Fuse.Languages;
using Fuse.Navigation.Model;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Navigation;
using Fuse.Protocol.Refactor;
using Fuse.Protocol.Requests;
using Fuse.Refactor.AutoFix;
using Fuse.Refactor.Model;
using Fuse.Refactor.Planning;
using Fuse.Refactor.Transforms;
using Fuse.Telemetry;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Indexing;
namespace Fuse.Engine.Routing;

/// <summary>
/// Answers semantic C# refactoring plan requests: maps the wire <see cref="RefactorOpSpec"/> into domain
/// <see cref="RefactorCommand"/> values, delegates to <see cref="RefactorPlanner"/> without writing disk, and
/// converts the verified <see cref="RefactorResult"/> back to <see cref="RefactorPlanReport"/>.
/// </summary>
internal sealed class RefactorRoute
{
    private readonly RepoRoot _root;
    private readonly RefactorPlanner _planner;
    private readonly AutoFixPlanner _autoFixPlanner;
    private readonly Func<int>? _innerParallelism;

    internal RefactorRoute(
        RepoWorkspace workspace,
        RepoRoot root,
        SessionEdits sessions,
        SurfaceGuardStore guards,
        SyntaxTokenIndex? tokenIndex = null,
        IntroducedErrors? introduced = null,
        Func<int>? innerParallelism = null,
        IFrontendBackend? frontend = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(guards);
        _root = root;
        _innerParallelism = innerParallelism;
        IReadOnlyList<RefactorGuardViolation> GuardCheck(
            IReadOnlyList<RepoPath> changedFiles,
            IReadOnlyDictionary<RepoPath, IReadOnlyList<string>> changedDeclarations) =>
            [.. guards.Violations(changedFiles, changedDeclarations)
                .Select(v => new RefactorGuardViolation(
                    v.GuardName ?? string.Empty,
                    v.ViolatedPattern ?? string.Empty,
                    v.Declaration ?? string.Empty))];
        _planner = new RefactorPlanner(workspace, root, sessions, GuardCheck, tokenIndex, introduced, _innerParallelism);
        _autoFixPlanner = new AutoFixPlanner(workspace, root, sessions, GuardCheck, tokenIndex, introduced, frontend);
    }

    /// <summary>
    /// Answers a <see cref="EngineRequest.PlanRefactor"/> request with a verified <see cref="EngineResponse.RefactorPlanned"/>
    /// report, or an <see cref="EngineResponse.Unanswered"/> refusal when a path or symbol cannot be resolved.
    /// </summary>
    internal async Task<EngineResponse> PlanAsync(EngineRequest.PlanRefactor request, PhaseTimes phases, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(phases);
        RefactorCommand command;
        try
        {
            command = ToCommand(request.Spec.Operation);
        }
        catch (FuseException e)
        {
            return ResponseMapper.Unanswered(e);
        }

        var planning = phases.Start();
        var result = await _planner.PlanAsync(command, request.Spec.Session, request.Spec.IncludeDiff, cancellationToken).ConfigureAwait(false);
        phases.Add(Phase.BindTargets, planning);
        return new EngineResponse.RefactorPlanned(ToReport(result));
    }

    /// <summary>
    /// Answers a <see cref="EngineRequest.PlanAutoFix"/> request with a verified <see cref="EngineResponse.RefactorPlanned"/>
    /// report, or an <see cref="EngineResponse.Unanswered"/> refusal when a named path is invalid.
    /// </summary>
    internal async Task<EngineResponse> PlanAutoFixAsync(EngineRequest.PlanAutoFix request, PhaseTimes phases, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(phases);
        List<RepoPath> paths;
        try
        {
            paths = ToPaths(request.Spec.Paths);
        }
        catch (FuseException e)
        {
            return ResponseMapper.Unanswered(e);
        }

        var planning = phases.Start();
        var result = await _autoFixPlanner.PlanAsync(request.Spec.Session, paths, request.Spec.IncludeDiff, cancellationToken).ConfigureAwait(false);
        phases.Add(Phase.BindTargets, planning);
        return new EngineResponse.RefactorPlanned(ToReport(result));
    }

    /// <summary>Converts one wire refactoring spec into its validated domain command.</summary>
    private RefactorCommand ToCommand(RefactorOpSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return spec switch
        {
            RefactorOpSpec.Rename rename => new RefactorCommand.Rename(
                ToTarget(rename.Target),
                rename.NewName,
                rename.KeepFileName,
                rename.RenameOverloads,
                rename.RenameInComments),
            RefactorOpSpec.Move move => new RefactorCommand.Move(
                ToPaths(move.Sources),
                ToPath(move.Destination),
                move.UpdateNamespace),
            RefactorOpSpec.AdjustNamespaces adjust => new RefactorCommand.AdjustNamespaces(ToPaths(adjust.Paths)),
            RefactorOpSpec.FixUsings fix => new RefactorCommand.FixUsings(ToPaths(fix.Paths)),
            RefactorOpSpec.Batch batch => ToBatchCommand(batch),
            _ => throw new UnreachableException($"unsupported refactor operation {spec.GetType().Name}"),
        };
    }

    /// <summary>Converts a batch spec while enforcing the operation count bound up front.</summary>
    private RefactorCommand.Batch ToBatchCommand(RefactorOpSpec.Batch batch)
    {
        if (batch.Operations.Length > BatchTransform.MaxOperations)
        {
            throw new FuseException(
                ErrorCode.InvalidPath,
                $"Batch contains {batch.Operations.Length} operations, exceeding the limit of {BatchTransform.MaxOperations}. Split the batch into smaller chunks.");
        }

        var commands = new List<RefactorCommand>(batch.Operations.Length);
        foreach (var child in batch.Operations)
            commands.Add(ToCommand(child));
        return new RefactorCommand.Batch(commands);
    }

    /// <summary>Converts a wire symbol target into a canonical domain navigation target.</summary>
    private NavigationTarget ToTarget(SymbolTargetSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return spec switch
        {
            SymbolTargetSpec.AtLocation at => new NavigationTarget.AtLocation(ToPath(at.Path), at.Line, at.Column),
            SymbolTargetSpec.BySymbol by => new NavigationTarget.BySymbol(by.QualifiedName),
            SymbolTargetSpec.ByFile by => new NavigationTarget.ByFile(ToPath(by.Path)),
            _ => throw new UnreachableException($"unsupported symbol target {spec.GetType().Name}"),
        };
    }

    /// <summary>Converts an array of path strings into validated repository paths.</summary>
    private List<RepoPath> ToPaths(string[] paths)
    {
        var result = new List<RepoPath>(paths.Length);
        foreach (var path in paths)
            result.Add(ToPath(path));
        return result;
    }

    /// <summary>Converts one path string into a canonical repository path, throwing <see cref="ErrorCode.InvalidPath"/> on bad input.</summary>
    private RepoPath ToPath(string named)
    {
        try
        {
            return _root.PathOfNamed(named);
        }
        catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
        {
            throw new FuseException(
                ErrorCode.InvalidPath,
                string.IsNullOrWhiteSpace(named) ? ErrorMessages.EmptyPath : ErrorMessages.InvalidPath(named));
        }
    }

    /// <summary>Maps a domain <see cref="RefactorResult"/> onto the wire <see cref="RefactorPlanReport"/>.</summary>
    private static RefactorPlanReport ToReport(RefactorResult result) => new(
        result.IsClean,
        result.Summary,
        [.. result.Moves.Select(m => new PlannedMove(m.Source.Relative, m.Target.Relative, m.BaseSha256))],
        [.. result.Edits.Select(e => new PlannedEdit(
            e.Path.Relative,
            e.BaseSha256,
            [.. e.Edits.Select(s => new TextSpanEdit(s.Start, s.Length, s.NewText))]))],
        [.. result.Deletes.Select(d => d.Relative)],
        [.. result.Conflicts.Select(c => new ReportedRefactorConflict(c.Kind.ToString(), c.Path.Relative, c.Message))],
        [.. result.IntroducedErrors.Select(ResponseMapper.ToReportedError)],
        [.. result.OtherFileMentions],
        result.UnifiedDiff,
        result.ElapsedMs);
}
