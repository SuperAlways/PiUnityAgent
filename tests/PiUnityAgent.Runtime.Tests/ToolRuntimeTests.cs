using System.Text.Json.Nodes;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Agent;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

// 工具运行时（P5.5 Task 7 起）：文件内私有 StubTool 供 ToolAdapter / ToolRegistry / AgentLoop 的测试共用。
file sealed class StubTool : ITool
{
    internal StubTool(string name, string description = "", ToolExecutionMode executionMode = ToolExecutionMode.Sequential)
    {
        Name = name;
        Description = description;
        ExecutionMode = executionMode;
    }

    public string Name { get; set; }
    public string Description { get; set; }
    public JsonObject Parameters { get; set; } = new JsonObject { ["type"] = "object" };
    public SideEffectKind SideEffect { get; set; } = SideEffectKind.Idempotent;
    public ToolExecutionMode ExecutionMode { get; set; }

    public Func<JsonObject, JsonNode?>? Prepare { get; set; }

    public Func<ToolInvocation, IToolContext, CancellationToken, Task<AgentToolResult>>? OnExecute { get; set; }

    public JsonNode? PrepareArguments(JsonObject raw) => Prepare?.Invoke(raw);

    public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
        => OnExecute is null
            ? Task.FromResult(new AgentToolResult())
            : OnExecute(invocation, ctx, ct);
}

public sealed class ToolAdapterTests
{
    [Fact]
    public async Task ToAgentTool_maps_the_six_gaps_and_builds_the_invocation()
    {
        var tool = new StubTool("echo", "描述", ToolExecutionMode.Parallel)
        {
            Prepare = raw => new JsonObject { ["prepared"] = raw["raw"]?.DeepClone() },
        };
        ToolInvocation? seen = null;

        var agentTool = ToolAdapter.ToAgentTool(tool, (_, inv, _) =>
        {
            seen = inv;
            return Task.FromResult(new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "ok" } } });
        });

        Assert.Equal("echo", agentTool.Name);
        Assert.Equal("echo", agentTool.Label);
        Assert.Equal("描述", agentTool.Description);
        Assert.Same(tool.Parameters, agentTool.Parameters);
        Assert.Equal(ToolExecutionMode.Parallel, agentTool.ExecutionMode);
        Assert.Null(agentTool.ConstrainedSampling);
        Assert.Null(agentTool.OutputSchema);
        Assert.Null(agentTool.Replay);

        var prepared = agentTool.PrepareArguments!(new JsonObject { ["raw"] = 1 });
        Assert.Equal(1, prepared!["prepared"]!.GetValue<int>());

        var args = new JsonObject { ["x"] = 2 };
        var result = await agentTool.Execute("call-1", args, CancellationToken.None, null);

        Assert.False(result.IsError);
        Assert.Equal("call-1", seen!.ToolCallId);
        Assert.Equal("call-1", seen.InputId);          // InputId = ToolCallId（非空时）
        Assert.Equal("echo", seen.Name);
        Assert.Same(args, seen.Arguments);
    }

    [Fact]
    public async Task ToAgentTool_normalizes_exceptions_and_null_results_to_tool_execution_failed()
    {
        var throwing = ToolAdapter.ToAgentTool(new StubTool("t"), (_, _, _) =>
            throw new InvalidOperationException("boom"));
        var r1 = await throwing.Execute("c1", new JsonObject(), CancellationToken.None, null);
        Assert.True(r1.IsError);
        Assert.Contains("boom", ToolAdapter.TextOf(r1.Content));
        Assert.Equal("tool_execution_failed", r1.Details!["code"]!.GetValue<string>());

        var returningNull = ToolAdapter.ToAgentTool(new StubTool("t"), (_, _, _) => Task.FromResult<AgentToolResult>(null!));
        var r2 = await returningNull.Execute("c2", new JsonObject(), CancellationToken.None, null);
        Assert.True(r2.IsError);
        Assert.Contains("tool returned null", ToolAdapter.TextOf(r2.Content));
        Assert.Equal("tool_execution_failed", r2.Details!["code"]!.GetValue<string>());
    }

    [Fact]
    public void Summarize_truncates_to_two_hundred_chars_and_InputIdOf_derives_a_stable_id()
    {
        Assert.Equal("", ToolAdapter.Summarize(null));
        Assert.Equal("short", ToolAdapter.Summarize("short"));
        var longText = new string('a', 500);
        var summary = ToolAdapter.Summarize(longText);
        Assert.Equal(201, summary.Length);             // 200 + "…"
        Assert.EndsWith("…", summary);

        Assert.Equal("call-9", ToolAdapter.InputIdOf("call-9"));
        var derived = ToolAdapter.InputIdOf("");
        Assert.StartsWith("rt-", derived);
        Assert.Equal(11, derived.Length);
    }

    [Fact]
    public void Summarize_truncates_by_character_and_appends_the_ellipsis()
    {
        Assert.Equal(200 + 1, ToolAdapter.Summarize(new string('b', 201)).Length);
        Assert.Equal(new string('b', 200) + "…", ToolAdapter.Summarize(new string('b', 201)));
    }
}
