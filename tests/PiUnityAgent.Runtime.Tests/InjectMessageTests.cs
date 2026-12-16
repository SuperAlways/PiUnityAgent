using System;
using System.Collections.Generic;
using System.Diagnostics;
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

// P5.8 Task 7：InjectMessageAsync 三入口 + 排队 + ExcludeFromContext（spec §4.6 / §7.2-16 / §7.2-24；T41–T45 + T43b）。

/// <summary>工具回调夹具：在工具执行里能拿到 <see cref="IToolContext"/>（测 <c>ctx.InjectMessageAsync</c> / 忙时排队）。</summary>
file sealed class InjectCallbackTool : ITool
{
    private readonly Func<ToolInvocation, IToolContext, CancellationToken, Task<AgentToolResult>> _onExecute;

    internal InjectCallbackTool(string name, Func<ToolInvocation, IToolContext, CancellationToken, Task<AgentToolResult>> onExecute)
    {
        Name = name;
        _onExecute = onExecute;
    }

    public string Name { get; }
    public string Description => string.Empty;
    public JsonObject Parameters { get; } = new JsonObject();
    public SideEffectKind SideEffect => SideEffectKind.Idempotent;
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;
    public JsonNode? PrepareArguments(JsonObject raw) => null;
    public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
        => _onExecute(invocation, ctx, ct);
}

/// <summary>可挂起的自定义压缩策略（T43b：在 <c>SummarizeAsync</c> 挂起期间注入，验证压缩后 flush）。</summary>
file sealed class InjectProbeCompactionStrategy : ICompactionStrategy
{
    private readonly Func<CompactionInput, CompactionPlan> _plan;
    private readonly Func<CompactionPlan, CancellationToken, Task<CompactionOutput>> _summarize;

    internal InjectProbeCompactionStrategy(
        Func<CompactionInput, CompactionPlan> plan,
        Func<CompactionPlan, CancellationToken, Task<CompactionOutput>> summarize)
    {
        _plan = plan;
        _summarize = summarize;
    }

    public CompactionPlan Plan(CompactionInput input) => _plan(input);

    public Task<CompactionOutput> SummarizeAsync(CompactionPlan plan, CancellationToken ct) => _summarize(plan, ct);
}

public sealed class InjectMessageTests
{
    private static AgentToolResult Ok(string text) => new AgentToolResult
    {
        Content = new ContentBlock[] { new TextContent { Text = text } },
    };

    private static bool IsUserText(Message message, string text)
        => message is UserMessage user && EntrySerializer.ExtractText(user.Content) == text;

    private static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds >= timeoutMs) throw new TimeoutException("等待超时：" + what);
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    // ── T41：空闲静默注入 → entry + 事件 + 进下一轮请求的 transcript ─────────────────────────

    [Fact]
    public async Task T41_idle_silent_inject_writes_entry_and_events_and_reaches_next_request()
    {
        var faux = new FauxProvider();
        var recording = new RecordingModelPort(new FauxModelPort(faux));
        var (loop, _, events, facts) = TestLoop.Create(models: recording);
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);

        await loop.InjectMessageAsync(new InjectedMessage("玩家杀了人", "yaolao.event"), CancellationToken.None);
        events.Drain();

        var entry = Assert.IsType<CustomMessageEntry>(facts.Index.Path[^1]);
        Assert.Equal("yaolao.event", entry.CustomType);
        Assert.Equal("玩家杀了人", EntrySerializer.ExtractText(entry.Content));
        Assert.True(entry.Display);
        Assert.True(entry.Summarizable);
        Assert.Null(entry.ExcludeFromContext);

        var appended = Assert.IsType<EntrySummary>(seen.Single(e => e.Kind == AgentSessionEventKind.EntryAppended).Payload);
        Assert.Equal(EntryKind.CustomMessage, appended.Kind);
        Assert.Equal(entry.Id, appended.EntryId);
        Assert.Equal(entry.TimestampUtcTicks, appended.TimestampUtcTicks);

        var injected = Assert.IsType<MessageInjectedPayload>(seen.Single(e => e.Kind == AgentSessionEventKind.MessageInjected).Payload);
        Assert.Equal("yaolao.event", injected.CustomType);
        Assert.True(injected.Display);
        Assert.True(injected.Summarizable);
        Assert.False(injected.TriggerTurn);

        // 静默注入不叫醒模型
        Assert.Equal(0, faux.State.CallCount);

        faux.SetResponses(new FauxResponseStep[] { new FauxResponseStep.Response(Faux.AssistantMessage("收到")) });
        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Contains(recording.Transcripts.Single(), m => IsUserText(m, "玩家杀了人"));
    }

    // ── T42：空闲 TriggerTurn=true → entry 立即写好 + 后台起一轮（不 await run） ─────────────

    [Fact]
    public async Task T42_idle_trigger_turn_starts_a_background_injected_run()
    {
        var faux = new FauxProvider();
        var recording = new RecordingModelPort(new FauxModelPort(faux));
        var (loop, _, events, facts) = TestLoop.Create(models: recording);
        loop.MarkOpened();

        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Factory(async (_, _, _, _) =>
            {
                started.TrySetResult(true);
                await release.Task.ConfigureAwait(false);
                return Faux.AssistantMessage("被触发的一轮");
            }),
        });

        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);

        var injectTask = loop.InjectMessageAsync(
            new InjectedMessage("药老，有人来了", "yaolao.trigger", TriggerTurn: true), CancellationToken.None);
        await injectTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(injectTask.IsCompletedSuccessfully);

        var entry = Assert.IsType<CustomMessageEntry>(facts.Index.Path[^1]);
        Assert.Equal("yaolao.trigger", entry.CustomType);
        Assert.Equal("药老，有人来了", EntrySerializer.ExtractText(entry.Content));

        // 后台 run 已开跑并被 faux 的延迟响应挂住：InjectMessageAsync 早已返回（不 await run 完成）
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(release.Task.IsCompleted);
        Assert.True(faux.State.CallCount > 0);

        events.Drain();
        var injected = Assert.IsType<MessageInjectedPayload>(seen.Single(e => e.Kind == AgentSessionEventKind.MessageInjected).Payload);
        Assert.Equal("yaolao.trigger", injected.CustomType);
        Assert.True(injected.TriggerTurn);

        release.TrySetResult(true);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await loop.WaitForIdleAsync(cts.Token);
        events.Drain();

        var run = Assert.Single(seen.Where(e => e.Kind == AgentSessionEventKind.RunStarted)
            .Select(e => Assert.IsType<RunStartedPayload>(e.Payload)));
        Assert.Equal(TriggerKind.Injected, run.Trigger.Kind);
        var injectedTrigger = Assert.IsType<InjectedTrigger>(run.Trigger);
        Assert.Equal("yaolao.trigger", injectedTrigger.CustomType);
        Assert.Equal(1, seen.Count(e => e.Kind == AgentSessionEventKind.RunEnded));

        var transcript = Assert.Single(recording.Transcripts);
        Assert.Contains(transcript, m => IsUserText(m, "药老，有人来了"));
        Assert.Equal(1, faux.State.CallCount);
        Assert.Equal(0, loop.State.Status.PendingInjectedCount);
    }

    // ── T43：忙时注入普通消息 → 排队，本轮所有 tool_result 之后才落 entry，flush 后计数归 0 ──

    [Fact]
    public async Task T43_busy_inject_queues_until_run_end_in_order()
    {
        var faux = new FauxProvider();
        var recording = new RecordingModelPort(new FauxModelPort(faux));
        AgentLoop? loopRef = null;
        SessionFacts? factsRef = null;
        var duringPending = -1;
        var duringTotal = -1;
        var duringQueue = -1;
        var duringCustom = -1;
        var atNextRequestCustom = -1;

        var tool = new InjectCallbackTool("inject-tool", async (_, _, _) =>
        {
            var l = loopRef!;
            var f = factsRef!;
            await l.InjectMessageAsync(new InjectedMessage("运行中注入", "yaolao.busy"), CancellationToken.None);
            duringPending = l.State.Status.PendingInjectedCount;
            duringTotal = l.State.Status.PendingMessageCount;
            duringQueue = l.Queue.Count;
            duringCustom = f.Index.Path.OfType<CustomMessageEntry>().Count(e => e.CustomType == "yaolao.busy");
            return Ok("tool-done");
        });
        var (loop, _, events, facts) = TestLoop.Create(models: recording, tools: new ITool[] { tool });
        loopRef = loop;
        factsRef = facts;

        faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("inject-tool", new JsonObject(), "c1"), StopReason.ToolUse)),
            new FauxResponseStep.Factory((_, _, _, _) =>
            {
                // 工具结果已落、下一轮请求已到：此时仍未 flush（Core 循环还没返回）
                atNextRequestCustom = factsRef!.Index.Path.OfType<CustomMessageEntry>().Count(e => e.CustomType == "yaolao.busy");
                return Task.FromResult(Faux.AssistantMessage("第一轮完"));
            }),
        });

        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);

        var result = await loop.RunAsync(new UserTrigger("开始"), CancellationToken.None);
        Assert.Equal(RunStatus.Completed, result.Status);

        // 工具执行中：已在队列、未落 entry；PendingMessageCount = Queue.Count + PendingInjectedCount
        Assert.Equal(1, duringPending);
        Assert.Equal(duringQueue + 1, duringTotal);
        Assert.Equal(0, duringCustom);
        Assert.Equal(0, atNextRequestCustom);

        // flush 后两计数归 0
        Assert.Equal(0, loop.State.Status.PendingInjectedCount);
        Assert.Equal(0, loop.State.Status.PendingMessageCount);

        // 顺序：本轮所有 tool_result MessageEntry 之后才出现 custom_message entry
        var path = facts.Index.Path;
        var lastToolResultIndex = path.Select((e, i) => (e, i))
            .Where(x => x.e is MessageEntry m && m.Message is ToolResultMessage)
            .Max(x => x.i);
        var custom = path.Select((e, i) => (e, i))
            .Single(x => x.e is CustomMessageEntry c && c.CustomType == "yaolao.busy");
        Assert.True(custom.i > lastToolResultIndex, $"custom_message 应在 tool_result 之后（{custom.i} <= {lastToolResultIndex}）");
        Assert.Equal("运行中注入", EntrySerializer.ExtractText(((CustomMessageEntry)custom.e).Content));

        // 注入的消息没有进本轮任何请求（本轮结束后才落盘；下一轮才看见）
        Assert.All(recording.Transcripts, t => Assert.DoesNotContain(t, m => IsUserText(m, "运行中注入")));

        events.Drain();
        var entry = (CustomMessageEntry)custom.e;
        Assert.Contains(seen, e => e.Kind == AgentSessionEventKind.EntryAppended
            && e.Payload is EntrySummary s && s.EntryId == entry.Id && s.Kind == EntryKind.CustomMessage);
        var injected = Assert.IsType<MessageInjectedPayload>(seen.Single(e => e.Kind == AgentSessionEventKind.MessageInjected).Payload);
        Assert.Equal("yaolao.busy", injected.CustomType);
        Assert.False(injected.TriggerTurn);
    }

    // ── T43 触发器版本：忙时 TriggerTurn=true → 本轮结束后自动起第二轮 ──────────────────────

    [Fact]
    public async Task T43_busy_trigger_turn_starts_next_run_after_current_run_ends()
    {
        var faux = new FauxProvider();
        var recording = new RecordingModelPort(new FauxModelPort(faux));
        AgentLoop? loopRef = null;
        SessionFacts? factsRef = null;
        var duringPending = -1;
        var duringCustom = -1;

        var tool = new InjectCallbackTool("inject-trigger", async (_, _, _) =>
        {
            var l = loopRef!;
            var f = factsRef!;
            await l.InjectMessageAsync(
                new InjectedMessage("触发下一轮", "yaolao.busy-trigger", TriggerTurn: true), CancellationToken.None);
            duringPending = l.State.Status.PendingInjectedCount;
            duringCustom = f.Index.Path.OfType<CustomMessageEntry>().Count(e => e.CustomType == "yaolao.busy-trigger");
            return Ok("tool-done");
        });
        var (loop, _, events, facts) = TestLoop.Create(models: recording, tools: new ITool[] { tool });
        loopRef = loop;
        factsRef = facts;
        loop.MarkOpened();

        var secondStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("inject-trigger", new JsonObject(), "c1"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("第一轮完")),
            new FauxResponseStep.Factory((_, _, _, _) =>
            {
                secondStarted.TrySetResult(true);
                return Task.FromResult(Faux.AssistantMessage("第二轮完"));
            }),
        });

        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);

        var result = await loop.RunAsync(new UserTrigger("开始"), CancellationToken.None);
        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(1, duringPending);
        Assert.Equal(0, duringCustom);

        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await loop.WaitForIdleAsync(cts.Token);
        events.Drain();

        var runStarts = seen.Where(e => e.Kind == AgentSessionEventKind.RunStarted)
            .Select(e => Assert.IsType<RunStartedPayload>(e.Payload)).ToArray();
        Assert.Equal(2, runStarts.Length);
        Assert.Equal(TriggerKind.User, runStarts[0].Trigger.Kind);
        Assert.Equal(TriggerKind.Injected, runStarts[1].Trigger.Kind);
        var injectedTrigger = Assert.IsType<InjectedTrigger>(runStarts[1].Trigger);
        Assert.Equal("yaolao.busy-trigger", injectedTrigger.CustomType);
        Assert.Equal(2, seen.Count(e => e.Kind == AgentSessionEventKind.RunEnded));

        // 3 次模型请求：run1 两轮（工具调用 + 收尾）、run2 一轮；只有 run2 的 transcript 含注入文本
        Assert.Equal(3, recording.Transcripts.Count);
        Assert.All(recording.Transcripts.Take(2), t => Assert.DoesNotContain(t, m => IsUserText(m, "触发下一轮")));
        Assert.Contains(recording.Transcripts[2], m => IsUserText(m, "触发下一轮"));
        Assert.Equal(0, loop.State.Status.PendingInjectedCount);
        Assert.Equal(0, loop.State.Status.PendingMessageCount);
    }

    // ── T43b：注册事务期间的注入 → 释放注册租约前 flush；TriggerTurn 在 MarkOpened 后起步 ──

    [Fact]
    public async Task T43b_busy_inject_during_register_flushes_when_lease_is_released()
    {
        using var rig = new ExtensionTestRig();
        var duringPending = -1;
        var duringTotal = -1;
        var duringEntries = -1;

        var ext = new RecordingExtension(async (host, _) =>
        {
            await host.InjectMessageAsync(new InjectedMessage("注册期注入", "yaolao.reg"), CancellationToken.None);
            await host.InjectMessageAsync(new InjectedMessage("注册期触发", "yaolao.reg-trigger", TriggerTurn: true), CancellationToken.None);
            duringPending = host.Status.PendingInjectedCount;
            duringTotal = host.Status.PendingMessageCount;
            duringEntries = rig.Facts.Index.Path.OfType<CustomMessageEntry>()
                .Count(e => e.CustomType.StartsWith("yaolao.reg", StringComparison.Ordinal));
        });

        var seen = new List<AgentSessionEvent>();
        using var sub = rig.Events.Subscribe(seen.Add, kinds: null);

        await rig.Registry.RegisterAsync(ext, CancellationToken.None);
        rig.Events.Drain();

        // 注册租约持门：两次注入都进队列、未落 entry
        Assert.Equal(2, duringPending);
        Assert.Equal(2, duringTotal);
        Assert.Equal(0, duringEntries);

        // 释放租约前 flush：entry 按入队顺序落盘，计数归 0
        var entries = rig.Facts.Index.Path.OfType<CustomMessageEntry>()
            .Where(e => e.CustomType.StartsWith("yaolao.reg", StringComparison.Ordinal)).ToArray();
        Assert.Equal(new[] { "yaolao.reg", "yaolao.reg-trigger" }, entries.Select(e => e.CustomType).ToArray());
        Assert.Equal(0, rig.State.Status.PendingInjectedCount);
        Assert.Equal(0, rig.State.Status.PendingMessageCount);
        var injected = seen.Where(e => e.Kind == AgentSessionEventKind.MessageInjected)
            .Select(e => Assert.IsType<MessageInjectedPayload>(e.Payload)).ToArray();
        Assert.Equal(2, injected.Length);
        Assert.False(injected[0].TriggerTurn);
        Assert.True(injected[1].TriggerTurn);

        // 装配期（_opened == false）：TriggerTurn 不立即起 run
        Assert.Equal(0, rig.Faux.State.CallCount);
        Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.RunStarted);

        // MarkOpened 之后才起步
        rig.Faux.SetResponses(new FauxResponseStep[] { new FauxResponseStep.Response(Faux.AssistantMessage("注册触发的一轮")) });
        rig.Loop.MarkOpened();
        await WaitUntilAsync(() => rig.Faux.State.CallCount == 1, "注册期 TriggerTurn 的后台 run 开跑");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await rig.Loop.WaitForIdleAsync(cts.Token);
        rig.Events.Drain();
        var run = Assert.Single(seen.Where(e => e.Kind == AgentSessionEventKind.RunStarted)
            .Select(e => Assert.IsType<RunStartedPayload>(e.Payload)));
        Assert.Equal(TriggerKind.Injected, run.Trigger.Kind);
    }

    // ── T43b：压缩挂起期间的注入 → 压缩结束放门后 flush（entry 落在压缩 entry 之后） ─────────

    [Fact]
    public async Task T43b_busy_inject_during_compaction_flushes_after_operation()
    {
        var (loop, _, events, facts) = TestLoop.Create();
        await facts.AppendAsync(new MessageEntry
        {
            Message = new UserMessage { Content = MessageContent.From("甲"), Timestamp = 1 },
        }, CancellationToken.None);
        await facts.AppendAsync(new MessageEntry
        {
            Message = Faux.AssistantMessage("乙"),
        }, CancellationToken.None);

        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var duringPending = -1;
        var duringEntries = -1;
        loop.Compactor.SetStrategy(new InjectProbeCompactionStrategy(
            plan: input => new CompactionPlan
            {
                EntriesToCompact = input.Window.Take(1).ToArray(),
                FirstKeptEntryId = input.Window[^1].Id,
                TokensBefore = 10,
            },
            summarize: async (plan, ct) =>
            {
                await loop.InjectMessageAsync(new InjectedMessage("压缩期注入", "yaolao.compact"), CancellationToken.None);
                duringPending = loop.State.Status.PendingInjectedCount;
                duringEntries = facts.Index.Path.OfType<CustomMessageEntry>().Count(e => e.CustomType == "yaolao.compact");
                entered.TrySetResult(true);
                await release.Task.WaitAsync(ct);
                return new CompactionOutput
                {
                    Summary = "压缩摘要",
                    FirstKeptEntryId = plan.FirstKeptEntryId,
                    Usage = null,
                    Details = null,
                };
            }));

        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);

        var compactTask = loop.CompactAsync(CompactionMode.AfterRun, null, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 压缩持门期间：注入进队列、还没落 entry；压缩本身也还没完成
        Assert.Equal(1, duringPending);
        Assert.Equal(0, duringEntries);
        Assert.False(compactTask.IsCompleted);

        release.TrySetResult(true);
        var result = await compactTask;
        Assert.Equal(CompactionStatus.Completed, result.Status);

        Assert.Equal(0, loop.State.Status.PendingInjectedCount);
        Assert.Equal(0, loop.State.Status.PendingMessageCount);
        var last = Assert.IsType<CustomMessageEntry>(facts.Index.Path[^1]);
        Assert.Equal("yaolao.compact", last.CustomType);
        Assert.Equal("压缩期注入", EntrySerializer.ExtractText(last.Content));

        events.Drain();
        Assert.Contains(seen, e => e.Kind == AgentSessionEventKind.MessageInjected
            && e.Payload is MessageInjectedPayload p && p.CustomType == "yaolao.compact");
    }

    // ── T44：ExcludeFromContext（空闲与忙都测）→ entry 落盘但投影跳过 ────────────────────────

    [Fact]
    public async Task T44_exclude_from_context_writes_entry_but_projection_skips_it()
    {
        var faux = new FauxProvider();
        var recording = new RecordingModelPort(new FauxModelPort(faux));
        AgentLoop? loopRef = null;
        SessionFacts? factsRef = null;
        var duringPending = -1;
        var duringEntries = -1;

        var tool = new InjectCallbackTool("inject-hidden", async (_, _, _) =>
        {
            var l = loopRef!;
            var f = factsRef!;
            await l.InjectMessageAsync(
                new InjectedMessage("忙时隐藏", "yaolao.hidden-busy", ExcludeFromContext: true), CancellationToken.None);
            duringPending = l.State.Status.PendingInjectedCount;
            duringEntries = f.Index.Path.OfType<CustomMessageEntry>().Count(e => e.CustomType == "yaolao.hidden-busy");
            return Ok("hidden-done");
        });
        var (loop, _, events, facts) = TestLoop.Create(models: recording, tools: new ITool[] { tool });
        loopRef = loop;
        factsRef = facts;

        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);

        // —— 空闲 ——
        await loop.InjectMessageAsync(
            new InjectedMessage("隐藏文本", "yaolao.hidden", Display: false, ExcludeFromContext: true), CancellationToken.None);
        events.Drain();

        var entry = Assert.IsType<CustomMessageEntry>(facts.Index.Path[^1]);
        Assert.Equal("yaolao.hidden", entry.CustomType);
        Assert.Equal("隐藏文本", EntrySerializer.ExtractText(entry.Content));
        Assert.True(entry.ExcludeFromContext);
        Assert.False(entry.Summarizable);
        Assert.False(entry.Display);

        var appended = Assert.IsType<EntrySummary>(seen.Single(e => e.Kind == AgentSessionEventKind.EntryAppended).Payload);
        Assert.Equal(EntryKind.CustomMessage, appended.Kind);
        Assert.Equal(entry.Id, appended.EntryId);
        var injected = Assert.IsType<MessageInjectedPayload>(seen.Single(e => e.Kind == AgentSessionEventKind.MessageInjected).Payload);
        Assert.Equal("yaolao.hidden", injected.CustomType);
        Assert.False(injected.Display);
        // Finding 6：ExcludeFromContext 时 payload 的 Summarizable 与 entry 写入短路口径一致（false）。
        Assert.False(injected.Summarizable);
        Assert.False(injected.TriggerTurn);

        faux.SetResponses(new FauxResponseStep[] { new FauxResponseStep.Response(Faux.AssistantMessage("ok")) });
        var r1 = await loop.RunAsync(new UserTrigger("开始"), CancellationToken.None);
        Assert.Equal(RunStatus.Completed, r1.Status);
        Assert.DoesNotContain(recording.Transcripts[^1], m => IsUserText(m, "隐藏文本"));

        var preview = await loop.BuildContextPreviewAsync(CancellationToken.None);
        Assert.DoesNotContain(preview.Messages, m => IsUserText(m, "隐藏文本"));

        // 历史 / 最近条目仍读得到（留痕可审计）
        var page = await facts.HistoryAsync(new HistoryQuery(Limit: 50), CancellationToken.None);
        Assert.Contains(page.Items, e => e is CustomMessageEntry c && c.CustomType == "yaolao.hidden");
        Assert.Contains(facts.Tail(50, null), e => e is CustomMessageEntry c && c.CustomType == "yaolao.hidden");

        // —— 忙时（工具执行中）——
        faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("inject-hidden", new JsonObject(), "c1"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("忙时结束")),
        });
        var before = recording.Transcripts.Count;
        var r2 = await loop.RunAsync(new UserTrigger("再来"), CancellationToken.None);
        Assert.Equal(RunStatus.Completed, r2.Status);

        // 忙时 ExcludeFromContext 立即可写（不进队列）
        Assert.Equal(0, duringPending);
        Assert.Equal(1, duringEntries);
        Assert.Equal(0, loop.State.Status.PendingInjectedCount);
        var busyEntry = facts.Index.Path.OfType<CustomMessageEntry>().Single(c => c.CustomType == "yaolao.hidden-busy");
        Assert.True(busyEntry.ExcludeFromContext);
        Assert.False(busyEntry.Summarizable);
        Assert.True(busyEntry.Display);
        Assert.Equal("忙时隐藏", EntrySerializer.ExtractText(busyEntry.Content));

        // 同一轮后续请求与之前请求都不含它
        for (var i = 0; i < recording.Transcripts.Count; i++)
            Assert.DoesNotContain(recording.Transcripts[i], m => IsUserText(m, "忙时隐藏"));
        Assert.True(recording.Transcripts.Count > before);
        var preview2 = await loop.BuildContextPreviewAsync(CancellationToken.None);
        Assert.DoesNotContain(preview2.Messages, m => IsUserText(m, "忙时隐藏"));

        events.Drain();
        var busyInjected = seen.Where(e => e.Kind == AgentSessionEventKind.MessageInjected)
            .Select(e => Assert.IsType<MessageInjectedPayload>(e.Payload))
            .Single(p => p.CustomType == "yaolao.hidden-busy");
        Assert.False(busyInjected.Summarizable);   // Finding 6：同上，忙路径也同口径
    }
}

// ── T45：三个入口共用一条路径 + 守卫 ────────────────────────────────────────────────────

public sealed class InjectEntryPointTests
{
    private static AgentToolResult Ok(string text) => new AgentToolResult
    {
        Content = new ContentBlock[] { new TextContent { Text = text } },
    };

    private static bool IsUserText(Message message, string text)
        => message is UserMessage user && EntrySerializer.ExtractText(user.Content) == text;

    [Fact]
    public async Task T45_tool_context_and_extension_host_inject_share_the_path()
    {
        // —— IToolContext.InjectMessageAsync：工具内调用（门在 run 手里 → 排队，run 结束 flush）——
        var faux = new FauxProvider();
        var recording = new RecordingModelPort(new FauxModelPort(faux));
        AgentLoop? loopRef = null;
        SessionFacts? factsRef = null;
        var duringPending = -1;
        var duringEntries = -1;

        var tool = new InjectCallbackTool("ctx-inject", async (_, ctx, ct) =>
        {
            var l = loopRef!;
            var f = factsRef!;
            await ctx.InjectMessageAsync(new InjectedMessage("工具注入", "yaolao.toolctx"), ct);
            duringPending = l.State.Status.PendingInjectedCount;
            duringEntries = f.Index.Path.OfType<CustomMessageEntry>().Count(e => e.CustomType == "yaolao.toolctx");
            return Ok("tool-ok");
        });
        var (loop, _, events, facts, registry) = TestLoop.CreateWithRegistry(models: recording, tools: new ITool[] { tool });
        loopRef = loop;
        factsRef = facts;
        registry.AttachInjector(loop.InjectMessageAsync);

        faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("ctx-inject", new JsonObject(), "c1"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("工具注入结束")),
        });
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);

        var result = await loop.RunAsync(new UserTrigger("开始"), CancellationToken.None);
        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(1, duringPending);      // 忙时排队
        Assert.Equal(0, duringEntries);      // 工具执行时尚未落盘
        Assert.Equal(0, loop.State.Status.PendingInjectedCount);

        var entry = facts.Index.Path.OfType<CustomMessageEntry>().Single(c => c.CustomType == "yaolao.toolctx");
        Assert.Equal("工具注入", EntrySerializer.ExtractText(entry.Content));
        Assert.True(entry.Summarizable);
        Assert.Null(entry.ExcludeFromContext);
        events.Drain();
        Assert.Contains(seen, e => e.Kind == AgentSessionEventKind.EntryAppended
            && e.Payload is EntrySummary s && s.EntryId == entry.Id && s.Kind == EntryKind.CustomMessage);
        var injected = Assert.IsType<MessageInjectedPayload>(seen.Single(e => e.Kind == AgentSessionEventKind.MessageInjected).Payload);
        Assert.Equal("yaolao.toolctx", injected.CustomType);
        Assert.False(injected.TriggerTurn);
        Assert.All(recording.Transcripts, t => Assert.DoesNotContain(t, m => IsUserText(m, "工具注入")));

        // —— IExtensionHost.InjectMessageAsync：同一路径；P5.7 的两个 NotSupportedException 边界已删 ——
        using var rig = new ExtensionTestRig(record: true);
        var ext = rig.Register(new RecordingExtension());
        var host = ext.Host!;
        var extSeen = new List<AgentSessionEvent>();
        using var extSub = rig.Events.Subscribe(extSeen.Add, kinds: null);

        await host.InjectMessageAsync(new InjectedMessage("扩展注入", "yaolao.ext"), CancellationToken.None);
        await host.InjectMessageAsync(new InjectedMessage("扩展触发", "yaolao.ext-trigger", TriggerTurn: true), CancellationToken.None);
        await host.InjectMessageAsync(new InjectedMessage("扩展隐藏", "yaolao.ext-hidden", ExcludeFromContext: true), CancellationToken.None);
        rig.Events.Drain();

        var extEntries = rig.Facts.Index.Path.OfType<CustomMessageEntry>().ToArray();
        Assert.Equal(new[] { "yaolao.ext", "yaolao.ext-trigger", "yaolao.ext-hidden" }, extEntries.Select(e => e.CustomType).ToArray());
        Assert.Equal("扩展注入", EntrySerializer.ExtractText(extEntries[0].Content));
        Assert.Null(extEntries[0].ExcludeFromContext);
        Assert.True(extEntries[2].ExcludeFromContext);
        Assert.False(extEntries[2].Summarizable);

        var extInjected = extSeen.Where(e => e.Kind == AgentSessionEventKind.MessageInjected)
            .Select(e => Assert.IsType<MessageInjectedPayload>(e.Payload)).ToArray();
        Assert.Equal(3, extInjected.Length);
        Assert.False(extInjected[0].TriggerTurn);
        Assert.True(extInjected[1].TriggerTurn);
        Assert.False(extInjected[2].TriggerTurn);
        Assert.Equal(3, extSeen.Count(e => e.Kind == AgentSessionEventKind.EntryAppended
            && e.Payload is EntrySummary s && s.Kind == EntryKind.CustomMessage));
    }

    [Fact]
    public async Task T45b_inject_guards_null_ct_disposed_closing_and_unwired_tool_context()
    {
        // 未接线的 ToolContext → InvalidOperationException("注入通道未接线")
        var bareFacts = SessionFacts.Create(null, "w", "k", null);
        var bareEvents = new EventDispatcher("k");
        var bareState = new SessionState("k", bareEvents);
        var bareTools = new ToolRegistry(
            Array.Empty<ITool>(), Array.Empty<ITool>(), bareFacts, bareState, bareEvents, Array.Empty<IToolGuard>(), "k");
        var bareCtx = new ToolContext(
            bareFacts, bareState, "k",
            new ToolInvocation("call-1", "call-1", "probe", new JsonObject()),
            new NestedCallRecorder("call-1"), bareTools);
        var unwired = await Assert.ThrowsAsync<InvalidOperationException>(
            () => bareCtx.InjectMessageAsync(new InjectedMessage("hi", "m.x"), CancellationToken.None));
        Assert.Equal("注入通道未接线", unwired.Message);

        // 接好线的 ToolContext / loop 共用 loop 的守卫
        var faux = new FauxProvider();
        var recording = new RecordingModelPort(new FauxModelPort(faux));
        var (loop, _, _, facts, registry) = TestLoop.CreateWithRegistry(models: recording);
        registry.AttachInjector(loop.InjectMessageAsync);
        var ctx = new ToolContext(
            facts, loop.State, "k",
            new ToolInvocation("call-1", "call-1", "probe", new JsonObject()),
            new NestedCallRecorder("call-1"), registry);

        await Assert.ThrowsAsync<ArgumentNullException>(() => loop.InjectMessageAsync(null!, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => ctx.InjectMessageAsync(null!, CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => loop.InjectMessageAsync(new InjectedMessage("x", "m.x"), new CancellationToken(true)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ctx.InjectMessageAsync(new InjectedMessage("x", "m.x"), new CancellationToken(true)));

        // closing → InvalidOperationException("session is closing")（loop 与 ToolContext 同口径）
        loop.BeginClosing();
        var closingLoop = await Assert.ThrowsAsync<InvalidOperationException>(
            () => loop.InjectMessageAsync(new InjectedMessage("x", "m.x"), CancellationToken.None));
        Assert.Equal("session is closing", closingLoop.Message);
        var closingCtx = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ctx.InjectMessageAsync(new InjectedMessage("x", "m.x"), CancellationToken.None));
        Assert.Equal("session is closing", closingCtx.Message);

        // disposed → ObjectDisposedException
        loop.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => loop.InjectMessageAsync(new InjectedMessage("x", "m.x"), CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => ctx.InjectMessageAsync(new InjectedMessage("x", "m.x"), CancellationToken.None));

        // ExtensionHost：null → ANE；预取消 ct → OCE；closing → InvalidOperationException("session is closing")
        using var rig = new ExtensionTestRig();
        var host = rig.Register(new RecordingExtension()).Host!;
        await Assert.ThrowsAsync<ArgumentNullException>(() => host.InjectMessageAsync(null!, CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => host.InjectMessageAsync(new InjectedMessage("x", "m.x"), new CancellationToken(true)));
        rig.Loop.BeginClosing();
        var closingHost = await Assert.ThrowsAsync<InvalidOperationException>(
            () => host.InjectMessageAsync(new InjectedMessage("x", "m.x"), CancellationToken.None));
        Assert.Equal("session is closing", closingHost.Message);
    }
}
