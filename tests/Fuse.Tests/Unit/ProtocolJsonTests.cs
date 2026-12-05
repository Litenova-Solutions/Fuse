using System.Text.Json;
using System.Text.Json.Serialization;
using Fuse.Check.Model;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Check;
using Fuse.Protocol.Navigation;
using Fuse.Protocol.Refactor;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Transport;
namespace Fuse.Tests.Unit;

/// <summary>
///     The request and response lines the pipe carries. A client and an engine of one build read each other's lines, and
///     an engine of another build still reads the build id, so a mismatch ends in a restart rather than a dropped request.
/// </summary>
public partial class ProtocolJsonTests
{
    private static readonly EngineRequest[] EveryRequest =
    [
        new EngineRequest.Ping(),
        new EngineRequest.ShutDown(),
        new EngineRequest.CheckChanges(WaitForLoad: false),
        new EngineRequest.CheckFiles(["Lib/Calc.cs", "App/Program.cs"], WaitForLoad: true),
        new EngineRequest.PlanAffectedTests(),
        new EngineRequest.PlanAllTests(),
        new EngineRequest.Outline(new OutlineRequest(["Lib/Calc.cs", "App/Program.cs"], Project: "Lib", TypesOnly: true)),
        new EngineRequest.SymbolRefs(new SymbolRefsRequest(new SymbolTargetSpec.BySymbol("Lib.Calc.Add"))),
        new EngineRequest.PlanRefactor(new RefactorPlanRequest(new RefactorOpSpec.Rename(new SymbolTargetSpec.BySymbol("Lib.Calc.Add"), "Sum", KeepFileName: true))),
        new EngineRequest.RecordSessionEdits("session-1", ["Lib/Calc.cs"]),
    ];

    [Fact]
    public void Every_request_names_its_case_first_and_reads_back_as_it_was_written()
    {
        foreach (var request in EveryRequest.Select(r => r with { BuildId = "5.1.0/abc", RequestId = "12-3" }))
        {
            var line = ProtocolJson.Serialize(request);
            var read = ProtocolJson.ReadRequest(line);

            Assert.StartsWith($"{{\"request\":\"{request.GetType().Name}\",", line, StringComparison.Ordinal);
            Assert.IsType(request.GetType(), read);
            Assert.Equal(("5.1.0/abc", "12-3"), (read!.BuildId, read.RequestId));
        }
    }

    [Fact]
    public void A_check_of_named_files_carries_them_and_whether_to_wait_for_the_load()
    {
        var line = ProtocolJson.Serialize(new EngineRequest.CheckFiles(["Lib/Calc.cs", "App/Program.cs"], WaitForLoad: false));

        var read = Assert.IsType<EngineRequest.CheckFiles>(ProtocolJson.ReadRequest(line));
        Assert.Equal(["Lib/Calc.cs", "App/Program.cs"], read.Files);
        Assert.False(read.WaitForLoad);
        Assert.Contains("\"waitForLoad\":false", line, StringComparison.Ordinal);
    }

    [Fact]
    public void No_request_has_a_kind_property()
    {
        // An engine of an earlier build reads kind into its own enum, and one value it does not know makes it drop the
        // request instead of answering Restart.
        foreach (var request in EveryRequest)
            Assert.DoesNotContain("\"kind\"", ProtocolJson.Serialize(request), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"request":"RebuildEverything","buildId":"9.9.9/0"}""", "9.9.9/0")]
    [InlineData("""{"version":"5.0.0/0","kind":"Check","wait":true}""", null)]
    [InlineData("""{"request":"Ping","buildId":42}""", null)]
    public void The_build_id_is_read_whatever_the_rest_of_the_request_is(string line, string? buildId) =>
        Assert.Equal(buildId, ProtocolJson.ReadBuildId(line));

    [Fact]
    public void A_request_of_another_shape_cannot_be_read_as_a_request_of_this_build()
    {
        // Why the engine reads the build id first: this is how a 5.0.0 client writes a check.
        var line = """{"version":"5.0.0/0","kind":"Check","wait":true}""";
        Assert.ThrowsAny<Exception>(() => ProtocolJson.ReadRequest(line));
    }

    [Fact]
    public void A_line_that_is_not_an_object_has_no_build_id_to_read() =>
        Assert.Throws<JsonException>(() => ProtocolJson.ReadBuildId("[1, 2]"));

    [Fact]
    public void A_restart_from_an_engine_of_any_build_reads_as_restart()
    {
        // This build writes it the way an engine of an earlier build does, so a client reads it from either.
        Assert.Equal("{\"status\":\"Restart\"}", ProtocolJson.Serialize(new EngineResponse.Restart()));
        Assert.IsType<EngineResponse.Restart>(ProtocolJson.ReadResponse("{\"status\":\"Restart\"}"));
    }

    [Fact]
    public void An_acknowledgement_reads_back_as_one() =>
        Assert.IsType<EngineResponse.Acknowledged>(ProtocolJson.ReadResponse(ProtocolJson.Serialize(new EngineResponse.Acknowledged())));

    [Fact]
    public void A_request_without_its_optional_fields_reads_them_as_their_defaults()
    {
        // Every client of this build writes all of them; a line written by hand or by another tool may not.
        var check = Assert.IsType<EngineRequest.CheckFiles>(ProtocolJson.ReadRequest("""{"request":"CheckFiles"}"""));
        var ping = Assert.IsType<EngineRequest.Ping>(ProtocolJson.ReadRequest("""{"request":"Ping","buildId":null,"requestId":null}"""));

        Assert.Equal(("", ""), (check.BuildId, check.RequestId));
        Assert.Empty(check.Files);
        Assert.False(check.WaitForLoad);
        // A check that does not say runs every analyzer, with no wait to keep within.
        Assert.False(check.LeaveOutCompilationWide);
        Assert.Equal(0, check.WaitMs);
        Assert.Equal(("", ""), (ping.BuildId, ping.RequestId));
    }

    [Fact]
    public void A_check_carries_its_wait_and_its_analyzer_choice()
    {
        var line = ProtocolJson.Serialize(new EngineRequest.CheckFiles(["A.cs"], true) { LeaveOutCompilationWide = true, WaitMs = 50_000 });

        var read = Assert.IsType<EngineRequest.CheckFiles>(ProtocolJson.ReadRequest(line));

        Assert.True(read.LeaveOutCompilationWide);
        Assert.Equal(50_000, read.WaitMs);
    }

    [Fact]
    public void A_symbol_target_at_a_source_location_reads_back_with_its_line_and_column()
    {
        var line = ProtocolJson.Serialize(new EngineRequest.SymbolRefs(
            new SymbolRefsRequest(new SymbolTargetSpec.AtLocation("Lib/Calc.cs", 5, 17), IncludeImplementations: false, MaxReferences: 20)));

        Assert.Contains("\"by\":\"AtLocation\"", line, StringComparison.Ordinal);
        var read = Assert.IsType<EngineRequest.SymbolRefs>(ProtocolJson.ReadRequest(line));
        var target = Assert.IsType<SymbolTargetSpec.AtLocation>(read.Spec.Target);
        Assert.Equal(("Lib/Calc.cs", 5, 17), (target.Path, target.Line, target.Column));
        Assert.False(read.Spec.IncludeImplementations);
        Assert.Equal(20, read.Spec.MaxReferences);
    }

    [Fact]
    public void A_symbol_target_by_symbol_name_reads_back_with_its_qualified_name()
    {
        var line = ProtocolJson.Serialize(new EngineRequest.SymbolRefs(new SymbolRefsRequest(new SymbolTargetSpec.BySymbol("Lib.Calc.Add"))));

        Assert.Contains("\"by\":\"BySymbol\"", line, StringComparison.Ordinal);
        var read = Assert.IsType<EngineRequest.SymbolRefs>(ProtocolJson.ReadRequest(line));
        Assert.Equal("Lib.Calc.Add", Assert.IsType<SymbolTargetSpec.BySymbol>(read.Spec.Target).QualifiedName);
        // A request that names neither optional field reads them as their defaults.
        Assert.True(read.Spec.IncludeImplementations);
        Assert.Equal(100, read.Spec.MaxReferences);
    }

    [Fact]
    public void A_symbol_target_by_file_reads_back_with_its_path()
    {
        var line = ProtocolJson.Serialize(new EngineRequest.SymbolRefs(new SymbolRefsRequest(new SymbolTargetSpec.ByFile("Lib/Calc.cs"))));

        Assert.Contains("\"by\":\"ByFile\"", line, StringComparison.Ordinal);
        var read = Assert.IsType<EngineRequest.SymbolRefs>(ProtocolJson.ReadRequest(line));
        Assert.Equal("Lib/Calc.cs", Assert.IsType<SymbolTargetSpec.ByFile>(read.Spec.Target).Path);
    }

    [Fact]
    public void A_refactor_operation_names_its_kind_and_reads_back_as_it_was_written()
    {
        RefactorOpSpec[] operations =
        [
            new RefactorOpSpec.Rename(new SymbolTargetSpec.BySymbol("Lib.Calc.Add"), "Sum"),
            new RefactorOpSpec.Move(["Lib/Calc.cs"], "Lib/Core"),
            new RefactorOpSpec.AdjustNamespaces(["Lib"]),
            new RefactorOpSpec.FixUsings(["Lib/Calc.cs"]),
            new RefactorOpSpec.Batch([new RefactorOpSpec.FixUsings(["Lib/Calc.cs"])]),
        ];

        foreach (var operation in operations)
        {
            var line = ProtocolJson.Serialize(new EngineRequest.PlanRefactor(new RefactorPlanRequest(operation, Session: "session-1", IncludeDiff: true)));

            Assert.Contains($"\"op\":\"{operation.GetType().Name}\"", line, StringComparison.Ordinal);
            var read = Assert.IsType<EngineRequest.PlanRefactor>(ProtocolJson.ReadRequest(line));
            Assert.Equal(operation.GetType(), read.Spec.Operation.GetType());
            Assert.Equal(("session-1", true), (read.Spec.Session, read.Spec.IncludeDiff));
        }
    }

    [Fact]
    public void A_rename_reads_back_with_its_target_name_and_flags()
    {
        var line = ProtocolJson.Serialize(new EngineRequest.PlanRefactor(new RefactorPlanRequest(new RefactorOpSpec.Rename(
            new SymbolTargetSpec.AtLocation("Lib/Calc.cs", 5, 17), "Sum", KeepFileName: true, RenameOverloads: true, RenameInComments: true))));

        var read = Assert.IsType<EngineRequest.PlanRefactor>(ProtocolJson.ReadRequest(line));
        var rename = Assert.IsType<RefactorOpSpec.Rename>(read.Spec.Operation);
        Assert.Equal("Sum", rename.NewName);
        Assert.True(rename.KeepFileName);
        Assert.True(rename.RenameOverloads);
        Assert.True(rename.RenameInComments);
        Assert.Equal("Lib/Calc.cs", Assert.IsType<SymbolTargetSpec.AtLocation>(rename.Target).Path);
        // A plan request that names neither optional field reads them as their defaults.
        Assert.Null(read.Spec.Session);
        Assert.False(read.Spec.IncludeDiff);
    }

    [Fact]
    public void A_batched_refactor_reads_back_with_its_operations_in_order()
    {
        var line = ProtocolJson.Serialize(new EngineRequest.PlanRefactor(new RefactorPlanRequest(new RefactorOpSpec.Batch(
        [
            new RefactorOpSpec.Move(["Lib/Calc.cs"], "Lib/Core"),
            new RefactorOpSpec.FixUsings(["Lib"]),
        ]))));

        var batch = Assert.IsType<RefactorOpSpec.Batch>(Assert.IsType<EngineRequest.PlanRefactor>(ProtocolJson.ReadRequest(line)).Spec.Operation);

        Assert.Equal(2, batch.Operations.Length);
        var move = Assert.IsType<RefactorOpSpec.Move>(batch.Operations[0]);
        Assert.Equal(("Lib/Calc.cs", "Lib/Core", true), (Assert.Single(move.Sources), move.Destination, move.UpdateNamespace));
        Assert.Equal(["Lib"], Assert.IsType<RefactorOpSpec.FixUsings>(batch.Operations[1]).Paths);
    }

    [Fact]
    public void An_outline_request_without_its_optional_fields_reads_them_as_their_defaults()
    {
        var read = Assert.IsType<EngineRequest.Outline>(ProtocolJson.ReadRequest("""{"request":"Outline","spec":{"paths":["Lib/Calc.cs"]}}"""));

        Assert.Equal(["Lib/Calc.cs"], read.Spec.Paths);
        Assert.Null(read.Spec.Project);
        Assert.False(read.Spec.TypesOnly);
    }

    [Fact]
    public void A_session_edit_record_carries_its_session_and_paths()
    {
        var line = ProtocolJson.Serialize(new EngineRequest.RecordSessionEdits("session-1", ["Lib/Calc.cs", "App/Report.cs"]));

        var read = Assert.IsType<EngineRequest.RecordSessionEdits>(ProtocolJson.ReadRequest(line));

        Assert.Equal("session-1", read.Session);
        Assert.Equal(["Lib/Calc.cs", "App/Report.cs"], read.Paths);
    }

    [Fact]
    public void An_outline_answer_reads_back_with_its_files_declarations_and_members()
    {
        var report = new OutlineReport(
            TypesOnly: false,
            FileCount: 1,
            TypeCount: 1,
            ElapsedMs: 12,
            Files:
            [
                new OutlinedFile("Lib/Calc.cs", "Lib",
                [
                    new OutlinedDeclaration("class", "public class Calc", 3, DocSummary: "Adds and multiplies.", Attributes: ["[Obsolete]"],
                        Members: [new OutlinedDeclaration("method", "public int Add(int a, int b)", 5)]),
                ]),
            ]);

        var read = Assert.IsType<EngineResponse.OutlineAnswered>(ProtocolJson.ReadResponse(ProtocolJson.Serialize(new EngineResponse.OutlineAnswered(report)))).Report;

        Assert.Equal((false, 1, 1, 12L), (read.TypesOnly, read.FileCount, read.TypeCount, read.ElapsedMs));
        var file = Assert.Single(read.Files);
        Assert.Equal(("Lib/Calc.cs", "Lib"), (file.Path, file.Namespace));
        var declaration = Assert.Single(file.Declarations);
        Assert.Equal(("class", "public class Calc", 3), (declaration.Kind, declaration.Signature, declaration.Line));
        Assert.Equal("Adds and multiplies.", declaration.DocSummary);
        Assert.NotNull(declaration.Attributes);
        Assert.Equal(["[Obsolete]"], declaration.Attributes);
        Assert.NotNull(declaration.Members);
        Assert.Equal("public int Add(int a, int b)", Assert.Single(declaration.Members).Signature);
    }

    [Fact]
    public void A_symbol_refs_answer_reads_back_with_its_definitions_implementations_and_references()
    {
        var definition = new ReportedSymbolLocation("Lib/Calc.cs", 5, 17, "Lib", "definition", "public int Add(int a, int b) => a + b;");
        var call = definition with { Kind = "call", Line = 9 };
        var report = new SymbolRefsReport("method", "Lib.Calc.Add(int, int)", "Lib", "Adds two numbers.", [definition], [definition], [call], TotalReferenceCount: 7, ElapsedMs: 33);

        var read = Assert.IsType<EngineResponse.SymbolRefsAnswered>(ProtocolJson.ReadResponse(ProtocolJson.Serialize(new EngineResponse.SymbolRefsAnswered(report)))).Report;

        Assert.Equal(("method", "Lib.Calc.Add(int, int)", "Lib", "Adds two numbers.", 7, 33L), (read.SymbolKind, read.DisplayName, read.OwningProject, read.DocSummary, read.TotalReferenceCount, read.ElapsedMs));
        Assert.Equal("definition", Assert.Single(read.Definitions).Kind);
        Assert.Equal("definition", Assert.Single(read.Implementations).Kind);
        var reference = Assert.Single(read.References);
        Assert.Equal(("call", 9), (reference.Kind, reference.Line));
    }

    [Fact]
    public void A_refactor_plan_reads_back_with_its_moves_edits_conflicts_and_diff()
    {
        var baseSha256 = new string('a', 64);
        var plan = new RefactorPlanReport(
            IsClean: false,
            Summary: "One file moves and one method is renamed.",
            Moves: [new PlannedMove("Lib/Calc.cs", "Lib/Core/Calc.cs", baseSha256)],
            Edits: [new PlannedEdit("Lib/Core/Calc.cs", baseSha256, [new TextSpanEdit(10, 3, "Sum"), new TextSpanEdit(40, 0, " // renamed")])],
            Deletes: ["Lib/Old.cs"],
            Conflicts: [new ReportedRefactorConflict("SurfaceGuard", "Lib/Calc.cs", "the public surface of Lib changes")],
            IntroducedErrors: [new ReportedError(new CompilerError("Lib/Core/Calc.cs", 7, 9, "CS0103", "The name 'Add' does not exist.", false))],
            OtherFileMentions: ["docs/calc.md"],
            UnifiedDiff: "diff --git a/Lib/Calc.cs b/Lib/Core/Calc.cs\n",
            ElapsedMs: 42);

        var line = ProtocolJson.Serialize(new EngineResponse.RefactorPlanned(plan));
        var read = Assert.IsType<EngineResponse.RefactorPlanned>(ProtocolJson.ReadResponse(line)).Plan;

        Assert.False(read.IsClean);
        Assert.Equal("One file moves and one method is renamed.", read.Summary);
        var move = Assert.Single(read.Moves);
        Assert.Equal(("Lib/Calc.cs", "Lib/Core/Calc.cs", baseSha256), (move.SourcePath, move.TargetPath, move.BaseSha256));
        var edit = Assert.Single(read.Edits);
        Assert.Equal(("Lib/Core/Calc.cs", baseSha256), (edit.Path, edit.BaseSha256));
        Assert.Equal([new TextSpanEdit(10, 3, "Sum"), new TextSpanEdit(40, 0, " // renamed")], edit.Edits);
        Assert.Equal(["Lib/Old.cs"], read.Deletes);
        Assert.Equal("SurfaceGuard", Assert.Single(read.Conflicts).Kind);
        Assert.Equal("CS0103", Assert.Single(read.IntroducedErrors).Error.Id);
        Assert.Equal(["docs/calc.md"], read.OtherFileMentions);
        Assert.Equal("diff --git a/Lib/Calc.cs b/Lib/Core/Calc.cs\n", read.UnifiedDiff);
        Assert.Equal(42L, read.ElapsedMs);
    }

    [Fact]
    public void A_refactor_plan_without_a_diff_leaves_it_off_the_line()
    {
        var plan = new RefactorPlanReport(true, "Clean.", [], [], [], [], [], [], UnifiedDiff: null, ElapsedMs: 3);

        var line = ProtocolJson.Serialize(new EngineResponse.RefactorPlanned(plan));

        Assert.DoesNotContain("unifiedDiff", line, StringComparison.Ordinal);
        Assert.Null(Assert.IsType<EngineResponse.RefactorPlanned>(ProtocolJson.ReadResponse(line)).Plan.UnifiedDiff);
    }

    [Fact]
    public void Two_hundred_planned_edits_round_trip_within_the_pipe_line_limit()
    {
        var baseSha256 = new string('a', 64);
        var edits = Enumerable.Range(0, 200)
            .Select(i => new PlannedEdit($"Lib/File{i}.cs", baseSha256, [new TextSpanEdit(i, 3, "Renamed" + i + new string('x', 200))]))
            .ToArray();
        var plan = new RefactorPlanReport(true, "Two hundred files edited.", [], edits, [], [], [], [], UnifiedDiff: null, ElapsedMs: 5);

        var line = ProtocolJson.Serialize(new EngineResponse.RefactorPlanned(plan));

        Assert.True(line.Length < PipeLineReader.MaxLineBytes, $"the plan line is {line.Length} characters, under the pipe limit of {PipeLineReader.MaxLineBytes}.");
        var read = Assert.IsType<EngineResponse.RefactorPlanned>(ProtocolJson.ReadResponse(line)).Plan;
        Assert.Equal(200, read.Edits.Length);
        var last = read.Edits[199];
        Assert.Equal("Lib/File199.cs", last.Path);
        Assert.Equal("Renamed199" + new string('x', 200), Assert.Single(last.Edits).NewText);
    }

    [Fact]
    public void An_engine_of_5_0_0_reads_every_request_of_this_build_and_finds_no_build_id()
    {
        // A 5.0.0 engine answers Restart when the request's version is not its own, which is how a client of this build
        // gets an engine of its own build. It can only do that if it reads the line at all.
        foreach (var request in EveryRequest.Select(r => r with { BuildId = "5.1.0/abc", RequestId = "12-3" }))
        {
            var read = JsonSerializer.Deserialize(ProtocolJson.Serialize(request), Engine500Json.Default.Engine500Request);

            Assert.NotNull(read);
            Assert.Null(read.Version);
        }
    }

    /// <summary>The request record of Fuse 5.0.0, copied from its source, as its engine reads a request line.</summary>
    /// <param name="Version">The client's build id, under the name 5.0.0 gave it.</param>
    /// <param name="Kind">What the client asks for.</param>
    /// <param name="Files">The files to check, or null for every change.</param>
    /// <param name="Wait">Whether to wait for the engine to finish loading.</param>
    /// <param name="AllTests">Whether to plan every test.</param>
    internal sealed record Engine500Request(string Version, Engine500Kind Kind, string[]? Files = null, bool Wait = true, bool AllTests = false);

    /// <summary>The request kinds of Fuse 5.0.0.</summary>
    internal enum Engine500Kind
    {
        Ping,
        Check,
        TestPlan,
        Shutdown,
    }

    /// <summary>The serializer options of Fuse 5.0.0's pipe protocol.</summary>
    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
    [JsonSerializable(typeof(Engine500Request))]
    internal sealed partial class Engine500Json : JsonSerializerContext;
}
