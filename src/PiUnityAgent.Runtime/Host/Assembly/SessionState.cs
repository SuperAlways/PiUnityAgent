using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

/// <summary>一个会话的运行态：COW 的 <c>Messages</c>、缓存的 <see cref="Status"/>、流式 <c>_partial</c>、轮次与用量计数（spec §4.4、<c>19</c> §四）。</summary>
/// <remarks>
/// <para><b>三条引用换写，三条理由不同</b>：
/// <see cref="Messages"/> 是 COW——<see cref="AppendMessage"/> 建新数组再换引用，<b>旧数组一个字节都不动</b>
/// （UI 线程可能正握着上一帧拿到的那份在遍历）；<see cref="Status"/> 是缓存——只在离散变化点重建，
/// getter 里不 <c>new</c>（UI 每帧读，<c>19</c> §四「发布频率：只在离散事件上换引用，不在 delta 上更新」）；
/// <c>_partial</c> 是单引用——流式的每一帧都换，读者只取最新一份。</para>
/// <para><b>多写者：loop 线程 + 主线程</b>（<c>19</c> §六：steer / followUp 由主线程入队——<c>AgentLoop.Enqueue</c> 会刷
/// <c>SetQueueState</c>；loop 线程同时在推 Phase / Turn / Usage）。每个 setter 的「读旧快照 — <c>with</c> — 写回」整段在
/// <see cref="_gate"/> 里串行化：两线程各持一份旧快照各自写回时，后写者的旧字段会盖掉先写者的新值（丢更新）。
/// 锁只包写入，<see cref="SetPhase"/> 的 <c>PhaseChanged</c> 在锁外发（不持锁回调订阅者）。</para>
/// <para><b>getter 不加锁</b>：读出来的是不可变快照（record / 数组 / <see cref="Usage"/> 都是换引用、发布后不再变），
/// 只靠 <see cref="Volatile.Read"/> 的发布语义让读线程看见完整对象；读侧可能是主线程（UI）或任意订阅者。</para>
/// <para><b>本类不碰 entries、不碰队列</b>（spec §4.4 的分工表）：它只存"跑起来之后变了什么"，
/// 落盘归 <c>SessionFacts</c>、排队归 <c>TriggerQueue</c>。</para>
/// <para><b>spec §4.4 的 32 行里本阶段只有 13 行有生产者</b>，其余恒为 0 / null / false——
/// 那 19 行不是漏了，是各自归 P5.5–P5.9；<c>Status_keeps_the_p5x_fields_at_their_zero_values</c> 钉的就是"不许顺手写脏"。</para>
/// </remarks>
internal sealed class SessionState
{
    private readonly EventDispatcher _events;

    /// <summary>写侧串行化（Fix round 1/5）：setter 的读-改-写整段进这把锁——写者是 loop 线程与主线程（入队刷状态）两条执行流。</summary>
    private readonly object _gate = new object();

    /// <summary>COW 的消息快照。写侧串行化（见 setter 的锁），读侧任意。</summary>
    private IReadOnlyList<Message> _messages = Array.Empty<Message>();

    /// <summary>流式的半成品；null = 没在流式。</summary>
    private Message? _partial;

    /// <summary>缓存的不可变快照；只在下面每个 setter 里整体换引用。</summary>
    private AgentStatus _status;

    /// <summary>本会话累计用量（<b>跨 run 累加</b>，不清零）。</summary>
    private Usage _usage = new Usage();

    /// <summary><see cref="SetQueueState"/> 记下的队列积压条数：<c>PendingMessageCount = 本值 + PendingInjectedCount</c>（P5.8 Task 7）。</summary>
    /// <remarks>受 <see cref="_gate"/> 护；两个 setter 都重算合成值（<c>AgentStatus.PendingMessageCount</c> 是派生快照，不单独存真相）。</remarks>
    private int _queuePending;

    /// <summary>看门狗是否已放弃自动恢复（P5.9 spec §4.6）：只存私有 bool，<b>不进 <c>AgentStatus</c> 的 33 个字段</b>。</summary>
    /// <remarks>受 <see cref="_gate"/> 护；读侧是 <see cref="Supervisor.GetHealth"/>（<c>GetHealthAsync</c>）。由 <c>AgentLoop.WatchdogTick</c> 置位、<c>Completed</c> 清除。</remarks>
    private bool _watchdogAbandoned;

    /// <summary>建一个空状态；<see cref="Status"/> 的 <c>SessionKey</c> 在这里定下来，其余字段取默认值。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="sessionKey"/> 或 <paramref name="events"/> 为 <c>null</c>。</exception>
    internal SessionState(string sessionKey, EventDispatcher events)
    {
        if (sessionKey is null) throw new ArgumentNullException(nameof(sessionKey));
        _events = events ?? throw new ArgumentNullException(nameof(events));

        // LastHeartbeatTicks 留 0：心跳是"最近一次 Phase 迁移"的时刻，构造不是迁移（spec §4.4 #25）。
        _status = new AgentStatus { SessionKey = sessionKey };
    }

    /// <summary>当前消息快照。<b>只读引用</b>：下一次 <see cref="AppendMessage"/> / <see cref="PublishMessages"/> 换的是字段，不是这份内容。</summary>
    internal IReadOnlyList<Message> Messages => Volatile.Read(ref _messages);

    /// <summary>流式半成品；null = 没在流式。</summary>
    internal Message? Partial => Volatile.Read(ref _partial);

    /// <summary>不可变状态快照。只在离散变化点换引用，getter 只是读——UI 每帧调它。</summary>
    internal AgentStatus Status => Volatile.Read(ref _status);

    /// <summary>本会话累计用量（<see cref="AddUsage"/> 逐次累加，<b>不消费、不清零</b>）。</summary>
    /// <remarks>逐 run 的用量由 <c>AgentLoop</c> 自己记（<c>RunResult.Usage</c> 是"这次 run"的口径）；这里存的是会话总账。</remarks>
    internal Usage Usage => Volatile.Read(ref _usage);

    /// <summary>阶段迁移：换快照 + 发 <c>PhaseChanged</c>。<b>值没变就是空操作</b>——不发事件、不换引用。</summary>
    /// <remarks>
    /// <para><b>先换引用再发事件</b>：订阅者在回调里读 <see cref="Status"/> 时看见的必须是迁移后的阶段，
    /// 否则 UI 会在"事件到了但状态还是旧的"之间闪一帧。</para>
    /// <para><b>比较与写入在锁内、发布在锁外</b>：同值早退的比较也必须在锁内（主线程入队会并发写 <c>Status</c>，
    /// 锁外比较再写回仍可能丢更新）；<c>PhaseChanged</c> 放到锁外发——订阅者回调不持锁（回调里再碰本类不会死锁），
    /// 且回调里读 <see cref="Status"/> 看见的已是迁移后的阶段（"先换引用再发事件"不变）。</para>
    /// <para><b>心跳跟着迁移走</b>（spec §4.4 #25）：<c>LastHeartbeatTicks</c> 记的就是"最近一次阶段变化"的时刻，
    /// 判定逻辑（多久算没心跳）归 P5.8，这里只负责写。</para>
    /// </remarks>
    internal void SetPhase(AgentPhase phase)
    {
        AgentPhase from;
        lock (_gate)
        {
            var current = Volatile.Read(ref _status);
            if (current.Phase == phase) return;      // 同值：spec §4.4 只认真实迁移（锁内比较）

            from = current.Phase;
            Volatile.Write(ref _status, current with
            {
                Phase = phase,
                LastHeartbeatTicks = Stopwatch.GetTimestamp(),
            });
        }

        // 锁外发：不持锁回调订阅者；此时 Status 已是迁移后的快照。
        _events.Publish(
            AgentSessionEventKind.PhaseChanged,
            new PhaseChangedPayload { From = from, To = phase });
    }

    /// <summary>换存档世代（<c>Status.WorldGeneration</c>；P5.9 spec §4.5 / D-288 的 P5.9 侧）：锁内同值早退，不碰心跳、不发事件。</summary>
    /// <remarks>
    /// <para><b>与 <see cref="SetPhase"/> 分开</b>：世代变化不是阶段迁移——不写 <c>LastHeartbeatTicks</c>，
    /// 也不发 <c>PhaseChanged</c>；读 <see cref="Status"/> 的下一次快照自然看见新值（<c>19</c> §四：离散点换引用）。</para>
    /// <para><b>写点</b>：<c>AgentSessionFactory.BuildAsync</c> 建 <see cref="SessionState"/> 后读一次宿主源，
    /// <c>AgentLoop.RunCoreAsync</c> 每次 run 起点再读一次——源是宿主可选的 <c>IWorldGenerationSource</c>；不实现的宿主写 0。</para>
    /// </remarks>
    internal void SetWorldGeneration(long generation)
    {
        lock (_gate)
        {
            var current = Volatile.Read(ref _status);
            if (current.WorldGeneration == generation) return;      // 同值：不换引用（<c>19</c> §四）

            Volatile.Write(ref _status, current with { WorldGeneration = generation });
        }
    }

    /// <summary>置看门狗放弃态（P5.9 spec §4.6）：锁内同值早退；<b>只存私有标志，不改 <see cref="Status"/></b>。</summary>
    /// <param name="abandoned"><c>true</c> = 看门狗已放弃自动恢复；<c>false</c> = 清除（成功的 <c>Completed</c> run）。</param>
    /// <remarks>
    /// <para><b>不进 <see cref="AgentStatus"/></b>：33 个字段是冻结形状（spec §4.6）；放弃态只作为
    /// <see cref="Supervisor"/> 的判定输入暴露为 <c>Faulted / RepeatedFailure</c> + 专门 <c>Detail</c>。</para>
    /// <para><b>写点</b>：<c>AgentLoop.WatchdogTick</c> 的 <c>GiveUp</c> 分支置位；<c>RunCoreAsync</c> 的 <c>Completed</c> 分支清除。</para>
    /// </remarks>
    internal void SetWatchdogAbandoned(bool abandoned)
    {
        lock (_gate)
        {
            if (_watchdogAbandoned == abandoned) return;
            _watchdogAbandoned = abandoned;
        }
    }

    /// <summary>看门狗是否已放弃自动恢复（P5.9 spec §4.6）：锁内读私有标志；不属 <see cref="Status"/>。</summary>
    internal bool IsWatchdogAbandoned
    {
        get
        {
            lock (_gate) return _watchdogAbandoned;
        }
    }

    /// <summary>整份替换消息列表（run 开始投影完 / 压缩后重投影）。</summary>
    /// <remarks>
    /// <para><b>接管引用，不复制</b>：调用方是 <c>Projector</c>，每次都给一份新数组；
    /// 再拷一层只是把每次投影的分配翻倍。<b>代价</b>：交出后不得再改那个列表——COW 的前提是"交出来的不再被写"。</para>
    /// <para><b>不动 <see cref="Partial"/></b>：两者是不同生命周期（半成品随时被下一帧换掉，定稿列表按 run 换）。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="messages"/> 为 <c>null</c>。</exception>
    internal void PublishMessages(IReadOnlyList<Message> messages)
    {
        if (messages is null) throw new ArgumentNullException(nameof(messages));
        lock (_gate)
        {
            Volatile.Write(ref _messages, messages);
        }
    }

    /// <summary>COW 追加一条定稿消息：建新数组 + 拷旧内容 + 换引用，<b>旧数组不动</b>。</summary>
    /// <remarks>
    /// 每次追加 O(n) 拷贝。接受的三个理由：① 一次 run 里定稿消息是十几条量级；
    /// ② 换成可变列表就等于让读侧看见"正在长"的集合，UI 遍历时会抛；
    /// ③ 这是 <c>19</c> §六 定的形状（COW 快照），不是本层的即兴选择。
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> 为 <c>null</c>。</exception>
    internal void AppendMessage(Message message)
    {
        if (message is null) throw new ArgumentNullException(nameof(message));

        lock (_gate)
        {
            var current = Volatile.Read(ref _messages);
            var next = new Message[current.Count + 1];
            for (var i = 0; i < current.Count; i++) next[i] = current[i];
            next[current.Count] = message;

            Volatile.Write(ref _messages, next);
        }
    }

    /// <summary>换掉流式半成品；null = 流式结束（定稿走 <see cref="AppendMessage"/>）。</summary>
    internal void SetPartial(Message? partial)
    {
        lock (_gate)
        {
            Volatile.Write(ref _partial, partial);
        }
    }

    /// <summary>换模型三件套（spec §4.4 #12 / #13 / #21）；<c>ContextWindow</c> 变了，<c>ContextPercent</c> 跟着重算。</summary>
    /// <remarks>
    /// <para>P5.4 不做解析与 clamp：传进来的就是当前生效的（解析归 P5.5）。</para>
    /// <para><b>为什么这里要重算百分比</b>：<c>ContextPercent</c> 是「当前 token 数 ÷ 窗口」。
    /// 换模型不清理上一轮量到的 <c>ContextTokens</c>（分子不变），但分母变了——不重算的话百分比会停在旧窗口的值上。
    /// 分子为 null 或新窗口为 0 → 百分比 null。</para>
    /// </remarks>
    internal void SetModel(string modelName, string providerName, int contextWindow)
    {
        lock (_gate)
        {
            var current = Volatile.Read(ref _status);
            Volatile.Write(ref _status, current with
            {
                ModelName = modelName,
                ProviderName = providerName,
                ContextWindow = contextWindow,
                ContextPercent = current.ContextTokens is int t && contextWindow > 0
                    ? (int)((long)t * 100 / contextWindow)
                    : (int?)null,
            });
        }
    }

    /// <summary>换"当前上下文 token 数"并同步派生 <c>ContextPercent</c>（spec §4.4；P5.6 上下文与压缩）。</summary>
    /// <remarks>
    /// <para><b>百分比由本类算</b>：分子是刚量到的 <paramref name="tokens"/>，分母是快照里的 <c>ContextWindow</c>；
    /// 窗口为 0（还没设过模型）或 <paramref name="tokens"/> 为 null（未知）→ <c>ContextPercent</c> 也是 null。
    /// 用 <c>long</c> 乘避免大窗口下 <c>int</c> 溢出。</para>
    /// <para><b>同值早退</b>：token 数与算出来的百分比都没变就不换引用（<c>19</c> §四：只在离散变化点换引用）。</para>
    /// </remarks>
    internal void SetContextTokens(int? tokens)
    {
        lock (_gate)
        {
            var current = Volatile.Read(ref _status);
            var percent = tokens is int t && current.ContextWindow > 0
                ? (int)((long)t * 100 / current.ContextWindow)
                : (int?)null;
            if (current.ContextTokens == tokens && current.ContextPercent == percent) return;

            Volatile.Write(ref _status, current with
            {
                ContextTokens = tokens,
                ContextPercent = percent,
            });
        }
    }

    /// <summary>换自动压缩开关（spec §4.4；P5.6 上下文与压缩）。</summary>
    /// <remarks>同值早退不换引用（<c>19</c> §四）。</remarks>
    internal void SetAutoCompactionEnabled(bool enabled)
    {
        lock (_gate)
        {
            var current = Volatile.Read(ref _status);
            if (current.AutoCompactionEnabled == enabled) return;

            Volatile.Write(ref _status, current with { AutoCompactionEnabled = enabled });
        }
    }

    /// <summary>换"是否正在压缩"旁路标志（spec §4.4；P5.6 上下文与压缩）。</summary>
    /// <remarks>
    /// <para><b>旁路</b>：可与任何 <c>Phase</c> 并存，不迁阶段；但 <c>IsIdle</c> 派生读它——
    /// 压缩期间不算空闲（<c>WaitForIdleAsync</c> 等的就是它落回 false）。</para>
    /// <para>同值早退不换引用（<c>19</c> §四）。</para>
    /// </remarks>
    internal void SetIsCompacting(bool compacting)
    {
        lock (_gate)
        {
            var current = Volatile.Read(ref _status);
            if (current.IsCompacting == compacting) return;

            Volatile.Write(ref _status, current with { IsCompacting = compacting });
        }
    }

    /// <summary>换"资源加载失败的条数"（spec §4.4；P5.6 上下文与压缩）。</summary>
    /// <remarks>同值早退不换引用（<c>19</c> §四）。</remarks>
    internal void SetResourceErrorCount(int count)
    {
        lock (_gate)
        {
            var current = Volatile.Read(ref _status);
            if (current.ResourceErrorCount == count) return;

            Volatile.Write(ref _status, current with { ResourceErrorCount = count });
        }
    }

    /// <summary>换"未决的 Accumulative 写数"（<c>Status.PendingWriteCount</c>；P5.8 写保护，spec §4.2.1）。</summary>
    /// <remarks>同值早退不换引用（<c>19</c> §四）。不进 <c>IsIdle</c>（只有未裁决隔离让它为 false，<c>23</c> §七）。</remarks>
    internal void SetPendingWriteCount(int count)
    {
        lock (_gate)
        {
            var current = Volatile.Read(ref _status);
            if (current.PendingWriteCount == count) return;

            Volatile.Write(ref _status, current with { PendingWriteCount = count });
        }
    }

    /// <summary>换"未裁决的隔离数"（<c>Status.UnresolvedQuarantineCount</c>；P5.8 写保护，spec §4.2.1）。</summary>
    /// <remarks>同值早退不换引用（<c>19</c> §四）。<c>IsIdle</c> 派生读 <c>HasUnresolvedQuarantine</c>，故 &gt; 0 时不算空闲。</remarks>
    internal void SetUnresolvedQuarantineCount(int count)
    {
        lock (_gate)
        {
            var current = Volatile.Read(ref _status);
            if (current.UnresolvedQuarantineCount == count) return;

            Volatile.Write(ref _status, current with { UnresolvedQuarantineCount = count });
        }
    }

    /// <summary>换自动重试开关（<c>Status.AutoRetryEnabled</c>；P5.8 自动重试，spec §4.4.1 / §7.2-28）。</summary>
    /// <remarks>同值早退不换引用（<c>19</c> §四）。写：<see cref="AgentLoop"/> 的 ctor / <c>SetAutoRetryEnabled</c>。</remarks>
    internal void SetAutoRetryEnabled(bool enabled)
    {
        lock (_gate)
        {
            var current = Volatile.Read(ref _status);
            if (current.AutoRetryEnabled == enabled) return;

            Volatile.Write(ref _status, current with { AutoRetryEnabled = enabled });
        }
    }

    /// <summary>换重试三件套：是否在重试、第几次、下次重试时刻（<c>Status.IsRetrying</c> / <c>RetryAttempt</c> / <c>NextRetryAtTicks</c>；spec §4.4.3）。</summary>
    /// <param name="isRetrying">是否在重试（覆盖排定 → 退避 → 重试请求在飞 → 终态前一瞬）。</param>
    /// <param name="attempt">第几次重试（0 = 不在重试）。</param>
    /// <param name="nextRetryAtTicks">退避中的下次重试时刻（Stopwatch 刻度）；非退避期 <c>null</c>。</param>
    /// <remarks>
    /// <para><b>三个值一起换、同值早退</b>（<c>19</c> §四）：分区段换引用会让读侧看到「IsRetrying=true 但 RetryAttempt 还是 0」。</para>
    /// <para><see cref="AgentStatus.IsIdle"/> 派生读 <c>IsRetrying</c>——重试期间不算空闲。</para>
    /// </remarks>
    internal void SetRetryState(bool isRetrying, int attempt, long? nextRetryAtTicks)
    {
        lock (_gate)
        {
            var current = Volatile.Read(ref _status);
            if (current.IsRetrying == isRetrying
                && current.RetryAttempt == attempt
                && current.NextRetryAtTicks == nextRetryAtTicks)
            {
                return;
            }

            Volatile.Write(ref _status, current with
            {
                IsRetrying = isRetrying,
                RetryAttempt = attempt,
                NextRetryAtTicks = nextRetryAtTicks,
            });
        }
    }

    /// <summary>换"连续失败次数"（<c>Status.ConsecutiveFailures</c>；P5.8 spec §4.4.4）：Failed +1、Completed 归 0、Aborted 不变。</summary>
    /// <remarks>同值早退不换引用（<c>19</c> §四）。</remarks>
    internal void SetConsecutiveFailures(int count)
    {
        lock (_gate)
        {
            var current = Volatile.Read(ref _status);
            if (current.ConsecutiveFailures == count) return;

            Volatile.Write(ref _status, current with { ConsecutiveFailures = count });
        }
    }

    /// <summary>换缓存预热状态（<c>Status.CacheWarming</c>；P5.8 预热，spec §4.4 / §4.5）。</summary>
    /// <remarks>
    /// <para><c>null</c> = Off / 未启用（默认；从未启用过）；非 null 是 <see cref="CacheWarmingStatus"/> 快照。</para>
    /// <para>同值早退不换引用（<c>19</c> §四）：<see cref="Equals(object?, object?)"/> 走 record 的结构相等——
    /// 七个字段全是值 / 字符串 / 嵌套 record。</para>
    /// </remarks>
    internal void SetCacheWarmingStatus(CacheWarmingStatus? status)
    {
        lock (_gate)
        {
            var current = Volatile.Read(ref _status);
            if (Equals(current.CacheWarming, status)) return;

            Volatile.Write(ref _status, current with { CacheWarming = status });
        }
    }

    /// <summary>写一次心跳：<c>LastHeartbeatTicks = Stopwatch.GetTimestamp()</c>（spec §4.4 #25 / §4.8.1）。</summary>
    /// <remarks>
    /// <para><b>与 <see cref="SetPhase"/> 的分工</b>：阶段迁移顺带写心跳（已有）；长工具 / 流式 / 退避期间没有阶段迁移，
    /// 由心跳泵与退避分段 sleep 调本方法刷新。</para>
    /// <para>时间在走，同值早退不成立，直接换引用（<c>19</c> §四：离散点写）。</para>
    /// </remarks>
    internal void Beat()
    {
        lock (_gate)
        {
            var current = Volatile.Read(ref _status);
            Volatile.Write(ref _status, current with { LastHeartbeatTicks = Stopwatch.GetTimestamp() });
        }
    }

    /// <summary>换思考档位（spec §4.4 #14）。</summary>
    internal void SetThinkingLevel(ThinkingLevel level)
    {
        lock (_gate)
        {
            var current = Volatile.Read(ref _status);
            Volatile.Write(ref _status, current with { ThinkingLevel = level });
        }
    }

    /// <summary>换队列快照：排空策略 + 积压条数（spec §4.4 #15 / #29）。</summary>
    /// <remarks>
    /// <para><c>AgentLoop</c> 在每次入队 / 出队 / 清空的<b>离散点</b>上各调一次，
    /// 让 <see cref="Status"/> 保持新鲜而不用每帧重算（<c>19</c> §四）。<paramref name="pendingCount"/> 由调用方报，
    /// 本类不持有队列（spec §4.4 分工：排队归 <c>TriggerQueue</c>）。</para>
    /// <para><b>可来自主线程</b>（入队后的离散点刷新，<c>AgentLoop.Enqueue</c>）——与 loop 线程的其它 setter 靠 <see cref="_gate"/> 串行化。</para>
    /// <para><b>P5.8 起 <c>PendingMessageCount</c> 是合成值</b>（spec §4.6 / §7.2-16）：<paramref name="pendingCount"/> 是队列积压，
    /// 再加当前 <see cref="AgentStatus.PendingInjectedCount"/>（忙时注入的排队数）。同值早退不换引用。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="policy"/> 为 <c>null</c>。</exception>
    internal void SetQueueState(QueuePolicy policy, int pendingCount)
    {
        if (policy is null) throw new ArgumentNullException(nameof(policy));

        lock (_gate)
        {
            _queuePending = pendingCount;
            var current = Volatile.Read(ref _status);
            var pendingMessageCount = pendingCount + current.PendingInjectedCount;
            if (ReferenceEquals(current.QueuePolicy, policy) && current.PendingMessageCount == pendingMessageCount) return;

            Volatile.Write(ref _status, current with
            {
                QueuePolicy = policy,
                PendingMessageCount = pendingMessageCount,
            });
        }
    }

    /// <summary>换"忙时注入排队条数"（<c>Status.PendingInjectedCount</c>；P5.8 Task 7，spec §4.6 / §7.2-16）。</summary>
    /// <remarks>
    /// <para><c>PendingMessageCount</c> 重算为「队列积压（<see cref="_queuePending"/>）+ <paramref name="count"/>」——
    /// <c>IsIdle</c> 派生读它，所以排队期间不算空闲。</para>
    /// <para>同值早退不换引用（<c>19</c> §四：只在离散变化点换引用）。</para>
    /// </remarks>
    internal void SetPendingInjectedCount(int count)
    {
        lock (_gate)
        {
            var current = Volatile.Read(ref _status);
            if (current.PendingInjectedCount == count) return;

            Volatile.Write(ref _status, current with
            {
                PendingInjectedCount = count,
                PendingMessageCount = _queuePending + count,
            });
        }
    }

    /// <summary>换"因队列满而丢弃的事件数"（spec §4.4 #27，P5.3 门票；单调只增，取 <c>EventQueue.DroppedCount</c>）。</summary>
    internal void SetDroppedEventCount(int dropped)
    {
        lock (_gate)
        {
            var current = Volatile.Read(ref _status);
            Volatile.Write(ref _status, current with { DroppedEventCount = dropped });
        }
    }

    /// <summary>一轮模型请求开始：<c>TurnIndex + 1</c>（spec §4.4 #4）。</summary>
    internal void BeginTurn()
    {
        lock (_gate)
        {
            var current = Volatile.Read(ref _status);
            Volatile.Write(ref _status, current with { TurnIndex = current.TurnIndex + 1 });
        }
    }

    /// <summary>一次 run 开始：<c>TurnIndex</c> 归零——它是「本轮 run 内」的计数，不是会话累计（spec §4.4 #4）。</summary>
    /// <remarks>
    /// <para><b>调用时机</b>：<c>AgentLoop.RunAsync</c> 的 ⑤——<b>投影之后、发 <c>RunStarted</c> 之前</b>（Task 5 接线）。
    /// 投影之后：投影本身不是一轮模型请求，不该占掉 1；<c>RunStarted</c> 之前：订阅者在回调里读到的
    /// <c>Status.TurnIndex</c> 必须是新 run 的 0，而不是上一个 run 的尾巴。</para>
    /// <para><b>已经是 0 时早退</b>：<see cref="Status"/> 只在新值真的不同时换引用（<c>19</c> §四）。</para>
    /// </remarks>
    internal void ResetTurns()
    {
        lock (_gate)
        {
            var current = Volatile.Read(ref _status);
            if (current.TurnIndex == 0) return;

            Volatile.Write(ref _status, current with { TurnIndex = 0 });
        }
    }

    /// <summary>累加一次模型响应的用量（spec §4.4 #17 的邻居：只累加，不读回、不清零）。</summary>
    /// <remarks>
    /// <para><b><c>int?</c> 的两个字段按"没报 = 0"累加</b>（<c>CacheWrite1h</c> / <c>Reasoning</c>）：种子是 null，
    /// 若写成"两侧都非空才相加"，第一次累加就会把 null + 5 判成 null，这两个字段将<b>永远是 null</b>。
    /// 现在：null + 5 = 5、5 + null = 5、null + null 仍是 null（两侧都没报 = 仍然未知）。</para>
    /// <para><b><c>Cost.TotalFromProvider</c></b> 取"有一侧报了就用它，两侧都报了就取与"——
    /// 只要有一次是目录估价，总账就不该宣称"provider 计费"。</para>
    /// <para><b>为什么不发事件</b>：用量是 delta 频率的东西，<see cref="Status"/> 不装它（spec §4.4 的 32 行里没有），
    /// UI 要的是 <c>TurnEnded</c> 载荷里的逐轮用量。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="usage"/> 为 <c>null</c>。</exception>
    internal void AddUsage(Usage usage)
    {
        if (usage is null) throw new ArgumentNullException(nameof(usage));

        lock (_gate)
        {
            var current = Volatile.Read(ref _usage);
            Volatile.Write(ref _usage, Sum(current, usage));
        }
    }

    /// <summary>记最近一次错误（spec §4.4 #7）。<b>null / 空串都不覆盖已有值</b>。</summary>
    /// <remarks>
    /// <para>"空串不覆盖"不是洁癖：run 收尾时失败路径与正常路径都会走到这里（正常路径传 null 表示"这次没失败"），
    /// 若 null 能清空，UI 上那条还没被看见的错误就会在下一次成功 run 开始时无声消失。</para>
    /// <para>同样的文本再设一次也不换引用：<see cref="Status"/> 的换引用点只认"值真的变了"。</para>
    /// </remarks>
    internal void SetError(string? error)
    {
        if (string.IsNullOrEmpty(error)) return;

        lock (_gate)
        {
            var current = Volatile.Read(ref _status);
            if (string.Equals(current.LastError, error, StringComparison.Ordinal)) return;

            Volatile.Write(ref _status, current with { LastError = error });
        }
    }

    /// <summary>记"最近一次实际跑过的模型"（spec §4.4 #17："配置 A 实际跑 B"）。</summary>
    internal void SetLastUsedModel(string? modelId)
    {
        lock (_gate)
        {
            var current = Volatile.Read(ref _status);
            if (string.Equals(current.LastUsedModel, modelId, StringComparison.Ordinal)) return;

            Volatile.Write(ref _status, current with { LastUsedModel = modelId });
        }
    }

    /// <summary>换限定的模型集合（spec §4.4；引用不复制）。</summary>
    /// <remarks>
    /// <para><b>接管引用，不复制</b>：与 <see cref="PublishMessages"/> 同一条代价——交出后不得再改那个列表
    /// （COW 的前提是"交出来的不再被写"）。</para>
    /// <para><b>不发事件</b>：UI 每次读 <see cref="Status"/> 拿到的就是新快照；模型范围没有对应的会话事件。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="scope"/> 为 <c>null</c>。</exception>
    internal void SetModelScope(IReadOnlyList<ModelRef> scope)
    {
        if (scope is null) throw new ArgumentNullException(nameof(scope));

        lock (_gate)
        {
            var current = Volatile.Read(ref _status);
            Volatile.Write(ref _status, current with { ModelScope = scope });
        }
    }

    /// <summary>换当前可用工具名（spec §4.4；字符串副本，引用不复制）。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="names"/> 为 <c>null</c>。</exception>
    internal void SetActiveToolNames(IReadOnlyList<string> names)
    {
        if (names is null) throw new ArgumentNullException(nameof(names));

        lock (_gate)
        {
            var current = Volatile.Read(ref _status);
            Volatile.Write(ref _status, current with { ActiveToolNames = names });
        }
    }

    /// <summary>换"正在跑的工具名"（spec §4.4）；<c>null</c> = 没有工具在跑（合法）。</summary>
    /// <remarks>同样的文本再设一次不换引用——与 <see cref="SetLastUsedModel"/> 同一条：<see cref="Status"/> 只认值真的变了。</remarks>
    internal void SetCurrentTool(string? tool)
    {
        lock (_gate)
        {
            var current = Volatile.Read(ref _status);
            if (string.Equals(current.CurrentTool, tool, StringComparison.Ordinal)) return;

            Volatile.Write(ref _status, current with { CurrentTool = tool });
        }
    }

    private static Usage Sum(Usage a, Usage b) => new Usage
    {
        Input = a.Input + b.Input,
        Output = a.Output + b.Output,
        CacheRead = a.CacheRead + b.CacheRead,
        CacheWrite = a.CacheWrite + b.CacheWrite,
        CacheWrite1h = SumOptional(a.CacheWrite1h, b.CacheWrite1h),
        Reasoning = SumOptional(a.Reasoning, b.Reasoning),
        TotalTokens = a.TotalTokens + b.TotalTokens,
        Cost = new UsageCost
        {
            Input = a.Cost.Input + b.Cost.Input,
            Output = a.Cost.Output + b.Cost.Output,
            CacheRead = a.Cost.CacheRead + b.Cost.CacheRead,
            CacheWrite = a.Cost.CacheWrite + b.Cost.CacheWrite,
            Total = a.Cost.Total + b.Cost.Total,
            TotalFromProvider = SumFlag(a.Cost.TotalFromProvider, b.Cost.TotalFromProvider),
        },
    };

    /// <summary>可选计数相加：null = 这一侧没报，按 0 算；两侧都没报才保持 null。</summary>
    private static int? SumOptional(int? a, int? b)
        => a.HasValue || b.HasValue ? (a ?? 0) + (b ?? 0) : null;

    /// <summary>可选布尔相加：有一侧报了就用它（未知不该覆盖已知），两侧都报了取与。</summary>
    private static bool? SumFlag(bool? a, bool? b)
        => a.HasValue && b.HasValue ? a.Value && b.Value : a ?? b;
}
