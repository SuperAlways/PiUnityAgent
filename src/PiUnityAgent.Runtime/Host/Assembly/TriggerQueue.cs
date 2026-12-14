using System;
using System.Collections.Generic;
using PiUnityAgent.Core.Agent;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

/// <summary>单个 Session 的两条用户输入队列（steer / followUp）：入队 / 取一批 / 快照 / 清空（<c>23</c> 附二；spec §4.3）。</summary>
/// <remarks>
/// <para><b>纯数据结构，零依赖</b>：不认识 session、不碰 IO、不调 <c>ToMessages()</c>——只做「入队 / 抽一批 / 报数 / 清空」。
/// 谁先谁后（steer 先于 followUp、"一次垫满"）由 <c>AgentLoop</c> 决定，本类不判；<c>ToMessages()</c> 也是 loop 在出队时调、每次 trigger 只调一次（spec §4.3 裁决 3）。</para>
/// <para><b>一把锁管两队列</b>：主线程入队、loop 出队 → <b>多写者</b>，所以每个成员自带 <c>lock</c>（spec §4.3 裁决 2）。
/// <c>Snapshot()</c> / <c>Clear()</c> / <c>Take()</c> 都在锁内建新数组才返回——交出去的是副本，调用方在锁外遍历时生产者可以继续入队。</para>
/// <para><b><see cref="EnqueueDisposition.Rejected"/> 在 P5.4 只用于 closing</b>（<see cref="Accepting"/> 为 <c>false</c>）：
/// 本类不设容量上限——<c>QueuePolicy</c> 是冻结形状，只有 <c>Steering</c> / <c>FollowUp</c> 两个模式字段，容量没有落脚点，
/// 且 <c>D-102</c> 把「容量与溢出」判成策略面（spec §4.3 裁决 1）。容量留给策略面以后开，记 TODO，不阻塞。</para>
/// <para><b>时间戳口径</b>：<see cref="QueuedTrigger.EnqueuedAtUtcTicks"/> 存 Unix <b>毫秒</b>
/// （<c>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()</c>），与 <c>SessionEntry.TimestampUtcTicks</c> 同口径。</para>
/// </remarks>
internal sealed class TriggerQueue
{
    private readonly object _gate = new object();
    private readonly List<QueuedTrigger> _steering = new List<QueuedTrigger>();
    private readonly List<QueuedTrigger> _followUp = new List<QueuedTrigger>();

    /// <summary>是否还收新条目；<c>false</c> = 会话正在 closing（Task 7 的 <c>BeginClosing</c> 把它置 false）。</summary>
    private bool _accepting = true;

    /// <summary>两个队列各自的排空模式；默认 <c>new QueuePolicy()</c>（两个 <see cref="QueueMode.OneAtATime"/>，pi 默认）。</summary>
    private QueuePolicy _policy = new QueuePolicy();

    /// <summary>建一对空队列；初始 <see cref="Accepting"/> 为 <c>true</c>，<see cref="Policy"/> 为两个 <see cref="QueueMode.OneAtATime"/>。</summary>
    internal TriggerQueue()
    {
    }

    /// <summary>是否收新条目。改成 <c>false</c> 后 <see cref="Enqueue"/> 一律返回 <see cref="EnqueueDisposition.Rejected"/>，队列不再增长。</summary>
    internal bool Accepting
    {
        get { lock (_gate) { return _accepting; } }
        set { lock (_gate) { _accepting = value; } }
    }

    /// <summary>两个队列的排空模式（<see cref="Take"/> 的 <c>mode</c> 由调用方按它传进来；本类只负责存）。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> 为 <c>null</c>。</exception>
    internal QueuePolicy Policy
    {
        get { lock (_gate) { return _policy; } }
        set { lock (_gate) { _policy = value ?? throw new ArgumentNullException(nameof(value)); } }
    }

    /// <summary>两条队列的积压总数（锁内读）。</summary>
    internal int Count
    {
        get { lock (_gate) { return _steering.Count + _followUp.Count; } }
    }

    /// <summary>入队一条。<b>同步、永不等待</b>（本地 push，微秒级，<c>23</c> 附二）。</summary>
    /// <returns><see cref="EnqueueDisposition.Queued"/>；<see cref="Accepting"/> 为 <c>false</c> 时 <see cref="EnqueueDisposition.Rejected"/>（不入队）。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="trigger"/> 为 <c>null</c>。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slot"/> 不是 <see cref="QueueSlot.Steer"/> / <see cref="QueueSlot.FollowUp"/>
    /// （<see cref="QueueSlot.Direct"/> 是 <c>RunAsync</c> 直接调，不进队列，D-272）。</exception>
    internal EnqueueDisposition Enqueue(IAgentTrigger trigger, QueueSlot slot)
    {
        if (trigger is null) throw new ArgumentNullException(nameof(trigger));
        RequireQueueSlot(slot);

        lock (_gate)
        {
            if (!_accepting) return EnqueueDisposition.Rejected;

            var target = slot == QueueSlot.Steer ? _steering : _followUp;
            target.Add(new QueuedTrigger(trigger, slot, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            return EnqueueDisposition.Queued;
        }
    }

    /// <summary>从 <paramref name="slot"/> 的队头取一批：<see cref="QueueMode.All"/> 全取，<see cref="QueueMode.OneAtATime"/> 只取 1。保持 FIFO。</summary>
    /// <returns>取走的条目（新数组）；队列为空时是空列表。取走即出队，<see cref="Count"/> 相应减掉。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slot"/> 不是 <see cref="QueueSlot.Steer"/> / <see cref="QueueSlot.FollowUp"/>。</exception>
    internal IReadOnlyList<QueuedTrigger> Take(QueueSlot slot, QueueMode mode)
    {
        RequireQueueSlot(slot);

        lock (_gate)
        {
            var source = slot == QueueSlot.Steer ? _steering : _followUp;
            var n = mode == QueueMode.All ? source.Count : (source.Count == 0 ? 0 : 1);
            if (n == 0) return Array.Empty<QueuedTrigger>();

            var batch = new QueuedTrigger[n];
            source.CopyTo(0, batch, 0, n);
            source.RemoveRange(0, n);
            return batch;
        }
    }

    /// <summary>只读快照：两条队列的当前位置，<b>不清</b>（给 <c>Status.PendingMessageCount</c> / <c>GetQueued</c>）。</summary>
    /// <remarks>顺序是 steer 在前、followUp 在后；返回副本，之后入队不会改到它。</remarks>
    internal IReadOnlyList<QueuedTrigger> Snapshot()
    {
        lock (_gate)
        {
            var all = CollectLocked();
            return all.Length == 0 ? Array.Empty<QueuedTrigger>() : all;
        }
    }

    /// <summary>两条队列全清并返回清出来的条目（<c>ClearQueue</c> 的无损版是 <see cref="Snapshot"/>）。</summary>
    /// <remarks>顺序是 steer 在前、followUp 在后；返回副本。</remarks>
    internal IReadOnlyList<QueuedTrigger> Clear()
    {
        lock (_gate)
        {
            var all = CollectLocked();
            _steering.Clear();
            _followUp.Clear();
            return all.Length == 0 ? Array.Empty<QueuedTrigger>() : all;
        }
    }

    /// <summary>锁内拼出两条队列的副本：先 steer，再 followUp。</summary>
    /// <remarks>调用方必须已持 <see cref="_gate"/>（只被 <see cref="Snapshot"/> / <see cref="Clear"/> 调，二者都在锁内）。</remarks>
    private QueuedTrigger[] CollectLocked()
    {
        var all = new QueuedTrigger[_steering.Count + _followUp.Count];
        _steering.CopyTo(all, 0);
        _followUp.CopyTo(all, _steering.Count);
        return all;
    }

    /// <summary>只有 Steer / FollowUp 能进队列；Direct 是 <c>RunAsync</c> 直接调（D-272）。</summary>
    private static void RequireQueueSlot(QueueSlot slot)
    {
        if (slot != QueueSlot.Steer && slot != QueueSlot.FollowUp)
            throw new ArgumentOutOfRangeException(nameof(slot), slot,
                "只有 Steer / FollowUp 进队列；Direct 是 RunAsync 直接调（D-272）。");
    }
}
