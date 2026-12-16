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
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>T51–T55 / T62（P5.8 Task 11）：健康判定、心跳泵、崩溃日志、生命周期事件与 <see cref="PiSettings"/> 下发（spec §4.8 / §9.1）。</summary>
public sealed class HealthCrashTests
{
    private const string Key = "k";

    private static long Ticks(double seconds) => (long)(seconds * Stopwatch.Frequency);

    private static AgentSessionOptions Options(string key = Key) => new(key, "sys", Array.Empty<ITool>())
    {
        Model = new ModelOptions { Default = new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId) },
    };

    private static async Task<AgentSession> NewSessionAsync(
        FauxProvider? faux = null, MemoryFileStore? files = null, PiSettings? settings = null, string key = Key)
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

    // ═══════════════════════════════════════════════════════════════════
    // T51：Supervisor.Evaluate 判定表（四档 + 七 issue 的优先级）
    // ═══════════════════════════════════════════════════════════════════

    [Fact]
    public void T51_health_verdict_table()
    {
        var policy = new HealthPolicy();   // HeartbeatTimeout = 30s、MaxConsecutiveFailures = 3
        var heartbeat = Ticks(1000);
        var staleNow = heartbeat + Ticks(31);   // 距心跳 31 秒（> 30s 阈值）

        // 默认 AgentStatus（Idle、心跳 0）→ Healthy / None，SinceLastHeartbeatMs == 0。
        var healthy = Supervisor.Evaluate(new AgentStatus(), policy, 0, false, Ticks(1000));
        Assert.Equal(HealthVerdict.Healthy, healthy.Verdict);
        Assert.Equal(HealthIssue.None, healthy.Issue);
        Assert.Equal(0, healthy.SinceLastHeartbeatMs);
        Assert.Null(healthy.Detail);

        // Phase=ToolRunning + 心跳过期 → Stuck / NoHeartbeat。
        var stuck = Supervisor.Evaluate(
            new AgentStatus { Phase = AgentPhase.ToolRunning, LastHeartbeatTicks = heartbeat }, policy, 0, false, staleNow);
        Assert.Equal(HealthVerdict.Stuck, stuck.Verdict);
        Assert.Equal(HealthIssue.NoHeartbeat, stuck.Issue);
        Assert.True(stuck.SinceLastHeartbeatMs >= 30000);
        Assert.Contains("Phase=ToolRunning", stuck.Detail);
        Assert.Contains("阈值 30000ms", stuck.Detail);

        // Phase=WaitingMainThread 同条件 → Stuck / MainThreadBlocked。
        var blocked = Supervisor.Evaluate(
            new AgentStatus { Phase = AgentPhase.WaitingMainThread, LastHeartbeatTicks = heartbeat }, policy, 0, false, staleNow);
        Assert.Equal(HealthVerdict.Stuck, blocked.Verdict);
        Assert.Equal(HealthIssue.MainThreadBlocked, blocked.Issue);
        Assert.Contains("Phase=WaitingMainThread", blocked.Detail);

        // 边界：恰好 30 秒不算过期（严格 >）；Idle 不判 Stuck；心跳 0 不判 Stuck。
        var boundary = Supervisor.Evaluate(
            new AgentStatus { Phase = AgentPhase.Streaming, LastHeartbeatTicks = heartbeat }, policy, 0, false, heartbeat + Ticks(30));
        Assert.Equal(HealthVerdict.Healthy, boundary.Verdict);
        var idleStale = Supervisor.Evaluate(
            new AgentStatus { Phase = AgentPhase.Idle, LastHeartbeatTicks = heartbeat }, policy, 0, false, staleNow);
        Assert.Equal(HealthVerdict.Healthy, idleStale.Verdict);
        var noBeat = Supervisor.Evaluate(
            new AgentStatus { Phase = AgentPhase.ToolRunning, LastHeartbeatTicks = 0 }, policy, 0, false, staleNow);
        Assert.Equal(HealthVerdict.Healthy, noBeat.Verdict);
        Assert.Equal(0, noBeat.SinceLastHeartbeatMs);

        // ConsecutiveFailures >= 3 → Faulted / RepeatedFailure；即便同时有隔离 / 崩溃标记 / 丢事件也优先。
        var faulted = Supervisor.Evaluate(
            new AgentStatus { ConsecutiveFailures = 3, DroppedEventCount = 2 }, policy, 4, true, staleNow);
        Assert.Equal(HealthVerdict.Faulted, faulted.Verdict);
        Assert.Equal(HealthIssue.RepeatedFailure, faulted.Issue);
        Assert.Equal("连续失败 3 次", faulted.Detail);

        // 未裁决隔离 → Degraded / UnresolvedQuarantine（优先于崩溃标记 / 事件积压）。
        var quarantined = Supervisor.Evaluate(new AgentStatus { DroppedEventCount = 2 }, policy, 2, true, staleNow);
        Assert.Equal(HealthVerdict.Degraded, quarantined.Verdict);
        Assert.Equal(HealthIssue.UnresolvedQuarantine, quarantined.Issue);
        Assert.Equal("2 条隔离未裁决", quarantined.Detail);

        // 崩溃标记 → Degraded / CrashDetected。
        var crashed = Supervisor.Evaluate(new AgentStatus { DroppedEventCount = 2 }, policy, 0, true, staleNow);
        Assert.Equal(HealthVerdict.Degraded, crashed.Verdict);
        Assert.Equal(HealthIssue.CrashDetected, crashed.Issue);
        Assert.Equal("上次运行留下了崩溃记录", crashed.Detail);

        // DroppedEventCount > 0 → Degraded / EventBacklog。
        var dropped = Supervisor.Evaluate(new AgentStatus { DroppedEventCount = 1 }, policy, 0, false, staleNow);
        Assert.Equal(HealthVerdict.Degraded, dropped.Verdict);
        Assert.Equal(HealthIssue.EventBacklog, dropped.Issue);
        Assert.Equal("事件队列丢弃 1 条", dropped.Detail);
    }

    // ═══════════════════════════════════════════════════════════════════
    // T51b：GetHealthAsync 的 HealthChanged 差分（只在 (Verdict, Issue) 变化时发）
    // ═══════════════════════════════════════════════════════════════════

    [Fact]
    public async Task T51b_get_health_emits_health_changed_only_on_change()
    {
        var session = await NewSessionAsync();
        try
        {
            // 空闲新建：Healthy / None、SinceLastHeartbeatMs == 0；基线就是 (Healthy, None) → 不发 HealthChanged。
            var first = await session.GetHealthAsync(CancellationToken.None);
            Assert.Equal(HealthVerdict.Healthy, first.Verdict);
            Assert.Equal(HealthIssue.None, first.Issue);
            Assert.Equal(0, first.SinceLastHeartbeatMs);
            Assert.Null(first.Detail);

            var seen = new List<AgentSessionEvent>();
            using var sub = session.Subscribe(seen.Add, new[] { AgentSessionEventKind.HealthChanged });
            await DrainAsync(session.Dispatcher);   // 消费打开时入队的 SessionStarted（kinds 过滤，不进 seen）
            Assert.Empty(seen);

            // 预置未裁决 quarantine → Degraded / UnresolvedQuarantine，并发出一条 HealthChanged。
            await session.Facts.AppendAsync(new CustomEntry
            {
                CustomType = Quarantine.ToolQuarantineType,
                Data = new JsonObject
                {
                    ["inputId"] = "q1",
                    ["toolCallId"] = "q1",
                    ["tool"] = "give",
                    ["args"] = null,
                    ["reason"] = "test",
                    ["quarantinedAtUtcTicks"] = 1L,
                },
            }, CancellationToken.None);

            var second = await session.GetHealthAsync(CancellationToken.None);
            Assert.Equal(HealthVerdict.Degraded, second.Verdict);
            Assert.Equal(HealthIssue.UnresolvedQuarantine, second.Issue);
            Assert.Equal("1 条隔离未裁决", second.Detail);

            await DrainAsync(session.Dispatcher);
            var evt = Assert.Single(seen);
            Assert.Equal(AgentSessionEventKind.HealthChanged, evt.Kind);
            Assert.Equal(second, Assert.IsType<HealthReport>(evt.Payload));

            // 同一判定再调一次：不再发事件。
            var third = await session.GetHealthAsync(CancellationToken.None);
            Assert.Equal(second, third);
            await DrainAsync(session.Dispatcher);
            Assert.Single(seen);

            // 补上对应 tool_result → 隔离已闭环 → 回到 Healthy，再次发一条（判定变了）。
            await session.Facts.AppendAsync(new MessageEntry
            {
                Message = new ToolResultMessage
                {
                    ToolCallId = "q1",
                    ToolName = "give",
                    Content = new ContentBlock[] { new TextContent { Text = "ok" } },
                    IsError = false,
                    Timestamp = 2,
                },
            }, CancellationToken.None);

            var back = await session.GetHealthAsync(CancellationToken.None);
            Assert.Equal(HealthVerdict.Healthy, back.Verdict);
            Assert.Equal(HealthIssue.None, back.Issue);
            await DrainAsync(session.Dispatcher);
            Assert.Equal(2, seen.Count);
            Assert.Equal(AgentSessionEventKind.HealthChanged, seen[1].Kind);
            Assert.Equal(back, Assert.IsType<HealthReport>(seen[1].Payload));
        }
        finally
        {
            await DisposeAsync(session);
        }
    }

    // ═══════════════════════════════════════════════════════════════════
    // T52：心跳泵在慢 run 期间推进 LastHeartbeatTicks
    // ═══════════════════════════════════════════════════════════════════

    [Fact]
    public async Task T52_heartbeat_pump_ticks_during_a_slow_run()
    {
        // SessionState.Beat() 直接单测：Beat 后 > 0 且两次递增。
        var direct = new SessionState(Key, new EventDispatcher(Key));
        Assert.Equal(0, direct.Status.LastHeartbeatTicks);
        direct.Beat();
        var beat1 = direct.Status.LastHeartbeatTicks;
        Assert.True(beat1 > 0);
        await Task.Delay(5);
        direct.Beat();
        Assert.True(direct.Status.LastHeartbeatTicks > beat1);

        var faux = new FauxProvider();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        faux.SetResponses(new[]
        {
            new FauxResponseStep.Factory(async (_, _, _, _) =>
            {
                entered.TrySetResult(true);
                await release.Task;
                return Faux.AssistantMessage("ok");
            }),
        });

        // 100ms 阈值 → 泵间隔 = max(50, min(1000, 100/3)) = 50ms。
        var settings = new PiSettings { HealthPolicy = new HealthPolicy { HeartbeatTimeout = TimeSpan.FromMilliseconds(100) } };
        var (loop, _, _, _) = TestLoop.Create(models: new FauxModelPort(faux), settings: settings);
        try
        {
            var runTask = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
            var reached = await Task.WhenAny(entered.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.Same(entered.Task, reached);

            // 请求挂起期间没有 Phase 迁移：LastHeartbeatTicks 只能靠泵推进。
            var t1 = loop.State.Status.LastHeartbeatTicks;
            Assert.True(t1 > 0);
            await Task.Delay(220);
            var t2 = loop.State.Status.LastHeartbeatTicks;
            Assert.True(t2 > t1, "心跳泵在 run 期间应持续推进 LastHeartbeatTicks");

            release.TrySetResult(true);
            var result = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(RunStatus.Completed, result.Status);
        }
        finally
        {
            loop.Dispose();
        }
    }

    // ═══════════════════════════════════════════════════════════════════
    // T53：CrashLog 上限 / 过期 / TakeUnnotified / 坏 JSON / 线格式
    // ═══════════════════════════════════════════════════════════════════

    [Fact]
    public async Task T53_crash_log_limits_and_take_unnotified()
    {
        var files = new MemoryFileStore();
        var log = new CrashLog(files);

        // 缺文件 → 空，不抛。
        Assert.Empty(await log.ReadAsync(CancellationToken.None));

        // RecordAsync：新记录（Guid "N"、Unix ms、Notified=false）。
        var first = await log.RecordAsync(CrashKind.UncaughtException, "e1", "stack-1", "k", CancellationToken.None);
        Assert.NotNull(first);
        Assert.Equal(32, first!.Id.Length);
        Assert.True(first.TimestampUtcTicks > 0);
        Assert.Equal(CrashKind.UncaughtException, first.Kind);
        Assert.Equal("e1", first.Message);
        Assert.Equal("stack-1", first.Stack);
        Assert.Equal("k", first.SessionKey);
        Assert.False(first.Notified);

        // 线格式：host 根 crashes.json、camelCase、kind 字符串枚举。
        Assert.Equal("crashes.json", CrashLog.RelativePath);
        Assert.True(await files.ExistsAsync(CrashLog.RelativePath, CancellationToken.None));
        var raw = files.Snapshot()[CrashLog.RelativePath];
        Assert.Contains("\"timestampUtcTicks\":", raw);
        Assert.Contains("\"kind\":\"UncaughtException\"", raw);
        Assert.Contains("\"sessionKey\":\"k\"", raw);
        Assert.Contains("\"notified\":false", raw);

        // 再记 5 条 → 只留最近 5 条（旧 → 新）。
        for (var i = 2; i <= 6; i++)
            Assert.NotNull(await log.RecordAsync(CrashKind.UncaughtException, "e" + i, null, "k", CancellationToken.None));
        var five = await log.ReadAsync(CancellationToken.None);
        Assert.Equal(new[] { "e2", "e3", "e4", "e5", "e6" }, five.Select(r => r.Message).ToArray());

        // 8 天前的记录：读得出来，但下一次 RecordAsync 时被剔掉（> 7 天）。
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var oldMs = nowMs - (long)TimeSpan.FromDays(8).TotalMilliseconds;
        var recentMs = nowMs - 1000;
        await files.WriteAllTextAsync(
            CrashLog.RelativePath,
            "[{\"id\":\"old\",\"timestampUtcTicks\":" + oldMs + ",\"kind\":\"FatalError\",\"message\":\"old\",\"stack\":null,\"sessionKey\":\"k\",\"notified\":false},"
            + "{\"id\":\"recent\",\"timestampUtcTicks\":" + recentMs + ",\"kind\":\"UncaughtException\",\"message\":\"recent\",\"stack\":null,\"sessionKey\":\"k\",\"notified\":false}]",
            CancellationToken.None);
        Assert.Equal(2, (await log.ReadAsync(CancellationToken.None)).Count);

        var fresh = await log.RecordAsync(CrashKind.FatalError, "fresh", null, null, CancellationToken.None);
        Assert.NotNull(fresh);
        var afterPrune = await log.ReadAsync(CancellationToken.None);
        Assert.Equal(new[] { "recent", "fresh" }, afterPrune.Select(r => r.Message).ToArray());

        // TakeUnnotifiedAsync：返回最新未通知 + 把所有未通知标 Notified=true 写回；第二次返回 null。
        var takeNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var taken = await log.TakeUnnotifiedAsync(takeNow, CancellationToken.None);
        Assert.NotNull(taken);
        Assert.Equal("fresh", taken!.Message);
        var afterTake = await log.ReadAsync(CancellationToken.None);
        Assert.NotEmpty(afterTake);
        Assert.All(afterTake, r => Assert.True(r.Notified));
        Assert.Null(await log.TakeUnnotifiedAsync(takeNow, CancellationToken.None));

        // 超过 7 天的未通知记录不可被通知（返回 null）。
        await files.WriteAllTextAsync(
            CrashLog.RelativePath,
            "[{\"id\":\"too-old\",\"timestampUtcTicks\":" + oldMs + ",\"kind\":\"FatalError\",\"message\":\"too-old\",\"stack\":null,\"sessionKey\":\"k\",\"notified\":false}]",
            CancellationToken.None);
        Assert.Null(await log.TakeUnnotifiedAsync(takeNow, CancellationToken.None));

        // 坏 JSON → ReadAsync 空且不抛；之后的 RecordAsync 覆盖成合法数组。
        await files.WriteAllTextAsync(CrashLog.RelativePath, "{not json", CancellationToken.None);
        Assert.Empty(await log.ReadAsync(CancellationToken.None));
        Assert.NotNull(await log.RecordAsync(CrashKind.ThreadDeath, "after-bad", null, "k", CancellationToken.None));
        var recovered = await log.ReadAsync(CancellationToken.None);
        Assert.Equal("after-bad", Assert.Single(recovered).Message);
    }

    // ═══════════════════════════════════════════════════════════════════
    // T54：逃逸异常写 UncaughtException；模型 StopReason.Error 不写
    // ═══════════════════════════════════════════════════════════════════

    [Fact]
    public async Task T54_uncaught_exception_recorded_as_crash()
    {
        // 逃逸异常（EmitAsync 落盘抛 IOException）→ RunResult.Failed + CrashLog 多一条 UncaughtException。
        var files = new MemoryFileStore();
        var host = new TestHost(files);
        var faux = new FauxProvider();
        faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("hi")) });
        var runtime = TestModelRuntime.ForFaux(faux, host);
        var options = Options() with { Store = new ThrowingAppendStore() };
        var session = (AgentSession)await AgentSessionFactory.BuildAsync(
            Key, options, "w1", host, trace: null, CancellationToken.None, runtime);
        try
        {
            var result = await session.RunAsync(new UserTrigger("hi"), CancellationToken.None);
            Assert.Equal(RunStatus.Failed, result.Status);

            var crash = Assert.Single(await session.GetCrashesAsync(CancellationToken.None));
            Assert.Equal(CrashKind.UncaughtException, crash.Kind);
            Assert.Equal(Key, crash.SessionKey);
            Assert.Contains("disk full", crash.Message);
            Assert.False(crash.Notified);
        }
        finally
        {
            await DisposeAsync(session);
        }

        // 模型 StopReason.Error 的失败是正常失败：不写崩溃记录。
        var files2 = new MemoryFileStore();
        var host2 = new TestHost(files2);
        var faux2 = new FauxProvider();
        faux2.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("", StopReason.Error, "401 unauthorized")) });
        var runtime2 = TestModelRuntime.ForFaux(faux2, host2);
        var session2 = (AgentSession)await AgentSessionFactory.BuildAsync(
            Key, Options(), "w1", host2, trace: null, CancellationToken.None, runtime2);
        try
        {
            var result = await session2.RunAsync(new UserTrigger("hi"), CancellationToken.None);
            Assert.Equal(RunStatus.Failed, result.Status);
            Assert.Empty(await session2.GetCrashesAsync(CancellationToken.None));
            Assert.False(await files2.ExistsAsync(CrashLog.RelativePath, CancellationToken.None));
        }
        finally
        {
            await DisposeAsync(session2);
        }
    }

    // ═══════════════════════════════════════════════════════════════════
    // T55：SessionStarted / CrashDetected 一次性 / crashDetectedAtOpen 会话级
    // ═══════════════════════════════════════════════════════════════════

    [Fact]
    public async Task T55_session_started_and_crash_detected_once()
    {
        var files = new MemoryFileStore();
        var worldPath = "World_w1/sessions/k.jsonl";
        var store = new JsonlSessionStore(files, worldPath);

        string sessionId;
        var faux1 = new FauxProvider();
        var host1 = new TestHost(files);
        await using (var sessionHost1 = new SessionHost(host1, new PiSettings(), "w1", null, TestModelRuntime.ForFaux(faux1, host1)))
        {
            var session = (AgentSession)await sessionHost1.GetOrCreateSessionAsync(Key, Options(), CancellationToken.None);
            try
            {
                // 新会话：SessionStarted{SessionKey, SessionId, Origin=New, EntryCount=0}，无 CrashDetected。
                var seen = new List<AgentSessionEvent>();
                using var sub = session.Subscribe(seen.Add, new[] { AgentSessionEventKind.SessionStarted, AgentSessionEventKind.CrashDetected });
                while (session.Dispatcher.Drain(64) > 0) { }

                var started = Assert.IsType<SessionStartedPayload>(Assert.Single(seen, e => e.Kind == AgentSessionEventKind.SessionStarted).Payload);
                Assert.Equal(Key, started.SessionKey);
                Assert.Equal(session.SessionId, started.SessionId);
                Assert.Equal(SessionOrigin.New, started.Origin);
                Assert.Equal(0, started.EntryCount);
                Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.CrashDetected);
                sessionId = started.SessionId;

                // 跑一轮把 entries 落进 jsonl（下次打开走恢复分支）。
                faux1.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("hi")) });
                var result = await session.RunAsync(new UserTrigger("hi"), CancellationToken.None);
                Assert.Equal(RunStatus.Completed, result.Status);
            }
            finally
            {
                await DisposeAsync(session);
            }
        }

        var fileEntries = await store.ReadAllAsync(CancellationToken.None);
        var expectedCount = fileEntries.OfType<SessionEntry>().Count();
        Assert.True(expectedCount > 0);

        // 写一条未通知 crash（同 key）。
        var log = new CrashLog(files);
        var crash = await log.RecordAsync(CrashKind.UncaughtException, "boom", "stack", Key, CancellationToken.None);
        Assert.NotNull(crash);

        // 重启（新 SessionHost / 新 host 指向同一 files）：SessionStarted{Origin=Restored, EntryCount} → CrashDetected；
        // 同 key → 置 crashDetectedAtOpen，GetHealthAsync = Degraded / CrashDetected；take 后记录已标 Notified。
        var faux2 = new FauxProvider();
        var host2 = new TestHost(files);
        await using (var sessionHost2 = new SessionHost(host2, new PiSettings(), "w1", null, TestModelRuntime.ForFaux(faux2, host2)))
        {
            var session = (AgentSession)await sessionHost2.GetOrCreateSessionAsync(Key, Options(), CancellationToken.None);
            try
            {
                var seen = new List<AgentSessionEvent>();
                using var sub = session.Subscribe(seen.Add, new[] { AgentSessionEventKind.SessionStarted, AgentSessionEventKind.CrashDetected });
                while (session.Dispatcher.Drain(64) > 0) { }

                Assert.Equal(2, seen.Count);
                Assert.Equal(AgentSessionEventKind.SessionStarted, seen[0].Kind);
                var started = Assert.IsType<SessionStartedPayload>(seen[0].Payload);
                Assert.Equal(Key, started.SessionKey);
                Assert.Equal(sessionId, started.SessionId);
                Assert.Equal(SessionOrigin.Restored, started.Origin);
                Assert.Equal(expectedCount, started.EntryCount);

                Assert.Equal(AgentSessionEventKind.CrashDetected, seen[1].Kind);
                var detected = Assert.IsType<CrashRecord>(seen[1].Payload);
                Assert.Equal(crash!.Id, detected.Id);
                Assert.Equal(CrashKind.UncaughtException, detected.Kind);
                Assert.Equal(Key, detected.SessionKey);

                var health = await session.GetHealthAsync(CancellationToken.None);
                Assert.Equal(HealthVerdict.Degraded, health.Verdict);
                Assert.Equal(HealthIssue.CrashDetected, health.Issue);
                Assert.Equal("上次运行留下了崩溃记录", health.Detail);

                var stored = Assert.Single(await session.GetCrashesAsync(CancellationToken.None));
                Assert.True(stored.Notified);   // TakeUnnotifiedAsync 已把未通知批量标 true 并持久化
            }
            finally
            {
                await DisposeAsync(session);
            }
        }

        // 另一会话：即使收到了同一条（别的 key 的）崩溃，也不置本会话标记 → 健康仍 Healthy。
        Assert.NotNull(await log.RecordAsync(CrashKind.FatalError, "boom2", null, Key, CancellationToken.None));
        var faux3 = new FauxProvider();
        var host3 = new TestHost(files);
        await using (var sessionHost3 = new SessionHost(host3, new PiSettings(), "w1", null, TestModelRuntime.ForFaux(faux3, host3)))
        {
            var other = (AgentSession)await sessionHost3.GetOrCreateSessionAsync("other", Options("other"), CancellationToken.None);
            try
            {
                var seen = new List<AgentSessionEvent>();
                using var sub = other.Subscribe(seen.Add, new[] { AgentSessionEventKind.SessionStarted, AgentSessionEventKind.CrashDetected });
                while (other.Dispatcher.Drain(64) > 0) { }

                Assert.Equal(2, seen.Count);
                Assert.Equal(AgentSessionEventKind.SessionStarted, seen[0].Kind);
                var started = Assert.IsType<SessionStartedPayload>(seen[0].Payload);
                Assert.Equal(SessionOrigin.New, started.Origin);
                Assert.Equal(0, started.EntryCount);
                Assert.Equal(AgentSessionEventKind.CrashDetected, seen[1].Kind);
                Assert.Equal(Key, Assert.IsType<CrashRecord>(seen[1].Payload).SessionKey);

                var health = await other.GetHealthAsync(CancellationToken.None);
                Assert.Equal(HealthVerdict.Healthy, health.Verdict);
                Assert.Equal(HealthIssue.None, health.Issue);
            }
            finally
            {
                await DisposeAsync(other);
            }

            // 再开同 key（记录已标 notified）：不再发 CrashDetected，也不再置崩溃标记。
            var again = (AgentSession)await sessionHost3.GetOrCreateSessionAsync(Key, Options(), CancellationToken.None);
            try
            {
                var seen = new List<AgentSessionEvent>();
                using var sub = again.Subscribe(seen.Add, new[] { AgentSessionEventKind.SessionStarted, AgentSessionEventKind.CrashDetected });
                while (again.Dispatcher.Drain(64) > 0) { }

                var started = Assert.IsType<SessionStartedPayload>(Assert.Single(seen).Payload);
                Assert.Equal(SessionOrigin.Restored, started.Origin);
                Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.CrashDetected);

                var health = await again.GetHealthAsync(CancellationToken.None);
                Assert.Equal(HealthVerdict.Healthy, health.Verdict);
                Assert.Equal(HealthIssue.None, health.Issue);
            }
            finally
            {
                await DisposeAsync(again);
            }
        }
    }

    // ═══════════════════════════════════════════════════════════════════
    // T55b：恢复补写在 SessionStarted 之前且 EntryCount 不含补写（T13 的工厂级时序）
    // ═══════════════════════════════════════════════════════════════════

    [Fact]
    public async Task T55b_recovery_precedes_session_started_and_entry_count_excludes_recovered_entries()
    {
        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, "World_w1/sessions/k.jsonl");

        // 预写一份「上次在工具收口前崩了」的会话：header + assistant(toolCall) + tool_pending + tool_dispatched，无 tool_result。
        var args = new JsonObject { ["amount"] = 5 };
        var seed = SessionFacts.Create(store, "w1", Key, files);
        await seed.AppendAsync(new MessageEntry
        {
            Message = Faux.AssistantMessage(new ContentBlock[] { Faux.ToolCall("give", args, "call-1") }, StopReason.ToolUse),
        }, CancellationToken.None);
        await seed.AppendAsync(new CustomEntry
        {
            CustomType = "tool_pending",
            Data = new JsonObject
            {
                ["toolCallId"] = "call-1",
                ["inputId"] = "call-1",
                ["tool"] = "give",
                ["args"] = args.DeepClone(),
            },
        }, CancellationToken.None);
        await seed.AppendAsync(new CustomEntry
        {
            CustomType = "tool_dispatched",
            Data = new JsonObject { ["toolCallId"] = "call-1", ["inputId"] = "call-1" },
        }, CancellationToken.None);
        seed.Dispose();

        var expectedEntryCount = (await store.ReadAllAsync(CancellationToken.None)).OfType<SessionEntry>().Count();
        Assert.Equal(3, expectedEntryCount);

        // 对账返回 NotApplied → 打开时恢复补写一条 tool_result（恢复期不发事件）。
        var give = new ReconcileTool("give")
        {
            OnReconcile = (_, _, _) => new ValueTask<ToolReconcile>(new ToolReconcile(ReconcileVerdict.NotApplied, null)),
        };
        var faux = new FauxProvider();
        var host = new TestHost(files);
        await using var sessionHost = new SessionHost(host, new PiSettings(), "w1", null, TestModelRuntime.ForFaux(faux, host));
        var options = Options() with { Tools = new ITool[] { give } };
        var session = (AgentSession)await sessionHost.GetOrCreateSessionAsync(Key, options, CancellationToken.None);
        try
        {
            // 打开期的事件已入队：订阅后 Drain 全量（kinds=null）——只有 SessionStarted，
            // 没有恢复补写引起的 MessageEnded / EntryAppended（恢复期不发事件）。
            var seen = new List<AgentSessionEvent>();
            using var sub = session.Subscribe(seen.Add, kinds: null);
            while (session.Dispatcher.Drain(64) > 0) { }

            var only = Assert.Single(seen);
            Assert.Equal(AgentSessionEventKind.SessionStarted, only.Kind);
            var started = Assert.IsType<SessionStartedPayload>(only.Payload);
            Assert.Equal(Key, started.SessionKey);
            Assert.Equal(SessionOrigin.Restored, started.Origin);
            Assert.Equal(expectedEntryCount, started.EntryCount);
            Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.MessageEnded
                || e.Kind == AgentSessionEventKind.EntryAppended);

            // 恢复补写的 tool_result 已在分支上；分支总数严格大于 EntryCount（补写不计入 EntryCount）。
            var branch = session.Facts.Index.Path;
            Assert.Equal(expectedEntryCount + 1, branch.Count);
            Assert.True(branch.Count > started.EntryCount);
            var toolResult = Assert.Single(branch.OfType<MessageEntry>().Select(e => e.Message).OfType<ToolResultMessage>());
            Assert.Equal("call-1", toolResult.ToolCallId);
            Assert.Equal("give", toolResult.ToolName);
            Assert.True(toolResult.IsError);
        }
        finally
        {
            await DisposeAsync(session);
        }
    }

    // ═══════════════════════════════════════════════════════════════════
    // T62：PiSettings（HealthPolicy / RetryPolicy）经 SessionHost 下发
    // ═══════════════════════════════════════════════════════════════════

    [Fact]
    public async Task T62_pi_settings_flow_into_session()
    {
        // 默认 PiSettings：失败上限 3。
        Assert.Equal(3, new PiSettings().HealthPolicy.MaxConsecutiveFailures);

        var settings = new PiSettings
        {
            HealthPolicy = new HealthPolicy
            {
                HeartbeatTimeout = TimeSpan.FromMilliseconds(100),
                MaxConsecutiveFailures = 1,
                AbortTimeout = TimeSpan.FromMilliseconds(100),
            },
            RetryPolicy = new RetryPolicy { MaxAttempts = 2, BaseDelayMs = 0 },
        };

        var faux = new FauxProvider();
        faux.SetResponses(new[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage("", StopReason.Error, "429 rate limit exceeded")),
            new FauxResponseStep.Response(Faux.AssistantMessage("", StopReason.Error, "429 rate limit exceeded")),
        });
        var host = new TestHost();
        await using var sessionHost = new SessionHost(host, settings, "w1", null, TestModelRuntime.ForFaux(faux, host));

        // RetryPolicy.MaxAttempts=2 → 可重试错误只重试一次（共 2 次请求）；HealthPolicy.MaxConsecutiveFailures=1 → 一次失败即 Faulted。
        var session = (AgentSession)await sessionHost.GetOrCreateSessionAsync(Key, Options(), CancellationToken.None);
        try
        {
            var result = await session.RunAsync(new UserTrigger("hi"), CancellationToken.None);
            Assert.Equal(RunStatus.Failed, result.Status);
            Assert.Equal(2, faux.State.CallCount);

            var health = await session.GetHealthAsync(CancellationToken.None);
            Assert.Equal(HealthVerdict.Faulted, health.Verdict);
            Assert.Equal(HealthIssue.RepeatedFailure, health.Issue);
            Assert.Equal("连续失败 1 次", health.Detail);
        }
        finally
        {
            await DisposeAsync(session);
        }

        // HeartbeatTimeout=100ms 生效：Phase=ToolRunning 且无心跳泵时，等 >100ms 即判 Stuck（默认 30s 下不会）。
        var fresh = (AgentSession)await sessionHost.GetOrCreateSessionAsync("k2", Options("k2"), CancellationToken.None);
        try
        {
            LoopOf(fresh).State.SetPhase(AgentPhase.ToolRunning);
            await Task.Delay(160);

            var stuck = await fresh.GetHealthAsync(CancellationToken.None);
            Assert.Equal(HealthVerdict.Stuck, stuck.Verdict);
            Assert.Equal(HealthIssue.NoHeartbeat, stuck.Issue);
            Assert.Contains("Phase=ToolRunning", stuck.Detail);
            Assert.Contains("阈值 100ms", stuck.Detail);
        }
        finally
        {
            await DisposeAsync(fresh);
        }
    }

    /// <summary>EmitAsync 落盘必抛的 store：让逃逸异常落在 Core 调用上（T54）。</summary>
    private sealed class ThrowingAppendStore : ISessionStore
    {
        public string? Location => "World_w1/sessions/k.jsonl";

        public bool Exists => false;

        public Task AppendAsync(FileEntry entry, CancellationToken ct)
            => throw new IOException("disk full (test)");

        public Task<IReadOnlyList<FileEntry>> ReadAllAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<FileEntry>>(Array.Empty<FileEntry>());

        public Task FlushAsync(CancellationToken ct) => Task.CompletedTask;

        public Task DeleteAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
