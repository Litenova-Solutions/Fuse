using Fuse.Contracts;
using Fuse.Contracts.Model;
using Fuse.Graph;
using Fuse.Languages;
using Fuse.Languages.Model;
using Fuse.Paths;
using Fuse.Tests.Fixtures;
using Fuse.Workspace.Generations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
namespace Fuse.Tests.Contracts;

/// <summary>
///     Spike proof for cross-stack contracts: semantic ASP.NET Core endpoint and DTO extraction (controllers and
///     Minimal API), committed OpenAPI JSON/YAML artifact diffing with explicit absent handling, and generated
///     TypeScript client indexing with one-hop wrapper tracing, all assembled through <see cref="ContractIndexBuilder"/>.
/// </summary>
public class CrossStackContractsSpikeTests
{
    private const string OrdersController = """
        using System.Text.Json.Serialization;

        namespace Api;

        [ApiController]
        [Route("api/[controller]")]
        public class OrdersController
        {
            [HttpGet("{id:int}")]
            public ActionResult<OrderDto> Get(int id) => default!;

            [HttpPost]
            public ActionResult<OrderDto> Create(CreateOrderRequest request) => default!;
        }

        [Area("Admin")]
        [Route("api/[controller]")]
        public class AdminController
        {
            [HttpGet("stats")]
            public string Stats() => "";
        }

        [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
        [JsonDerivedType(typeof(VipCustomerDto), "vip")]
        public class CustomerDto
        {
            public string Name { get; init; } = "";
        }

        public sealed class VipCustomerDto : CustomerDto
        {
            public int Level { get; init; }
        }

        public sealed class OrderDto
        {
            public int Id { get; init; }

            [JsonPropertyName("total_amount")]
            public decimal Total { get; init; }

            public required string CustomerId { get; init; }

            [JsonIgnore]
            public string Secret { get; init; } = "";

            public CustomerDto Customer { get; init; } = new();
        }

        public sealed class CreateOrderRequest
        {
            public required string CustomerId { get; init; }
        }
        """;

    private const string OrdersControllerV2 = """
        using System.Text.Json.Serialization;

        namespace Api;

        [ApiController]
        [Route("api/[controller]")]
        public class OrdersController
        {
            [HttpGet("{id:int}")]
            public ActionResult<OrderDto> Get(int id) => default!;
        }

        public sealed class CustomerDto
        {
            public string Name { get; init; } = "";
        }

        public sealed class OrderDto
        {
            public int Id { get; init; }

            [JsonPropertyName("total_amount")]
            public decimal Total { get; init; }

            public required string Region { get; init; }
        }

        public sealed class CreateOrderRequest
        {
            public required string CustomerId { get; init; }
        }
        """;

    private const string OpenApiV1 = """
        {
          "openapi": "3.0.0",
          "paths": {
            "/api/orders/{id}": {
              "get": {
                "operationId": "getOrder",
                "parameters": [{ "name": "id", "in": "path", "required": true }],
                "responses": { "200": { "content": { "application/json": { "schema": { "$ref": "#/components/schemas/OrderDto" } } } } }
              }
            },
            "/api/orders": {
              "post": {
                "operationId": "createOrder",
                "responses": { "201": { "content": { "application/json": { "schema": { "$ref": "#/components/schemas/OrderDto" } } } } }
              }
            }
          },
          "components": {
            "schemas": {
              "OrderDto": {
                "type": "object",
                "required": ["id"],
                "properties": { "id": { "type": "integer" }, "total": { "type": "number" } }
              }
            }
          }
        }
        """;

    private const string OpenApiV2 = """
        {
          "openapi": "3.0.0",
          "paths": {
            "/api/orders/{id}": {
              "get": {
                "operationId": "getOrder",
                "parameters": [{ "name": "id", "in": "path", "required": true }],
                "responses": { "200": { "content": { "application/json": { "schema": { "$ref": "#/components/schemas/OrderDto" } } } } }
              }
            }
          },
          "components": {
            "schemas": {
              "OrderDto": {
                "type": "object",
                "required": ["id", "customerId"],
                "properties": { "id": { "type": "integer" }, "customerId": { "type": "string" } }
              }
            }
          }
        }
        """;

    [Fact]
    public async Task Controller_routes_tokens_constraints_and_dto_wire_names_are_extracted()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Api/OrdersController.cs"] = OrdersController });
        using var current = SolutionOf(repo, ("Api/OrdersController.cs", OrdersController));
        var extraction = await AspNetEndpointExtractor.ExtractAsync(current.CurrentSolution, current.CurrentSolution, repo.Root, TestContext.Current.CancellationToken);

        Assert.Contains(extraction.Operations, op => op.Method == "GET" && op.NormalizedRoute == "/api/orders/{id}" && op.OperationId == "Get");
        Assert.Contains(extraction.Operations, op => op.Method == "POST" && op.NormalizedRoute == "/api/orders");
        Assert.Contains(extraction.Operations, op => op.Method == "GET" && op.NormalizedRoute == "/api/admin/stats");
        Assert.Contains(extraction.Edges, edge => edge.Relation == "returns_dto" && edge.TargetPath == "Api/OrdersController.cs" && edge.Provenance == ContractProvenance.Semantic);
        Assert.Contains(extraction.Edges, edge => edge.Relation == "accepts_dto");
        Assert.Contains(extraction.Edges, edge => edge.Relation == "polymorphic_derived");
        Assert.Contains("Api/OrdersController.cs", extraction.DtoPaths);
        var order = extraction.Schemas.Single(schema => schema.Name == "OrderDto");
        Assert.Contains(order.Properties, property => property.WireName == "total_amount");
        Assert.DoesNotContain(order.Properties, property => property.WireName is "Secret" or "secret");
        Assert.True(order.Properties.Single(property => property.WireName == "CustomerId").Required);
        var customer = extraction.Schemas.Single(schema => schema.Name == "CustomerDto");
        Assert.Equal("kind", customer.DiscriminatorProperty);
        Assert.Contains(customer.DerivedTypes, derived => derived.TypeName == "VipCustomerDto" && derived.DiscriminatorValue == "vip");
    }

    [Fact]
    public async Task Semantic_diff_reports_removed_operation_and_dto_property_changes()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Api/OrdersController.cs"] = OrdersController });
        using var baseline = SolutionOf(repo, ("Api/OrdersController.cs", OrdersController));
        using var current = SolutionOf(repo, ("Api/OrdersController.cs", OrdersControllerV2));
        var extraction = await AspNetEndpointExtractor.ExtractAsync(current.CurrentSolution, baseline.CurrentSolution, repo.Root, TestContext.Current.CancellationToken);

        Assert.Contains(extraction.Changes, change => change.Kind == "operation_removed" && change.Key == "POST /api/orders" && change.IsBreaking);
        Assert.Contains(extraction.Changes, change => change.Kind == "property_removed" && change.Key == "OrderDto" && change.Summary.Contains("CustomerId", StringComparison.Ordinal) && change.IsBreaking);
        Assert.Contains(extraction.Changes, change => change.Kind == "property_added" && change.Key == "OrderDto" && change.Summary.Contains("Region", StringComparison.Ordinal) && change.IsBreaking);
    }

    [Fact]
    public async Task Minimal_api_map_group_chains_and_typed_results_are_extracted()
    {
        const string program = """
            var app = WebApplication.Create();
            var api = app.MapGroup("/api/v1");
            var orders = api.MapGroup("/orders");
            orders.MapGet("/{id:int}", (int id) => TypedResults.Ok(new OrderDto { Id = id }));
            orders.MapPost("/", (CreateOrderRequest request) => Results.Ok<OrderDto>(new OrderDto()));
            app.MapGroup("/health").MapGet("", () => "ok");
            """;
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Api/Program.cs"] = program,
            ["Api/Dtos.cs"] = """
                namespace Api;

                public sealed class OrderDto
                {
                    public int Id { get; init; }
                }

                public sealed class CreateOrderRequest
                {
                    public required string CustomerId { get; init; }
                }
                """,
        });
        using var current = SolutionOf(
            repo,
            ("Api/Program.cs", program),
            ("Api/Dtos.cs", repo.Read("Api/Dtos.cs")));
        var extraction = await AspNetEndpointExtractor.ExtractAsync(current.CurrentSolution, null, repo.Root, TestContext.Current.CancellationToken);

        Assert.Contains(extraction.Operations, op => op.Method == "GET" && op.NormalizedRoute == "/api/v1/orders/{id}");
        Assert.Contains(extraction.Operations, op => op.Method == "POST" && op.NormalizedRoute == "/api/v1/orders");
        Assert.Contains(extraction.Operations, op => op.Method == "GET" && op.NormalizedRoute == "/health");
        Assert.Contains(extraction.Edges, edge => edge.Relation == "returns_dto" && edge.TargetPath == "Api/Dtos.cs");
        Assert.Contains(extraction.Edges, edge => edge.Relation == "accepts_dto" && edge.TargetPath == "Api/Dtos.cs");
    }

    [Fact]
    public void Route_normalization_strips_constraints_and_collapses_slashes()
    {
        Assert.Equal("/api/orders/{id}", AspNetEndpointExtractor.NormalizeRoute("/API//Orders/{id:int}/"));
        Assert.Equal("/", AspNetEndpointExtractor.NormalizeRoute("/"));
        Assert.Equal("/files/{path}", AspNetEndpointExtractor.NormalizeRoute("files/{*path}"));
        Assert.Equal("/files/{path}", AspNetEndpointExtractor.NormalizeRoute("files/{**path}"));
        Assert.Equal("/orders/{id}", AspNetEndpointExtractor.NormalizeRoute("/orders/{id?}"));
        Assert.Equal("/orders/{id}", AspNetEndpointExtractor.NormalizeRoute("/orders/{id:int=5}"));
    }

    [Fact]
    public async Task Openapi_json_artifact_diff_reports_breaking_changes_through_the_builder()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Api/OrdersController.cs"] = OrdersController,
            ["openapi.json"] = OpenApiV1,
        });
        repo.Write("openapi.json", OpenApiV2);
        using var current = SolutionOf(repo, ("Api/OrdersController.cs", OrdersController));
        var generation = GenerationOf(repo, current.CurrentSolution, current.CurrentSolution, []);
        var index = await ContractIndexBuilder.BuildOnceAsync(repo.Root, generation, null, TestContext.Current.CancellationToken);

        Assert.True(index.HasCommittedArtifact);
        Assert.Contains("openapi.json", index.ArtifactPaths);
        Assert.Contains(index.Changes, change => change.Kind == "operation_removed" && change.Key == "POST /api/orders" && change.Provenance == ContractProvenance.SchemaArtifact && change.IsBreaking);
        Assert.Contains(index.Changes, change => change.Kind == "property_removed" && change.Key == "OrderDto" && change.Summary.Contains("total", StringComparison.Ordinal) && change.IsBreaking);
        Assert.Contains(index.Changes, change => change.Kind == "property_added" && change.Key == "OrderDto" && change.Summary.Contains("customerId", StringComparison.Ordinal) && change.IsBreaking);
        Assert.Contains(index.Operations, op => op.Method == "GET" && op.NormalizedRoute == "/api/orders/{id}" && op.OperationId == "getOrder");
        Assert.Contains(index.Edges, edge => edge.Relation == "emits_schema" && edge.SourcePath == "openapi.json");
    }

    [Fact]
    public void Openapi_yaml_parses_and_diffs()
    {
        const string yamlV1 = """
            openapi: 3.0.0
            paths:
              /api/orders/{id}:
                get:
                  operationId: getOrder
                  parameters:
                    - name: id
                      in: path
                      required: true
                  responses:
                    '200':
                      content:
                        application/json:
                          schema:
                            $ref: '#/components/schemas/OrderDto'
            components:
              schemas:
                OrderDto:
                  type: object
                  required: [id]
                  properties:
                    id:
                      type: integer
                    total:
                      type: number
            """;
        var yamlV2 = yamlV1.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("        total:\n          type: number", "", StringComparison.Ordinal);
        var parsed = OpenApiArtifactDiff.Parse("api/openapi.yaml", yamlV1);
        Assert.True(parsed.IsComplete);
        Assert.Contains(parsed.Operations, op => op.Method == "GET" && op.Route == "/api/orders/{id}" && op.OperationId == "getOrder");
        Assert.Contains(parsed.Schemas, schema => schema.Name == "OrderDto" && schema.PropertyNames.Contains("total"));
        var result = OpenApiArtifactDiff.Diff("api/openapi.yaml", yamlV1, yamlV2);
        Assert.Contains(result.Changes, change => change.Kind == "property_removed" && change.Key == "OrderDto" && change.IsBreaking);
    }

    [Fact]
    public async Task Absent_artifact_runs_in_semantic_only_mode()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Api/OrdersController.cs"] = OrdersController });
        using var current = SolutionOf(repo, ("Api/OrdersController.cs", OrdersController));
        var generation = GenerationOf(repo, current.CurrentSolution, current.CurrentSolution, []);
        var index = await ContractIndexBuilder.BuildOnceAsync(repo.Root, generation, null, TestContext.Current.CancellationToken);

        Assert.False(index.HasCommittedArtifact);
        Assert.Empty(index.ArtifactPaths);
        Assert.True(index.IsComplete);
        Assert.Contains(index.Operations, op => op.Method == "GET" && op.NormalizedRoute == "/api/orders/{id}");
    }

    [Fact]
    public async Task Generated_client_index_traces_direct_and_one_hop_wrapper_imports()
    {
        using var repo = ClientFixture();
        using var current = SolutionOf(repo, ("Api/OrdersController.cs", OrdersController));
        var generation = GenerationOf(repo, current.CurrentSolution, current.CurrentSolution, [FrontendRootOf(repo)]);
        var fake = new FakeFrontendBackend
        {
            Scans =
            [
                new FrontendFileScan("src/api/schema.ts", [], ["paths", "components"], true, 3, true, "openapi-typescript"),
                new FrontendFileScan("src/api/client.ts", ["./schema"], ["getOrder"], false, 2),
                new FrontendFileScan("src/orders.ts", ["./api/client"], ["load"], false, 2),
                new FrontendFileScan("src/direct.ts", ["./api/schema"], ["P"], false, 2),
                new FrontendFileScan("src/orders.test.ts", ["./api/client"], ["x"], false, 2),
            ],
        };
        var clients = await GeneratedClientIndexer.IndexAsync(repo.Root, generation, fake, TestContext.Current.CancellationToken);

        Assert.True(clients.IsComplete);
        Assert.Equal(["src/api/schema.ts"], clients.GeneratedClientPaths);
        Assert.Equal("openapi-typescript", clients.GeneratorHints["src/api/schema.ts"]);
        Assert.Contains(clients.Edges, edge => edge.SourcePath == "src/direct.ts" && edge.TargetPath == "src/api/schema.ts" && edge.Relation == "imports_client");
        Assert.Contains(clients.Edges, edge => edge.SourcePath == "src/orders.ts" && edge.TargetPath == "src/api/client.ts" && edge.Relation == "imports_wrapper");
        Assert.Contains(clients.Edges, edge => edge.SourcePath == "src/orders.ts" && edge.TargetPath == "src/api/schema.ts" && edge.Relation == "via_wrapper" && edge.Confidence == 0.55);
        Assert.Contains(clients.Edges, edge => edge.SourcePath == "src/orders.test.ts" && edge.TargetPath == "src/api/schema.ts" && edge.Relation == "via_wrapper" && edge.TargetKind == "frontend_test");
    }

    [Fact]
    public async Task Generated_client_detection_falls_back_to_disk_evidence_without_a_frontend_backend()
    {
        using var repo = ClientFixture();
        using var current = SolutionOf(repo, ("Api/OrdersController.cs", OrdersController));
        var generation = GenerationOf(repo, current.CurrentSolution, current.CurrentSolution, [FrontendRootOf(repo)]);
        var clients = await GeneratedClientIndexer.IndexAsync(repo.Root, generation, null, TestContext.Current.CancellationToken);

        Assert.Contains("src/api/schema.ts", clients.GeneratedClientPaths);
        Assert.Contains(clients.Edges, edge => edge.SourcePath == "src/orders.ts" && edge.TargetPath == "src/api/schema.ts");
    }

    [Fact]
    public async Task Builder_caches_per_generation_and_flags_stale_contract_conflicts()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Api/OrdersController.cs"] = OrdersController,
            ["openapi.json"] = OpenApiV1,
            ["package.json"] = """{ "name": "web", "dependencies": { "openapi-typescript": "^7.0.0" } }""",
            ["src/api/schema.ts"] = "// Code generated by openapi-typescript. Do not edit.\nexport interface paths {}\n",
        });
        using var current = SolutionOf(repo, ("Api/OrdersController.cs", OrdersController));
        var generation = GenerationOf(repo, current.CurrentSolution, current.CurrentSolution, [FrontendRootOf(repo)]);
        var builder = new ContractIndexBuilder();
        var first = await builder.BuildAsync(repo.Root, generation, null, TestContext.Current.CancellationToken);
        var second = await builder.BuildAsync(repo.Root, generation, null, TestContext.Current.CancellationToken);

        Assert.Same(first, second);
        Assert.Contains("src/api/schema.ts", first.GeneratedClientPaths);
        var conflicts = first.StaleContractConflicts([repo.PathOf("Api/OrdersController.cs")]);
        Assert.Contains(conflicts, conflict => conflict.Contains("stale contract artifact", StringComparison.Ordinal));
        Assert.Contains(conflicts, conflict => conflict.Contains("stale generated client", StringComparison.Ordinal));
        Assert.Empty(first.StaleContractConflicts([repo.PathOf("openapi.json"), repo.PathOf("src/api/schema.ts")]));
    }

    [Fact]
    public async Task Contract_first_repository_yields_artifact_operations_without_endpoints()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["openapi.json"] = OpenApiV1,
            ["package.json"] = """{ "name": "web", "dependencies": { "openapi-typescript": "^7.0.0" } }""",
            ["src/api/schema.ts"] = "// Code generated by openapi-typescript. Do not edit.\nexport interface paths {}\n",
        });
        using var current = SolutionOf(repo);
        var generation = GenerationOf(repo, current.CurrentSolution, current.CurrentSolution, [FrontendRootOf(repo)]);
        var index = await ContractIndexBuilder.BuildOnceAsync(repo.Root, generation, null, TestContext.Current.CancellationToken);

        Assert.True(index.HasCommittedArtifact);
        Assert.Contains(index.Operations, op => op.OperationId == "getOrder");
        Assert.Contains(index.Edges, edge => edge.Relation == "generates_client" && edge.SourcePath == "openapi.json" && edge.TargetPath == "src/api/schema.ts");
    }

    private static FixtureRepo ClientFixture() => FixtureRepo.CreateEmpty(new Dictionary<string, string>
    {
        ["Api/OrdersController.cs"] = OrdersController,
        ["package.json"] = """
            {
              "name": "web",
              "dependencies": { "openapi-typescript": "^7.0.0", "orval": "^7.0.0" },
              "scripts": { "generate": "openapi-typescript openapi.json -o src/api/schema.ts" }
            }
            """,
        ["src/api/schema.ts"] = "// Code generated by openapi-typescript. Do not edit.\nexport interface paths {}\nexport interface components {}\n",
        ["src/api/client.ts"] = "import type { paths } from \"./schema\";\nexport const getOrder = (id: number) => id;\n",
        ["src/orders.ts"] = "import { getOrder } from \"./api/client\";\nexport const load = () => getOrder(1);\n",
        ["src/direct.ts"] = "import type { paths } from \"./api/schema\";\nexport type P = paths;\n",
        ["src/orders.test.ts"] = "import { getOrder } from \"./api/client\";\nexport const x = getOrder(1);\n",
    });

    private static FrontendNode FrontendRootOf(FixtureRepo repo) => new()
    {
        RootDirectory = repo.PathOf("."),
        PackageJsonPath = repo.PathOf("package.json"),
        Name = "web",
    };

    private static string HeadOf(FixtureRepo repo) =>
        FixtureRepo.Run(repo.Root.Path, "git", "rev-parse", "HEAD").Trim();

    private static Generation GenerationOf(FixtureRepo repo, Solution current, Solution baseline, IReadOnlyList<FrontendNode> frontendRoots)
    {
        var graph = RepoGraph.FromStored([ProjectOf(repo)], [], frontendRoots);
        return new Generation(0, HeadOf(repo), current, current, baseline, baseline, graph, [], [], 0, [], 0, 0);
    }

    private static ProjectNode ProjectOf(FixtureRepo repo) => new()
    {
        Path = repo.PathOf("Api/Api.csproj"),
        Name = "Api",
        Directory = repo.PathOf("Api"),
        References = [],
        Sources = new HashSet<RepoPath>(),
        EvaluationInputs = new HashSet<RepoPath> { repo.PathOf("Api/Api.csproj") },
        AssetsFile = repo.PathOf("Api/obj/project.assets.json"),
        IsTest = false,
        IsExecutable = true,
        UsesTestingPlatform = false,
        Framework = TestFramework.Unknown,
        RequiresContainerRuntime = false,
        TargetPaths = [],
    };

    private static AdhocWorkspace SolutionOf(FixtureRepo repo, params (string Relative, string Text)[] documents)
    {
        var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var solution = workspace.CurrentSolution
            .AddProject(ProjectInfo.Create(projectId, VersionStamp.Create(), "Api", "Api", LanguageNames.CSharp, filePath: repo.Full("Api/Api.csproj"))
                .WithCompilationOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                .WithMetadataReferences([MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]));
        foreach (var (relative, text) in documents)
            solution = solution.AddDocument(DocumentId.CreateNewId(projectId), Path.GetFileName(relative), text, filePath: repo.Full(relative));
        workspace.TryApplyChanges(solution);
        return workspace;
    }

    private sealed class FakeFrontendBackend : IFrontendBackend
    {
        public IReadOnlyList<FrontendFileScan> Scans { get; init; } = [];

        public Task<FrontendCheckResult> CheckFilesAsync(RepoRoot root, RepoGraph graph, IReadOnlyList<RepoPath> files, IReadOnlyDictionary<RepoPath, string?>? overlays, CancellationToken ct) =>
            Task.FromResult(new FrontendCheckResult([], files.Count, null, []));

        public Task<FrontendCheckResult> LintFilesAsync(RepoRoot root, RepoGraph graph, IReadOnlyList<RepoPath> files, bool applyFix, CancellationToken ct) =>
            Task.FromResult(new FrontendCheckResult([], files.Count, null, []));

        public Task<IReadOnlyList<FrontendAutoFixResult>> PlanAutoFixAsync(RepoRoot root, RepoGraph graph, IReadOnlyList<RepoPath> files, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<FrontendAutoFixResult>>([]);

        public Task<FrontendTestResult> RunAffectedTestsAsync(RepoRoot root, RepoGraph graph, IReadOnlyList<RepoPath> changedFiles, bool runAll, int maxFailures, CancellationToken ct) =>
            Task.FromResult(new FrontendTestResult(true, 0, 0, 0, 0, [], "", false));

        public Task<IReadOnlyList<FrontendFileScan>> ScanFilesAsync(RepoRoot root, RepoGraph graph, IReadOnlyList<RepoPath> files, CancellationToken ct) =>
            Task.FromResult(Scans);

        public Task<FrontendMergeResult> MergeThreeWayAsync(RepoRoot root, RepoPath path, string baseText, string leftText, string rightText, CancellationToken ct) =>
            Task.FromResult(new FrontendMergeResult(false, null, "the fake backend declines"));

        public Task<string?> OutlineAsync(RepoRoot root, RepoGraph graph, IReadOnlyList<RepoPath> files, bool typesOnly, CancellationToken ct) =>
            Task.FromResult<string?>(null);

        public Task<IReadOnlyList<(string Path, int Line, int Column, string LineText, string Kind)>> FindRefsAsync(RepoRoot root, RepoGraph graph, RepoPath file, int line, int column, int maxRefs, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<(string Path, int Line, int Column, string LineText, string Kind)>>([]);

        public long GetMemoryUsageBytes() => 0;

        public Task ShedAsync(CancellationToken ct) => Task.CompletedTask;

        public void Dispose()
        {
        }
    }
}
