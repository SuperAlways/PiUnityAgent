using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>P5.3 事件分发的断言：有界队列 / 丢最旧 / 按帧分发（<c>21</c> §7）。</summary>
/// <remarks>
/// <para>本文件是 P5.3 唯一的新测试文件——Tasks 2/3 往这里追加队列与分发的断言。</para>
/// <para><b>为什么契约断言在这里</b>：下面这条钉的是 <see cref="HealthIssue"/> 的形状，
/// 本质属于契约（<see cref="ContractShapeTests"/> / <see cref="ContractShapeDebtTests"/>），
/// 但它是 <c>21</c> §7.3「丢事件必须可观测」的载体，为它单开一个文件不值（plan Ruling 1）。
/// 将来 P5.8 写 <c>GetHealthAsync</c> 时若该搬家，搬一行。</para>
/// </remarks>
public sealed class EventDispatchTests
{
    // 21 §7.3：队列满时丢最旧的，丢了多少必须能看见——所以 HealthIssue 要有 EventBacklog。
    // 追加在末尾：枚举值与 24-b 的书写顺序绑定，插中间会改掉已有值。
    [Fact]
    public void HealthIssue_has_EventBacklog_as_its_last_value()
    {
        var values = Enum.GetValues(typeof(HealthIssue)).Cast<HealthIssue>().ToArray();
        Assert.Equal(7, values.Length);
        Assert.Equal(HealthIssue.EventBacklog, values[6]);      // 追加在末尾，不动已有顺序
    }
}

/// <summary><see cref="EventQueue"/> 的断言：<c>Seq</c> 保序 / 满则丢最旧 / 丢事件留空洞（<c>21</c> §7.2–7.3）。</summary>
/// <remarks>
/// <para><b>为什么与 <see cref="EventDispatchTests"/> 同一个文件、却是两个类</b>：简报把测试放在
/// <c>EventDispatchTests.cs</c>（本阶段唯一新测试文件），而 Step 2/4 的过滤器写的是
/// <c>FullyQualifiedName~EventQueueTests</c>——文件与类名各说各的。C# 的「文件」只是容器，
/// 一个文件两个类同时满足两条约束（Task 3 的 14 条断言也进这个文件）。</para>
/// <para><b>四条断言的分工</b>：起点 / 溢出空洞 / 守恒 / <c>Take</c> 上限——前三条一起把
/// 「<c>Seq</c> 空洞 = 丢事件」钉死，第四条钉 <c>Take(max)</c> 的截断与 <c>Count</c> 的剩余量。</para>
/// </remarks>
public sealed class EventQueueTests
{
    // 21 §7.2：同一 session 内 Seq 从 1 起、逐条 +1——订阅者据此判断「有没有漏」。SessionKey 随每条事件带上。
    [Fact]
    public void Seq_starts_at_1_and_increases_by_1()
    {
        var q = new EventQueue("k", capacity: 10);
        for (var i = 0; i < 5; i++) q.Enqueue(AgentSessionEventKind.TurnStarted, null);

        var batch = q.Take(10);
        Assert.Equal(new long[] { 1, 2, 3, 4, 5 }, batch.Select(e => e.Seq));
        Assert.All(batch, e => Assert.Equal("k", e.SessionKey));
    }

    // 21 §7.3：满则丢最旧——12 条进容量 4，前 8 条被丢；Seq 仍从 1 数到 12，于是 5..8 是空洞。
    // 空洞若不存在（比如被丢的那条没占号），「丢事件」就只能靠计数发现，订阅者无从对齐。
    [Fact]
    public void Overflow_drops_the_oldest_and_leaves_a_gap_in_Seq()
    {
        var q = new EventQueue("k", capacity: 4);
        for (var i = 0; i < 12; i++) q.Enqueue(AgentSessionEventKind.TurnStarted, null);

        var batch = q.Take(100);
        Assert.Equal(4, batch.Count);
        Assert.Equal(new long[] { 9, 10, 11, 12 }, batch.Select(e => e.Seq));   // 5..8 被丢了 → 空洞
        Assert.Equal(8, q.DroppedCount);
    }

    // 21 §7.3：入队 = 抽出 + 余量 + 丢弃——三个计数器必须闭合，否则「有时候不刷新」查不出账。
    [Fact]
    public void Dropped_count_is_conserved()
    {
        const int sent = 2000, capacity = 1024;
        var q = new EventQueue("k", capacity);
        for (var i = 0; i < sent; i++) q.Enqueue(AgentSessionEventKind.TurnStarted, null);

        var taken = q.Take(100_000);
        Assert.Equal(1024, taken.Count);                        // Take(100_000) 把 1024 条全抽走
        Assert.Equal(0, q.Count);                               // 余 0
        Assert.Equal(976, q.DroppedCount);                      // 2000 − 1024 = 976
        Assert.Equal(capacity, q.Count + taken.Count);          // 队列余量 + 抽出 = 容量
        Assert.Equal(sent, taken.Count + q.Count + (int)q.DroppedCount);   // 守恒
    }

    // 21 §7.5：每帧只抽 max 条——多的留在队列里等下一帧；缺省容量 1024 要能被读到。
    [Fact]
    public void Take_respects_max_and_capacity_is_exposed()
    {
        var q = new EventQueue("k", capacity: 1024);
        for (var i = 0; i < 200; i++) q.Enqueue(AgentSessionEventKind.TurnStarted, null);

        Assert.Equal(1024, q.Capacity);
        Assert.Equal(64, q.Take(64).Count);
        Assert.Equal(136, q.Count);
        Assert.Empty(q.Take(0));        // max <= 0 返回空数组，且不动队列
        Assert.Empty(q.Take(-3));
        Assert.Equal(136, q.Count);
    }

    // 21 §7.2：本条是「Seq 与入队同锁」唯一有牙的断言——前四条全是单线程，锁内锁外分配在单线程下**可观测等价**，
    // 把 _seq++ 挪出锁（普通 ++ 或 Interlocked.Increment）它们 4 条照样全绿。
    // ① 抓「不原子」：普通 ++ 会丢更新 → 号重复且不全；② 抓「原子但锁外」：号唯一了，但可能 101 排到 100 前面。
    // 不 flaky 的真因不是「Parallel.For 确定性」（它并不确定），而是**断言对任何交错都成立**：
    // 任何并发交错下「号必为 1..4000」与「队列内号序递增」都必须为真，所以不存在"恰好通过"的调度。
    // ⚠️ 已知局限：单核（DOTNET_PROCESSOR_COUNT=1）下线程近乎串行，变异可能假绿（实测 3/3 存活）；
    // 多核下两种变异必红（12 核实测 10/10）。CI 若跑单核，这条的价值降到"阅读时的提醒"。
    // 容量 100_000 保证全程不触发丢弃。
    [Fact]
    public void Seq_stays_unique_and_ordered_under_concurrent_enqueue()
    {
        var q = new EventQueue("k", capacity: 100_000);      // 足够大，不触发丢弃
        const int perThread = 2000;

        Parallel.For(0, 2, _ =>
        {
            for (var i = 0; i < perThread; i++) q.Enqueue(AgentSessionEventKind.TurnStarted, null);
        });

        var batch = q.Take(100_000);
        Assert.Equal(perThread * 2, batch.Count);

        // ① 不重复、不空缺：4000 条应恰好是 1..4000
        var seqs = batch.Select(e => e.Seq).OrderBy(s => s).ToArray();
        Assert.Equal(Enumerable.Range(1, perThread * 2).Select(i => (long)i), seqs);

        // ② 队列内部没有乱序：抽出的顺序必须严格递增
        //    （`Interlocked` 能保证唯一但不保证入队顺序 —— 这条抓的就是它）
        for (var i = 1; i < batch.Count; i++)
            Assert.True(batch[i - 1].Seq < batch[i].Seq,
                $"乱序：位置 {i - 1} 是 {batch[i - 1].Seq}，位置 {i} 是 {batch[i].Seq}");
    }
}
