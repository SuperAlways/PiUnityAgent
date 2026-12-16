using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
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

file sealed class AccumTool : ITool
{
    internal AccumTool(string name) => Name = name;
    internal int Executions { get; private set; }
    public string Name { get; }
    public string Description => string.Empty;
    public JsonObject Parameters { get; } = new JsonObject();
    public SideEffectKind SideEffect => SideEffectKind.Accumulative;
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;
    public JsonNode? PrepareArguments(JsonObject raw) => null;
    public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
    {
        Executions++;
        return Task.FromResult(new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "hit" } } });
    }
}

public sealed class CompactNavigateHookTests
{
    private static async Task SeedAsync(ExtensionTestRig rig)
    {
        await rig.Facts.AppendAsync(new MessageEntry { Message = new UserMessage { Content = MessageContent.From(new string('a', 40)), Timestamp = 1 } }, CancellationToken.None);
        await rig.Facts.AppendAsync(new MessageEntry { Message = Faux.AssistantMessage(new string('b', 40)) }, CancellationToken.None);
        await rig.Facts.AppendAsync(new MessageEntry { Message = new UserMessage { Content = MessageContent.From(new string('c', 40)), Timestamp = 3 } }, CancellationToken.None);
        await rig.Facts.AppendAsync(new MessageEntry { Message = Faux.AssistantMessage(new string('d', 40)) }, CancellationToken.None);
    }

    [Fact]
    public async Task OnBeforeCompact_veto_returns_Cancelled_without_events_and_is_asked_again_next_time()
    {
        using var rig = new ExtensionTestRig();
        await SeedAsync(rig);
        rig.State.SetModel("faux-1", "faux", 128_000);
        rig.Faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("摘要")) });
        var asked = 0;
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeCompact((proposal, _) =>
            {
                asked++;
                return new ValueTask<CompactDecision>(asked == 1 ? CompactDecision.Veto("别压") : CompactDecision.Approve());
            });
            return Task.CompletedTask;
        }));
        var seen = new List<AgentSessionEvent>();
        using var sub = rig.Events.Subscribe(seen.Add, null);

        var vetoed = await rig.Loop.CompactAsync(CompactionMode.AfterRun, new CompactionParameters(TargetRatio: 0.0001f), CancellationToken.None);
        while (rig.Events.Drain(64) > 0) { }

        Assert.Equal(CompactionStatus.Cancelled, vetoed.Status);
        Assert.Equal("别压", vetoed.ErrorMessage);
        Assert.Null(vetoed.SummaryEntryId);
        Assert.Equal(1, asked);
        Assert.False(rig.State.Status.IsCompacting);
        Assert.IsNotType<CompactionEntry>(rig.Facts.Index.Path[^1]);
        Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.CompactionStarted);
        Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.CompactionEnded);

        var approved = await rig.Loop.CompactAsync(CompactionMode.AfterRun, new CompactionParameters(TargetRatio: 0.0001f), CancellationToken.None);
        Assert.Equal(CompactionStatus.Completed, approved.Status);
        Assert.Equal(2, asked);     // 只否决这一次：第二次照常问、放行
    }

    [Fact]
    public async Task OnBeforeCompact_throwing_handler_is_skipped_and_compaction_proceeds()
    {
        using var rig = new ExtensionTestRig();
        await SeedAsync(rig);
        rig.State.SetModel("faux-1", "faux", 128_000);
        rig.Faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("摘要")) });
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeCompact((_, _) => throw new InvalidOperationException("boom"));
            return Task.CompletedTask;
        }));

        var result = await rig.Loop.CompactAsync(CompactionMode.AfterRun, new CompactionParameters(TargetRatio: 0.0001f), CancellationToken.None);
        Assert.Equal(CompactionStatus.Completed, result.Status);
        Assert.Contains(rig.Facts.Diagnostics, d => d.Message == "扩展 OnBeforeCompact 抛出异常已忽略：InvalidOperationException");
    }

    [Fact]
    public async Task OnBeforeNavigate_veto_throws_before_summary_and_touches_nothing()
    {
        using var rig = new ExtensionTestRig();
        var u1 = await rig.Facts.AppendAsync(new MessageEntry { Message = new UserMessage { Content = MessageContent.From("喂"), Timestamp = 1 } }, CancellationToken.None);
        await rig.Facts.AppendAsync(new MessageEntry { Message = Faux.AssistantMessage("嗯") }, CancellationToken.None);
        var leafBefore = rig.Facts.Index.LeafId;
        var countBefore = rig.Facts.Tail(50, null).Count;
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeNavigate((_, _) => new ValueTask<NavigateDecision>(NavigateDecision.Veto("不许去")));
            return Task.CompletedTask;
        }));
        var seen = new List<AgentSessionEvent>();
        using var sub = rig.Events.Subscribe(seen.Add, null);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rig.Loop.NavigateTreeAsync(u1.Id, new NavigateOptions(Summarize: true), CancellationToken.None));
        while (rig.Events.Drain(64) > 0) { }

        Assert.Equal("导航被扩展拒绝：不许去", ex.Message);
        Assert.Equal(leafBefore, rig.Facts.Index.LeafId);
        Assert.Equal(countBefore, rig.Facts.Tail(50, null).Count);
        Assert.Equal(0, rig.Faux.State.CallCount);           // 摘要在 veto 之后，没发生
        Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.Navigated);
        Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.CompactionStarted);

        // 空理由 → 固定消息
        using var rig2 = new ExtensionTestRig();
        var v1 = await rig2.Facts.AppendAsync(new MessageEntry { Message = new UserMessage { Content = MessageContent.From("喂"), Timestamp = 1 } }, CancellationToken.None);
        rig2.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeNavigate((_, _) => new ValueTask<NavigateDecision>(NavigateDecision.Veto("")));
            return Task.CompletedTask;
        }));
        var ex2 = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rig2.Loop.NavigateTreeAsync(v1.Id, new NavigateOptions(Summarize: false), CancellationToken.None));
        Assert.Equal("导航被扩展拒绝", ex2.Message);
    }

    [Fact]
    public async Task OnBeforeNavigate_DriftNote_replaces_default_and_injects_even_without_writes()
    {
        // Summarize:false → 单插 SystemMessage 的 MessageEntry
        using var rig = new ExtensionTestRig();
        var u1 = await rig.Facts.AppendAsync(new MessageEntry { Message = new UserMessage { Content = MessageContent.From("喂"), Timestamp = 1 } }, CancellationToken.None);
        await rig.Facts.AppendAsync(new MessageEntry { Message = Faux.AssistantMessage("嗯") }, CancellationToken.None);
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeNavigate((_, _) => new ValueTask<NavigateDecision>(NavigateDecision.Approve("世界变了，重新观察")));
            return Task.CompletedTask;
        }));
        var seen = new List<AgentSessionEvent>();
        using var sub = rig.Events.Subscribe(seen.Add, null);

        await rig.Loop.NavigateTreeAsync(u1.Id, new NavigateOptions(Summarize: false), CancellationToken.None);
        while (rig.Events.Drain(64) > 0) { }
        var systemEntry = Assert.IsType<MessageEntry>(rig.Facts.Index.Path[^1]);
        Assert.Equal("世界变了，重新观察", EntrySerializer.ExtractText(Assert.IsType<SystemMessage>(systemEntry.Message).Content));
        var nav = Assert.IsType<NavigatedPayload>(seen.Single(e => e.Kind == AgentSessionEventKind.Navigated).Payload);
        Assert.True(nav.InjectedDriftNote);

        // Summarize:true + writes==0 → 并进 BranchSummaryEntry.Summary，无额外 system entry
        using var rig2 = new ExtensionTestRig();
        var v1 = await rig2.Facts.AppendAsync(new MessageEntry { Message = new UserMessage { Content = MessageContent.From("喂"), Timestamp = 1 } }, CancellationToken.None);
        await rig2.Facts.AppendAsync(new MessageEntry { Message = Faux.AssistantMessage("嗯") }, CancellationToken.None);
        rig2.Faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("分支摘要")) });
        rig2.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeNavigate((_, _) => new ValueTask<NavigateDecision>(NavigateDecision.Approve("世界变了，重新观察")));
            return Task.CompletedTask;
        }));
        await rig2.Loop.NavigateTreeAsync(v1.Id, new NavigateOptions(Summarize: true), CancellationToken.None);
        var summaryEntry = Assert.IsType<BranchSummaryEntry>(rig2.Facts.Index.Path[^1]);
        Assert.Equal("分支摘要\n\n世界变了，重新观察", summaryEntry.Summary);
        Assert.DoesNotContain(rig2.Facts.Index.Path.Skip(1), e => e is MessageEntry { Message: SystemMessage });

        // writes > 0 且扩展给 note → 只有扩展文案（不含默认句）
        var accum = new AccumTool("hit");
        using var rig3 = new ExtensionTestRig(tools: new ITool[] { accum });
        var w1 = await rig3.Facts.AppendAsync(new MessageEntry { Message = new UserMessage { Content = MessageContent.From("问"), Timestamp = 1 } }, CancellationToken.None);
        rig3.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("hit", new JsonObject(), "c1"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("答案")),
        });
        await rig3.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        rig3.Faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("分支摘要")) });
        rig3.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeNavigate((_, _) => new ValueTask<NavigateDecision>(NavigateDecision.Approve("自定义漂移")));
            return Task.CompletedTask;
        }));
        await rig3.Loop.NavigateTreeAsync(w1.Id, new NavigateOptions(Summarize: true), CancellationToken.None);
        var merged = Assert.IsType<BranchSummaryEntry>(rig3.Facts.Index.Path[^1]);
        Assert.Equal("分支摘要\n\n自定义漂移", merged.Summary);
        Assert.DoesNotContain("世界已发生变化", merged.Summary);

        // Review Focus #5：note 为空串 / null → P5.6 默认路径（writes==0 不注入）
        using var rig4 = new ExtensionTestRig();
        var x1 = await rig4.Facts.AppendAsync(new MessageEntry { Message = new UserMessage { Content = MessageContent.From("喂"), Timestamp = 1 } }, CancellationToken.None);
        await rig4.Facts.AppendAsync(new MessageEntry { Message = Faux.AssistantMessage("嗯") }, CancellationToken.None);
        rig4.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeNavigate((_, _) => new ValueTask<NavigateDecision>(NavigateDecision.Approve(string.Empty)));
            return Task.CompletedTask;
        }));
        var seen4 = new List<AgentSessionEvent>();
        using var sub4 = rig4.Events.Subscribe(seen4.Add, null);
        // brief 原文此处取 Index.Path.Count：导航到祖先 x1 会把 path 裁成 [x1]（2 → 1），不是"无新 entry"的判据；
        // 与 NavigationTests 同口径改取 Tail 总数（落盘条目数不增）。
        var countBefore4 = rig4.Facts.Tail(50, null).Count;
        await rig4.Loop.NavigateTreeAsync(x1.Id, new NavigateOptions(Summarize: false), CancellationToken.None);
        while (rig4.Events.Drain(64) > 0) { }
        Assert.Equal(countBefore4, rig4.Facts.Tail(50, null).Count);     // 无新 entry
        Assert.False(Assert.IsType<NavigatedPayload>(seen4.Single(e => e.Kind == AgentSessionEventKind.Navigated).Payload).InjectedDriftNote);
    }
}

public sealed class AfterToolCallChainTests
{
    private static ToolResultMessage LastResult(SessionFacts facts, string callId)
        => facts.Tail(50, new[] { EntryKind.Message }).OfType<MessageEntry>()
            .Select(e => e.Message).OfType<ToolResultMessage>().Last(m => m.ToolCallId == callId);

    private static string TextOf(ToolResultMessage m)
        => string.Concat(m.Content.OfType<TextContent>().Select(t => t.Text));

    private static void QueueToolCall(ExtensionTestRig rig, string tool, string callId)
        => rig.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall(tool, new JsonObject(), callId), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });

    [Fact]
    public async Task OnAfterToolCall_relays_patches_clears_structured_content_and_preserves_details()
    {
        using var rig = new ExtensionTestRig(tools: new ITool[]
        {
            new ContentProbeTool("probe", () => new AgentToolResult
            {
                Content = new ContentBlock[] { new TextContent { Text = "原始" } },
                StructuredContent = new JsonObject { ["k"] = 1 },
                Details = new JsonObject { ["d"] = 1 },
            }),
        });
        var sawText = "";
        var sawStructured = "unset";
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnAfterToolCall((_, _) => new ValueTask<AfterToolCallResult?>(new AfterToolCallResult(
                Content: new ContentBlock[] { new TextContent { Text = "A" } })));
            return Task.CompletedTask;
        }));
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnAfterToolCall((ctx, _) =>
            {
                sawText = Assert.IsType<TextContent>(ctx.Result.Content[0]).Text;
                sawStructured = ctx.Result.StructuredContent is null ? "null" : "not-null";
                return new ValueTask<AfterToolCallResult?>(new AfterToolCallResult(
                    Content: new ContentBlock[] { new TextContent { Text = "B" } },
                    Details: new JsonObject { ["patched"] = true }));
            });
            return Task.CompletedTask;
        }));
        QueueToolCall(rig, "probe", "call-18");

        var run = await rig.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        Assert.Equal(RunStatus.Completed, run.Status);
        var msg = LastResult(rig.Facts, "call-18");
        Assert.Equal("B", TextOf(msg));
        Assert.Equal("A", sawText);
        Assert.Equal("null", sawStructured);
        Assert.False(msg.IsError);
        Assert.True(Assert.IsType<JsonObject>(msg.Details)["patched"]!.GetValue<bool>());
    }

    [Fact]
    public async Task OnAfterToolCall_throwers_are_skipped_null_is_noop_and_IsError_patch_applies()
    {
        using var rig = new ExtensionTestRig(tools: new ITool[]
        {
            new ContentProbeTool("probe", () => new AgentToolResult
            {
                Content = new ContentBlock[] { new TextContent { Text = "原始" } },
            }),
        });
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnAfterToolCall((_, _) => throw new InvalidOperationException("boom"));
            return Task.CompletedTask;
        }));
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnAfterToolCall((_, _) => new ValueTask<AfterToolCallResult?>((AfterToolCallResult?)null));
            return Task.CompletedTask;
        }));
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnAfterToolCall((_, _) => new ValueTask<AfterToolCallResult?>((AfterToolCallResult?)new AfterToolCallResult(IsError: true)));
            return Task.CompletedTask;
        }));
        QueueToolCall(rig, "probe", "call-19");

        await rig.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        var msg = LastResult(rig.Facts, "call-19");
        Assert.True(msg.IsError);
        Assert.Equal("原始", TextOf(msg));
        Assert.Contains(rig.Facts.Diagnostics, d => d.Message == "扩展 OnAfterToolCall 抛出异常已忽略：InvalidOperationException");
    }

    [Fact]
    public async Task Gate_runs_after_the_AfterToolCall_chain_for_oversize_and_shrunk_results()
    {
        using var rig = new ExtensionTestRig(tools: new ITool[]
        {
            new ContentProbeTool("probe", () => new AgentToolResult
            {
                Content = new ContentBlock[] { new TextContent { Text = new string('s', 5 * 1024) } },
            }),
        });
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnAfterToolCall((_, _) => new ValueTask<AfterToolCallResult?>(new AfterToolCallResult(
                Content: new ContentBlock[] { new TextContent { Text = new string('x', 20 * 1024) } })));
            return Task.CompletedTask;
        }));
        QueueToolCall(rig, "probe", "call-20");

        await rig.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        var truncated = LastResult(rig.Facts, "call-20");
        Assert.False(truncated.IsError);
        Assert.Equal(2, truncated.Content.Count);
        var kept = Assert.IsType<TextContent>(truncated.Content[0]).Text;
        Assert.True(Encoding.UTF8.GetByteCount(kept) <= 16 * 1024);
        var pointer = Assert.IsType<TextContent>(truncated.Content[1]).Text;
        Assert.Contains("[truncated:", pointer);
        Assert.Contains("artifact://", pointer);
        Assert.Equal("tool_result_limit_exceeded", Assert.IsType<JsonObject>(truncated.Details)["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Chain_shrinking_an_oversize_tool_result_reenables_the_normal_path()
    {
        using var rig = new ExtensionTestRig(tools: new ITool[]
        {
            new ContentProbeTool("probe", () => new AgentToolResult
            {
                Content = new ContentBlock[] { new TextContent { Text = new string('s', 20 * 1024) } },
            }),
        });
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnAfterToolCall((_, _) => new ValueTask<AfterToolCallResult?>(new AfterToolCallResult(
                Content: new ContentBlock[] { new TextContent { Text = new string('y', 5 * 1024) } })));
            return Task.CompletedTask;
        }));
        QueueToolCall(rig, "probe", "call-21");

        await rig.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        var shrunk = LastResult(rig.Facts, "call-21");
        Assert.False(shrunk.IsError);
        var single = Assert.Single(shrunk.Content);
        Assert.Equal(5 * 1024, Assert.IsType<TextContent>(single).Text.Length);
        Assert.DoesNotContain("artifact://", Assert.IsType<TextContent>(single).Text);
        Assert.False(shrunk.Details is JsonObject d && d.ContainsKey("code"));
    }
}

file sealed class CountingGuard : IToolGuard
{
    private readonly List<string> _calls;
    private readonly string _reason;
    internal CountingGuard(List<string> calls, string reason = "guard-no") { _calls = calls; _reason = reason; }
    public ValueTask<ToolGuardDecision?> CheckAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
    {
        _calls.Add(invocation.ToolCallId);
        return new ValueTask<ToolGuardDecision?>(new ToolGuardDecision { Reason = _reason });
    }
}

file sealed class NestedCallerTool : ITool
{
    internal int Calls { get; private set; }
    public string Name => "outer";
    public string Description => string.Empty;
    public JsonObject Parameters { get; } = new JsonObject();
    public SideEffectKind SideEffect => SideEffectKind.Idempotent;
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;
    public JsonNode? PrepareArguments(JsonObject raw) => null;
    public async Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
    {
        Calls++;
        var inner = await ctx.ExecuteToolAsync("gift", new JsonObject { ["n"] = 1 }, ct);
        return new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "outer-ok" } } };
    }
}

public sealed class BeforeToolCallChainTests
{
    private static ToolResultMessage LastResult(SessionFacts facts, string callId)
        => facts.Tail(50, new[] { EntryKind.Message }).OfType<MessageEntry>()
            .Select(e => e.Message).OfType<ToolResultMessage>().Last(m => m.ToolCallId == callId);

    private static string TextOf(ToolResultMessage m)
        => string.Concat(m.Content.OfType<TextContent>().Select(t => t.Text));

    private static void QueueToolCall(ExtensionTestRig rig, string tool, string callId)
        => rig.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall(tool, new JsonObject(), callId), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });

    [Fact]
    public async Task OnBeforeToolCall_block_short_circuits_non_block_is_ignored_and_throwers_are_skipped()
    {
        var executed = 0;
        using var rig = new ExtensionTestRig(tools: new ITool[]
        {
            new ContentProbeTool("give", () => { executed++; return new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "给了" } } }; }),
        });
        var second = 0;
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeToolCall((_, _) => new ValueTask<BeforeToolCallResult?>(new BeforeToolCallResult(Block: true, Reason: "不行")));
            return Task.CompletedTask;
        }));
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeToolCall((_, _) => { second++; return new ValueTask<BeforeToolCallResult?>((BeforeToolCallResult?)null); });
            return Task.CompletedTask;
        }));
        QueueToolCall(rig, "give", "call-16a");

        await rig.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        var blocked = LastResult(rig.Facts, "call-16a");
        Assert.True(blocked.IsError);
        Assert.Contains("不行", TextOf(blocked));
        Assert.Equal(0, executed);
        Assert.Equal(0, second);

        // 非 null 但 Block != true → 不拦、不短路（第二个照常被调）
        var executed2 = 0;
        using var rig2 = new ExtensionTestRig(tools: new ITool[]
        {
            new ContentProbeTool("give", () => { executed2++; return new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "给了" } } }; }),
        });
        var third = 0;
        rig2.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeToolCall((_, _) => new ValueTask<BeforeToolCallResult?>(new BeforeToolCallResult(Reason: "不拦")));
            return Task.CompletedTask;
        }));
        rig2.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeToolCall((_, _) => { third++; return new ValueTask<BeforeToolCallResult?>((BeforeToolCallResult?)null); });
            return Task.CompletedTask;
        }));
        QueueToolCall(rig2, "give", "call-16b");

        await rig2.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        Assert.False(LastResult(rig2.Facts, "call-16b").IsError);
        Assert.Equal(1, executed2);
        Assert.Equal(1, third);

        // 异常跳过 + 诊断；后续照常放行
        var executed3 = 0;
        using var rig3 = new ExtensionTestRig(tools: new ITool[]
        {
            new ContentProbeTool("give", () => { executed3++; return new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "给了" } } }; }),
        });
        rig3.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeToolCall((_, _) => throw new InvalidOperationException("boom"));
            return Task.CompletedTask;
        }));
        QueueToolCall(rig3, "give", "call-16c");
        await rig3.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        Assert.False(LastResult(rig3.Facts, "call-16c").IsError);
        Assert.Equal(1, executed3);
        Assert.Contains(rig3.Facts.Diagnostics, d => d.Message == "扩展 OnBeforeToolCall 抛出异常已忽略：InvalidOperationException");
    }

    [Fact]
    public async Task Order_is_R16_then_guard_then_extension_and_guard_rejects_still_count()
    {
        var guardCalls = new List<string>();
        var toolExecuted = 0;
        var extCalls = 0;
        using var rig = new ExtensionTestRig(
            tools: new ITool[]
            {
                new ContentProbeTool("give", () => { toolExecuted++; return new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "给了" } } }; }),
            },
            guards: new IToolGuard[] { new CountingGuard(guardCalls) });
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeToolCall((_, _) => { extCalls++; return new ValueTask<BeforeToolCallResult?>((BeforeToolCallResult?)null); });
            return Task.CompletedTask;
        }));
        rig.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("give", new JsonObject(), "c1"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("give", new JsonObject(), "c2"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("give", new JsonObject(), "c3"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("give", new JsonObject(), "c4"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("give", new JsonObject(), "c5"), StopReason.ToolUse)),
        });

        await rig.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        Assert.Equal(0, extCalls);                 // Guard 拒 → 扩展链不被调
        Assert.Equal(0, toolExecuted);
        Assert.Equal(new[] { "c1", "c2", "c3", "c4" }, guardCalls);   // 第 5 次 R16 先拦，不进 Guard
        var results = rig.Facts.Tail(50, new[] { EntryKind.Message }).OfType<MessageEntry>()
            .Select(e => e.Message).OfType<ToolResultMessage>().ToArray();
        Assert.Equal(5, results.Length);
        for (var i = 0; i < 4; i++)
        {
            Assert.True(results[i].IsError);
            Assert.Contains("guard-no", TextOf(results[i]));
        }
        Assert.True(results[4].IsError);
        Assert.Equal("Repeated identical call to give 5 times.", TextOf(results[4]));
    }
}

public sealed class ThinkingSelectTests
{
    [Fact]
    public async Task OnThinkingLevelSelect_is_request_scoped_relays_and_leaves_status_and_entries_untouched()
    {
        using var rig = new ExtensionTestRig(record: true);
        var seen = new List<ModelThinkingLevel>();
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnThinkingLevelSelect((req, _) => { seen.Add(req.ThinkingLevel); return new ValueTask<ModelThinkingLevel?>(ModelThinkingLevel.Low); });
            return Task.CompletedTask;
        }));
        rig.Faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("ok")) });
        var events = new List<AgentSessionEvent>();
        using var sub = rig.Events.Subscribe(events.Add, null);

        await rig.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        while (rig.Events.Drain(64) > 0) { }

        Assert.Equal(ThinkingLevel.Low, Assert.IsType<SimpleStreamOptions>(rig.Recording!.Calls[^1].Options).Reasoning);
        Assert.Equal(new[] { ModelThinkingLevel.Medium }, seen);
        Assert.Equal(ThinkingLevel.Medium, rig.State.Status.ThinkingLevel);
        Assert.DoesNotContain(events, e => e.Kind == AgentSessionEventKind.ThinkingChanged);
        Assert.DoesNotContain(rig.Facts.Index.Path, e => e is ThinkingLevelChangeEntry);

        // 接力：h1 → Low，h2 看到 Low → 返回 Medium（= 入参）→ 最终不改
        using var rig2 = new ExtensionTestRig(record: true);
        ModelThinkingLevel? secondSeen = null;
        rig2.Register(new RecordingExtension((host, _) =>
        {
            host.OnThinkingLevelSelect((_, _) => new ValueTask<ModelThinkingLevel?>(ModelThinkingLevel.Low));
            return Task.CompletedTask;
        }));
        rig2.Register(new RecordingExtension((host, _) =>
        {
            host.OnThinkingLevelSelect((req, _) => { secondSeen = req.ThinkingLevel; return new ValueTask<ModelThinkingLevel?>(ModelThinkingLevel.Medium); });
            return Task.CompletedTask;
        }));
        rig2.Faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("ok")) });
        await rig2.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        Assert.Equal(ModelThinkingLevel.Low, secondSeen);
        Assert.Equal(ThinkingLevel.Medium, Assert.IsType<SimpleStreamOptions>(rig2.Recording!.Calls[^1].Options).Reasoning);
        Assert.Equal(ThinkingLevel.Medium, rig2.State.Status.ThinkingLevel);

        // Off → Reasoning null；异常处理器被跳过，后续生效
        using var rig3 = new ExtensionTestRig(record: true);
        rig3.Register(new RecordingExtension((host, _) =>
        {
            host.OnThinkingLevelSelect((_, _) => throw new InvalidOperationException("boom"));
            return Task.CompletedTask;
        }));
        rig3.Register(new RecordingExtension((host, _) =>
        {
            host.OnThinkingLevelSelect((_, _) => new ValueTask<ModelThinkingLevel?>(ModelThinkingLevel.Off));
            return Task.CompletedTask;
        }));
        rig3.Faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("ok")) });
        await rig3.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        Assert.Null(Assert.IsType<SimpleStreamOptions>(rig3.Recording!.Calls[^1].Options).Reasoning);
        Assert.Contains(rig3.Facts.Diagnostics, d => d.Message == "扩展 OnThinkingLevelSelect 抛出异常已忽略：InvalidOperationException");
    }
}

file sealed class CountedTool : ITool
{
    internal CountedTool(string name) => Name = name;
    internal int Executions { get; private set; }
    public string Name { get; }
    public string Description => string.Empty;
    public JsonObject Parameters { get; } = new JsonObject();
    public SideEffectKind SideEffect => SideEffectKind.Idempotent;
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;
    public JsonNode? PrepareArguments(JsonObject raw) => null;
    public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
    {
        Executions++;
        return Task.FromResult(new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "ok" } } });
    }
}

public sealed class CrossExtensionAndTopLevelOnlyTests
{
    [Fact]
    public async Task Two_extensions_share_a_hook_in_registration_order()
    {
        var bCalls = 0;
        using var rig = new ExtensionTestRig(tools: new ITool[]
        {
            new ContentProbeTool("give", () => new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "给了" } } }),
        });
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeToolCall((_, _) => new ValueTask<BeforeToolCallResult?>(new BeforeToolCallResult(Block: true, Reason: "A-block")));
            return Task.CompletedTask;
        }));
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeToolCall((_, _) => { bCalls++; return new ValueTask<BeforeToolCallResult?>((BeforeToolCallResult?)null); });
            return Task.CompletedTask;
        }));
        rig.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("give", new JsonObject(), "c1"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });
        await rig.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        var result = rig.Facts.Tail(50, new[] { EntryKind.Message }).OfType<MessageEntry>()
            .Select(e => e.Message).OfType<ToolResultMessage>().Single(m => m.ToolCallId == "c1");
        Assert.True(result.IsError);
        Assert.Contains("A-block", string.Concat(result.Content.OfType<TextContent>().Select(t => t.Text)));
        Assert.Equal(0, bCalls);

        // A 放行 → B 才被调、B 拦
        var aCalls = 0;
        using var rig2 = new ExtensionTestRig(tools: new ITool[]
        {
            new ContentProbeTool("give", () => new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "给了" } } }),
        });
        rig2.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeToolCall((_, _) => { aCalls++; return new ValueTask<BeforeToolCallResult?>((BeforeToolCallResult?)null); });
            return Task.CompletedTask;
        }));
        rig2.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeToolCall((_, _) => new ValueTask<BeforeToolCallResult?>(new BeforeToolCallResult(Block: true, Reason: "B-block")));
            return Task.CompletedTask;
        }));
        rig2.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("give", new JsonObject(), "c2"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });
        await rig2.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        var result2 = rig2.Facts.Tail(50, new[] { EntryKind.Message }).OfType<MessageEntry>()
            .Select(e => e.Message).OfType<ToolResultMessage>().Single(m => m.ToolCallId == "c2");
        Assert.Contains("B-block", string.Concat(result2.Content.OfType<TextContent>().Select(t => t.Text)));
        Assert.Equal(1, aCalls);
    }

    [Fact]
    public async Task RunToolAsync_and_nested_calls_do_not_run_R16_or_extension_chains_but_guards_still_apply()
    {
        var gift = new CountedTool("gift");
        var outer = new NestedCallerTool();
        var hookNames = new List<string>();
        using var rig = new ExtensionTestRig(tools: new ITool[] { gift, outer });
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeToolCall((ctx, _) => { hookNames.Add(ctx.ToolCall.Name); return new ValueTask<BeforeToolCallResult?>((BeforeToolCallResult?)null); });
            return Task.CompletedTask;
        }));

        // 程序化 RunToolAsync 连续 10 次同参 → 不被 R16 拦、不进扩展链
        for (var i = 0; i < 10; i++)
        {
            var r = await rig.Tools.RunToolAsync("gift", new JsonObject { ["n"] = 1 }, CancellationToken.None);
            Assert.False(r.IsError);
        }
        Assert.Equal(10, gift.Executions);
        Assert.Empty(hookNames);
        Assert.Empty(rig.Facts.Index.Path.OfType<CustomMessageEntry>());

        // 嵌套调用（工具内部 ExecuteToolAsync）同样不进扩展链；顶层 outer 计一次、不触发 R16
        rig.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("outer", new JsonObject(), "c1"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });
        await rig.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        Assert.Equal(new[] { "outer" }, hookNames);
        Assert.Equal(1, outer.Calls);
        Assert.Equal(11, gift.Executions);
        Assert.Null(rig.Loop.Repeat.TryTakeAdvisory());

        // Guard 仍拦得到 RunToolAsync：RunToolAsync 的 CreateConfig 仍是 Guard-only
        var guardCalls = new List<string>();
        var g = new CountedTool("gift2");
        using var rig2 = new ExtensionTestRig(
            tools: new ITool[] { g },
            guards: new IToolGuard[] { new CountingGuard(guardCalls) });
        var blocked = await rig2.Tools.RunToolAsync("gift2", new JsonObject(), CancellationToken.None);
        Assert.True(blocked.IsError);
        Assert.Single(guardCalls);
        Assert.Equal(0, g.Executions);
    }
}
