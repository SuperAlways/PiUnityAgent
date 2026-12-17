using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Facts;

// 索引不是存储（spec §4.4 末段 / §4.5）：它只判"对象成不成树"，一行 IO 都不碰。
// 输入是已经解析好的 SessionEntry 列表（store 的 ReadAllAsync 结果里要先剔掉 SessionHeader——那是文件行，不是 entry）；
// 输出是父链（Path）、尾部（Tail）、名字、分叉点。投影与对账不在这里。
//
// 五条不能改错的规则：
//  ① 孤立判定拿"文件里出现过的全部 id"，不拿 _byId（spec §4.5 / T23）：拿 _byId 会级联——
//     父被丢之后子条目的 parentId 也查不到，于是子条目一起被丢，"一行坏"放大成"半段丢"。
//     正确语义是：parentId 指向的 id 在文件里根本没出现过才算孤立；指向"出现过但自己也被丢了"的 id，子条目照常保留。
//  ② _leafId = 最后一条**被接受**的 entry（逐条覆盖，移植 pi BuildIndex:229）：文件顺序就是链顺序（D-282）。
//  ③ Path 走父链时按 EntryKind.SessionInfo 跳过，但 leaf 照样可能落在 session_info 上——两件事同时成立。
//     只做"跳过"不做"推进 leaf"，就是改名后重开历史全丢（D-282）。
//  ④ 毫秒不是 ticks：TimestampUtcTicks 的值是 Unix 毫秒（SessionEntry 上写着），换算只能 FromUnixTimeMilliseconds。
//  ⑤ 8 位 hex 的 id 用 RandomNumberGenerator 的**实例**方法 GetBytes + 手工 "x2" 拼（netstandard2.1 没有
//     静态 GetBytes(int)，也没有 Convert.ToHexString——后者是 .NET 5+）。

/// <summary>会话树的内存索引：父链、leaf、尾部、名字、分叉点（spec §4.5）。<b>不碰 IO</b>。</summary>
/// <remarks>
/// <para><b>只有一份输入</b>：构造时给的那份 entry 列表（一次全量扫的结果）。之后只有 <see cref="Append"/>、
/// <see cref="AppendFresh{T}"/>（改名那条路：盖章 + 进索引一次做完）与 <see cref="AppendFreshAt{T}"/>
/// （父显式给定，同样是盖章 + 进索引一次做完）会长大它——
/// 先更索引、后落盘是 <c>SessionFacts</c> 的顺序（spec §4.7），索引只管自己这一半。</para>
/// <para><b>不校验父链以外的任何东西</b>：id 重复、时间倒流、kind 未知的子类都不在本阶段的约定里
/// （文件是 append-only 的，id 由 <see cref="NewId"/> 随机发）。唯一被认真处理的是"父 id 不存在"——
/// 那是手改文件最常见的结果（<c>20</c> §1.4）。</para>
/// <para><b>线程</b>：P5.4 起写侧<b>不在同一个线程</b>——消息由 loop 在池线程写，改名来自主线程；
/// 读侧同样来自主线程（<c>GetRecentEntries</c> / <c>GetHistoryAsync</c> / <c>ExportJsonlAsync</c> 三条）。
/// 所以自持一把锁：每个实例成员整个方法体在锁里进出，<see cref="Path"/> / <see cref="Tail"/> /
/// <see cref="ForkPoints"/> 在锁内建好<b>新列表</b>才返回，调用方出了方法可以安全遍历。</para>
/// <para><b>一个成员一把锁 ≠ 一次事务</b>：<see cref="Stamp{T}"/> 与 <see cref="Append"/> 是<b>两次</b>加锁，
/// 两者之间没有原子性，别的写者可以整段插进来。<b>需要原子性的调用方用 <see cref="AppendFresh{T}"/> 或
/// <see cref="AppendFreshAt{T}"/></b>（"取父 → 发号 → 进索引 → 推进 leaf"一次做完）；
/// loop 的路径不能合并，它必须先 Stamp → 落盘 → Append。</para>
/// <para><b>为什么 Path 不缓存</b>：缓存要在 <see cref="Append"/> 与将来的 navigate（P5.4 改 leaf）里同步失效，
/// 两处漏一处就是"历史看起来没变"。父链一次走的成本是 O(深度)，而它的消费者（导出 / 分叉点）本来就是低频操作；
/// 每帧读的是 <see cref="Tail"/>，那一个不碰父链。</para>
/// </remarks>
internal sealed class EntryIndex
{
    /// <summary>ID 重抽的上限：撞 100 次还撞（16^8 的空间里）说明随机源坏了，退回 Guid 比死循环好。</summary>
    private const int MaxIdAttempts = 100;

    /// <summary>分叉点摘要的长度上限（<c>21</c> §4.2 的"带摘要不带正文"）。</summary>
    private const int MaxForkTextLength = 120;

    private readonly Dictionary<string, SessionEntry> _byId = new Dictionary<string, SessionEntry>(StringComparer.Ordinal);
    private readonly List<string> _order = new List<string>();
    private string? _leafId;
    private int _orphanCount;

    /// <summary>唯一的锁：写侧（loop 线程）与读侧（P5.4 起的主线程）都从它进出。</summary>
    /// <remarks>不用 <c>System.Threading.Lock</c>（.NET 9+）——Unity 的 netstandard2.1 上没有；
    /// 也不拆成读写锁：写是每轮对话几条、读是每帧几条，<c>lock</c> 的争用本来就可忽略，
    /// 而 <c>ReaderWriterLockSlim</c> 多出来的复杂度换不到东西。</remarks>
    private readonly object _gate = new object();

    /// <summary>从一份（<b>已剔掉 <see cref="SessionHeader"/></b> 的）entry 列表建索引。</summary>
    /// <param name="entries">文件顺序的 entry；空列表 = 空会话（合法，懒创建的第一步就走到这里）。</param>
    /// <exception cref="ArgumentNullException"><paramref name="entries"/> 为 <c>null</c>。</exception>
    internal EntryIndex(IReadOnlyList<SessionEntry> entries)
    {
        if (entries is null) throw new ArgumentNullException(nameof(entries));

        // 先收"文件里出现过的全部 id"：孤立判定必须拿它，不能拿 _byId（否则父被丢 → 子也被丢，见文件头 ①）。
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries) seenIds.Add(entry.Id);

        foreach (var entry in entries)
        {
            if (entry.ParentId is { } parentId && !seenIds.Contains(parentId))
            {
                // 只丢这一条：它的子条目的 parentId 指向的是"存在过但没进来"的 id，照常保留（T23）。
                _orphanCount++;
                continue;
            }

            _byId[entry.Id] = entry;
            _order.Add(entry.Id);
            _leafId = entry.Id;   // 逐条覆盖 → 最后一条被接受的 entry（②）
        }
    }

    /// <summary>当前的 leaf（投影起点 / 导出终点）；空会话为 <c>null</c>。</summary>
    /// <remarks>加载时是"最后一条被接受的 entry"；<see cref="Append"/> 之后是刚追加的那条。
    /// 它是<b>可写状态</b>而非常量——P5.4 的 navigate 会把它移到别处（spec §4.5 的 Cold 场景）。</remarks>
    internal string? LeafId
    {
        get { lock (_gate) return _leafId; }
    }

    /// <summary>把 leaf 移到 <paramref name="leafId"/>（navigate / 投影起点；只改内存，不写盘）。</summary>
    /// <param name="leafId">要指向的条目 id；<c>null</c> = 清空 leaf。</param>
    /// <remarks>
    /// <para><b>非空但不在索引里要抛</b>：把 leaf 指向一个不存在的 id 会让 <see cref="Path"/> 变成空链，
    /// 而调用方会以为"导航成功"，UI 上就是历史突然全没了。越界在入口处炸掉比静默清空好。</para>
    /// <para>本来就是同一个 leaf 时照常写回（幂等，不改别的字段）。</para>
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="leafId"/> 非空且不在索引里。</exception>
    internal void SetLeaf(string? leafId)
    {
        lock (_gate)
        {
            if (leafId is not null && !_byId.ContainsKey(leafId))
                throw new ArgumentException("leaf 不在索引里：" + leafId, nameof(leafId));

            _leafId = leafId;
        }
    }

    /// <summary>root→leaf 的父链，<b>跳过 <see cref="EntryKind.SessionInfo"/></b>。</summary>
    /// <remarks>
    /// <para><b>断链就停</b>：父 id 不在 <see cref="_byId"/> 里（被当孤立丢掉的那条）时，这一条之前的祖先都走不到，
    /// 但断点之后的条目仍在索引里、<see cref="Tail"/> 看得见它们（T23 的另一半）。</para>
    /// <para><b>防环</b>：手改出来的 <c>a.parent=b / b.parent=a</c> 会让朴素走法死循环；访问过的 id 记在
    /// <see cref="HashSet{T}"/> 里，重复即停。<b>这不是在"修复"坏数据</b>——只是让读侧不挂死，
    /// 返回值仍是"从 leaf 往上能走到的那一段"。</para>
    /// <para><b>返回的是快照</b>：整条父链在锁内走完、装进新列表才返回，调用方遍历时不会再撞上并发写。</para>
    /// </remarks>
    internal IReadOnlyList<SessionEntry> Path
    {
        get { lock (_gate) return BuildPathLocked(_leafId); }
    }

    /// <summary>任意节点 root→其自身的父链（跳过 <see cref="EntryKind.SessionInfo"/>），不挪 leaf。</summary>
    /// <param name="leafId">链尾的条目 id；<c>null</c> 或不在索引里 → 空。</param>
    /// <remarks>
    /// <para>与 <see cref="Path"/> 同一套走法（<see cref="BuildPathLocked"/>），区别只在起点：
    /// <see cref="Path"/> 从当前 leaf 走，本方法从调用方给的节点走（分叉预览 / 对账要看非 leaf 的那一段）。</para>
    /// <para><b>不存在的 id 给空而不是抛</b>：这是只读查询，未知 id 与空 leaf 同义；写侧的 <see cref="SetLeaf"/>
    /// 才需要抛（见那里）。</para>
    /// </remarks>
    internal IReadOnlyList<SessionEntry> PathTo(string? leafId)
    {
        lock (_gate)
        {
            if (leafId is null || !_byId.ContainsKey(leafId)) return Array.Empty<SessionEntry>();

            return BuildPathLocked(leafId);
        }
    }

    /// <summary><see cref="Path"/> / <see cref="PathTo"/> 的实现本体，<b>调用方必须已持有 <see cref="_gate"/></b>。</summary>
    /// <remarks>单拆一个私有方法是为了让 <see cref="ForkPoints"/> 在同一把锁里复用，不必重入锁。</remarks>
    private List<SessionEntry> BuildPathLocked(string? leafId)
    {
        if (leafId is null) return new List<SessionEntry>();

        var chain = new List<SessionEntry>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var id = leafId;

        while (id is not null && visited.Add(id) && _byId.TryGetValue(id, out var entry))
        {
            if (KindOf(entry) != EntryKind.SessionInfo) chain.Add(entry);   // ③ 跳过，但仍沿它的 ParentId 继续往上
            id = entry.ParentId;
        }

        chain.Reverse();
        return chain;
    }

    /// <summary>两个节点的最近公共祖先 id；任一方为空 / 不在索引 / 两条链不相交 → <c>null</c>。</summary>
    /// <param name="a">第一条的 id（含自身一起找）。</param>
    /// <param name="b">第二条的 id（含自身一起找）。</param>
    /// <remarks>
    /// <para><b>同一个 id</b> 直接返回它自己。否则把 <paramref name="a"/> 向上能走到的全部节点（含自身）放进
    /// <see cref="HashSet{T}"/>，再从 <paramref name="b"/> 沿 <see cref="SessionEntry.ParentId"/> 上溯，第一个命中的就是最近公共祖先。</para>
    /// <para><b>断链与防环</b>：父 id 不在索引里（被丢的孤立条目）或 ParentId 为 null 就停——走到这只是"这一侧没有更多祖先"，
    /// 不是错误；<c>visited</c> 拦住手改出来的环（与 <see cref="Path"/> 同一条防护，不修复坏数据）。</para>
    /// </remarks>
    internal string? FindCommonAncestor(string? a, string? b)
    {
        if (a is null || b is null) return null;

        lock (_gate)
        {
            if (!_byId.ContainsKey(a) || !_byId.ContainsKey(b)) return null;
            if (string.Equals(a, b, StringComparison.Ordinal)) return a;

            var ancestors = new HashSet<string>(StringComparer.Ordinal);
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var id = a;
            while (id is not null && visited.Add(id) && _byId.TryGetValue(id, out var entry))
            {
                ancestors.Add(id);
                id = entry.ParentId;
            }

            visited.Clear();
            id = b;
            while (id is not null && visited.Add(id) && _byId.TryGetValue(id, out var entry))
            {
                if (ancestors.Contains(id)) return id;
                id = entry.ParentId;
            }

            return null;
        }
    }

    /// <summary>构造时被判定为孤立的条目数（父 id 在文件里根本不存在）；<see cref="Append"/> 不改它。</summary>
    internal int OrphanCount
    {
        get { lock (_gate) return _orphanCount; }
    }

    /// <summary>按 id 取条目；被丢掉的（孤立的）条目取不到，未知 id 与 <c>null</c> 都返回 <c>null</c>。</summary>
    /// <param name="id">条目 id。<c>null</c> 是 <see cref="SessionEntry.ParentId"/> 的常态（根），所以不抛，直接返回 <c>null</c>。</param>
    internal SessionEntry? Get(string id)
    {
        if (id is null) return null;

        lock (_gate) return _byId.TryGetValue(id, out var entry) ? entry : null;
    }

    /// <summary>文件顺序里最后一条 <see cref="SessionInfoEntry"/> 的 <see cref="SessionInfoEntry.Name"/>；没有这类条目 → <c>null</c>。</summary>
    /// <remarks>末条的 <c>Name</c> 是 <c>null</c> 时返回 <c>null</c>——那是"清空名字"（<c>19</c> 的 <c>SetSessionName(null)</c>），
    /// <b>不是</b>"没改过名"，所以不许回退到上一条名字。</remarks>
    internal string? LatestSessionName
    {
        get
        {
            lock (_gate)
            {
                for (var i = _order.Count - 1; i >= 0; i--)
                {
                    if (_byId[_order[i]] is SessionInfoEntry info) return info.Name;
                }

                return null;
            }
        }
    }

    /// <summary>最近 <paramref name="max"/> 条，<b>按文件顺序</b>（旧→新）给；<paramref name="kinds"/> 为 <c>null</c> 时除 <see cref="EntryKind.Custom"/> 外全部。</summary>
    /// <param name="max">最多几条；<c>&lt;= 0</c> → 空（<c>GetRecentEntries</c> 的口径，spec §4.6）。</param>
    /// <param name="kinds">要哪几类；<b><c>null</c> 不等于"不过滤"</b>（<c>19</c> v5.32 收口 / <c>20</c> §4.6.7）。</param>
    /// <remarks>
    /// <para><b>倒着扫、正着给</b>：从 <see cref="_order"/> 末尾倒取（成本 O(max + 过滤掉的条数)），结果再反转成文件顺序——
    /// UI 的"最近 N 条"是往下追加渲染的，给倒序就得让每个消费者自己 reverse 一次。</para>
    /// <para>孤立的条目不在 <see cref="_order"/> 里，所以不会出现；<b>孤立的子条目</b>在，会出现（T23）。</para>
    /// </remarks>
    internal IReadOnlyList<SessionEntry> Tail(int max, IReadOnlyCollection<EntryKind>? kinds)
    {
        if (max <= 0) return Array.Empty<SessionEntry>();

        lock (_gate)
        {
            var picked = new List<SessionEntry>(max < _order.Count ? max : _order.Count);
            for (var i = _order.Count - 1; i >= 0 && picked.Count < max; i--)
            {
                var entry = _byId[_order[i]];
                if (!Wanted(KindOf(entry), kinds)) continue;

                picked.Add(entry);
            }

            picked.Reverse();
            return picked;
        }
    }

    /// <summary><see cref="Path"/> 上的分叉点，root→leaf 顺序（spec §4.5 的表）。</summary>
    /// <remarks>
    /// <para><b>取谁</b>：<see cref="MessageEntry"/> 且 <see cref="MessageEntry.Message"/> 是 <see cref="UserMessage"/>。
    /// 判别用类型模式、不比 <c>Role</c> 字符串：<c>Role</c> 是各派生类型自己返回的常量，字符串比较拿到的是"又一处真相"
    /// 且编译器不会因为新增一种 <c>Message</c> 就提醒你。</para>
    /// <para><b>DiscardedCount</b>：该条之后 Path 上的"对话条目"数（<c>MessageEntry</c> 且 user / assistant）。
    /// 只数对话是给确认弹窗写文案用的（"将丢弃 12 条对话"）：把改名、用量统计也算进去，玩家看到的数对不上他理解的"条"。
    /// 实现上先数 Path 上的对话总数，再一遍走过累加，避免 O(n²)。</para>
    /// <para><b>TurnIndex</b>：该 user 消息在 Path 上是第几条 user 消息（0 起）。<b>不是</b>
    /// <c>AgentStatus.TurnIndex</c>——后者是轮次，而一轮可能没有 user message entry（<c>IAgentTrigger</c> 可以直接给文本）。</para>
    /// </remarks>
    internal IReadOnlyList<ForkPoint> ForkPoints()
    {
        lock (_gate)
        {
            var path = BuildPathLocked(_leafId);
            if (path.Count == 0) return Array.Empty<ForkPoint>();

            var conversations = 0;
            foreach (var entry in path) if (IsConversation(entry)) conversations++;

            var points = new List<ForkPoint>();
            var seenConversations = 0;
            var turnIndex = 0;

            foreach (var entry in path)
            {
                if (IsConversation(entry)) seenConversations++;

                if (entry is MessageEntry message && message.Message is UserMessage user)
                {
                    points.Add(new ForkPoint(
                        message.Id,
                        Truncate(EntrySerializer.ExtractText(user.Content), MaxForkTextLength),
                        DateTimeOffset.FromUnixTimeMilliseconds(message.TimestampUtcTicks),   // ④ 毫秒，不是 ticks
                        turnIndex++,
                        conversations - seenConversations));
                }
            }

            return points;
        }
    }

    /// <summary>追加一条（<b>已经 <see cref="Stamp{T}"/> 过</b>的）entry：进三个字段，并把 leaf 推到它身上。</summary>
    /// <param name="entry">要追加的条目。</param>
    /// <remarks>
    /// <para><b>不做孤立判定</b>：能走到这里的条目都是本会话自己刚生成的（父 = 当时的 leaf，必然在索引里）。
    /// 唯一能造出孤立的路径是读盘，那在构造函数里判过了。</para>
    /// <para><b>先索引、后落盘</b>（spec §4.7）：这一半只负责"立刻可见"（<c>SessionName</c> 马上变）；
    /// 落盘的失败与诊断归 <c>SessionFacts</c>，索引不回退。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> 为 <c>null</c>。</exception>
    internal void Append(SessionEntry entry)
    {
        if (entry is null) throw new ArgumentNullException(nameof(entry));

        lock (_gate) AppendLocked(entry);
    }

    /// <summary><see cref="Append"/> 的本体，<b>调用方必须已持有 <see cref="_gate"/></b>。</summary>
    /// <remarks>单拆一个私有方法是为了让 <see cref="AppendFresh{T}"/> 在同一把锁里复用，不必重入锁。</remarks>
    private void AppendLocked(SessionEntry entry)
    {
        _byId[entry.Id] = entry;
        _order.Add(entry.Id);
        _leafId = entry.Id;
    }

    /// <summary>填 <c>Id</c> / <c>ParentId</c> / <c>TimestampUtcTicks</c>——<b>唯一的构造入口</b>（spec §4.7）。</summary>
    /// <typeparam name="T">调用方手里那个具体 record 类型（返回它，省一次强转）。</typeparam>
    /// <param name="entry">还没填三个公共字段的条目。</param>
    /// <remarks>
    /// <para><b>为什么不 <c>Append</c> 时再填</b>：落盘要先序列化，序列化要 id / parentId / 时间齐了；而
    /// <c>SessionFacts</c> 的顺序是"先 <c>Stamp</c> → 进索引 → 写盘"。填晚一步就会写出没有 id 的行。</para>
    /// <para><b>不登记 id</b>：本方法只发号，<see cref="Append"/> 才写进 <see cref="_byId"/>。连续两次 <c>Stamp</c>
    /// 之间不互相避让——8 位 hex 的空间里这不算风险，且"发号"保持纯函数才好测。</para>
    /// <para><b><see cref="Stamp{T}"/> 与 <see cref="Append"/> 之间没有原子性</b>——那是两次独立加锁，
    /// 中间可以插进别的 append，于是"父指向当时的 leaf"与"leaf 推进到自己"可能被拆到别的条目两侧。
    /// <b>需要原子性的调用方用 <see cref="AppendFresh{T}"/></b>（改名那条路就是），
    /// loop 的路径不能合并：它必须先 Stamp → 落盘 → Append（spec §4.2 规则 ③）。</para>
    /// <para><b><c>with</c> 的返回类型</b>：<c>record</c> 的 <c>with</c> 是虚拟的，对 <c>SessionEntry</c> 表达式做 <c>with</c>
    /// 得到的是<b>运行时具体类型</b>的新实例，所以 <c>(T)</c> 强转安全（spec §4.7）。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> 为 <c>null</c>。</exception>
    internal T Stamp<T>(T entry) where T : SessionEntry
    {
        if (entry is null) throw new ArgumentNullException(nameof(entry));

        lock (_gate) return StampLocked(entry);
    }

    /// <summary><see cref="Stamp{T}"/> 的本体，<b>调用方必须已持有 <see cref="_gate"/></b>。</summary>
    /// <remarks>单拆一个私有方法是为了让 <see cref="AppendFresh{T}"/> 在同一把锁里复用，不必重入锁。</remarks>
    private T StampLocked<T>(T entry) where T : SessionEntry
    {
        // 前提：调用方已持有 _gate（"此刻的 leaf"与 _byId 的键集合都得在一次锁里读完——
        // 键集合是 _byId 的活视图，出了锁再遍历就是在裸奔）。
        return StampAtLocked(entry, _leafId);                                // 第一条为 null（那时还没有 leaf）
    }

    /// <summary>盖章的共同本体：父 id 由调用方给定（<c>null</c> = 根）；调用方必须持有 <see cref="_gate"/>。</summary>
    private T StampAtLocked<T>(T entry, string? parentId) where T : SessionEntry
    {
        SessionEntry source = entry;
        var stamped = source with
        {
            Id = NewId(_byId.Keys),
            ParentId = parentId,
            TimestampUtcTicks = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };

        return (T)stamped;
    }

    /// <summary>盖章 + 进索引，<b>同一把锁里做完</b>：<see cref="Stamp{T}"/> + <see cref="Append"/> 的原子版。</summary>
    /// <typeparam name="T">调用方手里那个具体 record 类型（返回它，省一次强转）。</typeparam>
    /// <param name="entry">还没填 <c>Id</c> / <c>ParentId</c> / <c>TimestampUtcTicks</c> 的条目。</param>
    /// <returns>盖过章、且已经在索引里的那一条。</returns>
    /// <remarks>
    /// <para><b>为什么必须有它</b>：<see cref="Stamp{T}"/> 与 <see cref="Append"/> 是两次独立加锁。
    /// P5.4 起改名在主线程、消息追加在 loop 的池线程，两次加锁之间可以整段插进一条消息：
    /// 改名把 <c>parentId</c> 定成 A，消息也定成 A 并先落进索引，改名再把 leaf 推到自己身上——
    /// 于是从 leaf 往回走的父链上<b>没有那条消息</b>，而它已经落盘，重载后还是同一条链（D-282 的并发版）。
    /// 本方法把"取 leaf → 发号 → 写三个字段"与"推进 leaf"压进一次 <c>lock</c>，中间不留缝。</para>
    /// <para><b>代价是不落盘</b>：本方法只管索引这一半。需要先把 id / parentId 写进文件的调用方
    /// （loop 的 <see cref="Append"/> 路径）仍用 <see cref="Stamp{T}"/> → 落盘 → <see cref="Append"/>。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> 为 <c>null</c>。</exception>
    internal T AppendFresh<T>(T entry) where T : SessionEntry
    {
        if (entry is null) throw new ArgumentNullException(nameof(entry));

        lock (_gate)
        {
            var stamped = StampLocked(entry);
            AppendLocked(stamped);
            return stamped;
        }
    }

    /// <summary>盖章（父 = 显式给的 <paramref name="parentId"/>）+ 进索引 + 把 leaf 推到它身上，<b>同一把锁里做完</b>。</summary>
    /// <typeparam name="T">调用方手里那个具体 record 类型（返回它，省一次强转）。</typeparam>
    /// <param name="parentId">新条目的父 id；必须在索引里。</param>
    /// <param name="entry">还没填 <c>Id</c> / <c>ParentId</c> / <c>TimestampUtcTicks</c> 的条目。</param>
    /// <returns>盖过章、且已经在索引里的那一条（<c>ParentId == parentId</c>）。</returns>
    /// <remarks>
    /// <para><b>与 <see cref="AppendFresh{T}"/> 的区别只在父的来路</b>：<see cref="AppendFresh{T}"/> 的父取自"此刻的 leaf"，
    /// 本方法的父由调用方指定（不挪 leaf 地往某个历史节点上挂，例如给旧节点起名 / 分叉操作），
    /// 做完之后 leaf 仍推进到新条目——两件事在同一把锁里，不留缝。</para>
    /// <para><b>父必须是索引里的条目</b>：手改出来的断链不做"先挂上等以后修"——写侧的唯一合法来源是索引本身。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> 或 <paramref name="parentId"/> 为 <c>null</c>。</exception>
    /// <exception cref="ArgumentException"><paramref name="parentId"/> 不在索引里。</exception>
    internal T AppendFreshAt<T>(string parentId, T entry) where T : SessionEntry
    {
        if (entry is null) throw new ArgumentNullException(nameof(entry));
        if (parentId is null) throw new ArgumentNullException(nameof(parentId));

        lock (_gate)
        {
            if (!_byId.ContainsKey(parentId))
                throw new ArgumentException("父条目不在索引里：" + parentId, nameof(parentId));

            var stamped = StampAtLocked(entry, parentId);
            AppendLocked(stamped);
            return stamped;
        }
    }

    /// <summary>如果 <paramref name="id"/> 正是当前 leaf，就把它从索引里删掉并把 leaf 退回它的父；否则返回 <c>false</c>。</summary>
    /// <param name="id">刚盖章、但落盘失败要回滚的条目 id。</param>
    /// <returns>删掉了（它是 leaf 且在索引里）→ <c>true</c>；否则 <c>false</c>，索引不变。</returns>
    /// <remarks>
    /// <para><b>只删 leaf</b>：<c>SessionFacts</c> 的 <c>AppendFresh</c> 路在写盘失败时回滚刚盖的那一条（T16）。
    /// 如果它已经不是 leaf（期间又有更晚盖的条目挂上来），删它会把更晚条目的父从索引里抽掉、断掉整条父链——
    /// 那种「双故障残余」宁可让这条留在索引里，也不动别人。</para>
    /// <para><b>顺序也退</b>：<see cref="_order"/> 里同样摘掉它（<see cref="Tail"/> / <see cref="LatestSessionName"/> 按它遍历）；
    /// leaf 退回 <see cref="SessionEntry.ParentId"/>（根条目 → <c>null</c>）。</para>
    /// <para><b>不改 <see cref="_orphanCount"/></b>：它只数构造时被丢掉的孤立条目，回滚不是孤立。
    /// 也不动 D-282（leaf = 文件序最后一条）与 <see cref="Path"/> 跳 <c>session_info</c> 的既有语义——
    /// 回滚只是把"刚盖的那一条"当作没发生过（写盘失败的条目本来就不该在索引里）。</para>
    /// </remarks>
    internal bool RemoveIfLeaf(string id)
    {
        if (id is null) return false;

        lock (_gate)
        {
            if (!string.Equals(_leafId, id, StringComparison.Ordinal)) return false;
            if (!_byId.TryGetValue(id, out var entry)) return false;

            _byId.Remove(id);
            var index = _order.IndexOf(id);
            if (index >= 0) _order.RemoveAt(index);
            _leafId = entry.ParentId;
            return true;
        }
    }

    /// <summary>发一个 8 位 hex 的 id，避开 <paramref name="knownIds"/> 里已有的。</summary>
    /// <param name="knownIds">已经用掉的 id（生产里是 <c>_byId</c> 的键集合）。</param>
    /// <remarks><b>为什么不用 Guid</b>：<c>20</c> §2.1 定的是 8 位 hex（人能看、能 grep、能 diff）。
    /// 撞了就重抽，抽满 100 次退回 Guid——<b>理论上到不了</b>，但"死循环"与"退一步用长 id"之间选后者。</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="knownIds"/> 为 <c>null</c>。</exception>
    internal static string NewId(ICollection<string> knownIds)
    {
        if (knownIds is null) throw new ArgumentNullException(nameof(knownIds));

        return NextFreeId(knownIds, RandomHexId);
    }

    /// <summary>碰撞重试的唯一实现：候选从 <paramref name="nextCandidate"/> 来。</summary>
    /// <param name="knownIds">已经用掉的 id。</param>
    /// <param name="nextCandidate">候选来源。<b>生产走 <see cref="RandomHexId"/></b>；参数化的唯一理由是
    /// 让"撞了就重抽 / 抽满退回 Guid"这两条能<b>确定性地</b>钉住（随机源在测试里造不出碰撞）。</param>
    /// <exception cref="ArgumentNullException">任一参数为 <c>null</c>。</exception>
    internal static string NextFreeId(ICollection<string> knownIds, Func<string> nextCandidate)
    {
        if (knownIds is null) throw new ArgumentNullException(nameof(knownIds));
        if (nextCandidate is null) throw new ArgumentNullException(nameof(nextCandidate));

        for (var attempt = 0; attempt < MaxIdAttempts; attempt++)
        {
            var id = nextCandidate();
            if (!knownIds.Contains(id)) return id;
        }

        return Guid.NewGuid().ToString("N");
    }

    // 8 位 hex：4 字节随机 + 手工拼。netstandard2.1 上没有静态 GetBytes(int)（.NET 6+），
    // 也没有 Convert.ToHexString（.NET 5+），所以是 Create() + GetBytes(byte[]) + b.ToString("x2")。
    private static string RandomHexId()
    {
        using var rng = RandomNumberGenerator.Create();

        var bytes = new byte[4];
        rng.GetBytes(bytes);

        var sb = new StringBuilder(8);
        foreach (var b in bytes) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }

    // 11 种 entry 的判别。用类型模式而不是"读某个字段"：entry 的类型就是它的 kind，没有第二处真相。
    // 默认臂只为将来加第 12 种时立刻炸（静默落进某个已有 kind 会让过滤与投影一起错）。
    private static EntryKind KindOf(SessionEntry entry) => entry switch
    {
        MessageEntry => EntryKind.Message,
        CustomMessageEntry => EntryKind.CustomMessage,
        BranchSummaryEntry => EntryKind.BranchSummary,
        CompactionEntry => EntryKind.Compaction,
        ThinkingLevelChangeEntry => EntryKind.ThinkingLevelChange,
        ModelChangeEntry => EntryKind.ModelChange,
        UsageEntry => EntryKind.Usage,
        LabelEntry => EntryKind.Label,
        SessionInfoEntry => EntryKind.SessionInfo,
        CustomEntry => EntryKind.Custom,
        ContextEditEntry => EntryKind.ContextEdit,
        _ => throw new InvalidOperationException("未知的 entry 类型：" + entry.GetType().Name),
    };

    // kinds == null 的语义是"除 Custom 外全部"，不是"不过滤"（19 v5.32 / 20 §4.6.7）。
    // 手写循环而不是 LINQ 的 Contains：这个谓词在 Tail 里逐条调，委托分配不值得。
    private static bool Wanted(EntryKind kind, IReadOnlyCollection<EntryKind>? kinds)
    {
        if (kinds is null) return kind != EntryKind.Custom;

        foreach (var wanted in kinds) if (wanted == kind) return true;
        return false;
    }

    /// <summary>"对话条目" = <see cref="MessageEntry"/> 且消息是 user / assistant——<c>DiscardedCount</c> 只数它。</summary>
    /// <remarks>
    /// <para>工具结果 / system / <c>custom_message</c> 都不算：<c>DiscardedCount</c> 的文案是"将丢弃几条对话"，
    /// 把工具往返也算进去，玩家看到的数就对不上他理解的"条"（spec §4.5 为这条单独写了"为什么只数对话"）。</para>
    /// <para><b><c>internal</c> 而不是 <c>private</c></b>：排除项（toolResult / system）在分叉点的正常样本里根本不出现，
    /// 只能直接对谓词断言；也<b>不开 <c>public</c></b>——mod 不需要知道这个口径。</para>
    /// </remarks>
    internal static bool IsConversation(SessionEntry entry)
        => entry is MessageEntry message
           && (message.Message is UserMessage || message.Message is AssistantMessage);

    // 截到 120 个 UTF-16 码元；正好切在高代理上时退一格，别把一个 emoji 劈成两个孤代理（画面上是乱码方块）。
    private static string Truncate(string text, int max)
    {
        if (text.Length <= max) return text;

        var cut = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
        return text.Substring(0, cut);
    }
}
