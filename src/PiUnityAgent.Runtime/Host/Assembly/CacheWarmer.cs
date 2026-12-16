using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Events;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Types;
using AiCacheWarming = PiUnityAgent.Ai.Utils.CacheWarming;
using AiCacheWarmingAction = PiUnityAgent.Ai.Utils.CacheWarmingAction;
using AiCacheWarmingPhase = PiUnityAgent.Ai.Utils.CacheWarmingPhase;

namespace PiUnityAgent.Runtime.Host.Assembly;

/// <summary>缓存预热状态机（spec §4.5；<c>19</c> A.4e2 / <c>23</c> §六之二）：定时器、决策映射、扩展钩子与续命请求。</summary>
/// <remarks>
/// <para><b>模式</b>：初值 = <c>options.Model?.CacheWarming ?? Off</c>（框架默认不替 mod 花钱）。<see cref="SetMode"/> 按档重判
/// （<c>OnModeChanged</c>）：改 <c>Off</c> 一律 <c>Stop("cache warming disabled")</c>；改 <c>Streaming</c> 且当前 run 已 settle
/// （<c>phase == Idle</c>）→ <c>Stop("agent run settled")</c>；其余保留 run。</para>
/// <para><b>状态</b>：每次变化写 <see cref="SessionState.SetCacheWarmingStatus"/>（同一把锁内串行化，先换状态再返回）。
/// <c>Off</c> 且从未启用：<c>Status.CacheWarming</c> 恒 <c>null</c>（首次 <see cref="SetMode"/> 或首次捕获后才有状态对象）。</para>
/// <para><b>线程</b>：调用方是 loop 线程（请求完成 / run 收尾 / 导航 / 压缩）、主线程（<see cref="SetMode"/> / <see cref="Invalidate"/>）
/// 与定时器线程池任务（<see cref="FireAsync"/>）。所有字段由 <see cref="_lock"/> 护；<c>decide</c> 回调、模型流与落盘都在锁外调。
/// 定时器与在飞续命请求各有 CTS，停止 / 替换 / 取消时撤销。</para>
/// </remarks>
internal sealed class CacheWarmer
{
    private const string ReasonDisabled = "cache warming disabled";
    private const string ReasonWaiting = "waiting for first request";
    private const string ReasonSettled = "agent run settled";
    private const string ReasonContextChanged = "conversation context changed";
    private const string ReasonNotReplayable = "request cannot be replayed safely";
    private const string ReasonLifetimeUnavailable = "cache lifetime unavailable";
    private const string ReasonStreamingLimit = "one-hour safety limit reached";
    private const string ReasonIdleLimit = "30-minute idle safety limit reached";
    private const string ReasonBelowThreshold = "expected savings below threshold";
    private const string ReasonEconomicsUnavailable = "cache economics unavailable";
    private const string ReasonStoppedByExtension = "stopped by extension";
    private const string ReasonWarmFailed = "warm request failed";

    private readonly SessionFacts _facts;
    private readonly SessionState _state;
    private readonly IModelPort? _models;
    private readonly Func<CacheWarmingDecisionEvent, CacheWarmingDecisionEventResult?> _decide;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<long> _nowTicks;
    private readonly object _lock = new object();

    private CacheWarmingMode _mode;
    private int _generation;
    private CacheWarmingStatus? _status;
    private ActiveRun? _run;

    /// <summary>建一个预热器。</summary>
    /// <param name="facts">事实底座（续命成功写 <c>UsageEntry</c>）。</param>
    /// <param name="state">会话运行态（<c>Status.CacheWarming</c> 的写面）。</param>
    /// <param name="models">模型端口（续命请求直接走它，不经 <c>StreamFn</c>）；<c>null</c> = 续命必败。</param>
    /// <param name="decide">扩展决策链（<c>ExtensionRegistry.EvaluateCacheWarmingDecision</c>）；只在定时器到点时调。</param>
    /// <param name="initialMode">初值（<c>options.Model?.CacheWarming ?? Off</c>）。</param>
    /// <param name="delay">定时器延迟接缝；<c>null</c> → <see cref="Task.Delay(TimeSpan, CancellationToken)"/>。</param>
    /// <param name="nowTicks">时钟接缝；<c>null</c> → <see cref="Stopwatch.GetTimestamp()"/>。</param>
    internal CacheWarmer(
        SessionFacts facts,
        SessionState state,
        IModelPort? models,
        Func<CacheWarmingDecisionEvent, CacheWarmingDecisionEventResult?> decide,
        CacheWarmingMode initialMode,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<long>? nowTicks = null)
    {
        _facts = facts ?? throw new ArgumentNullException(nameof(facts));
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _models = models;
        _decide = decide ?? throw new ArgumentNullException(nameof(decide));
        _delay = delay ?? Task.Delay;
        _nowTicks = nowTicks ?? Stopwatch.GetTimestamp;
        _mode = initialMode;

        if (initialMode != CacheWarmingMode.Off)
        {
            _status = InactiveStatus(ReasonWaiting);
            _state.SetCacheWarmingStatus(_status);
        }
    }

    /// <summary>当前预热档位。</summary>
    internal CacheWarmingMode Mode
    {
        get
        {
            lock (_lock) return _mode;
        }
    }

    /// <summary>最近一次写入 <see cref="SessionState"/> 的状态（<c>null</c> = Off 且从未启用）。</summary>
    internal CacheWarmingStatus? CurrentStatus
    {
        get
        {
            lock (_lock) return _status;
        }
    }

    /// <summary>设置档位并协调当前排定（<c>OnModeChanged</c>，spec §4.5）；返回生效值。</summary>
    /// <param name="mode">新档位。</param>
    /// <returns><paramref name="mode"/> 原样。</returns>
    internal CacheWarmingMode SetMode(CacheWarmingMode mode)
    {
        lock (_lock)
        {
            _mode = mode;

            if (mode == CacheWarmingMode.Off)
            {
                StopLocked(ReasonDisabled);
                return mode;
            }

            var run = _run;
            if (run is not null)
            {
                if (mode == CacheWarmingMode.Streaming && run.Phase == CacheWarmingPhase.Idle)
                {
                    StopLocked(ReasonSettled);
                    return mode;
                }

                // 保留 run（未 settle 或已是 Idle 档）：写回当前状态（同值由 SessionState 早退）。
                PublishLocked(_status ?? InactiveStatus(ReasonWaiting));
                return mode;
            }

            PublishLocked(InactiveStatus(ReasonWaiting));
            return mode;
        }
    }

    /// <summary>每次真实请求（非预热）拿到终态 assistant 后调用（spec §4.5 的捕获）。</summary>
    /// <param name="model">本次请求实际使用的模型。</param>
    /// <param name="transcript">本次请求的完整消息（含 system；调用方已做快照）。</param>
    /// <param name="options">本次请求生效的选项（<c>ApplyParamsTo</c> 之后）。</param>
    internal void OnRequestCompleted(Model model, IReadOnlyList<Message> transcript, SimpleStreamOptions options)
    {
        if (model is null) throw new ArgumentNullException(nameof(model));
        if (transcript is null) throw new ArgumentNullException(nameof(transcript));
        if (options is null) throw new ArgumentNullException(nameof(options));

        var snapshot = new List<Message>(transcript.Count);
        for (var i = 0; i < transcript.Count; i++) snapshot.Add(transcript[i]);

        lock (_lock)
        {
            // 新真实请求替换旧 run：旧定时器 / 在飞续命一并作废。
            _generation++;
            var previous = _run;
            _run = null;
            if (previous is not null) CancelRun(previous);

            if (_mode == CacheWarmingMode.Off)
            {
                // 从未启用：不写状态（保持 null）；已写过（SetCacheWarmingMode(Off)）则刷新 disabled。
                if (_status is not null) PublishLocked(InactiveStatus(ReasonDisabled));
                return;
            }

            if (!AiCacheWarming.IsCacheWarmingReplayable(model, options))
            {
                StopLocked(ReasonNotReplayable);
                return;
            }

            var ttlMs = AiCacheWarming.GetPromptCacheTtlMs(model, options);
            if (ttlMs is null)
            {
                StopLocked(ReasonLifetimeUnavailable);
                return;
            }

            var delayMs = AiCacheWarming.GetCacheWarmingDelayMs(ttlMs.Value);
            if (delayMs is null)
            {
                StopLocked(ReasonLifetimeUnavailable);
                return;
            }

            var now = _nowTicks();
            var run = new ActiveRun(model, snapshot, options, ttlMs.Value, delayMs.Value, now, _generation);
            _run = run;
            ScheduleLocked(run);
        }
    }

    /// <summary>run ⑧ 收尾：Streaming 档停；Idle 档转 idle 阶段并检查 30 分钟安全窗。</summary>
    internal void OnAgentSettled()
    {
        lock (_lock)
        {
            var run = _run;
            if (run is null) return;

            if (_mode == CacheWarmingMode.Streaming)
            {
                StopLocked(ReasonSettled);
                return;
            }

            if (_mode != CacheWarmingMode.Idle) return;

            run.Phase = CacheWarmingPhase.Idle;
            var idleLimitTicks = MsToTicks(AiCacheWarming.MaxIdleAgeMs);
            var now = _nowTicks();
            if (run.NextWarmAt > run.StartedAt + idleLimitTicks || now >= run.StartedAt + idleLimitTicks)
            {
                StopLocked(ReasonIdleLimit, run.Decision, run.ExtensionOverride);
                return;
            }

            // 续命在飞时保持 Refreshing（等它落地后按 Idle 阶段重排）；否则刷新 Scheduled 的等待状态。
            if (!run.Refreshing)
            {
                PublishLocked(new CacheWarmingStatus(
                    CacheWarmingState.Scheduled, null, run.NextWarmAt, run.Decision, run.ExtensionOverride));
            }
        }
    }

    /// <summary>会话上下文变了（SetModel / NavigateTreeAsync / Compaction）：停掉旧排定。</summary>
    /// <param name="reason">停止理由（调用方传 <c>"conversation context changed"</c>）。</param>
    internal void Invalidate(string reason)
    {
        lock (_lock)
        {
            if (_mode == CacheWarmingMode.Off) return;
            if (_run is null) return;
            StopLocked(string.IsNullOrEmpty(reason) ? ReasonContextChanged : reason);
        }
    }

    /// <summary>销毁：撤销定时器与在飞续命（不写状态）。</summary>
    internal void Cancel()
    {
        lock (_lock)
        {
            _generation++;
            var run = _run;
            _run = null;
            if (run is not null) CancelRun(run);
        }
    }

    // ── 排定与落定 ──

    /// <summary>按当前 run 的 delay 排下一次定时器（含安全窗检查）；调用方持 <see cref="_lock"/>。</summary>
    private void ScheduleLocked(ActiveRun run)
    {
        var now = _nowTicks();
        var next = now + MsToTicks(run.DelayMs);
        var isIdle = run.Phase == CacheWarmingPhase.Idle;
        var limitTicks = MsToTicks(isIdle ? AiCacheWarming.MaxIdleAgeMs : AiCacheWarming.MaxAgeMs);
        if (next > run.StartedAt + limitTicks)
        {
            StopLocked(isIdle ? ReasonIdleLimit : ReasonStreamingLimit, run.Decision, run.ExtensionOverride);
            return;
        }

        run.NextWarmAt = next;
        var cts = new CancellationTokenSource();
        run.TimerCts = cts;

        PublishLocked(new CacheWarmingStatus(
            CacheWarmingState.Scheduled, null, next, run.Decision, run.ExtensionOverride));

        _ = Task.Run(() => TimerLoopAsync(run, cts));
    }

    private async Task TimerLoopAsync(ActiveRun run, CancellationTokenSource cts)
    {
        try
        {
            await _delay(TimeSpan.FromMilliseconds(run.DelayMs), cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception)
        {
            return;
        }
        finally
        {
            cts.Dispose();
        }

        // Finding 7：定时器任务在 Task.Run 里 fire-and-forget——FireAsync 的任何逃逸异常都会变成未观察异常。
        // 兜底记诊断（不带正文），并尽量把仍在排定的 run 收成 "warm request failed"（避免 Refreshing / Scheduled 卡住）。
        try
        {
            await FireAsync(run).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                lock (_lock)
                {
                    if (IsCurrentLocked(run)) StopLocked(ReasonWarmFailed, run.Decision, run.ExtensionOverride);
                }
            }
            catch
            {
                // 收尾 also best-effort：诊断比状态更重要。
            }

            _facts.ReportDiagnostic("缓存预热定时器失败：" + ex.GetType().Name);
        }
    }

    /// <summary>定时器到点（spec §4.5 的六步）：校验 → 评估 → 问扩展 → 停下或发续命请求。</summary>
    private async Task FireAsync(ActiveRun run)
    {
        CacheWarmingDecision framework;
        lock (_lock)
        {
            if (!IsCurrentLocked(run)) return;

            var now = _nowTicks();
            var isIdle = run.Phase == CacheWarmingPhase.Idle;
            var limitTicks = MsToTicks(isIdle ? AiCacheWarming.MaxIdleAgeMs : AiCacheWarming.MaxAgeMs);
            if (now - run.StartedAt > limitTicks)
            {
                StopLocked(isIdle ? ReasonIdleLimit : ReasonStreamingLimit, run.Decision, run.ExtensionOverride);
                return;
            }

            // 刷新截止点：到点后若已晚于 nextWarmAt + (ttl - delay) / 2，缓存余命不足以覆盖这次续命。
            var deadline = run.NextWarmAt + MsToTicks((run.TtlMs - run.DelayMs) / 2);
            if (now > deadline)
            {
                StopLocked(ReasonLifetimeUnavailable, run.Decision, run.ExtensionOverride);
                return;
            }

            var promptTokens = TokenEstimator.EstimateMessages(run.Transcript);
            var phaseString = isIdle ? AiCacheWarmingPhase.Idle : AiCacheWarmingPhase.Streaming;
            var ai = AiCacheWarming.EvaluateCacheWarming(run.Model, promptTokens, phaseString, run.Options);
            framework = MapDecision(ai);
        }

        // 扩展决策链：锁外调（回调里可能反过来碰本类）；异常回退框架决定（注册表通常已吞，直接注入的 decide 也可能抛）。
        CacheWarmingDecisionEventResult? extensionResult;
        try
        {
            extensionResult = _decide(new CacheWarmingDecisionEvent(
                framework.WarmCost, framework.MissCost, framework.ContinuationProbability, framework.Action));
        }
        catch (Exception)
        {
            extensionResult = null;
        }

        var effectiveAction = extensionResult?.Action ?? framework.Action;
        var extensionOverride = effectiveAction != framework.Action;

        if (effectiveAction == CacheWarmingAction.Stop)
        {
            string reason;
            if (extensionOverride)
            {
                reason = string.IsNullOrEmpty(extensionResult?.Reason)
                    ? ReasonStoppedByExtension
                    : extensionResult!.Reason!;
            }
            else
            {
                reason = framework.EconomicsAvailable ? ReasonBelowThreshold : ReasonEconomicsUnavailable;
            }

            lock (_lock)
            {
                if (!IsCurrentLocked(run)) return;
                StopLocked(reason, framework, extensionOverride);
            }

            return;
        }

        // action == Warm：进入 Refreshing 并在飞续命请求。
        CancellationTokenSource warmCts;
        lock (_lock)
        {
            if (!IsCurrentLocked(run)) return;

            run.Decision = framework;
            run.ExtensionOverride = extensionOverride;
            run.Refreshing = true;
            warmCts = new CancellationTokenSource();
            run.WarmCts = warmCts;
            PublishLocked(new CacheWarmingStatus(
                CacheWarmingState.Refreshing, null, null, framework, extensionOverride));
        }

        AssistantMessage? final = null;
        var failed = false;
        var wasCancelled = false;
        try
        {
            if (_models is null)
            {
                failed = true;
            }
            else
            {
                var warmOptions = AiCacheWarming.GetCacheWarmingRequestOptions(run.Options);
                var stream = _models.Stream(
                    run.Model,
                    new TranscriptContext { Messages = run.Transcript },
                    warmOptions);
                final = await stream.WaitForDoneAsync(warmCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            wasCancelled = true;
        }
        catch (Exception)
        {
            failed = true;
        }
        finally
        {
            try
            {
                warmCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }

            lock (_lock)
            {
                if (ReferenceEquals(run.WarmCts, warmCts))
                {
                    run.WarmCts = null;
                    run.Refreshing = false;
                }
            }
        }

        if (wasCancelled || warmCts.IsCancellationRequested) return;

        if (failed || final is null || final.StopReason == StopReason.Error || final.StopReason == StopReason.Aborted)
        {
            lock (_lock)
            {
                if (IsCurrentLocked(run)) StopLocked(ReasonWarmFailed, framework, extensionOverride);
            }

            return;
        }

        // 成功：写一条 UsageEntry（不发事件；落盘失败吞掉，不影响重排）。
        try
        {
            await _facts.AppendAsync(new UsageEntry
            {
                Kind = "cache_warm",
                Provider = run.Model.Provider,
                Model = run.Model.Id,
                Usage = final.Usage,
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        lock (_lock)
        {
            if (!IsCurrentLocked(run)) return;
            run.Decision = framework;
            run.ExtensionOverride = extensionOverride;
            ScheduleLocked(run);
        }
    }

    // ── 状态写入（调用方持 _lock） ──

    private bool IsCurrentLocked(ActiveRun run)
        => ReferenceEquals(_run, run) && _generation == run.Generation && !run.Cancelled;

    private CacheWarmingStatus StopLocked(string reason, CacheWarmingDecision? decision = null, bool extensionOverride = false)
    {
        _generation++;
        var run = _run;
        _run = null;
        if (run is not null)
        {
            run.Cancelled = true;
            CancelRun(run);
        }

        var status = new CacheWarmingStatus(
            CacheWarmingState.Inactive, reason, null, decision, extensionOverride);
        PublishLocked(status);
        return status;
    }

    private void PublishLocked(CacheWarmingStatus status)
    {
        _status = status;
        _state.SetCacheWarmingStatus(status);
    }

    private static CacheWarmingStatus InactiveStatus(string reason)
        => new CacheWarmingStatus(CacheWarmingState.Inactive, reason, null, null, false);

    private static void CancelRun(ActiveRun run)
    {
        CancelQuietly(run.TimerCts);
        CancelQuietly(run.WarmCts);
    }

    private static void CancelQuietly(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static long MsToTicks(long ms)
        => ms * Stopwatch.Frequency / 1000;

    private static CacheWarmingDecision MapDecision(PiUnityAgent.Ai.Utils.CacheWarmingDecision ai)
        => new CacheWarmingDecision(
            ai.Phase == AiCacheWarmingPhase.Idle ? CacheWarmingPhase.Idle : CacheWarmingPhase.Streaming,
            (decimal)ai.WarmCost,
            (decimal)ai.MissCost,
            (float)ai.ContinuationProbability,
            (decimal)ai.ExpectedSavings,
            ai.EconomicsAvailable,
            ai.Action == AiCacheWarmingAction.Warm ? CacheWarmingAction.Warm : CacheWarmingAction.Stop);

    /// <summary>一次捕获的真实请求 + 它的预热排定（spec §4.5 的 <c>ActiveRun</c>）。</summary>
    private sealed class ActiveRun
    {
        internal ActiveRun(
            Model model,
            IReadOnlyList<Message> transcript,
            SimpleStreamOptions options,
            long ttlMs,
            int delayMs,
            long startedAt,
            int generation)
        {
            Model = model;
            Transcript = transcript;
            Options = options;
            TtlMs = ttlMs;
            DelayMs = delayMs;
            StartedAt = startedAt;
            Generation = generation;
            Phase = CacheWarmingPhase.Streaming;
        }

        internal Model Model { get; }
        internal IReadOnlyList<Message> Transcript { get; }
        internal SimpleStreamOptions Options { get; }
        internal long TtlMs { get; }
        internal int DelayMs { get; }
        internal long StartedAt { get; }
        internal int Generation { get; }
        internal long NextWarmAt { get; set; }
        internal CacheWarmingPhase Phase { get; set; }
        internal CacheWarmingDecision? Decision { get; set; }
        internal bool ExtensionOverride { get; set; }
        internal bool Refreshing { get; set; }
        internal bool Cancelled { get; set; }
        internal CancellationTokenSource? TimerCts { get; set; }
        internal CancellationTokenSource? WarmCts { get; set; }
    }
}
