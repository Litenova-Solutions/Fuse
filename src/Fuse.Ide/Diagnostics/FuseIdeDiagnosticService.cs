using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using Fuse.Check.Diagnostics;
using Fuse.Check.Model;
using Fuse.Ide.Support;
using Fuse.Paths;
using Fuse.Protocol.Lsp;
using Fuse.Workspace.Generations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
namespace Fuse.Ide.Diagnostics;

/// <summary>
///     Computes full Roslyn compiler and project analyzer diagnostics for an open document,
///     comparing against the HEAD baseline so diagnostics introduced since HEAD are tagged with <c>[introduced]</c>.
/// </summary>
internal sealed class FuseIdeDiagnosticService
{
    private static readonly TimeSpan InteractiveAnalyzerBudget = TimeSpan.FromMilliseconds(1500);

    private readonly IntroducedErrors _introduced;
    private readonly LspRangeMapper _rangeMapper;
    private readonly ConditionalWeakTable<Compilation, CompilationWithAnalyzers> _analyzerCache = new();

    public FuseIdeDiagnosticService(IntroducedErrors introduced, LspRangeMapper rangeMapper)
    {
        ArgumentNullException.ThrowIfNull(introduced);
        ArgumentNullException.ThrowIfNull(rangeMapper);
        _introduced = introduced;
        _rangeMapper = rangeMapper;
    }

    internal async Task<IReadOnlyList<LspDiagnosticItem>> GetDiagnosticsAsync(
        Generation generation,
        Document document,
        RepoPath? path,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(generation);
        ArgumentNullException.ThrowIfNull(document);

        var tree = await document.GetSyntaxTreeAsync(cancellationToken).ConfigureAwait(false);
        var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (tree is null || model is null)
            return [];

        var allDiagnostics = new List<(Diagnostic Diagnostic, string Source)>();
        foreach (var diag in model.GetDiagnostics(cancellationToken: cancellationToken))
        {
            if (IsReportable(diag))
                allDiagnostics.Add((diag, "fuse-roslyn"));
        }

        // Run project analyzers on this single open document so reviewers see style/quality analyzer feedback too.
        // Cache CompilationWithAnalyzers per Compilation instance and bound execution so slow third-party
        // analyzers (for example projects with thousands of AdditionalFiles) never stall editor opens.
        var analyzers = CollectAnalyzers(document.Project);
        if (!analyzers.IsDefaultOrEmpty)
        {
            var compilation = await document.Project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
            if (compilation is not null)
            {
                using var analyzerBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                analyzerBudget.CancelAfter(InteractiveAnalyzerBudget);
                try
                {
                    var withAnalyzers = _analyzerCache.GetValue(
                        compilation,
                        comp => comp.WithAnalyzers(
                            analyzers,
                            new CompilationWithAnalyzersOptions(
                                document.Project.AnalyzerOptions,
                                onAnalyzerException: null,
                                concurrentAnalysis: true,
                                logAnalyzerExecutionTime: false)));
                    var semanticAnalyzerDiags = await withAnalyzers.GetAnalyzerSemanticDiagnosticsAsync(model, filterSpan: null, analyzerBudget.Token).ConfigureAwait(false);
                    var syntaxAnalyzerDiags = await withAnalyzers.GetAnalyzerSyntaxDiagnosticsAsync(tree, analyzerBudget.Token).ConfigureAwait(false);
                    foreach (var diag in semanticAnalyzerDiags.Concat(syntaxAnalyzerDiags))
                    {
                        if (IsReportable(diag))
                            allDiagnostics.Add((diag, "fuse-analyzer"));
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Analyzer budget expired; return compiler diagnostics without stalling interactive sync.
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // Never drop compiler diagnostics if a third-party analyzer throws.
                }
            }
        }

        // Only query the HEAD baseline when the file actually has compiler/analyzer errors to classify;
        // clean files skip baseline compilation completely.
        var hasErrors = allDiagnostics.Any(static item => item.Diagnostic.Severity == DiagnosticSeverity.Error);
        Dictionary<(string Code, string Message), int>? baselineCounts = null;
        if (hasErrors && path is { } repoPath && !string.IsNullOrEmpty(generation.Head))
        {
            try
            {
                var (baselineErrors, _) = await _introduced.GetFileBaselineAsync(
                    generation.SourceBaseline,
                    generation.BaselineGeneration,
                    repoPath,
                    cancellationToken).ConfigureAwait(false);
                baselineCounts = CountBaseline(baselineErrors);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                baselineCounts = null;
            }
        }

        var result = new List<LspDiagnosticItem>(allDiagnostics.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (diag, source) in allDiagnostics)
        {
            var span = diag.Location.IsInSource ? diag.Location.GetLineSpan() : default;
            var range = _rangeMapper.FromFileLinePositionSpan(span);
            var rawMessage = diag.GetMessage(CultureInfo.InvariantCulture);
            var dedupeKey = string.Create(
                CultureInfo.InvariantCulture,
                $"{diag.Id}|{range.StartLine}:{range.StartCharacter}-{range.EndLine}:{range.EndCharacter}|{rawMessage}");
            if (!seen.Add(dedupeKey))
                continue;

            var isIntroduced = IsIntroducedSinceHead(diag, rawMessage, baselineCounts);
            var message = isIntroduced ? "[introduced] " + rawMessage : rawMessage;
            result.Add(new LspDiagnosticItem
            {
                Code = diag.Id,
                Message = message,
                Severity = MapSeverity(diag.Severity),
                Source = source,
                IsIntroducedSinceHead = isIntroduced,
                Range = range,
            });
        }

        result.Sort(static (left, right) =>
        {
            var lineCmp = left.Range.StartLine.CompareTo(right.Range.StartLine);
            if (lineCmp != 0)
                return lineCmp;
            var charCmp = left.Range.StartCharacter.CompareTo(right.Range.StartCharacter);
            return charCmp != 0 ? charCmp : string.Compare(left.Code, right.Code, StringComparison.Ordinal);
        });
        return result;
    }

    private static bool IsReportable(Diagnostic diagnostic) =>
        !diagnostic.IsSuppressed
        && diagnostic.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning or DiagnosticSeverity.Info;

    private static int MapSeverity(DiagnosticSeverity severity) => severity switch
    {
        DiagnosticSeverity.Error => 1,
        DiagnosticSeverity.Warning => 2,
        DiagnosticSeverity.Info => 3,
        _ => 4,
    };

    private static ImmutableArray<DiagnosticAnalyzer> CollectAnalyzers(Project project)
    {
        if (project.AnalyzerReferences.Count == 0)
            return ImmutableArray<DiagnosticAnalyzer>.Empty;
        var builder = ImmutableArray.CreateBuilder<DiagnosticAnalyzer>();
        foreach (var reference in project.AnalyzerReferences)
            builder.AddRange(reference.GetAnalyzers(project.Language));
        return builder.ToImmutable();
    }

    private static Dictionary<(string Code, string Message), int> CountBaseline(IReadOnlyList<CompilerError> baselineErrors)
    {
        var counts = new Dictionary<(string Code, string Message), int>();
        foreach (var error in baselineErrors)
        {
            var key = (error.Id, error.Message);
            counts[key] = counts.TryGetValue(key, out var existing) ? existing + 1 : 1;
        }

        return counts;
    }

    private static bool IsIntroducedSinceHead(
        Diagnostic diagnostic,
        string rawMessage,
        Dictionary<(string Code, string Message), int>? baselineCounts)
    {
        if (diagnostic.Severity != DiagnosticSeverity.Error || baselineCounts is null)
            return false;

        var key = (diagnostic.Id, rawMessage);
        if (baselineCounts.TryGetValue(key, out var remaining) && remaining > 0)
        {
            baselineCounts[key] = remaining - 1;
            return false;
        }

        return true;
    }
}
