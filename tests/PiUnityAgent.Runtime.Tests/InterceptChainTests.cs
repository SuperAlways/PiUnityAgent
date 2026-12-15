using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Agent;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;
using Xunit;
using AgentLoop = PiUnityAgent.Runtime.Host.Assembly.AgentLoop;

namespace PiUnityAgent.Runtime.Tests;

file sealed class ContentProbeTool : ITool
{
    private readonly Func<AgentToolResult> _result;
    internal ContentProbeTool(string name, Func<AgentToolResult> result) { Name = name; _result = result; }
    public string Name { get; }
    public string Description => string.Empty;
    public JsonObject Parameters { get; } = new JsonObject();
    public SideEffectKind SideEffect => SideEffectKind.Idempotent;
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;
    public JsonNode? PrepareArguments(JsonObject raw) => null;
    public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
        => Task.FromResult(_result());
}

public sealed class ToolResultInvalidTests
{
    private static async Task<ToolResultMessage> RunOnce(ITool tool, params string[] extra)
    {
        var (loop, port, _, facts) = TestLoop.Create(tools: new[] { tool });
        port.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall(tool.Name, new JsonObject(), "call-1"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });
        await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        var entry = facts.Tail(50, new[] { EntryKind.Message }).OfType<MessageEntry>()
            .Select(e => e.Message).OfType<ToolResultMessage>().Single(m => m.ToolCallId == "call-1");
        return entry;
    }

    [Fact]
    public async Task Thinking_or_toolcall_blocks_become_a_single_error_text_with_code()
    {
        var thinking = await RunOnce(new ContentProbeTool("bad", () => new AgentToolResult
        {
            Content = new ContentBlock[] { new ThinkingContent { Thinking = "x" } },
            Details = new JsonObject { ["modCode"] = 7 },
        }));

        Assert.True(thinking.IsError);
        var only = Assert.Single(thinking.Content);
        Assert.Equal(
            "Tool result contains unsupported content blocks: only text and image are allowed.",
            Assert.IsType<TextContent>(only).Text);
        var details = Assert.IsType<JsonObject>(thinking.Details);
        Assert.Equal("tool_result_invalid", details["code"]!.GetValue<string>());
        Assert.Equal(7, details["modCode"]!.GetValue<int>());

        var callBlock = await RunOnce(new ContentProbeTool("bad2", () => new AgentToolResult
        {
            Content = new ContentBlock[] { Faux.ToolCall("other", new JsonObject(), "nested") },
        }));
        Assert.True(callBlock.IsError);
        Assert.Equal("tool_result_invalid", Assert.IsType<JsonObject>(callBlock.Details)["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Text_and_image_are_valid_and_invalid_wins_over_the_16kb_truncation()
    {
        var valid = await RunOnce(new ContentProbeTool("ok", () => new AgentToolResult
        {
            Content = new ContentBlock[]
            {
                new TextContent { Text = new string('a', 10) },
                new ImageContent { Data = "eA==", MimeType = "image/png" },
            },
        }));
        Assert.False(valid.IsError);
        Assert.Equal(2, valid.Content.Count);
        Assert.Equal(new string('a', 10), Assert.IsType<TextContent>(valid.Content[0]).Text);

        // 大 ThinkingContent（> 16 KB）→ 仍按 invalid：单一文本、无 artifact:// 指路块
        var huge = await RunOnce(new ContentProbeTool("huge", () => new AgentToolResult
        {
            Content = new ContentBlock[] { new ThinkingContent { Thinking = new string('t', 20 * 1024) } },
        }));
        Assert.True(huge.IsError);
        var only = Assert.Single(huge.Content);
        var text = Assert.IsType<TextContent>(only).Text;
        Assert.Equal("Tool result contains unsupported content blocks: only text and image are allowed.", text);
        Assert.DoesNotContain("artifact://", text);
        Assert.Equal("tool_result_invalid", Assert.IsType<JsonObject>(huge.Details)["code"]!.GetValue<string>());
    }
}
