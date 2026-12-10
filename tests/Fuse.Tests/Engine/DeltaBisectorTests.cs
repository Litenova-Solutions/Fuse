using Fuse.Judge;
using Fuse.Judge.Merge;
using Fuse.Judge.Model;
using Fuse.Protocol.Requests;
using Fuse.Tests.Fixtures;
using Microsoft.CodeAnalysis;
namespace Fuse.Tests.Engine;

/// <summary>
///     The in-memory delta-bisect behind <c>fuse judge --combine</c>: against a fake subset evaluation it proves
///     the evaluation bound, the maximal green subset, the failing candidates with their reasons, and the partner
///     a mutual conflict names; against a real engine it proves the combine verdicts, the automatic bisect, the
///     explicit bisect, and the three-way semantic merge of distinct new members.
/// </summary>
public class DeltaBisectorTests
{
    [Fact]
    public async Task Bisect_with_no_candidates_evaluates_nothing()
    {
        var calls = new List<IReadOnlyList<string>>();
        var outcome = await DeltaBisector.BisectAsync([], Evaluator(static _ => (Clean: true, FirstError: null), calls), TestContext.Current.CancellationToken);

        Assert.Empty(outcome.GreenSubset);
        Assert.Empty(outcome.FailingCandidates);
        Assert.Empty(outcome.FailureReasons);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Bisect_keeps_every_candidate_that_compiles_together()
    {
        var calls = new List<IReadOnlyList<string>>();
        var outcome = await DeltaBisector.BisectAsync(
            ["alpha", "beta", "gamma"],
            Evaluator(static _ => (Clean: true, FirstError: null), calls),
            TestContext.Current.CancellationToken);

        Assert.Equal(["alpha", "beta", "gamma"], outcome.GreenSubset);
        Assert.Empty(outcome.FailingCandidates);
        Assert.Empty(outcome.FailureReasons);
        Assert.True(calls.Count <= 6, $"the bisect evaluated {calls.Count} subsets, more than twice the 3 candidates");
    }

    [Fact]
    public async Task Bisect_separates_a_candidate_that_fails_on_its_own()
    {
        var calls = new List<IReadOnlyList<string>>();
        var outcome = await DeltaBisector.BisectAsync(
            ["good-one", "bad", "good-two"],
            Evaluator(
                subset => subset.Any(name => name == "bad")
                    ? (Clean: false, FirstError: "App/Program.cs(3,60): error CS1061: 'Calc' does not contain a definition for 'Add'")
                    : (Clean: true, FirstError: null),
                calls),
            TestContext.Current.CancellationToken);

        Assert.Equal(["good-one", "good-two"], outcome.GreenSubset);
        Assert.Equal(["bad"], outcome.FailingCandidates);
        Assert.Contains("CS1061", outcome.FailureReasons["bad"], StringComparison.Ordinal);
        Assert.True(calls.Count <= 6, $"the bisect evaluated {calls.Count} subsets, more than twice the 3 candidates");
    }

    [Fact]
    public async Task Bisect_names_the_partner_a_candidate_only_conflicts_with()
    {
        var calls = new List<IReadOnlyList<string>>();
        var outcome = await DeltaBisector.BisectAsync(
            ["alpha", "beta"],
            Evaluator(
                subset => subset.Any(name => name == "alpha") && subset.Any(name => name == "beta")
                    ? (Clean: false, FirstError: "Lib/Calc.cs(5,18): error CS0111: Type 'Calc' already defines a member called 'Sum'")
                    : (Clean: true, FirstError: null),
                calls),
            TestContext.Current.CancellationToken);

        Assert.Equal(["alpha"], outcome.GreenSubset);
        Assert.Equal(["beta"], outcome.FailingCandidates);
        Assert.Contains("alpha", outcome.FailureReasons["beta"], StringComparison.Ordinal);
        Assert.Contains("CS0111", outcome.FailureReasons["beta"], StringComparison.Ordinal);
        Assert.True(calls.Count <= 4, $"the bisect evaluated {calls.Count} subsets, more than twice the 2 candidates");
    }

    [Fact]
    public async Task Bisect_readmits_a_candidate_a_later_candidate_makes_clean()
    {
        var calls = new List<IReadOnlyList<string>>();
        var outcome = await DeltaBisector.BisectAsync(
            ["rename", "call-site"],
            Evaluator(
                subset => subset.Any(name => name == "rename") && !subset.Any(name => name == "call-site")
                    ? (Clean: false, FirstError: "App/Program.cs(3,60): error CS1061: 'Calc' does not contain a definition for 'Add'")
                    : (Clean: true, FirstError: null),
                calls),
            TestContext.Current.CancellationToken);

        Assert.Equal(["rename", "call-site"], outcome.GreenSubset);
        Assert.Empty(outcome.FailingCandidates);
        Assert.Empty(outcome.FailureReasons);
        Assert.True(calls.Count <= 4, $"the bisect evaluated {calls.Count} subsets, more than twice the 2 candidates");
    }

    [Fact]
    public async Task Bisect_never_evaluates_more_than_twice_the_candidates()
    {
        var names = new[] { "c0", "c1", "c2", "c3", "c4", "c5", "c6", "c7" };
        var calls = new List<IReadOnlyList<string>>();
        var outcome = await DeltaBisector.BisectAsync(
            names,
            Evaluator(
                subset => subset.Any(name => name == "c2")
                    ? (Clean: false, FirstError: "Lib/Calc.cs(7,1): error CS0103: The name 'missing' does not exist in the current context")
                    : subset.Any(name => name == "c4") && subset.Any(name => name == "c5")
                        ? (Clean: false, FirstError: "Lib/Calc.cs(9,18): error CS0111: Type 'Calc' already defines a member called 'Sum'")
                        : (Clean: true, FirstError: null),
                calls),
            TestContext.Current.CancellationToken);

        Assert.Equal(["c0", "c1", "c3", "c4", "c6", "c7"], outcome.GreenSubset);
        Assert.Equal(["c2", "c5"], outcome.FailingCandidates);
        Assert.Contains("CS0103", outcome.FailureReasons["c2"], StringComparison.Ordinal);
        Assert.Contains("c4", outcome.FailureReasons["c5"], StringComparison.Ordinal);
        Assert.Contains("CS0111", outcome.FailureReasons["c5"], StringComparison.Ordinal);
        Assert.True(calls.Count <= 2 * names.Length, $"the bisect evaluated {calls.Count} subsets, more than twice the {names.Length} candidates");
        foreach (var call in calls)
        {
            Assert.NotEmpty(call);
            var positions = call.Select(name => Array.IndexOf(names, name)).ToList();
            Assert.Equal(positions.OrderBy(position => position), positions);
        }
    }

    [Fact]
    public async Task Bisect_gives_a_reason_when_the_evaluation_names_no_error()
    {
        var calls = new List<IReadOnlyList<string>>();
        var outcome = await DeltaBisector.BisectAsync(
            ["only"],
            Evaluator(static _ => (Clean: false, FirstError: null), calls),
            TestContext.Current.CancellationToken);

        Assert.Empty(outcome.GreenSubset);
        Assert.Equal(["only"], outcome.FailingCandidates);
        Assert.Equal("introduces errors on its own", outcome.FailureReasons["only"]);
    }

    [Fact]
    public async Task Bisect_stops_before_evaluating_when_cancelled()
    {
        var calls = new List<IReadOnlyList<string>>();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DeltaBisector.BisectAsync(
            ["alpha", "beta"],
            Evaluator(static _ => (Clean: true, FirstError: null), calls),
            cancelled.Token));
        Assert.Empty(calls);
    }

    /// <summary>A subset evaluation that records every subset it is handed, in order.</summary>
    private static Func<IReadOnlyList<string>, CancellationToken, Task<(bool Clean, string? FirstError)>> Evaluator(
        Func<IReadOnlyList<string>, (bool Clean, string? FirstError)> evaluate,
        List<IReadOnlyList<string>> calls) =>
        (subset, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            calls.Add([.. subset]);
            return Task.FromResult(evaluate(subset));
        };

    [Fact]
    public async Task Combine_bisects_automatically_and_separates_the_breaking_candidate()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var clean = PatchFor(engine, "Lib/Greeting.cs", "\"Hello \" + name", "\"Hello, \" + name");
        var breaking = PatchFor(engine, "Lib/Calc.cs", "public int Add(", "public int Plus(");
        var other = PatchFor(engine, "Lib/Formatter.cs", "value.ToString(System.Globalization.CultureInfo.InvariantCulture)", "value.ToString()");
        var service = new CandidateJudge(engine.Workspace, engine.Repo.Root);

        var verdict = await service.RunAsync(
            [new JudgeCandidate("clean", clean), new JudgeCandidate("breaking", breaking), new JudgeCandidate("other", other)],
            JudgeMode.Combine,
            TestBudget,
            TestContext.Current.CancellationToken);

        Assert.False(verdict.Clean);
        Assert.NotNull(verdict.Bisect);
        var bisect = verdict.Bisect!;
        Assert.Equal(["clean", "other"], bisect.GreenSubset);
        Assert.Equal(["breaking"], bisect.FailingCandidates);
        Assert.Contains("CS1061", bisect.FailureReasons["breaking"], StringComparison.Ordinal);
        Assert.Equal("", FixtureRepo.Run(engine.Repo.Root.Path, "git", "status", "--porcelain"));
    }

    [Fact]
    public async Task Combine_merges_distinct_new_members_the_three_way_merger_accepts()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var first = PatchFor(
            engine,
            "Lib/Calc.cs",
            "public int Add(int a, int b) => a + b;",
            "public int Add(int a, int b) => a + b;\n\n    public int Sum(int a, int b) => a + b;");
        var second = PatchFor(
            engine,
            "Lib/Calc.cs",
            "public int Add(int a, int b) => a + b;",
            "public int Add(int a, int b) => a + b;\n\n    public int Multiply(int a, int b) => a * b;");
        var service = new CandidateJudge(engine.Workspace, engine.Repo.Root);

        var verdict = await service.RunAsync(
            [new JudgeCandidate("first", first), new JudgeCandidate("second", second)],
            JudgeMode.Combine,
            TestBudget,
            TestContext.Current.CancellationToken);

        Assert.True(verdict.Clean);
        Assert.Empty(verdict.Conflicts);
        Assert.All(verdict.Verdicts, v => Assert.Null(v.ConflictReason));
        Assert.Null(verdict.Bisect);
        Assert.NotNull(verdict.CombinedSolution);
        Assert.NotNull(verdict.CombinedTouched);
        Assert.Contains(engine.Repo.PathOf("Lib/Calc.cs"), verdict.CombinedTouched!);
        Solution combined = verdict.CombinedSolution!;
        var document = combined.Projects.SelectMany(p => p.Documents).First(d => d.Name == "Calc.cs");
        var text = (await document.GetTextAsync(TestContext.Current.CancellationToken)).ToString();
        Assert.Contains("Sum", text, StringComparison.Ordinal);
        Assert.Contains("Multiply", text, StringComparison.Ordinal);
        Assert.Equal("", FixtureRepo.Run(engine.Repo.Root.Path, "git", "status", "--porcelain"));
    }

    [Fact]
    public async Task Combine_explicit_bisect_separates_two_candidates_that_each_rename_the_same_method()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var first = PatchFor(engine, "Lib/Calc.cs", "public int Add(", "public int Plus(");
        var second = PatchFor(engine, "Lib/Calc.cs", "public int Add(", "public int Sum(");
        var service = new CandidateJudge(engine.Workspace, engine.Repo.Root);

        var verdict = await service.RunAsync(
            [new JudgeCandidate("first", first), new JudgeCandidate("second", second)],
            JudgeMode.Combine,
            TestBudget,
            bisect: true,
            TestContext.Current.CancellationToken);

        Assert.False(verdict.Clean);
        var conflict = Assert.Single(verdict.Conflicts);
        Assert.Contains("second", conflict, StringComparison.Ordinal);
        Assert.Contains("first", conflict, StringComparison.Ordinal);
        Assert.NotNull(verdict.Bisect);
        var bisect = verdict.Bisect!;
        Assert.Empty(bisect.GreenSubset);
        Assert.Equal(["first", "second"], bisect.FailingCandidates);
        Assert.Contains("CS1061", bisect.FailureReasons["first"], StringComparison.Ordinal);
        Assert.Contains("CS1061", bisect.FailureReasons["second"], StringComparison.Ordinal);
        Assert.Equal("", FixtureRepo.Run(engine.Repo.Root.Path, "git", "status", "--porcelain"));
    }

    [Fact]
    public async Task Combine_explicit_bisect_on_a_clean_combine_greens_every_candidate()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var clean = PatchFor(engine, "Lib/Calc.cs", "a * b;", "a * b + 0;");
        var other = PatchFor(engine, "Lib/Greeting.cs", "\"Hello \" + name", "\"Hello, \" + name");
        var service = new CandidateJudge(engine.Workspace, engine.Repo.Root);

        var verdict = await service.RunAsync(
            [new JudgeCandidate("clean", clean), new JudgeCandidate("other", other)],
            JudgeMode.Combine,
            TestBudget,
            bisect: true,
            TestContext.Current.CancellationToken);

        Assert.True(verdict.Clean);
        Assert.NotNull(verdict.Bisect);
        var bisect = verdict.Bisect!;
        Assert.Equal(["clean", "other"], bisect.GreenSubset);
        Assert.Empty(bisect.FailingCandidates);
        Assert.Empty(bisect.FailureReasons);
    }

    /// <summary>The judge budget the tests score with: the protocol limits, so the tests refuse what the engine refuses.</summary>
    private static JudgeBudget TestBudget => new(JudgeLimits.MaxCandidates, JudgeLimits.MaxDiffBytes, JudgeLimits.MaxTotalDiffBytes);

    /// <summary>The git diff of replacing oldText with newText in the file, with the file restored after.</summary>
    private static string PatchFor(InProcessEngine engine, string relative, string oldText, string newText)
    {
        engine.Repo.Replace(relative, oldText, newText);
        try
        {
            return FixtureRepo.Run(engine.Repo.Root.Path, "git", "diff", "--no-color", "--", relative);
        }
        finally
        {
            engine.Repo.Replace(relative, newText, oldText);
        }
    }
}
