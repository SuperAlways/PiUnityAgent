using System;
using System.Collections.Generic;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

/// <summary>单个 Session 的事件队列：有界 + 单调 <see cref="AgentSessionEvent.Seq"/> + 丢弃计数（<c>21</c> §7.2–7.3）。</summary>
/// <remarks>
/// <para><b>纯数据结构，零依赖</b>：不认识 session、不碰 IO、不发通知——只做「入队 / 抽一批 / 报数」。
/// 生产端是 loop 线程，消费端是 <c>Hosts.Unity.Update</c> 所在的主线程（<c>21</c> §7.1），所以每个成员都得自己上锁。</para>
/// <para><b>「空洞 = 丢事件」的两半</b>：<see cref="Enqueue"/> 里<b>先腾位、再分配 <c>Seq</c>、再入队</b>——
/// 被丢掉的那条也用掉一个号，于是订阅者看到的 <c>Seq</c> 一跳，就精确等于一条（或几条）被丢。
/// <b><c>Seq</c> 与入队同锁</b>是 <c>21</c> §7.2「保序与丢事件检测」的全部实现——分开就两者都失效：
/// 锁外分配（<c>Interlocked</c> 保证唯一）会让 <c>Seq=5</c> 排到 <c>Seq=4</c> 前面；先分配后丢则号不跳，空洞消失。</para>
/// <para><b><see cref="Take"/> 返回快照数组，不是活视图</b>：调用方在锁外遍历它，遍历期间生产者可以继续
/// <see cref="Enqueue"/>（它只动队列，不动已交出去的数组）。</para>
/// </remarks>
internal sealed class EventQueue
{
    private readonly object _gate = new object();
    private readonly Queue<AgentSessionEvent> _items;
    private readonly int _capacity;
    private readonly string _sessionKey;

    /// <summary>最后一个分配出去的 <c>Seq</c>。从 0 起，第一条入队后为 1。</summary>
    private long _seq;

    /// <summary>因队列满而被丢掉的条数。<c>long</c>：长跑会话一周也数得完 <c>int</c>，但账不该有溢出这种解释。</summary>
    private long _dropped;

    /// <summary>建一条队列。<paramref name="capacity"/> 是上限，满后丢最旧（<c>21</c> §7.3 的默认 1024）。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="sessionKey"/> 为 <c>null</c>。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="capacity"/> 不为正（容量 0 的队列丢不进任何一条）。</exception>
    internal EventQueue(string sessionKey, int capacity = 1024)
    {
        _sessionKey = sessionKey ?? throw new ArgumentNullException(nameof(sessionKey));
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
        _items = new Queue<AgentSessionEvent>(capacity);
    }

    /// <summary>当前积压条数（锁内读）。</summary>
    internal int Count
    {
        get { lock (_gate) { return _items.Count; } }
    }

    /// <summary>累计丢弃条数（锁内读）。<see cref="Count"/> 掉下去而它涨上去，就是「丢过」。</summary>
    internal long DroppedCount
    {
        get { lock (_gate) { return _dropped; } }
    }

    /// <summary>上限，构造后不变。</summary>
    internal int Capacity => _capacity;

    /// <summary>入队一条。满则先丢最旧的一条，<b>再</b>分配 <c>Seq</c>，<b>再</b>入队——三步同锁、顺序不可换。</summary>
    internal void Enqueue(AgentSessionEventKind kind, object? payload)
    {
        lock (_gate)
        {
            // ① 先腾位：被丢的那条也要「用掉一个号」，见下面 ② 的注释。
            if (_items.Count >= _capacity)
            {
                _items.Dequeue();
                _dropped++;
            }

            // ② 再分配 Seq：等号被丢的那条已经用掉了，所以序号在这里跳过 → 订阅者看到空洞 = 丢事件。
            //    这行必须在锁内：Interlocked 能保证唯一，但不保证入队顺序（Seq=5 会排到 Seq=4 前面）。
            _seq++;

            // ③ 再入队：Seq 的先后在这里变成队列里的先后。
            _items.Enqueue(new AgentSessionEvent(kind, _seq, _sessionKey, payload));
        }
    }

    /// <summary>抽走最多 <paramref name="max"/> 条，按入队顺序返回快照数组；<paramref name="max"/> 不为正时返回空数组。</summary>
    /// <remarks>抽走即出队：返回的条数从 <see cref="Count"/> 里扣掉，不会重复交付。</remarks>
    internal IReadOnlyList<AgentSessionEvent> Take(int max)
    {
        if (max <= 0) return Array.Empty<AgentSessionEvent>();

        lock (_gate)
        {
            var n = Math.Min(max, _items.Count);
            if (n == 0) return Array.Empty<AgentSessionEvent>();

            var batch = new AgentSessionEvent[n];
            for (var i = 0; i < n; i++) batch[i] = _items.Dequeue();
            return batch;
        }
    }
}
