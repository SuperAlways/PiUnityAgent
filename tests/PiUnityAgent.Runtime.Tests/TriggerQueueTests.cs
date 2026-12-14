using PiUnityAgent.Core.Agent;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>P5.4 队列四节的断言：入队 / 出队 / 快照 / 清空（<c>23</c> 附二；spec §4.3）。</summary>
/// <remarks>
/// <para><b>这层只管"把 trigger 递出来"</b>：steer 先于 followUp、"一次垫满"的顺序属于 <c>AgentLoop</c>，
/// 不在这里钉——这里钉的是每个队列自己的 FIFO 与模式。</para>
/// <para><b>时间戳口径</b>：<c>EnqueuedAtUtcTicks</c> 存的是 Unix 毫秒，与 <c>SessionEntry.TimestampUtcTicks</c> 同口径。</para>
/// </remarks>
public sealed class TriggerQueueTests
{
    private static UserTrigger Say(string text) => new UserTrigger(text);

    [Fact]
    public void Enqueue_returns_Queued_and_shows_in_snapshot()
    {
        var q = new TriggerQueue();

        Assert.Equal(EnqueueDisposition.Queued, q.Enqueue(Say("甲"), QueueSlot.Steer));
        Assert.Equal(EnqueueDisposition.Queued, q.Enqueue(Say("乙"), QueueSlot.Steer));
        Assert.Equal(EnqueueDisposition.Queued, q.Enqueue(Say("丙"), QueueSlot.FollowUp));

        Assert.Equal(3, q.Count);

        var snapshot = q.Snapshot();
        Assert.Equal(3, snapshot.Count);
        Assert.Equal(3, q.Count);       // Snapshot 只看不清
        Assert.Contains(snapshot, x => x.Slot == QueueSlot.Steer);
        Assert.Contains(snapshot, x => x.Slot == QueueSlot.FollowUp);
        Assert.Equal(new[] { "甲", "乙", "丙" }, snapshot.Select(x => ((UserTrigger)x.Trigger).Text));
    }

    [Fact]
    public void Enqueue_when_not_accepting_returns_Rejected_and_does_not_grow()
    {
        var q = new TriggerQueue();
        q.Enqueue(Say("先"), QueueSlot.Steer);

        q.Accepting = false;

        Assert.Equal(EnqueueDisposition.Rejected, q.Enqueue(Say("后"), QueueSlot.Steer));
        Assert.Equal(EnqueueDisposition.Rejected, q.Enqueue(Say("后"), QueueSlot.FollowUp));
        Assert.Equal(1, q.Count);       // 只留关闭前那一条
        Assert.Single(q.Snapshot());
    }

    [Fact]
    public void Take_one_at_a_time_returns_exactly_one()
    {
        var q = new TriggerQueue();
        q.Enqueue(Say("甲"), QueueSlot.Steer);
        q.Enqueue(Say("乙"), QueueSlot.Steer);
        q.Enqueue(Say("丙"), QueueSlot.Steer);

        var taken = q.Take(QueueSlot.Steer, QueueMode.OneAtATime);

        Assert.Single(taken);
        Assert.Equal("甲", ((UserTrigger)taken[0].Trigger).Text);   // 取的是队头
        Assert.Equal(2, q.Count);
    }

    [Fact]
    public void Take_all_returns_every_queued_item()
    {
        var q = new TriggerQueue();
        q.Enqueue(Say("甲"), QueueSlot.FollowUp);
        q.Enqueue(Say("乙"), QueueSlot.FollowUp);
        q.Enqueue(Say("丙"), QueueSlot.FollowUp);

        var taken = q.Take(QueueSlot.FollowUp, QueueMode.All);

        Assert.Equal(3, taken.Count);
        Assert.Equal(QueueSlot.FollowUp, taken[0].Slot);
        Assert.Equal(0, q.Count);
    }

    [Fact]
    public void Take_keeps_fifo_order()
    {
        var q = new TriggerQueue();
        q.Enqueue(Say("A"), QueueSlot.Steer);
        q.Enqueue(Say("B"), QueueSlot.Steer);
        q.Enqueue(Say("C"), QueueSlot.Steer);

        var taken = q.Take(QueueSlot.Steer, QueueMode.All);

        // 入 A,B,C → 取回 A,B,C（不是栈）
        Assert.Equal(new[] { "A", "B", "C" }, taken.Select(x => ((UserTrigger)x.Trigger).Text));
    }

    [Fact]
    public void Take_on_empty_queue_returns_empty()
    {
        var q = new TriggerQueue();

        Assert.Empty(q.Take(QueueSlot.Steer, QueueMode.OneAtATime));
        Assert.Empty(q.Take(QueueSlot.Steer, QueueMode.All));
        Assert.Empty(q.Take(QueueSlot.FollowUp, QueueMode.All));
        Assert.Equal(0, q.Count);
    }

    [Fact]
    public void Clear_returns_both_slots_and_empties()
    {
        var q = new TriggerQueue();
        q.Enqueue(Say("甲"), QueueSlot.Steer);
        q.Enqueue(Say("乙"), QueueSlot.FollowUp);

        var cleared = q.Clear();

        Assert.Equal(2, cleared.Count);
        Assert.Contains(cleared, x => x.Slot == QueueSlot.Steer);
        Assert.Contains(cleared, x => x.Slot == QueueSlot.FollowUp);
        Assert.Equal(0, q.Count);
        Assert.Empty(q.Snapshot());
    }

    [Fact]
    public void EnqueuedAtUtcTicks_is_a_real_millisecond_value()
    {
        var q = new TriggerQueue();
        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        q.Enqueue(Say("甲"), QueueSlot.Steer);
        var item = q.Snapshot()[0];

        // 秒级口径会落在 1.7e9 附近，毫秒级在 1.7e12——这条同时钉住"是毫秒"。
        Assert.True(item.EnqueuedAtUtcTicks > 1_700_000_000_000,
                    $"EnqueuedAtUtcTicks 应是 Unix 毫秒，实为 {item.EnqueuedAtUtcTicks}");
        Assert.InRange(item.EnqueuedAtUtcTicks, before, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    // 超出 brief 的 8 条：Snapshot 交出去的是副本——GetQueued 会把它直接交给 UI，
    // 若返回活的 List，之后任何一次入队都会改到调用方手里那份。
    [Fact]
    public void Snapshot_is_a_copy_so_later_enqueues_do_not_change_it()
    {
        var q = new TriggerQueue();
        q.Enqueue(Say("甲"), QueueSlot.Steer);

        var snapshot = q.Snapshot();
        q.Enqueue(Say("乙"), QueueSlot.Steer);

        Assert.Single(snapshot);
        Assert.Equal(2, q.Count);
    }
}
