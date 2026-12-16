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
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Types;
using Xunit;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>T61（P5.8 Task 9）：<c>AbortAsync</c> 的完整报告——重试 / 压缩 / 写入 / 超时隔离（spec §4.10 / §9.1）。</summary>
public sealed class AbortReportTests
{
    private const string QuarantineReason = "Abort 超时：工具未在期限内收口";

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("条件超时");
            await Task.Delay(2);
        }
    }

    private static async Task DrainAsync(EventDispatcher events)
    {
        while (events.Drain(64) > 0) { }
        await Task.CompletedTask;
    }

    private static FauxResponseStep Error(string message)
        => new FauxResponseStep.Response(Faux.AssistantMessage("", StopReason.Error, message));

    private static FauxResponseStep ToolCallStep(string toolName, string callId, JsonObject args)
        => new FauxResponseStep.Response(Faux.AssistantMessage(
            new ContentBlock[] { Faux.ToolCall(toolName, args, callId) }, StopReason.ToolUse));

    /// <summary>常驻摘要工厂：等取消令牌，直到被 abort（与 CompactionTests 同款）。</summary>
    private static FauxResponseStep GatedSummary()
        => new FauxResponseStep.Factory(async (_, opts, _, _) =>
        {
            await Task.Delay(Timeout.Infinite, opts!.CancellationToken).ConfigureAwait(false);
            return Faux.AssistantMessage("永远到不了");
        });

    private static async Task SeedAsync(SessionFacts facts)
    {
        Task<SessionEntry> UserAsync(string text) => facts.AppendAsync(new MessageEntry { Message = new UserMessage { Content = MessageContent.From(text), Timestamp = 1 } }, CancellationToken.None);
        Task<SessionEntry> AssistantAsync(string text) => facts.AppendAsync(new MessageEntry { Message = Faux.AssistantMessage(text) }, CancellationToken.None);
        await UserAsync(new string('a', 40));
        await AssistantAsync(new string('b', 40));
        await UserAsync(new string('c', 40));
        await AssistantAsync(new string('d', 40));
    }

    /// <summary>没先跑过 run 时 Status.ContextWindow 是 0 → 预算走兜底 20000；先按 ⑤ 的口径立窗口。</summary>
    private static void PrimeWindow(AgentLoop loop) => loop.State.SetModel("faux-1", "faux", 128_000);

    private static PiSettings ShortAbortTimeout(int milliseconds = 200)
        => new PiSettings { HealthPolicy = new HealthPolicy { AbortTimeout = TimeSpan.FromMilliseconds(milliseconds) } };

    [Fact]
    public async Task T61a_abort_reports_stopped_retry()
    {
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (loop, port, events, _) = TestLoop.Create(
            settings: new PiSettings { RetryPolicy = new RetryPolicy { MaxAttempts = 3 } },
            retryDelay: async (_, ct) =>
            {
                entered.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            });
        port.Faux.SetResponses(new[] { Error("429 rate limit exceeded"), new FauxResponseStep.Response(Faux.AssistantMessage("never")) });
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);

        var runTask = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        var reached = await Task.WhenAny(entered.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(entered.Task, reached);
        Assert.True(loop.State.Status.IsRetrying);

        var report = await loop.AbortAsync();
        var result = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        await DrainAsync(events);

        Assert.True(report.StoppedRun);
        Assert.True(report.StoppedRetry);
        Assert.False(report.StoppedCompaction);
        Assert.Equal(0, report.WaitedWriteCount);
        Assert.True(report.WaitedMs >= 0);
        Assert.Null(report.QuarantineId);
        Assert.Equal(RunStatus.Aborted, result.Status);
        Assert.Contains(seen, e => e.Kind == AgentSessionEventKind.RunEnded
            && e.Payload is RunResult ended && ended.Status == RunStatus.Aborted);
    }

    [Fact]
    public async Task T61b_abort_stops_running_compaction_and_reports_stopped_compaction()
    {
        var (loop, port, events, facts) = TestLoop.Create();
        PrimeWindow(loop);
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);
        await SeedAsync(facts);
        port.Faux.SetResponses(new[] { GatedSummary() });

        var compactTask = loop.CompactAsync(CompactionMode.AfterRun, new CompactionParameters(TargetRatio: 0.0001f), CancellationToken.None);
        await WaitUntilAsync(() => loop.State.Status.IsCompacting);
        Assert.False(loop.State.Status.IsRetrying);

        var report = await loop.AbortAsync();
        var compactResult = await compactTask.WaitAsync(TimeSpan.FromSeconds(5));
        await DrainAsync(events);

        // 压缩在跑时没有活跃 run：仍要报 StoppedCompaction（不能因 active 为空就早退）。
        Assert.False(report.StoppedRun);
        Assert.True(report.StoppedCompaction);
        Assert.False(report.StoppedRetry);
        Assert.Equal(0, report.WaitedWriteCount);
        Assert.Equal(0, report.WaitedMs);
        Assert.Null(report.QuarantineId);
        Assert.Equal(CompactionStatus.Cancelled, compactResult.Status);
        Assert.False(loop.State.Status.IsCompacting);
        Assert.Contains(seen, e => e.Kind == AgentSessionEventKind.CompactionEnded
            && e.Payload is CompactionResult ended && ended.Status == CompactionStatus.Cancelled);
        Assert.DoesNotContain(facts.Index.Path, e => e is CompactionEntry);
    }

    [Fact]
    public async Task T61b_abort_stops_compaction_queued_on_the_gate()
    {
        var tool = new HoldingTool("gate", SideEffectKind.Idempotent, honorCancellation: true);
        var (loop, port, events, facts) = TestLoop.Create(tools: new ITool[] { tool });
        PrimeWindow(loop);
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);

        port.Faux.SetResponses(new[]
        {
            ToolCallStep("gate", "call-gate", new JsonObject()),
            new FauxResponseStep.Response(Faux.AssistantMessage("第二轮不应到达")),
        });

        var runTask = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        await tool.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        // 压缩请求排队等门：此刻不在压缩（IsCompacting == false），但有等门中的请求（HasPendingRequests）。
        var compactTask = loop.CompactAsync(CompactionMode.AfterRun, new CompactionParameters(TargetRatio: 0.0001f), CancellationToken.None);
        Assert.False(loop.State.Status.IsCompacting);
        Assert.True(loop.Compactor.HasPendingRequests);
        Assert.False(compactTask.IsCompleted);

        var report = await loop.AbortAsync();
        var compactResult = await compactTask.WaitAsync(TimeSpan.FromSeconds(5));
        var runResult = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        await DrainAsync(events);

        Assert.True(report.StoppedRun);
        Assert.True(report.StoppedCompaction);
        Assert.False(report.StoppedRetry);
        Assert.Equal(CompactionStatus.Cancelled, compactResult.Status);
        Assert.Equal(RunStatus.Aborted, runResult.Status);
        Assert.False(loop.State.Status.IsCompacting);
        Assert.False(loop.Compactor.HasPendingRequests);
        Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.CompactionStarted);
        Assert.DoesNotContain(facts.Index.Path, e => e is CompactionEntry);
    }

    [Fact]
    public async Task T61c_abort_with_in_flight_accumulative_write_quarantines_after_timeout()
    {
        var tool = new HoldingTool("give", SideEffectKind.Accumulative, honorCancellation: false);
        var (loop, port, _, facts) = TestLoop.Create(tools: new ITool[] { tool }, settings: ShortAbortTimeout());
        port.Faux.SetResponses(new[]
        {
            ToolCallStep("give", "call-1", new JsonObject { ["amount"] = 1 }),
            new FauxResponseStep.Response(Faux.AssistantMessage("never")),
        });

        var runTask = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        await tool.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        var report = await loop.AbortAsync();

        Assert.True(report.StoppedRun);
        Assert.False(report.StoppedCompaction);
        Assert.False(report.StoppedRetry);
        Assert.Equal(1, report.WaitedWriteCount);
        Assert.Equal("call-1", report.QuarantineId);
        Assert.True(report.WaitedMs >= 0);

        var quarantine = Assert.Single(facts.Index.Path.OfType<CustomEntry>(), c => c.CustomType == Quarantine.ToolQuarantineType);
        var data = Assert.IsType<JsonObject>(quarantine.Data);
        Assert.Equal("call-1", data["inputId"]!.GetValue<string>());
        Assert.Equal("call-1", data["toolCallId"]!.GetValue<string>());
        Assert.Equal("give", data["tool"]!.GetValue<string>());
        Assert.Equal(1, data["args"]!["amount"]!.GetValue<int>());
        Assert.Equal(QuarantineReason, data["reason"]!.GetValue<string>());
        Assert.Equal(1, loop.State.Status.UnresolvedQuarantineCount);

        // 放行挂起的工具，让 run 收尾（忽略取消的工具最终仍回来 → run 在下一个取消检查点走 Aborted）。
        tool.Release();
        var result = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Aborted, result.Status);
    }

    [Fact]
    public async Task T61c_abort_with_in_flight_write_that_finishes_in_time_leaves_no_quarantine()
    {
        var tool = new HoldingTool("give", SideEffectKind.Accumulative, honorCancellation: true);
        var (loop, port, _, facts) = TestLoop.Create(tools: new ITool[] { tool }, settings: ShortAbortTimeout());
        port.Faux.SetResponses(new[] { ToolCallStep("give", "call-1", new JsonObject { ["amount"] = 1 }) });

        var runTask = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        await tool.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        var report = await loop.AbortAsync();
        var result = await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(report.StoppedRun);
        Assert.False(report.StoppedCompaction);
        Assert.False(report.StoppedRetry);
        Assert.Equal(1, report.WaitedWriteCount);
        Assert.Null(report.QuarantineId);
        Assert.Equal(RunStatus.Aborted, result.Status);
        Assert.DoesNotContain(facts.Index.Path.OfType<CustomEntry>(), c => c.CustomType == Quarantine.ToolQuarantineType);
        Assert.Equal(0, loop.State.Status.UnresolvedQuarantineCount);
    }

    /// <summary>端到端：<see cref="PiSettings.HealthPolicy"/> 经 <see cref="SessionHost"/> → 工厂 → loop 下传，<c>AgentSession.AbortAsync</c> 的超时隔离生效。</summary>
    [Fact]
    public async Task T61c_session_host_forwards_health_policy_abort_timeout()
    {
        var tool = new HoldingTool("give", SideEffectKind.Accumulative, honorCancellation: false);
        var port = new FauxModelPort();
        var host = new TestHost();
        var settings = new PiSettings { HealthPolicy = new HealthPolicy { AbortTimeout = TimeSpan.FromMilliseconds(100) } };
        await using var sessionHost = new SessionHost(host, settings, "w1", null, TestModelRuntime.ForFaux(port.Faux, host));
        var options = new AgentSessionOptions("k", "", new ITool[] { tool })
        {
            Model = new ModelOptions { Default = new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId) },
        };
        var session = (AgentSession)await sessionHost.GetOrCreateSessionAsync("k", options, CancellationToken.None);
        port.Faux.SetResponses(new[]
        {
            ToolCallStep("give", "call-1", new JsonObject { ["amount"] = 1 }),
            new FauxResponseStep.Response(Faux.AssistantMessage("never")),
        });

        var runTask = session.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        await tool.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        var report = await session.AbortAsync();

        Assert.True(report.StoppedRun);
        Assert.Equal(1, report.WaitedWriteCount);
        Assert.Equal("call-1", report.QuarantineId);
        Assert.Equal(1, session.Status.UnresolvedQuarantineCount);
        Assert.Single(session.Facts.Index.Path.OfType<CustomEntry>(), c => c.CustomType == Quarantine.ToolQuarantineType);

        tool.Release();
        var result = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Aborted, result.Status);
    }

    [Fact]
    public async Task T61d_abort_with_no_active_run_returns_all_false()
    {
        var (loop, _, _, _) = TestLoop.Create();

        var report = await loop.AbortAsync();

        Assert.Equal(new AbortResult(false, false, false, 0, 0, null), report);
    }
}

/// <summary>测试用工具：进入后挂起（<see cref="Entered"/>）；可配「响应取消令牌」或「忽略取消、等 <see cref="Release"/>」。</summary>
file sealed class HoldingTool : ITool
{
    private readonly TaskCompletionSource<bool> _entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly bool _honorCancellation;

    internal HoldingTool(string name, SideEffectKind sideEffect, bool honorCancellation)
    {
        Name = name;
        SideEffect = sideEffect;
        _honorCancellation = honorCancellation;
    }

    public string Name { get; }
    public string Description => string.Empty;
    public JsonObject Parameters => new JsonObject { ["type"] = "object" };
    public SideEffectKind SideEffect { get; }
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

    internal Task Entered => _entered.Task;
    internal void Release() => _release.TrySetResult(true);

    public JsonNode? PrepareArguments(JsonObject raw) => null;

    public async Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
    {
        _entered.TrySetResult(true);
        if (_honorCancellation)
        {
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (ct.Register(state => ((TaskCompletionSource<bool>)state!).TrySetResult(true), cancelled))
                await Task.WhenAny(_release.Task, cancelled.Task).ConfigureAwait(false);
        }
        else
        {
            await _release.Task.ConfigureAwait(false);
        }

        return new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "done" } } };
    }
}
