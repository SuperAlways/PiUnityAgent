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
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;
using Xunit;

namespace PiUnityAgent.Runtime.Tests;

public sealed class DefaultCompactionStrategyTests
{
    private static MessageEntry U(string id, string text) => new()
    {
        Id = id, TimestampUtcTicks = 1,
        Message = new UserMessage { Content = MessageContent.From(text), Timestamp = 1 },
    };

    private static MessageEntry Asst(string id, string text) => new()
    {
        Id = id, TimestampUtcTicks = 2, Message = Faux.AssistantMessage(text),
    };

    private static (DefaultCompactionStrategy Strategy, RecordingModelPort Rec, FauxProvider Faux, SessionFacts Facts)
        Make(string persona = "你是药老")
    {
        var faux = new FauxProvider();
        var rec = new RecordingModelPort(new FauxModelPort(faux));
        var facts = SessionFacts.Create(null, "w", "k", null);
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        var options = new AgentSessionOptions("k", persona, Array.Empty<ITool>());
        var controller = new ModelController(facts, state, events, options, rec);
        var strategy = new DefaultCompactionStrategy(facts, rec, controller, state, options);
        return (strategy, rec, faux, facts);
    }

    [Fact]
    public void Plan_cuts_at_turn_starts_and_keeps_the_recent_window()
    {
        var (strategy, _, _, _) = Make();
        var window = new SessionEntry[] { U("u1", new string('a', 40)), Asst("a1", new string('b', 40)), U("u2", new string('c', 40)), Asst("a2", new string('d', 40)) };

        var plan = strategy.Plan(new CompactionInput { Window = window, Budget = 12 });

        Assert.Equal("u2", plan.FirstKeptEntryId);
        Assert.Equal(new[] { "u1", "a1" }, plan.EntriesToCompact.Select(e => e.Id));
        Assert.Equal(40, plan.TokensBefore);
        // 不重叠 + 并集 = window
        var kept = window.SkipWhile(e => e.Id != plan.FirstKeptEntryId).Select(e => e.Id);
        Assert.Empty(plan.EntriesToCompact.Select(e => e.Id).Intersect(kept));
        Assert.Equal(window.Select(e => e.Id), plan.EntriesToCompact.Select(e => e.Id).Concat(kept));
    }

    [Fact]
    public void Plan_never_cuts_on_a_tool_result_and_drops_a_leading_compaction()
    {
        var (strategy, _, _, _) = Make();
        var toolResult = new MessageEntry { Id = "tr1", TimestampUtcTicks = 3, Message = new ToolResultMessage { ToolCallId = "c1", ToolName = "grep", IsError = false, Timestamp = 1, Content = new ContentBlock[] { new TextContent { Text = new string('t', 40) } } } };
        var window = new SessionEntry[] { U("u1", new string('a', 40)), Asst("a1", new string('b', 40)), toolResult, U("u2", new string('c', 40)), Asst("a2", new string('d', 40)) };

        var plan = strategy.Plan(new CompactionInput { Window = window, Budget = 5 });

        Assert.Equal("u2", plan.FirstKeptEntryId);                        // 不是 toolResult
        Assert.Equal(new[] { "u1", "a1", "tr1" }, plan.EntriesToCompact.Select(e => e.Id));

        var withOld = new SessionEntry[] { new CompactionEntry { Id = "p0", Summary = "旧", FirstKeptEntryId = "u1" }, U("u1", new string('a', 40)), Asst("a1", new string('b', 40)), U("u2", new string('c', 40)), Asst("a2", new string('d', 40)) };
        var plan2 = strategy.Plan(new CompactionInput { Window = withOld, Budget = 5 });
        Assert.Equal("u2", plan2.FirstKeptEntryId);
        Assert.Equal(new[] { "u1", "a1" }, plan2.EntriesToCompact.Select(e => e.Id));   // 前导 compaction 不进摘要输入
    }

    [Fact]
    public void Plan_swallows_adjacent_empty_metadata_entries_into_the_kept_side_and_returns_empty_when_nothing_fits()
    {
        var (strategy, _, _, _) = Make();
        var window = new SessionEntry[]
        {
            U("u1", new string('a', 40)), Asst("a1", new string('b', 40)),
            new ModelChangeEntry { Id = "m1", Provider = "p", ModelId = "m" },
            U("u2", new string('c', 40)), Asst("a2", new string('d', 40)),
        };
        var plan = strategy.Plan(new CompactionInput { Window = window, Budget = 15 });
        Assert.Equal("m1", plan.FirstKeptEntryId);
        Assert.Equal(new[] { "u1", "a1" }, plan.EntriesToCompact.Select(e => e.Id));

        Assert.Empty(strategy.Plan(new CompactionInput { Window = Array.Empty<SessionEntry>(), Budget = 10 }).EntriesToCompact);
        Assert.Empty(strategy.Plan(new CompactionInput { Window = window, Budget = 1_000_000 }).EntriesToCompact);
        Assert.Empty(strategy.Plan(new CompactionInput { Window = new SessionEntry[] { U("u1", new string('a', 40)), Asst("a1", new string('b', 40)) }, Budget = 1 }).EntriesToCompact);   // cutIndex=0 → 空
    }

    [Fact]
    public async Task Summarize_builds_a_two_message_request_and_serializes_filtered_conversation()
    {
        var (strategy, rec, faux, _) = Make();
        faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("摘要结果")) });
        var entries = new SessionEntry[]
        {
            new MessageEntry { Id = "s0", Message = new SystemMessage { Content = MessageContent.From("人设不该进摘要"), Timestamp = 1 } },
            new MessageEntry { Id = "u0", Message = new UserMessage { Content = MessageContent.From("hi"), Timestamp = 1 } },
            new MessageEntry
            {
                Id = "a0", Message = Faux.AssistantMessage(new ContentBlock[]
                {
                    Faux.Thinking("秘密思考"), Faux.Text("好的"),
                    Faux.ToolCall("edit", new JsonObject { ["path"] = "a.ts" }, "c1"),
                }, StopReason.ToolUse),
            },
            new MessageEntry { Id = "t0", Message = new ToolResultMessage { ToolCallId = "c1", ToolName = "edit", IsError = false, Timestamp = 1, Content = new ContentBlock[] { new TextContent { Text = new string('t', 3000) } } } },
            new CustomMessageEntry { Id = "c0", CustomType = "x", Content = MessageContent.From("状态快照"), Summarizable = false },
            new CustomMessageEntry { Id = "c1", CustomType = "y", Content = MessageContent.From("状态更新"), Summarizable = true },
        };

        var output = await strategy.SummarizeAsync(new CompactionPlan { EntriesToCompact = entries, FirstKeptEntryId = "keep-me", TokensBefore = 100 }, CancellationToken.None);

        Assert.Equal("摘要结果", output.Summary);
        Assert.Equal("keep-me", output.FirstKeptEntryId);
        Assert.NotNull(output.Usage);
        var details = Assert.IsType<JsonObject>(output.Details);
        Assert.Equal(100, details["tokensBefore"]!.GetValue<int>());
        Assert.Equal(6, details["entriesSummarized"]!.GetValue<int>());
        Assert.Equal("faux-1", details["modelUsed"]!.GetValue<string>());

        var transcript = rec.Transcripts.Single();
        Assert.Equal(2, transcript.Count);
        var system = Assert.IsType<SystemMessage>(transcript[0]);
        Assert.Equal(DefaultCompactionStrategy.SummarizationSystemPrompt, Assert.IsType<MessageContent.Text>(system.Content).Value);
        Assert.DoesNotContain("你是药老", Assert.IsType<MessageContent.Text>(system.Content).Value);
        var prompt = Assert.IsType<MessageContent.Text>(Assert.IsType<UserMessage>(transcript[1]).Content).Value;
        Assert.Contains("[User]: hi", prompt);
        Assert.Contains("[Assistant]: 好的", prompt);
        Assert.Contains("[Assistant tool calls]: edit(path=\"a.ts\")", prompt);
        Assert.Contains("[Tool result]: ", prompt);
        Assert.Contains("[... 1000 more characters truncated]", prompt);
        Assert.DoesNotContain(new string('t', 2001), prompt);
        Assert.DoesNotContain("秘密思考", prompt);
        Assert.DoesNotContain("人设不该进摘要", prompt);
        Assert.DoesNotContain("状态快照", prompt);
        Assert.Contains("状态更新", prompt);
        Assert.Contains("## 当前情境", prompt);
        Assert.Contains("## 需要记住的细节", prompt);
        Assert.DoesNotContain("PRESERVE", prompt);
    }

    [Fact]
    public async Task Summarize_switches_to_the_incremental_template_when_a_previous_summary_exists()
    {
        var (strategy, rec, faux, facts) = Make();
        faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("新摘要")) });
        await facts.AppendAsync(new MessageEntry { Message = Faux.AssistantMessage("旧对话") }, CancellationToken.None);
        await facts.AppendAsync(new CompactionEntry { FirstKeptEntryId = "x", Summary = "上一份摘要", TokensBefore = 10 }, CancellationToken.None);

        await strategy.SummarizeAsync(new CompactionPlan
        {
            EntriesToCompact = new SessionEntry[] { new MessageEntry { Message = new UserMessage { Content = MessageContent.From("新话题"), Timestamp = 1 } } },
            FirstKeptEntryId = "k", TokensBefore = 20,
        }, CancellationToken.None);

        var prompt = Assert.IsType<MessageContent.Text>(Assert.IsType<UserMessage>(rec.Transcripts.Single()[1]).Content).Value;
        Assert.Contains("上一份摘要", prompt);
        Assert.Contains("PRESERVE", prompt);
        Assert.Contains("ADD", prompt);
        Assert.Contains("UPDATE", prompt);
        Assert.Contains("新话题", prompt);
    }

    [Fact]
    public async Task Configure_appends_the_custom_instruction_line()
    {
        var (strategy, rec, faux, _) = Make();
        faux.SetResponses(new[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage("一")),
            new FauxResponseStep.Response(Faux.AssistantMessage("二")),
        });
        var plan = new CompactionPlan { EntriesToCompact = new SessionEntry[] { U("u1", "喂") }, FirstKeptEntryId = "k", TokensBefore = 5 };

        strategy.Configure("重点写悬赏任务");
        await strategy.SummarizeAsync(plan, CancellationToken.None);
        Assert.Contains("额外要求：重点写悬赏任务", Assert.IsType<MessageContent.Text>(Assert.IsType<UserMessage>(rec.Transcripts[0][1]).Content).Value);

        strategy.Configure(null);
        await strategy.SummarizeAsync(plan, CancellationToken.None);
        Assert.DoesNotContain("额外要求", Assert.IsType<MessageContent.Text>(Assert.IsType<UserMessage>(rec.Transcripts[1][1]).Content).Value);
    }
}

public sealed class CompactorTests
{
    private static async Task<(MessageEntry U1, MessageEntry A1, MessageEntry U2, MessageEntry A2)> SeedAsync(SessionFacts facts, int length = 40)
    {
        async Task<MessageEntry> UserAsync(string text)
            => (MessageEntry)await facts.AppendAsync(new MessageEntry { Message = new UserMessage { Content = MessageContent.From(text), Timestamp = 1 } }, CancellationToken.None);
        async Task<MessageEntry> AssistantAsync(string text)
            => (MessageEntry)await facts.AppendAsync(new MessageEntry { Message = Faux.AssistantMessage(text) }, CancellationToken.None);

        var u1 = await UserAsync(new string('a', length));
        var a1 = await AssistantAsync(new string('b', length));
        var u2 = await UserAsync(new string('c', length));
        var a2 = await AssistantAsync(new string('d', length));
        return (u1, a1, u2, a2);
    }

    private static (Compactor Compactor, SessionFacts Facts, SessionState State, EventDispatcher Events, FauxProvider Faux, Func<int> RefreshCount)
        Make(Func<SystemMessage>? snapshotSystemMessage = null)
    {
        var faux = new FauxProvider();
        var port = new FauxModelPort(faux);
        var facts = SessionFacts.Create(null, "w", "k", null);
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        state.SetModel("faux-1", "faux", 128_000);   // 与 AgentLoop ⑤ 同口径：压缩前窗口已由模型解析写入（预算 = 128000 × ratio）
        var options = new AgentSessionOptions("k", "sys", Array.Empty<ITool>());
        var controller = new ModelController(facts, state, events, options, port);
        var refreshes = 0;
        var compactor = new Compactor(facts, state, events, options, port, controller,
            snapshotSystemMessage: snapshotSystemMessage ?? (() => new SystemMessage { Content = MessageContent.From("快照"), Timestamp = 1 }),
            measureTokens: () => Task.FromResult<int?>(42),
            refreshMessagesFromPath: () => refreshes++);
        return (compactor, facts, state, events, faux, () => refreshes);
    }

    private static Task DrainAsync(EventDispatcher events)
    {
        while (events.Drain(64) > 0) { }
        return Task.CompletedTask;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("条件超时");
            await Task.Delay(2);
        }
    }

    [Fact]
    public async Task RunAsync_completes_writes_entry_and_emits_events_in_order()
    {
        var (compactor, facts, state, events, faux, refreshCount) = Make();
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);
        var seeded = await SeedAsync(facts, 40);
        faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("前情提要摘要")) });

        var result = await compactor.RunAsync(CompactionMode.AfterRun, new CompactionParameters(TargetRatio: 0.0001f), CancellationToken.None);
        await DrainAsync(events);

        Assert.Equal(CompactionStatus.Completed, result.Status);
        Assert.Equal(40, result.TokensBefore);
        Assert.Equal(42, result.TokensAfter);
        Assert.Equal(2, result.EntriesSummarized);
        Assert.Equal(3, result.EntriesKept);                     // u2 + a2 + 新建的 compaction（含两端）
        Assert.Equal("faux-1", result.ModelUsed);
        Assert.Null(result.ErrorMessage);
        Assert.True(result.Elapsed >= TimeSpan.Zero);

        var compaction = Assert.IsType<CompactionEntry>(facts.Index.Path[^1]);
        Assert.Equal(result.SummaryEntryId, compaction.Id);
        Assert.Equal("前情提要摘要", compaction.Summary);
        Assert.Equal(seeded.U2.Id, compaction.FirstKeptEntryId);
        Assert.Equal(40, compaction.TokensBefore);
        Assert.Equal("快照", Assert.IsType<MessageContent.Text>(compaction.SystemMessage!.Content).Value);
        Assert.False(compaction.FromHook);
        Assert.NotNull(compaction.UsageStats);

        Assert.Equal(new[]
        {
            AgentSessionEventKind.CompactionStarted,
            AgentSessionEventKind.EntryAppended,
            AgentSessionEventKind.CompactionEnded,
        }, seen.Select(e => e.Kind).ToArray());
        var started = Assert.IsType<CompactionStartedPayload>(seen[0].Payload);
        Assert.Equal(CompactionMode.AfterRun, started.Reason);
        Assert.Equal(40, started.EstimatedTokensBefore);
        Assert.Equal(EntryKind.Compaction, Assert.IsType<EntrySummary>(seen[1].Payload).Kind);
        Assert.Same(result, seen[2].Payload);
        Assert.Equal(1, refreshCount());
        Assert.Null(state.Status.ContextTokens);
        Assert.Null(state.Status.ContextPercent);
        Assert.False(state.Status.IsCompacting);
    }

    [Fact]
    public async Task RunAsync_returns_AlreadyCompacted_for_empty_path_and_after_the_leaf_is_a_compaction()
    {
        var (compactor, facts, _, events, faux, _) = Make();
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);
        var first = await compactor.RunAsync(CompactionMode.AfterRun, null, CancellationToken.None);
        Assert.Equal(CompactionStatus.AlreadyCompacted, first.Status);

        await SeedAsync(facts);
        faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("摘要")) });
        var completed = await compactor.RunAsync(CompactionMode.AfterRun, new CompactionParameters(TargetRatio: 0.0001f), CancellationToken.None);
        Assert.Equal(CompactionStatus.Completed, completed.Status);
        await DrainAsync(events);
        seen.Clear();

        var second = await compactor.RunAsync(CompactionMode.AfterRun, new CompactionParameters(TargetRatio: 0.0001f), CancellationToken.None);
        Assert.Equal(CompactionStatus.AlreadyCompacted, second.Status);
        Assert.Empty(seen);
    }

    [Fact]
    public async Task RunAsync_returns_NothingToCompact_when_the_window_is_smaller_than_the_budget()
    {
        var (compactor, facts, _, events, _, _) = Make();
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);
        await SeedAsync(facts);
        var before = facts.Index.Path.Count;

        var result = await compactor.RunAsync(CompactionMode.AfterRun, null, CancellationToken.None);   // 默认 budget 51200
        await DrainAsync(events);

        Assert.Equal(CompactionStatus.NothingToCompact, result.Status);
        Assert.Equal(before, facts.Index.Path.Count);
        Assert.Empty(seen);
    }

    [Fact]
    public async Task AbortAsync_cancels_the_running_summary_and_waits_until_it_stops()
    {
        var (compactor, facts, state, events, faux, _) = Make();
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);
        await SeedAsync(facts);
        faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Factory(async (_, opts, _, _) =>
            {
                await Task.Delay(Timeout.Infinite, opts!.CancellationToken).ConfigureAwait(false);
                return Faux.AssistantMessage("永远到不了");
            }),
        });

        var task = compactor.RunAsync(CompactionMode.AfterRun, new CompactionParameters(TargetRatio: 0.0001f), CancellationToken.None);
        await WaitUntilAsync(() => state.Status.IsCompacting);
        await compactor.AbortAsync();
        var result = await task;
        await DrainAsync(events);

        Assert.Equal(CompactionStatus.Cancelled, result.Status);
        Assert.IsNotType<CompactionEntry>(facts.Index.Path[^1]);
        Assert.False(state.Status.IsCompacting);
        Assert.Equal(CompactionMode.AfterRun, Assert.IsType<CompactionStartedPayload>(seen[0].Payload).Reason);
        Assert.Equal(CompactionStatus.Cancelled, Assert.IsType<CompactionResult>(seen[^1].Payload).Status);
    }

    [Fact]
    public async Task A_custom_strategy_failure_lands_in_Failed_and_a_custom_strategy_is_used()
    {
        var (compactor, facts, _, events, _, _) = Make();
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);
        await SeedAsync(facts);
        var strategy = new CustomStrategy(planWithWork: true) { ThrowOnSummary = "boom" };
        compactor.SetStrategy(strategy);

        var failed = await compactor.RunAsync(CompactionMode.AfterRun, null, CancellationToken.None);
        await DrainAsync(events);

        Assert.Equal(CompactionStatus.Failed, failed.Status);
        Assert.Contains("boom", failed.ErrorMessage!);
        Assert.Null(failed.SummaryEntryId);
        Assert.Equal(1, strategy.PlanCalls);
        Assert.Equal(1, strategy.SummarizeCalls);
        Assert.IsNotType<CompactionEntry>(facts.Index.Path[^1]);
        Assert.Equal(CompactionStatus.Failed, Assert.IsType<CompactionResult>(seen[^1].Payload).Status);
        Assert.Throws<ArgumentNullException>(() => compactor.SetStrategy(null!));
    }

    [Fact]
    public async Task Snapshot_failure_lands_in_Failed_with_CompactionEnded_and_no_entry()
    {
        var (compactor, facts, state, events, faux, _) = Make(
            snapshotSystemMessage: () => throw new InvalidOperationException("persona too long"));
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);
        await SeedAsync(facts, 40);
        faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("摘要")) });

        var result = await compactor.RunAsync(CompactionMode.AfterRun, new CompactionParameters(TargetRatio: 0.0001f), CancellationToken.None);
        await DrainAsync(events);

        Assert.Equal(CompactionStatus.Failed, result.Status);
        Assert.Contains("persona too long", result.ErrorMessage!);
        Assert.Null(result.SummaryEntryId);
        Assert.DoesNotContain(facts.Index.Path, e => e is CompactionEntry);
        Assert.False(state.Status.IsCompacting);
        Assert.Equal(new[]
        {
            AgentSessionEventKind.CompactionStarted,
            AgentSessionEventKind.CompactionEnded,
        }, seen.Select(e => e.Kind).ToArray());
        Assert.Equal(CompactionStatus.Failed, Assert.IsType<CompactionResult>(seen[1].Payload).Status);
    }

    [Fact]
    public void SetEnabled_slots_and_ApplyPending_stage_the_auto_compaction_flag()
    {
        var (compactor, _, state, _, _, _) = Make();
        Assert.False(state.Status.AutoCompactionEnabled);

        Assert.True(compactor.SetEnabledQueued(true));
        Assert.False(state.Status.AutoCompactionEnabled);
        compactor.ApplyPending();
        Assert.True(state.Status.AutoCompactionEnabled);

        Assert.False(compactor.SetEnabledNow(false));
        Assert.False(state.Status.AutoCompactionEnabled);
    }

    [Fact]
    public async Task TryAutoCompactAsync_requires_enabled_flag_threshold_and_a_compactable_leaf()
    {
        var (compactor, facts, state, events, faux, _) = Make();
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);
        await SeedAsync(facts, 80);                       // 每段 80 字符 → 20 token；budget = (int)(100*0.4) = 40 → 切点 u2
        state.SetModel("m", "p", 100);
        state.SetContextTokens(90);                       // ContextPercent = 90
        faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("自动摘要")) });

        await compactor.TryAutoCompactAsync(CancellationToken.None);   // 开关 false → 不压
        Assert.IsNotType<CompactionEntry>(facts.Index.Path[^1]);

        state.SetAutoCompactionEnabled(true);
        state.SetContextTokens(84);                      // 低于 85
        await compactor.TryAutoCompactAsync(CancellationToken.None);
        Assert.IsNotType<CompactionEntry>(facts.Index.Path[^1]);

        state.SetContextTokens(90);
        await compactor.TryAutoCompactAsync(CancellationToken.None);
        Assert.IsType<CompactionEntry>(facts.Index.Path[^1]);

        await DrainAsync(events);
        Assert.Equal(CompactionMode.AfterRun, Assert.IsType<CompactionStartedPayload>(seen[0].Payload).Reason);
    }
}

file sealed class CustomStrategy : ICompactionStrategy
{
    private readonly bool _planWithWork;
    internal CustomStrategy(bool planWithWork) => _planWithWork = planWithWork;
    internal int PlanCalls { get; private set; }
    internal int SummarizeCalls { get; private set; }
    internal string? ThrowOnSummary { get; init; }

    public CompactionPlan Plan(CompactionInput input)
    {
        PlanCalls++;
        if (!_planWithWork || input.Window.Count < 2)
            return new CompactionPlan { EntriesToCompact = Array.Empty<SessionEntry>(), FirstKeptEntryId = string.Empty };
        return new CompactionPlan
        {
            EntriesToCompact = input.Window.Take(1).ToArray(),
            FirstKeptEntryId = input.Window[1].Id,
            TokensBefore = 10,
        };
    }

    public Task<CompactionOutput> SummarizeAsync(CompactionPlan plan, CancellationToken ct)
    {
        SummarizeCalls++;
        if (ThrowOnSummary is not null) throw new InvalidOperationException(ThrowOnSummary);
        return Task.FromResult(new CompactionOutput { Summary = "自定义摘要", FirstKeptEntryId = plan.FirstKeptEntryId, Usage = null, Details = null });
    }
}

file sealed class BlockingTool : ITool
{
    private readonly TaskCompletionSource<bool> _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Entered => _entered.Task;
    internal void Release() => _release.TrySetResult(true);
    public string Name => "gate";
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

/// <summary>回调由测试提供的探针工具（T33 重入：在工具里调 <c>CompactAsync</c>）。</summary>
file sealed class CallbackTool : ITool
{
    private readonly Func<ToolInvocation, IToolContext, CancellationToken, Task<AgentToolResult>> _onExecute;

    internal CallbackTool(string name, Func<ToolInvocation, IToolContext, CancellationToken, Task<AgentToolResult>> onExecute)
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

public sealed class LoopCompactionTests
{
    private static async Task<(MessageEntry U1, MessageEntry A1, MessageEntry U2, MessageEntry A2)> SeedAsync(SessionFacts facts)
    {
        Task<SessionEntry> UserAsync(string text) => facts.AppendAsync(new MessageEntry { Message = new UserMessage { Content = MessageContent.From(text), Timestamp = 1 } }, CancellationToken.None);
        Task<SessionEntry> AssistantAsync(string text) => facts.AppendAsync(new MessageEntry { Message = Faux.AssistantMessage(text) }, CancellationToken.None);
        var u1 = await UserAsync(new string('a', 40));
        var a1 = await AssistantAsync(new string('b', 40));
        var u2 = await UserAsync(new string('c', 40));
        var a2 = await AssistantAsync(new string('d', 40));
        return ((MessageEntry)u1, (MessageEntry)a1, (MessageEntry)u2, (MessageEntry)a2);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("条件超时");
            await Task.Delay(2);
        }
    }

    private static Task DrainAsync(EventDispatcher events)
    {
        while (events.Drain(64) > 0) { }
        return Task.CompletedTask;
    }

    /// <summary>小窗口 Faux（<c>ContextWindow=100</c>）：usage 由 Faux 按字符估算（T30 / T31）。</summary>
    private static FauxModelPort SmallPort()
        => new FauxModelPort(new FauxProvider(new FauxProviderOptions
        {
            Models = new[] { new FauxModelDefinition { Id = "faux-1", ContextWindow = 100 } },
        }));

    /// <summary>常驻摘要工厂：等取消令牌，直到被 abort（T24 第一段 / T33）。</summary>
    private static FauxResponseStep GatedSummary()
        => new FauxResponseStep.Factory(async (_, opts, _, _) =>
        {
            await Task.Delay(Timeout.Infinite, opts!.CancellationToken).ConfigureAwait(false);
            return Faux.AssistantMessage("永远到不了");
        });

    /// <summary>一次工具调用响应（无正文，<see cref="StopReason.ToolUse"/>）。</summary>
    private static FauxResponseStep ToolCallStep(string toolName = "gate", string callId = "call-gate")
        => new FauxResponseStep.Response(Faux.AssistantMessage(
            new ContentBlock[] { Faux.ToolCall(toolName, new JsonObject(), callId) }, StopReason.ToolUse));

    /// <summary>夹具修正（同 Task 10 <c>Make()</c> 的先例）：没先跑过 run 时 <c>Status.ContextWindow</c> 仍是 0，
    /// <see cref="Compactor.RunAsync"/> 的预算走 <c>ContextWindow &lt;= 0 → 20000</c>（spec §4.8-3），
    /// <c>TargetRatio: 0.0001f</c> 不生效、40 token 的窗口必得 <c>NothingToCompact</c>。先按 <c>⑤</c> 的口径立窗口。</summary>
    private static void PrimeWindow(AgentLoop loop) => loop.State.SetModel("faux-1", "faux", 128_000);

    [Fact]
    public async Task CompactAsync_refreshes_state_messages_and_the_entry_survives_a_restart()
    {
        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, "World_w1/sessions/k.jsonl");
        var (loop, port, events, facts) = TestLoop.Create(store: store);
        // TestLoop.Create 的 facts 用 files=null；重启读回不需要 files
        PrimeWindow(loop);   // 夹具修正：未跑过 run 时 ContextWindow=0 → 预算 20000，TargetRatio 不生效
        var seeded = await SeedAsync(facts);
        port.Faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("前情提要摘要")) });
        var before = loop.State.Messages;

        var result = await loop.CompactAsync(CompactionMode.AfterRun, new CompactionParameters(TargetRatio: 0.0001f), CancellationToken.None);

        Assert.Equal(CompactionStatus.Completed, result.Status);
        Assert.NotSame(before, loop.State.Messages);
        var messages = loop.State.Messages;
        var snapshot = Assert.IsType<SystemMessage>(messages[0]);
        Assert.Equal("[persona]\nsys", EntrySerializer.ExtractText(snapshot.Content));   // TestLoop 默认 systemPrompt = "sys"
        Assert.Equal(Projector.CompactionSummaryPrefix + "前情提要摘要" + Projector.CompactionSummarySuffix,
            Assert.IsType<MessageContent.Text>(Assert.IsType<UserMessage>(messages[1]).Content).Value);
        Assert.Null(loop.State.Status.ContextTokens);

        // T18：结果报告与 entry 字段
        var entry = Assert.IsType<CompactionEntry>(facts.Index.Path[^1]);
        Assert.Equal(result.SummaryEntryId, entry.Id);
        Assert.Equal("前情提要摘要", entry.Summary);
        Assert.Equal(seeded.U2.Id, entry.FirstKeptEntryId);
        Assert.True(result.TokensBefore > 0);
        Assert.True(result.TokensAfter > 0);
        Assert.Equal(2, result.EntriesSummarized);
        Assert.Equal(3, result.EntriesKept);
        Assert.Equal("faux-1", result.ModelUsed);
        Assert.True(result.Elapsed >= TimeSpan.Zero);
        Assert.NotNull(entry.SystemMessage);
        Assert.False(entry.FromHook);
        Assert.NotNull(entry.UsageStats);

        // 重启能续：同一条 store 读回 → LoadFrom → Project 与内存投影逐条一致
        await facts.FlushAsync(CancellationToken.None);
        var reopened = SessionFacts.Create(store, "w", "k", null);
        reopened.LoadFrom(await store.ReadAllAsync(CancellationToken.None));
        var inMemory = Projector.Project(facts.Index.Path, ThinkingLevel.Medium);
        var replayed = Projector.Project(reopened.Index.Path, ThinkingLevel.Medium);
        Assert.Equal(inMemory.Messages.Count, replayed.Messages.Count);
        Assert.Equal(inMemory.HasCompactionSystemSnapshot, replayed.HasCompactionSystemSnapshot);
        Assert.Equal(EntrySerializer.ExtractText(snapshot.Content), EntrySerializer.ExtractText(Assert.IsType<SystemMessage>(replayed.Messages[0]).Content));
    }

    [Fact]
    public async Task AfterRun_queues_behind_an_in_flight_run()
    {
        var tool = new BlockingTool();
        var (loop, port, events, _) = TestLoop.Create(tools: new ITool[] { tool });
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);

        port.Faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("第一回合回复")) });
        await loop.RunAsync(new UserTrigger(new string('a', 40)), CancellationToken.None);

        port.Faux.SetResponses(new[]
        {
            ToolCallStep(),
            new FauxResponseStep.Response(Faux.AssistantMessage("第二回合回复")),
            new FauxResponseStep.Response(Faux.AssistantMessage("摘要")),
        });

        var run2 = loop.RunAsync(new UserTrigger(new string('b', 40)), CancellationToken.None);
        await tool.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        var compactTask = loop.CompactAsync(CompactionMode.AfterRun, new CompactionParameters(TargetRatio: 0.0001f), CancellationToken.None);
        Assert.False(compactTask.IsCompleted);

        tool.Release();
        var run2Result = await run2.WaitAsync(TimeSpan.FromSeconds(5));
        var compact = await compactTask.WaitAsync(TimeSpan.FromSeconds(5));
        await DrainAsync(events);

        Assert.Equal(RunStatus.Completed, run2Result.Status);
        Assert.Equal(CompactionStatus.Completed, compact.Status);
        var lastRunEnded = seen.FindLastIndex(e => e.Kind == AgentSessionEventKind.RunEnded);
        var compactionStarted = seen.FindIndex(e => e.Kind == AgentSessionEventKind.CompactionStarted);
        Assert.True(lastRunEnded >= 0, "缺少 RunEnded 事件");
        Assert.True(compactionStarted > lastRunEnded, "CompactionStarted 必须晚于最后一次 RunEnded");
    }

    [Fact]
    public async Task Interrupt_aborts_the_running_turn_then_compacts()
    {
        var tool = new BlockingTool();
        var (loop, port, events, _) = TestLoop.Create(tools: new ITool[] { tool });
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);

        port.Faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("第一回合回复")) });
        await loop.RunAsync(new UserTrigger(new string('a', 40)), CancellationToken.None);

        port.Faux.SetResponses(new[]
        {
            ToolCallStep(),
            new FauxResponseStep.Response(Faux.AssistantMessage("第二回合回复")),
            new FauxResponseStep.Response(Faux.AssistantMessage("摘要")),
        });

        var run2 = loop.RunAsync(new UserTrigger(new string('b', 40)), CancellationToken.None);
        await tool.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        var compact = await loop.CompactAsync(CompactionMode.Interrupt, new CompactionParameters(TargetRatio: 0.0001f), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        var run2Result = await run2.WaitAsync(TimeSpan.FromSeconds(5));
        await DrainAsync(events);

        Assert.Equal(RunStatus.Aborted, run2Result.Status);
        Assert.Equal(CompactionStatus.Completed, compact.Status);

        var abortedRunEnded = seen.FindIndex(e => e.Kind == AgentSessionEventKind.RunEnded
            && e.Payload is RunResult result && result.Status == RunStatus.Aborted);
        Assert.True(abortedRunEnded >= 0, "缺少 Aborted 的 RunEnded 事件");
        var compactionStarted = seen.FindIndex(e => e.Kind == AgentSessionEventKind.CompactionStarted);
        Assert.True(compactionStarted > abortedRunEnded, "CompactionStarted 必须晚于被中止 turn 的 RunEnded");
        var started = Assert.IsType<CompactionStartedPayload>(seen[compactionStarted].Payload);
        Assert.Equal(CompactionMode.Interrupt, started.Reason);
    }

    [Fact]
    public async Task AbortCompactionAsync_cancels_a_gated_summary()
    {
        var (loop, port, events, facts) = TestLoop.Create();
        PrimeWindow(loop);   // 夹具修正：预算 = ContextWindow × TargetRatio（未跑过 run 时窗口为 0）
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);
        await SeedAsync(facts);
        port.Faux.SetResponses(new[] { GatedSummary() });

        var compactTask = loop.CompactAsync(CompactionMode.AfterRun, new CompactionParameters(TargetRatio: 0.0001f), CancellationToken.None);
        await WaitUntilAsync(() => loop.State.Status.IsCompacting);

        await loop.AbortCompactionAsync();
        var r = await compactTask.WaitAsync(TimeSpan.FromSeconds(5));
        await DrainAsync(events);

        Assert.Equal(CompactionStatus.Cancelled, r.Status);
        Assert.DoesNotContain(facts.Index.Path, e => e is CompactionEntry);
        Assert.Contains(seen, e => e.Kind == AgentSessionEventKind.CompactionEnded
            && e.Payload is CompactionResult ended && ended.Status == CompactionStatus.Cancelled);
        Assert.False(loop.State.Status.IsCompacting);
    }

    [Fact]
    public async Task AbortCompactionAsync_cancels_a_compaction_waiting_for_the_gate()
    {
        var tool = new BlockingTool();
        var (loop, port, events, facts) = TestLoop.Create(tools: new ITool[] { tool });
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);

        port.Faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("第一回合回复")) });
        await loop.RunAsync(new UserTrigger(new string('a', 40)), CancellationToken.None);

        port.Faux.SetResponses(new[]
        {
            ToolCallStep(),
            new FauxResponseStep.Response(Faux.AssistantMessage("第二回合回复")),
        });

        var run2 = loop.RunAsync(new UserTrigger(new string('b', 40)), CancellationToken.None);
        await tool.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        var compactTask = loop.CompactAsync(CompactionMode.AfterRun, new CompactionParameters(TargetRatio: 0.0001f), CancellationToken.None);
        Assert.False(compactTask.IsCompleted);
        await loop.AbortCompactionAsync();
        var r = await compactTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(CompactionStatus.Cancelled, r.Status);

        tool.Release();
        var run2Result = await run2.WaitAsync(TimeSpan.FromSeconds(5));
        await DrainAsync(events);

        Assert.Equal(RunStatus.Completed, run2Result.Status);
        Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.CompactionStarted);
        Assert.DoesNotContain(facts.Index.Path, e => e is CompactionEntry);
    }

    [Fact]
    public async Task Summary_failure_three_way_lands_in_Failed()
    {
        async Task<(CompactionResult Result, SessionFacts Facts)> CompactWithAsync(FauxResponseStep step)
        {
            var (loop, port, _, facts) = TestLoop.Create();
            PrimeWindow(loop);   // 夹具修正：预算 = ContextWindow × TargetRatio（未跑过 run 时窗口为 0）
            await SeedAsync(facts);
            port.Faux.SetResponses(new[] { step });
            var result = await loop.CompactAsync(CompactionMode.AfterRun, new CompactionParameters(TargetRatio: 0.0001f), CancellationToken.None);
            return (result, facts);
        }

        var error = await CompactWithAsync(new FauxResponseStep.Response(
            Faux.AssistantMessage("", StopReason.Error, errorMessage: "boom")));
        Assert.Equal(CompactionStatus.Failed, error.Result.Status);
        Assert.Contains("boom", error.Result.ErrorMessage!);
        Assert.Null(error.Result.SummaryEntryId);
        Assert.DoesNotContain(error.Facts.Index.Path, e => e is CompactionEntry);

        var truncated = await CompactWithAsync(new FauxResponseStep.Response(
            Faux.AssistantMessage("x", StopReason.Length)));
        Assert.Equal(CompactionStatus.Failed, truncated.Result.Status);
        Assert.Contains("截断", truncated.Result.ErrorMessage!);
        Assert.Null(truncated.Result.SummaryEntryId);
        Assert.DoesNotContain(truncated.Facts.Index.Path, e => e is CompactionEntry);

        var toolUse = await CompactWithAsync(new FauxResponseStep.Response(Faux.AssistantMessage(
            new ContentBlock[] { Faux.Text("x"), Faux.ToolCall("echo", new JsonObject(), "c1") },
            StopReason.ToolUse)));
        Assert.Equal(CompactionStatus.Failed, toolUse.Result.Status);
        Assert.Contains("工具调用", toolUse.Result.ErrorMessage!);
        Assert.Null(toolUse.Result.SummaryEntryId);
        Assert.DoesNotContain(toolUse.Facts.Index.Path, e => e is CompactionEntry);
    }

    [Fact]
    public async Task Custom_strategy_via_loop_compactor_is_honored()
    {
        var (loop, _, _, facts) = TestLoop.Create();
        await SeedAsync(facts);

        var empty = new CustomStrategy(planWithWork: false);
        loop.Compactor.SetStrategy(empty);
        var nothing = await loop.CompactAsync(CompactionMode.AfterRun, null, CancellationToken.None);
        Assert.Equal(CompactionStatus.NothingToCompact, nothing.Status);
        Assert.Equal(1, empty.PlanCalls);
        Assert.Equal(0, empty.SummarizeCalls);
        Assert.Throws<ArgumentNullException>(() => loop.Compactor.SetStrategy(null!));

        var working = new CustomStrategy(planWithWork: true);
        loop.Compactor.SetStrategy(working);
        var completed = await loop.CompactAsync(CompactionMode.AfterRun, null, CancellationToken.None);
        Assert.Equal(CompactionStatus.Completed, completed.Status);
        Assert.Equal(1, working.PlanCalls);
        Assert.Equal(1, working.SummarizeCalls);
        var entry = Assert.IsType<CompactionEntry>(facts.Index.Path[^1]);
        Assert.Equal("自定义摘要", entry.Summary);
    }

    [Fact]
    public async Task Auto_compaction_is_off_by_default_at_ninety_percent()
    {
        var port = SmallPort();
        var (loop, _, events, _) = TestLoop.Create(systemPrompt: "", models: port);
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);
        port.Faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("abcde")) });

        var result = await loop.RunAsync(new UserTrigger(new string('a', 350)), CancellationToken.None);
        await DrainAsync(events);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(90, loop.State.Status.ContextPercent);
        Assert.False(loop.State.Status.AutoCompactionEnabled);
        Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.CompactionStarted);
    }

    [Fact]
    public async Task Auto_compaction_runs_once_at_run_end_when_enabled()
    {
        var port = SmallPort();
        var (loop, _, events, _) = TestLoop.Create(systemPrompt: "", models: port);
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);
        port.Faux.SetResponses(new[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(new string('b', 100))),
            new FauxResponseStep.Response(Faux.AssistantMessage(new string('d', 100))),
            new FauxResponseStep.Response(Faux.AssistantMessage("摘要")),
            new FauxResponseStep.Response(Faux.AssistantMessage("y")),
        });

        var run1 = await loop.RunAsync(new UserTrigger(new string('a', 100)), CancellationToken.None);
        Assert.Equal(RunStatus.Completed, run1.Status);
        Assert.Equal(50, loop.State.Status.ContextPercent);
        Assert.False(loop.State.Status.AutoCompactionEnabled);

        Assert.True(loop.SetAutoCompactionEnabled(true));
        Assert.True(loop.State.Status.AutoCompactionEnabled);

        var run2 = await loop.RunAsync(new UserTrigger(new string('c', 100)), CancellationToken.None);
        await DrainAsync(events);
        Assert.Equal(RunStatus.Completed, run2.Status);
        Assert.Null(loop.State.Status.ContextTokens);
        var started = Assert.Single(seen, e => e.Kind == AgentSessionEventKind.CompactionStarted);
        Assert.Equal(CompactionMode.AfterRun, Assert.IsType<CompactionStartedPayload>(started.Payload).Reason);
        var compactionStarted = seen.FindLastIndex(e => e.Kind == AgentSessionEventKind.CompactionStarted);
        var lastRunEnded = seen.FindLastIndex(e => e.Kind == AgentSessionEventKind.RunEnded);
        Assert.True(lastRunEnded < compactionStarted, "CompactionStarted 必须晚于 RunEnded");

        var run3 = await loop.RunAsync(new UserTrigger("x"), CancellationToken.None);
        await DrainAsync(events);
        Assert.Equal(RunStatus.Completed, run3.Status);
        Assert.True(loop.State.Status.ContextPercent < 85);
        Assert.Single(seen, e => e.Kind == AgentSessionEventKind.CompactionStarted);
    }

    [Fact]
    public async Task Auto_compaction_is_skipped_when_the_run_was_aborted()
    {
        var port = SmallPort();
        var tool = new BlockingTool();
        var (loop, _, events, facts) = TestLoop.Create(systemPrompt: "", models: port, tools: new ITool[] { tool });
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);
        await SeedAsync(facts);                                  // 有回合起点可切，自动压缩若触发会真压出 entry
        loop.State.SetContextTokens(90);                         // 小窗口 100 → ContextPercent = 90
        Assert.True(loop.SetAutoCompactionEnabled(true));

        port.Faux.SetResponses(new[]
        {
            ToolCallStep(),
            new FauxResponseStep.Response(Faux.AssistantMessage("abort 后的空转请求（抽到即回 Aborted）")),
            new FauxResponseStep.Response(Faux.AssistantMessage("摘要")),   // 若 ⑧ 误触发自动压缩，这条会被摘要用掉
        });

        var run = loop.RunAsync(new UserTrigger(new string('a', 350)), CancellationToken.None);
        await tool.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        var abort = await loop.AbortAsync();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(5));
        await DrainAsync(events);

        Assert.True(abort.StoppedRun);
        Assert.Equal(RunStatus.Aborted, result.Status);
        var runEndedIndex = seen.FindLastIndex(e => e.Kind == AgentSessionEventKind.RunEnded);
        Assert.True(runEndedIndex >= 0, "缺少 RunEnded 事件");
        Assert.Equal(RunStatus.Aborted, Assert.IsType<RunResult>(seen[runEndedIndex].Payload).Status);
        // 小窗口 100；种子 4×40 字符 + 350 字符 trigger → Faux 实测 usage ≥ 85 token，⑧ 时阈值仍成立
        // （没有守卫就会发起自动压缩并清掉 ContextPercent）。
        Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.CompactionStarted);
        Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.CompactionEnded);
        Assert.DoesNotContain(facts.Index.Path, e => e is CompactionEntry);
        Assert.False(loop.State.Status.IsCompacting);
    }

    [Fact]
    public async Task SetAutoCompactionEnabled_queues_while_a_run_is_in_flight()
    {
        var tool = new BlockingTool();
        var (loop, port, _, _) = TestLoop.Create(tools: new ITool[] { tool });
        port.Faux.SetResponses(new[]
        {
            ToolCallStep(),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });

        var run = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        await tool.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(loop.State.Status.AutoCompactionEnabled);
        Assert.True(loop.SetAutoCompactionEnabled(true));
        Assert.False(loop.State.Status.AutoCompactionEnabled);

        tool.Release();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.True(loop.State.Status.AutoCompactionEnabled);
    }

    [Fact]
    public async Task IsCompacting_blocks_new_prompts_and_reentry_inside_a_run_throws()
    {
        var (loop, port, events, facts) = TestLoop.Create();
        PrimeWindow(loop);   // 夹具修正：预算 = ContextWindow × TargetRatio（未跑过 run 时窗口为 0）
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);
        await SeedAsync(facts);
        port.Faux.SetResponses(new[] { GatedSummary() });

        var task = loop.CompactAsync(CompactionMode.AfterRun, new CompactionParameters(TargetRatio: 0.0001f), CancellationToken.None);
        await WaitUntilAsync(() => loop.State.Status.IsCompacting);

        await Assert.ThrowsAsync<InvalidOperationException>(() => loop.RunAsync(new UserTrigger("x"), CancellationToken.None));

        var waitIdle = loop.WaitForIdleAsync(CancellationToken.None);
        Assert.False(waitIdle.IsCompleted);

        await loop.AbortCompactionAsync();
        var r = await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(CompactionStatus.Cancelled, r.Status);

        await waitIdle.WaitAsync(TimeSpan.FromSeconds(5));
        await DrainAsync(events);
        Assert.False(loop.State.Status.IsCompacting);
        Assert.Contains(seen, e => e.Kind == AgentSessionEventKind.CompactionEnded
            && e.Payload is CompactionResult ended && ended.Status == CompactionStatus.Cancelled);
    }

    [Fact]
    public async Task CompactAsync_inside_a_run_throws()
    {
        AgentLoop? loop = null;
        InvalidOperationException? captured = null;
        var tool = new CallbackTool("probe", async (_, _, _) =>
        {
            try
            {
                await loop!.CompactAsync(CompactionMode.AfterRun, null, CancellationToken.None);
                return new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "no-throw" } } };
            }
            catch (InvalidOperationException ex)
            {
                captured = ex;
                return new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "threw" } } };
            }
        });
        var (created, port, _, _) = TestLoop.Create(tools: new ITool[] { tool });
        loop = created;
        port.Faux.SetResponses(new[]
        {
            ToolCallStep("probe", "call-probe"),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });

        var result = await created.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.NotNull(captured);
        Assert.Contains("不能在 run 内调 CompactAsync", captured!.Message);
    }
}

public sealed class CompactorHookTests
{
    private static (Compactor Compactor, SessionFacts Facts, SessionState State, EventDispatcher Events, FauxProvider Faux) Make(
        Func<CompactProposal, CancellationToken, Task<CompactDecision?>>? hook = null)
    {
        var faux = new FauxProvider();
        var port = new FauxModelPort(faux);
        var facts = SessionFacts.Create(null, "w", "k", null);
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        state.SetModel("faux-1", "faux", 128_000);
        var options = new AgentSessionOptions("k", "sys", Array.Empty<ITool>());
        var controller = new ModelController(facts, state, events, options, port);
        var compactor = new Compactor(facts, state, events, options, port, controller,
            () => new SystemMessage { Content = MessageContent.From("快照"), Timestamp = 1 },
            () => Task.FromResult<int?>(42),
            () => { });
        if (hook is not null) compactor.SetBeforeCompactHook(hook);
        return (compactor, facts, state, events, faux);
    }

    private static async Task SeedAsync(SessionFacts facts)
    {
        await facts.AppendAsync(new MessageEntry { Message = new UserMessage { Content = MessageContent.From(new string('a', 40)), Timestamp = 1 } }, CancellationToken.None);
        await facts.AppendAsync(new MessageEntry { Message = Faux.AssistantMessage(new string('b', 40)) }, CancellationToken.None);
        await facts.AppendAsync(new MessageEntry { Message = new UserMessage { Content = MessageContent.From(new string('c', 40)), Timestamp = 3 } }, CancellationToken.None);
        await facts.AppendAsync(new MessageEntry { Message = Faux.AssistantMessage(new string('d', 40)) }, CancellationToken.None);
    }

    [Fact]
    public async Task Veto_returns_Cancelled_with_no_state_change_no_events_and_no_entry()
    {
        CompactProposal? seen = null;
        var (compactor, facts, state, events, faux) = Make((proposal, _) =>
        {
            seen = proposal;
            return Task.FromResult<CompactDecision?>(CompactDecision.Veto("别压"));
        });
        await SeedAsync(facts);
        faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("摘要")) });
        var eventsSeen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(eventsSeen.Add, null);

        var result = await compactor.RunAsync(
            CompactionMode.AfterRun,
            new CompactionParameters(CustomInstructions: "加要点", TargetRatio: 0.0001f),
            CancellationToken.None);
        while (events.Drain(64) > 0) { }

        Assert.Equal(CompactionStatus.Cancelled, result.Status);
        Assert.Equal("别压", result.ErrorMessage);
        Assert.Null(result.SummaryEntryId);
        Assert.Equal(0, result.TokensBefore);
        Assert.Equal(0, result.EntriesSummarized);
        Assert.False(state.Status.IsCompacting);
        Assert.IsNotType<CompactionEntry>(facts.Index.Path[^1]);
        Assert.Empty(eventsSeen);
        Assert.Equal(0, faux.State.CallCount);
        Assert.NotNull(seen);
        Assert.Equal(CompactionMode.AfterRun, seen!.Mode);
        Assert.Equal("加要点", seen.CustomInstructions);
        Assert.Null(seen.CurrentSummary);
        Assert.NotEmpty(seen.EntriesToCompact);
        Assert.False(string.IsNullOrEmpty(seen.FirstKeptEntryId));
    }

    [Fact]
    public async Task Hook_is_not_asked_for_AlreadyCompacted_or_NothingToCompact()
    {
        var calls = 0;
        var (compactor, facts, _, _, _) = Make((_, _) =>
        {
            calls++;
            return Task.FromResult<CompactDecision?>(CompactDecision.Approve());
        });

        // 空 path → AlreadyCompacted，不问 hook
        Assert.Equal(CompactionStatus.AlreadyCompacted,
            (await compactor.RunAsync(CompactionMode.AfterRun, null, CancellationToken.None)).Status);
        Assert.Equal(0, calls);

        // 策略给空计划 → NothingToCompact，不问 hook
        await facts.AppendAsync(new MessageEntry
        {
            Message = new UserMessage { Content = MessageContent.From("hi"), Timestamp = 1 },
        }, CancellationToken.None);
        compactor.SetStrategy(new HookStrategy());
        var none = await compactor.RunAsync(CompactionMode.AfterRun, null, CancellationToken.None);
        Assert.Equal(CompactionStatus.NothingToCompact, none.Status);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Approve_runs_normally()
    {
        var calls = 0;
        var (compactor, facts, _, events, faux) = Make((_, _) =>
        {
            calls++;
            return Task.FromResult<CompactDecision?>(CompactDecision.Approve());
        });
        await SeedAsync(facts);
        faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("摘要")) });

        var ok = await compactor.RunAsync(CompactionMode.AfterRun, new CompactionParameters(TargetRatio: 0.0001f), CancellationToken.None);

        Assert.Equal(CompactionStatus.Completed, ok.Status);
        Assert.Equal(1, calls);
        while (events.Drain(64) > 0) { }
    }

    [Fact]
    public void CurrentStrategy_returns_the_registered_strategy()
    {
        var (compactor, _, _, _, _) = Make();
        var before = compactor.CurrentStrategy;
        Assert.IsType<DefaultCompactionStrategy>(before);
        var custom = new HookStrategy();
        compactor.SetStrategy(custom);
        Assert.Same(custom, compactor.CurrentStrategy);
        compactor.SetStrategy(before);
        Assert.Same(before, compactor.CurrentStrategy);
    }

    private sealed class HookStrategy : ICompactionStrategy
    {
        public CompactionPlan Plan(CompactionInput input) => new() { FirstKeptEntryId = string.Empty };
        public Task<CompactionOutput> SummarizeAsync(CompactionPlan plan, CancellationToken ct) => Task.FromResult(new CompactionOutput());
    }
}
