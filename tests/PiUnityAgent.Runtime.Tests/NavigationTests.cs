using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;
using Xunit;

namespace PiUnityAgent.Runtime.Tests;

file sealed class SideEffectTool : ITool
{
    internal SideEffectTool(string name, SideEffectKind sideEffect) { Name = name; SideEffect = sideEffect; }
    public string Name { get; }
    public string Description => string.Empty;
    public JsonObject Parameters { get; } = new JsonObject();
    public SideEffectKind SideEffect { get; }
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;
    public JsonNode? PrepareArguments(JsonObject raw) => null;
    public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
        => Task.FromResult(new AgentToolResult());
}

public sealed class BranchSummarizerTests
{
    private static MessageEntry User(string text)
        => new MessageEntry { Message = new UserMessage { Content = MessageContent.From(text), Timestamp = 1 } };

    private static MessageEntry Assistant(string text)
        => new MessageEntry { Message = Faux.AssistantMessage(text) };

    private static (BranchSummarizer Summarizer, SessionFacts Facts, RecordingModelPort Port, FauxProvider Faux, ToolRegistry Registry)
        Make(ITool[]? tools = null)
    {
        var faux = new FauxProvider();
        var port = new RecordingModelPort(new FauxModelPort(faux));
        var facts = SessionFacts.Create(null, "w", "k", null);
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        var options = new AgentSessionOptions("k", "你是药老", tools ?? Array.Empty<ITool>());
        var registry = new ToolRegistry(Array.Empty<ITool>(), tools ?? Array.Empty<ITool>(), facts, state, events, Array.Empty<IToolGuard>(), "k");
        var controller = new ModelController(facts, state, events, options, port);
        var summarizer = new BranchSummarizer(facts, state, events, port, controller, options, registry);
        return (summarizer, facts, port, faux, registry);
    }

    [Fact]
    public async Task Collect_returns_the_abandoned_entries_in_chronological_order()
    {
        var (_, facts, _, _, _) = Make();
        var u1 = (MessageEntry)await facts.AppendAsync(User("u1"), CancellationToken.None);
        var a1 = (MessageEntry)await facts.AppendAsync(Assistant("a1"), CancellationToken.None);
        var u2 = (MessageEntry)await facts.AppendAsync(User("u2"), CancellationToken.None);
        var a2 = (MessageEntry)await facts.AppendAsync(Assistant("a2"), CancellationToken.None);

        var abandoned = BranchSummarizer.Collect(facts, a2.Id, a1.Id);

        Assert.Equal(new[] { u2.Id, a2.Id }, abandoned.Select(e => e.Id));
        Assert.Empty(BranchSummarizer.Collect(facts, null, a1.Id));
        Assert.Equal(new[] { u1.Id, a1.Id, u2.Id, a2.Id }, BranchSummarizer.Collect(facts, a2.Id, null).Select(e => e.Id));
    }

    [Fact]
    public async Task Drift_counts_only_successful_accumulative_writes_and_builds_the_note()
    {
        var (_, facts, _, _, registry) = Make(new ITool[]
        {
            new SideEffectTool("give_item", SideEffectKind.Accumulative),
            new SideEffectTool("read", SideEffectKind.Idempotent),
        });
        var call = Faux.AssistantMessage(new ContentBlock[]
        {
            Faux.ToolCall("give_item", new JsonObject(), "c1"),
            Faux.ToolCall("read", new JsonObject(), "c2"),
        }, StopReason.ToolUse);
        var entries = new SessionEntry[]
        {
            new MessageEntry { Message = call },
            new MessageEntry { Message = new ToolResultMessage { ToolCallId = "c1", ToolName = "give_item", IsError = false, Timestamp = 1, Content = Array.Empty<ContentBlock>() } },
            new MessageEntry { Message = new ToolResultMessage { ToolCallId = "c2", ToolName = "read", IsError = false, Timestamp = 1, Content = Array.Empty<ContentBlock>() } },
        };

        Assert.Equal(1, BranchSummarizer.CountDriftWrites(entries, registry));
        Assert.Equal("自该位置之后，世界已发生变化（1 次写入）。", BranchSummarizer.DriftNote(1));
        Assert.Null(BranchSummarizer.DriftNote(0));

        var failedResult = new SessionEntry[]
        {
            new MessageEntry { Message = call },
            new MessageEntry { Message = new ToolResultMessage { ToolCallId = "c1", ToolName = "give_item", IsError = true, Timestamp = 1, Content = Array.Empty<ContentBlock>() } },
        };
        Assert.Equal(0, BranchSummarizer.CountDriftWrites(failedResult, registry));
        _ = facts;
    }

    [Fact]
    public async Task Generate_asks_the_model_with_a_one_system_one_user_transcript_and_skips_tool_results()
    {
        var (summarizer, _, port, faux, _) = Make();
        faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("分支摘要")) });
        var entries = new SessionEntry[]
        {
            User("玩家说了什么"),
            Assistant("助手回了什么"),
            new MessageEntry { Message = new ToolResultMessage { ToolCallId = "c1", ToolName = "read", IsError = false, Timestamp = 1, Content = new ContentBlock[] { new TextContent { Text = "长工具结果" } } } },
        };

        var output = await summarizer.GenerateAsync(entries, "简短点", CancellationToken.None);

        Assert.NotNull(output);
        Assert.Equal("分支摘要", output!.Summary);
        Assert.NotNull(output.Usage);
        var transcript = port.Transcripts.Single();
        Assert.Equal(2, transcript.Count);
        var system = Assert.IsType<SystemMessage>(transcript[0]);
        Assert.Equal(BranchSummarizer.BranchSummarySystemPrompt, Assert.IsType<MessageContent.Text>(system.Content).Value);
        var prompt = Assert.IsType<MessageContent.Text>(Assert.IsType<UserMessage>(transcript[1]).Content).Value;
        Assert.Contains("以下是被放弃分支的对话", prompt);
        Assert.Contains("[User]: 玩家说了什么", prompt);
        Assert.Contains("[Assistant]: 助手回了什么", prompt);
        Assert.DoesNotContain("长工具结果", prompt);
        Assert.Contains("额外要求：简短点", prompt);
    }

    [Fact]
    public async Task Generate_returns_null_on_failure_and_abort_stops_the_running_call()
    {
        var (summarizer, _, _, faux, _) = Make();
        faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage("x", StopReason.Error, errorMessage: "boom")),
            new FauxResponseStep.Factory(async (_, opts, _, _) =>
            {
                await Task.Delay(Timeout.Infinite, opts!.CancellationToken).ConfigureAwait(false);
                return Faux.AssistantMessage("never");
            }),
        });
        var entries = new SessionEntry[] { User("一") };

        Assert.Null(await summarizer.GenerateAsync(entries, null, CancellationToken.None));

        var gated = summarizer.GenerateAsync(entries, null, CancellationToken.None);
        await Task.Delay(20);
        await summarizer.AbortAsync();
        Assert.Null(await gated);
    }
}

file sealed class NavBlockingTool : ITool
{
    private readonly TaskCompletionSource<bool> _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Entered => _entered.Task;
    internal void Release() => _release.TrySetResult(true);
    public string Name => "nav-gate";
    public string Description => string.Empty;
    public JsonObject Parameters => new JsonObject();
    public SideEffectKind SideEffect => SideEffectKind.Idempotent;
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;
    public JsonNode? PrepareArguments(JsonObject raw) => null;
    public async Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
    {
        _entered.TrySetResult(true);
        await _release.Task.WaitAsync(ct).ConfigureAwait(false);
        return new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "gate-done" } } };
    }
}

/// <summary>回调由测试提供的探针工具（重入：在工具里调 <c>NavigateTreeAsync</c>）。</summary>
file sealed class NavCallbackTool : ITool
{
    private readonly Func<ToolInvocation, IToolContext, CancellationToken, Task<AgentToolResult>> _onExecute;

    internal NavCallbackTool(string name, Func<ToolInvocation, IToolContext, CancellationToken, Task<AgentToolResult>> onExecute)
    {
        Name = name;
        _onExecute = onExecute;
    }

    public string Name { get; }
    public string Description => string.Empty;
    public JsonObject Parameters => new JsonObject();
    public SideEffectKind SideEffect => SideEffectKind.Idempotent;
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;
    public JsonNode? PrepareArguments(JsonObject raw) => null;
    public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
        => _onExecute(invocation, ctx, ct);
}

public sealed class NavigationTests
{
    private static MessageEntry U(string text) => new MessageEntry { Message = new UserMessage { Content = MessageContent.From(text), Timestamp = 1 } };

    private static MessageEntry A(string provider, string model) => new MessageEntry { Message = Faux.AssistantMessage("……") with { Provider = provider, Model = model } };

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("条件超时");
            await Task.Delay(2);
        }
    }

    private static void DrainAll(EventDispatcher events)
    {
        while (events.Drain(64) > 0) { }
    }

    private static FauxResponseStep ToolCallStep(string toolName, string callId)
        => new FauxResponseStep.Response(Faux.AssistantMessage(
            new ContentBlock[] { Faux.ToolCall(toolName, new JsonObject(), callId) }, StopReason.ToolUse));

    /// <summary>铺叉树：u1→a1→u2→a2，再从 u1 分出 u3→a3（当前 leaf = a3）。</summary>
    private static async Task<(MessageEntry U1, MessageEntry A1, MessageEntry U2, MessageEntry A2, MessageEntry U3, MessageEntry A3)>
        SeedForkTreeAsync(SessionFacts facts)
    {
        var u1 = (MessageEntry)await facts.AppendAsync(U("u1"), CancellationToken.None);
        var a1 = (MessageEntry)await facts.AppendAsync(A("faux", "faux-1"), CancellationToken.None);
        var u2 = (MessageEntry)await facts.AppendAsync(U("u2"), CancellationToken.None);
        var a2 = (MessageEntry)await facts.AppendAsync(A("faux", "faux-1"), CancellationToken.None);
        facts.Index.SetLeaf(u1.Id);
        var u3 = (MessageEntry)await facts.AppendAsync(U("u3"), CancellationToken.None);
        var a3 = (MessageEntry)await facts.AppendAsync(A("faux", "faux-1"), CancellationToken.None);
        return (u1, a1, u2, a2, u3, a3);
    }

    /// <summary>铺漂移叉树：u1→u2→a2（干净支线）；再从 u1 分出 a1(工具调用)→tr1（脏支线，当前 leaf = tr1）。</summary>
    private static async Task<(MessageEntry U1, MessageEntry A2, MessageEntry Tr1)> SeedDriftTreeAsync(SessionFacts facts)
    {
        var u1 = (MessageEntry)await facts.AppendAsync(U("u1"), CancellationToken.None);
        facts.Index.SetLeaf(u1.Id);
        await facts.AppendAsync(U("u2"), CancellationToken.None);
        var a2 = (MessageEntry)await facts.AppendAsync(A("faux", "faux-1"), CancellationToken.None);
        facts.Index.SetLeaf(u1.Id);
        await facts.AppendAsync(new MessageEntry
        {
            Message = Faux.AssistantMessage(
                new ContentBlock[] { Faux.ToolCall("give_item", new JsonObject(), "c-acc") }, StopReason.ToolUse),
        }, CancellationToken.None);
        var tr1 = (MessageEntry)await facts.AppendAsync(new MessageEntry
        {
            Message = new ToolResultMessage
            {
                ToolCallId = "c-acc",
                ToolName = "give_item",
                IsError = false,
                Content = Array.Empty<ContentBlock>(),
                Timestamp = 1,
            },
        }, CancellationToken.None);
        return (u1, a2, tr1);
    }

    [Fact]
    public async Task Navigate_moves_the_leaf_and_refreshes_messages()
    {
        var faux = new FauxProvider();
        faux.SetResponses(new[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage("答一")),
            new FauxResponseStep.Response(Faux.AssistantMessage("答二")),
        });
        var (loop, _, events, facts) = TestLoop.Create(models: new FauxModelPort(faux));
        await loop.RunAsync(new UserTrigger("问一"), CancellationToken.None);
        await loop.RunAsync(new UserTrigger("问二"), CancellationToken.None);
        var path = facts.Index.Path;
        var u1 = path.OfType<MessageEntry>().First(e => e.Message is UserMessage);
        var a2 = path.OfType<MessageEntry>().Last(e => e.Message is AssistantMessage);
        var before = loop.State.Messages;
        var entriesBefore = facts.Tail(100, null).Count;
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);

        await loop.NavigateTreeAsync(u1.Id, new NavigateOptions(Summarize: false), CancellationToken.None);
        while (events.Drain(64) > 0) { }

        Assert.Equal(u1.Id, facts.Index.LeafId);
        Assert.NotSame(before, loop.State.Messages);
        Assert.True(loop.State.Messages.Count < before.Count);
        Assert.Equal(entriesBefore, facts.Tail(100, null).Count);   // 没写新 entry
        var navigated = Assert.IsType<NavigatedPayload>(seen.Single(e => e.Kind == AgentSessionEventKind.Navigated).Payload);
        Assert.Equal(a2.Id, navigated.FromLeafId);
        Assert.Equal(u1.Id, navigated.ToLeafId);
        Assert.False(navigated.InjectedDriftNote);
    }

    [Fact]
    public async Task Navigate_with_summary_writes_a_branch_summary_under_the_target()
    {
        var faux = new FauxProvider();
        faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("分支摘要")) });
        var (loop, _, events, facts) = TestLoop.Create(models: new FauxModelPort(faux));
        var (u1, _, _, a2, _, a3) = await SeedForkTreeAsync(facts);
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);

        await loop.NavigateTreeAsync(a2.Id, new NavigateOptions(Summarize: true), CancellationToken.None);
        DrainAll(events);

        var summary = Assert.IsType<BranchSummaryEntry>(facts.Index.Path[^1]);
        Assert.Equal(u1.Id, summary.FromId);                      // 公共祖先 u1
        Assert.Equal("分支摘要", summary.Summary);
        Assert.NotNull(summary.UsageStats);
        Assert.Equal(a2.Id, summary.ParentId);
        Assert.Equal(summary.Id, facts.Index.LeafId);
        Assert.False(summary.FromHook ?? false);
        Assert.Contains(loop.State.Messages.OfType<UserMessage>(),
            m => m.Content is MessageContent.Text t
                && t.Value == Projector.BranchSummaryPrefix + "分支摘要" + Projector.BranchSummarySuffix);
        var appended = Assert.IsType<EntrySummary>(seen.Single(e => e.Kind == AgentSessionEventKind.EntryAppended).Payload);
        Assert.Equal(EntryKind.BranchSummary, appended.Kind);
        Assert.Equal(summary.Id, appended.EntryId);
        var navigated = Assert.IsType<NavigatedPayload>(seen.Single(e => e.Kind == AgentSessionEventKind.Navigated).Payload);
        Assert.Equal(a3.Id, navigated.FromLeafId);
        Assert.Equal(summary.Id, navigated.ToLeafId);
        Assert.False(navigated.InjectedDriftNote);
    }

    [Fact]
    public async Task Navigate_with_summary_returns_without_changes_when_aborted()
    {
        var faux = new FauxProvider();
        faux.SetResponses(new[]
        {
            new FauxResponseStep.Factory(async (_, opts, _, _) =>
            {
                await Task.Delay(Timeout.Infinite, opts!.CancellationToken).ConfigureAwait(false);
                return Faux.AssistantMessage("永远到不了");
            }),
        });
        var (loop, _, events, facts) = TestLoop.Create(models: new FauxModelPort(faux));
        var (_, _, _, a2, _, a3) = await SeedForkTreeAsync(facts);
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);

        var nav = loop.NavigateTreeAsync(a2.Id, new NavigateOptions(Summarize: true), CancellationToken.None);
        await WaitUntilAsync(() => loop.State.Status.IsCompacting);
        await loop.AbortBranchSummaryAsync();
        await nav.WaitAsync(TimeSpan.FromSeconds(5));
        DrainAll(events);

        Assert.Equal(a3.Id, facts.Index.LeafId);
        Assert.DoesNotContain(facts.Tail(100, null), e => e is BranchSummaryEntry);
        Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.Navigated);
        Assert.False(loop.State.Status.IsCompacting);
    }

    [Fact]
    public async Task Navigate_with_label_appends_a_label_entry_as_the_new_leaf()
    {
        var (loop, _, events, facts) = TestLoop.Create();
        var (u1, _, _, _, _, _) = await SeedForkTreeAsync(facts);
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);

        await loop.NavigateTreeAsync(u1.Id, new NavigateOptions(Summarize: false, Label: "第二章"), CancellationToken.None);
        DrainAll(events);

        var leafId = facts.Index.LeafId;
        Assert.NotNull(leafId);
        var label = Assert.IsType<LabelEntry>(facts.Index.Get(leafId!));
        Assert.Equal(u1.Id, label.TargetId);
        Assert.Equal("第二章", label.Label);
        Assert.Equal(label.Id, leafId);
        Assert.Contains(facts.Tail(10, null), e => e is LabelEntry l && l.Id == label.Id && l.Label == "第二章");
        var appended = Assert.IsType<EntrySummary>(seen.Single(e => e.Kind == AgentSessionEventKind.EntryAppended).Payload);
        Assert.Equal(EntryKind.Label, appended.Kind);
        Assert.Equal(label.Id, appended.EntryId);
        var navigated = Assert.IsType<NavigatedPayload>(seen.Single(e => e.Kind == AgentSessionEventKind.Navigated).Payload);
        Assert.Equal(label.Id, navigated.ToLeafId);
        Assert.False(navigated.InjectedDriftNote);
    }

    [Fact]
    public async Task Drift_note_is_injected_for_completed_accumulative_writes()
    {
        var tool = new SideEffectTool("give_item", SideEffectKind.Accumulative);
        var (loop, _, events, facts) = TestLoop.Create(tools: new ITool[] { tool });
        var (_, a2, tr1) = await SeedDriftTreeAsync(facts);
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);

        await loop.NavigateTreeAsync(a2.Id, new NavigateOptions(Summarize: false), CancellationToken.None);
        DrainAll(events);

        var leafId = facts.Index.LeafId;
        Assert.NotNull(leafId);
        var appended = Assert.IsType<MessageEntry>(facts.Index.Get(leafId!));
        var system = Assert.IsType<SystemMessage>(appended.Message);
        Assert.Equal("自该位置之后，世界已发生变化（1 次写入）。", Assert.IsType<MessageContent.Text>(system.Content).Value);
        Assert.Equal(appended.Id, leafId);
        Assert.Equal(a2.Id, appended.ParentId);
        var entryAppended = Assert.IsType<EntrySummary>(seen.Single(e => e.Kind == AgentSessionEventKind.EntryAppended).Payload);
        Assert.Equal(EntryKind.Message, entryAppended.Kind);
        Assert.Equal(appended.Id, entryAppended.EntryId);
        var navigated = Assert.IsType<NavigatedPayload>(seen.Single(e => e.Kind == AgentSessionEventKind.Navigated).Payload);
        Assert.Equal(tr1.Id, navigated.FromLeafId);
        Assert.Equal(appended.Id, navigated.ToLeafId);
        Assert.True(navigated.InjectedDriftNote);
    }

    [Fact]
    public async Task Drift_note_is_merged_into_the_summary_when_summarizing()
    {
        var tool = new SideEffectTool("give_item", SideEffectKind.Accumulative);
        var faux = new FauxProvider();
        faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("分支摘要")) });
        var (loop, _, events, facts) = TestLoop.Create(models: new FauxModelPort(faux), tools: new ITool[] { tool });
        var (u1, a2, _) = await SeedDriftTreeAsync(facts);
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);

        await loop.NavigateTreeAsync(a2.Id, new NavigateOptions(Summarize: true), CancellationToken.None);
        DrainAll(events);

        var entry = Assert.IsType<BranchSummaryEntry>(facts.Index.Path[^1]);
        Assert.Equal("分支摘要\n\n自该位置之后，世界已发生变化（1 次写入）。", entry.Summary);
        Assert.Equal(u1.Id, entry.FromId);
        Assert.Equal(a2.Id, entry.ParentId);
        Assert.Equal(entry.Id, facts.Index.LeafId);
        Assert.Single(facts.Index.Path.OfType<BranchSummaryEntry>());
        Assert.DoesNotContain(facts.Index.Path, e => e is MessageEntry { Message: SystemMessage });
        var entryAppended = Assert.IsType<EntrySummary>(seen.Single(e => e.Kind == AgentSessionEventKind.EntryAppended).Payload);
        Assert.Equal(EntryKind.BranchSummary, entryAppended.Kind);
        Assert.True(Assert.IsType<NavigatedPayload>(seen.Single(e => e.Kind == AgentSessionEventKind.Navigated).Payload).InjectedDriftNote);
    }

    [Fact]
    public async Task Drift_note_is_not_injected_for_idempotent_writes()
    {
        var tool = new SideEffectTool("give_item", SideEffectKind.Idempotent);
        var (loop, _, events, facts) = TestLoop.Create(tools: new ITool[] { tool });
        var (_, a2, tr1) = await SeedDriftTreeAsync(facts);
        var entriesBefore = facts.Tail(100, null).Count;
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);

        await loop.NavigateTreeAsync(a2.Id, new NavigateOptions(Summarize: false), CancellationToken.None);
        DrainAll(events);

        Assert.Equal(a2.Id, facts.Index.LeafId);
        Assert.Equal(entriesBefore, facts.Tail(100, null).Count);
        var navigated = Assert.IsType<NavigatedPayload>(seen.Single(e => e.Kind == AgentSessionEventKind.Navigated).Payload);
        Assert.Equal(tr1.Id, navigated.FromLeafId);
        Assert.Equal(a2.Id, navigated.ToLeafId);
        Assert.False(navigated.InjectedDriftNote);
    }

    [Fact]
    public async Task Navigate_guards_reject_busy_run_unknown_target_and_missing_args()
    {
        var tool = new NavBlockingTool();
        var (loop, port, events, facts) = TestLoop.Create(tools: new ITool[] { tool });
        var u1 = (MessageEntry)await facts.AppendAsync(U("u1"), CancellationToken.None);
        port.Faux.SetResponses(new[]
        {
            ToolCallStep("nav-gate", "call-gate"),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });

        var run = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        await tool.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        var busy = await Assert.ThrowsAsync<InvalidOperationException>(
            () => loop.NavigateTreeAsync(u1.Id, new NavigateOptions(Summarize: false), CancellationToken.None));
        Assert.Contains("有 run 在运行", busy.Message);

        tool.Release();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Completed, result.Status);

        var unknown = await Assert.ThrowsAsync<ArgumentException>(
            () => loop.NavigateTreeAsync("no-such-entry", new NavigateOptions(Summarize: false), CancellationToken.None));
        Assert.Contains("找不到目标 entry", unknown.Message);
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => loop.NavigateTreeAsync(null!, new NavigateOptions(Summarize: false), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => loop.NavigateTreeAsync(u1.Id, null!, CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => loop.NavigateTreeAsync(u1.Id, new NavigateOptions(Summarize: false), new CancellationToken(true)));

        // 守卫失败（拿到门后抛）后门必须已放：下一次正常导航仍能成功。
        await loop.NavigateTreeAsync(u1.Id, new NavigateOptions(Summarize: false), CancellationToken.None);
        Assert.Equal(u1.Id, facts.Index.LeafId);

        // 没有在飞的摘要 → 立即返回不抛。
        await loop.AbortBranchSummaryAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Navigate_syncs_model_and_clears_context_tokens()
    {
        var faux = new FauxProvider(new FauxProviderOptions
        {
            Models = new[]
            {
                new FauxModelDefinition { Id = "m1", ContextWindow = 1000 },
                new FauxModelDefinition { Id = "m2", ContextWindow = 2000 },
            },
        });
        var (loop, _, _, facts) = TestLoop.Create(models: new FauxModelPort(faux));
        var u1 = (MessageEntry)await facts.AppendAsync(U("u1"), CancellationToken.None);
        facts.Index.SetLeaf(u1.Id);
        var u2 = (MessageEntry)await facts.AppendAsync(U("u2"), CancellationToken.None);
        facts.Index.SetLeaf(u1.Id);
        await facts.AppendAsync(new ModelChangeEntry { Provider = "faux", ModelId = "m2" }, CancellationToken.None);
        var a3 = (MessageEntry)await facts.AppendAsync(A("faux", "m2"), CancellationToken.None);
        Assert.Equal(a3.Id, facts.Index.LeafId);

        // ① 导航到带模型线索的分支 [u1, m2change, a3] → 同步 m2 与窗口，清 ContextTokens。
        loop.State.SetContextTokens(77);
        await loop.NavigateTreeAsync(a3.Id, new NavigateOptions(Summarize: false), CancellationToken.None);
        Assert.Equal("m2", loop.State.Status.ModelName);
        Assert.Equal(2000, loop.State.Status.ContextWindow);
        Assert.Equal("m2", loop.Model.ResolveCurrentModel()!.Id);
        Assert.Null(loop.State.Status.ContextTokens);
        Assert.Null(loop.State.Status.ContextPercent);

        // ② 导航到无线索的分支 [u1, u2]（projection.Model == null）→ 旧模型保留，ContextTokens 仍清空。
        loop.State.SetContextTokens(77);
        await loop.NavigateTreeAsync(u2.Id, new NavigateOptions(Summarize: false), CancellationToken.None);
        Assert.Equal("m2", loop.State.Status.ModelName);
        Assert.Equal(2000, loop.State.Status.ContextWindow);
        Assert.Equal("m2", loop.Model.ResolveCurrentModel()!.Id);
        Assert.Null(loop.State.Status.ContextTokens);
    }

    [Fact]
    public async Task Compaction_then_navigation_to_an_earlier_entry_does_not_throw()
    {
        var (loop, port, events, facts) = TestLoop.Create();
        loop.State.SetModel("faux-1", "faux", 128_000);
        var u1 = (MessageEntry)await facts.AppendAsync(U(new string('a', 40)), CancellationToken.None);
        await facts.AppendAsync(new MessageEntry { Message = Faux.AssistantMessage(new string('b', 40)) }, CancellationToken.None);
        await facts.AppendAsync(U(new string('c', 40)), CancellationToken.None);
        await facts.AppendAsync(new MessageEntry { Message = Faux.AssistantMessage(new string('d', 40)) }, CancellationToken.None);
        port.Faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("摘要")) });

        var compacted = await loop.CompactAsync(CompactionMode.AfterRun, new CompactionParameters(TargetRatio: 0.0001f), CancellationToken.None);
        Assert.Equal(CompactionStatus.Completed, compacted.Status);

        await loop.NavigateTreeAsync(u1.Id, new NavigateOptions(Summarize: false), CancellationToken.None);

        Assert.True(loop.State.Messages.Count >= 1);
        Assert.NotEmpty(loop.State.Messages.OfType<UserMessage>());
        Assert.Equal(u1.Id, facts.Index.LeafId);
    }

    [Fact]
    public async Task Navigate_inside_a_run_throws()
    {
        AgentLoop? loop = null;
        MessageEntry? seeded = null;
        InvalidOperationException? captured = null;
        var tool = new NavCallbackTool("probe", async (_, _, _) =>
        {
            try
            {
                await loop!.NavigateTreeAsync(seeded!.Id, new NavigateOptions(Summarize: false), CancellationToken.None);
                return new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "no-throw" } } };
            }
            catch (InvalidOperationException ex)
            {
                captured = ex;
                return new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "threw" } } };
            }
        });
        var (created, port, _, facts) = TestLoop.Create(tools: new ITool[] { tool });
        loop = created;
        seeded = (MessageEntry)await facts.AppendAsync(U("u1"), CancellationToken.None);
        port.Faux.SetResponses(new[]
        {
            ToolCallStep("probe", "call-probe"),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });

        var result = await created.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.NotNull(captured);
        Assert.Contains("不能在 run 内调 NavigateTreeAsync", captured!.Message);
    }
}
