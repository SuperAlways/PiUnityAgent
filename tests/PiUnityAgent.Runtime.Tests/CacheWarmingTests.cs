using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Events;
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
using AiCacheWarming = PiUnityAgent.Ai.Utils.CacheWarming;
using AiCacheWarmingPhase = PiUnityAgent.Ai.Utils.CacheWarmingPhase;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>T33–T39：缓存预热（<c>CacheWarmer</c> + <c>SetCacheWarmingMode</c> + <c>Status.CacheWarming</c>，spec §4.5 / §9.1）。</summary>
public sealed class CacheWarmingTests
{
    // 费率按每百万 token；量级放大便于用中等长度的 transcript 触发「期望节省 ≥ $0.05」。
    private const double WarmInput = 30;
    private const double WarmOutput = 150;
    private const double WarmCacheRead = 3;
    private const double WarmCacheWrite = 37.5;

    private static FauxResponseStep Ok(string text)
        => new FauxResponseStep.Response(Faux.AssistantMessage(text));

    private static FauxResponseStep Error(string message)
        => new FauxResponseStep.Response(Faux.AssistantMessage("", StopReason.Error, message));

    private static SimpleStreamOptions Op(CacheRetention retention = CacheRetention.Short)
        => new SimpleStreamOptions { SessionId = "s", CacheRetention = retention };

    /// <summary>带缓存档位 + 价格的 faux 模型（Short / Long 同值，避免测试机上的 PI_CACHE_RETENTION 影响）。</summary>
    private static Model WarmModel(FauxProvider faux, double shortSeconds = 300, double? longSeconds = null, bool priced = true)
        => faux.Models[0] with
        {
            Cost = priced ? new ModelCost(WarmInput, WarmOutput, WarmCacheRead, WarmCacheWrite) : new ModelCost(),
            PromptCache = new ModelPromptCache { Short = shortSeconds, Long = longSeconds ?? shortSeconds },
        };

    /// <summary>小 transcript：期望节省低于阈值（框架 Stop「expected savings below threshold」）。</summary>
    private static IReadOnlyList<Message> ShortTranscript(string systemText = "sys") => new Message[]
    {
        new SystemMessage { Content = MessageContent.From(systemText), Timestamp = 1 },
        new UserMessage { Content = MessageContent.From("hi"), Timestamp = 2 },
    };

    /// <summary>大 transcript（100k 字符 ≈ 25k token）：Streaming / Idle 都够「期望节省 ≥ $0.05」。</summary>
    private static IReadOnlyList<Message> LongTranscript()
        => ShortTranscript(new string('x', 100_000));

    private static string TextOf(Message m) => m switch
    {
        SystemMessage s => EntrySerializer.ExtractText(s.Content),
        UserMessage u => EntrySerializer.ExtractText(u.Content),
        AssistantMessage a => string.Concat(a.Content.OfType<TextContent>().Select(t => t.Text)),
        ToolResultMessage t => string.Concat(t.Content.OfType<TextContent>().Select(x => x.Text)),
        _ => string.Empty,
    };

    private static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var started = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if ((Stopwatch.GetTimestamp() - started) * 1000 / Stopwatch.Frequency > timeoutMs)
                throw new TimeoutException("等待超时：" + what);
            await Task.Delay(5).ConfigureAwait(false);
        }
    }

    private static async Task<AgentSession> NewSessionAsync(FauxProvider faux, ModelOptions? model = null, PiSettings? settings = null)
    {
        var runtime = TestModelRuntime.ForFaux(faux);
        var options = new AgentSessionOptions("k", "你是药老", Array.Empty<ITool>())
        {
            Model = model ?? new ModelOptions { Default = new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId) },
        };
        return (AgentSession)await AgentSessionFactory.BuildAsync(
            "k", options, "w1", new TestHost(), trace: null, CancellationToken.None, runtime, settings).ConfigureAwait(false);
    }

    // ═══════════════════════════════════════════════════════════════════
    // T33 / T34：默认 Off、SetCacheWarmingMode 校验
    // ═══════════════════════════════════════════════════════════════════

    [Fact]
    public async Task T33_default_mode_is_off_and_off_writes_nothing()
    {
        var faux = new FauxProvider();
        var session = await NewSessionAsync(faux);
        try
        {
            Assert.Null(session.Status.CacheWarming);

            faux.SetResponses(new[] { Ok("hi") });
            var result = await session.RunAsync(new UserTrigger("hi"), CancellationToken.None);
            Assert.Equal(RunStatus.Completed, result.Status);
            Assert.Null(session.Status.CacheWarming);
            Assert.Equal(1, faux.State.CallCount);

            Assert.Equal(CacheWarmingMode.Off, session.SetCacheWarmingMode(CacheWarmingMode.Off));
            var status = Assert.IsType<CacheWarmingStatus>(session.Status.CacheWarming);
            Assert.Equal(CacheWarmingState.Inactive, status.State);
            Assert.Equal("cache warming disabled", status.Reason);
            Assert.Null(status.NextWarmAtTicks);
            Assert.Null(status.Decision);
            Assert.False(status.ExtensionOverride);
        }
        finally
        {
            await ((IAsyncDisposable)session).DisposeAsync();
        }
    }

    [Fact]
    public async Task T34_set_mode_validates_and_returns_effective()
    {
        var session = await NewSessionAsync(new FauxProvider());
        try
        {
            Assert.Equal(CacheWarmingMode.Streaming, session.SetCacheWarmingMode(CacheWarmingMode.Streaming));
            var streaming = Assert.IsType<CacheWarmingStatus>(session.Status.CacheWarming);
            Assert.Equal(CacheWarmingState.Inactive, streaming.State);
            Assert.Equal("waiting for first request", streaming.Reason);

            var ex = Assert.Throws<ArgumentOutOfRangeException>(() => session.SetCacheWarmingMode((CacheWarmingMode)99));
            Assert.Equal("mode", ex.ParamName);

            Assert.Equal(CacheWarmingMode.Idle, session.SetCacheWarmingMode(CacheWarmingMode.Idle));
            Assert.Equal(CacheWarmingMode.Off, session.SetCacheWarmingMode(CacheWarmingMode.Off));
            Assert.Equal("cache warming disabled", session.Status.CacheWarming!.Reason);
        }
        finally
        {
            await ((IAsyncDisposable)session).DisposeAsync();
        }

        Assert.Throws<ObjectDisposedException>(() => session.SetCacheWarmingMode(CacheWarmingMode.Off));
    }

    // ═══════════════════════════════════════════════════════════════════
    // T35：捕获 → Scheduled；Streaming settle 停 / Idle settle 保留
    // ═══════════════════════════════════════════════════════════════════

    [Fact]
    public async Task T35_request_captured_schedules_and_settle_by_mode()
    {
        // ── 单元级：Streaming：捕获 → Scheduled → OnAgentSettled → Inactive "agent run settled"
        using (var unit = new WarmUnit(CacheWarmingMode.Streaming))
        {
            var options = Op();
            unit.Warmer.OnRequestCompleted(unit.Model, ShortTranscript(), options);
            await WaitUntilAsync(() => unit.Delay.PendingCount == 1, "timer scheduled");

            Assert.Equal(1, unit.Delay.Calls);
            Assert.Equal(270_000, (int)unit.Delay.Delays[0].TotalMilliseconds);
            var scheduled = Assert.IsType<CacheWarmingStatus>(unit.Warmer.CurrentStatus);
            Assert.Equal(CacheWarmingState.Scheduled, scheduled.State);
            Assert.Null(scheduled.Reason);
            Assert.Equal(270_000L * Stopwatch.Frequency / 1000, scheduled.NextWarmAtTicks);
            Assert.Null(scheduled.Decision);
            Assert.False(scheduled.ExtensionOverride);
            Assert.Same(scheduled, unit.State.Status.CacheWarming);

            unit.Warmer.OnAgentSettled();
            var settled = Assert.IsType<CacheWarmingStatus>(unit.Warmer.CurrentStatus);
            Assert.Equal(CacheWarmingState.Inactive, settled.State);
            Assert.Equal("agent run settled", settled.Reason);
            Assert.Null(settled.NextWarmAtTicks);
            Assert.True(unit.Delay.Tokens[0].IsCancellationRequested);
        }

        // ── 单元级：Idle：捕获 → OnAgentSettled → 保持 Scheduled（phase 转 Idle）
        using (var unit = new WarmUnit(CacheWarmingMode.Idle))
        {
            unit.Warmer.OnRequestCompleted(unit.Model, ShortTranscript(), Op());
            Assert.Equal(CacheWarmingState.Scheduled, unit.Warmer.CurrentStatus!.State);
            await WaitUntilAsync(() => unit.Delay.PendingCount == 1, "timer scheduled");

            unit.Warmer.OnAgentSettled();
            var kept = Assert.IsType<CacheWarmingStatus>(unit.Warmer.CurrentStatus);
            Assert.Equal(CacheWarmingState.Scheduled, kept.State);
            Assert.Null(kept.Reason);
            Assert.Equal(270_000L * Stopwatch.Frequency / 1000, kept.NextWarmAtTicks);
            Assert.False(unit.Delay.Tokens[0].IsCancellationRequested);
            Assert.Equal(1, unit.Delay.Calls);
        }

        // ── loop 级（Streaming）：run 中捕获 → ⑧ settle → Inactive "agent run settled"；无续命请求
        {
            var faux = new FauxProvider();
            var clock = new FakeCacheClock();
            var delay = new ManualCacheDelay();
            var port = new FixedModelPort(faux, WarmModel(faux));
            var (loop, _, _, _) = TestLoop.Create(
                models: port,
                model: new ModelOptions { CacheWarming = CacheWarmingMode.Streaming },
                cacheWarmDelay: delay.Delay,
                cacheWarmNowTicks: clock.Now);
            try
            {
                var initial = Assert.IsType<CacheWarmingStatus>(loop.State.Status.CacheWarming);
                Assert.Equal(CacheWarmingState.Inactive, initial.State);
                Assert.Equal("waiting for first request", initial.Reason);

                faux.SetResponses(new[] { Ok("hi") });
                var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
                Assert.Equal(RunStatus.Completed, result.Status);

                var after = Assert.IsType<CacheWarmingStatus>(loop.State.Status.CacheWarming);
                Assert.Equal(CacheWarmingState.Inactive, after.State);
                Assert.Equal("agent run settled", after.Reason);
                await WaitUntilAsync(() => delay.Calls >= 1 && delay.Tokens[0].IsCancellationRequested, "timer canceled");
                Assert.Equal(1, faux.State.CallCount);              // 只有真实请求，无续命
            }
            finally
            {
                loop.Dispose();
            }
        }

        // ── loop 级（Idle）：run 结束后保持 Scheduled + NextWarmAtTicks
        {
            var faux = new FauxProvider();
            var clock = new FakeCacheClock();
            var delay = new ManualCacheDelay();
            var port = new FixedModelPort(faux, WarmModel(faux));
            var (loop, _, _, _) = TestLoop.Create(
                models: port,
                model: new ModelOptions { CacheWarming = CacheWarmingMode.Idle },
                cacheWarmDelay: delay.Delay,
                cacheWarmNowTicks: clock.Now);
            try
            {
                faux.SetResponses(new[] { Ok("hi") });
                var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
                Assert.Equal(RunStatus.Completed, result.Status);

                var scheduled = Assert.IsType<CacheWarmingStatus>(loop.State.Status.CacheWarming);
                Assert.Equal(CacheWarmingState.Scheduled, scheduled.State);
                Assert.Null(scheduled.Reason);
                Assert.NotNull(scheduled.NextWarmAtTicks);
                Assert.Equal(270_000L * Stopwatch.Frequency / 1000, scheduled.NextWarmAtTicks);
                Assert.Null(scheduled.Decision);
                // 定时器在 Task.Run 里才调 delay（捕获时只建 CTS），先等它真的挂上再观察令牌——否则偶发读到空列表。
                await WaitUntilAsync(() => delay.PendingCount == 1, "timer scheduled");
                Assert.False(delay.Tokens[0].IsCancellationRequested);
            }
            finally
            {
                loop.Dispose();
            }
        }
    }

    // ═══════════════════════════════════════════════════════════════════
    // T36：Fire 评估 —— Decision 七字段与 Ai 一致；三种 stop reason；不可用不排程
    // ═══════════════════════════════════════════════════════════════════

    [Fact]
    public async Task T36_fire_evaluates_decision_and_matches_ai_numbers()
    {
        using var unit = new WarmUnit(CacheWarmingMode.Streaming);
        var transcript = LongTranscript();
        var options = Op();
        unit.Faux.SetResponses(new[] { Ok("warm") });

        unit.Warmer.OnRequestCompleted(unit.Model, transcript, options);
        await WaitUntilAsync(() => unit.Delay.PendingCount == 1, "timer scheduled");
        unit.Delay.CompleteNext();
        await WaitUntilAsync(
            () => unit.Warmer.CurrentStatus!.State == CacheWarmingState.Scheduled && unit.Warmer.CurrentStatus!.Decision is not null,
            "warm completed");

        var status = unit.Warmer.CurrentStatus!;
        var decision = Assert.IsType<CacheWarmingDecision>(status.Decision);
        var ai = AiCacheWarming.EvaluateCacheWarming(
            unit.Model, TokenEstimator.EstimateMessages(transcript), AiCacheWarmingPhase.Streaming, options);

        Assert.Equal(CacheWarmingPhase.Streaming, decision.Phase);
        Assert.Equal((decimal)ai.WarmCost, decision.WarmCost);
        Assert.Equal((decimal)ai.MissCost, decision.MissCost);
        Assert.Equal((float)ai.ContinuationProbability, decision.ContinuationProbability);
        Assert.Equal((decimal)ai.ExpectedSavings, decision.ExpectedSavings);
        Assert.Equal(ai.EconomicsAvailable, decision.EconomicsAvailable);
        Assert.Equal(CacheWarmingAction.Warm, decision.Action);
        Assert.Equal(CacheWarmingAction.Warm, ai.Action == PiUnityAgent.Ai.Utils.CacheWarmingAction.Warm
            ? CacheWarmingAction.Warm : CacheWarmingAction.Stop);
        Assert.True(decision.EconomicsAvailable);
        Assert.True(decision.ExpectedSavings >= 0.05m);
        Assert.True(decision.WarmCost >= 0m);

        // 钩子在 Fire 时调用一次，四字段与映射后的框架建议一致。
        var evt = Assert.Single(unit.HookEvents);
        Assert.Equal(decision.WarmCost, evt.WarmCost);
        Assert.Equal(decision.MissCost, evt.MissCost);
        Assert.Equal(decision.ContinuationProbability, evt.ContinuationProbability);
        Assert.Equal(CacheWarmingAction.Warm, evt.Action);
        Assert.False(status.ExtensionOverride);
    }

    [Fact]
    public async Task T36_stop_reasons_economics_unavailable_and_below_threshold()
    {
        // 价格未知（Cost 全 0）→ EconomicsAvailable=false → "cache economics unavailable"
        using (var unit = new WarmUnit(CacheWarmingMode.Streaming, f => new FixedModelPort(f, WarmModel(f, priced: false))))
        {
            unit.Warmer.OnRequestCompleted(unit.Model, ShortTranscript(), Op());
            await WaitUntilAsync(() => unit.Delay.PendingCount == 1, "timer scheduled");
            unit.Delay.CompleteNext();
            await WaitUntilAsync(() => unit.Warmer.CurrentStatus!.State == CacheWarmingState.Inactive, "stop");

            var status = unit.Warmer.CurrentStatus!;
            Assert.Equal("cache economics unavailable", status.Reason);
            Assert.Null(status.NextWarmAtTicks);
            Assert.False(status.ExtensionOverride);
            var decision = Assert.IsType<CacheWarmingDecision>(status.Decision);
            Assert.Equal(CacheWarmingPhase.Streaming, decision.Phase);
            Assert.False(decision.EconomicsAvailable);
            Assert.Equal(CacheWarmingAction.Stop, decision.Action);
            Assert.Equal(0, unit.Faux.State.CallCount);       // 没发续命请求
            Assert.Single(unit.HookEvents);                   // 钩子仍被问了一次（框架建议 Stop）
        }

        // 价格已知但期望节省 < 0.05 → "expected savings below threshold"
        using (var unit = new WarmUnit(CacheWarmingMode.Streaming))
        {
            unit.Warmer.OnRequestCompleted(unit.Model, ShortTranscript(), Op());
            await WaitUntilAsync(() => unit.Delay.PendingCount == 1, "timer scheduled");
            unit.Delay.CompleteNext();
            await WaitUntilAsync(() => unit.Warmer.CurrentStatus!.State == CacheWarmingState.Inactive, "stop");

            var status = unit.Warmer.CurrentStatus!;
            Assert.Equal("expected savings below threshold", status.Reason);
            var decision = Assert.IsType<CacheWarmingDecision>(status.Decision);
            Assert.True(decision.EconomicsAvailable);
            Assert.Equal(CacheWarmingAction.Stop, decision.Action);
            Assert.True(decision.ExpectedSavings < 0.05m);
            Assert.Equal(0, unit.Faux.State.CallCount);
            Assert.Equal(CacheWarmingAction.Stop, Assert.Single(unit.HookEvents).Action);
        }
    }

    [Fact]
    public void T36_unavailable_cache_lifetime_and_unreplayable_stop_without_scheduling()
    {
        // 模型没有 promptCache 档位 → "cache lifetime unavailable"
        using (var unit = new WarmUnit(CacheWarmingMode.Streaming, f => new FixedModelPort(f, WarmModel(f) with { PromptCache = null })))
        {
            unit.Warmer.OnRequestCompleted(unit.Model, ShortTranscript(), Op());
            var status = unit.Warmer.CurrentStatus!;
            Assert.Equal(CacheWarmingState.Inactive, status.State);
            Assert.Equal("cache lifetime unavailable", status.Reason);
            Assert.Equal(0, unit.Delay.Calls);
            Assert.Empty(unit.HookEvents);
        }

        // TTL 太短（<= 10s → delay 不可得）→ 同 reason
        using (var unit = new WarmUnit(CacheWarmingMode.Streaming, f => new FixedModelPort(f, WarmModel(f, shortSeconds: 10))))
        {
            unit.Warmer.OnRequestCompleted(unit.Model, ShortTranscript(), Op());
            Assert.Equal("cache lifetime unavailable", unit.Warmer.CurrentStatus!.Reason);
            Assert.Equal(0, unit.Delay.Calls);
        }

        // 显式关缓存（CacheRetention.None）→ 同 reason
        using (var unit = new WarmUnit(CacheWarmingMode.Streaming))
        {
            unit.Warmer.OnRequestCompleted(unit.Model, ShortTranscript(), Op(CacheRetention.None));
            Assert.Equal("cache lifetime unavailable", unit.Warmer.CurrentStatus!.Reason);
            Assert.Equal(0, unit.Delay.Calls);
        }

        // 不可重放（anthropic + 显式 reasoning 且未开 forceAdaptiveThinking）→ "request cannot be replayed safely"
        using (var unit = new WarmUnit(CacheWarmingMode.Streaming, f => new FixedModelPort(f, WarmModel(f) with { Api = "anthropic-messages" })))
        {
            var options = new SimpleStreamOptions
            {
                SessionId = "s",
                Reasoning = PiUnityAgent.Ai.Types.ThinkingLevel.Low,
                CacheRetention = CacheRetention.Short,
            };
            unit.Warmer.OnRequestCompleted(unit.Model, ShortTranscript(), options);
            var status = unit.Warmer.CurrentStatus!;
            Assert.Equal(CacheWarmingState.Inactive, status.State);
            Assert.Equal("request cannot be replayed safely", status.Reason);
            Assert.Equal(0, unit.Delay.Calls);
        }
    }

    [Fact]
    public async Task T36_idle_phase_uses_idle_probability_and_phase()
    {
        using var unit = new WarmUnit(CacheWarmingMode.Idle);
        var transcript = LongTranscript();
        var options = Op();
        unit.Faux.SetResponses(new[] { Ok("warm") });

        unit.Warmer.OnRequestCompleted(unit.Model, transcript, options);
        unit.Warmer.OnAgentSettled();                         // Idle 档：phase → Idle，仍在 30 分钟窗口内
        Assert.Equal(CacheWarmingState.Scheduled, unit.Warmer.CurrentStatus!.State);

        await WaitUntilAsync(() => unit.Delay.PendingCount == 1, "timer scheduled");
        unit.Delay.CompleteNext();
        await WaitUntilAsync(
            () => unit.Warmer.CurrentStatus!.State == CacheWarmingState.Scheduled && unit.Warmer.CurrentStatus!.Decision is not null,
            "idle warm completed");

        var decision = Assert.IsType<CacheWarmingDecision>(unit.Warmer.CurrentStatus!.Decision);
        var ai = AiCacheWarming.EvaluateCacheWarming(
            unit.Model, TokenEstimator.EstimateMessages(transcript), AiCacheWarmingPhase.Idle, options);
        Assert.Equal(CacheWarmingPhase.Idle, decision.Phase);
        Assert.Equal(0.15f, decision.ContinuationProbability);
        Assert.Equal((decimal)ai.ExpectedSavings, decision.ExpectedSavings);
        Assert.Equal(CacheWarmingAction.Warm, decision.Action);
        Assert.Equal(CacheWarmingAction.Warm, unit.HookEvents[0].Action);
    }

    // ═══════════════════════════════════════════════════════════════════
    // T37：扩展钩子（只在 Fire 调一次；双向覆盖；抛异常回退）
    // ═══════════════════════════════════════════════════════════════════

    [Fact]
    public async Task T37_direct_decide_exception_falls_back_to_framework_decision()
    {
        var decideCalls = 0;
        using var unit = new WarmUnit(
            CacheWarmingMode.Streaming,
            decide: _ =>
            {
                Interlocked.Increment(ref decideCalls);
                throw new InvalidOperationException("boom");
            });
        var transcript = LongTranscript();
        unit.Faux.SetResponses(new[] { Ok("warm") });

        unit.Warmer.OnRequestCompleted(unit.Model, transcript, Op());
        Assert.Equal(0, decideCalls);                          // 钩子只在 Fire 时调（捕获时不调）

        await WaitUntilAsync(() => unit.Delay.PendingCount == 1, "timer scheduled");
        unit.Delay.CompleteNext();
        await WaitUntilAsync(
            () => unit.Warmer.CurrentStatus!.State == CacheWarmingState.Scheduled && unit.Warmer.CurrentStatus!.Decision is not null,
            "fallback warm");

        Assert.Equal(1, decideCalls);
        var status = unit.Warmer.CurrentStatus!;
        Assert.Equal(CacheWarmingAction.Warm, status.Decision!.Action);
        Assert.False(status.ExtensionOverride);
        Assert.Equal(1, unit.Faux.State.CallCount);            // 框架 Warm 照常发续命请求
    }

    [Fact]
    public async Task T37_extension_can_override_framework_stop_to_warm()
    {
        var clock = new FakeCacheClock();
        var delay = new ManualCacheDelay();
        RecordingModelPort? recording = null;
        var warmGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var rig = new ExtensionTestRig(
            systemPrompt: "sys",
            portFactory: f =>
            {
                recording = new RecordingModelPort(new FixedModelPort(f, WarmModel(f)));
                return recording;
            },
            cacheWarmDelay: delay.Delay,
            cacheWarmNowTicks: clock.Now);
        rig.Faux.SetResponses(new[]
        {
            Ok("real"),
            new FauxResponseStep.Factory(async (ctx, opts, state, model) =>
            {
                await warmGate.Task.ConfigureAwait(false);
                return Faux.AssistantMessage("warm");
            }),
        });

        var hookCalls = 0;
        var hookEvents = new List<CacheWarmingDecisionEvent>();
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnCacheWarmingDecision(evt =>
            {
                hookCalls++;
                hookEvents.Add(evt);
                return new CacheWarmingDecisionEventResult(CacheWarmingAction.Warm, "ext says warm");
            });
            return Task.CompletedTask;
        }));

        try
        {
            Assert.Equal(CacheWarmingMode.Idle, rig.Loop.SetCacheWarmingMode(CacheWarmingMode.Idle));
            var result = await rig.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
            Assert.Equal(RunStatus.Completed, result.Status);
            Assert.Equal(CacheWarmingState.Scheduled, rig.Loop.State.Status.CacheWarming!.State);
            Assert.Equal(0, hookCalls);                        // 真实请求不调钩子

            await WaitUntilAsync(() => delay.PendingCount == 1, "timer scheduled");
            Assert.Equal(0, hookCalls);
            delay.CompleteNext();

            await WaitUntilAsync(
                () => rig.Loop.State.Status.CacheWarming!.State == CacheWarmingState.Refreshing
                    && rig.Faux.State.CallCount == 2,
                "refreshing");
            var refreshing = rig.Loop.State.Status.CacheWarming!;
            Assert.True(refreshing.ExtensionOverride);          // 扩展把 Stop 改成了 Warm
            Assert.Equal(CacheWarmingAction.Stop, refreshing.Decision!.Action); // Decision 记的是框架建议
            Assert.Equal(1, hookCalls);
            var evt = Assert.Single(hookEvents);
            Assert.Equal(CacheWarmingAction.Stop, evt.Action);  // 框架小 prompt 算出来是 Stop
            Assert.Equal(2, rig.Faux.State.CallCount);          // 真实 + 续命
            var warmOptions = Assert.IsType<SimpleStreamOptions>(recording!.Calls[1].Options);
            Assert.Equal(1, warmOptions.MaxTokens);
            Assert.True(warmOptions.DisableContinuation);
            Assert.Equal(0, warmOptions.MaxRetries);

            warmGate.TrySetResult(true);
            await WaitUntilAsync(
                () => rig.Loop.State.Status.CacheWarming!.State == CacheWarmingState.Scheduled,
                "rescheduled");
            var after = rig.Loop.State.Status.CacheWarming!;
            Assert.True(after.ExtensionOverride);
            Assert.Equal(CacheWarmingAction.Stop, after.Decision!.Action);
            Assert.NotNull(after.NextWarmAtTicks);
            Assert.Equal(1, hookCalls);
        }
        finally
        {
            warmGate.TrySetResult(true);
        }
    }

    [Fact]
    public async Task T37_extension_can_override_framework_warm_to_stop()
    {
        // 有自定义 Reason → 用扩展的 Reason
        {
            var delay = new ManualCacheDelay();
            using var rig = new ExtensionTestRig(
                systemPrompt: new string('x', 100_000),
                portFactory: f => new FixedModelPort(f, WarmModel(f)),
                cacheWarmDelay: delay.Delay,
                cacheWarmNowTicks: new FakeCacheClock().Now);
            rig.Faux.SetResponses(new[] { Ok("real") });
            rig.Register(new RecordingExtension((host, _) =>
            {
                host.OnCacheWarmingDecision(_ => new CacheWarmingDecisionEventResult(CacheWarmingAction.Stop, "policy says no"));
                return Task.CompletedTask;
            }));

            rig.Loop.SetCacheWarmingMode(CacheWarmingMode.Idle);
            var result = await rig.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
            Assert.Equal(RunStatus.Completed, result.Status);
            Assert.Equal(CacheWarmingState.Scheduled, rig.Loop.State.Status.CacheWarming!.State);

            await WaitUntilAsync(() => delay.PendingCount == 1, "timer scheduled");
            delay.CompleteNext();
            await WaitUntilAsync(() => rig.Loop.State.Status.CacheWarming!.State == CacheWarmingState.Inactive, "stop");

            var status = rig.Loop.State.Status.CacheWarming!;
            Assert.Equal("policy says no", status.Reason);
            Assert.True(status.ExtensionOverride);
            Assert.Equal(CacheWarmingAction.Warm, status.Decision!.Action); // 框架建议 Warm
            Assert.Equal(1, rig.Faux.State.CallCount);          // 未发续命请求
        }

        // Reason 为 null → 默认 "stopped by extension"
        {
            var delay = new ManualCacheDelay();
            using var rig = new ExtensionTestRig(
                systemPrompt: new string('x', 100_000),
                portFactory: f => new FixedModelPort(f, WarmModel(f)),
                cacheWarmDelay: delay.Delay,
                cacheWarmNowTicks: new FakeCacheClock().Now);
            rig.Faux.SetResponses(new[] { Ok("real") });
            rig.Register(new RecordingExtension((host, _) =>
            {
                host.OnCacheWarmingDecision(_ => new CacheWarmingDecisionEventResult(CacheWarmingAction.Stop, null));
                return Task.CompletedTask;
            }));

            rig.Loop.SetCacheWarmingMode(CacheWarmingMode.Idle);
            await rig.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
            await WaitUntilAsync(() => delay.PendingCount == 1, "timer scheduled");
            delay.CompleteNext();
            await WaitUntilAsync(() => rig.Loop.State.Status.CacheWarming!.State == CacheWarmingState.Inactive, "stop");

            var status = rig.Loop.State.Status.CacheWarming!;
            Assert.Equal("stopped by extension", status.Reason);
            Assert.True(status.ExtensionOverride);
            Assert.Equal(CacheWarmingAction.Warm, status.Decision!.Action);
        }
    }

    [Fact]
    public async Task T37_extension_throw_falls_back_to_framework_decision()
    {
        var delay = new ManualCacheDelay();
        using var rig = new ExtensionTestRig(
            systemPrompt: new string('x', 100_000),
            portFactory: f => new FixedModelPort(f, WarmModel(f)),
            cacheWarmDelay: delay.Delay,
            cacheWarmNowTicks: new FakeCacheClock().Now);
        rig.Faux.SetResponses(new[] { Ok("real"), Ok("warm") });
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnCacheWarmingDecision(_ => throw new InvalidOperationException("boom"));
            return Task.CompletedTask;
        }));

        rig.Loop.SetCacheWarmingMode(CacheWarmingMode.Idle);
        var result = await rig.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        Assert.Equal(RunStatus.Completed, result.Status);

        await WaitUntilAsync(() => delay.PendingCount == 1, "timer scheduled");
        delay.CompleteNext();
        await WaitUntilAsync(
            () => rig.Faux.State.CallCount == 2 && rig.Loop.State.Status.CacheWarming!.State == CacheWarmingState.Scheduled
                && rig.Loop.State.Status.CacheWarming!.Decision is not null,
            "fallback warm");

        var status = rig.Loop.State.Status.CacheWarming!;
        Assert.Equal(CacheWarmingAction.Warm, status.Decision!.Action);
        Assert.False(status.ExtensionOverride);
        Assert.Contains(rig.Facts.Diagnostics, d =>
            d.Message == "扩展 OnCacheWarmingDecision 抛出异常已忽略：InvalidOperationException");
    }

    // ═══════════════════════════════════════════════════════════════════
    // T38：续命请求形状、UsageEntry、Refreshing、失败、安全窗
    // ═══════════════════════════════════════════════════════════════════

    [Fact]
    public async Task T38_warm_request_shape_usage_entry_and_success_reschedule()
    {
        var faux = new FauxProvider();
        var model = WarmModel(faux);
        var port = new FixedModelPort(faux, model);
        var recording = new RecordingModelPort(port);
        var clock = new FakeCacheClock();
        var delay = new ManualCacheDelay();
        var (loop, _, events, facts) = TestLoop.Create(
            systemPrompt: new string('x', 100_000),
            models: recording,
            model: new ModelOptions { CacheWarming = CacheWarmingMode.Idle },
            cacheWarmDelay: delay.Delay,
            cacheWarmNowTicks: clock.Now);
        try
        {
            faux.SetResponses(new[] { Ok("real"), Ok("warm") });
            var seen = new List<AgentSessionEvent>();
            using var sub = events.Subscribe(seen.Add, null);

            var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
            Assert.Equal(RunStatus.Completed, result.Status);
            Assert.Equal(CacheWarmingState.Scheduled, loop.State.Status.CacheWarming!.State);
            Assert.Equal(1, faux.State.CallCount);

            await WaitUntilAsync(() => delay.PendingCount == 1, "timer scheduled");
            delay.CompleteNext();
            await WaitUntilAsync(
                () => faux.State.CallCount == 2
                    && facts.Index.Path.OfType<UsageEntry>().Any()
                    && loop.State.Status.CacheWarming!.State == CacheWarmingState.Scheduled
                    && loop.State.Status.CacheWarming!.Decision is not null
                    && delay.Calls >= 2,
                "warm success rescheduled");

            // 续命请求形状：MaxTokens=1 / DisableContinuation=true / MaxRetries=0；transcript 是原请求的快照
            Assert.Equal(2, recording.Calls.Count);
            var warmOptions = Assert.IsType<SimpleStreamOptions>(recording.Calls[1].Options);
            Assert.Equal(1, warmOptions.MaxTokens);
            Assert.True(warmOptions.DisableContinuation);
            Assert.Equal(0, warmOptions.MaxRetries);
            Assert.Equal(facts.SessionId, warmOptions.SessionId);
            Assert.Equal(recording.Calls[0].Model.Id, recording.Calls[1].Model.Id);
            Assert.Equal(recording.Transcripts[0].Count, recording.Transcripts[1].Count);
            Assert.Equal(recording.Transcripts[0].Select(TextOf), recording.Transcripts[1].Select(TextOf));

            // 成功 → 分支新增一条 UsageEntry{Kind="cache_warm"}（无事件）
            var usageEntry = Assert.Single(facts.Index.Path.OfType<UsageEntry>());
            Assert.Equal("cache_warm", usageEntry.Kind);
            Assert.Equal(model.Provider, usageEntry.Provider);
            Assert.Equal(model.Id, usageEntry.Model);
            Assert.True(usageEntry.Usage.Input > 0);
            Assert.Equal(1, usageEntry.Usage.Output);            // Faux 估算：ceil("warm".Length / 4) = 1
            Assert.Equal(usageEntry.Usage.Input + usageEntry.Usage.Output, usageEntry.Usage.TotalTokens);

            // 成功后重排下一次
            var status = loop.State.Status.CacheWarming!;
            Assert.Equal(CacheWarmingState.Scheduled, status.State);
            Assert.Null(status.Reason);
            Assert.Equal(270_000L * Stopwatch.Frequency / 1000, status.NextWarmAtTicks);
            Assert.Equal(CacheWarmingAction.Warm, status.Decision!.Action);
            Assert.False(status.ExtensionOverride);
            Assert.Equal(2, delay.Calls);

            events.Drain();
            Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.EntryAppended
                && e.Payload is EntrySummary summary && summary.Kind == EntryKind.Usage);
        }
        finally
        {
            loop.Dispose();
        }
    }

    [Fact]
    public async Task T38_refreshing_while_in_flight_and_failure_stops()
    {
        // ── 在飞时状态 Refreshing（续命流被 Factory 挂起）
        {
            var faux = new FauxProvider();
            var model = WarmModel(faux);
            var delay = new ManualCacheDelay();
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var (loop, _, _, _) = TestLoop.Create(
                systemPrompt: new string('x', 100_000),
                models: new FixedModelPort(faux, model),
                model: new ModelOptions { CacheWarming = CacheWarmingMode.Idle },
                cacheWarmDelay: delay.Delay,
                cacheWarmNowTicks: new FakeCacheClock().Now);
            try
            {
                faux.SetResponses(new[]
                {
                    Ok("real"),
                    new FauxResponseStep.Factory(async (ctx, opts, state, m) =>
                    {
                        await gate.Task.ConfigureAwait(false);
                        return Faux.AssistantMessage("warm");
                    }),
                });

                await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
                await WaitUntilAsync(() => delay.PendingCount == 1, "timer scheduled");
                delay.CompleteNext();
                await WaitUntilAsync(
                    () => loop.State.Status.CacheWarming!.State == CacheWarmingState.Refreshing,
                    "refreshing");

                var refreshing = loop.State.Status.CacheWarming!;
                Assert.Equal(CacheWarmingState.Refreshing, refreshing.State);
                Assert.Null(refreshing.NextWarmAtTicks);
                Assert.Null(refreshing.Reason);
                Assert.Equal(CacheWarmingAction.Warm, refreshing.Decision!.Action);
                Assert.False(refreshing.ExtensionOverride);

                gate.TrySetResult(true);
                await WaitUntilAsync(
                    () => loop.State.Status.CacheWarming!.State == CacheWarmingState.Scheduled,
                    "rescheduled after refreshing");
            }
            finally
            {
                gate.TrySetResult(true);
                loop.Dispose();
            }
        }

        // ── 续命失败（终态 Error）→ Inactive "warm request failed"；无 UsageEntry、不再排
        {
            var faux = new FauxProvider();
            var model = WarmModel(faux);
            var delay = new ManualCacheDelay();
            var (loop, _, _, facts) = TestLoop.Create(
                systemPrompt: new string('x', 100_000),
                models: new FixedModelPort(faux, model),
                model: new ModelOptions { CacheWarming = CacheWarmingMode.Idle },
                cacheWarmDelay: delay.Delay,
                cacheWarmNowTicks: new FakeCacheClock().Now);
            try
            {
                faux.SetResponses(new[] { Ok("real"), Error("warm failed") });
                await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
                await WaitUntilAsync(() => delay.PendingCount == 1, "timer scheduled");
                delay.CompleteNext();
                await WaitUntilAsync(
                    () => loop.State.Status.CacheWarming!.State == CacheWarmingState.Inactive,
                    "warm failed stop");

                var status = loop.State.Status.CacheWarming!;
                Assert.Equal("warm request failed", status.Reason);
                Assert.Null(status.NextWarmAtTicks);
                Assert.Equal(CacheWarmingAction.Warm, status.Decision!.Action);
                Assert.Empty(facts.Index.Path.OfType<UsageEntry>());
                Assert.Equal(1, delay.Calls);
                Assert.Equal(2, faux.State.CallCount);
            }
            finally
            {
                loop.Dispose();
            }
        }
    }

    [Fact]
    public async Task T38_safety_limits_one_hour_idle_and_reschedule()
    {
        // Streaming 1h 安全窗（时钟推进超过 1h → 到点不评估、不发请求）
        using (var unit = new WarmUnit(CacheWarmingMode.Streaming))
        {
            unit.Warmer.OnRequestCompleted(unit.Model, ShortTranscript(), Op());
            await WaitUntilAsync(() => unit.Delay.PendingCount == 1, "timer scheduled");
            unit.Clock.SetMs(3_600_001);
            unit.Delay.CompleteNext();
            await WaitUntilAsync(() => unit.Warmer.CurrentStatus!.State == CacheWarmingState.Inactive, "one-hour stop");

            var status = unit.Warmer.CurrentStatus!;
            Assert.Equal("one-hour safety limit reached", status.Reason);
            Assert.Empty(unit.HookEvents);
            Assert.Equal(0, unit.Faux.State.CallCount);
        }

        // Idle 30 分钟安全窗（时钟推进超过 30 分钟）
        using (var unit = new WarmUnit(CacheWarmingMode.Idle))
        {
            unit.Warmer.OnRequestCompleted(unit.Model, ShortTranscript(), Op());
            unit.Warmer.OnAgentSettled();
            Assert.Equal(CacheWarmingState.Scheduled, unit.Warmer.CurrentStatus!.State);
            await WaitUntilAsync(() => unit.Delay.PendingCount == 1, "timer scheduled");
            unit.Clock.SetMs(1_800_001);
            unit.Delay.CompleteNext();
            await WaitUntilAsync(() => unit.Warmer.CurrentStatus!.State == CacheWarmingState.Inactive, "idle stop");

            var status = unit.Warmer.CurrentStatus!;
            Assert.Equal("30-minute idle safety limit reached", status.Reason);
            Assert.Empty(unit.HookEvents);
        }

        // Idle settle 时 nextWarmAt 超出 30 分钟窗（TTL 40min → delay 36min > 30min）→ 立刻停
        using (var unit = new WarmUnit(CacheWarmingMode.Idle, f => new FixedModelPort(f, WarmModel(f, shortSeconds: 2400))))
        {
            unit.Warmer.OnRequestCompleted(unit.Model, ShortTranscript(), Op());
            Assert.Equal(CacheWarmingState.Scheduled, unit.Warmer.CurrentStatus!.State);
            unit.Warmer.OnAgentSettled();
            var status = unit.Warmer.CurrentStatus!;
            Assert.Equal(CacheWarmingState.Inactive, status.State);
            Assert.Equal("30-minute idle safety limit reached", status.Reason);
            await WaitUntilAsync(() => unit.Delay.Calls >= 1 && unit.Delay.Tokens[0].IsCancellationRequested, "timer canceled");
        }

        // Idle settle 时窗口已经过期（now >= startedAt + 30min）→ 立刻停
        using (var unit = new WarmUnit(CacheWarmingMode.Idle))
        {
            unit.Warmer.OnRequestCompleted(unit.Model, ShortTranscript(), Op());
            unit.Clock.SetMs(1_800_000);
            unit.Warmer.OnAgentSettled();
            Assert.Equal("30-minute idle safety limit reached", unit.Warmer.CurrentStatus!.Reason);
        }

        // 成功后重排越过 1h 安全窗 → Stop("one-hour safety limit reached")
        using (var unit = new WarmUnit(CacheWarmingMode.Streaming, f => new FixedModelPort(f, WarmModel(f, shortSeconds: 2400))))
        {
            var transcript = LongTranscript();
            unit.Faux.SetResponses(new[] { Ok("warm") });
            unit.Warmer.OnRequestCompleted(unit.Model, transcript, Op());
            await WaitUntilAsync(() => unit.Delay.PendingCount == 1, "timer scheduled");
            unit.Clock.SetMs(2_160_000);                       // 36min：仍在 deadline（38min）与 1h 内
            unit.Delay.CompleteNext();
            await WaitUntilAsync(() => unit.Faux.State.CallCount == 1 && unit.Warmer.CurrentStatus!.State == CacheWarmingState.Inactive, "reschedule limit");

            var status = unit.Warmer.CurrentStatus!;
            Assert.Equal("one-hour safety limit reached", status.Reason);
            Assert.Equal(CacheWarmingAction.Warm, status.Decision!.Action);
            Assert.Single(unit.HookEvents);
        }

        // 成功后重排越过 30 分钟 idle 安全窗 → Stop("30-minute idle safety limit reached")
        using (var unit = new WarmUnit(CacheWarmingMode.Idle, f => new FixedModelPort(f, WarmModel(f, shortSeconds: 1500))))
        {
            unit.Faux.SetResponses(new[] { Ok("warm") });
            unit.Warmer.OnRequestCompleted(unit.Model, LongTranscript(), Op());
            unit.Warmer.OnAgentSettled();                      // delay 22.5min ≤ 30min → 保留
            Assert.Equal(CacheWarmingState.Scheduled, unit.Warmer.CurrentStatus!.State);
            await WaitUntilAsync(() => unit.Delay.PendingCount == 1, "timer scheduled");
            unit.Clock.SetMs(1_350_000);                       // 22.5min：仍在 deadline（23.75min）与 30min 内
            unit.Delay.CompleteNext();
            await WaitUntilAsync(() => unit.Faux.State.CallCount == 1 && unit.Warmer.CurrentStatus!.State == CacheWarmingState.Inactive, "idle reschedule limit");

            Assert.Equal("30-minute idle safety limit reached", unit.Warmer.CurrentStatus!.Reason);
        }
    }

    // ═══════════════════════════════════════════════════════════════════
    // T39：模式 / 上下文变更 / DisposeAsync
    // ═══════════════════════════════════════════════════════════════════

    [Fact]
    public async Task T39_set_model_and_navigate_tree_invalidate_scheduled_run()
    {
        // SetModel → 旧排定 Stop("conversation context changed")
        {
            var faux = new FauxProvider();
            var model = WarmModel(faux);
            var other = model with { Id = "faux-2" };
            var port = new FixedModelPort(faux, model, other);
            var delay = new ManualCacheDelay();
            var (loop, _, _, _) = TestLoop.Create(
                models: port,
                model: new ModelOptions { CacheWarming = CacheWarmingMode.Idle },
                cacheWarmDelay: delay.Delay,
                cacheWarmNowTicks: new FakeCacheClock().Now);
            try
            {
                faux.SetResponses(new[] { Ok("real") });
                var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
                Assert.Equal(RunStatus.Completed, result.Status);
                Assert.Equal(CacheWarmingState.Scheduled, loop.State.Status.CacheWarming!.State);
                await WaitUntilAsync(() => delay.PendingCount == 1, "timer scheduled");

                var outcome = loop.SetModel(new ModelRef(model.Provider, other.Id));
                Assert.Equal(ModelChangeStatus.AppliedNow, outcome.Status);

                var status = loop.State.Status.CacheWarming!;
                Assert.Equal(CacheWarmingState.Inactive, status.State);
                Assert.Equal("conversation context changed", status.Reason);
                Assert.Null(status.NextWarmAtTicks);
                Assert.True(delay.Tokens[0].IsCancellationRequested);
            }
            finally
            {
                loop.Dispose();
            }
        }

        // NavigateTreeAsync → 旧排定 Stop("conversation context changed")
        {
            var faux = new FauxProvider();
            var model = WarmModel(faux);
            var delay = new ManualCacheDelay();
            var (loop, _, _, facts) = TestLoop.Create(
                models: new FixedModelPort(faux, model),
                model: new ModelOptions { CacheWarming = CacheWarmingMode.Idle },
                cacheWarmDelay: delay.Delay,
                cacheWarmNowTicks: new FakeCacheClock().Now);
            try
            {
                faux.SetResponses(new[] { Ok("real") });
                await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
                Assert.Equal(CacheWarmingState.Scheduled, loop.State.Status.CacheWarming!.State);
                await WaitUntilAsync(() => delay.PendingCount == 1, "timer scheduled");

                var userEntry = facts.Index.Path.OfType<MessageEntry>().First(e => e.Message is UserMessage);
                await loop.NavigateTreeAsync(userEntry.Id, new NavigateOptions(Summarize: false), CancellationToken.None);

                var status = loop.State.Status.CacheWarming!;
                Assert.Equal(CacheWarmingState.Inactive, status.State);
                Assert.Equal("conversation context changed", status.Reason);
                Assert.True(delay.Tokens[0].IsCancellationRequested);
            }
            finally
            {
                loop.Dispose();
            }
        }
    }

    [Fact]
    public async Task T39_mode_changes_follow_on_mode_changed_rules()
    {
        // 1) SetCacheWarmingMode(Off) 停掉已排定
        {
            var faux = new FauxProvider();
            var delay = new ManualCacheDelay();
            var (loop, _, _, _) = TestLoop.Create(
                models: new FixedModelPort(faux, WarmModel(faux)),
                model: new ModelOptions { CacheWarming = CacheWarmingMode.Idle },
                cacheWarmDelay: delay.Delay,
                cacheWarmNowTicks: new FakeCacheClock().Now);
            try
            {
                faux.SetResponses(new[] { Ok("real") });
                await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
                Assert.Equal(CacheWarmingState.Scheduled, loop.State.Status.CacheWarming!.State);
                await WaitUntilAsync(() => delay.PendingCount == 1, "timer scheduled");

                Assert.Equal(CacheWarmingMode.Off, loop.SetCacheWarmingMode(CacheWarmingMode.Off));
                var status = loop.State.Status.CacheWarming!;
                Assert.Equal(CacheWarmingState.Inactive, status.State);
                Assert.Equal("cache warming disabled", status.Reason);
                Assert.True(delay.Tokens[0].IsCancellationRequested);
            }
            finally
            {
                loop.Dispose();
            }
        }

        // 2) run 已 settle（phase Idle）后改 Streaming → Stop("agent run settled")
        {
            var faux = new FauxProvider();
            var delay = new ManualCacheDelay();
            var (loop, _, _, _) = TestLoop.Create(
                models: new FixedModelPort(faux, WarmModel(faux)),
                model: new ModelOptions { CacheWarming = CacheWarmingMode.Idle },
                cacheWarmDelay: delay.Delay,
                cacheWarmNowTicks: new FakeCacheClock().Now);
            try
            {
                faux.SetResponses(new[] { Ok("real") });
                await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
                Assert.Equal(CacheWarmingState.Scheduled, loop.State.Status.CacheWarming!.State);
                await WaitUntilAsync(() => delay.PendingCount == 1, "timer scheduled");

                Assert.Equal(CacheWarmingMode.Streaming, loop.SetCacheWarmingMode(CacheWarmingMode.Streaming));
                var status = loop.State.Status.CacheWarming!;
                Assert.Equal(CacheWarmingState.Inactive, status.State);
                Assert.Equal("agent run settled", status.Reason);
                Assert.True(delay.Tokens[0].IsCancellationRequested);
            }
            finally
            {
                loop.Dispose();
            }
        }

        // 3) run 未 settle（phase Streaming）时改 Streaming → 保留 run；随后 settle 才停
        using (var unit = new WarmUnit(CacheWarmingMode.Idle))
        {
            unit.Warmer.OnRequestCompleted(unit.Model, ShortTranscript(), Op());
            Assert.Equal(CacheWarmingState.Scheduled, unit.Warmer.CurrentStatus!.State);
            await WaitUntilAsync(() => unit.Delay.PendingCount == 1, "timer scheduled");

            Assert.Equal(CacheWarmingMode.Streaming, unit.Warmer.SetMode(CacheWarmingMode.Streaming));
            Assert.Equal(CacheWarmingState.Scheduled, unit.Warmer.CurrentStatus!.State);
            Assert.Null(unit.Warmer.CurrentStatus!.Reason);
            Assert.False(unit.Delay.Tokens[0].IsCancellationRequested);

            unit.Warmer.OnAgentSettled();
            Assert.Equal(CacheWarmingState.Inactive, unit.Warmer.CurrentStatus!.State);
            Assert.Equal("agent run settled", unit.Warmer.CurrentStatus!.Reason);

            // 再改 Off 仍写 "cache warming disabled"
            Assert.Equal(CacheWarmingMode.Off, unit.Warmer.SetMode(CacheWarmingMode.Off));
            Assert.Equal("cache warming disabled", unit.Warmer.CurrentStatus!.Reason);
        }

        // 4) 未 settle 时改 Off → 停
        using (var unit = new WarmUnit(CacheWarmingMode.Streaming))
        {
            unit.Warmer.OnRequestCompleted(unit.Model, ShortTranscript(), Op());
            await WaitUntilAsync(() => unit.Delay.PendingCount == 1, "timer scheduled");
            Assert.Equal(CacheWarmingMode.Off, unit.Warmer.SetMode(CacheWarmingMode.Off));
            Assert.Equal("cache warming disabled", unit.Warmer.CurrentStatus!.Reason);
            Assert.Equal(CacheWarmingState.Inactive, unit.Warmer.CurrentStatus!.State);
            Assert.True(unit.Delay.Tokens[0].IsCancellationRequested);
        }
    }

    [Fact]
    public async Task T39_dispose_async_cancels_pending_warm_timer()
    {
        var faux = new FauxProvider();
        var model = WarmModel(faux);
        var port = new FixedModelPort(faux, model);
        var clock = new FakeCacheClock();
        var delay = new ManualCacheDelay();

        var facts = SessionFacts.Create(null, "w", "k", null);
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        var context = new ContextAssembler(facts, null);
        var tools = new ToolRegistry(
            Array.Empty<ITool>(), Array.Empty<ITool>(), facts, state, events, Array.Empty<IToolGuard>(), "k");
        var options = new AgentSessionOptions("k", "sys", Array.Empty<ITool>())
        {
            Model = new ModelOptions
            {
                Default = new ModelRef(model.Provider, model.Id),
                CacheWarming = CacheWarmingMode.Idle,
            },
        };
        var loop = new AgentLoop(
            facts, context, tools, Array.Empty<IToolGuard>(), options, new TestHost(), events, port, state,
            settings: null, retryDelay: null, cacheWarmDelay: delay.Delay, cacheWarmNowTicks: clock.Now);
        var runtime = TestModelRuntime.ForFaux(faux);
        var extensions = new ExtensionRegistry(facts, state, context, tools, events, loop, runtime);
        var session = new AgentSession("k", facts, context, tools, loop, extensions, events, options, runtime);

        faux.SetResponses(new[] { Ok("real") });
        var result = await session.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(CacheWarmingState.Scheduled, session.Status.CacheWarming!.State);

        await WaitUntilAsync(() => delay.PendingCount == 1, "timer scheduled");
        var token = delay.Tokens[0];
        Assert.False(token.IsCancellationRequested);

        await session.DisposeAsync();
        Assert.True(token.IsCancellationRequested);            // Dispose → warmer.Cancel → 定时器 CTS 取消
    }

    /// <summary>Finding 7 回归：定时器任务里 <c>FireAsync</c> 抛异常必须有兜底（记诊断、停成 warm request failed），
    /// 不能变成未观察异常 / 卡在 Scheduled-Refreshing。</summary>
    [Fact]
    public async Task Timer_fire_exception_is_caught_reported_and_stops_the_run()
    {
        var nowCalls = 0;
        using var unit = new WarmUnit(CacheWarmingMode.Streaming, nowTicks: () =>
        {
            // 调用序：OnRequestCompleted 取一次 now、ScheduleLocked 取一次 next、FireAsync 取 now 时抛。
            if (Interlocked.Increment(ref nowCalls) >= 3) throw new InvalidOperationException("clock boom");
            return 0;
        });

        unit.Warmer.OnRequestCompleted(unit.Model, ShortTranscript(), Op());
        await WaitUntilAsync(() => unit.Delay.PendingCount == 1, "timer scheduled");
        unit.Delay.CompleteNext();

        await WaitUntilAsync(
            () => unit.Facts.Diagnostics.Any(d => d.Message == "缓存预热定时器失败：InvalidOperationException"),
            "timer failure diagnostic");
        await WaitUntilAsync(
            () => unit.Warmer.CurrentStatus!.State == CacheWarmingState.Inactive,
            "stopped after timer failure");

        Assert.Equal("warm request failed", unit.Warmer.CurrentStatus!.Reason);
        Assert.Equal(0, unit.Faux.State.CallCount);
    }

    /// <summary>Finding 7 回归：<c>OnAgentSettled</c> 在 finally 里——run ⑧ 的自动压缩抛异常时也要按档位 settle
    /// （否则 Streaming 档的排定停在 Scheduled）。</summary>
    [Fact]
    public async Task OnAgentSettled_runs_in_finally_when_auto_compaction_throws()
    {
        var faux = new FauxProvider();
        var model = WarmModel(faux) with { ContextWindow = 100 };
        var port = new FixedModelPort(faux, model);
        var delay = new ManualCacheDelay();
        var (loop, _, _, _) = TestLoop.Create(
            systemPrompt: "",
            models: port,
            model: new ModelOptions { CacheWarming = CacheWarmingMode.Streaming },
            cacheWarmDelay: delay.Delay,
            cacheWarmNowTicks: new FakeCacheClock().Now);
        try
        {
            loop.Compactor.SetStrategy(new ThrowingPlanStrategy());
            Assert.True(loop.SetAutoCompactionEnabled(true));

            faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("abcde")) });
            // 350 字符 prompt + 小窗口 100 → ⑧ 时 ContextPercent ≥ 85 触发自动压缩；Plan 抛异常从 RunAsync 逃出。
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => loop.RunAsync(new UserTrigger(new string('a', 350)), CancellationToken.None));
            Assert.Equal("plan boom", ex.Message);

            // 异常路径下 OnAgentSettled 仍被执行：Streaming 档 → Inactive / "agent run settled"。
            var status = Assert.IsType<CacheWarmingStatus>(loop.State.Status.CacheWarming);
            Assert.Equal(CacheWarmingState.Inactive, status.State);
            Assert.Equal("agent run settled", status.Reason);
        }
        finally
        {
            loop.Dispose();
        }
    }

    private sealed class ThrowingPlanStrategy : ICompactionStrategy
    {
        public CompactionPlan Plan(CompactionInput input) => throw new InvalidOperationException("plan boom");

        public Task<CompactionOutput> SummarizeAsync(CompactionPlan plan, CancellationToken ct)
            => throw new InvalidOperationException("unreachable");
    }

    // ═══════════════════════════════════════════════════════════════════
    // 测试夹具
    // ═══════════════════════════════════════════════════════════════════

    private sealed class FakeCacheClock
    {
        private long _ticks;

        internal long Now() => Volatile.Read(ref _ticks);

        internal void SetMs(long ms) => Volatile.Write(ref _ticks, ms * Stopwatch.Frequency / 1000);
    }

    private sealed class ManualCacheDelay
    {
        private readonly object _gate = new object();
        private readonly List<Entry> _entries = new List<Entry>();

        private sealed class Entry
        {
            internal TimeSpan Delay;
            internal CancellationToken Token;
            internal TaskCompletionSource<bool> Tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            internal bool Fired;
        }

        internal int Calls
        {
            get { lock (_gate) return _entries.Count; }
        }

        internal int PendingCount
        {
            get { lock (_gate) return _entries.Count(e => !e.Fired); }
        }

        internal IReadOnlyList<TimeSpan> Delays
        {
            get { lock (_gate) return _entries.Select(e => e.Delay).ToArray(); }
        }

        internal IReadOnlyList<CancellationToken> Tokens
        {
            get { lock (_gate) return _entries.Select(e => e.Token).ToArray(); }
        }

        internal Task Delay(TimeSpan delay, CancellationToken ct)
        {
            var entry = new Entry { Delay = delay, Token = ct };
            lock (_gate) _entries.Add(entry);
            if (ct.CanBeCanceled)
            {
                var token = ct;
                token.Register(() => entry.Tcs.TrySetCanceled(token));
            }
            return entry.Tcs.Task;
        }

        internal void CompleteNext()
        {
            Entry? next = null;
            lock (_gate)
            {
                for (var i = 0; i < _entries.Count; i++)
                {
                    if (_entries[i].Fired) continue;
                    _entries[i].Fired = true;
                    next = _entries[i];
                    break;
                }
            }

            next?.Tcs.TrySetResult(true);
        }
    }

    private sealed class FixedModelPort : IModelPort
    {
        private readonly FauxProvider _faux;
        private readonly Model _default;
        private readonly Dictionary<string, Model> _models = new Dictionary<string, Model>(StringComparer.Ordinal);

        internal FixedModelPort(FauxProvider faux, Model defaultModel, params Model[] extras)
        {
            _faux = faux;
            _default = defaultModel;
            _models[defaultModel.Id] = defaultModel;
            foreach (var m in extras) _models[m.Id] = m;
        }

        internal Model DefaultModel => _default;

        public Model? Resolve(ModelRef? preferred)
        {
            if (preferred is null) return _default;
            return _models.TryGetValue(preferred.Value.ModelId, out var m) ? m : null;
        }

        public StreamFn Stream => _faux.Provider.Stream;
    }

    private sealed class WarmUnit : IDisposable
    {
        private readonly List<CacheWarmingDecisionEvent> _hookEvents = new List<CacheWarmingDecisionEvent>();

        internal FauxProvider Faux { get; } = new FauxProvider();
        internal FakeCacheClock Clock { get; } = new FakeCacheClock();
        internal ManualCacheDelay Delay { get; } = new ManualCacheDelay();
        internal EventDispatcher Events { get; }
        internal SessionFacts Facts { get; }
        internal SessionState State { get; }
        internal FixedModelPort Port { get; }
        internal Model Model => Port.DefaultModel;
        internal CacheWarmer Warmer { get; }

        internal IReadOnlyList<CacheWarmingDecisionEvent> HookEvents
        {
            get { lock (_hookEvents) return _hookEvents.ToArray(); }
        }

        internal WarmUnit(
            CacheWarmingMode mode = CacheWarmingMode.Streaming,
            Func<FauxProvider, FixedModelPort>? portFactory = null,
            Func<CacheWarmingDecisionEvent, CacheWarmingDecisionEventResult?>? decide = null,
            Func<long>? nowTicks = null)
        {
            Events = new EventDispatcher("k");
            Facts = SessionFacts.Create(null, "w", "k", null);
            State = new SessionState("k", Events);
            Port = portFactory?.Invoke(Faux) ?? new FixedModelPort(Faux, WarmModel(Faux));
            Warmer = new CacheWarmer(Facts, State, Port, decide ?? Record, mode, Delay.Delay, nowTicks ?? Clock.Now);
        }

        private CacheWarmingDecisionEventResult? Record(CacheWarmingDecisionEvent evt)
        {
            lock (_hookEvents) _hookEvents.Add(evt);
            return null;
        }

        public void Dispose()
        {
            Warmer.Cancel();
            Facts.Dispose();
            Events.Dispose();
        }
    }
}
