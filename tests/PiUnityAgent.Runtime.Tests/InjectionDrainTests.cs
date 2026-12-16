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

// P5.8 终审 Finding 2 回归：注入队列 / 计数不能在「持门操作不 flush」或「并发入队 vs flush」下卡死。

/// <summary>可挂起的工具：<see cref="ExecuteAsync"/> 记下进入后等放行（裁决 Retry / 自动压缩窗口用）。</summary>
file sealed class GatedResolveTool : ITool
{
    private readonly TaskCompletionSource<bool> _entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    internal GatedResolveTool(string name) => Name = name;

    internal Task Entered => _entered.Task;

    internal void Release() => _release.TrySetResult(true);

    public string Name { get; }
    public string Description => string.Empty;
    public JsonObject Parameters { get; } = new JsonObject { ["type"] = "object" };
    public SideEffectKind SideEffect => SideEffectKind.Accumulative;
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;
    public JsonNode? PrepareArguments(JsonObject raw) => raw;

    public async Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
    {
        _entered.TrySetResult(true);
        await _release.Task.WaitAsync(ct).ConfigureAwait(false);
        return new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "gate-done" } } };
    }
}

/// <summary><see cref="IResourceSource.Roots"/> 会阻塞的资源来源：把 <c>ReloadAsync(Resources)</c> 卡在持门动作里。</summary>
file sealed class BlockingRootsSource : IResourceSource
{
    private readonly TaskCompletionSource<bool> _entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ManualResetEventSlim _release = new ManualResetEventSlim(false);

    internal Task Entered => _entered.Task;

    internal void Release() => _release.Set();

    public IReadOnlyList<ResourceRoot> Roots
    {
        get
        {
            _entered.TrySetResult(true);
            _release.Wait(TimeSpan.FromSeconds(10));
            return Array.Empty<ResourceRoot>();
        }
    }
}

/// <summary>只对指定正文的 <see cref="CustomMessageEntry"/> 抛 <see cref="IOException"/> 的 store（Finding 3 压缩收尾回归用）。</summary>
file sealed class FailOnCustomMessageTextStore : ISessionStore
{
    private readonly string _failText;

    internal FailOnCustomMessageTextStore(string failText) => _failText = failText;

    public string? Location => "fail-on-text.jsonl";

    public bool Exists => true;

    public Task AppendAsync(FileEntry entry, CancellationToken ct)
    {
        if (entry is CustomMessageEntry custom && EntrySerializer.ExtractText(custom.Content) == _failText)
            throw new IOException("flush 落盘失败（测试注入）");

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<FileEntry>> ReadAllAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<FileEntry>>(Array.Empty<FileEntry>());

    public Task FlushAsync(CancellationToken ct) => Task.CompletedTask;

    public Task DeleteAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>在 <c>Plan</c> 里先排入一条必失败的注入 + 一条 ExcludeFromContext 的待起一轮，再抛异常（Finding 3 压缩 finally 回归）。</summary>
file sealed class InjectThenThrowCompactionStrategy : ICompactionStrategy
{
    private readonly AgentLoop _loop;

    internal InjectThenThrowCompactionStrategy(AgentLoop loop) => _loop = loop;

    public CompactionPlan Plan(CompactionInput input)
    {
        // Plan 在 CompactAsync 持门期间同步调用：忙时注入进队列（立即返回完成的 Task）。
        _loop.InjectMessageAsync(new InjectedMessage("fail-msg", "yaolao.fail"), CancellationToken.None).GetAwaiter().GetResult();
        // ExcludeFromContext 忙时立即可写；TriggerTurn 只排标记，由放门后的 Pump 起步。
        _loop.InjectMessageAsync(
            new InjectedMessage("trigger-only", "yaolao.trigger", TriggerTurn: true, ExcludeFromContext: true),
            CancellationToken.None).GetAwaiter().GetResult();
        throw new InvalidOperationException("plan boom");
    }

    public Task<CompactionOutput> SummarizeAsync(CompactionPlan plan, CancellationToken ct)
        => throw new InvalidOperationException("unreachable");
}

/// <summary>摘要挂起、由测试放行的压缩策略（自动压缩窗口的注入回归用）。</summary>
file sealed class GatedCompactionStrategy : ICompactionStrategy
{
    private readonly TaskCompletionSource<bool> _entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task Entered => _entered.Task;

    internal void Release() => _release.TrySetResult(true);

    public CompactionPlan Plan(CompactionInput input) => new CompactionPlan
    {
        EntriesToCompact = input.Window.Take(1).ToArray(),
        FirstKeptEntryId = input.Window[^1].Id,
        TokensBefore = 10,
    };

    public async Task<CompactionOutput> SummarizeAsync(CompactionPlan plan, CancellationToken ct)
    {
        _entered.TrySetResult(true);
        await _release.Task.WaitAsync(ct).ConfigureAwait(false);
        return new CompactionOutput
        {
            Summary = "自动压缩摘要",
            FirstKeptEntryId = plan.FirstKeptEntryId,
            Usage = null,
            Details = null,
        };
    }
}

public sealed class InjectionDrainTests
{
    private static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds >= timeoutMs) throw new TimeoutException("等待超时：" + what);
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    private static async Task AppendQuarantinedCallAsync(SessionFacts facts, string callId = "call-1", string toolName = "give")
    {
        var args = new JsonObject { ["amount"] = 1 };
        await facts.AppendAsync(new MessageEntry
        {
            Message = Faux.AssistantMessage(
                new ContentBlock[] { Faux.ToolCall(toolName, args, callId) }, StopReason.ToolUse),
        }, CancellationToken.None);
        await facts.AppendAsync(new CustomEntry
        {
            CustomType = "tool_pending",
            Data = new JsonObject
            {
                ["toolCallId"] = callId,
                ["inputId"] = callId,
                ["tool"] = toolName,
                ["args"] = args.DeepClone(),
            },
        }, CancellationToken.None);
        await facts.AppendAsync(new CustomEntry
        {
            CustomType = "tool_dispatched",
            Data = new JsonObject { ["toolCallId"] = callId, ["inputId"] = callId },
        }, CancellationToken.None);
        await facts.AppendAsync(new CustomEntry
        {
            CustomType = "tool_quarantine",
            Data = new JsonObject
            {
                ["inputId"] = callId,
                ["toolCallId"] = callId,
                ["tool"] = toolName,
                ["args"] = args.DeepClone(),
                ["reason"] = "测试预置",
                ["quarantinedAtUtcTicks"] = 1L,
            },
        }, CancellationToken.None);
    }

    /// <summary>Finding 2a：<c>ResolveQuarantineAsync(Retry)</c> 持门重放工具期间入队的注入在放门后必须 flush、
    /// 计数归 0、IsIdle 变真；<c>TriggerTurn</c> 的待起一轮也要真的起步。</summary>
    [Fact]
    public async Task Inject_during_ResolveQuarantineAsync_retry_is_flushed_and_pumped_after_release()
    {
        var faux = new FauxProvider();
        var port = new FauxModelPort(faux);
        var tool = new GatedResolveTool("give");
        var (loop, _, events, facts, _) = TestLoop.CreateWithRegistry(models: port, tools: new ITool[] { tool });
        await AppendQuarantinedCallAsync(facts);
        Quarantine.RefreshCounts(facts, loop.State);
        loop.MarkOpened();

        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);

        Assert.Equal(1, loop.State.Status.UnresolvedQuarantineCount);
        var resolveTask = loop.ResolveQuarantineAsync("call-1", QuarantineVerdict.Retry, null, CancellationToken.None);
        await tool.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        // 裁决持门（工具在飞）：注入进内存队列，还没落 entry。
        await loop.InjectMessageAsync(
            new InjectedMessage("裁决期注入", "yaolao.resolve", TriggerTurn: true), CancellationToken.None);
        Assert.Equal(1, loop.State.Status.PendingInjectedCount);
        Assert.Equal(1, loop.State.Status.PendingMessageCount);
        Assert.DoesNotContain(facts.Index.Path.OfType<CustomMessageEntry>(), e => e.CustomType == "yaolao.resolve");

        // 放行工具；待起一轮的 faux 响应先备好。
        faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("裁决触发的一轮")) });
        tool.Release();
        await resolveTask.WaitAsync(TimeSpan.FromSeconds(5));

        // 放门后的统一收尾：flush + Pump（后台起 InjectedTrigger 一轮）。
        await WaitUntilAsync(() => faux.State.CallCount == 1, "裁决期注入触发的后台 run 开跑");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await loop.WaitForIdleAsync(cts.Token);
        events.Drain();

        Assert.Equal(0, loop.State.Status.PendingInjectedCount);
        Assert.Equal(0, loop.State.Status.PendingMessageCount);
        Assert.Equal(0, loop.State.Status.UnresolvedQuarantineCount);
        Assert.True(loop.State.Status.IsIdle);

        var path = facts.Index.Path;
        var custom = path.Select((e, i) => (e, i))
            .Single(x => x.e is CustomMessageEntry c && c.CustomType == "yaolao.resolve");
        var toolResult = path.Select((e, i) => (e, i))
            .Single(x => x.e is MessageEntry m && m.Message is ToolResultMessage r && r.ToolCallId == "call-1");
        Assert.True(custom.i > toolResult.i, "flush 出的 custom_message 应在裁决补写的 tool_result 之后");

        var injected = seen.Where(e => e.Kind == AgentSessionEventKind.MessageInjected)
            .Select(e => Assert.IsType<MessageInjectedPayload>(e.Payload)).Single();
        Assert.Equal("yaolao.resolve", injected.CustomType);
        Assert.True(injected.TriggerTurn);
        var run = Assert.Single(seen.Where(e => e.Kind == AgentSessionEventKind.RunStarted)
            .Select(e => Assert.IsType<RunStartedPayload>(e.Payload)));
        Assert.Equal(TriggerKind.Injected, run.Trigger.Kind);
        Assert.Equal("yaolao.resolve", Assert.IsType<InjectedTrigger>(run.Trigger).CustomType);
    }

    /// <summary>Finding 2a：<c>ReloadAsync</c>（<c>RequireIdleLease</c>）持门期间入队的注入在租约释放后必须 flush + Pump。</summary>
    [Fact]
    public async Task Inject_during_ReloadAsync_is_flushed_and_pumped_after_lease_release()
    {
        var source = new BlockingRootsSource();
        using var rig = new ExtensionTestRig(resources: source);
        rig.Loop.MarkOpened();
        rig.Faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("重载触发的一轮")) });

        var seen = new List<AgentSessionEvent>();
        using var sub = rig.Events.Subscribe(seen.Add, kinds: null);

        var reloadTask = Task.Run(() => rig.Registry.ReloadAsync(ReloadScope.Resources, CancellationToken.None));
        await source.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        // Reload 持租约（门被占）：注入进队列、尚未落 entry。
        await rig.Loop.InjectMessageAsync(
            new InjectedMessage("重载期注入", "yaolao.reload", TriggerTurn: true), CancellationToken.None);
        Assert.Equal(1, rig.State.Status.PendingInjectedCount);
        Assert.Equal(1, rig.State.Status.PendingMessageCount);
        Assert.DoesNotContain(rig.Facts.Index.Path.OfType<CustomMessageEntry>(), e => e.CustomType == "yaolao.reload");

        source.Release();
        await reloadTask.WaitAsync(TimeSpan.FromSeconds(5));

        await WaitUntilAsync(() => rig.Faux.State.CallCount == 1, "重载期注入触发的后台 run 开跑");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await rig.Loop.WaitForIdleAsync(cts.Token);
        rig.Events.Drain();

        Assert.Equal(0, rig.State.Status.PendingInjectedCount);
        Assert.Equal(0, rig.State.Status.PendingMessageCount);
        Assert.True(rig.State.Status.IsIdle);
        var entry = Assert.Single(rig.Facts.Index.Path.OfType<CustomMessageEntry>(), e => e.CustomType == "yaolao.reload");
        Assert.Equal("重载期注入", EntrySerializer.ExtractText(entry.Content));

        var injected = seen.Where(e => e.Kind == AgentSessionEventKind.MessageInjected)
            .Select(e => Assert.IsType<MessageInjectedPayload>(e.Payload)).Single();
        Assert.Equal("yaolao.reload", injected.CustomType);
        Assert.True(injected.TriggerTurn);
        var run = Assert.Single(seen.Where(e => e.Kind == AgentSessionEventKind.RunStarted)
            .Select(e => Assert.IsType<RunStartedPayload>(e.Payload)));
        Assert.Equal(TriggerKind.Injected, run.Trigger.Kind);
    }

    /// <summary>Finding 2a：run ⑧ 自动压缩期间入队的注入在自动压缩结束、放门之前必须落盘（不滞留在后台窗口）。</summary>
    [Fact]
    public async Task Inject_during_auto_compaction_is_flushed_before_run_gate_release()
    {
        var port = new FauxModelPort(new FauxProvider(new FauxProviderOptions
        {
            Models = new[] { new FauxModelDefinition { Id = "faux-1", ContextWindow = 100 } },
        }));
        var (loop, _, events, facts) = TestLoop.Create(systemPrompt: "", models: port);
        var strategy = new GatedCompactionStrategy();
        loop.Compactor.SetStrategy(strategy);

        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);

        // 第一次 run：20 token 左右 → ContextPercent 50；打开自动压缩。
        port.Faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage(new string('b', 100))) });
        var run1 = await loop.RunAsync(new UserTrigger(new string('a', 100)), CancellationToken.None);
        Assert.Equal(RunStatus.Completed, run1.Status);
        Assert.True(loop.SetAutoCompactionEnabled(true));

        // 第二次 run：⑧ 触发自动压缩，策略的 SummarizeAsync 挂起。
        port.Faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage(new string('d', 100))) });
        var run2Task = loop.RunAsync(new UserTrigger(new string('c', 100)), CancellationToken.None);
        await strategy.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        // 自动压缩中（run 仍持门）：注入进队列，尚未落 entry。
        await loop.InjectMessageAsync(
            new InjectedMessage("压缩期注入", "yaolao.auto-compact"), CancellationToken.None);
        Assert.Equal(1, loop.State.Status.PendingInjectedCount);
        Assert.DoesNotContain(facts.Index.Path.OfType<CustomMessageEntry>(), e => e.CustomType == "yaolao.auto-compact");

        strategy.Release();
        var run2 = await run2Task.WaitAsync(TimeSpan.FromSeconds(5));
        events.Drain();

        Assert.Equal(RunStatus.Completed, run2.Status);
        Assert.Equal(0, loop.State.Status.PendingInjectedCount);
        Assert.Equal(0, loop.State.Status.PendingMessageCount);
        Assert.True(loop.State.Status.IsIdle);

        var path = facts.Index.Path;
        var compaction = path.Select((e, i) => (e, i)).Single(x => x.e is CompactionEntry);
        var custom = path.Select((e, i) => (e, i))
            .Single(x => x.e is CustomMessageEntry c && c.CustomType == "yaolao.auto-compact");
        Assert.True(custom.i > compaction.i, "自动压缩后 flush 的 custom_message 应在 compaction entry 之后");
        Assert.Contains(seen, e => e.Kind == AgentSessionEventKind.MessageInjected
            && e.Payload is MessageInjectedPayload p && p.CustomType == "yaolao.auto-compact");
    }

    /// <summary>Finding 2b：忙时并发入队与 flush 交错时，<c>PendingInjectedCount</c> 不能被旧快照写回成 1（队列已空却计数非 0）。</summary>
    [Fact]
    public async Task Concurrent_busy_inject_and_flush_never_leave_a_stale_pending_count()
    {
        var faux = new FauxProvider();
        var port = new FauxModelPort(faux);
        var gate = new GatedResolveTool("gate");
        var (loop, _, _, facts) = TestLoop.Create(systemPrompt: "", models: port, tools: new ITool[] { gate });
        _ = facts;

        faux.SetResponses(new[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(
                new ContentBlock[] { Faux.ToolCall("gate", new JsonObject(), "call-gate") }, StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });

        var runTask = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        await gate.Entered.WaitAsync(TimeSpan.FromSeconds(5));   // 工具在飞：run 持门

        // 门被 run 占着：4 个 worker 并发「忙时入队 + flush」，撞计数读写的交错窗口。
        const int workers = 4;
        const int iterations = 30;
        var workersTasks = Enumerable.Range(0, workers).Select(w => Task.Run(async () =>
        {
            for (var i = 0; i < iterations; i++)
            {
                await loop.InjectMessageAsync(new InjectedMessage("m" + w + "-" + i, "yaolao.race"), CancellationToken.None)
                    .ConfigureAwait(false);
                await loop.FlushPendingInjectedAsync().ConfigureAwait(false);
            }
        })).ToArray();
        await Task.WhenAll(workersTasks);

        gate.Release();
        var result = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Completed, result.Status);

        // 收尾空队列 flush：旧实现在空队列早退时不会把计数写回 0（陈旧 1 会一直留着）。
        await loop.FlushPendingInjectedAsync();
        await loop.FlushPendingInjectedAsync();
        Assert.Equal(0, loop.State.Status.PendingInjectedCount);
        Assert.Equal(0, loop.State.Status.PendingMessageCount);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await loop.WaitForIdleAsync(cts.Token);   // 计数若卡在非 0，这里会超时
        Assert.True(loop.State.Status.IsIdle);
    }

    /// <summary>Finding 3 回归（Compact finally）：放门后 flush 抛异常必须被吞掉记诊断——不能盖过压缩的原始异常，
    /// 也不能跳过 <c>PumpInjectedTurns</c>（待起一轮仍要起步）；未写出的注入消息保留在队列并计数。</summary>
    [Fact]
    public async Task Compact_flush_failure_does_not_mask_original_exception_and_still_pumps_trigger_turns()
    {
        var store = new FailOnCustomMessageTextStore("fail-msg");
        var faux = new FauxProvider();
        var port = new FauxModelPort(faux);
        var (loop, _, events, facts) = TestLoop.Create(store: store, models: port);
        await facts.AppendAsync(new MessageEntry
        {
            Message = new UserMessage { Content = MessageContent.From("hi"), Timestamp = 1 },
        }, CancellationToken.None);
        loop.MarkOpened();
        loop.Compactor.SetStrategy(new InjectThenThrowCompactionStrategy(loop));

        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);
        faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("触发的回包")) });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => loop.CompactAsync(CompactionMode.AfterRun, null, CancellationToken.None));
        Assert.Equal("plan boom", ex.Message);   // 原始异常没被 finally 里的 IOException 盖掉

        // flush 异常记诊断；未写出的注入保留。
        Assert.Contains(facts.Diagnostics, d => d.Message == "注入队列落盘失败：IOException");
        Assert.Equal(1, loop.State.Status.PendingInjectedCount);
        Assert.Equal(1, loop.State.Status.PendingMessageCount);
        Assert.DoesNotContain(facts.Index.Path.OfType<CustomMessageEntry>(), e => e.CustomType == "yaolao.fail");

        // 待起一轮的标记没有被跳过：后台 InjectedTrigger 一轮真的开跑。
        await WaitUntilAsync(() => faux.State.CallCount == 1, "压缩 finally 仍 Pump 待起一轮");
        var deadline = Stopwatch.StartNew();
        while (deadline.ElapsedMilliseconds < 5000)
        {
            events.Drain();
            if (seen.Any(e => e.Kind == AgentSessionEventKind.RunStarted)) break;
            await Task.Delay(10);
        }

        var run = Assert.Single(seen.Where(e => e.Kind == AgentSessionEventKind.RunStarted)
            .Select(e => Assert.IsType<RunStartedPayload>(e.Payload)));
        Assert.Equal(TriggerKind.Injected, run.Trigger.Kind);
        Assert.Equal("yaolao.trigger", Assert.IsType<InjectedTrigger>(run.Trigger).CustomType);
    }
}
