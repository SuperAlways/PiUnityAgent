using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;
using QueueMode = PiUnityAgent.Core.Agent.QueueMode;

namespace PiUnityAgent.Runtime.Tests;

/// <summary><c>AgentLoop.RunAsync</c> 的主通路：投影 → <c>Core.AgentLoop.RunAsync</c> → <c>RunResult</c>（spec §4.2 / §4.6.1）。</summary>
/// <remarks>
/// <para><b>钉四段</b>：Task 5 的主通路（投影 / RunResult 算法）、Task 6 的事件接线（§4.6 的 7 种 + Phase 迁移 +
/// 流式 partial + <c>DroppedEventCount</c>）、Task 7 的控制面（<c>AbortAsync</c> / <c>WaitForIdleAsync</c> /
/// <c>RunAsync(ct)</c> / <c>BeginClosing</c> / <c>QuiesceAsync</c>）与 Task 8 的队列消费（steer / followUp 两个钩子 +
/// <c>PendingAtEnd</c> + <c>PendingMessageCount</c>）。</para>
/// <para><b>模型的来路是 <see cref="FauxModelPort"/></b>（包 <c>Ai.Providers.FauxProvider</c>）：P5.4 没有生产
/// <c>IModelPort</c> 实现，测试里它是唯一的模型来源。</para>
/// <para><b>断言看两个面</b>：<see cref="AgentLoop.State"/>（<c>Messages</c> / <c>Status</c>）与
/// <see cref="SessionFacts"/>（entry 落没落、<c>parentId</c> 链对不对）。store 传 <c>null</c> 时 entry 只进索引——
/// 那正是"写 entry"这一动作的可观测面，与有没有文件无关。</para>
/// </remarks>
public sealed class RunLifecycleTests
{
    [Fact]
    public async Task Run_completes_and_returns_final_text()
    {
        var (loop, port, _, _) = TestLoop.Create();
        port.Faux.SetResponses(Reply("faux reply"));

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("faux reply", result.FinalText);
        Assert.Empty(result.PendingAtEnd);                       // 队列里没排东西 → PendingAtEnd 空
        Assert.True(result.Usage.TotalTokens > 0);               // faux 会估一份用量：全 0 说明没接上
    }

    /// <summary>没有 <c>IModelPort</c> 时 <c>RunAsync</c> 在 ④ 抛：<b>不许编一个默认模型让它看起来能跑</b>（spec §7.5）。</summary>
    [Fact]
    public async Task Run_without_a_model_port_throws_InvalidOperationException()
    {
        var facts = SessionFacts.Create(null, "w", "k", null);
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        var loop = new AgentLoop(
            facts,
            new ContextAssembler(facts, null),
            new ToolRegistry(Array.Empty<ITool>(), Array.Empty<ITool>(), facts, state, events, Array.Empty<IToolGuard>(), "k"),
            Array.Empty<IToolGuard>(),
            new AgentSessionOptions("k", "sys", Array.Empty<ITool>()),
            new TestHost(),
            events,
            models: null,
            state);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => loop.RunAsync(new UserTrigger("hi"), CancellationToken.None));
    }

    /// <summary>④ 抛了也必须把门放掉，否则<b>下一次 run 永远等不到</b>（单 runner 锁泄漏）。</summary>
    /// <remarks>门漏了这条用例会挂住，所以第二次 run 套了 5 秒上限：让"挂住"变成一条失败，而不是把 CI 拖死。</remarks>
    [Fact]
    public async Task Run_releases_the_gate_when_the_model_cannot_be_resolved()
    {
        var (loop, port, _, _) = TestLoop.Create();
        port.ResolveReturnsNull = true;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => loop.RunAsync(new UserTrigger("hi"), CancellationToken.None));

        port.ResolveReturnsNull = false;
        port.Faux.SetResponses(Reply("after the throw"));

        var second = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        var finished = await Task.WhenAny(second, Task.Delay(TimeSpan.FromSeconds(5)));

        Assert.Same(second, finished);
        Assert.Equal(RunStatus.Completed, (await second).Status);
    }

    [Fact]
    public async Task Run_appends_one_message_entry_per_message()
    {
        var (loop, port, _, facts) = TestLoop.Create();
        port.Faux.SetResponses(Reply("faux reply"));

        await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        var entries = MessageEntries(facts);

        Assert.Equal(2, entries.Length);
        Assert.Equal("user", entries[0].Message.Role);
        Assert.Equal("assistant", entries[1].Message.Role);
        Assert.False(string.IsNullOrEmpty(entries[0].Id));          // 落盘前盖过章（事件要引用它，P5.4 后继）
        Assert.Null(entries[0].ParentId);                           // 第一条是根（D-282）
        // R17（Task 6）：PrepareRequest 在 user 与 assistant 之间落一条 model_context_snapshot custom entry，
        // 分支顺序仍是 user → snapshot → assistant（assistant 的父是 snapshot、snapshot 的父是 user）。
        var snapshot = Assert.Single(facts.Index.Path.OfType<CustomEntry>(),
            c => c.CustomType == ContextSnapshotRecorder.CustomType);
        Assert.Equal(entries[0].Id, snapshot.ParentId);
        Assert.Equal(snapshot.Id, entries[1].ParentId);
    }

    /// <summary>第二次 run 的请求里必须带着第一次的历史（投影真的接上了，不是每轮都从空白开始）。</summary>
    [Fact]
    public async Task Run_projects_history_before_the_second_request()
    {
        var (loop, port, _, _) = TestLoop.Create();
        var seen = new List<int>();
        port.Faux.SetResponses(new[]
        {
            Step(context => { seen.Add(context.Messages.Count); return "first"; }),
            Step(context => { seen.Add(context.Messages.Count); return "second"; }),
        });

        await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        await loop.RunAsync(new UserTrigger("again"), CancellationToken.None);

        // 第一次 system+user=2；第二次 system+user+assistant+user=4
        Assert.Equal(new[] { 2, 4 }, seen);
    }

    /// <summary><c>ToMessages()</c> 每次 trigger 只调一次（D-275）：调两次会让一条 prompt 变成两条。</summary>
    [Fact]
    public async Task Run_calls_ToMessages_exactly_once()
    {
        var (loop, port, _, _) = TestLoop.Create();
        port.Faux.SetResponses(Reply("ok"));
        var trigger = new CountingTrigger();

        await loop.RunAsync(trigger, CancellationToken.None);

        Assert.Equal(1, trigger.Calls);
    }

    /// <summary>一条 trigger 可以产多条消息（<c>SystemTrigger</c>）：一条都不许吞。</summary>
    [Fact]
    public async Task SystemTrigger_with_several_messages_runs_them_all()
    {
        var (loop, port, _, facts) = TestLoop.Create();
        port.Faux.SetResponses(Reply("both"));
        var trigger = new SystemTrigger(new Message[] { Say("过月了"), Say("春天到了") }, "过月");

        var result = await loop.RunAsync(trigger, CancellationToken.None);

        var entries = MessageEntries(facts);

        Assert.Equal(3, entries.Length);                            // 两条 prompt + 一条助手
        Assert.Equal("过月了", TextOf(entries[0].Message));
        Assert.Equal("春天到了", TextOf(entries[1].Message));
        Assert.Equal("assistant", entries[2].Message.Role);
        Assert.Equal(RunStatus.Completed, result.Status);
    }

    [Fact]
    public async Task Status_reports_the_resolved_model()
    {
        var (loop, port, _, _) = TestLoop.Create();
        port.Faux.SetResponses(Reply("ok"));

        await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        var status = loop.State.Status;

        Assert.Equal(Faux.DefaultModelId, status.ModelName);         // "faux-1"
        Assert.Equal(Faux.DefaultProvider, status.ProviderName);     // "faux"
        Assert.Equal(128_000, status.ContextWindow);                 // FauxModelDefinition 的默认窗
        Assert.Equal(Faux.DefaultModelId, status.LastUsedModel);      // "配置 A 实际跑 B" 的那一格（§4.4 #17）
    }

    /// <summary>系统提示<b>在 run 之前就发布</b>：prompt 是第一条消息时 <c>Messages</c> 也得有它（§4.2 ⑤）。</summary>
    [Fact]
    public async Task Messages_holds_the_system_prompt_then_the_history()
    {
        var (loop, port, _, _) = TestLoop.Create(systemPrompt: "you are yaolao");
        port.Faux.SetResponses(Reply("ok"));

        await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        var messages = loop.State.Messages;

        Assert.Equal(new[] { "system", "user", "assistant" }, messages.Select(m => m.Role));
        Assert.Equal(
            "[persona]\nyou are yaolao",
            Assert.IsType<MessageContent.Text>(Assert.IsType<SystemMessage>(messages[0]).Content).Value);
    }

    /// <summary>每次 run 开头清掉上一次的尾巴：<c>TurnIndex</c> 先归零（本 run 随后由 TurnStart 重新数到 1）、半成品清空（Task 3 的两条裁决）。</summary>
    /// <remarks>Task 6 起 <c>TurnStart</c> 会 <c>BeginTurn</c>：预置的旧值 1 若没被清掉会变成 2，所以结果是 1 就证明"先清零、再数本轮"。</remarks>
    [Fact]
    public async Task Run_clears_turn_index_and_partial_before_it_starts()
    {
        var (loop, port, _, _) = TestLoop.Create();
        port.Faux.SetResponses(Reply("ok"));
        loop.State.SetPartial(Say("上一个 run 的半截"));
        loop.State.BeginTurn();

        await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        Assert.Null(loop.State.Partial);
        Assert.Equal(1, loop.State.Status.TurnIndex);   // 清零后第一轮 TurnStart +1（§4.4 #4 / T6）
    }

    /// <summary>P5.8：<c>context_edit</c> 已参与投影（编辑表），不再进 <c>SkippedKinds</c>，loop 也不再为它落一条"投影跳过"诊断（spec §4.3）。</summary>
    [Fact]
    public async Task ContextEdit_projection_no_longer_reports_a_skip_diagnostic()
    {
        var (loop, port, _, facts) = TestLoop.Create();
        port.Faux.SetResponses(Reply("ok"));
        await facts.AppendAsync(
            new CompactionEntry { FirstKeptEntryId = "x", Summary = "压缩过的历史", TokensBefore = 10 },
            CancellationToken.None);
        await facts.AppendAsync(
            new ContextEditEntry { TargetId = "a1", Replacement = null },
            CancellationToken.None);

        await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        Assert.DoesNotContain(facts.Diagnostics, d => d.Message.Contains("ContextEdit"));
    }

    // —— Task 6：事件与状态接线（spec §4.6）——

    /// <summary>T5：一次单轮 run 的十步有序子集，且 <c>Seq</c> 严格递增（spec §9.1 T5）。</summary>
    /// <remarks>不钉"恰好 10 条"：中间还会插 <c>Thinking→Streaming</c> / <c>Streaming→Thinking</c> 两条 <c>PhaseChanged</c>，
    /// 那两条由 <see cref="Phase_walks_idle_thinking_streaming_thinking_idle"/> 单独钉。</remarks>
    [Fact]
    public async Task Run_emits_the_ten_events_in_this_order()
    {
        var (loop, port, events, facts) = TestLoop.Create();
        port.Faux.SetResponses(Reply("faux reply"));
        var got = new List<AgentSessionEvent>();
        using var _ = events.Subscribe(got.Add, kinds: null);
        var trigger = new UserTrigger("hi");

        var result = await loop.RunAsync(trigger, CancellationToken.None);
        events.Drain();

        var entries = MessageEntries(facts);
        Assert.Equal(2, entries.Length);
        var userId = entries[0].Id;
        var assistantId = entries[1].Id;

        AssertOrderedSubset(
            got,
            ("RunStarted", e => e.Kind == AgentSessionEventKind.RunStarted),
            ("PhaseChanged(Idle→Thinking)", e => IsPhase(e, AgentPhase.Idle, AgentPhase.Thinking)),
            ("TurnStarted", e => e.Kind == AgentSessionEventKind.TurnStarted),
            ("MessageEnded(user)", e => IsMessageEnded(e, MessageRole.User)),
            ("EntryAppended(user)", e => IsEntryAppended(e, userId)),
            ("MessageEnded(assistant)", e => IsMessageEnded(e, MessageRole.Assistant)),
            ("EntryAppended(assistant)", e => IsEntryAppended(e, assistantId)),
            ("TurnEnded", e => e.Kind == AgentSessionEventKind.TurnEnded),
            ("RunEnded", e => e.Kind == AgentSessionEventKind.RunEnded),
            ("PhaseChanged(→Idle)", e => e.Kind == AgentSessionEventKind.PhaseChanged
                && e.Payload is PhaseChangedPayload p && p.To == AgentPhase.Idle));

        // Seq 严格递增（21 §五：订阅者靠空洞检测丢事件）
        for (var i = 1; i < got.Count; i++)
        {
            Assert.True(got[i].Seq > got[i - 1].Seq, $"Seq 不是严格递增：第 {i} 条 = {got[i].Seq}");
        }

        // 载荷的三个形状：RunStarted 带触发源与 Direct 槽；TurnStarted 带 ModelRef 而不是 Model 对象；RunEnded 是 RunResult。
        var started = Assert.IsType<RunStartedPayload>(got.First(e => e.Kind == AgentSessionEventKind.RunStarted).Payload);
        Assert.Same(trigger, started.Trigger);
        Assert.Equal(QueueSlot.Direct, started.Slot);

        var turnStarted = Assert.IsType<TurnStartedPayload>(
            got.First(e => e.Kind == AgentSessionEventKind.TurnStarted).Payload);
        Assert.Equal(1, turnStarted.TurnIndex);
        Assert.Equal(new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId), turnStarted.Model);

        var runEnded = Assert.IsType<RunResult>(got.First(e => e.Kind == AgentSessionEventKind.RunEnded).Payload);
        Assert.Same(result, runEnded);
        Assert.Equal(RunStatus.Completed, runEnded.Status);
    }

    /// <summary>T7：四条边各一次（<c>Idle→Thinking→Streaming→Thinking→Idle</c>）；慢流保证 <c>Streaming</c> 真的到过。</summary>
    [Fact]
    public async Task Phase_walks_idle_thinking_streaming_thinking_idle()
    {
        var (loop, port, events, _) = TestLoop.Create(models: SlowPort());
        port.Faux.SetResponses(Reply(new string('x', 20)));
        var got = new List<AgentSessionEvent>();
        using var _ = events.Subscribe(got.Add, kinds: null);

        await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        events.Drain();

        var walk = got
            .Where(e => e.Kind == AgentSessionEventKind.PhaseChanged)
            .Select(e => Assert.IsType<PhaseChangedPayload>(e.Payload))
            .Select(p => (p.From, p.To))
            .ToArray();

        Assert.Equal(
            new[]
            {
                (AgentPhase.Idle, AgentPhase.Thinking),
                (AgentPhase.Thinking, AgentPhase.Streaming),
                (AgentPhase.Streaming, AgentPhase.Thinking),
                (AgentPhase.Thinking, AgentPhase.Idle),
            },
            walk);
        Assert.Equal(AgentPhase.Idle, loop.State.Status.Phase);
    }

    /// <summary>T23：慢流中 <c>Partial</c> 看得见，run 之后它归 null（定稿走 <c>Messages</c>）。</summary>
    [Fact]
    public async Task Partial_is_visible_during_streaming_and_null_after()
    {
        var (loop, port, _, _) = TestLoop.Create(models: SlowPort());
        port.Faux.SetResponses(Reply(new string('a', 60)));

        var runTask = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        // 轮询到第一段非空文本（TextStart 那个空 partial 不算）：慢流每块之间有真实延迟，轮询能稳稳抓到。
        AssistantMessage? seen = null;
        while (!runTask.IsCompleted && seen is null)
        {
            if (loop.State.Partial is AssistantMessage current
                && current.Content.OfType<TextContent>().Any(t => t.Text.Length > 0))
            {
                seen = current;
                break;
            }

            await Task.Delay(5);
        }

        var result = await runTask;

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.NotNull(seen);
        Assert.Null(loop.State.Partial);
    }

    /// <summary>T：<c>MessageEndedPayload.MessageId</c> 必须是落盘那条的 <c>Id</c>，角色对；<c>MessageEnded</c> 早于 <c>EntryAppended</c>。</summary>
    [Fact]
    public async Task MessageEnded_carries_the_entry_id_and_role()
    {
        var (loop, port, events, facts) = TestLoop.Create();
        port.Faux.SetResponses(Reply("faux reply"));
        var got = new List<AgentSessionEvent>();
        using var _ = events.Subscribe(got.Add, kinds: null);

        await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        events.Drain();

        var entries = MessageEntries(facts);
        Assert.Equal(2, entries.Length);

        var ended = got
            .Where(e => e.Kind == AgentSessionEventKind.MessageEnded)
            .Select(e => Assert.IsType<MessageEndedPayload>(e.Payload))
            .ToArray();
        Assert.Equal(2, ended.Length);
        Assert.Equal(entries[0].Id, ended[0].MessageId);
        Assert.Equal(MessageRole.User, ended[0].Role);
        Assert.False(ended[0].HasToolCalls);
        Assert.Equal(entries[1].Id, ended[1].MessageId);
        Assert.Equal(MessageRole.Assistant, ended[1].Role);
        Assert.False(ended[1].HasToolCalls);

        var appended = got
            .Where(e => e.Kind == AgentSessionEventKind.EntryAppended)
            .Select(e => Assert.IsType<EntrySummary>(e.Payload))
            .ToArray();
        Assert.Equal(2, appended.Length);
        Assert.Equal(entries[0].Id, appended[0].EntryId);
        Assert.Equal(entries[1].Id, appended[1].EntryId);
        Assert.All(appended, s => Assert.Equal(EntryKind.Message, s.Kind));
        Assert.Equal(entries[0].TimestampUtcTicks, appended[0].TimestampUtcTicks);
        Assert.Equal(entries[1].TimestampUtcTicks, appended[1].TimestampUtcTicks);

        // 同一轮消息的 MessageEnded 必须严格早于 EntryAppended（两者都在落盘之后，但 Seq 有先后）
        var endedSeqs = got.Where(e => e.Kind == AgentSessionEventKind.MessageEnded).Select(e => e.Seq).ToArray();
        var appendedSeqs = got.Where(e => e.Kind == AgentSessionEventKind.EntryAppended).Select(e => e.Seq).ToArray();
        Assert.True(endedSeqs[0] < appendedSeqs[0]);
        Assert.True(endedSeqs[1] < appendedSeqs[1]);
    }

    /// <summary>T：两轮 Faux → <c>RunEnded</c> 里的 <c>Usage</c> 是两轮 <c>TurnEnded</c> 用量之和。</summary>
    /// <remarks>用一条带 <c>toolCall</c> 的响应把 Core 的循环推进到第二轮：没有注册工具 → 工具结果是一条错误，
    /// <c>Terminate=false</c> → <c>hasMoreToolCalls</c> 为 true → 第二个 <c>TurnStart</c>。</remarks>
    [Fact]
    public async Task RunEnded_carries_the_aggregated_usage()
    {
        var (loop, port, events, _) = TestLoop.Create();
        port.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("missing_tool", new JsonObject()))),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });
        var got = new List<AgentSessionEvent>();
        using var _ = events.Subscribe(got.Add, kinds: null);

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        events.Drain();

        var started = got
            .Where(e => e.Kind == AgentSessionEventKind.TurnStarted)
            .Select(e => Assert.IsType<TurnStartedPayload>(e.Payload))
            .ToArray();
        Assert.Equal(new[] { 1, 2 }, started.Select(s => s.TurnIndex));

        var turns = got
            .Where(e => e.Kind == AgentSessionEventKind.TurnEnded)
            .Select(e => Assert.IsType<TurnEndedPayload>(e.Payload))
            .ToArray();
        Assert.Equal(2, turns.Length);
        Assert.True(turns[0].Usage.TotalTokens > 0);
        Assert.True(turns[1].Usage.TotalTokens > 0);
        Assert.Equal("stop", turns[0].StopReason);      // ToWire 的公开扩展
        Assert.Equal("stop", turns[1].StopReason);

        var ended = Assert.IsType<RunResult>(got.Single(e => e.Kind == AgentSessionEventKind.RunEnded).Payload);
        Assert.Same(result, ended);
        Assert.Equal(RunStatus.Completed, ended.Status);
        Assert.Equal(turns[0].Usage.Input + turns[1].Usage.Input, ended.Usage.Input);
        Assert.Equal(turns[0].Usage.Output + turns[1].Usage.Output, ended.Usage.Output);
        Assert.Equal(turns[0].Usage.TotalTokens + turns[1].Usage.TotalTokens, ended.Usage.TotalTokens);
        Assert.Equal(ended.Usage, result.Usage);

        // HasToolCalls 只对 assistant 为 true，且看的是 Content 里有没有 ToolCall。
        var assistantEnds = got
            .Where(e => e.Kind == AgentSessionEventKind.MessageEnded)
            .Select(e => Assert.IsType<MessageEndedPayload>(e.Payload))
            .Where(p => p.Role == MessageRole.Assistant)
            .ToArray();
        Assert.Equal(2, assistantEnds.Length);
        Assert.True(assistantEnds[0].HasToolCalls);
        Assert.False(assistantEnds[1].HasToolCalls);
    }

    /// <summary>T26：塞满事件队列后 <c>Status.DroppedEventCount</c> 非 0（dispatch 的丢弃计数接进 Status）。</summary>
    [Fact]
    public async Task DroppedEventCount_reaches_Status()
    {
        var faux = new FauxModelPort();
        faux.Faux.SetResponses(Reply("ok"));
        var events = new EventDispatcher("k", capacity: 4);   // 一次 run 发的事件远超 4 条 → 必然丢弃
        var loop = CreateLoop(events, faux);

        await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        Assert.True(events.DroppedCount > 0);
        Assert.True(loop.State.Status.DroppedEventCount > 0);
        Assert.Equal((int)events.DroppedCount, loop.State.Status.DroppedEventCount);
    }

    /// <summary>T28：<c>AppendAsync</c> 必抛（store 坏了）→ <c>Status=Failed</c> + <c>LastError</c> 非空 + <b>不向调用方抛</b>（§4.6）。</summary>
    [Fact]
    public async Task Append_failure_returns_Failed_without_throwing()
    {
        var (loop, port, _, _) = TestLoop.Create(store: new ThrowingSessionStore());
        port.Faux.SetResponses(Reply("never"));

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.False(string.IsNullOrEmpty(loop.State.Status.LastError));
        Assert.Contains("disk full", loop.State.Status.LastError);
        Assert.Equal(AgentPhase.Idle, loop.State.Status.Phase);   // 失败也走完收尾，不把 Phase 留在 Thinking
    }

    /// <summary>Fix round 1：<c>SystemMessage</c> 只发 <c>EntryAppended</c>（文件里确实多了一条），不发 <c>MessageEnded</c>——
    /// <c>MessageRole</c> 没有 System 档，不编造映射；但那条 system 消息仍经 <c>AppendMessage</c> 留在 <c>Messages</c> 里。</summary>
    [Fact]
    public async Task System_message_entry_gets_EntryAppended_without_MessageEnded()
    {
        var (loop, port, events, facts) = TestLoop.Create();
        port.Faux.SetResponses(Reply("ok"));
        var injected = new SystemMessage { Content = MessageContent.From("世界状态注入"), Timestamp = 1 };
        var trigger = new SystemTrigger(new Message[] { injected }, "过月");
        var got = new List<AgentSessionEvent>();
        using var _ = events.Subscribe(got.Add, kinds: null);

        var result = await loop.RunAsync(trigger, CancellationToken.None);
        events.Drain();

        Assert.Equal(RunStatus.Completed, result.Status);

        // 落盘的那条 system MessageEntry
        var systemEntry = Assert.IsType<MessageEntry>(
            Assert.Single(MessageEntries(facts), e => e.Message is SystemMessage));

        // 有一条 EntryAppended 引用它
        var appended = got
            .Where(e => e.Kind == AgentSessionEventKind.EntryAppended)
            .Select(e => Assert.IsType<EntrySummary>(e.Payload))
            .ToArray();
        Assert.Contains(appended, s => s.EntryId == systemEntry.Id && s.Kind == EntryKind.Message);

        // 没有属于它的 MessageEnded；全流只有 assistant 那一条 MessageEnded
        Assert.DoesNotContain(got, e => e.Kind == AgentSessionEventKind.MessageEnded
            && e.Payload is MessageEndedPayload p && p.MessageId == systemEntry.Id);
        var ended = got
            .Where(e => e.Kind == AgentSessionEventKind.MessageEnded)
            .Select(e => Assert.IsType<MessageEndedPayload>(e.Payload))
            .ToArray();
        Assert.Equal(new[] { MessageRole.Assistant }, ended.Select(p => p.Role));

        // 那条 system 消息仍在 Messages 里（定稿走 AppendMessage，发不发事件是另一回事）
        Assert.Contains(loop.State.Messages.OfType<SystemMessage>(), m =>
            m.Content is MessageContent.Text text && text.Value == "世界状态注入");
    }

    /// <summary>Fix round 1：assistant 落盘抛错时 <c>MessageEnd</c> 的 ④ 走不到——收尾必须把 <c>Partial</c> 清掉，
    /// 且失败的那条 assistant 既没有 <c>MessageEnded</c> 也没有 <c>EntryAppended</c>（事件在落盘之后才发）。</summary>
    /// <remarks>store 的调用序：第 1 次 header、第 2 次 user 条目（都成功）、第 3 次 R17 snapshot 条目（成功）、
    /// 第 4 次 assistant 条目（抛）——R17（Task 6）起 PrepareRequest 在 user 与 assistant 之间多写一条 custom entry。</remarks>
    [Fact]
    public async Task Append_failure_clears_the_partial()
    {
        var (loop, port, events, facts) = TestLoop.Create(store: new FailOnNthAppendStore(failOnCall: 4));
        port.Faux.SetResponses(Reply("assistant text"));
        var got = new List<AgentSessionEvent>();
        using var _ = events.Subscribe(got.Add, kinds: null);

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        events.Drain();

        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.False(string.IsNullOrEmpty(loop.State.Status.LastError));
        Assert.Equal(AgentPhase.Idle, loop.State.Status.Phase);
        Assert.Null(loop.State.Partial);                       // 正常路径在 MessageEnd ④ 清；失败路径靠 ⑧ 兜底

        // 只有 user 那条落了盘（assistant 的 AppendAsync 抛了，不进索引）
        var userEntry = Assert.IsType<MessageEntry>(Assert.Single(MessageEntries(facts)));
        Assert.Equal("user", userEntry.Message.Role);

        var ended = got
            .Where(e => e.Kind == AgentSessionEventKind.MessageEnded)
            .Select(e => Assert.IsType<MessageEndedPayload>(e.Payload))
            .ToArray();
        var appended = got
            .Where(e => e.Kind == AgentSessionEventKind.EntryAppended)
            .Select(e => Assert.IsType<EntrySummary>(e.Payload))
            .ToArray();
        Assert.Equal(MessageRole.User, Assert.Single(ended).Role);
        Assert.Equal(userEntry.Id, ended[0].MessageId);
        Assert.Equal(userEntry.Id, Assert.Single(appended).EntryId);
    }

    // —— Task 7：AbortAsync / WaitForIdleAsync / ct / BeginClosing / QuiesceAsync（spec §4.7 / §4.8 / §4.11）——

    /// <summary>T15：慢流跑到一半被 abort → <c>RunResult.Status=Aborted</c>、<c>AbortResult.StoppedRun=true</c>、<c>WaitedMs&gt;=0</c>（§4.7 四步）。</summary>
    [Fact]
    public async Task Abort_stops_the_run_and_reports_it()
    {
        var (loop, port, _, _) = TestLoop.Create(models: SlowPort());
        port.Faux.SetResponses(Reply(new string('x', 200)));   // 200 字 @100 字/秒：给 abort 留足 2 秒窗口

        var runTask = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        await WaitUntil(() => loop.State.Status.Phase != AgentPhase.Idle);

        var abort = await loop.AbortAsync();

        Assert.True(abort.StoppedRun);
        Assert.False(abort.StoppedCompaction);
        Assert.False(abort.StoppedRetry);
        Assert.Equal(0, abort.WaitedWriteCount);
        Assert.True(abort.WaitedMs >= 0, $"WaitedMs = {abort.WaitedMs}");
        Assert.Null(abort.QuarantineId);

        var result = await runTask;
        Assert.Equal(RunStatus.Aborted, result.Status);
        Assert.Equal(AgentPhase.Idle, loop.State.Status.Phase);

        // 收口之后再 abort：没有活跃 run → 不报停、不抛（§4.7 ①）
        var again = await loop.AbortAsync(AbortReason.Caller);
        Assert.False(again.StoppedRun);
    }

    /// <summary>T16：abort 停在边界（下一次 provider 取消检查）——定稿的 assistant 是 <c>Aborted</c> 终态、照常落盘（§4.6 / §7.10）。</summary>
    [Fact]
    public async Task Abort_keeps_the_finalized_assistant_message()
    {
        var (loop, port, _, facts) = TestLoop.Create(models: SlowPort());
        port.Faux.SetResponses(Reply(new string('y', 200)));

        var runTask = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        await WaitUntil(() => loop.State.Status.Phase != AgentPhase.Idle);

        await loop.AbortAsync();
        var result = await runTask;

        Assert.Equal(RunStatus.Aborted, result.Status);

        var entries = MessageEntries(facts);
        Assert.Equal(2, entries.Length);
        Assert.Equal("user", entries[0].Message.Role);
        var assistant = Assert.IsType<AssistantMessage>(entries[1].Message);
        Assert.Equal(StopReason.Aborted, assistant.StopReason);

        // 内存里的 COW 快照同样有这条 Aborted 终态
        Assert.Contains(loop.State.Messages.OfType<AssistantMessage>(), m => m.StopReason == StopReason.Aborted);
        Assert.Equal(AgentPhase.Idle, loop.State.Status.Phase);
    }

    /// <summary>T15 另一半：没有活跃 run 时 <c>AbortAsync</c> 立即返回 <c>StoppedRun=false</c>、不抛（§4.7 ①）。</summary>
    [Fact]
    public async Task Abort_when_idle_reports_not_stopped()
    {
        var (loop, port, _, _) = TestLoop.Create();
        port.Faux.SetResponses(Reply("ok"));

        var abort = await loop.AbortAsync();

        Assert.False(abort.StoppedRun);
        Assert.False(abort.StoppedCompaction);
        Assert.False(abort.StoppedRetry);
        Assert.Equal(0, abort.WaitedWriteCount);
        Assert.True(abort.WaitedMs >= 0);
        Assert.Null(abort.QuarantineId);

        // 跑完一轮之后再 abort 也是"没有活跃 run"
        await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        Assert.False((await loop.AbortAsync(AbortReason.SessionClosing)).StoppedRun);
    }

    /// <summary>T：abort 打在“run 在飞”与“run 收尾那一瞬”（快照到活跃 run 后、<c>Cancel()</c> 前 CTS 已被 Dispose）——全部不抛。</summary>
    /// <remarks>
    /// <para><b>受控 Faux（TaskCompletionSource）</b>：默认 Faux 在 <c>TokensPerSecond = 0</c> 时整条 run 同步跑完，
    /// <c>RunAsync</c> 返回时 <c>_activeRun</c> 已是 <c>null</c>——那 10 次 <c>AbortAsync</c> 只会走①的早退。
    /// 这里让响应工厂停在 <c>release</c> 上：run 真正悬在 provider 回合里，<c>_activeRun</c> 非 null。</para>
    /// <para>① 先在“确实在飞”时打一发：同步段会 <c>Cancel()</c> 活着的 CTS，然后停在“等一次收口”上（断言 <c>IsCompleted == false</c>、
    /// 结果 <c>StoppedRun == true</c>、终态 <c>Aborted</c>——没有这次取消，受控工厂返回后应是 Completed）。</para>
    /// <para>② 放行收尾的同一瞬间再并发打 10 发（<see cref="Task.Run(Func{Task})"/>），与 run 的收尾
    /// （清 <c>_activeRun</c> → Dispose CTS → 完成收口）抢时间；任何逃逸的 <see cref="ObjectDisposedException"/> 都会在 <c>WhenAll</c> 炸。
    /// 重复 20 轮加宽覆盖。<b>已知局限</b>：快照与 <c>Cancel()</c> 相邻两条语句之间无法从外部稳定插入停顿，
    /// 不保证这 10 发必然命中“CTS 已 Dispose”分支（见报告 Fix round 1）。</para>
    /// </remarks>
    [Fact]
    public async Task Abort_at_the_instant_the_run_ends_does_not_throw()
    {
        var (loop, port, _, _) = TestLoop.Create();

        for (var round = 0; round < 20; round++)
        {
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            port.Faux.SetResponses(new FauxResponseStep[]
            {
                new FauxResponseStep.Factory(async (_, _, _, _) =>
                {
                    entered.TrySetResult(true);
                    await release.Task.ConfigureAwait(false);   // 受控：run 停在 provider 回合里，由测试决定何时收尾
                    return Faux.AssistantMessage("about to end");
                }),
            });

            var runTask = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
            await entered.Task;   // run 真的在飞（_activeRun 非 null）

            // ① 在飞时的一发：同步段 Cancel 活着的 CTS，然后等 Completion（尚未完成）。
            var inFlight = loop.AbortAsync();
            Assert.False(inFlight.IsCompleted);

            // ② 放行收尾，同时并发 10 发去打“收尾那一瞬”。
            release.TrySetResult(true);
            var racing = new Task<AbortResult>[10];
            for (var i = 0; i < racing.Length; i++)
                racing[i] = Task.Run<AbortResult>(() => loop.AbortAsync());

            var all = new Task<AbortResult>[racing.Length + 1];
            all[0] = inFlight;
            Array.Copy(racing, 0, all, 1, racing.Length);

            // 任何 ObjectDisposedException（或别的异常）逃出来都会在 WhenAll 这里炸
            var results = await Task.WhenAll(all);

            Assert.True(results[0].StoppedRun, "在飞的那一发必须快照到活跃 run");
            Assert.All(results, r =>
            {
                Assert.NotNull(r);
                Assert.False(r.StoppedCompaction);
                Assert.False(r.StoppedRetry);
                Assert.Equal(0, r.WaitedWriteCount);
                Assert.True(r.WaitedMs >= 0, $"WaitedMs = {r.WaitedMs}");
                Assert.Null(r.QuarantineId);
            });

            var result = await runTask;
            // 在飞时已经 Cancel 过 CTS：run 停在边界上（Aborted 终态），而不是受控工厂本来会给出的 Completed
            Assert.Equal(RunStatus.Aborted, result.Status);
            Assert.Equal(AgentPhase.Idle, loop.State.Status.Phase);
        }
    }

    /// <summary>T17：run 中 <c>WaitForIdleAsync</c> 等到 run 结束才返回；已空闲时立即返回（&lt; 1s）（§4.8）。</summary>
    [Fact]
    public async Task WaitForIdle_returns_after_the_run()
    {
        var (loop, port, _, _) = TestLoop.Create(models: SlowPort());
        port.Faux.SetResponses(Reply(new string('a', 30)));   // 约 300ms

        var runTask = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        var duringRun = loop.WaitForIdleAsync(CancellationToken.None);

        Assert.False(duringRun.IsCompleted);   // 还在跑：不许提前返回

        var finished = await Task.WhenAny(duringRun, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(duringRun, finished);      // run 结束后被叫醒
        await duringRun;

        Assert.Equal(RunStatus.Completed, (await runTask).Status);
        Assert.True(loop.State.Status.IsIdle);

        // 已经空闲：立即返回（< 1s）
        var sw = Stopwatch.StartNew();
        await loop.WaitForIdleAsync(CancellationToken.None);
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"WaitForIdle 花了 {sw.ElapsedMilliseconds}ms");
    }

    /// <summary>T17：已取消的 ct 让 <c>WaitForIdleAsync</c> 抛 OCE（不是挂住），且 run 继续；等待中途取消同理（§4.11）。</summary>
    [Fact]
    public async Task WaitForIdle_throws_when_ct_is_already_cancelled()
    {
        var (loop, port, _, _) = TestLoop.Create(models: SlowPort());
        port.Faux.SetResponses(Reply(new string('b', 80)));   // 约 800ms

        var runTask = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        using var already = new CancellationTokenSource();
        already.Cancel();

        var waitTask = loop.WaitForIdleAsync(already.Token);
        var finished = await Task.WhenAny(waitTask, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.Same(waitTask, finished);                      // 即时抛（不挂住）
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitTask);

        // 等到一半取消，同样只取消等待
        using var midway = new CancellationTokenSource();
        var midwayWait = loop.WaitForIdleAsync(midway.Token);
        Assert.False(midwayWait.IsCompleted);
        midway.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => midwayWait);

        Assert.False(runTask.IsCompleted);                    // 两次取消都没动到 run
        Assert.Equal(RunStatus.Completed, (await runTask).Status);
    }

    /// <summary>T18：<c>RunAsync(ct)</c> 的 ct 只取消等待——task 抛 OCE，run 继续跑完、entry 齐全（§4.11 / 23 附八）。</summary>
    [Fact]
    public async Task Run_ct_cancels_only_the_wait()
    {
        var (loop, port, _, facts) = TestLoop.Create(models: SlowPort());
        port.Faux.SetResponses(Reply(new string('c', 60)));   // 约 600ms

        using var cts = new CancellationTokenSource();
        var runTask = loop.RunAsync(new UserTrigger("hi"), cts.Token);

        await WaitUntil(() => loop.State.Status.Phase == AgentPhase.Streaming);
        cts.Cancel();

        var finished = await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.Same(runTask, finished);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);

        // 等待被取消了，run 仍在后台收尾：等它空闲后 entry 两条都在
        var idle = loop.WaitForIdleAsync(CancellationToken.None);
        Assert.Same(idle, await Task.WhenAny(idle, Task.Delay(TimeSpan.FromSeconds(5))));
        await idle;

        var entries = MessageEntries(facts);
        Assert.Equal(2, entries.Length);
        Assert.Equal("user", entries[0].Message.Role);
        Assert.Equal("assistant", entries[1].Message.Role);
        Assert.Equal(AgentPhase.Idle, loop.State.Status.Phase);
        Assert.Contains(loop.State.Messages.OfType<AssistantMessage>(), m => m.StopReason == StopReason.Stop);
    }

    /// <summary>T20：run 进行中再调 <c>RunAsync</c> → 排队（等单 runner 锁）：run2 已发出但还没开始，run1 结束后才开始（§4.11 重入）。</summary>
    /// <remarks>
    /// <para><b>受控 Faux（TaskCompletionSource）</b>：默认 Faux 在 <c>TokensPerSecond = 0</c> 时 run 同步跑完——
    /// 第一个 <c>RunAsync</c> 返回前就结束了，第二个根本进不到“等门”，这条测试会空转（删掉 <c>_gate</c> 也绿）。
    /// 这里让 run1 的响应工厂停在 <c>releaseFirst</c> 上：run1 占着门在飞，此时发 run2。</para>
    /// <para>中段断言：run2 的 task 未完成、事件流里只有 run1 的一条 <c>RunStarted</c>、还没有任何 <c>RunEnded</c>
    /// —— 没有门（或 <c>RunAsync</c> 不排队）时 run2 会在 <c>RunAsync</c> 调用内同步开跑，这里立刻红。</para>
    /// <para>放行 run1 后：两个都完成，且 <c>Seq</c> 上第二个 <c>RunStarted</c> 晚于第一个 <c>RunEnded</c>。</para>
    /// </remarks>
    [Fact]
    public async Task Second_Run_queues_behind_the_first()
    {
        var (loop, port, events, _) = TestLoop.Create();
        var enteredFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        port.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Factory(async (_, _, _, _) =>
            {
                enteredFirst.TrySetResult(true);
                await releaseFirst.Task.ConfigureAwait(false);   // run1 停在 provider 回合里（门还被它占着）
                return Faux.AssistantMessage("first");
            }),
            Reply("second")[0],
        });
        var got = new List<AgentSessionEvent>();
        using var _ = events.Subscribe(got.Add, kinds: null);

        var first = loop.RunAsync(new UserTrigger("one"), CancellationToken.None);
        await enteredFirst.Task;   // run1 确实在飞

        var second = loop.RunAsync(new UserTrigger("two"), CancellationToken.None);
        await Task.Delay(50);      // 给第二个 run 的续体一个抢门的机会（没有门的话它早就在调用内跑完了）
        events.Drain();
        var beforeRelease = got.ToArray();

        // run2 已经发出，但还没开始：没有第二条 RunStarted、没有 RunEnded，两个 task 都未完成
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        Assert.Equal(1, beforeRelease.Count(e => e.Kind == AgentSessionEventKind.RunStarted));
        Assert.DoesNotContain(beforeRelease, e => e.Kind == AgentSessionEventKind.RunEnded);

        releaseFirst.TrySetResult(true);   // 放行 run1

        var results = await Task.WhenAll(first, second);
        events.Drain();

        Assert.Equal(RunStatus.Completed, results[0].Status);
        Assert.Equal(RunStatus.Completed, results[1].Status);
        Assert.Equal("first", results[0].FinalText);
        Assert.Equal("second", results[1].FinalText);

        var lifecycle = got
            .Where(e => e.Kind == AgentSessionEventKind.RunStarted || e.Kind == AgentSessionEventKind.RunEnded)
            .Select(e => (e.Kind, e.Seq))
            .ToArray();
        Assert.Equal(
            new[]
            {
                AgentSessionEventKind.RunStarted, AgentSessionEventKind.RunEnded,
                AgentSessionEventKind.RunStarted, AgentSessionEventKind.RunEnded,
            },
            lifecycle.Select(e => e.Kind));
        Assert.True(lifecycle[2].Seq > lifecycle[1].Seq, "第二个 RunStarted 必须晚于第一个 RunEnded");
    }

    /// <summary>T：<c>WaitForIdleAsync</c> 查全五项——只有队列积压（没有 run）时 <c>IsIdle</c> 为 false，不许返回（spec §4.8）。</summary>
    [Fact]
    public async Task WaitForIdle_does_not_return_while_a_queued_message_is_pending()
    {
        var (loop, port, _, _) = TestLoop.Create();
        var policy = new QueuePolicy();
        loop.State.SetQueueState(policy, 1);   // Phase 是 Idle，但排了一句没消费 → IsIdle = false

        var waitTask = loop.WaitForIdleAsync(CancellationToken.None);
        var early = await Task.WhenAny(waitTask, Task.Delay(100));
        Assert.NotSame(waitTask, early);       // 不许因为"没有 run"就返回

        // 队列清空后下一次 run 收尾会叫醒等待者 → 复查五项 → 真的空闲 → 返回
        loop.State.SetQueueState(policy, 0);
        port.Faux.SetResponses(Reply("ok"));
        await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        var finished = await Task.WhenAny(waitTask, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.Same(waitTask, finished);
        await waitTask;
        Assert.True(loop.State.Status.IsIdle);
    }

    /// <summary>§4.11 关闭：<c>BeginClosing</c> 之后 <c>RunAsync</c> 抛 <c>InvalidOperationException</c>、队列拒收（<c>Rejected</c>）。</summary>
    [Fact]
    public async Task BeginClosing_rejects_new_runs_and_enqueues()
    {
        var (loop, port, _, _) = TestLoop.Create();
        port.Faux.SetResponses(Reply("never"));

        loop.BeginClosing();
        loop.BeginClosing();   // 幂等

        Assert.False(loop.Queue.Accepting);
        Assert.Equal(EnqueueDisposition.Rejected, loop.Queue.Enqueue(new UserTrigger("late"), QueueSlot.Steer));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => loop.RunAsync(new UserTrigger("hi"), CancellationToken.None));
        Assert.Equal(0, port.Faux.State.CallCount);   // ① 就拒了，没到模型请求
    }

    /// <summary>R3：<c>QuiesceAsync</c> = ① 标 closing → ② abort 当前 run → ②′ 等门排空（带超时）；不拆件、超时不抛。</summary>
    [Fact]
    public async Task Quiesce_closes_aborts_and_releases_the_gate()
    {
        var (loop, port, _, _) = TestLoop.Create(models: SlowPort());
        port.Faux.SetResponses(Reply(new string('q', 200)));

        var runTask = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        await WaitUntil(() => loop.State.Status.Phase != AgentPhase.Idle);

        var sw = Stopwatch.StartNew();
        var quiesce = loop.QuiesceAsync();
        var finished = await Task.WhenAny(quiesce, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.Same(quiesce, finished);   // 门真的排空了（不是等到 5 秒超时）
        await quiesce;
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Quiesce 花了 {sw.ElapsedMilliseconds}ms");
        Assert.False(loop.Queue.Accepting);   // ① closing
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => loop.RunAsync(new UserTrigger("late"), CancellationToken.None));
        Assert.Equal(RunStatus.Aborted, (await runTask).Status);   // ② abort
    }

    // —— Task 8：队列消费与 PendingAtEnd（spec §4.3 / §4.6.1）——

    /// <summary>T12：run 中入队的 steer 在<b>下一轮</b>进上下文（当前轮看不到它）；出队时 <c>ToMessages</c> 只调一次（D-275）。</summary>
    [Fact]
    public async Task Steer_enqueued_during_a_run_is_consumed_in_the_next_turn()
    {
        var (loop, port, _, facts) = TestLoop.Create();
        var firstTurnUsers = Array.Empty<string>();
        var secondTurnUsers = Array.Empty<string>();
        var steer = new CountingTextTrigger("转向");
        port.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Factory((context, _, _, _) =>
            {
                firstTurnUsers = UserTexts(context);
                loop.Enqueue(steer, QueueSlot.Steer);
                return Task.FromResult(Faux.AssistantMessage("first"));
            }),
            new FauxResponseStep.Factory((context, _, _, _) =>
            {
                secondTurnUsers = UserTexts(context);
                return Task.FromResult(Faux.AssistantMessage("second"));
            }),
        });

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("second", result.FinalText);
        Assert.Equal(new[] { "hi" }, firstTurnUsers);             // 当前轮没有它
        Assert.Equal(new[] { "hi", "转向" }, secondTurnUsers);   // 下一轮才看到它
        Assert.Equal(1, steer.Calls);                             // D-275：出队时恰好一次
        Assert.Equal(
            new[] { "user", "assistant", "user", "assistant" },
            MessageEntries(facts).Select(e => e.Message.Role));
        Assert.Equal(0, loop.Queue.Count);
    }

    /// <summary>T13：followUp 只在 run 本来要停时被消费——<c>MessageEnded(followUp)</c> 在第一轮 <c>TurnEnded</c> 之后（23 附五）。</summary>
    [Fact]
    public async Task FollowUp_is_consumed_only_when_the_run_would_otherwise_stop()
    {
        var (loop, port, events, facts) = TestLoop.Create();
        var secondTurnUsers = Array.Empty<string>();
        port.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Factory((_, _, _, _) =>
            {
                loop.Enqueue(new UserTrigger("等会儿再说"), QueueSlot.FollowUp);
                return Task.FromResult(Faux.AssistantMessage("first"));
            }),
            new FauxResponseStep.Factory((context, _, _, _) =>
            {
                secondTurnUsers = UserTexts(context);
                return Task.FromResult(Faux.AssistantMessage("second"));
            }),
        });
        var got = new List<AgentSessionEvent>();
        using var _ = events.Subscribe(got.Add, kinds: null);

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        events.Drain();

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("second", result.FinalText);
        Assert.Equal(new[] { "hi", "等会儿再说" }, secondTurnUsers);

        var entries = MessageEntries(facts);
        Assert.Equal(new[] { "user", "assistant", "user", "assistant" }, entries.Select(e => e.Message.Role));
        var followUpEntry = entries[2];
        Assert.Equal("等会儿再说", TextOf(followUpEntry.Message));

        var turns = got.Where(e => e.Kind == AgentSessionEventKind.TurnEnded).ToArray();
        Assert.Equal(2, turns.Length);
        var followUpEnded = got.Single(e => e.Kind == AgentSessionEventKind.MessageEnded
            && e.Payload is MessageEndedPayload p && p.MessageId == followUpEntry.Id);
        Assert.True(followUpEnded.Seq > turns[0].Seq,
            "followUp 必须在第一轮 TurnEnded 之后（run 本来要停时）才被消费");
        Assert.True(followUpEnded.Seq < turns[1].Seq);
    }

    /// <summary>T14：abort 后队列剩 1 条 → <c>PendingAtEnd.Count == 1</c> 且 Slot / trigger 对；剩的条目没出队（<c>ToMessages</c> 0 次）。</summary>
    [Fact]
    public async Task PendingAtEnd_reports_what_was_left()
    {
        var (loop, port, _, _) = TestLoop.Create(models: SlowPort());
        port.Faux.SetResponses(Reply(new string('x', 200)));
        var leftover = new CountingTextTrigger("留到下次");

        var runTask = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        await WaitUntil(() => loop.State.Status.Phase != AgentPhase.Idle);

        Assert.Equal(EnqueueDisposition.Queued, loop.Enqueue(leftover, QueueSlot.FollowUp));
        Assert.Equal(1, loop.State.Status.PendingMessageCount);

        await loop.AbortAsync();
        var result = await runTask;

        Assert.Equal(RunStatus.Aborted, result.Status);
        var pending = Assert.Single(result.PendingAtEnd);
        Assert.Same(leftover, pending.Trigger);
        Assert.Equal(QueueSlot.FollowUp, pending.Slot);
        Assert.True(pending.EnqueuedAtUtcTicks > 0);
        Assert.Equal(0, leftover.Calls);                          // 没出队就没调过 ToMessages
        Assert.Equal(0, loop.Queue.Count);                        // run 结束队列必须清空（23 附四）
        Assert.Equal(0, loop.State.Status.PendingMessageCount);
    }

    /// <summary>T22：<c>QueueMode.All</c> 一次取完——两条 steer 在同一轮进上下文，而不是分两轮。</summary>
    [Fact]
    public async Task All_mode_consumes_every_queued_steer_at_once()
    {
        var (loop, port, events, facts) = TestLoop.Create();
        var policy = new QueuePolicy(Steering: QueueMode.All, FollowUp: QueueMode.OneAtATime);
        loop.Queue.Policy = policy;
        loop.State.SetQueueState(policy, loop.Queue.Count);

        var secondTurnUsers = Array.Empty<string>();
        port.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Factory((_, _, _, _) =>
            {
                loop.Enqueue(new UserTrigger("甲"), QueueSlot.Steer);
                loop.Enqueue(new UserTrigger("乙"), QueueSlot.Steer);
                return Task.FromResult(Faux.AssistantMessage("first"));
            }),
            new FauxResponseStep.Factory((context, _, _, _) =>
            {
                secondTurnUsers = UserTexts(context);
                return Task.FromResult(Faux.AssistantMessage("second"));
            }),
        });
        var got = new List<AgentSessionEvent>();
        using var _ = events.Subscribe(got.Add, kinds: null);

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        events.Drain();

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("second", result.FinalText);
        Assert.Equal(new[] { "hi", "甲", "乙" }, secondTurnUsers);   // 两条同一轮进上下文
        Assert.Equal(2, got.Count(e => e.Kind == AgentSessionEventKind.TurnStarted));   // 没有分第三轮
        Assert.Equal(
            new[] { "user", "assistant", "user", "user", "assistant" },
            MessageEntries(facts).Select(e => e.Message.Role));
        Assert.Equal(0, loop.Queue.Count);
        Assert.Equal(0, loop.State.Status.PendingMessageCount);
    }

    /// <summary>spec §4.3 裁决 3：<c>InjectedTrigger</c> 产 0 条消息——空 prompt 不崩、不多开一轮，run 照常跑完。</summary>
    [Fact]
    public async Task InjectedTrigger_contributes_no_message_and_run_still_finishes()
    {
        var (loop, port, events, facts) = TestLoop.Create();
        port.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Factory((_, _, _, _) =>
            {
                // 队列里的 InjectedTrigger：出队后产 0 条消息 → 不该多开一轮
                loop.Enqueue(new InjectedTrigger("custom"), QueueSlot.Steer);
                return Task.FromResult(Faux.AssistantMessage("ok"));
            }),
        });
        var got = new List<AgentSessionEvent>();
        using var _ = events.Subscribe(got.Add, kinds: null);

        var result = await loop.RunAsync(new InjectedTrigger("direct"), CancellationToken.None);
        events.Drain();

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("ok", result.FinalText);

        var entries = MessageEntries(facts);
        Assert.Single(entries);                                   // 只有 assistant：两边都没贡献 prompt 消息
        Assert.Equal("assistant", entries[0].Message.Role);
        Assert.Equal(1, got.Count(e => e.Kind == AgentSessionEventKind.TurnStarted));   // 空批次没有多开一轮
        Assert.Equal(1, port.Faux.State.CallCount);
        Assert.Equal(0, loop.Queue.Count);                        // 出队了，不是留在队列里
        Assert.Equal(AgentPhase.Idle, loop.State.Status.Phase);
    }

    /// <summary>spec §4.4 #29：入队后 <c>PendingMessageCount</c> 立刻为 1，被 <c>Take</c> 消费后回 0，run 收尾也为 0。</summary>
    [Fact]
    public async Task PendingMessageCount_tracks_enqueue_and_take()
    {
        var (loop, port, _, _) = TestLoop.Create();
        var afterEnqueue = -1;
        var atSecondTurn = -1;
        port.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Factory((_, _, _, _) =>
            {
                loop.Enqueue(new UserTrigger("下一句"), QueueSlot.Steer);
                afterEnqueue = loop.State.Status.PendingMessageCount;
                return Task.FromResult(Faux.AssistantMessage("first"));
            }),
            new FauxResponseStep.Factory((_, _, _, _) =>
            {
                atSecondTurn = loop.State.Status.PendingMessageCount;
                return Task.FromResult(Faux.AssistantMessage("second"));
            }),
        });

        Assert.Equal(0, loop.State.Status.PendingMessageCount);

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(1, afterEnqueue);                            // 入队 → 1
        Assert.Equal(0, atSecondTurn);                            // 被 Take 消费 → 0
        Assert.Equal(0, loop.State.Status.PendingMessageCount);
        Assert.Equal(0, loop.Queue.Count);
    }

    /// <summary>spec §4.6.1 末行：<c>PendingAtEnd</c> 按 <c>EnqueuedAtUtcTicks</c> 升序（不是 Clear 的槽顺序）。</summary>
    [Fact]
    public async Task PendingAtEnd_is_sorted_by_enqueue_time()
    {
        var (loop, port, _, _) = TestLoop.Create(models: SlowPort());
        port.Faux.SetResponses(Reply(new string('x', 200)));

        var runTask = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        await WaitUntil(() => loop.State.Status.Phase != AgentPhase.Idle);

        loop.Enqueue(new UserTrigger("先到"), QueueSlot.FollowUp);
        await Task.Delay(20);
        loop.Enqueue(new UserTrigger("后到"), QueueSlot.Steer);

        await loop.AbortAsync();
        var result = await runTask;

        Assert.Equal(RunStatus.Aborted, result.Status);
        // Clear 按 steer 在前、followUp 在后返回；PendingAtEnd 必须按入队时间 → "先到" 在前
        Assert.Equal(
            new[] { "先到", "后到" },
            result.PendingAtEnd.Select(q => ((UserTrigger)q.Trigger).Text));
        Assert.Equal(new[] { QueueSlot.FollowUp, QueueSlot.Steer }, result.PendingAtEnd.Select(q => q.Slot));
    }

    // —— 终审 fix wave：队列状态刷新的并发回归（Finding B）——

    /// <summary>回归（终审 Finding B）：<c>RefreshQueueState</c> 的「读队列 → 写 <c>Status</c>」在同一把锁里，才不会被旧快照盖回去。</summary>
    /// <remarks>
    /// <para><b>打什么</b>：一个线程循环 <see cref="AgentLoop.Enqueue"/>（主线程写者），另一个线程循环调
    /// <see cref="AgentLoop.TakeQueuedMessages"/>（loop 线程出队；它是私有方法，经反射调用——这是唯一同时出队 + 刷新的路径）。
    /// 两边都结束之后，最后一次刷新读到的 <see cref="TriggerQueue.Count"/> 就是终值，<c>Status.PendingMessageCount</c> 必须与它一致；
    /// 无锁实现下旧快照可能后写回，导致队列空而 <c>PendingMessageCount</c> 非 0（<c>IsIdle</c> 永假、<c>WaitForIdleAsync</c> 永久等）。</para>
    /// <para><b>单核局限</b>：竞态窗口只有「读 <c>Queue.Count</c> → 写 <c>State</c>」两条语句，单核（或调度恰好错开）时可能一次都不命中，
    /// 所以这条在单核机器上是"可能空转的回归"；多核上靠持续争用（出队方跑 N 轮、入队方不停入队）大概率命中。</para>
    /// </remarks>
    [Fact]
    public async Task Concurrent_enqueue_and_take_leave_PendingMessageCount_in_sync_with_the_queue()
    {
        var (loop, _, _, _) = TestLoop.Create();
        var take = typeof(AgentLoop).GetMethod("TakeQueuedMessages", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // 50 轮 × 每轮出队 200 次：单轮里「旧的最后一次刷新盖掉新的」窗口很窄，拆成多轮让轮末断言有更多命中机会。
        for (var round = 0; round < 50; round++)
        {
            var stop = 0;

            var enqueuer = Task.Run(() =>
            {
                while (Volatile.Read(ref stop) == 0)
                    loop.Enqueue(new UserTrigger("x"), QueueSlot.Steer);
            });

            var dequeuer = Task.Run(() =>
            {
                for (var i = 0; i < 200; i++)
                    _ = take.Invoke(loop, new object[] { QueueSlot.Steer, QueueMode.OneAtATime });

                Volatile.Write(ref stop, 1);
            });

            await Task.WhenAll(enqueuer, dequeuer);

            Assert.Equal(loop.Queue.Count, loop.State.Status.PendingMessageCount);
        }
    }

    // —— 帮手 ——

    /// <summary>等一个条件成立（轮询）；超时抛 <see cref="TimeoutException"/>，让"没等到"变成失败而不是挂住。</summary>
    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException($"条件在 {timeoutMs}ms 内没有成立");
            await Task.Delay(2);
        }
    }

    /// <summary>慢速 Faux 端口：每块 1 个字符、每秒 100 块 → 流式持续几百毫秒，够轮询抓 partial / 稳定进入 Streaming。</summary>
    private static FauxModelPort SlowPort()
        => new FauxModelPort(new FauxProvider(new FauxProviderOptions
        {
            TokensPerSecond = 100,
            MinTokenSize = 1,
            MaxTokenSize = 1,
        }));

    /// <summary>装一个指定分发器（容量可小）与模型端口的 loop：<see cref="TestLoop.Create"/> 不收 <see cref="EventDispatcher"/>。</summary>
    private static AgentLoop CreateLoop(EventDispatcher events, IModelPort models, ISessionStore? store = null)
    {
        var facts = SessionFacts.Create(store, "w", "k", null);
        var state = new SessionState("k", events);
        return new AgentLoop(
            facts,
            new ContextAssembler(facts, null),
            new ToolRegistry(Array.Empty<ITool>(), Array.Empty<ITool>(), facts, state, events, Array.Empty<IToolGuard>(), "k"),
            Array.Empty<IToolGuard>(),
            new AgentSessionOptions("k", "sys", Array.Empty<ITool>()),
            new TestHost(),
            events,
            models,
            state);
    }

    /// <summary>断言 <paramref name="expected"/> 按顺序出现在 <paramref name="events"/> 里（有序子集，中间允许有别的条目）。</summary>
    private static void AssertOrderedSubset(
        IReadOnlyList<AgentSessionEvent> events,
        params (string Label, Func<AgentSessionEvent, bool> Match)[] expected)
    {
        var cursor = 0;
        foreach (var evt in events)
        {
            if (cursor < expected.Length && expected[cursor].Match(evt)) cursor++;
        }

        Assert.True(
            cursor == expected.Length,
            "有序子集缺了或次序不对：" + (cursor < expected.Length ? expected[cursor].Label : "(none)")
            + "；实际序列：" + string.Join(", ", events.Select(e => e.Kind)));
    }

    private static bool IsPhase(AgentSessionEvent e, AgentPhase from, AgentPhase to)
        => e.Kind == AgentSessionEventKind.PhaseChanged
           && e.Payload is PhaseChangedPayload p && p.From == from && p.To == to;

    private static bool IsMessageEnded(AgentSessionEvent e, MessageRole role)
        => e.Kind == AgentSessionEventKind.MessageEnded
           && e.Payload is MessageEndedPayload p && p.Role == role;

    private static bool IsEntryAppended(AgentSessionEvent e, string entryId)
        => e.Kind == AgentSessionEventKind.EntryAppended
           && e.Payload is EntrySummary s && s.EntryId == entryId;

    /// <summary>一条记录都不落得下去、<c>AppendAsync</c> 必抛的 store（T28）。</summary>
    private sealed class ThrowingSessionStore : ISessionStore
    {
        public string? Location => "throwing.jsonl";

        public bool Exists => false;

        public Task AppendAsync(FileEntry entry, CancellationToken ct)
            => throw new IOException("disk full");

        public Task<IReadOnlyList<FileEntry>> ReadAllAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<FileEntry>>(Array.Empty<FileEntry>());

        public Task FlushAsync(CancellationToken ct) => Task.CompletedTask;

        public Task DeleteAsync(CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>第 <c>failOnCall</c> 次 <c>AppendAsync</c> 才抛的 store：让失败精确落在指定的那条条目上。</summary>
    private sealed class FailOnNthAppendStore : ISessionStore
    {
        private readonly int _failOnCall;
        private int _calls;

        internal FailOnNthAppendStore(int failOnCall) => _failOnCall = failOnCall;

        public string? Location => "fail-on-nth.jsonl";

        public bool Exists => false;

        public Task AppendAsync(FileEntry entry, CancellationToken ct)
        {
            _calls++;
            return _calls == _failOnCall
                ? throw new IOException("disk full on call " + _calls)
                : Task.CompletedTask;
        }

        public Task<IReadOnlyList<FileEntry>> ReadAllAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<FileEntry>>(Array.Empty<FileEntry>());

        public Task FlushAsync(CancellationToken ct) => Task.CompletedTask;

        public Task DeleteAsync(CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>一条 faux 的定稿响应。</summary>
    private static FauxResponseStep[] Reply(string text)
        => new[] { new FauxResponseStep.Response(Faux.AssistantMessage(text)) };

    /// <summary>一条会看见请求上下文的响应（断言在外面做：工厂里的断言会被 faux 吞成 Error 终态）。</summary>
    private static FauxResponseStep Step(Func<TranscriptContext, string> reply)
        => new FauxResponseStep.Factory((context, _, _, _) => Task.FromResult(Faux.AssistantMessage(reply(context))));

    private static MessageEntry[] MessageEntries(SessionFacts facts)
        => facts.Tail(50, new[] { EntryKind.Message }).OfType<MessageEntry>().ToArray();

    private static UserMessage Say(string text)
        => new() { Content = MessageContent.From(text), Timestamp = 1 };

    private static string TextOf(Message message)
        => Assert.IsType<MessageContent.Text>(Assert.IsType<UserMessage>(message).Content).Value;

    /// <summary>请求上下文里所有 user 消息的文本（按序）：断言 steer / followUp 进了哪一轮的上下文。</summary>
    private static string[] UserTexts(TranscriptContext context)
        => context.Messages.OfType<UserMessage>()
            .Select(m => m.Content is MessageContent.Text text ? text.Value : string.Empty)
            .ToArray();

    /// <summary>带文本的计数 trigger：数 <c>ToMessages()</c> 被调了几次（D-275：出队时恰好一次）。</summary>
    private sealed class CountingTextTrigger : IAgentTrigger
    {
        private readonly string _text;
        private int _calls;

        internal CountingTextTrigger(string text) => _text = text;

        internal int Calls => _calls;

        public TriggerKind Kind => TriggerKind.User;

        public IReadOnlyList<Message> ToMessages()
        {
            _calls++;
            return new Message[] { Say(_text) };
        }
    }

    /// <summary>数 <c>ToMessages()</c> 被调了几次（D-275：每次 trigger 只许一次）。</summary>
    private sealed class CountingTrigger : IAgentTrigger
    {
        private int _calls;

        internal int Calls => _calls;

        public TriggerKind Kind => TriggerKind.User;

        public IReadOnlyList<Message> ToMessages()
        {
            _calls++;
            return new Message[] { Say("hi") };
        }
    }
}
