using System;
using System.Collections.Generic;
using System.Linq;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

/// <summary>订阅表 + 按帧分发：把 <see cref="EventQueue"/> 里的一条事件送给订阅者（<c>21</c> §7.4–7.6、§八）。</summary>
/// <remarks>
/// <para><b>三个线程、四种入口</b>：<see cref="Publish"/> 来自 loop 线程，<see cref="Drain"/> 来自主线程，
/// <see cref="Dispose"/> 可能来自任意线程（session 关闭、mod 卸载）——所以订阅表自带 <c>_gate</c>，
/// <see cref="_disposed"/> 是 <c>volatile</c> 且只用来做「早退」判断，不当锁用。
/// <b>本类不认识 <c>AgentSession</c></b>（plan 的全局约束：否则 <c>Publish</c> 与 <c>Drain</c> 各自成环）。</para>
/// <para><b><see cref="Drain"/> 的五个分支，顺序不可换</b>：作废早退 → 抽一批 → 拍订阅表快照 → 外层事件 / 内层订阅者 → 按<b>事件</b>计数返回。
/// 三个易错点写在各分支的注释里，读代码时按编号找。</para>
/// <para><b>返回值按「事件」计，不按「回调」计</b>：2 个订阅者 × 3 条事件 = 6 次回调，但 <see cref="Drain"/> 返回 3。
/// 否则 Task 2 的守恒等式（<c>入队 = 抽出 + 余量 + 丢弃</c>）在这里对不上账。</para>
/// </remarks>
internal sealed class EventDispatcher : IDisposable
{
    /// <summary>连续失败到第几次就自动退订（<c>21</c> §7.4 的 5）。</summary>
    private const int MaxConsecutiveFailures = 5;

    private readonly object _gate = new object();

    /// <summary>订阅表。只在 <see cref="_gate"/> 内读写；遍历一律先 <see cref="Snapshot"/>。</summary>
    private readonly List<Subscription> _subscriptions = new List<Subscription>();

    private readonly EventQueue _queue;

    /// <summary>作废标记。<c>volatile</c>：<see cref="Publish"/> / <see cref="Drain"/> 在锁外读它（写仍在锁内）。</summary>
    private volatile bool _disposed;

    /// <summary>建一个分发器。<paramref name="capacity"/> 直接交给内部队列（默认 1024，<c>21</c> §7.3）。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="sessionKey"/> 为 <c>null</c>（由 <see cref="EventQueue"/> 抛）。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="capacity"/> 不为正（由 <see cref="EventQueue"/> 抛）。</exception>
    internal EventDispatcher(string sessionKey, int capacity = 1024)
    {
        _queue = new EventQueue(sessionKey, capacity);
    }

    /// <summary>队列里的积压条数（直接问队列，锁内读）。</summary>
    internal int Count => _queue.Count;

    /// <summary>累计丢弃条数（直接问队列）。<c>Status.DroppedEventCount</c> 的来源之一（<c>21</c> §7.3）。</summary>
    internal long DroppedCount => _queue.DroppedCount;

    /// <summary>表里的订阅数。自动退订与 <see cref="Dispose"/> 之后都应归零——这是「表没漏」的唯一读数。</summary>
    internal int SubscriberCount
    {
        get { lock (_gate) { return _subscriptions.Count; } }
    }

    /// <summary>入队一条。<b>已作废时静默丢弃，不抛</b>（<c>21</c> §八 规则二）。</summary>
    /// <remarks>
    /// 生产端可能是 loop 线程在收尾：抛 <see cref="ObjectDisposedException"/> 会打断 <c>DisposeAsync</c> 的倒序拆卸，
    /// 而「关闭后还发事件」本身无害——队列里的东西已经没人抽了。调用方要判断，读 <c>Status</c>，不要靠异常。
    /// </remarks>
    internal void Publish(AgentSessionEventKind kind, object? payload)
    {
        if (_disposed) return;
        _queue.Enqueue(kind, payload);
    }

    /// <summary>订阅。<paramref name="kinds"/> 为 <c>null</c> = 全部；空集合 = 一条都不收（<c>21</c> §7.6）。</summary>
    /// <param name="listener">回调。</param>
    /// <param name="kinds">Kind 白名单；<c>null</c> = 全部。</param>
    /// <param name="isExtension"><c>true</c> 表示这是扩展 <c>On</c> 的订阅，供 <c>HasExtensionHandlers</c> 判据
    /// （mod 自己的 <see cref="Subscribe(Action{AgentSessionEvent}, IReadOnlyCollection{AgentSessionEventKind}?)"/> 不算）。</param>
    /// <exception cref="ArgumentNullException"><paramref name="listener"/> 为 <c>null</c>——在构造订阅之前判。</exception>
    /// <exception cref="ObjectDisposedException">分发器已作废。守卫在锁内：闭掉「读到未作废 → 别的线程清表 → 订进空表」的窗口。</exception>
    internal IDisposable Subscribe(
        Action<AgentSessionEvent> listener,
        IReadOnlyCollection<AgentSessionEventKind>? kinds,
        bool isExtension = false)
    {
        if (listener is null) throw new ArgumentNullException(nameof(listener));

        // 移除委托随订阅走：Subscription 只拿到「把自己摘掉」这一项能力，拿不到 dispatcher 的其余成员。
        var sub = new Subscription(listener, kinds, isExtension, RemoveFromTable);
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(EventDispatcher));
            _subscriptions.Add(sub);
        }
        return sub;
    }

    /// <summary>指定 <paramref name="kind"/> 上是否还有<b>活着的</b>扩展订阅（<c>isExtension</c> 标记为真的那个）。</summary>
    /// <param name="kind">要问的事件类型。</param>
    /// <remarks>
    /// <para><b>扩展 <c>On</c> 的订阅才计数</b>：mod 自己调的 <see cref="Subscribe(Action{AgentSessionEvent}, IReadOnlyCollection{AgentSessionEventKind}?)"/> 不算——
    /// 否则 mod 订阅一个事件就会让自己"看起来有扩展处理器"，<c>HasExtensionHandlers</c> 的判据就被污染了。</para>
    /// <para><b>过滤集合抛异常当不匹配</b>：与 <see cref="Drain"/> 的过滤同一口径（<c>21</c> §7.6 过滤在分发前），
    /// 不许把 mod 集合的异常带给提问方。</para>
    /// <para><b>已作废 → <c>false</c>，不抛</b>：<see cref="Dispose"/> 在锁内清表，本方法只遍历表，天然看不到任何订阅。</para>
    /// </remarks>
    internal bool HasExtensionSubscriber(AgentSessionEventKind kind)
    {
        lock (_gate)
        {
            foreach (var sub in _subscriptions)
            {
                if (!sub.IsExtension || sub.Disposed) continue;
                if (sub.Kinds is null) return true;

                bool matched;
                try
                {
                    matched = sub.Kinds.Contains(kind);
                }
                catch
                {
                    continue;   // 过滤集合抛异常 = 不匹配（与 Drain 同口径）
                }

                if (matched) return true;
            }

            return false;
        }
    }

    /// <summary>抽最多 <paramref name="max"/> 条（默认 64，<c>21</c> §7.5）并分发，返回<b>送达的事件条数</b>。</summary>
    /// <returns>至少有一个订阅者匹配到的事件条数；空批次或已作废时为 0。</returns>
    internal int Drain(int max = 64)
    {
        // ① 作废早退。volatile 读：Dispose 置位后，这里的下一次读必然看见（Review Focus #1 的可见性）。
        if (_disposed) return 0;

        // ② 抽一批。Take 返回的是锁内做出的数组快照，锁外遍历它期间 Publish 可以继续入队——不必再拷一层。
        var batch = _queue.Take(max);
        if (batch.Count == 0) return 0;

        return Deliver(batch);
    }

    /// <summary>把调用时刻已入队的全部事件同步送达活着的订阅者（关闭前最后一步用，Finding 4）。</summary>
    /// <returns>至少有一个订阅者匹配到的事件条数；队列空或已作废时为 0。</returns>
    /// <remarks>
    /// <para><b>为什么不能简单循环 <see cref="Drain"/> 直到返回 0</b>：<see cref="Drain"/> 按「有订阅者匹配的事件」计数——
    /// 队头 64 条都没人订阅时它返回 0，但后面那条 <c>SessionClosing</c> 仍有人在等；用 0 当停机哨兵会把它漏掉。</para>
    /// <para><b>有界</b>：预算 = 调用时刻的 <see cref="_queue"/> 条数（快照），回调里新 <c>Publish</c> 的事件留给
    /// 之后的 <see cref="Dispose"/> 丢弃，不会无限绕。回调在锁外执行（<see cref="Deliver"/> 先拍订阅表快照），
    /// 回调里退订 / 再入队 / 甚至 <c>Dispose</c> 都不会死锁（下一批开头的 <c>_disposed</c> 判断会停下）。</para>
    /// </remarks>
    internal int DrainAll()
    {
        if (_disposed) return 0;

        var remaining = _queue.Count;
        var delivered = 0;
        while (remaining > 0 && !_disposed)
        {
            var batch = _queue.Take(remaining < 256 ? remaining : 256);
            if (batch.Count == 0) break;
            remaining -= batch.Count;
            delivered += Deliver(batch);
        }

        return delivered;
    }

    /// <summary>把一批事件按序分发给订阅者快照；返回至少有一个订阅者匹配的事件条数。</summary>
    private int Deliver(IReadOnlyList<AgentSessionEvent> batch)
    {
        // ③ 拍订阅表快照（锁内复制、锁外遍历）：调用方在回调里退订/新增订阅，都不会把这张表改坏。
        var subs = Snapshot();

        // ④ 外层事件、内层订阅者：同一条事件先送给所有订阅者，再送下一条——保序由外层循环保证（21 §7.2）。
        var deliveredEvents = 0;
        foreach (var evt in batch)
        {
            var anyMatched = false;
            foreach (var sub in subs)
            {
                // 本批开始后才退订的订阅者：快照里还在，但已经不该被调用。
                if (sub.Disposed) continue;

                if (sub.Kinds is not null)
                {
                    bool matched;

                    // 过滤与回调分两层 try：Contains 抛是 mod 那个集合的问题，
                    // 不许消耗它「连续失败 5 次」的额度，也不该把异常带给别人（21 §7.6 过滤在分发前）。
                    try
                    {
                        matched = sub.Kinds.Contains(evt.Kind);
                    }
                    catch
                    {
                        continue;
                    }

                    if (!matched) continue;
                }

                // 匹配到订阅者就算「这条事件有人要」——哪怕回调随后抛了（21 §7.4：抛归抛，送达的事实不变）。
                anyMatched = true;

                try
                {
                    sub.Listener(evt);
                    sub.ConsecutiveFailures = 0;      // 成功一次就清账：连的是「连续」失败，不是累计。
                }
                catch
                {
                    if (++sub.ConsecutiveFailures >= MaxConsecutiveFailures)
                    {
                        // 先置 Disposed 再摘表：两次动作之间若有人拍了新快照，也只会看到「已退订」。
                        sub.Disposed = true;
                        RemoveFromTable(sub);          // 必须摘表，只置标记的话表会一直长（T9 钉的就是这个）
                    }
                }
            }

            // 按事件计，不按回调计：2 个订阅者 × 3 条事件 = 6 次回调，这里只加 3。
            if (anyMatched) deliveredEvents++;
        }

        // ⑤
        return deliveredEvents;
    }

    /// <summary>作废：清表 + 置标记。队列<b>不清</b>——<see cref="Drain"/> 已返回 0，清它是纯浪费，而 <see cref="Count"/> 还要给测试与健康检查看。</summary>
    /// <remarks>幂等：第二次调用是空操作。mod 手里的 <see cref="IDisposable"/> 在作废后也变空操作（<c>21</c> §八 规则二）。</remarks>
    public void Dispose()
    {
        Subscription[] toDispose;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            toDispose = _subscriptions.ToArray();
            _subscriptions.Clear();
        }

        // 锁外置标记：让还在 using 里的订阅退订成为空操作，不必再抢锁。
        foreach (var s in toDispose) s.Disposed = true;
    }

    /// <summary>订阅表的快照（锁内复制）。</summary>
    private Subscription[] Snapshot()
    {
        lock (_gate) { return _subscriptions.ToArray(); }
    }

    /// <summary>从表里摘掉一个订阅（锁内）。对不在表里的实例是空操作——Dispose 与自动退订可能都走到这里。</summary>
    private void RemoveFromTable(Subscription sub)
    {
        lock (_gate) { _subscriptions.Remove(sub); }
    }

    /// <summary>一个订阅：回调 + Kind 过滤器 + 连续失败计数 + 退订能力。</summary>
    /// <remarks>
    /// <para><b>为什么是嵌套类而不是直接持有 dispatcher 字段</b>：它只需要「把自己从表里摘掉」，所以拿到的是
    /// 构造时传入的 <see cref="Action{Subscription}"/>，而不是外层实例——订阅拿不到 <c>Publish</c> / <c>Dispose</c> / 队列，
    /// 也不会在外层对象图里多一条隐式强引用链。</para>
    /// <para><b>身份驱动，不是委托相等</b>：同一个 <see cref="Action{T}"/> 注册两次是两个独立订阅，
    /// 退掉其中一个不影响另一个（表里按引用比对，<see cref="List{T}.Remove"/> 用默认比较器 = 引用相等）。</para>
    /// <para><b>字段而非属性</b>：<see cref="Disposed"/> 要 <c>volatile</c>（<see cref="Drain"/> 在锁外读，退订可能在任意线程），
    /// 而 <c>volatile</c> 不能加在自动属性上。<see cref="ConsecutiveFailures"/> 只在 <see cref="Drain"/> 里读写，
    /// 而 <see cref="Drain"/> 只由主线程调（<c>21</c> §7.1），所以是普通字段。</para>
    /// </remarks>
    private sealed class Subscription : IDisposable
    {
        private readonly Action<Subscription> _remove;

        internal Subscription(
            Action<AgentSessionEvent> listener,
            IReadOnlyCollection<AgentSessionEventKind>? kinds,
            bool isExtension,
            Action<Subscription> remove)
        {
            Listener = listener;
            Kinds = kinds;
            IsExtension = isExtension;
            _remove = remove;
        }

        /// <summary>订阅者的回调。抛异常会被 <see cref="Drain"/> 吞掉并记账（<c>21</c> §7.4）。</summary>
        internal Action<AgentSessionEvent> Listener { get; }

        /// <summary>Kind 白名单；<c>null</c> = 全部，空集合 = 一条都不收（<c>21</c> §7.6）。</summary>
        internal IReadOnlyCollection<AgentSessionEventKind>? Kinds { get; }

        /// <summary><c>true</c> = 扩展 <c>On</c> 的订阅，供 <see cref="HasExtensionSubscriber"/> 判据（mod 自己的 <c>Subscribe</c> 不算）。</summary>
        internal bool IsExtension { get; }

        /// <summary>连续失败次数。成功一次归零。</summary>
        internal int ConsecutiveFailures;

        /// <summary>已退订 / 已作废。<c>volatile</c>：写者可能是 mod 线程或 <see cref="EventDispatcher.Dispose"/>。</summary>
        internal volatile bool Disposed;

        /// <summary>退订：置标记 + 从表里摘掉。<b>幂等</b>——自动退订之后 mod 的 <c>using</c> 收尾再调一次不抛。</summary>
        public void Dispose()
        {
            if (Disposed) return;
            Disposed = true;
            _remove(this);      // 并发两次 Dispose 时第二次只是 Remove 未命中，无害（Remove 在锁内）
        }
    }
}
