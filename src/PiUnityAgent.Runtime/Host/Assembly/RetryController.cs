using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Types;

// 只为消歧：Ai.Utils 也有一个 RetryPolicy（不同形状），这里只要那个静态判定类。
using AiRetry = PiUnityAgent.Ai.Utils.Retry;

namespace PiUnityAgent.Runtime.Host.Assembly;

/// <summary>请求级自动重试的策略快照与判定（spec §4.4 / <c>23</c> §十）：四类分类、退避计算、带心跳的分段 sleep。</summary>
/// <remarks>
/// <para><b>判据复用 <see cref="AiRetry.IsRetryableAssistantError"/></b>（<c>Ai.Utils.Retry</c> 的既有正则，含 NonRetryable 表与
/// Regex 超时兜底）：本类不重写那套表；只在它放行之后做「四类分类 → <see cref="RetryPolicy.RetryOn"/> 过滤 → 次数上限」三步。</para>
/// <para><b>不分类别的错误</b>（都不命中四类正则）→ 兜底 <see cref="RetryableError.ServerError"/>（spec §4.4.2 / §7.2-3）。</para>
/// <para><b>可注入的延迟函数</b>（spec §4.4.4）：默认 <see cref="Task.Delay(TimeSpan, CancellationToken)"/>；测试注入立即完成或可阻塞的
/// 假实现——不真睡 30 秒，也不用生产路径上的任何开关。</para>
/// <para><b>会话级开关是唯一判据</b>（spec §4.4.1 / §7.2-28）：<see cref="Enabled"/> 初值由构造方给（<c>policy.Enabled</c>），
/// 之后 <see cref="AgentLoop.SetAutoRetryEnabled"/> 改的就是它；策略的 <c>Enabled</c> 不再参与判定。</para>
/// </remarks>
internal sealed class RetryController
{
    // spec §4.4.2 的四类分类表（有序、先命中先得）。与 Ai.Utils.Retry 的 RetryablePatterns 是两套口径：
    // 那边回答「能不能重试」，这里回答「归四类里的哪一类」（供 RetryOn 过滤与事件载荷）。
    private const string RateLimitPattern =
        @"rate.?limit|too many requests|(?<![0-9])429(?![0-9])|throttl|slow_down|rate increased|overloaded|server_busy|high demand|capacity|ResourceExhausted|admission ceiling";

    private const string TimeoutPattern = @"timeout|timed out|ETIMEDOUT|cut short";

    private const string NetworkErrorPattern =
        @"ECONN|ENOTFOUND|EAI_AGAIN|connection|socket|network|fetch failed|websocket|http/?2|reset|closed|upstream";

    /// <summary>正则超时（灾难性回溯不能卡死判定）：超时按「不命中」走兜底（与 <c>Ai.Utils.Retry</c> 同口径）。</summary>
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    private static readonly Regex RateLimitRegex = Build(RateLimitPattern);
    private static readonly Regex TimeoutRegex = Build(TimeoutPattern);
    private static readonly Regex NetworkErrorRegex = Build(NetworkErrorPattern);

    private readonly RetryPolicy _policy;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    /// <summary>建一个控制器：策略快照 + 初始开关 + 可注入延迟（<c>null</c> → <see cref="Task.Delay(TimeSpan, CancellationToken)"/>）。</summary>
    /// <param name="policy">重试策略（<see cref="PiSettings.RetryPolicy"/> 的快照）。</param>
    /// <param name="enabled">会话级自动重试开关的初值（= <c>policy.Enabled</c>）。</param>
    /// <param name="delay">退避延迟函数（测试注入用；<c>null</c> → <see cref="Task.Delay(TimeSpan, CancellationToken)"/>）。</param>
    /// <exception cref="ArgumentNullException"><paramref name="policy"/> 为 <c>null</c>。</exception>
    internal RetryController(RetryPolicy policy, bool enabled, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        Enabled = enabled;
        _delay = delay ?? Task.Delay;
    }

    /// <summary>会话级自动重试开关（唯一判据；<see cref="AgentLoop.SetAutoRetryEnabled"/> 与构造方写）。</summary>
    internal bool Enabled { get; set; }

    /// <summary>策略快照（只读；<see cref="AgentLoop.RetryPolicy"/> 的同一份引用）。</summary>
    internal RetryPolicy Policy => _policy;

    /// <summary>把错误文本归到四类之一（<c>RateLimit</c> → <c>Timeout</c> → <c>NetworkError</c> → 兜底 <c>ServerError</c>）。</summary>
    /// <param name="errorMessage">助手消息的 <c>ErrorMessage</c>（可空 / 空串）。</param>
    /// <returns>四类之一；空文本与都不命中的一律 <see cref="RetryableError.ServerError"/>。</returns>
    internal static RetryableError Classify(string? errorMessage)
    {
        if (string.IsNullOrEmpty(errorMessage)) return RetryableError.ServerError;

        try
        {
            if (RateLimitRegex.IsMatch(errorMessage)) return RetryableError.RateLimit;
            if (TimeoutRegex.IsMatch(errorMessage)) return RetryableError.Timeout;
            if (NetworkErrorRegex.IsMatch(errorMessage)) return RetryableError.NetworkError;
        }
        catch (RegexMatchTimeoutException)
        {
            // 判不出来 → 兜底 ServerError（随后还要过 RetryOn 与 IsRetryableAssistantError，不会因此被放行去重试不可重试项）。
        }

        return RetryableError.ServerError;
    }

    /// <summary>本次失败该不该重试，并给出分类（spec §4.4.2 的条件 2/3/4/5/6）。</summary>
    /// <param name="message">刚返回的助手消息。</param>
    /// <param name="retriesDone">已经做过的重试次数（不含首次；0 = 还没重试过）。</param>
    /// <param name="category">分类结果（未通过时为兜底值，调用方不应使用）。</param>
    /// <param name="closing"><c>true</c> = 会话正在关闭（spec §4.4.2 #6：<c>!_closing</c> 才可重试；Finding 8）。</param>
    /// <returns><c>true</c> = 排一次重试。</returns>
    /// <remarks>
    /// 五条全部成立才返回 <c>true</c>：① <see cref="AiRetry.IsRetryableAssistantError"/> 放行（含 <c>StopReason.Error</c> 与非空错误文本）；
    /// ② <see cref="Enabled"/>；③ <paramref name="retriesDone"/> 小于允许的重试次数上限 <c>MaxAttempts - 1</c>（<c>MaxAttempts</c> 含首次）；
    /// ④ <see cref="Classify"/> 的结果在 <see cref="RetryPolicy.RetryOn"/> 里；⑤ <paramref name="closing"/> 为 <c>false</c>。
    /// </remarks>
    internal bool TryDecide(AssistantMessage message, int retriesDone, out RetryableError category, bool closing = false)
    {
        category = RetryableError.ServerError;
        if (message is null) return false;
        if (!Enabled) return false;
        if (closing) return false;
        if (!AiRetry.IsRetryableAssistantError(message)) return false;
        if (retriesDone >= Math.Max(0, _policy.MaxAttempts - 1)) return false;

        category = Classify(message.ErrorMessage);
        return Contains(_policy.RetryOn, category);
    }

    /// <summary>第 <paramref name="attempt"/> 次重试（从 1 起）的退避毫秒：<c>min(MaxDelayMs, BaseDelayMs * Multiplier^(attempt-1))</c>，负数钳 0。</summary>
    /// <param name="attempt">第几次重试（1 = 首次失败之后的那次）。</param>
    /// <returns>退避毫秒（≥ 0）。</returns>
    internal int DelayMs(int attempt)
    {
        var exponent = Math.Max(0, attempt - 1);
        var computed = _policy.BaseDelayMs * Math.Pow(_policy.Multiplier, exponent);
        var capped = Math.Min(_policy.MaxDelayMs, computed);
        if (double.IsNaN(capped) || capped <= 0) return 0;
        if (capped >= int.MaxValue) return int.MaxValue;
        return (int)capped;
    }

    /// <summary>带心跳的分段退避 sleep（spec §4.4.3 / §4.8.1）：每段 <c>≤ 1000ms</c> 先调 <paramref name="beat"/> 再 await 延迟。</summary>
    /// <param name="delayMs">总退避毫秒（≤ 0 → 只检查一次取消，不调 beat）。</param>
    /// <param name="beat">每段开始前的心跳回调（<see cref="AgentLoop"/> 传 <c>() =&gt; State.Beat()</c>）。</param>
    /// <param name="runToken">run 的取消令牌（<c>AbortAsync</c> 取消 → 走 Aborted 收尾）。</param>
    /// <param name="abortToken">重试专属取消令牌（<c>AbortRetryAsync</c> 取消 → run 走 Failed 收尾）。</param>
    /// <returns>总时长走完（或被取消）完成的 Task。</returns>
    /// <exception cref="OperationCanceledException">任一令牌被取消。</exception>
    /// <remarks>两个令牌链接成一个；<see cref="_delay"/> 收到的就是这个链接令牌。段长取 <c>min(1000, remaining)</c>，
    /// beat 在 await 之前（退避期间 <c>LastHeartbeatTicks</c> 不会停在进入退避的那一刻）。</remarks>
    internal async Task DelayWithHeartbeatAsync(int delayMs, Action beat, CancellationToken runToken, CancellationToken abortToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(runToken, abortToken);
        var token = linked.Token;
        token.ThrowIfCancellationRequested();

        var remaining = Math.Max(0, delayMs);
        while (remaining > 0)
        {
            var step = Math.Min(1000, remaining);
            beat?.Invoke();
            await _delay(TimeSpan.FromMilliseconds(step), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            remaining -= step;
        }
    }

    /// <summary><see cref="RetryPolicy.RetryOn"/> 的包含判定（<c>IReadOnlyCollection</c> 不做 LINQ，逐项比）。</summary>
    private static bool Contains(IReadOnlyCollection<RetryableError>? allowed, RetryableError category)
    {
        if (allowed is null) return false;
        foreach (var item in allowed)
        {
            if (item == category) return true;
        }

        return false;
    }

    private static Regex Build(string pattern)
        => new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
}
