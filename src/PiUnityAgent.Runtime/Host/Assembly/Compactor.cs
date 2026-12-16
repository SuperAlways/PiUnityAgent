using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

// P5.6 的压缩编排（spec §4.8）：RunAsync 的 11 步、AbortAsync、自动阈值与启用槽。
//
// 六条不能改错的规则：
//  ① 调用方（AgentLoop.CompactAsync）已持 AgentLoop._gate：同一时刻只有一个压缩在跑。
//     本类只在自己的字段上守 _lock，不碰 AgentLoop 的门，也不认识 AgentLoop。
//  ② 事件只在真正进入摘要之后发：AlreadyCompacted / NothingToCompact 无事件；
//     CompactionStarted 只在 SummarizeAsync 之前发；CompactionEnded 三种终态（Completed / Cancelled / Failed）都发。
//  ③ 共享字段（_strategy / _pendingEnabled / _pending / _compactionCts / _runningTcs）一律由 _lock 护；
//     锁内不 await、不 Publish、不 Cancel（Cancel 会同步跑注册回调）——锁外做，避免把订阅者/续体拉进锁里。
//  ④ AbortAsync 先取消 pending（等门的排队请求立刻以 Cancelled 返回），再取消正在跑的，并等 _runningTcs 真停；不抛。
//  ⑤ 摘要失败 / 取消 / 空摘要 / 快照·写档·刷新失败都落成 CompactionEnded 的 Failed / Cancelled，
//     不让业务异常从 RunAsync 逃出去（D-328）。
//  ⑥ 摘要成功之后写 entry 用 CancellationToken.None：落盘一旦开始就不该被外部 token 撤回（spec §4.8-5）。

/// <summary>压缩编排：<see cref="RunAsync"/> 的 11 步、<see cref="AbortAsync"/>、自动阈值与启用槽（spec §4.8）。</summary>
/// <remarks>
/// <para><b>为什么压成独立一个类</b>：<c>AgentLoop</c> 的门是「有 run 在跑」的原子判据，压缩排它但不属于 run；
/// 把编排抽出来，loop 只负责「拿门 → 调 RunAsync → 放门」，本类负责窗口 / 预算 / 策略 / 事件 / 结果报告。</para>
/// <para><b>三回调代替认识上下文</b>（<c>R3</c>）：<c>snapshotSystemMessage</c>（压缩时刻现拼 system 快照）、
/// <c>measureTokens</c>（与 <c>GetContextUsageAsync</c> 同口径的完整 Tokens）、<c>refreshMessagesFromPath</c>
/// （写档后重投影 + <c>PublishMessages</c>）都归 <c>AgentLoop</c>——本类不引 <c>ContextAssembler</c>，
/// 也不碰 <c>SessionState.Messages</c>。</para>
/// <para><b>缓存字段全在锁里</b>：<see cref="_strategy"/> 可被 <see cref="SetStrategy"/> 从任意线程替换；
/// <see cref="_pending"/> 由主线程的 <see cref="BeginPending"/>/<see cref="EndPending"/> 与
/// <see cref="AbortAsync"/> 并发读写；<see cref="_compactionCts"/>/<see cref="_runningTcs"/> 由 loop 线程写、
/// <see cref="AbortAsync"/> 从任意线程读。</para>
/// <para><b>默认策略的 <c>Configure</c> 在锁外调</b>：同一时刻只有一个压缩（调用方持门），策略实例本身不做并发保护；
/// 自定义策略不是 <see cref="DefaultCompactionStrategy"/>，自然跳过这一步。</para>
/// </remarks>
internal sealed class Compactor
{
    /// <summary>自动压缩的上下文占用阈值（百分比；spec §4.8）。</summary>
    internal const int AutoCompactThresholdPercent = 85;

    /// <summary><see cref="CompactionParameters.TargetRatio"/> 为 <c>null</c> 时的默认目标比例（spec §4.8-3）。</summary>
    private const float DefaultTargetRatio = 0.4f;

    /// <summary><c>ContextWindow &lt;= 0</c> 时的兜底预算（token；pi 默认 <c>KeepRecentTokens</c>）。</summary>
    private const int DefaultBudgetTokens = 20000;

    private readonly SessionFacts _facts;
    private readonly SessionState _state;
    private readonly EventDispatcher _events;
    private readonly ModelController _modelController;
    private readonly Func<SystemMessage> _snapshotSystemMessage;
    private readonly Func<Task<int?>> _measureTokens;
    private readonly Action _refreshMessagesFromPath;

    /// <summary>本类全部共享字段的锁（<b>不是</b> <c>AgentLoop._gate</c>；锁内不 await / 不 Publish / 不 Cancel）。</summary>
    private readonly object _lock = new object();

    /// <summary>当前生效的压缩策略；初值 = <see cref="DefaultCompactionStrategy"/>（spec §4.9）。</summary>
    private ICompactionStrategy _strategy;

    /// <summary><c>OnBeforeCompact</c> 的注册面钩子（阻断型：只否决这一次）；null = 未挂钩。由 <see cref="_lock"/> 护。</summary>
    private Func<CompactProposal, CancellationToken, Task<CompactDecision?>>? _beforeCompact;

    /// <summary>run 中排队的自动压缩开关（<see cref="SetEnabledQueued"/> 写入；<see cref="ApplyPending"/> 取走）。</summary>
    private bool? _pendingEnabled;

    /// <summary>等门中的压缩请求的取消源（<see cref="BeginPending"/> 登记、<see cref="EndPending"/> 摘除、<see cref="AbortAsync"/> 取消）。</summary>
    private readonly List<CancellationTokenSource> _pending = new List<CancellationTokenSource>();

    /// <summary>正在跑的压缩的取消源（<see cref="AbortAsync"/> 的 <c>Cancel()</c> 打在这上面）；null = 没有在跑。</summary>
    private CancellationTokenSource? _compactionCts;

    /// <summary>正在跑的压缩的收口信号（<see cref="AbortAsync"/> 等它）；null = 没有在跑。</summary>
    private TaskCompletionSource<bool>? _runningTcs;

    /// <summary>装配：默认策略就地建；三回调由 <c>AgentLoop</c> 提供（<c>R3</c>）。</summary>
    /// <param name="facts">会话事实底座（<c>Index.Path</c> / <c>AppendAsync</c>）。</param>
    /// <param name="state">会话运行态（<c>IsCompacting</c> / <c>ContextWindow</c> / <c>ContextTokens</c> / <c>AutoCompactionEnabled</c>）。</param>
    /// <param name="events">事件分发器（<c>CompactionStarted</c> / <c>EntryAppended</c> / <c>CompactionEnded</c>）。</param>
    /// <param name="options">会话装配选项（交给默认策略；本类不读）。</param>
    /// <param name="models">模型端口；<c>null</c> = 默认策略摘要时抛「no model available」。</param>
    /// <param name="modelController">模型控制（解析当前模型 → 结果的 <c>ModelUsed</c>）。</param>
    /// <param name="snapshotSystemMessage">压缩时刻现拼的 system 快照（写进 <see cref="CompactionEntry.SystemMessage"/>）。</param>
    /// <param name="measureTokens">当前投影的完整 Tokens（与 <c>GetContextUsageAsync</c> 同口径；<c>null</c> → 0）。</param>
    /// <param name="refreshMessagesFromPath">写档后重投影 + <c>PublishMessages</c>。</param>
    /// <exception cref="ArgumentNullException"><paramref name="facts"/> / <paramref name="state"/> / <paramref name="events"/> /
    /// <paramref name="options"/> / <paramref name="modelController"/> / 三回调为 <c>null</c>。</exception>
    internal Compactor(
        SessionFacts facts, SessionState state, EventDispatcher events,
        AgentSessionOptions options, IModelPort? models, ModelController modelController,
        Func<SystemMessage> snapshotSystemMessage,      // 压缩时刻现拼的 system 快照
        Func<Task<int?>> measureTokens,                 // 当前投影的完整 Tokens（GetContextUsageAsync 同口径）
        Action refreshMessagesFromPath)                 // 写档后重投影 + PublishMessages
    {
        _facts = facts ?? throw new ArgumentNullException(nameof(facts));
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        if (options is null) throw new ArgumentNullException(nameof(options));
        _modelController = modelController ?? throw new ArgumentNullException(nameof(modelController));
        _snapshotSystemMessage = snapshotSystemMessage ?? throw new ArgumentNullException(nameof(snapshotSystemMessage));
        _measureTokens = measureTokens ?? throw new ArgumentNullException(nameof(measureTokens));
        _refreshMessagesFromPath = refreshMessagesFromPath ?? throw new ArgumentNullException(nameof(refreshMessagesFromPath));
        _strategy = new DefaultCompactionStrategy(facts, models, modelController, state, options);
    }

    /// <summary>是否正在压缩（<b>等于</b> <c>state.Status.IsCompacting</c>；不另存一份真相）。</summary>
    internal bool IsCompacting => _state.Status.IsCompacting;

    /// <summary>是否有等门中的压缩请求（<see cref="BeginPending"/> 登记、<see cref="EndPending"/> 摘除、<see cref="AbortAsync"/> 取消）。</summary>
    /// <remarks>锁内读 <see cref="_pending"/>；<see cref="AgentLoop.AbortAsync"/> 用它在调用前快照 <c>StoppedCompaction</c>——
    /// 只在 <see cref="IsCompacting"/> 为真时调 <see cref="AbortAsync"/> 会漏掉还在等门的压缩（spec §4.10 / §7.2-26）。</remarks>
    internal bool HasPendingRequests
    {
        get
        {
            lock (_lock) return _pending.Count > 0;
        }
    }

    /// <summary>换压缩策略（扩展注册面）。</summary>
    /// <param name="strategy">新策略；<c>null</c> 不合法。</param>
    /// <exception cref="ArgumentNullException"><paramref name="strategy"/> 为 <c>null</c>。</exception>
    internal void SetStrategy(ICompactionStrategy strategy)
    {
        if (strategy is null) throw new ArgumentNullException(nameof(strategy));

        lock (_lock) _strategy = strategy;
    }

    /// <summary>当前生效的压缩策略（扩展注册面；锁内读 <see cref="_strategy"/>）。</summary>
    internal ICompactionStrategy CurrentStrategy
    {
        get
        {
            lock (_lock) return _strategy;
        }
    }

    /// <summary>挂 / 摘 <c>OnBeforeCompact</c> 钩子（扩展注册面；锁内换引用）。</summary>
    /// <param name="hook">切点算完、真压之前的裁决回调；<c>null</c> = 摘钩。</param>
    /// <remarks>钩子只看到一份 <see cref="CompactProposal"/> 快照（不改切点）；返回 <c>null</c> 或 <c>Allow = true</c> = 照常压，
    /// <c>Allow = false</c> = 否决这一次。</remarks>
    internal void SetBeforeCompactHook(Func<CompactProposal, CancellationToken, Task<CompactDecision?>>? hook)
    {
        lock (_lock) _beforeCompact = hook;
    }

    /// <summary>建一个链接调用方 token 的取消源并登记进 pending 集合（<c>AgentLoop.CompactAsync</c> 等门用）。</summary>
    /// <param name="ct">调用方 token（压缩请求的外部取消）。</param>
    /// <returns>已登记的新 CTS；用完必须交给 <see cref="EndPending"/>。</returns>
    internal CancellationTokenSource BeginPending(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_lock) _pending.Add(cts);
        return cts;
    }

    /// <summary>从 pending 集合移除并释放取消源（<see cref="BeginPending"/> 的配对收尾）。</summary>
    /// <param name="cts">之前登记过的取消源。</param>
    /// <exception cref="ArgumentNullException"><paramref name="cts"/> 为 <c>null</c>。</exception>
    internal void EndPending(CancellationTokenSource cts)
    {
        if (cts is null) throw new ArgumentNullException(nameof(cts));

        lock (_lock) _pending.Remove(cts);
        cts.Dispose();
    }

    /// <summary>执行一次压缩（spec §4.8 步骤 1–11；调用方已持 <c>AgentLoop._gate</c>）。</summary>
    /// <param name="mode">压缩时机：只允许 <see cref="CompactionMode.AfterRun"/> / <see cref="CompactionMode.Interrupt"/>。</param>
    /// <param name="p">压缩参数（自定义要求 + 目标比例）；<c>null</c> = 默认。</param>
    /// <param name="ct">取消：入口已取消 → 直接 <see cref="CompactionStatus.Cancelled"/>（无事件）；摘要中途取消 → 同上但发 <c>CompactionEnded</c>。</param>
    /// <returns>结果报告（<see cref="CompactionResult"/>）；业务失败编码在 <see cref="CompactionStatus"/> 里而不抛。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> 不是已知的两种时机。</exception>
    /// <remarks>
    /// <para><b>窗口</b>：从最后一条 <see cref="CompactionEntry"/>（含）起的尾部；没有则整条 path。
    /// 前导 compaction 的正文由默认策略的增量模板带给模型，不重复进摘要输入。</para>
    /// <para><b>预算</b>：<c>ContextWindow &gt; 0</c> → <c>(int)(ContextWindow × (p?.TargetRatio ?? 0.4f))</c>；
    /// <c>ContextWindow &lt;= 0</c> → 20000；低于 1 取 1。</para>
    /// <para><b>收口顺序</b>：<c>IsCompacting(true)</c> → linked CTS / <c>_runningTcs</c> 登记 → 默认策略 <c>Configure</c> →
    /// 计时 + <c>CompactionStarted</c> → <c>SummarizeAsync</c> →（成功）写 entry → <c>EntryAppended</c> →
    /// 清 <c>ContextTokens</c> + 无条件 <c>refreshMessagesFromPath</c> → 量 <c>TokensAfter</c> → <c>CompactionEnded</c> →
    /// <c>finally</c> 清字段、<c>IsCompacting(false)</c>、放行 <c>_runningTcs</c>、释放 CTS。</para>
    /// <para><b>失败编码</b>：发出 <c>CompactionStarted</c> 之后，摘要失败 / 取消与快照·写档·刷新异常都编码成
    /// <see cref="CompactionStatus.Failed"/> / <see cref="CompactionStatus.Cancelled"/> 并恰发一次 <c>CompactionEnded</c>，
    /// 不让业务异常逃出 <see cref="RunAsync"/>（D-328）；快照在写档之前求值。</para>
    /// <para><b>写 entry 的字段</b>：<c>Summary</c> / <c>FirstKeptEntryId</c>（输出为空则回退 plan 的）/
    /// <c>TokensBefore</c> = plan 的 / <c>SystemMessage</c> = 快照 / <c>FromHook = false</c> /
    /// <c>Details</c> = 输出的 / <c>UsageStats</c> = 输出的。</para>
    /// <para><b><c>OnBeforeCompact</c> 否决</b>：不进压缩态、无事件、无 entry，返回 <see cref="CompactionStatus.Cancelled"/>
    /// + <see cref="CompactDecision.Reason"/>；钩子抛 <see cref="OperationCanceledException"/> 或钩子返回后 <c>ct</c> 已取消
    /// 同样返回 <see cref="CompactionStatus.Cancelled"/>（无事件）。钩子只在计划非空之后才被问（<c>AlreadyCompacted</c> /
    /// <c>NothingToCompact</c> 不问）。</para>
    /// </remarks>
    internal async Task<CompactionResult> RunAsync(CompactionMode mode, CompactionParameters? p, CancellationToken ct)
    {
        // 1. 模式校验 + 入口取消（不抛、无事件）。
        if (mode != CompactionMode.AfterRun && mode != CompactionMode.Interrupt)
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "未知的压缩模式。");

        if (ct.IsCancellationRequested)
            return new CompactionResult(CompactionStatus.Cancelled, null, 0, 0, 0, 0, TimeSpan.Zero, null, null);

        // 2. 空分支 / 叶子已是 compaction → AlreadyCompacted（无事件、无 entry）。
        var path = _facts.Index.Path;
        if (path.Count == 0 || path[path.Count - 1] is CompactionEntry)
            return new CompactionResult(CompactionStatus.AlreadyCompacted, null, 0, 0, 0, 0, TimeSpan.Zero, null, null);

        // 3. 窗口 = 从最后一条 CompactionEntry（含）起的尾部；没有则整条 path。
        var windowStart = 0;
        for (var i = path.Count - 1; i >= 0; i--)
        {
            if (path[i] is CompactionEntry)
            {
                windowStart = i;
                break;
            }
        }

        var window = new SessionEntry[path.Count - windowStart];
        for (var i = 0; i < window.Length; i++) window[i] = path[windowStart + i];
        var lastCompaction = window[0] as CompactionEntry;

        // 4. 预算 + 切点计划；空计划 / 空切点 → NothingToCompact（无事件、无 entry）。
        var contextWindow = _state.Status.ContextWindow;
        var budget = contextWindow > 0
            ? (int)(contextWindow * (p?.TargetRatio ?? DefaultTargetRatio))
            : DefaultBudgetTokens;
        if (budget < 1) budget = 1;

        ICompactionStrategy strategy;
        lock (_lock) strategy = _strategy;

        var input = new CompactionInput
        {
            Window = window,
            Budget = budget,
            CurrentSummary = lastCompaction?.Summary,
        };
        var plan = strategy.Plan(input);
        if (plan.EntriesToCompact.Count == 0 || string.IsNullOrEmpty(plan.FirstKeptEntryId))
        {
            return new CompactionResult(
                CompactionStatus.NothingToCompact, null,
                plan.TokensBefore, plan.TokensBefore,
                0, 0, TimeSpan.Zero, null, null);
        }

        // 4.5 OnBeforeCompact：切点算完、真压之前问钩子（阻断型，只否决这一次）；否决 / 取消不进压缩态、无事件。
        var proposal = new CompactProposal
        {
            EntriesToCompact = plan.EntriesToCompact,
            FirstKeptEntryId = plan.FirstKeptEntryId,
            TokensBefore = plan.TokensBefore,
            CurrentSummary = lastCompaction?.Summary,
            Mode = mode,
            CustomInstructions = p?.CustomInstructions,
        };
        Func<CompactProposal, CancellationToken, Task<CompactDecision?>>? hook;
        lock (_lock) hook = _beforeCompact;
        CompactDecision? decision = null;
        if (hook is not null)
        {
            try
            {
                decision = await hook(proposal, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return new CompactionResult(CompactionStatus.Cancelled, null, 0, 0, 0, 0, TimeSpan.Zero, null, null);
            }
        }

        if (ct.IsCancellationRequested)
            return new CompactionResult(CompactionStatus.Cancelled, null, 0, 0, 0, 0, TimeSpan.Zero, null, null);

        if (decision is { Allow: false })
            return new CompactionResult(CompactionStatus.Cancelled, null, 0, 0, 0, 0, TimeSpan.Zero, null, decision.Reason);

        // 5. 进入压缩态：登记 linked CTS / 收口信号（锁内），默认策略注自定义要求（锁外）。
        _state.SetIsCompacting(true);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            _compactionCts = cts;
            _runningTcs = tcs;
        }

        if (strategy is DefaultCompactionStrategy def) def.Configure(p?.CustomInstructions);

        // 6. 计时 + CompactionStarted（只在真正开压时发）。
        var sw = Stopwatch.StartNew();
        _events.Publish(AgentSessionEventKind.CompactionStarted, new CompactionStartedPayload
        {
            Reason = mode,
            EstimatedTokensBefore = plan.TokensBefore,
        });

        CompactionResult result;
        try
        {
            // 7. 摘要调用：取消 / 异常都编码成结果，不让业务异常逃出 RunAsync。
            CompactionOutput output;
            try
            {
                output = await strategy.SummarizeAsync(plan, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                result = new CompactionResult(
                    CompactionStatus.Cancelled, null, 0, 0, 0, 0, sw.Elapsed, null, null);
                _events.Publish(AgentSessionEventKind.CompactionEnded, result);
                return result;
            }
            catch (Exception ex)
            {
                result = new CompactionResult(
                    CompactionStatus.Failed, null, 0, 0, 0, 0, sw.Elapsed, null, ex.Message);
                _events.Publish(AgentSessionEventKind.CompactionEnded, result);
                return result;
            }

            if (output is null || string.IsNullOrWhiteSpace(output.Summary))
            {
                result = new CompactionResult(
                    CompactionStatus.Failed, null, 0, 0, 0, 0, sw.Elapsed, null, "摘要为空");
                _events.Publish(AgentSessionEventKind.CompactionEnded, result);
                return result;
            }

            // 8–10. 快照 → 写 CompactionEntry（CancellationToken.None：成功生成摘要后不撤回落盘）→ EntryAppended →
            //       刷新 → 结果报告；任一处抛错都编码成 Failed 并走第 11 步补发一次 CompactionEnded（D-328）。
            try
            {
                var firstKeptEntryId = string.IsNullOrEmpty(output.FirstKeptEntryId)
                    ? plan.FirstKeptEntryId
                    : output.FirstKeptEntryId;

                // 快照先于写档求值：persona 超窗等失败必须发生在任何 entry 落盘 / EntryAppended 之前。
                var snapshot = _snapshotSystemMessage();

                var entry = await _facts.AppendAsync(new CompactionEntry
                {
                    Summary = output.Summary,
                    FirstKeptEntryId = firstKeptEntryId,
                    TokensBefore = plan.TokensBefore,
                    SystemMessage = snapshot,
                    FromHook = false,
                    Details = output.Details,
                    UsageStats = output.Usage,
                }, CancellationToken.None).ConfigureAwait(false);

                _events.Publish(AgentSessionEventKind.EntryAppended, new EntrySummary
                {
                    EntryId = entry.Id,
                    Kind = EntryKind.Compaction,
                    TimestampUtcTicks = entry.TimestampUtcTicks,
                });

                // 9. 写档后照常刷新（外部 ct 已取消也刷新）：先清 ContextTokens 再重投影。
                _state.SetContextTokens(null);
                _refreshMessagesFromPath();

                // 10. 结果报告：TokensAfter 量的是写档 + 重投影后的新投影；量不到 / 抛都记 0。
                var tokensAfter = 0;
                try
                {
                    tokensAfter = await _measureTokens().ConfigureAwait(false) ?? 0;
                }
                catch (Exception)
                {
                    tokensAfter = 0;
                }

                result = new CompactionResult(
                    CompactionStatus.Completed,
                    entry.Id,
                    plan.TokensBefore,
                    tokensAfter,
                    plan.EntriesToCompact.Count,
                    CountKeptEntries(firstKeptEntryId),
                    sw.Elapsed,
                    _modelController.ResolveCurrentModel()?.Id,
                    null);
            }
            catch (Exception ex)
            {
                // 写档后（EntryAppended 已发）的刷新失败也归 Failed：本轮只发这一次 CompactionEnded（不补发 Completed）。
                result = new CompactionResult(
                    CompactionStatus.Failed, null, 0, 0, 0, 0, sw.Elapsed, null, ex.Message);
            }

            // 11. CompactionEnded（Completed / Failed 路径都恰好发一次）。
            _events.Publish(AgentSessionEventKind.CompactionEnded, result);
            return result;
        }
        finally
        {
            // 先收状态、再放行 AbortAsync：它 await tcs 返回时 IsCompacting 已是 false、CTS 已释放。
            _state.SetIsCompacting(false);
            cts.Dispose();
            tcs.TrySetResult(true);

            lock (_lock)
            {
                if (ReferenceEquals(_compactionCts, cts)) _compactionCts = null;
                if (ReferenceEquals(_runningTcs, tcs)) _runningTcs = null;
            }
        }
    }

    /// <summary>中止正在跑与排队中的压缩，并等正在跑的那一个真正停下。<b>不抛</b>（spec §4.8）。</summary>
    /// <remarks>
    /// <para><b>两步顺序固定</b>：先取消 <see cref="_pending"/> 里所有等门的请求（它们立刻以 <c>Cancelled</c> 返回，
    /// 不会在 abort 之后又自己开压），再取消正在跑的并等它的收口信号。</para>
    /// <para><b>不持锁取消 / 等待</b>：<c>Cancel()</c> 会同步跑注册回调（<c>_gate.WaitAsync</c> 的续体），
    /// 把回调拉进本类的锁里没有好处。</para>
    /// <para><b>吞 <see cref="ObjectDisposedException"/></b>：快照与 <c>Cancel()</c> 之间压缩可能刚好收尾并释放了
    /// CTS——那表示已经没什么可中止的（与 <c>AgentLoop.AbortAsync</c> 同一竞态处理）。</para>
    /// </remarks>
    internal async Task AbortAsync()
    {
        // ① 取走 pending 并取消：等门的请求以 Cancelled 返回（取消在锁外做）。
        CancellationTokenSource[] pending;
        lock (_lock)
        {
            if (_pending.Count == 0) pending = Array.Empty<CancellationTokenSource>();
            else
            {
                pending = _pending.ToArray();
                _pending.Clear();
            }
        }

        for (var i = 0; i < pending.Length; i++)
        {
            try
            {
                pending[i].Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        // ② 取消正在跑的，并等它收尾（finally 里清字段 + IsCompacting(false) 之后才放行）。
        CancellationTokenSource? cts;
        TaskCompletionSource<bool>? tcs;
        lock (_lock)
        {
            cts = _compactionCts;
            tcs = _runningTcs;
        }

        if (cts is null || tcs is null) return;

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>立即写自动压缩开关（空闲路径；不写 entry、不发事件，spec §4.8）。</summary>
    /// <param name="enabled">开 / 关。</param>
    /// <returns>原样返回 <paramref name="enabled"/>。</returns>
    internal bool SetEnabledNow(bool enabled)
    {
        _state.SetAutoCompactionEnabled(enabled);
        return enabled;
    }

    /// <summary>把自动压缩开关暂存到槽里（run 中路径；边界由 <see cref="ApplyPending"/> 应用）。</summary>
    /// <param name="enabled">开 / 关（同槽后写覆盖前写）。</param>
    /// <returns>原样返回 <paramref name="enabled"/>。</returns>
    internal bool SetEnabledQueued(bool enabled)
    {
        lock (_lock) _pendingEnabled = enabled;
        return enabled;
    }

    /// <summary>应用暂存的自动压缩开关（<c>AgentLoop</c> 在拿门后与轮次边界各调一次）。</summary>
    internal void ApplyPending()
    {
        bool? pending;
        lock (_lock)
        {
            pending = _pendingEnabled;
            _pendingEnabled = null;
        }

        if (pending is bool value) _state.SetAutoCompactionEnabled(value);
    }

    /// <summary>自动压缩：开关开 + <c>ContextPercent ≥ 85</c> + 不在压缩 + 叶子不是 compaction 才压（spec §4.8）。</summary>
    /// <param name="ct">传给 <see cref="RunAsync"/> 的取消 token。</param>
    /// <returns>真压了 → <see cref="RunAsync"/> 的任务；条件不满足 → 已完成任务。</returns>
    /// <remarks>
    /// <para><b>一次 run 至多一次</b>：成功后 <c>SetContextTokens(null)</c> 把 <c>ContextPercent</c> 置 null，
    /// 条件立刻不再成立，防风暴。</para>
    /// <para><b>用同一份 <c>Status</c> 快照</b>判四项：快照是不可变 record，读四次之间状态可能被主线程的
    /// <c>SetEnabledNow</c> 改写——拿一份读保证判据是同一次观测。</para>
    /// </remarks>
    internal Task TryAutoCompactAsync(CancellationToken ct)
    {
        var status = _state.Status;
        if (!status.AutoCompactionEnabled) return Task.CompletedTask;
        if (status.ContextPercent is not int percent || percent < AutoCompactThresholdPercent) return Task.CompletedTask;
        if (status.IsCompacting) return Task.CompletedTask;

        var path = _facts.Index.Path;
        if (path.Count == 0 || path[path.Count - 1] is CompactionEntry) return Task.CompletedTask;

        return RunAsync(CompactionMode.AfterRun, null, ct);
    }

    /// <summary>新 path 里从 <paramref name="firstKeptEntryId"/> 到 leaf（含两端）的条数；找不到 → 0。</summary>
    private int CountKeptEntries(string firstKeptEntryId)
    {
        var path = _facts.Index.Path;
        for (var i = 0; i < path.Count; i++)
        {
            if (string.Equals(path[i].Id, firstKeptEntryId, StringComparison.Ordinal)) return path.Count - i;
        }

        return 0;
    }
}
