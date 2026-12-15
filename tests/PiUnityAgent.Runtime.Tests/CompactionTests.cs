using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Types;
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
        Make()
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
            snapshotSystemMessage: () => new SystemMessage { Content = MessageContent.From("快照"), Timestamp = 1 },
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
