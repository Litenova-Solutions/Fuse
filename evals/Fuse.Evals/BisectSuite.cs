using System.Globalization;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Evals;

/// <summary>
///     What delta bisect costs and whether it is right: eight candidate patches, seven clean body edits and one
///     planted compile error at a recorded index, judged together with <c>fuse judge --combine --bisect</c> in
///     three rounds, plus one all-clean combine control. Each round records its wall time and whether the bisect
///     report names exactly the planted candidate as failing and every clean candidate as the green subset, with
///     no candidate left unclassified. The candidates are patches judged in memory; the tree is restored after
///     every patch is drawn.
/// </summary>
internal static class BisectSuite
{
    private const int Candidates = 8;
    private const int BadIndex = 5;
    private const int Rounds = 3;

    /// <summary>Measures the bisect rounds on <paramref name="repo"/> and returns the result file's content.</summary>
    public static async Task<object> RunAsync(EvalRepo repo, SolutionInfo solution)
    {
        if (!await repo.IsCleanAsync())
            throw new InvalidOperationException($"{repo.Root} has uncommitted changes; the suite needs a clean tree");
        var build = await repo.BuildAsync();
        if (build.ExitCode != 0)
            throw new InvalidOperationException($"HEAD does not build: {string.Join("; ", build.Errors.Take(3))}");

        var targets = Targets(solution);
        if (targets.Count == 0)
            throw new InvalidOperationException($"the bisect suite needs a file with a method body; found none in {solution.Root}");
        var tracked = targets.Select(t => t.File).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var originals = tracked.ToDictionary(f => f, File.ReadAllBytes, StringComparer.OrdinalIgnoreCase);
        var texts = tracked.ToDictionary(f => f, f => File.ReadAllText(f), StringComparer.OrdinalIgnoreCase);
        var patchDir = Path.Combine(Path.GetTempPath(), $"fuse-eval-bisect-{Guid.NewGuid():N}");
        Directory.CreateDirectory(patchDir);
        var failures = new List<string>();
        var rounds = new List<BisectRound>();
        try
        {
            var patches = new List<string>();
            for (var i = 0; i < Candidates; i++)
            {
                var target = targets[i % targets.Count];
                var text = i == BadIndex
                    ? SwarmSuite.InjectStatement(texts[target.File], "((object)0).ToStrin();", target.MethodIndex)
                    : SwarmSuite.InjectStatement(texts[target.File], $"_ = {100 + i};", target.MethodIndex);
                patches.Add(await SwarmSuite.WritePatchAsync(
                    repo, target.File, text, originals[target.File], Path.Combine(patchDir, $"cand-{i}.patch")));
            }

            var goodOnly = patches.Where((_, i) => i != BadIndex).ToArray();
            List<string> controlArgs = ["judge", "--combine", .. goodOnly, "--json"];
            var control = await repo.FuseTimedAsync([.. controlArgs]);
            var controlClean = JudgeReport(control.Output).Clean;
            if (!controlClean)
                failures.Add("the all-clean combine control did not return a clean JSON verdict");

            for (var round = 0; round < Rounds; round++)
            {
                List<string> runArgs = ["judge", "--combine", "--bisect", .. patches, "--json"];
                var run = await repo.FuseTimedAsync([.. runArgs]);
                var report = JudgeReport(run.Output);
                var failing = CandidateIndexes(report.Failing);
                var green = CandidateIndexes(report.GreenSubset);
                var correct = failing.SetEquals([BadIndex])
                    && green.SetEquals(Enumerable.Range(0, Candidates).Where(i => i != BadIndex))
                    && report.Unclassified.Count == 0;
                if (!correct)
                {
                    failures.Add(
                        $"round {round + 1}: failing [{string.Join(",", failing.Order())}] green [{string.Join(",", green.Order())}] unclassified [{string.Join(",", report.Unclassified)}], want failing [{BadIndex}] and every other candidate green");
                }

                rounds.Add(new BisectRound(run.Milliseconds, correct, report.Evaluations, [.. failing.Order()], [.. green.Order()]));
                Console.WriteLine($"[bisect] round {round + 1} in {run.Milliseconds:0} ms: failing [{string.Join(",", failing.Order())}], green {green.Count} of {Candidates - 1}, correct {correct}");
            }
        }
        finally
        {
            foreach (var (file, bytes) in originals)
                await File.WriteAllBytesAsync(file, bytes);
            try
            {
                Directory.Delete(patchDir, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        var treeClean = await repo.IsCleanAsync();
        if (!treeClean)
            failures.Add("the tree is not clean after the suite");
        var times = LatencyStats.Of([.. rounds.Select(r => r.WallMs)]);
        Console.WriteLine($"[bisect] {Candidates} candidates with candidate {BadIndex} planted bad: wall P50 {times.P50:0} ms; gate {(failures.Count == 0 ? "passed" : "failed: " + string.Join("; ", failures))}");
        return new BisectResult(
            "bisect", repo.Name, await repo.HeadAsync(), await repo.VersionAsync(), Candidates, BadIndex,
            times, rounds, treeClean, failures.Count == 0, failures);
    }

    /// <summary>One timed <c>fuse judge --combine --bisect</c> round: its wall time, whether the report was exact, how many candidates its verdicts cover, and the failing and green candidate indexes it named.</summary>
    internal sealed record BisectRound(double WallMs, bool Correct, int Evaluations, IReadOnlyList<int> Failing, IReadOnlyList<int> GreenSubset);

    /// <summary>The bisect result file's content: the planted shape, every round, the wall time statistics, and the gate verdict.</summary>
    internal sealed record BisectResult(
        string Suite, string Repo, string Commit, string FuseBuild, int Candidates, int BadIndex,
        LatencyStats Wall, IReadOnlyList<BisectRound> Rounds, bool TreeCleanAfter, bool GatePassed, IReadOnlyList<string> GateFailures);

    /// <summary>The parts of one judge report this suite reads.</summary>
    private sealed record Report(bool Clean, List<string> Failing, List<string> GreenSubset, List<int> Unclassified, int Evaluations);

    /// <summary>The judge report in <paramref name="output"/>, or an empty one when the answer is not a judge report.</summary>
    private static Report JudgeReport(string output)
    {
        try
        {
            using var document = JsonDocument.Parse(output.Trim());
            var root = document.RootElement;
            var clean = (root.TryGetProperty("clean", out var cleanProp) || root.TryGetProperty("Clean", out cleanProp))
                && cleanProp.ValueKind == JsonValueKind.True;
            var failing = new List<string>();
            var green = new List<string>();
            if ((root.TryGetProperty("bisect", out var bisect) || root.TryGetProperty("Bisect", out bisect))
                && bisect.ValueKind == JsonValueKind.Object)
            {
                failing = Strings(bisect, "failingCandidates", "FailingCandidates");
                green = Strings(bisect, "greenSubset", "GreenSubset");
            }

            var unclassified = Strings(root, "unclassifiedCandidates", "UnclassifiedCandidates")
                .Select(CandidateIndex).Where(i => i >= 0).ToList();
            var evaluations = 0;
            if ((root.TryGetProperty("verdicts", out var verdicts) || root.TryGetProperty("Verdicts", out verdicts))
                && verdicts.ValueKind == JsonValueKind.Array)
            {
                evaluations = verdicts.GetArrayLength();
            }

            return new Report(clean, failing, green, unclassified, evaluations);
        }
        catch (JsonException)
        {
            return new Report(false, [], [], [], 0);
        }
    }

    /// <summary>The string array named <paramref name="camel"/> or <paramref name="pascal"/> under <paramref name="parent"/>, empty when absent.</summary>
    private static List<string> Strings(JsonElement parent, string camel, string pascal) =>
        (parent.TryGetProperty(camel, out var value) || parent.TryGetProperty(pascal, out value)) && value.ValueKind == JsonValueKind.Array
            ? [.. value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString() ?? "")]
            : [];

    /// <summary>The candidate index a judge name carries (<c>cand-&lt;n&gt;</c>), or -1 when it carries none. Names may be patch paths, so the index is read out of the name.</summary>
    private static int CandidateIndex(string name)
    {
        var at = name.IndexOf("cand-", StringComparison.OrdinalIgnoreCase);
        if (at < 0)
            return -1;
        var digits = name[(at + 5)..].TakeWhile(char.IsDigit).ToArray();
        return digits.Length > 0 && int.TryParse(new string(digits), NumberStyles.None, CultureInfo.InvariantCulture, out var index) ? index : -1;
    }

    /// <summary>The candidate indexes <paramref name="names"/> carry.</summary>
    private static HashSet<int> CandidateIndexes(IEnumerable<string> names) =>
        [.. names.Select(CandidateIndex).Where(i => i >= 0)];

    /// <summary>
    ///     Up to <see cref="Candidates"/> (file, method) targets a body edit changes: distinct editable files first,
    ///     then further methods of those files, so candidate patches differ from each other.
    /// </summary>
    private static List<(string File, int MethodIndex)> Targets(SolutionInfo solution)
    {
        var files = solution.CodeSources().Order(StringComparer.Ordinal)
            .Select(f => (File: f, Methods: MethodCount(File.ReadAllText(f))))
            .Where(t => t.Methods > 0).ToList();
        var result = new List<(string, int)>();
        foreach (var file in files.Take(Candidates))
            result.Add((file.File, 0));
        for (var method = 1; result.Count < Candidates; method++)
        {
            foreach (var file in files)
            {
                if (result.Count == Candidates)
                    break;
                if (method < file.Methods)
                    result.Add((file.File, method));
            }

            if (files.All(f => method >= f.Methods))
                break;
        }

        return result;
    }

    /// <summary>How many methods with a non-empty body <paramref name="text"/> holds.</summary>
    private static int MethodCount(string text) =>
        CSharpSyntaxTree.ParseText(text).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Count(m => m.Body is { Statements.Count: > 0 });
}
