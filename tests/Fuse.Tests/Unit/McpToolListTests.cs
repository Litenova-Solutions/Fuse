using System.Text.Json;
using Fuse.Mcp;
namespace Fuse.Tests.Unit;

/// <summary>The tool list every MCP host reads first: five tools, each with an object schema that parses.</summary>
public class McpToolListTests
{
    [Fact]
    public void Every_tool_has_an_object_schema()
    {
        Assert.Equal(["fuse_check", "fuse_test", "fuse_build", "fuse_inspect", "fuse_refactor"], McpCommand.Tools.Select(t => t.Name));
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
    public void Refactor_is_not_read_only_but_never_destructive()
    {
        var tool = Assert.Single(McpCommand.Tools, t => t.Name == "fuse_refactor");

        Assert.False(tool.Annotations?.ReadOnlyHint);
        Assert.False(tool.Annotations?.DestructiveHint);
        Assert.False(tool.Annotations?.OpenWorldHint);
    }

    [Fact]
    public void Inspect_requires_mode_and_refactor_requires_operation()
    {
        var inspect = Assert.Single(McpCommand.Tools, t => t.Name == "fuse_inspect");
        var refactor = Assert.Single(McpCommand.Tools, t => t.Name == "fuse_refactor");

        Assert.Equal(["mode"], Required(inspect));
        Assert.Equal(["operation"], Required(refactor));
    }

    private static string[] Required(ModelContextProtocol.Protocol.Tool tool)
    {
        if (!tool.InputSchema.TryGetProperty("required", out var required))
            return [];
        return [.. required.EnumerateArray().Select(element => element.GetString() ?? "")];
    }
}
