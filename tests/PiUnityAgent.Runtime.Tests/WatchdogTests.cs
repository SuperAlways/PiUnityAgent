using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

// P5.9 Task 5：看门狗（spec §4.6 / §7.2-10 / T15–T17）。
// Watchdog.Decide 纯函数表；Supervisor.Evaluate 的 watchdogAbandoned 优先级 0 与 GetHealth 的 HealthChanged 差分；
// AgentLoop.WatchdogTick（并发只一次 abort、ThreadDeath → GiveUp FatalError、Completed 重置、Idle/closing/disposed no-op）；
// AgentSession.OnFrame 把 nowTicks 透传给 WatchdogTick。
public sealed class WatchdogTests
{
    private const string Key = "k";

    private static long Ticks(double seconds) => (long)(seconds * Stopwatch.Frequency);

    private static AgentSessionOptions Options(string key = Key) => new(key, "sys", Array.Empty<ITool>())
    {
        Model = new ModelOptions { Default = new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId) },
    };

    private static async Task<AgentSession> NewSessionAsync(
        FauxProvider? faux = null, IFileStore? files = null, PiSettings? settings = null, string key = Key)
    {
        var runtime = TestModelRuntime.ForFaux(faux ?? new FauxProvider());
        var host = new TestHost(files ?? new MemoryFileStore());
        return (AgentSession)await AgentSessionFactory.BuildAsync(
            key, Options(key), "w1", host, trace: null, CancellationToken.None, runtime, settings);
    }

    private static async Task DisposeAsync(AgentSession session)
        => await ((IAsyncDisposable)session).DisposeAsync();

    private static async Task DrainAsync(EventDispatcher events)
    {
        while (events.Drain(64) > 0) { }
        await Task.CompletedTask;
    }

    private static AgentLoop LoopOf(AgentSession session)
        => (AgentLoop)typeof(AgentSession)
            .GetField("_loop", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(session)!;

    /// <summary>与 <c>Supervisor.SinceLastHeartbeatMs</c> / <c>Watchdog</c> 同公式的独立副本：测试自己算期望 ms。</summary>
    private static int MsBetween(long lastHeartbeatTicks, long nowTicks)
    {
        if (lastHeartbeatTicks == 0) return 0;
        var elapsed = nowTicks - lastHeartbeatTicks;
        if (elapsed <= 0) return 0;
        var frequency = Stopwatch.Frequency;
        if (frequency <= 0) return 0;
        var wholeSeconds = elapsed / frequency;
        if (wholeSeconds > int.MaxValue / 1000) return int.MaxValue;
        var remainder = elapsed % frequency;
        var ms = wholeSeconds * 1000 + remainder * 1000 / frequency;
        return ms > int.MaxValue ? int.MaxValue : (int)ms;
    }

    private static long StaleNow(long lastHeartbeatTicks)
        => lastHeartbeatTicks + 30_000L * Stopwatch.Frequency / 1000 + Stopwatch.Frequency / 1000;

    // ═══════════════════════════════════════════════════════════════════
    // T15：Watchdog.Decide 纯函数表
    // ═══════════════════════════════════════════════════════════════════

    [Fact]
    public void T15_watchdog_decide_table()
    {
        var policy = new HealthPolicy { HeartbeatTimeout = TimeSpan.FromSeconds(30), MaxRestarts = 3 };
        var freq = Stopwatch.Frequency;
        var heartbeat = Ticks(1000);
        var staleNow = StaleNow(heartbeat);                                  // elapsed 30001ms
        var boundaryNow = heartbeat + 30_000L * freq / 1000;                 // 恰好 30000ms

        // null 入参 → ArgumentNullException。
        Assert.Throws<ArgumentNullException>(() => Watchdog.Decide(null!, policy, 0, staleNow));
        Assert.Throws<ArgumentNullException>(() => Watchdog.Decide(new AgentStatus(), null!, 0, staleNow));

        // Idle（即使心跳过期）→ None。
        Assert.Equal(WatchdogAction.None, Watchdog.Decide(
            new AgentStatus { Phase = AgentPhase.Idle, LastHeartbeatTicks = heartbeat }, policy, 0, staleNow));

        // 心跳 0（还没开始过）→ None，任何 Phase。
        Assert.Equal(WatchdogAction.None, Watchdog.Decide(
            new AgentStatus { Phase = AgentPhase.ToolRunning, LastHeartbeatTicks = 0 }, policy, 0, staleNow));

        // 非空闲、心跳未过期 → None。
        Assert.Equal(WatchdogAction.None, Watchdog.Decide(
            new AgentStatus { Phase = AgentPhase.ToolRunning, LastHeartbeatTicks = heartbeat }, policy, 0, heartbeat + Ticks(29.999)));

        // 边界：elapsedMs == timeout 不算超时（严格 >）→ None。
        Assert.Equal(WatchdogAction.None, Watchdog.Decide(
            new AgentStatus { Phase = AgentPhase.ToolRunning, LastHeartbeatTicks = heartbeat }, policy, 3, boundaryNow));

        // 超时 1ms 且 restarts < MaxRestarts → Restart。
        Assert.Equal(WatchdogAction.Restart, Watchdog.Decide(
            new AgentStatus { Phase = AgentPhase.ToolRunning, LastHeartbeatTicks = heartbeat }, policy, 0, staleNow));
        Assert.Equal(WatchdogAction.Restart, Watchdog.Decide(
            new AgentStatus { Phase = AgentPhase.ToolRunning, LastHeartbeatTicks = heartbeat }, policy, 2, staleNow));

        // restarts >= MaxRestarts → GiveUp。
        Assert.Equal(WatchdogAction.GiveUp, Watchdog.Decide(
            new AgentStatus { Phase = AgentPhase.ToolRunning, LastHeartbeatTicks = heartbeat }, policy, 3, staleNow));
        Assert.Equal(WatchdogAction.GiveUp, Watchdog.Decide(
            new AgentStatus { Phase = AgentPhase.ToolRunning, LastHeartbeatTicks = heartbeat }, policy, 4, staleNow));

        // 任意非 Idle 阶段同一口径（WaitingMainThread / Streaming 一视同仁）。
        Assert.Equal(WatchdogAction.Restart, Watchdog.Decide(
            new AgentStatus { Phase = AgentPhase.WaitingMainThread, LastHeartbeatTicks = heartbeat }, policy, 0, staleNow));
        Assert.Equal(WatchdogAction.Restart, Watchdog.Decide(
            new AgentStatus { Phase = AgentPhase.Streaming, LastHeartbeatTicks = heartbeat }, policy, 0, staleNow));

        // MaxRestarts = 0 → 卡死即 GiveUp（restartsUsed 0 也不许 Restart）。
        var noRestarts = policy with { MaxRestarts = 0 };
        Assert.Equal(WatchdogAction.GiveUp, Watchdog.Decide(
            new AgentStatus { Phase = AgentPhase.ToolRunning, LastHeartbeatTicks = heartbeat }, noRestarts, 0, staleNow));

        // MaxRestarts 为负同样按 0 夹 → GiveUp。
        var negativeRestarts = policy with { MaxRestarts = -1 };
        Assert.Equal(WatchdogAction.GiveUp, Watchdog.Decide(
            new AgentStatus { Phase = AgentPhase.ToolRunning, LastHeartbeatTicks = heartbeat }, negativeRestarts, 0, staleNow));

        // Idle / 心跳 0 在 MaxRestarts = 0 下仍是 None。
        Assert.Equal(WatchdogAction.None, Watchdog.Decide(new AgentStatus(), noRestarts, 0, staleNow));

        // 时钟回拨（now < last）：elapsed 夹 0 → None。
        Assert.Equal(WatchdogAction.None, Watchdog.Decide(
            new AgentStatus { Phase = AgentPhase.ToolRunning, LastHeartbeatTicks = heartbeat }, noRestarts, 0, heartbeat - Ticks(10)));
    }

    // ═══════════════════════════════════════════════════════════════════
    // T16：Supervisor 放弃态（优先级 0）与 GetHealth 的 HealthChanged 差分
    // ═══════════════════════════════════════════════════════════════════

    [Fact]
    public async Task T16_supervisor_watchdog_abandoned_precedes_other_issues_and_emits_health_changed_once()
    {
        var policy = new HealthPolicy();
        var heartbeat = Ticks(1000);
        var staleNow = heartbeat + Ticks(31);

        // 直接调 Evaluate：watchdogAbandoned=true 优先级 0——压过 ConsecutiveFailures / Stuck / 隔离 / 崩溃标记 / 丢事件。
        var abandoned = Supervisor.Evaluate(
            new AgentStatus
            {
                Phase = AgentPhase.ToolRunning,
                LastHeartbeatTicks = heartbeat,
                ConsecutiveFailures = 99,
                DroppedEventCount = 5,
            },
            policy,
            unresolvedQuarantineCount: 3,
            crashDetectedAtOpen: true,
            nowTicks: staleNow,
            watchdogAbandoned: true);
        Assert.Equal(HealthVerdict.Faulted, abandoned.Verdict);
        Assert.Equal(HealthIssue.RepeatedFailure, abandoned.Issue);
        Assert.Equal("看门狗已放弃自动恢复（重启次数超限）", abandoned.Detail);
        Assert.True(abandoned.SinceLastHeartbeatMs >= 30000);

        // 同输入 watchdogAbandoned 缺省 false → 仍走既有优先级（连续失败）。
        var normal = Supervisor.Evaluate(
            new AgentStatus { Phase = AgentPhase.ToolRunning, LastHeartbeatTicks = heartbeat, ConsecutiveFailures = 99 },
            policy, 3, true, staleNow);
        Assert.Equal(HealthVerdict.Faulted, normal.Verdict);
        Assert.Equal(HealthIssue.RepeatedFailure, normal.Issue);
        Assert.Equal("连续失败 99 次", normal.Detail);

        // 会话级：SetWatchdogAbandoned(true) 不进 AgentStatus；GetHealthAsync 给出放弃态且只发一次 HealthChanged。
        var session = await NewSessionAsync();
        try
        {
            var loop = LoopOf(session);
            var state = loop.State;
            Assert.False(state.IsWatchdogAbandoned);
            Assert.Equal(HealthVerdict.Healthy, (await session.GetHealthAsync(CancellationToken.None)).Verdict);

            var seen = new List<AgentSessionEvent>();
            using var sub = session.Subscribe(seen.Add, new[] { AgentSessionEventKind.HealthChanged });
            await DrainAsync(session.Dispatcher);
            Assert.Empty(seen);

            var statusBefore = state.Status;
            state.SetWatchdogAbandoned(true);
            Assert.True(state.IsWatchdogAbandoned);
            Assert.Same(statusBefore, state.Status);   // 只存私有标志：Status 快照不换引用

            state.SetWatchdogAbandoned(true);          // 同值早退
            Assert.True(state.IsWatchdogAbandoned);

            var report = await session.GetHealthAsync(CancellationToken.None);
            Assert.Equal(HealthVerdict.Faulted, report.Verdict);
            Assert.Equal(HealthIssue.RepeatedFailure, report.Issue);
            Assert.Equal("看门狗已放弃自动恢复（重启次数超限）", report.Detail);

            await DrainAsync(session.Dispatcher);
            var evt = Assert.Single(seen);
            Assert.Equal(AgentSessionEventKind.HealthChanged, evt.Kind);
            Assert.Equal(report, Assert.IsType<HealthReport>(evt.Payload));

            // 同一判定再调一次：不重复发事件。
            var again = await session.GetHealthAsync(CancellationToken.None);
            Assert.Equal(report, again);
            await DrainAsync(session.Dispatcher);
            Assert.Single(seen);

            // 清除放弃标记 → 回到 Healthy，差分再发一条。
            state.SetWatchdogAbandoned(false);
            Assert.False(state.IsWatchdogAbandoned);
            var cleared = await session.GetHealthAsync(CancellationToken.None);
            Assert.Equal(HealthVerdict.Healthy, cleared.Verdict);
            await DrainAsync(session.Dispatcher);
            Assert.Equal(2, seen.Count);
        }
        finally
        {
            await DisposeAsync(session);
        }
    }

    // ═══════════════════════════════════════════════════════════════════
    // T17：WatchdogTick 循环——并发只一次、ThreadDeath → GiveUp FatalError、Completed 重置、no-op
    // ═══════════════════════════════════════════════════════════════════

    [Fact]
    public async Task T17_watchdog_tick_aborts_once_records_thread_death_and_gives_up_at_max_restarts()
    {
        var faux = new FauxProvider();
        faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("hi")) });
        var settings = new PiSettings
        {
            HealthPolicy = new HealthPolicy { MaxRestarts = 2, HeartbeatTimeout = TimeSpan.FromSeconds(30) },
        };
        var store = new GatedWriteStore();
        var session = await NewSessionAsync(faux, store, settings);
        try
        {
            var loop = LoopOf(session);
            var state = loop.State;

            // Idle（心跳 0）：tick 为 no-op —— 直接返回 Task.CompletedTask、不写崩溃记录。
            Assert.Same(Task.CompletedTask, loop.WatchdogTick(Ticks(3600)));
            Assert.Empty(await session.GetCrashesAsync(CancellationToken.None));

            // 卡死 Status：Phase=ToolRunning、心跳在 30000ms + 1ms 之前。
            state.SetPhase(AgentPhase.ToolRunning);
            var last = state.Status.LastHeartbeatTicks;
            var staleNow = StaleNow(last);
            var expectedMs = MsBetween(last, staleNow);
            Assert.Equal(30001, expectedMs);
            var expectedMessage = "看门狗判定卡死：Phase=ToolRunning，已 " + expectedMs + "ms 未心跳";

            // 并发两次 tick：第一次的后台任务先卡在 crashes.json 写入上（保证在飞），
            // 第二次看到 _watchdogAbortInFlight == 1 → 不排第二次 abort、不再增记录。
            store.GateNextCrashWrite();
            var t1 = loop.WatchdogTick(staleNow);
            await store.CrashWriteEntered.WaitAsync(TimeSpan.FromSeconds(5));
            var t2 = loop.WatchdogTick(staleNow);
            Assert.Same(Task.CompletedTask, t2);
            store.ReleaseCrashWrite();
            await Task.WhenAll(t1, t2).WaitAsync(TimeSpan.FromSeconds(5));

            var first = Assert.Single(await session.GetCrashesAsync(CancellationToken.None));
            Assert.Equal(CrashKind.ThreadDeath, first.Kind);
            Assert.Equal(Key, first.SessionKey);
            Assert.Null(first.Stack);
            Assert.Equal(expectedMessage, first.Message);
            Assert.StartsWith("看门狗判定卡死：Phase=ToolRunning，已 ", first.Message);
            Assert.EndsWith("ms 未心跳", first.Message);

            // restartsUsed = 1 < 2 → 第二次 Restart：再记一条 ThreadDeath。
            await loop.WatchdogTick(staleNow).WaitAsync(TimeSpan.FromSeconds(5));
            var afterSecond = await session.GetCrashesAsync(CancellationToken.None);
            Assert.Equal(2, afterSecond.Count);
            Assert.All(afterSecond, r => Assert.Equal(CrashKind.ThreadDeath, r.Kind));

            // restartsUsed = 2 >= 2 → GiveUp：置 abandoned + 一条 FatalError（精确消息）。
            Assert.False(state.IsWatchdogAbandoned);
            await loop.WatchdogTick(staleNow).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(state.IsWatchdogAbandoned);
            var afterGiveUp = await session.GetCrashesAsync(CancellationToken.None);
            Assert.Equal(3, afterGiveUp.Count);
            var fatal = afterGiveUp[2];
            Assert.Equal(CrashKind.FatalError, fatal.Kind);
            Assert.Equal(Key, fatal.SessionKey);
            Assert.Null(fatal.Stack);
            Assert.Equal("看门狗已放弃自动恢复：重启次数超限（2）", fatal.Message);

            // 再 tick：abandoned 早退 —— 不增记录、不再排 abort。
            Assert.Same(Task.CompletedTask, loop.WatchdogTick(staleNow));
            Assert.Equal(3, (await session.GetCrashesAsync(CancellationToken.None)).Count);

            // Completed 重置：成功 run → abandoned 清除、_watchdogRestarts 归 0、_watchdogGiveUpClaimed 归 0。
            var run = await session.RunAsync(new UserTrigger("hi"), CancellationToken.None);
            Assert.Equal(RunStatus.Completed, run.Status);
            Assert.False(state.IsWatchdogAbandoned);
            Assert.Equal(AgentPhase.Idle, state.Status.Phase);

            // 再卡死一次：_watchdogRestarts == 0 < 2 → 回到 Restart 语义（新增一条 ThreadDeath），而不是直接 GiveUp。
            state.SetPhase(AgentPhase.ToolRunning);
            var staleNow2 = StaleNow(state.Status.LastHeartbeatTicks);
            await loop.WatchdogTick(staleNow2).WaitAsync(TimeSpan.FromSeconds(5));
            var afterReset = await session.GetCrashesAsync(CancellationToken.None);
            Assert.Equal(4, afterReset.Count);
            Assert.Equal(CrashKind.ThreadDeath, afterReset[3].Kind);
            Assert.False(state.IsWatchdogAbandoned);

            // Closing：开始关闸之后 tick 为 no-op（不抛、无新记录）。
            session.BeginClosing();
            Assert.Same(Task.CompletedTask, loop.WatchdogTick(staleNow2));
            Assert.Equal(4, (await session.GetCrashesAsync(CancellationToken.None)).Count);
        }
        finally
        {
            await DisposeAsync(session);
        }
    }

    [Fact]
    public async Task T17b_watchdog_tick_after_dispose_is_noop()
    {
        var store = new MemoryFileStore();
        var session = await NewSessionAsync(files: store);
        var loop = LoopOf(session);

        // 先把 Status 置成卡死形态——确保 no-op 来自 disposed 守卫而不是 Idle。
        loop.State.SetPhase(AgentPhase.ToolRunning);
        var staleNow = StaleNow(loop.State.Status.LastHeartbeatTicks);

        await DisposeAsync(session);

        var task = loop.WatchdogTick(staleNow);
        Assert.Same(Task.CompletedTask, task);
        Assert.Empty(await loop.CrashLog.ReadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task OnFrame_drives_watchdog_tick_with_now_ticks()
    {
        var store = new GatedWriteStore();
        var session = await NewSessionAsync(files: store);
        try
        {
            var loop = LoopOf(session);
            var state = loop.State;
            state.SetPhase(AgentPhase.ToolRunning);
            var last = state.Status.LastHeartbeatTicks;
            var staleNow = StaleNow(last);
            var expectedMs = MsBetween(last, staleNow);

            store.GateNextCrashWrite();
            session.OnFrame(staleNow);
            await store.CrashWriteEntered.WaitAsync(TimeSpan.FromSeconds(5));
            store.ReleaseCrashWrite();
            await store.CrashWriteFinished.WaitAsync(TimeSpan.FromSeconds(5));

            var crash = Assert.Single(await session.GetCrashesAsync(CancellationToken.None));
            Assert.Equal(CrashKind.ThreadDeath, crash.Kind);
            Assert.Equal(Key, crash.SessionKey);
            Assert.Equal("看门狗判定卡死：Phase=ToolRunning，已 " + expectedMs + "ms 未心跳", crash.Message);
        }
        finally
        {
            await DisposeAsync(session);
        }
    }

    /// <summary>包一层 <see cref="MemoryFileStore"/>：可按需把 <c>crashes.json</c> 的整份写卡住，让并发 tick 的先后可确定。</summary>
    private sealed class GatedWriteStore : IFileStore
    {
        private readonly MemoryFileStore _inner = new MemoryFileStore();
        private readonly TaskCompletionSource<bool> _entered =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _release =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _finished =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _gateNext;

        internal Task CrashWriteEntered => _entered.Task;
        internal Task CrashWriteFinished => _finished.Task;

        internal void GateNextCrashWrite() => Interlocked.Exchange(ref _gateNext, 1);

        internal void ReleaseCrashWrite() => _release.TrySetResult(true);

        public Task<bool> ExistsAsync(string relativePath, CancellationToken ct)
            => _inner.ExistsAsync(relativePath, ct);

        public Task<string?> ReadAllTextAsync(string relativePath, CancellationToken ct)
            => _inner.ReadAllTextAsync(relativePath, ct);

        public Task AppendLineAsync(string relativePath, string line, CancellationToken ct)
            => _inner.AppendLineAsync(relativePath, line, ct);

        public Task FlushAsync(string relativePath, CancellationToken ct)
            => _inner.FlushAsync(relativePath, ct);

        public async Task WriteAllTextAsync(string relativePath, string content, CancellationToken ct)
        {
            if (string.Equals(relativePath, CrashLog.RelativePath, StringComparison.Ordinal)
                && Interlocked.Exchange(ref _gateNext, 0) == 1)
            {
                _entered.TrySetResult(true);
                await _release.Task.ConfigureAwait(false);
                await _inner.WriteAllTextAsync(relativePath, content, ct).ConfigureAwait(false);
                _finished.TrySetResult(true);
                return;
            }

            await _inner.WriteAllTextAsync(relativePath, content, ct).ConfigureAwait(false);
        }

        public Task<IReadOnlyList<string>> ListFilesAsync(string relativeDir, string searchPattern, CancellationToken ct)
            => _inner.ListFilesAsync(relativeDir, searchPattern, ct);

        public Task DeleteAsync(string relativePath, CancellationToken ct)
            => _inner.DeleteAsync(relativePath, ct);

        public IAsyncEnumerable<string> ReadLinesAsync(string relativePath, CancellationToken ct)
            => _inner.ReadLinesAsync(relativePath, ct);
    }
}
