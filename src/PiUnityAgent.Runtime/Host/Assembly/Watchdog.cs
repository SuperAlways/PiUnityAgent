using System;
using System.Diagnostics;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

/// <summary>看门狗对一次判定的动作（P5.9 spec §4.6）。</summary>
internal enum WatchdogAction
{
    /// <summary>心跳正常 / 空闲 / 已放弃：什么都不做。</summary>
    None,

    /// <summary>卡死且重启次数未用尽：中止当前 run（<c>AbortReason.Supervisor</c>）并记 <see cref="CrashKind.ThreadDeath"/>。</summary>
    Restart,

    /// <summary>重启次数用尽：置放弃标记并记一条 <see cref="CrashKind.FatalError"/>，不再自动恢复。</summary>
    GiveUp,
}

/// <summary>看门狗判定（P5.9 spec §4.6 / 判据 <c>14</c> §六 × <c>D-286</c>）：纯函数，不持状态、不发事件。</summary>
/// <remarks>
/// <para><b>判定口径与 <see cref="Supervisor"/> 的 Stuck 一致</b>：<c>Phase != Idle</c> 且 <c>LastHeartbeatTicks != 0</c> 且
/// <c>elapsedMs &gt; HeartbeatTimeout.TotalMilliseconds</c>（严格大于：恰好等于阈值不算超时）。</para>
/// <para><b>「重启」在 async Task 线程模型下的落点</b>（spec §0 不变量 5）：不是起新线程，而是由
/// <see cref="AgentLoop.WatchdogTick"/> 调 <c>AbortAsync(AbortReason.Supervisor)</c> 收口在飞 run，
/// 让后续 <c>RunAsync</c> 可继续；连续次数由 <see cref="HealthPolicy.MaxRestarts"/> 限。</para>
/// </remarks>
internal static class Watchdog
{
    /// <summary>判一次：<paramref name="status"/> + <paramref name="policy"/> + 已用重启次数 + 当前时刻 → 动作。</summary>
    /// <param name="status">会话状态快照（读 <c>Phase</c> / <c>LastHeartbeatTicks</c>）。</param>
    /// <param name="policy">健康阈值（读 <c>HeartbeatTimeout</c> / <c>MaxRestarts</c>）。</param>
    /// <param name="restartsUsed">当前连续重启次数（<c>Completed</c> 时由 loop 归零）。</param>
    /// <param name="nowTicks"><see cref="Stopwatch.GetTimestamp"/> 口径的"现在"。</param>
    /// <exception cref="ArgumentNullException"><paramref name="status"/> 或 <paramref name="policy"/> 为 <c>null</c>。</exception>
    internal static WatchdogAction Decide(AgentStatus status, HealthPolicy policy, int restartsUsed, long nowTicks)
    {
        if (status is null) throw new ArgumentNullException(nameof(status));
        if (policy is null) throw new ArgumentNullException(nameof(policy));

        if (status.Phase == AgentPhase.Idle || status.LastHeartbeatTicks == 0) return WatchdogAction.None;

        var elapsedMs = SinceLastHeartbeatMs(status.LastHeartbeatTicks, nowTicks);
        if (elapsedMs <= policy.HeartbeatTimeout.TotalMilliseconds) return WatchdogAction.None;

        return restartsUsed < Math.Max(0, policy.MaxRestarts)
            ? WatchdogAction.Restart
            : WatchdogAction.GiveUp;
    }

    /// <summary>距上次心跳的毫秒数：心跳 0 → 0；否则 <c>max(0, (now - last) * 1000 / Frequency)</c>（整数截断，防溢出）。</summary>
    /// <remarks>与 <c>Supervisor.SinceLastHeartbeatMs</c> 同公式的副本（两份各自私有/内部，口径必须一致）。</remarks>
    internal static int SinceLastHeartbeatMs(long lastHeartbeatTicks, long nowTicks)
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
