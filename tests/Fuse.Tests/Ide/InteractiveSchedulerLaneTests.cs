using Fuse.Engine.Scheduling;
using Fuse.Protocol.Lsp;
using Fuse.Protocol.Requests;
namespace Fuse.Tests.Ide;

public class InteractiveSchedulerLaneTests
{
    [Fact]
    public void All_lsp_requests_run_on_interactive_lane_above_agent_and_background()
    {
        EngineRequest[] lspRequests =
        [
            new EngineRequest.LspSyncDocument("c1", "A.cs", "open", "class A {}", 1),
            new EngineRequest.LspLocations("c1", "definition", "A.cs", 0, 0),
            new EngineRequest.LspHover("c1", "A.cs", 0, 0),
            new EngineRequest.LspDocumentSymbol("c1", "A.cs"),
            new EngineRequest.LspWorkspaceSymbol("A"),
            new EngineRequest.LspSemanticTokens("c1", "A.cs"),
            new EngineRequest.LspInlayHints("c1", "A.cs", 0, 10),
            new EngineRequest.LspCodeLens("c1", "A.cs"),
            new EngineRequest.LspCallHierarchy("c1", "prepare", "A.cs", 0, 0),
            new EngineRequest.LspRename("c1", "A.cs", 0, 0, "B", PrepareOnly: true),
            new EngineRequest.LspCodeAction("c1", "A.cs", new LspRange { StartLine = 0, StartCharacter = 0, EndLine = 0, EndCharacter = 1 }),
        ];

        foreach (var request in lspRequests)
            Assert.Equal(SchedulerLane.Interactive, Scheduler.LaneFor(request));

        Assert.True(SchedulerLane.Interactive < SchedulerLane.Agent);
        Assert.True(SchedulerLane.Agent < SchedulerLane.Background);
        Assert.Equal(SchedulerLane.Agent, Scheduler.LaneFor(new EngineRequest.CheckChanges(WaitForLoad: true)));
    }
}
