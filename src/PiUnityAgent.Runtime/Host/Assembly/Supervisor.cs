using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

/// <summary>健康监督（spec §4.8.1 / <c>19</c> B.6.10）：纯函数判定 <see cref="Evaluate"/> + <c>HealthChanged</c> 的事件差分。</summary>
/// <remarks>
/// <para><b>判定由框架做</b>（D-100）：阈值来自 <see cref="HealthPolicy"/>（经 <c>PiSettings</c> 下传）；
/// 消费者只读结论（<see cref="HealthReport"/>），不自己拿 <c>LastHeartbeatTicks</c> 猜。</para>
/// <para><b>判定优先级</b>（高 → 低，spec §4.8.1；P5.9 起看门狗放弃态为优先级 0）：看门狗已放弃自动恢复 → 连续失败满上限 → 心跳过期（<c>Phase != Idle</c>）→ 未裁决隔离 →
/// 会话打开时命中崩溃记录 → 事件丢弃 → 健康。</para>
/// <para><b><c>HealthChanged</c> 只在 <c>(Verdict, Issue)</c> 变化时发</b>：最近一次已发布的基线初始视为
/// <c>(Healthy, None)</c>（第一次就是 Healthy 不发事件）；<see cref="GetHealth"/> 无副作用除这条事件 + 刷新基线。</para>
/// <para><b><c>crashDetectedAtOpen</c> 是会话级标记</b>（spec §7.2-27）：由工厂在 <c>TakeUnnotifiedAsync</c> 拿到
/// <c>SessionKey == 本会话</c> 的记录时置位、会话期内保持；不是"7 天内查库"——否则一次崩溃会让健康连续 7 天
/// <c>Degraded</c>、且每次重开都再发一次 <c>HealthChanged</c>。</para>
/// </remarks>
internal sealed class Supervisor
{
    private readonly SessionState _state;
    private readonly HealthPolicy _policy;
    private readonly Func<bool> _crashDetectedAtOpen;
    private readonly object _gate = new object();

    // 最近一次已发布的 (Verdict, Issue)；初始基线 = (Healthy, None)。
    private HealthVerdict _lastVerdict = HealthVerdict.Healthy;
    private HealthIssue _lastIssue = HealthIssue.None;

    /// <exception cref="ArgumentNullException">任一参数为 <c>null</c>。</exception>
    internal Supervisor(SessionState state, HealthPolicy policy, Func<bool> crashDetectedAtOpen)
    {
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _crashDetectedAtOpen = crashDetectedAtOpen ?? throw new ArgumentNullException(nameof(crashDetectedAtOpen));
    }

    /// <summary>纯函数判定：<see cref="AgentStatus"/> + 策略 + 两个外部信号 → <see cref="HealthReport"/>（spec §4.8.1）。</summary>
    /// <param name="status">状态快照（读 <c>ConsecutiveFailures</c> / <c>Phase</c> / <c>LastHeartbeatTicks</c> / <c>DroppedEventCount</c>）。</param>
    /// <param name="policy">健康阈值。</param>
    /// <param name="unresolvedQuarantineCount">当前分支上未裁决隔离数（> 0 即 <c>Degraded / UnresolvedQuarantine</c>）。</param>
    /// <param name="crashDetectedAtOpen">会话打开时命中了同 key 的未通知崩溃记录。</param>
    /// <param name="nowTicks"><see cref="Stopwatch.GetTimestamp"/> 口径的"现在"。</param>
    /// <param name="watchdogAbandoned">看门狗已放弃自动恢复（P5.9 spec §4.6；优先级 0，压过其余所有判定）。</param>
    internal static HealthReport Evaluate(
        AgentStatus status,
        HealthPolicy policy,
        int unresolvedQuarantineCount,
        bool crashDetectedAtOpen,
        long nowTicks,
        bool watchdogAbandoned = false)
    {
        if (status is null) throw new ArgumentNullException(nameof(status));
        if (policy is null) throw new ArgumentNullException(nameof(policy));

        var sinceMs = SinceLastHeartbeatMs(status.LastHeartbeatTicks, nowTicks);

        // 0. 看门狗已放弃自动恢复 → Faulted / RepeatedFailure（优先级 0：放弃态覆盖其它所有判定，spec §4.6）。
        if (watchdogAbandoned)
        {
            return new HealthReport
            {
                Verdict = HealthVerdict.Faulted,
                Issue = HealthIssue.RepeatedFailure,
                SinceLastHeartbeatMs = sinceMs,
                Detail = "看门狗已放弃自动恢复（重启次数超限）",
            };
        }

        // 1. 连续失败满上限 → Faulted / RepeatedFailure（最高优先：失败计数已经说明这条会话一直在坏）。
        if (status.ConsecutiveFailures >= policy.MaxConsecutiveFailures)
        {
            return new HealthReport
            {
                Verdict = HealthVerdict.Faulted,
                Issue = HealthIssue.RepeatedFailure,
                SinceLastHeartbeatMs = sinceMs,
                Detail = "连续失败 " + status.ConsecutiveFailures.ToString(CultureInfo.InvariantCulture) + " 次",
            };
        }

        // 2. 非空闲且心跳过期 → Stuck（WaitingMainThread 单列 MainThreadBlocked；其余 NoHeartbeat）。
        //    心跳 0 = 还没开始过（构造 / 从未迁移）→ 不判过期（否则刚建的空会话会被误报）。
        var timeoutMs = policy.HeartbeatTimeout.TotalMilliseconds;
        if (status.Phase != AgentPhase.Idle
            && status.LastHeartbeatTicks != 0
            && sinceMs > timeoutMs)
        {
            return new HealthReport
            {
                Verdict = HealthVerdict.Stuck,
                Issue = status.Phase == AgentPhase.WaitingMainThread ? HealthIssue.MainThreadBlocked : HealthIssue.NoHeartbeat,
                SinceLastHeartbeatMs = sinceMs,
                Detail = "已 " + sinceMs.ToString(CultureInfo.InvariantCulture)
                    + "ms 未收到心跳（阈值 " + timeoutMs.ToString(CultureInfo.InvariantCulture)
                    + "ms，Phase=" + status.Phase + "）",
            };
        }

        // 3. 未裁决隔离 → Degraded / UnresolvedQuarantine。
        if (unresolvedQuarantineCount > 0)
        {
            return new HealthReport
            {
                Verdict = HealthVerdict.Degraded,
                Issue = HealthIssue.UnresolvedQuarantine,
                SinceLastHeartbeatMs = sinceMs,
                Detail = unresolvedQuarantineCount.ToString(CultureInfo.InvariantCulture) + " 条隔离未裁决",
            };
        }

        // 4. 会话打开时命中崩溃记录 → Degraded / CrashDetected。
        if (crashDetectedAtOpen)
        {
            return new HealthReport
            {
                Verdict = HealthVerdict.Degraded,
                Issue = HealthIssue.CrashDetected,
                SinceLastHeartbeatMs = sinceMs,
                Detail = "上次运行留下了崩溃记录",
            };
        }

        // 5. 事件队列丢过事件 → Degraded / EventBacklog。
        if (status.DroppedEventCount > 0)
        {
            return new HealthReport
            {
                Verdict = HealthVerdict.Degraded,
                Issue = HealthIssue.EventBacklog,
                SinceLastHeartbeatMs = sinceMs,
                Detail = "事件队列丢弃 " + status.DroppedEventCount.ToString(CultureInfo.InvariantCulture) + " 条",
            };
        }

        // 6. 其余 Healthy / None。
        return new HealthReport
        {
            Verdict = HealthVerdict.Healthy,
            Issue = HealthIssue.None,
            SinceLastHeartbeatMs = sinceMs,
            Detail = null,
        };
    }

    /// <summary>算当前健康报告；<c>(Verdict, Issue)</c> 与最近一次已发布的不同才发 <c>HealthChanged</c> 并刷新基线。</summary>
    internal HealthReport GetHealth(SessionFacts facts, EventDispatcher events)
    {
        if (facts is null) throw new ArgumentNullException(nameof(facts));
        if (events is null) throw new ArgumentNullException(nameof(events));

        var unresolvedQuarantine = Quarantine.Count(facts).UnresolvedQuarantine;
        var report = Evaluate(
            _state.Status,
            _policy,
            unresolvedQuarantine,
            _crashDetectedAtOpen(),
            Stopwatch.GetTimestamp(),
            _state.IsWatchdogAbandoned);

        bool changed;
        lock (_gate)
        {
            changed = report.Verdict != _lastVerdict || report.Issue != _lastIssue;
            if (changed)
            {
                _lastVerdict = report.Verdict;
                _lastIssue = report.Issue;
            }
        }

        // 锁外发（订阅者回调不持锁）；先更新基线再发，回调里再调 GetHealth 不会重复发同一条。
        if (changed) events.Publish(AgentSessionEventKind.HealthChanged, report);
        return report;
    }

    /// <summary>距上次心跳的毫秒数：心跳 0 → 0；否则 <c>max(0, (now - last) * 1000 / Frequency)</c>（整数截断，防溢出）。</summary>
    private static int SinceLastHeartbeatMs(long lastHeartbeatTicks, long nowTicks)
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
}
