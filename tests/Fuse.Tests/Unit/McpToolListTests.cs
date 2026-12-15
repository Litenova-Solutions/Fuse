using System.Text.Json;
using Fuse.Mcp;
namespace Fuse.Tests.Unit;

/// <summary>The tool list every MCP host reads first: twelve tools, each with an object schema that parses.</summary>
public class McpToolListTests
{
    [Fact]
    public void Every_tool_has_an_object_schema()
    {
        Assert.Equal(
            [
                "fuse_check",
                "fuse_inspect",
                "fuse_refactor_preview",
                "fuse_status",
                "fuse_judge",
                "fuse_plan",
                "fuse_test",
                "fuse_build",
                "fuse_refactor_apply",
                "fuse_session",
                "fuse_gate",
                "fuse_swarm",
            ],
            McpCommand.Tools.Select(t => t.Name));
        foreach (var tool in McpCommand.Tools)
        {
            Assert.Equal(JsonValueKind.Object, tool.InputSchema.ValueKind);
            Assert.Equal("object", tool.InputSchema.GetProperty("type").GetString());
        }
    }

    [Fact]
    public void Inspect_is_read_only_and_idempotent()
    {
        var tool = Assert.Single(McpCommand.Tools, t => t.Name == "fuse_inspect");

        Assert.True(tool.Annotations?.ReadOnlyHint);
        Assert.True(tool.Annotations?.IdempotentHint);
        Assert.False(tool.Annotations?.DestructiveHint);
        Assert.False(tool.Annotations?.OpenWorldHint);
    }

    [Fact]
    public void Refactor_preview_is_read_only_and_refactor_apply_is_not_read_only_but_never_destructive()
    {
        var preview = Assert.Single(McpCommand.Tools, t => t.Name == "fuse_refactor_preview");
        Assert.True(preview.Annotations?.ReadOnlyHint);
        Assert.True(preview.Annotations?.IdempotentHint);
        Assert.False(preview.Annotations?.DestructiveHint);
        Assert.False(preview.Annotations?.OpenWorldHint);

        var apply = Assert.Single(McpCommand.Tools, t => t.Name == "fuse_refactor_apply");
        Assert.False(apply.Annotations?.ReadOnlyHint);
        Assert.False(apply.Annotations?.DestructiveHint);
        Assert.False(apply.Annotations?.OpenWorldHint);
    }

    [Fact]
    public void Inspect_requires_mode_and_refactor_requires_operation()
    {
        var inspect = Assert.Single(McpCommand.Tools, t => t.Name == "fuse_inspect");
        var preview = Assert.Single(McpCommand.Tools, t => t.Name == "fuse_refactor_preview");
        var apply = Assert.Single(McpCommand.Tools, t => t.Name == "fuse_refactor_apply");

        Assert.Equal(["mode"], Required(inspect));
        Assert.Equal(["operation"], Required(preview));
        Assert.Equal(["operation"], Required(apply));
    }

    private static string[] Required(ModelContextProtocol.Protocol.Tool tool)
    {
        if (!tool.InputSchema.TryGetProperty("required", out var required))
            return [];
        return [.. required.EnumerateArray().Select(element => element.GetString() ?? "")];
    }
}
