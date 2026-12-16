using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

// 六步里的第 ② 步（18 §二 L86-119）：Session.Open(store) 的落点。
// 内部件，不进公共 API；mod 看不到它，也实现不了它。
//
// 本类管三件事，而且**只有它同时看得见 store 与 index**，所以三件都落在这里（spec §4.2 / §4.7 / §4.11）：
//  ① 懒创建：首条 user / assistant 消息之前不建文件（19 B.6.1 / G6）；
//  ② 两个队列：_pendingSetup（首写之前攒的 setup 条目）与 _pendingWrites（文件已建之后排的写）；
//  ③ 诊断：坏行摘要 + 写失败，两条都**不带正文**（23 附六 的脱敏）。
//
// 六条不能改错的规则：
//  ① **不许调 store.Exists**（裁决 9）：它是同步属性，逐 append 问它就把 Ruling 8 的"一生一问"退回"每次都等盘"。
//     文件在不在由 _headerWritten 自己记——那是"我写过 header"这个事实，比问盘更硬。
//  ② **首写顺序不可换**：header → _pendingSetup（按加入顺序）→ 触发落盘的那条（spec §4.2 的 ②③④）。
//     换顺序会让 parentId 指向后面才写的节点，读回时那条链被判孤立。
//  ③ **写失败的那条不进索引**（§4.2 末）：否则内存里有一条 parentId 指向"文件里不存在"的节点，
//     之后每次 append 都继承这个断链。反过来"索引先更新、落盘后到"只用在同步追加（AppendSync，含 SetSessionName）
//     与显式父追加（AppendWithParentSync / AppendWithParentAsync，P5.6：AppendFreshAt 一次加锁做完）上——
//     那两条路失败**不回退**索引，只记诊断（§7.7）。
//  ④ **方法体里不许 .GetAwaiter().GetResult()**（反目标 §2.3 第三条）：AppendSync / SetSessionName 只入队，不阻塞等 IO。
//  ⑤ **诊断不带正文**：行内容可能是玩家对话，而诊断包是给作者看的。只留行号 + 异常类型 + 条目类型。
//  ⑥ **Dispose 不 await 任何东西**：flush 是 FlushAsync 的事（spec §5 表第 5 行）。

/// <summary>会话的事实底座（<c>18</c> §二 第 ② 步的 <c>Session.Open(store)</c>）：索引 + 落盘时机 + 诊断。</summary>
/// <remarks>
/// <para><b>为什么叫 <c>SessionFacts</c> 而不是 <c>Session</c></b>：<c>PiUnityAgent.Core</c> 已有 <c>Agent</c> 一整套，
/// mod 同时 <c>using</c> 两个命名空间时通用名最容易撞（<c>27</c> §8.2 的 <c>AgentEvent</c> 就是这个病）；
/// 且它只是事实底座，不承担会话的控制面（spec §4.2 的括注）。</para>
/// <para><b>store 可为 null</b>：<c>19</c> §二的第 ① 步只解析 <c>options.Store</c>，"没有 store"是合法状态
/// （spec §4.2 第 ① 步 / D-043 seam）。没有 store 时没有 IO 可失败也没有文件可写，所有条目只活在索引里。</para>
/// <para><b>构造是同步的</b>（plan Ruling 1）：读盘是工厂的事，它本来就是 async 的那一方。这样装配与
/// 五个已有测试调用点都不必为"读一次文件"全部 async 化。</para>
/// <para><b>线程</b>：<see cref="_pendingWrites"/>、<see cref="_diagnostics"/> 与 <see cref="_pendingSetup"/>
/// 都由 <see cref="_gate"/> 保护——前两者会被后台写的续体碰，<see cref="_pendingSetup"/> 则是因为
/// <b><see cref="SetSessionName"/> 在主线程、与 loop 的 <see cref="AppendAsync"/> 并发</b>（P5.4）：
/// 两边都只在懒创建窗口里往它 Add，而 <see cref="WriteSetupFirstAsync"/> 要跨 <c>await</c> 写完再摘。
/// 索引从 P5.4 起也自持一把锁（写侧不再是一个线程：消息在 loop 的池线程、改名在主线程），本类对它只有一条额外规矩
/// ——<b>改名必须走 <see cref="EntryIndex.AppendFresh{T}"/></b>，把"盖章 + 进索引"压进一次加锁；
/// 拆成 <c>Stamp</c> + <c>Append</c> 会让交错的追加把一条消息挤出父链。</para>
/// <para><b>写门</b>（P5.5）：<see cref="_writeGate"/>（<c>SemaphoreSlim(1,1)</c>）套住<b>所有</b>
/// <see cref="ISessionStore.AppendAsync"/> 调用——<see cref="WriteSetupFirstAsync"/> 的整批（header + 队列）、
/// <see cref="WriteQueuedAsync"/> 的排队写、<see cref="AppendAsync"/> 的直接写——同一时刻只有一个写进 store，
/// 堵掉两个 <c>AppendLineAsync</c> 并发写同一文件的交错。<see cref="AppendAsync"/> 必须<b>先</b>
/// <see cref="AwaitPendingWritesAsync"/> <b>再</b>拿写门：排队写自己也要拿门，反过来会死锁。</para>
/// <para><b>追加门</b>（P5.8 终审 Finding 1）：<see cref="_appendGate"/>（<c>SemaphoreSlim(1,1)</c>）套住<b>整条逻辑追加</b>
/// ——<c>Stamp → 落盘 → Append</c>（<see cref="AppendAsync"/> / <see cref="AppendWithParentAsync"/>）以及
/// <see cref="AppendSync"/> / <see cref="AppendWithParentSync"/> 的 <c>AppendFresh → 入队</c>。没有它时，两个并发
/// <see cref="AppendAsync"/>（loop 线程发消息 + 旁路线程写 <c>usage</c> / <c>tool_quarantine</c>）会各自从同一个旧 leaf
/// 取父，后完成的那个把 leaf 推进到自己，先完成的那条<b>永久掉出当前分支</b>（投影 / 历史 / 统计 / 重载全丢）。
/// 同步路也走同一把门（有界等一次在飞追加），所以同步写者的父链与磁盘顺序不再分叉。
/// <b>锁序固定</b>：<see cref="_appendGate"/> → <see cref="_writeGate"/> / <see cref="_gate"/>；反向一律不成立，
/// 排队写（<see cref="WriteQueuedAsync"/>）不碰追加门，所以不会与本门死锁。</para>
/// </remarks>
internal sealed class SessionFacts : IDisposable
{
    /// <summary>本实现认的会话格式版本（<c>20</c> §1.2：从 1 带起，省得以后特判"没有版本号的旧格式"）。</summary>
    private const int HeaderVersion = 1;

    private readonly string _worldId;
    private readonly string _key;

    // 导出要写"另一份新文件"，而 ISessionStore 的 6 个成员里没有整份写（它只追加自己那一条路径）。
    // 所以 IFileStore 单独给：Create 的第 4 个参数，null = 本会话不导出。
    private readonly IFileStore? _files;

    // 后台写的续体（AppendSync / SetSessionName 那条路）与写失败诊断都会跨线程碰这两样东西。
    private readonly object _gate = new object();
    private readonly List<Task> _pendingWrites = new List<Task>();
    private readonly List<ResourceDiagnostic> _diagnostics = new List<ResourceDiagnostic>();

    // 写门（P5.5，spec §4.15）：所有 store.AppendAsync 都从这里过——同一时刻只有一个写进 store。
    // 只包 store.AppendAsync 调用（不是整段逻辑），且不跟 _gate 嵌套：AppendAsync 的拿门顺序见那里的注释。
    private readonly SemaphoreSlim _writeGate = new SemaphoreSlim(1, 1);

    // 追加门（P5.8 终审 Finding 1）：把「Stamp → 落盘 → Append」整段串行化——否则两个并发 AppendAsync 都从旧 leaf
    // 取父，后写进索引的那个把先完成的那条挤出父链（它已落盘，重载后同样掉出分支）。同步追加也走同一把门。
    // 锁序：_appendGate → _writeGate / _gate（WriteQueuedAsync 不碰本门，无环）。
    private readonly SemaphoreSlim _appendGate = new SemaphoreSlim(1, 1);

    // 首写之前攒下的 setup 条目（改名 / 用量 / 思考档位 / 自定义……）：等首条对话时一起写（§4.2 的"不能省"）。
    // 由 _gate 保护：两个写者——loop 的 AppendAsync（池线程）与主线程的 SetSessionName（P5.4 起可并发）。
    private readonly List<SessionEntry> _pendingSetup = new List<SessionEntry>();

    private ISessionStore? _store;
    private EntryIndex _index = new EntryIndex(Array.Empty<SessionEntry>());
    private SessionHeader _header;
    private string _sessionId;
    private bool _headerWritten;
    private bool _disposed;
    private int _restoredEntryCount;

    private SessionFacts(ISessionStore? store, IFileStore? files, string worldId, string key)
    {
        _store = store;
        _files = files;
        _worldId = worldId;
        _key = key;
        _sessionId = Guid.NewGuid().ToString("N");   // LoadFrom 之后被 header.Id 覆盖（跨恢复不变）
        _header = NewHeader();
    }

    /// <summary>第 ② 步的唯一入口：<b>只建空索引、只存引用</b>（<paramref name="store"/> 可为 <c>null</c>）。</summary>
    /// <param name="store">会话存储；<c>null</c> = 本会话不落盘（P5.1 的合法空状态）。</param>
    /// <param name="worldId">写进 header 的世界 id（<c>20</c> §1.1）。Task 5 阶段由工厂传空串，Task 6 换成真值。</param>
    /// <param name="key">业务键（原始 key、未 sanitize，<c>20</c> §1.2 的权威字段）。</param>
    /// <param name="files">导出用的文件端口；<c>null</c> = 本会话不导出（<see cref="ExportAsync"/> 会明确拒绝，不是静默失败）。
    /// <b>没有默认值</b>：<c>Create(store, "w", "k")</c> 能编译而导出在运行期才炸，是最贵的一种"看起来能跑"
    /// ——端口在这里缺了就该编译期报出来。</param>
    /// <exception cref="ArgumentNullException"><paramref name="worldId"/> 或 <paramref name="key"/> 为 <c>null</c>。</exception>
    internal static SessionFacts Create(ISessionStore? store, string worldId, string key, IFileStore? files)
    {
        if (worldId is null) throw new ArgumentNullException(nameof(worldId));
        if (key is null) throw new ArgumentNullException(nameof(key));

        return new SessionFacts(store, files, worldId, key);
    }

    /// <summary>装载一份<b>已经读出来的</b>文件（工厂 <c>await ReadAllAsync(ct)</c> 之后调它）。</summary>
    /// <param name="entries"><see cref="ISessionStore.ReadAllAsync"/> 的结果：第 0 个是 header，其后按文件顺序是 entry。</param>
    /// <remarks>
    /// <para><b>沿用 header 的 Id 作 SessionId</b>（<c>20</c> §11.2）：恢复之后的会话必须还是同一个 id，
    /// 否则 mod 侧存的 id 全部失效。header 本身也原样留着——导出要照抄它，不重新生成
    /// （Version / Id / WorldId / Key / CreatedAt / ParentSessionId 一个都不许变，spec §4.8）。</para>
    /// <para><b>key 不一致只记诊断、不抛</b>（<c>20</c> §1.2 / spec §4.4）：文件里的 key 是权威，路径只作提示。
    /// 两个 key 的真相在这一个方法里同时到场（构造时的 <c>_key</c> 与 <c>header.Key</c>），别处都看不到
    /// ——<see cref="JsonlSessionStore"/> 只拿一条 sanitize 过的相对路径。所以判定只能在这里做。</para>
    /// <para><b>只能在还没有任何写入历史时调</b>（<b>不是</b>"只能调一次"：空列表连调两次是允许的、也无害）：
    /// 它整份换掉索引，写过的条目会从内存里消失。所以有写入历史时直接抛——静默丢弃是那种要查一整晚的 bug。
    /// <b>冷唤醒要注意</b>：<c>20</c> §11.2 的 Cold → 重读若复用同一个 <c>SessionFacts</c>，会被这条守卫挡住；
    /// 那时要么加一个 <c>Reload</c>、要么新建一个实例换引用（P5.4 / P5.6 决定）。</para>
    /// <para><b>空列表是合法输入</b>（文件不存在 / 刚建）：索引仍是空的，<c>_headerWritten</c> 仍是 false，
    /// 首条对话时照样从 header 写起。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="entries"/> 为 <c>null</c>。</exception>
    /// <exception cref="InvalidOperationException">本实例已有写入历史（<see cref="LoadFrom"/> 调晚了）。</exception>
    internal void LoadFrom(IReadOnlyList<FileEntry> entries)
    {
        if (entries is null) throw new ArgumentNullException(nameof(entries));

        lock (_gate)
        {
            if (_headerWritten || _pendingWrites.Count > 0 || _pendingSetup.Count > 0)
                throw new InvalidOperationException("LoadFrom 只能在还没有任何写入历史时调（它会整份换掉索引）");
        }

        SessionHeader? header = null;
        var parsed = new List<SessionEntry>(entries.Count);

        foreach (var entry in entries)
        {
            // 第 0 个是 header；中途再出现的 header（文件被拼接 / 手改）store 已经按坏行跳过了，
            // 这里再挡一次是因为本方法也可能被别的调用方喂进来（它只看"是不是 entry"）。
            if (entry is SessionHeader candidate)
            {
                if (header is null) header = candidate;
                continue;
            }

            if (entry is SessionEntry sessionEntry) parsed.Add(sessionEntry);
        }

        _index = new EntryIndex(parsed);
        // 恢复读回的 entry 条数（不含 header；spec §4.8.3 的 SessionStartedPayload.EntryCount）。
        // 在 header 判空之前记：哪怕文件只剩 entry 没有 header，读回几条就是几条。
        Volatile.Write(ref _restoredEntryCount, parsed.Count);

        if (header is null) return;

        // 文件里的 header 是权威（20 §1.2）：Id / Key / WorldId / CreatedAt 都以它为准，不重新生成。
        _header = header;
        if (header.Id.Length > 0) _sessionId = header.Id;
        _headerWritten = true;

        // key 对不上 = 路径提示与文件内容不是同一个会话（sanitize 撞名 / 手改过路径 / 拿错了文件）。
        // 按 20 §1.2 走 header，但这件事必须留痕，否则"打开的是另一个档"永远查不出来。
        if (!string.Equals(header.Key, _key, StringComparison.Ordinal))
        {
            AddDiagnostic(
                string.Empty,   // 不贴文件路径：它只作提示，而且那一截就是 key 的 sanitize 结果，贴上去只会绕晕人
                "会话文件 header 里的 key「" + header.Key + "」与请求的 key「" + _key + "」不一致（以 header 为准）",
                DiagnosticSeverity.Warning);
        }

        ReadSkippedLineDiagnostics();
    }

    /// <summary>构造时给的那份 store（可为 <c>null</c>）；<see cref="Dispose"/> 之后恒为 <c>null</c>。</summary>
    internal ISessionStore? Store => _store;

    /// <summary>会话 id（第 3 层）：<see cref="LoadFrom"/> 之前是新发的 Guid("N")，之后是 header 的 Id。</summary>
    internal string SessionId => _sessionId;

    /// <summary>上次 <see cref="LoadFrom"/> 从文件读回的 entry 条数（不含 header）；新建 / 未恢复 = 0。</summary>
    /// <remarks><c>SessionStartedPayload.EntryCount</c> 的来源（spec §4.8.3）：恢复补写发生在工厂发事件之前，
    /// 但 <c>EntryCount</c> 只算 <see cref="LoadFrom"/> 时读回的那批——补写不改变"打开时文件里有多少条"这个事实。</remarks>
    internal int RestoredEntryCount => Volatile.Read(ref _restoredEntryCount);

    /// <summary>会话文件的相对路径（与 <see cref="ISessionStore.Location"/> 同口径）；<b>懒创建：写过 header 才有</b>。</summary>
    /// <remarks>
    /// <para><b>不调 <see cref="ISessionStore.Exists"/></b>（裁决 9）：那是同步属性，逐帧读它等于每帧等一次盘。
    /// "文件在不在"由 <see cref="_headerWritten"/> 表达——它是"我自己写过 header"这个事实，比问盘更硬，
    /// 而且一次 append 之后这个属性是纯内存读。</para>
    /// <para><b>内存 store 永远是 <c>null</c></b>：它的 <see cref="ISessionStore.Location"/> 是 <c>null</c>
    /// ——"没有文件"与"还没写"是两件事，这里不合并。</para>
    /// </remarks>
    internal string? SessionFile => _headerWritten ? _store?.Location : null;

    /// <summary>会话名：文件顺序里最后一条 <see cref="SessionInfoEntry"/> 的 <see cref="SessionInfoEntry.Name"/>。</summary>
    /// <remarks>三级兜底的第一级由<b>消费方</b>拼（<c>SessionName ?? DisplayName ?? Key 末段</c>），
    /// 本成员只给第一级（spec §4.6）。末条是"清空名字"时返回 <c>null</c>，不回退到上一条。</remarks>
    internal string? SessionName => _index.LatestSessionName;

    /// <summary>会话树的内存索引（父链 / leaf / 尾部 / 分叉点）。<b>不碰 IO</b>。</summary>
    internal EntryIndex Index => _index;

    /// <summary>本会话的诊断（坏行 / 写失败 / header 与请求的 key 不一致），供 P5.8 的 <c>GetDiagnosticsAsync</c> 取。</summary>
    /// <remarks>
    /// <para><b>返回快照，不是活视图</b>：后台写的续体会往里面加，返回 <see cref="List{T}"/> 本身会让调用方
    /// 在枚举时撞上 <c>InvalidOperationException</c>。诊断是低频读，复制一份不值一提。</para>
    /// <para><b>每条都不含正文</b>（<c>23</c> 附六 的脱敏）：<see cref="ResourceDiagnostic.Message"/> 只有
    /// 行号 + 异常类型 / 条目类型。行内容可能是玩家对话，而诊断包是要给作者看的。</para>
    /// </remarks>
    internal IReadOnlyList<ResourceDiagnostic> Diagnostics
    {
        get
        {
            lock (_gate) return _diagnostics.ToArray();
        }
    }

    /// <summary>往会话诊断里记一条（P5.4 起投影的诊断落点）。</summary>
    /// <param name="message">一行说明。<b>调用方负责"只写类型 / 条数，不写条目正文"</b>（<c>23</c> 附六 的脱敏）。</param>
    /// <remarks>
    /// <para><b>severity 恒 <see cref="DiagnosticSeverity.Warning"/></b>：走到这里的是"本阶段刻意没做"与"数据略有出入"
    /// 这类不该打断 run 的事；真正的失败在调用点抛，落进诊断的是 <see cref="AddWriteFailure"/> 那一路。</para>
    /// <para><b><c>sourcePath</c> 传空串</b>：这不是文件问题，没有路径可贴——贴会话路径会让人以为去那个文件里找错。</para>
    /// <para><b>不带正文</b>：行内容可能是玩家对话，而诊断包是给作者看的。本方法不替调用方擦——
    /// 擦不掉的东西（正文）根本不该被传进来。</para>
    /// </remarks>
    internal void ReportDiagnostic(string message)
    {
        AddDiagnostic(string.Empty, message, DiagnosticSeverity.Warning);
    }

    /// <summary>首次落盘时写第一行；恢复之后是<b>文件里那一份</b>（导出照抄，不重新生成）。</summary>
    internal SessionHeader Header => _header;

    /// <summary>按 id 取条目（被当孤立丢掉的取不到）。</summary>
    /// <param name="id">条目 id；<c>null</c> 返回 <c>null</c>（根条目的 <c>ParentId</c> 就是 null）。</param>
    internal SessionEntry? Get(string id) => _index.Get(id);

    /// <summary>最近 <paramref name="max"/> 条（文件顺序，旧→新）；<paramref name="kinds"/> 为 <c>null</c> 时除 <see cref="EntryKind.Custom"/> 外全部。</summary>
    /// <param name="max">最多几条；<c>&lt;= 0</c> → 空。</param>
    /// <param name="kinds">要哪几类；<b><c>null</c> 不等于"不过滤"</b>（<c>19</c> v5.32 收口）。</param>
    internal IReadOnlyList<SessionEntry> Tail(int max, IReadOnlyCollection<EntryKind>? kinds) => _index.Tail(max, kinds);

    /// <summary>当前分支上最近 <paramref name="max"/> 条指定类型的 <see cref="CustomEntry"/>（旧→新）。</summary>
    /// <param name="customType">要匹配的 <see cref="CustomEntry.CustomType"/>（序数比较）；<c>null</c> 无匹配、不抛。</param>
    /// <param name="max">最多几条；<c>&lt;= 0</c> → 空。</param>
    /// <remarks>
    /// <para><b>翻的是当前分支</b>（<see cref="EntryIndex.Path"/>，root→leaf）：与 <see cref="HistoryAsync"/> 同口径，
    /// 被放弃的分支不返回。</para>
    /// <para><b>最后 <paramref name="max"/> 条</b>：只要最新的那么多，仍按分支顺序（旧→新）交出。</para>
    /// </remarks>
    internal IReadOnlyList<CustomEntrySnapshot> GetCustomEntries(string customType, int max)
    {
        if (max <= 0) return Array.Empty<CustomEntrySnapshot>();

        // Path 每次 get 都重走父链，取一次快照（与 HistoryAsync 同理）。
        var branch = _index.Path;
        var matches = new List<CustomEntry>();
        foreach (var entry in branch)
        {
            if (entry is CustomEntry custom
                && customType is not null
                && string.Equals(custom.CustomType, customType, StringComparison.Ordinal))
            {
                matches.Add(custom);
            }
        }

        if (matches.Count == 0) return Array.Empty<CustomEntrySnapshot>();

        var start = matches.Count > max ? matches.Count - max : 0;   // 最后 max 条（分支顺序，旧→新）
        var snapshots = new CustomEntrySnapshot[matches.Count - start];
        for (var i = 0; i < snapshots.Length; i++)
        {
            var custom = matches[start + i];
            snapshots[i] = new CustomEntrySnapshot(custom.Id, custom.TimestampUtcTicks, custom.Data);
        }

        return snapshots;
    }

    /// <summary>当前分支上的分叉点（root→leaf 顺序）。</summary>
    internal IReadOnlyList<ForkPoint> ForkPoints() => _index.ForkPoints();

    /// <summary>追加一条会话条目：<b>首条对话时懒创建文件</b>，其余情况按"先落盘、成功后才进索引"。</summary>
    /// <param name="entry">还没填 <c>Id</c> / <c>ParentId</c> / <c>TimestampUtcTicks</c> 的条目（本方法负责 Stamp）。</param>
    /// <param name="ct">取消。只在写盘那一段生效；已经排队的内存条目不受影响。</param>
    /// <returns><b>盖过章的那一条</b>（id / parentId / 时间已填）——调用方要用 id 才能引用它（P5.4 的事件与预写日志）。</returns>
    /// <remarks>
    /// <para><b>三条路</b>（spec §4.2 的判定树）：</para>
    /// <list type="bullet">
    /// <item><b>没有 store</b> → 只进索引（+ 非对话条目进 <see cref="_pendingSetup"/>）。没有 IO 可失败。</item>
    /// <item><b>不是对话 且 文件还没建</b> → 只进索引与 <see cref="_pendingSetup"/>（懒创建：不建空文件）。</item>
    /// <item><b>其余</b>（是对话，或文件已建）→ header + <see cref="_pendingSetup"/> + 这一条依次落盘，
    /// <b>成功之后</b>才进索引。首写顺序不可换（规则 ②）。</item>
    /// </list>
    /// <para><b>为什么对话的判据是 user / assistant</b>（而不是"任意 message"）：<c>toolResult</c> 必然跟在一条
    /// 带 <c>toolCall</c> 的 assistant 后面，单独出现是不可能的路径；判据窄一点更好测。
    /// 判据本身在 <see cref="EntryIndex.IsConversation"/>——一处定义，两处用。</para>
    /// <para><b>是对话才"聊活会话"</b>：工具结果 / 系统消息都不算。它们只会跟在已经有对话的会话里，
    /// 所以走"文件已建"那条路。</para>
    /// <para><b>失败照常抛给调用方</b>（loop 要把失败告诉玩家），另记一条不带正文的诊断；索引里不留它。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> 为 <c>null</c>。</exception>
    internal async Task<SessionEntry> AppendAsync(SessionEntry entry, CancellationToken ct)
    {
        if (entry is null) throw new ArgumentNullException(nameof(entry));
        ct.ThrowIfCancellationRequested();

        // 追加门（Finding 1）：Stamp 取到的 parent 与最后的 Append（推进 leaf）必须在同一个临界区里——
        // 分在两个锁里时，并发的另一条追加会从同一个旧 leaf 取父，后完成者把先完成者挤出父链（永久掉出分支）。
        await _appendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var stamped = _index.Stamp(entry);
            var store = _store;

            // 没有 store：没有 IO 可失败，"索引 + 内存队列"就是全部（P5.1 的 Store=null 合法状态）。
            if (store is null)
            {
                _index.Append(stamped);
                if (!EntryIndex.IsConversation(stamped))
                {
                    lock (_gate) _pendingSetup.Add(stamped);
                }
                return stamped;
            }

            // 懒创建期里的非对话条目：只排队（G6：没有对话就不建文件）。
            if (!_headerWritten && !EntryIndex.IsConversation(stamped))
            {
                _index.Append(stamped);
                lock (_gate) _pendingSetup.Add(stamped);
                return stamped;
            }

            await WriteEntryAsync(stamped, store, ct).ConfigureAwait(false);

            _index.Append(stamped);   // 落盘成功之后才进索引（规则 ③）
            return stamped;
        }
        finally
        {
            _appendGate.Release();
        }
    }

    /// <summary>同步成员的追加：<b>立刻进索引</b>（盖章 + 进索引一次加锁），写盘排进队列（<b>不等 IO</b>）。</summary>
    /// <param name="entry">还没填 <c>Id</c> / <c>ParentId</c> / <c>TimestampUtcTicks</c> 的条目（本方法负责 Stamp）。</param>
    /// <returns><b>盖过章、且已经在索引里的那一条</b>（id / parentId / 时间已填）——调用方要用 id 才能引用它。</returns>
    /// <remarks>
    /// <para><b>与 <see cref="AppendAsync"/> 分工</b>：控制面（<see cref="SetSessionName"/>、<c>SetModel</c>、
    /// <c>SetThinkingLevel</c>、<c>AppendEntry</c>）是同步成员，没有 await 可用，但「应用成功必须同时落 entry」
    /// （spec §4.15）：所以走这条同步路——<see cref="EntryIndex.AppendFresh{T}"/> 把"取 leaf → 发号 → 进索引 →
    /// 推进 leaf"压进一次加锁（内存立刻可见），写盘交给 <see cref="_pendingWrites"/> 的后台写完成。
    /// 失败不回退索引，只记诊断（§7.7）。</para>
    /// <para><b>懒创建口径与 <see cref="SetSessionName"/> 同款</b>：没有 store 或 <c>!_headerWritten</c> 时只进
    /// <see cref="_pendingSetup"/>（G6：没有对话就不建文件），等首条对话一起写（T49）。</para>
    /// <para><b>登记先于启动</b>：<see cref="WriteQueuedAsync"/> 的启动与 <see cref="_pendingWrites"/> 的 Add
    /// 在同一把 <see cref="_gate"/> 锁里（spec §4.15）——否则并发 <see cref="FlushAsync"/> 可能漏等一条
    /// 已经发出、还没登记的写。锁内没有 <c>await</c>：<c>WriteQueuedAsync</c> 只同步跑到它的第一个
    /// <c>await _writeGate.WaitAsync()</c> 为止。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> 为 <c>null</c>。</exception>
    internal SessionEntry AppendSync(SessionEntry entry)
    {
        if (entry is null) throw new ArgumentNullException(nameof(entry));

        // 同步路也走追加门（Finding 1）：若此刻有一条 AppendAsync 正在飞（已 Stamp、未 Append），
        // 不等它就会拿同一个旧 leaf 盖章并把 leaf 推到自己身上，先完成的那条从此掉出父链。
        // 这里只等「一次在飞追加的逻辑临界区」，写完立刻放门；它自己那条写盘仍是后台队列、不等 IO。
        _appendGate.Wait();
        try
        {
            // 盖章与进索引必须一次做完（AppendFresh）：分两次加锁的话，两次之间 loop 可能追加一条消息——
            // 那条消息的 parentId 与这次追加相同、却排在它之后，于是从 leaf 往回走的父链上再也没有它。
            // 它已经落盘，重载后 BuildIndex 给的是同一条链，永久掉出投影（D-282 的并发版，review I1）。
            var stamped = _index.AppendFresh(entry);   // 立刻可见
            var store = _store;
            if (store is null || !_headerWritten)
            {
                lock (_gate) _pendingSetup.Add(stamped);
                return stamped;
            }

            EnqueueWrite(store, stamped);
            return stamped;
        }
        finally
        {
            _appendGate.Release();
        }
    }

    /// <summary>按<b>显式父</b>追加一条会话条目：索引立刻可见（并推进 leaf），落盘走与 <see cref="AppendAsync"/> 相同的写门管线。</summary>
    /// <param name="parentId">新条目的父 id；<b>必须在索引里</b>（否则抛 <see cref="ArgumentException"/>，先于任何写盘）。</param>
    /// <param name="entry">还没填 <c>Id</c> / <c>ParentId</c> / <c>TimestampUtcTicks</c> 的条目（本方法负责 Stamp）。</param>
    /// <param name="ct">取消。只在写盘那一段生效；已经进索引的条目不撤回。</param>
    /// <returns><b>盖过章、且已经在索引里的那一条</b>（<c>ParentId == parentId</c>）——调用方要用 id 才能引用它。</returns>
    /// <remarks>
    /// <para><b>与 <see cref="AppendAsync"/> 的区别只有两处</b>：① 父由调用方显式给出，盖章 + 进索引 + 推进 leaf
    /// 由 <see cref="EntryIndex.AppendFreshAt{T}"/> 在<b>一次加锁</b>里做完（<see cref="AppendAsync"/> 是"Stamp → 落盘成功 →
    /// Append"）；② 因此索引<b>先于落盘</b>可见。</para>
    /// <para><b>写失败</b>：非取消的失败只记 <see cref="AddWriteFailure"/> 那条诊断（§7.7）并把异常原样抛给调用方
    /// （导航随之停下）；<b>已盖章的条目仍留在索引里</b>、不回退——与 <see cref="AppendSync"/> 同一取舍（spec §4.12 要求先
    /// <c>AppendFreshAt</c> 再落盘）。</para>
    /// <para><b>写路径完全共用</b>：没有 store、或文件未建且不是对话时只进 <see cref="_pendingSetup"/>（不建空文件）；
    /// 否则走 <see cref="WriteEntryAsync"/>（<see cref="WriteSetupFirstAsync"/> → <see cref="AwaitPendingWritesAsync"/> →
    /// <see cref="_writeGate"/> → <see cref="ISessionStore.AppendAsync"/>），与 <see cref="AppendAsync"/> 同一份实现。</para>
    /// <para><b>方法体里不许 <c>.GetAwaiter().GetResult()</c></b>（规则 ④）：这里是真异步，落盘失败原样抛给调用方。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> 或 <paramref name="parentId"/> 为 <c>null</c>。</exception>
    /// <exception cref="ArgumentException"><paramref name="parentId"/> 不在索引里。</exception>
    internal async Task<SessionEntry> AppendWithParentAsync(string parentId, SessionEntry entry, CancellationToken ct)
    {
        if (entry is null) throw new ArgumentNullException(nameof(entry));
        ct.ThrowIfCancellationRequested();

        // 与 AppendAsync 同一把追加门（Finding 1）：本方法先 AppendFreshAt 再落盘，不放门的话旁路线程的
        // AppendAsync 会在中间从旧 leaf 取父、或在落盘期间改写 leaf（导航后新分支被挤出）。
        await _appendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 父不存在在 AppendFreshAt 里就抛（先于任何写盘）；成功则盖章 + 进索引 + 推 leaf 一次做完。
            var stamped = _index.AppendFreshAt(parentId, entry);
            var store = _store;

            if (store is null)
            {
                lock (_gate) _pendingSetup.Add(stamped);
                return stamped;
            }

            // 懒创建期里的非对话条目：只排队（G6：没有对话就不建文件）。
            if (!_headerWritten && !EntryIndex.IsConversation(stamped))
            {
                lock (_gate) _pendingSetup.Add(stamped);
                return stamped;
            }

            await WriteEntryAsync(stamped, store, ct).ConfigureAwait(false);
            return stamped;
        }
        finally
        {
            _appendGate.Release();
        }
    }

    /// <summary>按<b>显式父</b>同步追加：<b>立刻进索引</b>（盖章 + 进索引 + 推 leaf 一次加锁），写盘排进队列（<b>不等 IO</b>）。</summary>
    /// <param name="parentId">新条目的父 id；<b>必须在索引里</b>（否则抛 <see cref="ArgumentException"/>）。</param>
    /// <param name="entry">还没填 <c>Id</c> / <c>ParentId</c> / <c>TimestampUtcTicks</c> 的条目（本方法负责 Stamp）。</param>
    /// <returns><b>盖过章、且已经在索引里的那一条</b>（<c>ParentId == parentId</c>）。</returns>
    /// <remarks>
    /// <para><b>形状同 <see cref="AppendSync"/></b>，只把 <see cref="EntryIndex.AppendFresh{T}"/>（父 = 当时的 leaf）换成
    /// <see cref="EntryIndex.AppendFreshAt{T}"/>（父 = <paramref name="parentId"/>）：父链不再是"接在 leaf 后面"，
    /// 但 leaf 仍推进到新条目（导航落盘 / 给历史节点起名的场景）。</para>
    /// <para><b>懒创建口径同 <see cref="AppendSync"/></b>：没有 store 或 <c>!_headerWritten</c> 时只进
    /// <see cref="_pendingSetup"/>（G6），等首条对话一起写；否则走 <see cref="EnqueueWrite"/>（与 <see cref="AppendSync"/>
    /// 同一份入队实现；<see cref="_gate"/> 内登记 <see cref="WriteQueuedAsync"/> 的写，登记先于启动，spec §4.15）。
    /// 失败不回退索引，只记诊断（§7.7）。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> 或 <paramref name="parentId"/> 为 <c>null</c>。</exception>
    /// <exception cref="ArgumentException"><paramref name="parentId"/> 不在索引里。</exception>
    internal SessionEntry AppendWithParentSync(string parentId, SessionEntry entry)
    {
        if (entry is null) throw new ArgumentNullException(nameof(entry));

        // 同步路也走追加门（与 AppendSync 同理）：不在一条在飞追加的 Stamp 与 Append 之间插进去。
        _appendGate.Wait();
        try
        {
            // 与 AppendSync 同理：盖章 + 进索引必须一次做完（AppendFreshAt），中间不留缝。
            var stamped = _index.AppendFreshAt(parentId, entry);   // 立刻可见
            var store = _store;
            if (store is null || !_headerWritten)
            {
                lock (_gate) _pendingSetup.Add(stamped);
                return stamped;
            }

            EnqueueWrite(store, stamped);
            return stamped;
        }
        finally
        {
            _appendGate.Release();
        }
    }

    /// <summary>改名：追加一条 <see cref="SessionInfoEntry"/>。<b>同步</b>（<c>19</c> L624 冻结）。</summary>
    /// <param name="name">新名字；<c>null</c> = 清空名字。</param>
    /// <remarks>
    /// <para><b>先更索引、后落盘</b>（§4.7）：<see cref="SessionName"/> 要立刻可见，同步成员也不能等 IO。
    /// 文件还没建时只排进 <see cref="_pendingSetup"/>，等首条对话一起写（T20：既不建空文件、也不丢名字）。</para>
    /// <para><b>走 <see cref="AppendSync"/></b>（P5.5）：文件已建时把 <see cref="ISessionStore.AppendAsync"/> 的
    /// <see cref="Task"/> 存进 <see cref="_pendingWrites"/>（经写门串行化），由 <see cref="FlushAsync"/> 统一等。
    /// <b>失败不回退索引</b>（§7.7 的取舍）：回退会让"名字闪一下又变回去"，而索引里那条与磁盘的差异
    /// 最多活到下次重启——重启后以文件为准，正是我们想要的。</para>
    /// </remarks>
    internal void SetSessionName(string name)
    {
        _ = AppendSync(new SessionInfoEntry { Name = name });
    }

    /// <summary>历史翻页（游标 + 方向 + 三个过滤器，spec §4.6）。</summary>
    /// <param name="q">查询。游标是 entryId。</param>
    /// <param name="ct">取消（开头检查一次：都在内存里算完了）。</param>
    /// <remarks>
    /// <para><b>翻的是当前分支（<see cref="EntryIndex.Path"/>，root→leaf），不是整份文件</b>：
    /// <c>GetHistoryAsync</c> 与 <c>ExportJsonlAsync</c> 是同一个 API 家族，口径必须一致
    /// （<c>23</c> 附六 §三 的"当前分支，不是整棵树"）。被放弃的分支留在<b>文件</b>里可审计（D-127 ①），
    /// 但不进历史——否则"重新生成"之后旧的回答会与新回答并排出现在 UI 上，而 <c>Kinds</c> / <c>Roles</c> /
    /// <c>SearchText</c> 一个都筛不掉它。<b>P5.2 之前这条是文件顺序</b>，那是 review 抓到的 I1。</para>
    /// <para><b><see cref="SessionInfoEntry"/> 不在历史里</b>：<see cref="EntryIndex.Path"/> 按 D-282 跳过它。
    /// 名字走 <see cref="SessionName"/>，不进消息流。直接后果：<c>Kinds = { SessionInfo }</c> 恒空——
    /// 与"改名不是一条对话"一致，不是漏写。</para>
    /// <para><b>游标不含自己</b>：<c>Backward</c> 取比它更早的、<c>Forward</c> 取更新的（两个方向都不重复给游标那一条），
    /// 否则翻页会卡在同一条上。</para>
    /// <para><b>Items 永远是分支顺序（旧→新）</b>，不管方向：两个方向都按"发现顺序"取，<c>Backward</c> 取完再反转。
    /// <c>NextCursor</c> 是<b>按取值方向</b>的最后一条（<c>Backward</c> 是这一页里最旧的那条），
    /// <b>没有更多时是 <c>null</c></b>（§4.6："没有更多 → null"）：调用方靠它停机，末页还给一个 id
    /// 会多翻一次空页。</para>
    /// <para><b>Kinds 的过滤交给 <see cref="EntryIndex.Tail"/></b>：kind 的判别只有索引里有（按类型模式切 11 种），
    /// 在这里再写一遍就是两处真相。连 <c>Kinds == null</c> 的"除 <c>Custom</c> 外全部"也一起交给它——
    /// 拿回来的是一份 id 集合，再与分支求交，顺序仍由分支给。</para>
    /// <para><b>Roles / SearchText 只对 <see cref="MessageEntry"/> 生效</b>：其他 kind 不受影响（否则一开搜索，
    /// 压缩记录与分叉摘要全部消失，UI 会以为会话被清空了）。<c>SearchText</c> 走
    /// <see cref="EntrySerializer.ExtractText"/> 且忽略大小写（<c>OrdinalIgnoreCase</c>：不随机器区域变）。</para>
    /// <para><b><see cref="MessageRole"/> 只有 4 档</b>（User / Assistant / ToolResult / Custom），<b>没有 System</b>：
    /// 一旦给了 <c>Roles</c>，<see cref="SystemMessage"/> 条目就筛不中——它的角色在枚举里没有对应值。
    /// 要系统消息就不要传 <c>Roles</c>。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="q"/> 为 <c>null</c>。</exception>
    /// <exception cref="ArgumentException"><see cref="HistoryQuery.Cursor"/> 指向的条目不在<b>当前分支</b>上
    /// （含被放弃的分支、被丢掉的孤立条目、别的会话的 id）。</exception>
    internal Task<HistoryPage> HistoryAsync(HistoryQuery q, CancellationToken ct)
    {
        if (q is null) throw new ArgumentNullException(nameof(q));
        ct.ThrowIfCancellationRequested();

        // Path 每次 get 都重走父链（索引有意不缓存），所以取一次快照——遍历一份会变的列表，
        // "数第 n 条"和"写第 n 条"就会对不上。
        var branch = _index.Path;

        // Kinds 由索引判（它才有类型模式的 11 路判别），拿回 id 集合，再与分支求交。
        var kindOk = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in q.Kinds is null ? _index.Tail(int.MaxValue, null) : _index.Tail(int.MaxValue, q.Kinds))
            kindOk.Add(entry.Id);

        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in branch)
        {
            if (!kindOk.Contains(entry.Id)) continue;
            if (!Matches(q, entry)) continue;

            wanted.Add(entry.Id);
        }

        var limit = q.Limit <= 0 ? 1 : q.Limit;   // §4.6：<= 0 视为 1；不设上限（都在内存里）
        var backward = q.Direction == HistoryDirection.Backward;

        var cursor = backward ? branch.Count : -1;   // Cursor == null：Backward 从 leaf 端、Forward 从根端
        if (q.Cursor is not null)
        {
            cursor = -1;
            for (var i = 0; i < branch.Count; i++)
            {
                if (!string.Equals(branch[i].Id, q.Cursor, StringComparison.Ordinal)) continue;
                cursor = i;
                break;
            }

            // 游标不在当前分支上 = 调用方拿了一个被放弃分支 / 孤立条目 / 别的会话的 id：
            // 继续翻只会给出无关的一页，明确抛出来比静默瞎翻便宜。
            if (cursor < 0)
                throw new ArgumentException("游标指向的条目不在当前分支上：" + q.Cursor, nameof(q));
        }

        var picked = new List<SessionEntry>(limit < branch.Count ? limit : branch.Count);
        var hasMore = false;

        if (backward)
        {
            for (var i = cursor - 1; i >= 0; i--)
            {
                if (!wanted.Contains(branch[i].Id)) continue;
                if (picked.Count == limit) { hasMore = true; break; }

                picked.Add(branch[i]);
            }

            picked.Reverse();   // 取的时候是新→旧，交出去要旧→新
        }
        else
        {
            for (var i = cursor + 1; i < branch.Count; i++)
            {
                if (!wanted.Contains(branch[i].Id)) continue;
                if (picked.Count == limit) { hasMore = true; break; }

                picked.Add(branch[i]);
            }
        }

        // 按取值方向的最后一条：Backward 反转后最旧的在 [0]，Forward 最新的在末尾。
        // 没有更多 → null（§4.6）：末页还给 id 会骗调用方再翻一次。
        var nextCursor = !hasMore || picked.Count == 0
            ? null
            : backward ? picked[0].Id : picked[picked.Count - 1].Id;

        return Task.FromResult(new HistoryPage(picked, nextCursor, hasMore));
    }

    /// <summary>导出当前分支成一份<b>新文件</b>，返回写出的相对路径（spec §4.8）。</summary>
    /// <param name="outputPath"><c>null</c> = 由 <see cref="ISessionStore.Location"/> 推一个默认名。</param>
    /// <param name="ct">取消。</param>
    /// <remarks>
    /// <para><b>拒同路径</b>（Ruling 11）：<paramref name="outputPath"/> 解析后等于 <see cref="ISessionStore.Location"/>
    /// 时抛 <see cref="ArgumentException"/>。导出是整份替换写，写回源文件等于把这份会话<b>裁剪成只剩当前分支</b>——
    /// 被放弃的分支（玩家可能还要回去看的那些）永久消失，而 <c>20</c> §3.3 把减体积写成"导出到新文件 <b>+</b> 删旧文件"
    /// 两步，说明这不是一步能做的事。守卫在这里而不是 <see cref="JsonlExporter"/>：那边只知道"要写到哪"，
    /// 不知道"源是谁"（Task 4 review 的原话）。</para>
    /// <para><b>Location 为 null 时不在这里拦</b>：内存 store 没有物理位置，那是 <see cref="JsonlExporter"/> 自己的
    /// <see cref="InvalidOperationException"/>（"必须给 outputPath"）——同一件事只该有一处判定。</para>
    /// <para><b>要求空闲</b>的守卫在 <see cref="Host.AgentSession.ExportJsonlAsync"/>（P5.4 起：<c>Phase != Idle</c> 时抛
    /// <see cref="InvalidOperationException"/>，spec §4.8）——事实层不认识运行态，它只认索引与 store，所以不在这里判。</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">没有 <see cref="ISessionStore"/> / 没有 <see cref="IFileStore"/>。</exception>
    /// <exception cref="ArgumentException"><paramref name="outputPath"/> 指向源会话文件。</exception>
    internal Task<string> ExportAsync(string? outputPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var store = _store
            ?? throw new InvalidOperationException("没有 store 的会话没有可导出的文件（Store 为 null）");
        var files = _files
            ?? throw new InvalidOperationException("导出要 IFileStore：Create 时没给 files，无处落笔");

        var location = store.Location;
        if (outputPath is not null && location is not null && SamePath(outputPath, location))
            throw new ArgumentException(
                "导出不能写回源会话文件（会整份覆盖、被放弃的分支永久消失）：" + outputPath, nameof(outputPath));

        return JsonlExporter.ExportAsync(files, store, _index, _header, outputPath, ct);
    }

    /// <summary>把已写的都刷到物理介质：等完<b>所有</b>排队写，再 <see cref="ISessionStore.FlushAsync"/>。</summary>
    /// <param name="ct">取消。排队中的写已经发出去了，取消不再撤回它们。</param>
    /// <remarks>
    /// <para><b>不建文件</b>：一遍都没落过盘时直接返回。flush 是"把已有内容推下去"，不是"把会话变成有文件"
    /// ——后者会绕过懒创建（G6）。</para>
    /// <para><b>顺手补写 <see cref="_pendingSetup"/> 里卡住的条目</b>：首写中途失败会留下"header 已写、setup 没写完"
    /// 的状态，此后 <see cref="AppendAsync"/> 会重试，但关闭时若再没有 append，那些条目就永远只在内存里。
    /// 只有在 header 已经写出去时才补——否则就是"flush 造出一个空文件"。</para>
    /// </remarks>
    internal async Task FlushAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var store = _store;
        if (store is null) return;   // 内存会话：没有可刷的东西

        if (_headerWritten) await WriteSetupFirstAsync(ct).ConfigureAwait(false);

        await AwaitPendingWritesAsync().ConfigureAwait(false);

        if (!_headerWritten) return;   // 一遍都没落过盘：没有文件可 flush

        ct.ThrowIfCancellationRequested();
        await store.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>幂等（重复调用不抛）：放掉引用、清掉队列，<b>不 await 任何东西</b>。</summary>
    /// <remarks>
    /// <para><b>flush 不在这里</b>（spec §5 表第 5 行）：<c>Dispose</c> 是同步的（P5.1 已 review 过的形状），
    /// 而"等所有写在飞"必须 await。关闭五步的第 ③ 步与 <c>AgentSession.DisposeAsync</c> 先
    /// <see cref="FlushAsync"/>、再 Dispose——顺序反了就是丢最后几条。</para>
    /// <para><b>清 <see cref="_pendingWrites"/> 只是放引用</b>：已经发出去的写照常完成（它们自己捕获异常并记诊断），
    /// 这里不给"调用 Dispose 之后的写"再挂队列。</para>
    /// </remarks>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _store = null;

        lock (_gate)
        {
            _pendingSetup.Clear();
            _pendingWrites.Clear();
            _diagnostics.Clear();
        }
    }

    /// <summary>异步落盘管线的共同本体：header → 排队 setup → 等排队写 → 拿写门 → 追加这一条（规则 ② / spec §4.15）。</summary>
    /// <param name="stamped">已经盖章的条目（写门里追加它；失败诊断用它）。</param>
    /// <param name="store">目标存储（调用方已判非 <c>null</c>）。</param>
    /// <param name="ct">取消（只在写盘这一段生效）。</param>
    /// <remarks>
    /// <para><b>写路径只有这一份实现</b>：<see cref="AppendAsync"/> 与 <see cref="AppendWithParentAsync"/> 都调它——
    /// §4.15 的拿门顺序与规则 ③ 的失败处理不许各写一遍（改一处漏另一处就会分叉）。</para>
    /// <para><b>拿门顺序不可换</b>：写门必须在 <see cref="AwaitPendingWritesAsync"/> <b>之后</b>拿——排队写自己也要拿门，
    /// 先拿门再等就是死锁（spec §4.15）。</para>
    /// <para><b>失败</b>：非 <see cref="OperationCanceledException"/> 记一条 <see cref="AddWriteFailure"/>（不带正文）后原样抛；
    /// 索引要不要回退由调用方决定（<see cref="AppendAsync"/> 落盘成功才进索引；<see cref="AppendWithParentAsync"/> 已先经
    /// <see cref="EntryIndex.AppendFreshAt{T}"/> 进索引）。</para>
    /// </remarks>
    private async Task WriteEntryAsync(SessionEntry stamped, ISessionStore store, CancellationToken ct)
    {
        try
        {
            await WriteSetupFirstAsync(ct).ConfigureAwait(false);   // header → _pendingSetup（顺序不可换）
            await AwaitPendingWritesAsync().ConfigureAwait(false);   // 排队里的写先落地：文件顺序 = 链顺序

            // 写门必须在 AwaitPendingWritesAsync **之后**拿：排队写自己也要拿门，先拿门再等就是死锁（spec §4.15）。
            await _writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await store.AppendAsync(stamped, ct).ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }
        }
        catch (Exception ex) when (!(ex is OperationCanceledException))
        {
            AddWriteFailure(stamped, ex);
            throw;
        }
    }

    /// <summary>把一条已盖章、已进索引的条目排进后台写队列：<see cref="_gate"/> 内启动 <see cref="WriteQueuedAsync"/> 并登记。</summary>
    /// <param name="store">目标存储（调用方已判非 <c>null</c>）。</param>
    /// <param name="stamped">已经盖章、已经在索引里的条目。</param>
    /// <remarks>
    /// <para><b>入队只有这一份实现</b>：<see cref="AppendSync"/> 与 <see cref="AppendWithParentSync"/> 都调它——
    /// 「登记先于启动」只写一遍（spec §4.15）。</para>
    /// <para><b>登记先于启动</b>：<see cref="WriteQueuedAsync"/> 的启动与 <see cref="_pendingWrites"/> 的 Add 在同一把
    /// <see cref="_gate"/> 锁里——否则并发 <see cref="FlushAsync"/> 可能漏等一条已经发出、还没登记的写。锁内没有
    /// <c>await</c>：<c>WriteQueuedAsync</c> 只同步跑到它的第一个 <c>await _writeGate.WaitAsync()</c> 为止。</para>
    /// </remarks>
    private void EnqueueWrite(ISessionStore store, SessionEntry stamped)
    {
        Task write;
        lock (_gate)
        {
            write = WriteQueuedAsync(store, stamped);
            _pendingWrites.Add(write);      // 登记先于启动：与创建同锁（spec §4.15）
        }
    }

    /// <summary>header → <b>按加入顺序</b>写 <see cref="_pendingSetup"/>（规则 ②）。</summary>
    /// <remarks>
    /// <para><b>写在 <see cref="_pendingSetup"/> 里的条目都已经在索引里</b>（它们是排队那一刻 <c>Stamp</c> 过的），
    /// 所以这里只负责落盘，不动索引。</para>
    /// <para><b>只摘掉写成功的那几条</b>：写第 k 条失败时前 k 条已经在盘上，第 k 条留在队里等下次重试。
    /// 一次全清会让失败的那条从内存里消失、盘上也没有——那才是真丢。</para>
    /// <para><b>header 成了就置 <see cref="_headerWritten"/></b>：<see cref="SessionFile"/> 从这一刻起非 null，
    /// 而不是等整个队列写完（盘上确实已经有 header 了）。</para>
    /// <para><b>"文件已建之后 <see cref="_pendingSetup"/> 还非空"只有一种来历</b>：首写时 header 写成功、后续条目失败。
    /// 那时 <see cref="SetSessionName"/> 可能又排进一条写，于是盘上顺序变成"排队的那条先、卡住的 setup 后"——
    /// 后者的 <c>parentId</c> 指向的节点会出现在它之后，读回时被当孤立丢掉。<b>这条不做处理</b>：修它要把
    /// 两条写路径合成一条串行链，代价远大于"两次连续 IO 失败之后丢一条改名"，而重启后以文件为准本来就正确。</para>
    /// <para><b>整批在写门内</b>（P5.5，spec §4.15）：从 header 到 <see cref="_pendingSetup"/> 的每一条都在
    /// <see cref="_writeGate"/> 里写——不是逐条拿门：逐条放门会让别的 <c>store.AppendAsync</c> 插进批中，
    /// "header → setup 按加入顺序"就被拆开了。本方法只在 <see cref="WriteEntryAsync"/>（写门之外，经
    /// <see cref="AppendAsync"/> / <see cref="AppendWithParentAsync"/>）与 <see cref="FlushAsync"/> 里调，不会嵌套拿门。</para>
    /// <para><b>快照 / 写盘 / 摘除三段</b>：队列有两个写者（loop 的 <see cref="AppendAsync"/> 与主线程的
    /// <see cref="SetSessionName"/> / <see cref="AppendSync"/>），所以锁内只做 <c>ToArray()</c> 与 <c>RemoveRange</c>，写盘在锁外
    /// （<b>不许有 <c>lock</c> 跨 <c>await</c></b>）。按索引遍历活列表会在 Add 撞进来时读到半截槽位（<c>null</c>），
    /// 那正是 review 抓到的 <c>ArgumentNullException (entry)</c>。</para>
    /// </remarks>
    private async Task WriteSetupFirstAsync(CancellationToken ct)
    {
        var store = _store!;

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_headerWritten)
            {
                await store.AppendAsync(_header, ct).ConfigureAwait(false);
                _headerWritten = true;
            }

            // 快照在锁里取、写盘在锁外做、摘除再回锁里——三段，<b>没有 lock 跨 await</b>。
            // 快照是必须的：_pendingSetup 有两个写者（loop 的 AppendAsync 与主线程的 SetSessionName / AppendSync），
            // 按索引遍历一份会变的 List 会漏条（Add 把元素插在"已读下标"之前）或读到写了一半的槽位（null）。
            SessionEntry[] batch;
            lock (_gate)
            {
                if (_pendingSetup.Count == 0) return;

                batch = _pendingSetup.ToArray();
            }

            var written = 0;
            try
            {
                for (; written < batch.Length; written++)
                    await store.AppendAsync(batch[written], ct).ConfigureAwait(false);
            }
            finally
            {
                // 摘"已经写成功的那几条"，只从队头摘：写盘期间新 Add 的条目永远排在 batch 之后，不会被误摘。
                if (written > 0)
                {
                    lock (_gate) _pendingSetup.RemoveRange(0, written);
                }
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>等完 <see cref="_pendingWrites"/> 里的每一个，清空队列。</summary>
    /// <remarks>
    /// <para><b>先取快照再清空</b>：清空发生在 <c>await</c> 之前（同一把锁里），所以并发的
    /// <see cref="FlushAsync"/> 不会把同一批任务等两遍；而等待期间新加的写会留给下一次 flush——
    /// 那是对的，它们在这次快照之后才发出。</para>
    /// <para><b>不传 <paramref name="ct"/></b>：这些写已经发出去了，取消它们只会让调用方以为"没写"、
    /// 实际盘上有一半。取消的语义在"要不要发"那一刻，不在"等不等"。</para>
    /// </remarks>
    private async Task AwaitPendingWritesAsync()
    {
        Task[] snapshot;

        lock (_gate)
        {
            if (_pendingWrites.Count == 0) return;

            snapshot = _pendingWrites.ToArray();
            _pendingWrites.Clear();
        }

        await Task.WhenAll(snapshot).ConfigureAwait(false);
    }

    /// <summary>同步成员那条路的后台写：先等写门（<see cref="_writeGate"/>），失败只记诊断。</summary>
    /// <remarks>
    /// <para><b>吞掉异常</b>：<see cref="AppendSync"/> / <see cref="SetSessionName"/> 早就返回了，没有地方能再抛给它；
    /// 能做的只有把"哪一类写失败"记进诊断（不含正文）。任务本身因此不会 fault——<see cref="AwaitPendingWritesAsync"/> 的
    /// <see cref="Task.WhenAll"/> 也就不会被一条失败的排队写炸掉整次 flush。</para>
    /// <para><b>写门</b>（P5.5，spec §4.15）：与 <see cref="WriteEntryAsync"/> 的直接写、<see cref="WriteSetupFirstAsync"/>
    /// 的整批共用同一把 <see cref="_writeGate"/>，同一时刻只有一个 <see cref="ISessionStore.AppendAsync"/> 在跑。</para>
    /// </remarks>
    private async Task WriteQueuedAsync(ISessionStore store, SessionEntry entry)
    {
        try
        {
            await _writeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await store.AppendAsync(entry, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }
        }
        catch (Exception ex) when (!(ex is OperationCanceledException))
        {
            AddWriteFailure(entry, ex);
        }
    }

    /// <summary>一条写失败诊断：条目类型 + 异常类型，<b>不带正文</b>。</summary>
    private void AddWriteFailure(SessionEntry entry, Exception failure)
    {
        AddDiagnostic(
            _store?.Location ?? string.Empty,
            "写 " + entry.GetType().Name + " 失败：" + failure.GetType().Name,
            DiagnosticSeverity.Error);
    }

    /// <summary>把 <see cref="JsonlSessionStore"/> 上次读到的坏行摘要搬进本会话的诊断。</summary>
    /// <remarks>
    /// <para><b>为什么是类型判定</b>：坏行摘要是 <see cref="JsonlSessionStore"/> 的实现细节，
    /// <see cref="ISessionStore"/> 的 6 个成员里没有它（spec §4.3 刻意定的）。要给别的实现留口子就得加第 7 个成员
    /// = 改契约并同步 <c>HostContractTests</c>，不在本阶段。</para>
    /// <para><b>摘要是前 N 条、计数是全量</b>：坏行极多时（&gt; 20）多记一条"还有几条没列出"，
    /// 否则诊断看起来在说"只坏了 20 行"。</para>
    /// <para><b>一条摘要 = 一条诊断</b>：摘要形如 <c>L4: JsonException</c>，已经不含正文（脱敏在 store 那一侧做的）。</para>
    /// </remarks>
    private void ReadSkippedLineDiagnostics()
    {
        if (_store is not JsonlSessionStore jsonl) return;

        var skipped = jsonl.LastSkippedLineCount;
        if (skipped == 0) return;

        var path = jsonl.Location ?? string.Empty;
        var summaries = jsonl.LastSkippedSummaries;

        lock (_gate)
        {
            foreach (var summary in summaries)
                _diagnostics.Add(new ResourceDiagnostic(path, summary, DiagnosticSeverity.Warning));

            if (skipped > summaries.Count)
            {
                _diagnostics.Add(new ResourceDiagnostic(
                    path,
                    "另有 " + (skipped - summaries.Count) + " 行坏行未列出（摘要只留前 " + summaries.Count + " 条）",
                    DiagnosticSeverity.Warning));
            }
        }
    }

    private void AddDiagnostic(string sourcePath, string message, DiagnosticSeverity severity)
    {
        lock (_gate) _diagnostics.Add(new ResourceDiagnostic(sourcePath, message, severity));
    }

    /// <summary>Roles / SearchText 这两个过滤器（只对 <see cref="MessageEntry"/> 生效）。</summary>
    private static bool Matches(HistoryQuery q, SessionEntry entry)
    {
        if (entry is not MessageEntry message) return true;   // 别的 kind 不受这两个过滤器影响

        var body = message.Message;
        if (q.Roles is not null && (body is null || !RoleWanted(q.Roles, body))) return false;

        var search = q.SearchText;
        if (!string.IsNullOrEmpty(search))
        {
            var text = body is null ? string.Empty : TextOf(body);
            if (text.IndexOf(search, StringComparison.OrdinalIgnoreCase) < 0) return false;
        }

        return true;
    }

    /// <summary>消息的角色在不在 <paramref name="roles"/> 里。</summary>
    /// <remarks><see cref="SystemMessage"/> 返回 <c>false</c>：<see cref="MessageRole"/> 只有四档，没有 System
    /// （见 <see cref="HistoryAsync"/> 的 remarks）。<see cref="MessageRole.Custom"/> 目前没有对应的消息类型，
    /// 所以也永远筛不中——两种都是"枚举比消息类型窄"的直接后果，不是漏写。</remarks>
    private static bool RoleWanted(IReadOnlyCollection<MessageRole> roles, Message message)
    {
        MessageRole role;
        switch (message)
        {
            case UserMessage: role = MessageRole.User; break;
            case AssistantMessage: role = MessageRole.Assistant; break;
            case ToolResultMessage: role = MessageRole.ToolResult; break;
            default: return false;
        }

        foreach (var wanted in roles)
        {
            if (wanted == role) return true;
        }

        return false;
    }

    /// <summary>一条消息的正文（<see cref="EntrySerializer.ExtractText"/> 的统一口径）。</summary>
    /// <remarks>assistant / toolResult 的 <c>Content</c> 是 <c>IReadOnlyList&lt;ContentBlock&gt;</c> 而不是
    /// <see cref="MessageContent"/>，包一层 <see cref="MessageContent.From(IReadOnlyList{ContentBlock})"/> 就能复用
    /// 同一段拼接逻辑——文本提取只有一处实现，多写一遍就是两处真相。</remarks>
    private static string TextOf(Message message) => message switch
    {
        UserMessage user => EntrySerializer.ExtractText(user.Content),
        AssistantMessage assistant => EntrySerializer.ExtractText(MessageContent.From(assistant.Content)),
        ToolResultMessage tool => EntrySerializer.ExtractText(MessageContent.From(tool.Content)),
        SystemMessage system => EntrySerializer.ExtractText(system.Content),
        _ => string.Empty,
    };

    /// <summary>两个相对路径是不是同一个文件：分段归一（<c>\</c> → <c>/</c>、空段与 <c>.</c> 去掉）+ 忽略大小写。</summary>
    /// <remarks>
    /// <para><b>不做 <c>..</c> 解析</b>：<see cref="IFileStore"/> 在门口就拒含 <c>..</c> 的路径（<c>28</c> §四），
    /// 这里再写一套解析只会与它漂移。归一的目标是"同一份路径的两种写法"（<c>a//b</c> / <c>a\.\b</c>），
    /// 不是"任意别名"。</para>
    /// <para><b>忽略大小写</b>：存档在 Windows / 多数 Unity 目标上是大小写不敏感的，<c>K.jsonl</c> 与 <c>k.jsonl</c>
    /// 是同一个文件——把"只差大小写"判成不同，就等于放过一次覆盖。代价是极小概率误拒一个"看起来不同"的导出目标，
    /// 换掉"被放弃的分支永久消失"，值。</para>
    /// </remarks>
    private static bool SamePath(string left, string right)
        => string.Equals(NormalizePath(left), NormalizePath(right), StringComparison.OrdinalIgnoreCase);

    private static string NormalizePath(string path)
    {
        var segments = path.Replace('\\', '/').Split('/');
        var kept = new List<string>(segments.Length);

        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment == ".") continue;
            kept.Add(segment);
        }

        return string.Join("/", kept.ToArray());
    }

    private SessionHeader NewHeader() => new SessionHeader
    {
        Version = HeaderVersion,
        Id = _sessionId,
        WorldId = _worldId,
        Key = _key,
        // 与 SessionEntry.TimestampUtcTicks 同口径：Unix 毫秒（plan Ruling 7，20 §2.3 类推）。
        CreatedAtUtcTicks = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        ParentSessionId = null,   // P5.2 没有 fork（spec §4.8）
    };
}
