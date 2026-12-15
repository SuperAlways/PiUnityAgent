using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Host;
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

    // ——— EventDispatcher：14 条，分五组 ——
    // ① 全送达 / 载荷身份（T1–T2）② 按帧上限 / 按事件计数（T7 + Review Focus #2）
    // ③ 异常隔离 / 退订额度（T8–T10）④ 分发前过滤（T11–T12）⑤ 生命周期与作废（T13–T17）

    // T1：24 种 Kind 一条不漏、顺序与枚举序一致——`Drain` 的外层循环必须按批次顺序走。
    [Fact]
    public void Every_one_of_the_24_kinds_reaches_a_full_subscriber()
    {
        var d = new EventDispatcher("k");
        var got = new List<AgentSessionEvent>();
        using var _ = d.Subscribe(got.Add, kinds: null);

        foreach (AgentSessionEventKind kind in Enum.GetValues(typeof(AgentSessionEventKind)))
            d.Publish(kind, null);

        Assert.Equal(24, d.Drain());
        Assert.Equal(24, got.Count);
        Assert.Equal(Enum.GetValues(typeof(AgentSessionEventKind)).Cast<AgentSessionEventKind>(),
                     got.Select(e => e.Kind));
    }

    // T2：载荷按引用交付，不复制、不序列化——订阅者拿到的是生产的那个对象（21 §4.2「不可变 record」的前提）。
    [Fact]
    public void Payload_is_delivered_by_reference_not_copied()
    {
        var d = new EventDispatcher("k");
        var got = new List<AgentSessionEvent>();
        using var _ = d.Subscribe(got.Add, null);
        var payload = new PhaseChangedPayload { From = AgentPhase.Idle, To = AgentPhase.Thinking };

        d.Publish(AgentSessionEventKind.PhaseChanged, payload);
        d.Drain();

        Assert.Same(payload, got[0].Payload);
    }

    // T7：每帧最多 64 条（21 §7.5）——多的留在队列里，`Count` 必须跟着掉。
    [Fact]
    public void Drain_respects_the_frame_budget()
    {
        var d = new EventDispatcher("k");
        using var _ = d.Subscribe(_ => { }, null);
        for (var i = 0; i < 200; i++) d.Publish(AgentSessionEventKind.TurnStarted, null);

        Assert.Equal(64, d.Drain(64));
        Assert.Equal(136, d.Count);
        Assert.Equal(64, d.Drain(64));
        Assert.Equal(72, d.Count);
    }

    // Review Focus #2：多订阅者下若 `Drain` 按回调计数，Task 2 的守恒等式（入队 = 抽出 + 余量 + 丢弃）就不成立。
    // 2 个订阅者 × 3 条事件 = 6 次回调，但只送出 3 条事件。
    [Fact]
    public void Delivered_counts_events_not_callbacks()
    {
        var d = new EventDispatcher("k");
        using var a = d.Subscribe(_ => { }, null);
        using var b = d.Subscribe(_ => { }, null);
        for (var i = 0; i < 3; i++) d.Publish(AgentSessionEventKind.TurnStarted, null);

        Assert.Equal(3, d.Drain());
    }

    // T8：一个坏订阅者不拖垮别人（21 §7.4）——也不能把整批丢掉：好订阅者 5 条全收到，队列确实空了。
    [Fact]
    public void A_throwing_subscriber_does_not_starve_the_others()
    {
        var d = new EventDispatcher("k");
        var good = new List<AgentSessionEvent>();
        using var bad = d.Subscribe(_ => throw new InvalidOperationException("boom"), null);
        using var ok = d.Subscribe(good.Add, null);
        for (var i = 0; i < 5; i++) d.Publish(AgentSessionEventKind.TurnStarted, null);

        d.Drain();

        Assert.Equal(5, good.Count);
        Assert.Equal(0, d.Drain());                 // 队列空了；**没有**因为坏订阅者把整批丢掉
    }

    // T9：连续 5 次失败自动退订 + 摘表（`SubscriberCount` 归零，否则表会一直长）+ 退订后的 Dispose 是空操作。
    [Fact]
    public void Five_consecutive_failures_auto_unsubscribe_and_dispose_is_a_no_op()
    {
        var d = new EventDispatcher("k");
        var calls = 0;
        var bad = d.Subscribe(_ => { calls++; throw new InvalidOperationException(); }, null);

        for (var i = 0; i < 10; i++) d.Publish(AgentSessionEventKind.TurnStarted, null);
        d.Drain();

        Assert.Equal(5, calls);                     // 第 6 条起不再被调用
        bad.Dispose();                              // mod 的 using 收尾：必须是空操作（不抛）
        Assert.Equal(0, d.SubscriberCount);         // 自动退订必须**从表里移除**，不只是置 Disposed
    }

    // T10：成功一次就把「连续失败」清账——4 抛 + 1 成 + 4 抛 ≠ 退订，累计 9 次调用一次都没断。
    // 起步必须就抛（review I1）：若第一批 4 条全成功，「连续」从没接近过 5，删掉重置行也没人喊。
    [Fact]
    public void A_success_resets_the_failure_streak()
    {
        var d = new EventDispatcher("k");
        var calls = 0;
        var shouldThrow = true;                       // 起步就抛
        using var s = d.Subscribe(_ => { calls++; if (shouldThrow) throw new InvalidOperationException(); }, null);

        for (var i = 0; i < 4; i++) d.Publish(AgentSessionEventKind.TurnStarted, null);
        d.Drain();                                    // 抛 4 次 → ConsecutiveFailures == 4（差一次就被退订）

        shouldThrow = false;                          // 成功一次 → 必须重置到 0
        d.Publish(AgentSessionEventKind.TurnStarted, null);
        d.Drain();

        shouldThrow = true;                           // 再抛 4 次 → 若没重置，这次第 1 条就会触发 5 次上限
        for (var i = 0; i < 4; i++) d.Publish(AgentSessionEventKind.TurnStarted, null);
        d.Drain();

        Assert.Equal(9, calls);                       // 一次都没被退订
        Assert.Equal(1, d.SubscriberCount);
    }

    // T11：过滤器在回调之前起作用（21 §7.6）——24 条全发，只收到订阅的那一种。
    [Fact]
    public void Kind_filter_runs_before_the_callback()
    {
        var d = new EventDispatcher("k");
        var got = new List<AgentSessionEvent>();
        using var _ = d.Subscribe(got.Add, new[] { AgentSessionEventKind.ToolEnded });

        foreach (AgentSessionEventKind kind in Enum.GetValues(typeof(AgentSessionEventKind)))
            d.Publish(kind, null);
        var delivered = d.Drain();

        // 关键（review I2）：Drain 的返回值也必须按「有人匹配的事件」算——24 条里只有 ToolEnded 有订阅者。
        // 若 `anyMatched = true` 挪到内层循环开头（进循环就置位），这里会变成 24。
        Assert.Equal(1, delivered);
        Assert.Single(got);
        Assert.Equal(AgentSessionEventKind.ToolEnded, got[0].Kind);
    }

    // T12：`null` = 全部；空集合 = 一条都不收。空集合不是「不过滤」（Review Focus #3）。
    [Fact]
    public void Null_kinds_means_all_but_an_empty_set_means_none()
    {
        var d = new EventDispatcher("k");
        var all = new List<AgentSessionEvent>();
        var none = new List<AgentSessionEvent>();
        using var a = d.Subscribe(all.Add, null);
        using var b = d.Subscribe(none.Add, Array.Empty<AgentSessionEventKind>());

        d.Publish(AgentSessionEventKind.TurnStarted, null);
        d.Publish(AgentSessionEventKind.ToolEnded, null);
        d.Drain();

        Assert.Equal(2, all.Count);
        Assert.Empty(none);
    }

    // T13：退订即停送，且幂等（第二次 Dispose 不抛）——`using` 与手动退订可以同时存在。
    [Fact]
    public void Unsubscribe_stops_delivery_and_is_idempotent()
    {
        var d = new EventDispatcher("k");
        var got = new List<AgentSessionEvent>();
        var sub = d.Subscribe(got.Add, null);

        d.Publish(AgentSessionEventKind.TurnStarted, null); d.Drain();
        sub.Dispose(); sub.Dispose();                       // 第二次是空操作，不抛
        d.Publish(AgentSessionEventKind.TurnStarted, null); d.Drain();

        Assert.Single(got);
        Assert.Equal(0, d.SubscriberCount);
    }

    // T14：同一个委托注册两次 = 两个独立订阅，退订按**实例身份**、不按委托相等。
    // 退订的是**后注册**的那个：按委托相等实现（`Remove(First(s => s.Listener == listener))`）删掉的是**先注册**的
    // → 下面「Kind 序列」那条会红。**不写死红成什么样**（实测取决于 Remove/First 的匹配方向），
    // 只钉「剩下的是第一个」这个不变量。
    [Fact]
    public void The_same_listener_registered_twice_is_two_independent_subscriptions()
    {
        var d = new EventDispatcher("k");
        var got = new List<AgentSessionEvent>();
        Action<AgentSessionEvent> listener = got.Add;

        using var first = d.Subscribe(listener, new[] { AgentSessionEventKind.TurnStarted });  // 先注册的先活着
        var second = d.Subscribe(listener, new[] { AgentSessionEventKind.ToolEnded });         // 退订这一个

        d.Publish(AgentSessionEventKind.TurnStarted, null); d.Drain();
        d.Publish(AgentSessionEventKind.ToolEnded, null);   d.Drain();

        second.Dispose();                                   // 只退第二个（身份驱动，不是委托相等）
        d.Publish(AgentSessionEventKind.TurnStarted, null); d.Drain();
        d.Publish(AgentSessionEventKind.ToolEnded, null);   d.Drain();

        Assert.Equal(3, got.Count);                         // 第 1 条 TurnStarted 两次 + 第 2 条 ToolEnded 一次
        Assert.Equal(1, d.SubscriberCount);
        // 剩下的是**第一个**：ToolEnded 那条退订后再没来过。按委托相等实现会退错人 → 这里变成 TurnStarted, ToolEnded, ToolEnded
        Assert.Equal(
            new[] { AgentSessionEventKind.TurnStarted, AgentSessionEventKind.ToolEnded, AgentSessionEventKind.TurnStarted },
            got.Select(e => e.Kind).ToArray());
    }

    // T15：作废后不再送出，但队列不清——关闭时积了多少还要看得见（`Count` 仍读得到）。
    [Fact]
    public void Dispose_invalidates_every_subscription_but_keeps_the_count_visible()
    {
        var d = new EventDispatcher("k");
        var got = new List<AgentSessionEvent>();
        using var _ = d.Subscribe(got.Add, null);
        d.Publish(AgentSessionEventKind.TurnStarted, null);

        d.Dispose();

        Assert.Equal(0, d.Drain());                 // 作废后不再送出
        Assert.Equal(1, d.Count);                   // 队列不清（关闭时积了多少还看得见）
        Assert.Empty(got);
        Assert.Equal(0, d.SubscriberCount);
    }

    // T16：自动退订之后，mod 的 `using` 收尾再 Dispose 一次也不抛（Review Focus #4：不付第二次代价）。
    [Fact]
    public void Dispose_after_auto_unsubscribe_is_a_no_op()
    {
        var d = new EventDispatcher("k");
        var bad = d.Subscribe(_ => throw new InvalidOperationException(), null);
        for (var i = 0; i < 6; i++) d.Publish(AgentSessionEventKind.TurnStarted, null);
        d.Drain();

        var ex = Record.Exception(() => bad.Dispose());
        Assert.Null(ex);
    }

    // T17：作废后再订阅是调用方的 bug，抛 ObjectDisposedException（`Publish` 才是静默的，见 T15 的对照）。
    [Fact]
    public void Subscribe_after_dispose_throws()
    {
        var d = new EventDispatcher("k");
        d.Dispose();

        Assert.Throws<ObjectDisposedException>(() => d.Subscribe(_ => { }, null));
    }

    // 第 15 条（pre-review 补）：过滤层抛异常——不进回调、也不消耗「连续 5 次」的额度（21 §7.6 与 §7.4 必须分层）。
    // 把过滤并回回调那层 try，这条就红：20 次过滤抛会把这个订阅者直接退订掉（SubscriberCount 掉到 1）。
    [Fact]
    public void A_throwing_kind_filter_skips_that_subscriber_without_counting_a_failure()
    {
        var d = new EventDispatcher("k");
        var good = new List<AgentSessionEvent>();
        var badCalls = 0;
        using var bad = d.Subscribe(_ => badCalls++, new ThrowingKinds());
        using var ok = d.Subscribe(good.Add, null);

        for (var i = 0; i < 20; i++) d.Publish(AgentSessionEventKind.TurnStarted, null);
        d.Drain();

        // 夹具自检：这条绿 = 上面 Drain 里的过滤**真的抛了**——否则 badCalls == 0 也可能只是「过滤不匹配」。
        Assert.Throws<InvalidOperationException>(() => new ThrowingKinds().Contains(AgentSessionEventKind.TurnStarted));
        Assert.Equal(0, badCalls);                  // 过滤器抛 → 根本没进回调
        Assert.Equal(20, good.Count);               // 另一个订阅者不受影响
        Assert.Equal(2, d.SubscriberCount);         // **关键**：20 次过滤抛没有把它退订掉
    }

    // 第 16 条（pre-review 补）：Drain 的返回值问的是「事件送到没有」，不是「有没有人处理成功」——
    // 全部回调都抛，这条事件仍算送达（spec §7.7 的判定：事件确实送到了，是订阅者自己炸的）。
    [Fact]
    public void An_event_whose_callbacks_all_throw_still_counts_as_delivered()
    {
        var d = new EventDispatcher("k");
        using var bad = d.Subscribe(_ => throw new InvalidOperationException("boom"), null);

        d.Publish(AgentSessionEventKind.TurnStarted, null);

        Assert.Equal(1, d.Drain());          // 送达了，只是没人成功处理
        Assert.Equal(0, d.Count);            // 它已经离开队列，不是「还留着」
    }

    /// <summary>自定义集合：枚举即抛（模拟 mod 写坏的 <c>IReadOnlyCollection</c>）。</summary>
    /// <remarks>
    /// <c>IReadOnlyCollection&lt;T&gt;</c> 没有 <c>Contains</c> 成员——<see cref="EventDispatcher"/> 里那句
    /// <c>sub.Kinds.Contains(...)</c> 实际解析到 <c>Enumerable.Contains</c>，而它是<b>枚举</b>而不是调成员方法。
    /// 所以让 <c>GetEnumerator()</c> 抛是唯一与调用点绑定的写法：不依赖 <c>Enumerable.Contains</c>
    /// 有没有「<c>ICollection&lt;T&gt;</c> 快路径」这个实现细节——有也抛、没有也抛。
    /// </remarks>
    private sealed class ThrowingKinds : IReadOnlyCollection<AgentSessionEventKind>
    {
        public int Count => 0;

        public IEnumerator<AgentSessionEventKind> GetEnumerator()
            => throw new InvalidOperationException("bad filter");

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // ——— 接线层：一条端到端（Task 4 review I-1）———
    // 上面那批全部直接调 EventDispatcher，覆盖的是**被调方**的语义；它们拦不住 Task 4 那一行
    // `_dispatcher.Subscribe(listener, kinds)` 里 kinds 被写成 null——实测：改成 null 之后 1536 条全绿。
    // 所以这条从**真实装配路径**造会话（不是手搓三个件），把整条链走一遍：
    // 工厂 → AgentSession → Subscribe → Publish → Drain → 收到。
    [Fact]
    public async Task End_to_end_publish_reaches_a_subscriber_through_the_assembled_session()
    {
        // 走真实的装配路径（不是手搓 dispatcher）——这条钉的是「接线接对了」
        var session = (AgentSession)await AgentSessionFactory.BuildAsync(
            "yaolao/chat", AgentSessionOptions.Minimal("yaolao/chat"), "w1", new TestHost(), trace: null, default);

        try
        {
            var got = new List<AgentSessionEvent>();
            using var sub = session.Subscribe(got.Add, new[] { AgentSessionEventKind.ToolEnded });

            session.Publish(AgentSessionEventKind.TurnStarted, null);        // 被 kinds 过滤掉
            session.Publish(AgentSessionEventKind.ToolEnded, new ToolEndedPayload
            {
                CallId = "c1", ToolName = "t", IsError = false, DurationMs = 1, ResultSummary = "ok",
            });

            var delivered = session.Dispatcher.Drain();

            Assert.Equal(1, delivered);                     // 2 条里只有 ToolEnded 有人匹配
            Assert.Single(got);
            Assert.Equal(AgentSessionEventKind.ToolEnded, got[0].Kind);
            Assert.Equal("yaolao/chat", got[0].SessionKey); // 业务键一路透传到事件外壳
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    // ——— 接线层：G7 的两条反向语义（终审 M2）———
    // 上面 T15/T17 只在**裸 dispatcher** 上验过「作废后 Drain 恒 0 / Subscribe 抛」，钉不住
    // `AgentSession.DisposeAsync` 第 ③ 步那行 `_dispatcher.Dispose()`——整行删掉当时 199 条全绿。

    // 「session 关闭 → 订阅全部作废」：删掉 `_dispatcher.Dispose()`，这里就不抛了（T17 变成了死代码）。
    [Fact]
    public async Task Subscribe_on_a_disposed_session_throws()
    {
        var session = (AgentSession)await AgentSessionFactory.BuildAsync(
            "k", AgentSessionOptions.Minimal("k"), "w1", new TestHost(), trace: null, default);
        await session.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => session.Subscribe(_ => { }, null));
    }

    // 「Publish 作废后静默」：生产端可能是 loop 线程在收尾，抛会打断 `23` 附二 的倒序拆卸（spec §4.6）。
    // 变异：把 `EventDispatcher.Publish` 的 `if (_disposed) return;` 改成 throw → 这条红。
    [Fact]
    public async Task Publish_after_dispose_is_silent_not_an_exception()
    {
        var session = (AgentSession)await AgentSessionFactory.BuildAsync(
            "k", AgentSessionOptions.Minimal("k"), "w1", new TestHost(), trace: null, default);
        await session.DisposeAsync();

        var ex = Record.Exception(() => session.Publish(AgentSessionEventKind.TurnStarted, null));
        Assert.Null(ex);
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

public sealed class ExtensionSubscriptionTests
{
    [Fact]
    public void HasExtensionSubscriber_counts_only_live_extension_subscriptions_for_the_kind()
    {
        var d = new EventDispatcher("k");
        Assert.False(d.HasExtensionSubscriber(AgentSessionEventKind.ToolEnded));
        var mod = d.Subscribe(_ => { }, new[] { AgentSessionEventKind.ToolEnded });
        Assert.False(d.HasExtensionSubscriber(AgentSessionEventKind.ToolEnded));   // mod 的 Subscribe 不算
        var ext = d.Subscribe(_ => { }, new[] { AgentSessionEventKind.ToolEnded }, isExtension: true);
        Assert.True(d.HasExtensionSubscriber(AgentSessionEventKind.ToolEnded));
        Assert.False(d.HasExtensionSubscriber(AgentSessionEventKind.RunStarted));
        ext.Dispose();
        Assert.False(d.HasExtensionSubscriber(AgentSessionEventKind.ToolEnded));
        mod.Dispose();
    }

    [Fact]
    public void Extension_subscription_auto_unsubscribes_after_five_consecutive_failures()
    {
        var d = new EventDispatcher("k");
        var calls = 0;
        var handle = d.Subscribe(
            _ => { calls++; throw new InvalidOperationException("boom"); },
            new[] { AgentSessionEventKind.ToolEnded },
            isExtension: true);
        for (var i = 0; i < 6; i++)
        {
            d.Publish(AgentSessionEventKind.ToolEnded, new object());
            d.Drain();
        }

        Assert.Equal(5, calls);
        Assert.False(d.HasExtensionSubscriber(AgentSessionEventKind.ToolEnded));
        handle.Dispose();   // 幂等
    }

    [Fact]
    public void Disposed_dispatcher_reports_no_extension_subscribers()
    {
        var d = new EventDispatcher("k");
        d.Subscribe(_ => { }, null, isExtension: true);
        d.Dispose();
        Assert.False(d.HasExtensionSubscriber(AgentSessionEventKind.ToolEnded));
    }
}
