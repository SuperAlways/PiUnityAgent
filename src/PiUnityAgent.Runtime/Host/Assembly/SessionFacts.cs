using System;
using System.Collections.Generic;
using System.Globalization;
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
//  ② 一条有序写链（Task 14）：header、_pendingSetup（首写之前攒的 setup 条目）与每条 entry 都在同一条链上串行写
//     ——盖章顺序 = 链序 = 磁盘序；
//  ③ 诊断：坏行摘要 + 写失败，两条都**不带正文**（23 附六 的脱敏）。
//
// 六条不能改错的规则：
//  ① **不许调 store.Exists**（裁决 9）：它是同步属性，逐 append 问它就把 Ruling 8 的"一生一问"退回"每次都等盘"。
//     文件在不在由 _headerWritten 自己记——那是"我写过 header"这个事实，比问盘更硬。
//  ② **首写顺序不可换**：header → _pendingSetup（按盖章序号）→ 触发落盘的那条（spec §4.2 的 ②③④）。
//     换顺序会让 parentId 指向后面才写的节点，读回时那条链被判孤立。
//  ③ **AppendAsync 落盘失败的那条不进索引**（§4.2 末）：它先盖章进索引（让并发写者拿到正确的父），
//     写盘失败时用 EntryIndex.RemoveIfLeaf 回滚；RemoveIfLeaf 返回 false（已有更晚盖章）时留在索引，属双故障残余。
//     "索引先更新、落盘后到"的同步追加（AppendSync，含 SetSessionName）与显式父追加（AppendWithParentSync /
//     AppendWithParentAsync，P5.6：AppendFreshAt 一次加锁做完）失败**不回退**索引，只记诊断（§7.7）；
//     AppendWithParentAsync 的异常照常上抛（D-326）。
//  ④ **方法体里不许 .GetAwaiter().GetResult()**（反目标 §2.3 第三条）：AppendSync / SetSessionName 只入链，
//     不阻塞等 IO，也**不等在飞的追加**。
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
/// <para><b>一条有序写链</b>（Task 14）：所有 <see cref="ISessionStore.AppendAsync"/>——header、<see cref="_pendingSetup"/>
/// 的补写、以及每条 entry——都在同一条串行链（<see cref="_writeChain"/>）上按<b>盖章顺序</b>依次执行：
/// <b>盖章顺序 = 链序 = 磁盘序</b>。盖章 + 进索引 + 入链 / 入 <see cref="_pendingSetup"/> 由一把临界区锁
/// （<see cref="_orderGate"/>）包住，锁内<b>没有 await</b>（同步完成的 store 会在同一线程上把这次写做完；真让出时续体跑在线程池，
/// 而且从不持锁等它）。并发的 <see cref="AppendAsync"/>
/// 各自在锁内拿到当时的 leaf 当父并推进 leaf，所以不会再有两条从同一个旧 leaf 分叉（P5.8 Finding 1 的根因），
/// 也不再需要拿一把「追加门」把整段 IO 串起来。</para>
/// <para><b>同步追加不等在飞追加</b>：<see cref="AppendSync"/> / <see cref="AppendWithParentSync"/> 与 <see cref="AppendAsync"/>
/// 共用同一把 <see cref="_orderGate"/>：在飞条目在盖章那一刻就已经进了索引、leaf 也已经推到它，所以同步追加直接接在它后面，
/// 只入链就返回（<b>不等任何 IO、也不等前一条写完</b>）。等链的是 <see cref="FlushAsync"/>。</para>
/// <para><b>线程</b>：<see cref="_diagnostics"/> 由 <see cref="_gate"/> 保护；<see cref="_pendingSetup"/>、<see cref="_writeChain"/>、
/// <see cref="_stampSeq"/>、<see cref="_headerWritten"/> 由 <see cref="_orderGate"/> 保护（<see cref="SetSessionName"/> 在主线程、
/// 与 loop 的 <see cref="AppendAsync"/> 并发，P5.4）。索引自持一把锁；本类对它的额外规矩是<b>改名必须走
/// <see cref="EntryIndex.AppendFresh{T}"/></b>，把"盖章 + 进索引"压进一次加锁。<b>锁序</b>：<see cref="_orderGate"/> →
/// <c>EntryIndex._gate</c> / <see cref="_gate"/>，反向一律不成立（<see cref="_gate"/> 只护诊断，从不回头拿别的锁）。</para>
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

    // 诊断（写失败 / 坏行 / header 与请求的 key 不一致）会跨线程碰它。
    private readonly object _gate = new object();
    private readonly List<ResourceDiagnostic> _diagnostics = new List<ResourceDiagnostic>();

    // 写序门（Task 14）：盖章 + 进索引 + 决定入链 / 入 _pendingSetup；锁内没有 await（不持锁等任何 IO）。
    // 同时护 _writeChain / _stampSeq / _pendingSetup / _headerWritten（它们只在锁内或链上的 unit 里改）。
    private readonly object _orderGate = new object();

    // 有序写链的链尾：每次入链都把新 unit 接在 _writeChain 后面（EnqueueChainLocked，调用方须持 _orderGate）。
    private Task _writeChain = Task.CompletedTask;

    // 盖章序号：锁内单调递增。它同时是印章顺序、链的入队顺序与 _pendingSetup 的补写顺序——三者必须一致。
    private long _stampSeq;

    // 首写之前攒下的 setup 条目（改名 / 用量 / 思考档位 / 自定义……）连同盖章序号：等首条对话时按序号一起写（§4.2 的"不能省"）。
    // 由 _orderGate 保护：两个写者——loop 的 AppendAsync（池线程）与主线程的 SetSessionName（P5.4 起可并发）。
    private readonly List<(long Seq, SessionEntry Entry)> _pendingSetup = new List<(long Seq, SessionEntry)>();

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

        lock (_orderGate)
        {
            if (_headerWritten || _pendingSetup.Count > 0)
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
        lock (_orderGate) _headerWritten = true;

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

    /// <summary>轮转换段（P6 spec §4.12）：主档已归档校验并删除之后，把内存状态重置为一个全新的段。</summary>
    /// <remarks>
    /// <para><b>为什么在这里而不是 <c>SessionRotation</c></b>：<c>_sessionId</c> / <c>_header</c> / <c>_index</c> /
    /// <c>_headerWritten</c> / <c>_pendingSetup</c> 全部是 <see cref="SessionFacts"/> 的私有状态，且必须与
    /// <see cref="_orderGate"/> 的锁序一致——只有本类知道怎么安全地换。</para>
    /// <para><b>换什么</b>：新 <see cref="SessionId"/> + 新 <see cref="Header"/>（旧 header 已随归档封存）、空索引、
    /// <c>_headerWritten = false</c>（下次首条对话重新懒创建主档）、清空 <see cref="_pendingSetup"/> 与恢复计数。
    /// <see cref="_stampSeq"/> 不复位（只增不减，写链上的序号语义不变）。</para>
    /// </remarks>
    internal void ResetAfterRotation()
    {
        lock (_orderGate)
        {
            _sessionId = Guid.NewGuid().ToString("N");
            _header = NewHeader();
            _index = new EntryIndex(Array.Empty<SessionEntry>());
            _headerWritten = false;
            _pendingSetup.Clear();
        }

        Volatile.Write(ref _restoredEntryCount, 0);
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
    internal string? SessionFile
    {
        get
        {
            lock (_orderGate) return _headerWritten ? _store?.Location : null;
        }
    }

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

    /// <summary>追加一条会话条目：<b>首条对话时懒创建文件</b>；盖章 + 进索引在写序门内一次做完，落盘走有序写链，
    /// <b>写盘失败</b>时把刚盖的条目从索引里回滚掉（规则 ③）。</summary>
    /// <param name="entry">还没填 <c>Id</c> / <c>ParentId</c> / <c>TimestampUtcTicks</c> 的条目（本方法负责 Stamp）。</param>
    /// <param name="ct">取消。开头检查一次；写盘那一段也传给它。已进索引的条目在失败（含取消）时回滚。</param>
    /// <returns><b>盖过章的那一条</b>（id / parentId / 时间已填）——调用方要用 id 才能引用它（P5.4 的事件与预写日志）。</returns>
    /// <remarks>
    /// <para><b>三条路</b>（spec §4.2 的判定树）：</para>
    /// <list type="bullet">
    /// <item><b>没有 store</b> → 只进索引（非对话条目另进 <see cref="_pendingSetup"/>）。没有 IO 可失败。</item>
    /// <item><b>不是对话 且 文件还没建</b> → 只进索引与 <see cref="_pendingSetup"/>（懒创建：不建空文件）。</item>
    /// <item><b>其余</b>（是对话，或文件已建）→ 入链：header → <see cref="_pendingSetup"/>（按盖章序）→ 这一条依次落盘。</item>
    /// </list>
    /// <para><b>为什么先盖章进索引、失败再回滚</b>：并发的写者必须在同一把 <see cref="_orderGate"/> 里看到这条已盖章的
    /// leaf 并接在它后面（否则两条并发追加会从同一个旧 leaf 分叉，P5.8 Finding 1）；写盘失败（含取消）时
    /// <see cref="EntryIndex.RemoveIfLeaf"/> 把它摘掉、leaf 退回它的父。若期间已有更晚盖章的条目（它已不在 leaf 位上），
    /// <c>RemoveIfLeaf</c> 返回 <c>false</c>、条目留在索引——属「两次故障叠在一起」的残余，不会再拆别人。
    /// 失败照常抛给调用方（loop 要把失败告诉玩家）；非取消的失败另记一条不带正文的诊断（取消不记）。</para>
    /// <para><b>为什么对话的判据是 user / assistant</b>（而不是"任意 message"）：<c>toolResult</c> 必然跟在一条
    /// 带 <c>toolCall</c> 的 assistant 后面，单独出现是不可能的路径；判据窄一点更好测。
    /// 判据本身在 <see cref="EntryIndex.IsConversation"/>——一处定义，两处用。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> 为 <c>null</c>。</exception>
    internal async Task<SessionEntry> AppendAsync(SessionEntry entry, CancellationToken ct)
    {
        if (entry is null) throw new ArgumentNullException(nameof(entry));
        ct.ThrowIfCancellationRequested();

        SessionEntry stamped;
        Task writeTask;
        lock (_orderGate)
        {
            // 盖章与进索引必须在同一个临界区：分两次加锁的话，两次之间别的写者会从同一个旧 leaf 取父（Finding 1）。
            stamped = _index.AppendFresh(entry);
            var seq = ++_stampSeq;
            var store = _store;

            // 没有 store：没有 IO 可失败，"索引 + 内存队列"就是全部（P5.1 的 Store=null 合法状态）。
            if (store is null)
            {
                if (!EntryIndex.IsConversation(stamped)) _pendingSetup.Add((seq, stamped));
                return stamped;
            }

            // 懒创建期里的非对话条目：只排队（G6：没有对话就不建文件）。
            if (!_headerWritten && !EntryIndex.IsConversation(stamped))
            {
                _pendingSetup.Add((seq, stamped));
                return stamped;
            }

            writeTask = EnqueueChainLocked(() => WriteUnitAsync(store, seq, stamped, ct, rethrow: true));
        }

        try
        {
            await writeTask.ConfigureAwait(false);
            return stamped;
        }
        catch
        {
            // 含 OCE：写盘没成，这条不该留在索引里（规则 ③）。OCE 不记诊断——WriteUnitAsync 只记非 OCE。
            // 若已有更晚盖章的条目（它已不在 leaf 位）→ RemoveIfLeaf 返回 false，条目留在索引（双故障残余，见 remarks）。
            _index.RemoveIfLeaf(stamped.Id);
            throw;
        }
    }

    /// <summary>同步成员的追加：<b>立刻进索引</b>（盖章 + 进索引一次加锁），写盘排进有序写链（<b>不等 IO，也不等在飞追加</b>）。</summary>
    /// <param name="entry">还没填 <c>Id</c> / <c>ParentId</c> / <c>TimestampUtcTicks</c> 的条目（本方法负责 Stamp）。</param>
    /// <returns><b>盖过章、且已经在索引里的那一条</b>（id / parentId / 时间已填）——调用方要用 id 才能引用它。</returns>
    /// <remarks>
    /// <para><b>与 <see cref="AppendAsync"/> 分工</b>：控制面（<see cref="SetSessionName"/>、<c>SetModel</c>、
    /// <c>SetThinkingLevel</c>、<c>AppendEntry</c>）是同步成员，没有 await 可用，但「应用成功必须同时落 entry」
    /// （spec §4.15）：所以走这条同步路——<see cref="EntryIndex.AppendFresh{T}"/> 把"取 leaf → 发号 → 进索引 →
    /// 推进 leaf"压进一次加锁（内存立刻可见），写盘交给有序写链上的 unit 完成。
    /// 失败不回退索引，只记诊断（§7.7）。</para>
    /// <para><b>不等在飞追加</b>（Task 14）：在飞的 <see cref="AppendAsync"/> 在写序门里<b>已经</b>盖过章、进过索引、推过 leaf，
    /// 所以这里在同一把锁里盖章就自然接在它后面（父 = 当时的 leaf），只入链就返回——主线程不会被前一条的 IO 堵住。
    /// 链上先入队的先写，落盘顺序仍是盖章顺序（同步／异步不再分叉）。</para>
    /// <para><b>懒创建口径与 <see cref="SetSessionName"/> 同款</b>：没有 store 或 <c>!_headerWritten</c> 时只进
    /// <see cref="_pendingSetup"/>（G6：没有对话就不建文件），等首条对话一起写（T49）。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> 为 <c>null</c>。</exception>
    internal SessionEntry AppendSync(SessionEntry entry)
    {
        if (entry is null) throw new ArgumentNullException(nameof(entry));

        lock (_orderGate)
        {
            // 盖章与进索引必须一次做完（AppendFresh）：分两次加锁的话，两次之间 loop 可能追加一条消息——
            // 那条消息的 parentId 与这次追加相同、却排在它之后，于是从 leaf 往回走的父链上再也没有它（D-282 的并发版）。
            var stamped = _index.AppendFresh(entry);   // 立刻可见
            var seq = ++_stampSeq;
            var store = _store;
            if (store is null || !_headerWritten)
            {
                _pendingSetup.Add((seq, stamped));
                return stamped;
            }

            // 后台 unit 自己记诊断、不抛（没人在等它）；链上的顺序就是这里的入队顺序（= 盖章顺序）。
            EnqueueChainLocked(() => WriteUnitAsync(store, seq, stamped, CancellationToken.None, rethrow: false));
            return stamped;
        }
    }

    /// <summary>按<b>显式父</b>追加一条会话条目：索引立刻可见（并推进 leaf），落盘走与 <see cref="AppendAsync"/> 相同的
    /// 有序写链。</summary>
    /// <param name="parentId">新条目的父 id；<b>必须在索引里</b>（否则抛 <see cref="ArgumentException"/>，先于任何写盘）。</param>
    /// <param name="entry">还没填 <c>Id</c> / <c>ParentId</c> / <c>TimestampUtcTicks</c> 的条目（本方法负责 Stamp）。</param>
    /// <param name="ct">取消。开头检查一次；写盘那一段也传给它。已经进索引的条目不撤回。</param>
    /// <returns><b>盖过章、且已经在索引里的那一条</b>（<c>ParentId == parentId</c>）——调用方要用 id 才能引用它。</returns>
    /// <remarks>
    /// <para><b>与 <see cref="AppendAsync"/> 的区别只有三处</b>：① 父由调用方显式给出，盖章 + 进索引 + 推进 leaf
    /// 由 <see cref="EntryIndex.AppendFreshAt{T}"/> 在<b>一次加锁</b>里做完；② 索引<b>先于落盘</b>可见；
    /// ③ <b>写失败不回滚</b>（D-326）：异常原样上抛，已盖章的条目仍留在索引里。</para>
    /// <para><b>写失败</b>：非取消的失败只记 <see cref="AddWriteFailure"/> 那条诊断（§7.7）并把异常原样抛给调用方
    /// （导航随之停下）；<b>已盖章的条目仍留在索引里</b>、不回退——与 <see cref="AppendSync"/> 同一取舍（spec §4.12 要求先
    /// <c>AppendFreshAt</c> 再落盘）。</para>
    /// <para><b>写路径完全共用</b>：没有 store、或文件未建且不是对话时只进 <see cref="_pendingSetup"/>（不建空文件）；
    /// 否则入有序写链（<see cref="EnqueueChainLocked"/> + <see cref="WriteUnitAsync"/>），与 <see cref="AppendAsync"/>
    /// 同一条链、同一份 unit 实现，只是 <c>rethrow: true</c> 的失败由这里照常上抛。</para>
    /// <para><b>方法体里不许 <c>.GetAwaiter().GetResult()</c></b>（规则 ④）：这里是真异步，落盘失败原样抛给调用方。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> 或 <paramref name="parentId"/> 为 <c>null</c>。</exception>
    /// <exception cref="ArgumentException"><paramref name="parentId"/> 不在索引里。</exception>
    internal async Task<SessionEntry> AppendWithParentAsync(string parentId, SessionEntry entry, CancellationToken ct)
    {
        if (entry is null) throw new ArgumentNullException(nameof(entry));
        ct.ThrowIfCancellationRequested();

        SessionEntry stamped;
        Task writeTask;
        lock (_orderGate)
        {
            // 父不存在在 AppendFreshAt 里就抛（先于任何写盘）；成功则盖章 + 进索引 + 推 leaf 一次做完。
            stamped = _index.AppendFreshAt(parentId, entry);
            var seq = ++_stampSeq;
            var store = _store;

            if (store is null)
            {
                _pendingSetup.Add((seq, stamped));
                return stamped;
            }

            // 懒创建期里的非对话条目：只排队（G6：没有对话就不建文件）。
            if (!_headerWritten && !EntryIndex.IsConversation(stamped))
            {
                _pendingSetup.Add((seq, stamped));
                return stamped;
            }

            writeTask = EnqueueChainLocked(() => WriteUnitAsync(store, seq, stamped, ct, rethrow: true));
        }

        // 失败不回滚（D-326）：条目已经盖章进了索引，异常照常上抛给调用方（导航随之停下）。
        await writeTask.ConfigureAwait(false);
        return stamped;
    }

    /// <summary>按<b>显式父</b>同步追加：<b>立刻进索引</b>（盖章 + 进索引 + 推 leaf 一次加锁），写盘排进有序写链
    /// （<b>不等 IO，也不等在飞追加</b>）。</summary>
    /// <param name="parentId">新条目的父 id；<b>必须在索引里</b>（否则抛 <see cref="ArgumentException"/>）。</param>
    /// <param name="entry">还没填 <c>Id</c> / <c>ParentId</c> / <c>TimestampUtcTicks</c> 的条目（本方法负责 Stamp）。</param>
    /// <returns><b>盖过章、且已经在索引里的那一条</b>（<c>ParentId == parentId</c>）。</returns>
    /// <remarks>
    /// <para><b>形状同 <see cref="AppendSync"/></b>，只把 <see cref="EntryIndex.AppendFresh{T}"/>（父 = 当时的 leaf）换成
    /// <see cref="EntryIndex.AppendFreshAt{T}"/>（父 = <paramref name="parentId"/>）：父链不再是"接在 leaf 后面"，
    /// 但 leaf 仍推进到新条目（导航落盘 / 给历史节点起名的场景）。</para>
    /// <para><b>懒创建口径同 <see cref="AppendSync"/></b>：没有 store 或 <c>!_headerWritten</c> 时只进
    /// <see cref="_pendingSetup"/>（G6），等首条对话一起写；否则把 unit 接进有序写链（<see cref="EnqueueChainLocked"/>，
    /// 与 <see cref="AppendSync"/> 同一份入链实现，<c>rethrow: false</c>：失败只记诊断）。
    /// 失败不回退索引，只记诊断（§7.7）。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> 或 <paramref name="parentId"/> 为 <c>null</c>。</exception>
    /// <exception cref="ArgumentException"><paramref name="parentId"/> 不在索引里。</exception>
    internal SessionEntry AppendWithParentSync(string parentId, SessionEntry entry)
    {
        if (entry is null) throw new ArgumentNullException(nameof(entry));

        lock (_orderGate)
        {
            // 与 AppendSync 同理：盖章 + 进索引必须一次做完（AppendFreshAt），中间不留缝。
            var stamped = _index.AppendFreshAt(parentId, entry);   // 立刻可见
            var seq = ++_stampSeq;
            var store = _store;
            if (store is null || !_headerWritten)
            {
                _pendingSetup.Add((seq, stamped));
                return stamped;
            }

            EnqueueChainLocked(() => WriteUnitAsync(store, seq, stamped, CancellationToken.None, rethrow: false));
            return stamped;
        }
    }

    /// <summary>改名：追加一条 <see cref="SessionInfoEntry"/>。<b>同步</b>（<c>19</c> L624 冻结）。</summary>
    /// <param name="name">新名字；<c>null</c> = 清空名字。</param>
    /// <remarks>
    /// <para><b>先更索引、后落盘</b>（§4.7）：<see cref="SessionName"/> 要立刻可见，同步成员也不能等 IO。
    /// 文件还没建时只排进 <see cref="_pendingSetup"/>，等首条对话一起写（T20：既不建空文件、也不丢名字）。</para>
    /// <para><b>走 <see cref="AppendSync"/></b>（P5.5 / Task 14）：文件已建时把写作为 unit 接进有序写链
    /// （<see cref="EnqueueChainLocked"/>），由 <see cref="FlushAsync"/> 统一等链尾；不入链前不等任何 IO、也不等在飞追加。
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
    /// <para><b>P6 轮转分页（归档 <c>&lt;name&gt;.&lt;n&gt;.archive.jsonl</c>）</b>：段序（旧→新）= 归档 <c>n</c> 小→大
    /// （<c>k.1</c> 是最早归档的一段，<c>n</c> 越大越新）→ 主档（当前 <c>_index.Path</c>）。每段内部仍是该段的
    /// 当前分支（旧→新）。<c>Backward</c> 从主档往最新归档（<c>n</c> 大）再往最旧归档（<c>n</c> 小）翻；
    /// <c>Forward</c> 从最旧归档根端往新翻。归档按需读（游标在主档 / 主档够翻时不碰归档文件）；
    /// 游标先在主档分支找，再按 <c>n</c> 降序在各归档分支找。</para>
    /// <para><b><see cref="MessageRole"/> 只有 4 档</b>（User / Assistant / ToolResult / Custom），<b>没有 System</b>：
    /// 一旦给了 <c>Roles</c>，<see cref="SystemMessage"/> 条目就筛不中——它的角色在枚举里没有对应值。
    /// 要系统消息就不要传 <c>Roles</c>。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="q"/> 为 <c>null</c>。</exception>
    /// <exception cref="ArgumentException"><see cref="HistoryQuery.Cursor"/> 指向的条目不在<b>当前分支</b>上
    /// （含被放弃的分支、被丢掉的孤立条目、别的会话的 id）。</exception>
    internal async Task<HistoryPage> HistoryAsync(HistoryQuery q, CancellationToken ct)
    {
        if (q is null) throw new ArgumentNullException(nameof(q));
        ct.ThrowIfCancellationRequested();

        var limit = q.Limit <= 0 ? 1 : q.Limit;   // §4.6：<= 0 视为 1；不设上限（都在内存里）
        var backward = q.Direction == HistoryDirection.Backward;

        // 段序（旧→新）：归档 n 小→大 → 主档。k.1 是最早归档的一段（第一次轮转写出的那份），n 越大内容越新。
        var segments = new List<HistorySegment>();
        var files = _files;
        var location = _store?.Location;
        if (files is not null && !string.IsNullOrEmpty(location))
        {
            var slash = location!.LastIndexOf('/');
            var dir = slash >= 0 ? location.Substring(0, slash) : string.Empty;
            var fileName = slash >= 0 ? location.Substring(slash + 1) : location;
            var stem = fileName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
                ? fileName.Substring(0, fileName.Length - ".jsonl".Length)
                : fileName;

            var listed = await files.ListFilesAsync(dir, stem + ".*.archive.jsonl", ct).ConfigureAwait(false);
            var archives = new List<(int N, string Rel)>();
            foreach (var rel in listed)
            {
                var n = ParseArchiveIndex(rel, stem);
                if (n is int value) archives.Add((value, rel));
            }

            archives.Sort((a, b) => a.N.CompareTo(b.N));   // 旧→新：n 小（最早归档）在前
            foreach (var archive in archives) segments.Add(HistorySegment.Archive(files, archive.Rel));
        }

        // Path 每次 get 都重走父链（索引有意不缓存），所以取一次快照——遍历一份会变的列表，
        // "数第 n 条"和"写第 n 条"就会对不上。
        var mainIndex = _index;
        segments.Add(HistorySegment.Main(mainIndex, mainIndex.Path));

        // 起点：Cursor == null → Backward 从主档 leaf 端（主档空则自然落到最新归档尾端）、Forward 从最旧段根端。
        var startSegment = backward ? segments.Count - 1 : 0;
        var startPosition = 0;
        var fromTail = q.Cursor is null;

        if (q.Cursor is not null)
        {
            // 游标定位：先主档（最后一段），找不到再按 n 降序（最新归档 → 最旧归档）逐段找。
            var foundSegment = -1;
            var foundPosition = -1;
            for (var s = segments.Count - 1; s >= 0 && foundSegment < 0; s--)
            {
                var branch = await segments[s].GetBranchAsync(ct).ConfigureAwait(false);
                for (var i = 0; i < branch.Count; i++)
                {
                    if (!string.Equals(branch[i].Id, q.Cursor, StringComparison.Ordinal)) continue;
                    foundSegment = s;
                    foundPosition = i;
                    break;
                }
            }

            // 游标不在任何一段的当前分支上 = 调用方拿了一个被放弃分支 / 孤立条目 / 别的会话的 id：
            // 继续翻只会给出无关的一页，明确抛出来比静默瞎翻便宜。
            if (foundSegment < 0)
                throw new ArgumentException("游标指向的条目不在当前分支上：" + q.Cursor, nameof(q));

            startSegment = foundSegment;
            startPosition = backward ? foundPosition - 1 : foundPosition + 1;
        }

        var picked = new List<SessionEntry>(limit);
        var hasMore = false;

        if (backward)
        {
            for (var s = startSegment; s >= 0 && !hasMore; s--)
            {
                var branch = await segments[s].GetBranchAsync(ct).ConfigureAwait(false);
                var wanted = await segments[s].GetWantedAsync(q, ct).ConfigureAwait(false);

                var from = s == startSegment && !fromTail ? startPosition : branch.Count - 1;
                for (var i = from; i >= 0; i--)
                {
                    if (!wanted.Contains(branch[i].Id)) continue;
                    if (picked.Count == limit) { hasMore = true; break; }

                    picked.Add(branch[i]);
                }
            }

            picked.Reverse();   // 取的时候是新→旧，交出去要旧→新
        }
        else
        {
            for (var s = startSegment; s < segments.Count && !hasMore; s++)
            {
                var branch = await segments[s].GetBranchAsync(ct).ConfigureAwait(false);
                var wanted = await segments[s].GetWantedAsync(q, ct).ConfigureAwait(false);

                var from = s == startSegment ? startPosition : 0;
                for (var i = from; i < branch.Count; i++)
                {
                    if (!wanted.Contains(branch[i].Id)) continue;
                    if (picked.Count == limit) { hasMore = true; break; }

                    picked.Add(branch[i]);
                }
            }
        }

        // 按取值方向的最后一条：Backward 反转后最旧的在 [0]，Forward 最新的在末尾。
        // 没有更多 → null（§4.6）：末页还给 id 会骗调用方再翻一次。
        var nextCursor = !hasMore || picked.Count == 0
            ? null
            : backward ? picked[0].Id : picked[picked.Count - 1].Id;

        return new HistoryPage(picked, nextCursor, hasMore);
    }

    /// <summary>从一个归档文件名里解析轮转序号 <c>n</c>（<c>&lt;stem&gt;.&lt;n&gt;.archive.jsonl</c>，只认正整数）；解析不出 → <c>null</c>。</summary>
    private static int? ParseArchiveIndex(string relativePath, string stem)
    {
        if (string.IsNullOrEmpty(relativePath)) return null;

        var slash = relativePath.LastIndexOf('/');
        var name = slash >= 0 ? relativePath.Substring(slash + 1) : relativePath;
        const string suffix = ".archive.jsonl";
        if (name.Length <= suffix.Length || !name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return null;

        var core = name.Substring(0, name.Length - suffix.Length);   // <stem>.<n>
        var prefix = stem + ".";
        if (core.Length <= prefix.Length || !core.StartsWith(prefix, StringComparison.Ordinal)) return null;

        var digits = core.Substring(prefix.Length);
        foreach (var c in digits)
        {
            if (c < '0' || c > '9') return null;
        }

        if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n <= 0) return null;
        return n;
    }

    /// <summary>历史分页的一段（归档或主档）：归档按需读（只有翻到 / 找游标 / 判 <c>HasMore</c> 才读文件）。</summary>
    private sealed class HistorySegment
    {
        private readonly IFileStore? _files;
        private readonly string? _archiveRel;
        private bool _loadAttempted;
        private EntryIndex? _index;
        private IReadOnlyList<SessionEntry> _branch;
        private HashSet<string>? _wanted;

        private HistorySegment(
            IFileStore? files, string? archiveRel, bool loaded, EntryIndex? index, IReadOnlyList<SessionEntry> branch)
        {
            _files = files;
            _archiveRel = archiveRel;
            _loadAttempted = loaded;
            _index = index;
            _branch = branch;
        }

        /// <summary>主档段：分支是调用方在入口处取的 <see cref="EntryIndex.Path"/> 快照（旧→新）。</summary>
        internal static HistorySegment Main(EntryIndex index, IReadOnlyList<SessionEntry> branch)
            => new HistorySegment(null, null, loaded: true, index, branch);

        /// <summary>归档段：第一次被用到时才读文件、解析、建索引。</summary>
        internal static HistorySegment Archive(IFileStore files, string archiveRel)
            => new HistorySegment(files, archiveRel, loaded: false, null, Array.Empty<SessionEntry>());

        /// <summary>该段当前分支（旧→新）：归档尚未加载则先加载（文件不存在 / 读失败? 只有不存在 → 空段）。</summary>
        internal async Task<IReadOnlyList<SessionEntry>> GetBranchAsync(CancellationToken ct)
        {
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            return _branch;
        }

        /// <summary>该段对 <paramref name="q"/> 过滤后留下的条目 id 集（Kinds 交给该段索引的 <see cref="EntryIndex.Tail"/>，Roles / SearchText 走 <see cref="Matches"/>）。</summary>
        internal async Task<HashSet<string>> GetWantedAsync(HistoryQuery q, CancellationToken ct)
        {
            if (_wanted is not null) return _wanted;

            var index = await EnsureLoadedAsync(ct).ConfigureAwait(false);
            var wanted = new HashSet<string>(StringComparer.Ordinal);
            if (index is not null)
            {
                // Kinds 由索引判（它才有类型模式的 11 路判别），拿回 id 集合，再与分支求交。
                var kindOk = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entry in q.Kinds is null ? index.Tail(int.MaxValue, null) : index.Tail(int.MaxValue, q.Kinds))
                    kindOk.Add(entry.Id);

                foreach (var entry in _branch)
                {
                    if (!kindOk.Contains(entry.Id)) continue;
                    if (!Matches(q, entry)) continue;

                    wanted.Add(entry.Id);
                }
            }

            _wanted = wanted;
            return wanted;
        }

        private async Task<EntryIndex?> EnsureLoadedAsync(CancellationToken ct)
        {
            if (_loadAttempted) return _index;
            _loadAttempted = true;

            var text = await _files!.ReadAllTextAsync(_archiveRel!, ct).ConfigureAwait(false);
            if (text is null) return null;   // 归档文件不见了：当空段处理（不让整页翻不出来）

            var entries = new List<SessionEntry>();
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Length > 0 && raw[raw.Length - 1] == '\r' ? raw.Substring(0, raw.Length - 1) : raw;
                if (line.Length == 0) continue;
                if (EntrySerializer.TryDeserialize(line, out _) is SessionEntry entry) entries.Add(entry);
            }

            _index = new EntryIndex(entries);
            _branch = _index.Path;
            return _index;
        }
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

    /// <summary>把已写的都刷到物理介质：等完有序写链的链尾（必要时先把卡住的 <see cref="_pendingSetup"/> 入链），再 <see cref="ISessionStore.FlushAsync"/>。</summary>
    /// <param name="ct">取消。已经入链的写不再撤回；取消在等完链尾之后检查一次。</param>
    /// <remarks>
    /// <para><b>不建文件</b>：一遍都没落过盘时直接返回。flush 是"把已有内容推下去"，不是"把会话变成有文件"
    /// ——后者会绕过懒创建（G6）。</para>
    /// <para><b>先把卡住的 <see cref="_pendingSetup"/> 入链</b>：<c>_headerWritten</c> 已为真而
    /// <see cref="_pendingSetup"/> 还非空（懒创建窗口里并发改名时 header 还在写，或首写中途 header 成功、后续条目失败），
    /// 那些条目就只在内存里。这里把"只补写 pending 的 unit"（<see cref="DrainOnlyAsync"/>）接在链尾；
    /// 它失败只记诊断不抛，剩余条目留在队里等下次 unit / flush 再试。只有在 header 已经写出去时才补——
    /// 否则就是"flush 造出一个空文件"。</para>
    /// <para><b>等链尾</b>：锁内取此刻的 <see cref="_writeChain"/> 当尾；之后新入链的写留给下一次 flush
    /// （与旧实现"先快照再清空"的语义一致）。链上某条 <c>rethrow: true</c> 的写失败<b>已经</b>抛给它的调用方并记了诊断，
    /// flush 只等它走完、不重抛旧账——否则「Append 失败之后正常关会话」会被一条旧失败炸掉
    /// （<c>AgentSession.DisposeAsync</c> 把 flush 异常当关闭失败，见 T54）。</para>
    /// </remarks>
    internal async Task FlushAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var store = _store;
        if (store is null) return;   // 内存会话：没有可刷的东西

        Task tail;
        lock (_orderGate)
        {
            if (_headerWritten && _pendingSetup.Count > 0)
                EnqueueChainLocked(() => DrainOnlyAsync(store, CancellationToken.None));
            tail = _writeChain;
        }

        try
        {
            await tail.ConfigureAwait(false);
        }
        catch
        {
            // 链上先前那条写的失败已经抛给它的调用方 + 记过诊断；flush 只负责等链走完（见 remarks）。
        }

        ct.ThrowIfCancellationRequested();

        lock (_orderGate)
        {
            if (!_headerWritten) return;   // 一遍都没落过盘：没有文件可 flush
        }

        await store.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>幂等（重复调用不抛）：放掉引用、清掉队列，<b>不 await 任何东西</b>。</summary>
    /// <remarks>
    /// <para><b>flush 不在这里</b>（spec §5 表第 5 行）：<c>Dispose</c> 是同步的（P5.1 已 review 过的形状），
    /// 而"等所有写在飞"必须 await。关闭五步的第 ③ 步与 <c>AgentSession.DisposeAsync</c> 先
    /// <see cref="FlushAsync"/>、再 Dispose——顺序反了就是丢最后几条。</para>
    /// <para><b>清 <see cref="_pendingSetup"/> 只是放引用</b>：已经入链的 unit 照常完成（它们捕获异常并记诊断，
    /// 或把异常交回给还在等的调用方），这里不给"调用 Dispose 之后的写"再挂进队列。</para>
    /// </remarks>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _store = null;

        lock (_orderGate) _pendingSetup.Clear();
        lock (_gate) _diagnostics.Clear();
    }

    /// <summary>把 <paramref name="write"/> 接在有序写链的链尾，返回这个 unit 的任务（它就是新的链尾）。<b>调用方必须持 <see cref="_orderGate"/></b>。</summary>
    /// <param name="write">这个 unit 要做的写（header / pending / 这一条）。</param>
    /// <returns>这个 unit 的 <see cref="Task"/>：失败时它会 fault，调用方（<see cref="AppendAsync"/> / <see cref="AppendWithParentAsync"/>）
    /// 据它回滚 / 上抛；下一条 unit 会吞掉前一条的失败继续走。</returns>
    /// <remarks>
    /// <para><b>盖章与入链在同一把 <see cref="_orderGate"/> 里</b>：锁内入链的顺序就是盖章序，也就是磁盘序（Task 14）。
    /// 「登记先于启动」的旧问题因此消失——链尾在锁内就换成了这个 unit，<see cref="FlushAsync"/> 取的也是锁内的链尾。</para>
    /// <para>锁内没有 <c>await</c>：<see cref="RunAfterAsync"/> 只同步跑到第一个真异步点（前一条未完成，或 store 的写让出）
    /// 就返回一个未完成的 <see cref="Task"/>。</para>
    /// </remarks>
    private Task EnqueueChainLocked(Func<Task> write)
    {
        var previous = _writeChain;
        var next = RunAfterAsync(previous, write);
        _writeChain = next;
        return next;
    }

    /// <summary>等前一条 unit 走完（不管它成功还是失败），再执行这一条。<b>前一条失败不阻断链</b>。</summary>
    /// <param name="previous">链上前一条 unit（可能是已完成的 <see cref="Task.CompletedTask"/>）。</param>
    /// <param name="write">这一条要做的写。</param>
    private static async Task RunAfterAsync(Task previous, Func<Task> write)
    {
        try
        {
            await previous.ConfigureAwait(false);
        }
        catch
        {
            // 前一条 unit 的失败已经交给它的调用方（rethrow:true）或记了诊断（rethrow:false）；链继续。
        }

        await write().ConfigureAwait(false);
    }

    /// <summary>链上的一个写 unit：header → <see cref="_pendingSetup"/>（序号小于 <paramref name="seq"/> 的）→ 这一条本身。</summary>
    /// <param name="store">目标存储（调用方已判非 <c>null</c>）。</param>
    /// <param name="seq">目标条目的盖章序号：<see cref="WriteHeaderAndPendingAsync"/> 据此只补写"比它更早盖章"的 setup。</param>
    /// <param name="target">这一条 entry（失败诊断用它）。</param>
    /// <param name="ct">取消。</param>
    /// <param name="rethrow">非取消的失败是否上抛给等在这个 unit 上的调用方（<see cref="AppendAsync"/> /
    /// <see cref="AppendWithParentAsync"/> = <c>true</c>；同步追加 = <c>false</c>：没人在等，只记诊断）。</param>
    private async Task WriteUnitAsync(ISessionStore store, long seq, SessionEntry target, CancellationToken ct, bool rethrow)
    {
        try
        {
            await WriteHeaderAndPendingAsync(store, seq, ct).ConfigureAwait(false);
            await store.AppendAsync(target, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException))
        {
            AddWriteFailure(target, ex);
            if (rethrow) throw;
        }
    }

    /// <summary>header（还没写时）→ <see cref="_pendingSetup"/> 里 <c>Seq &lt; seq</c> 的条目，<b>按盖章序</b>写出（规则 ② / spec §4.15）。</summary>
    /// <param name="store">目标存储。</param>
    /// <param name="seq">序号上界：只补写盖章序严格小于它的 setup；
    /// <see cref="FlushAsync"/> 的补写 unit 传 <see cref="long.MaxValue"/>（把队里剩下的全补掉）。</param>
    /// <param name="ct">取消。</param>
    /// <remarks>
    /// <para><b>只由链上的 unit 调</b>：同一时刻只有一个它在跑（整条链串行），所以不再需要写门。</para>
    /// <para><b>header 成了就置 <see cref="_headerWritten"/></b>：<see cref="SessionFile"/> 从这一刻起非 null，
    /// 而不是等整条写链走完（盘上确实已经有 header 了）。header 先取锁内快照再在锁外写（<c>_header</c> 只在
    /// <see cref="LoadFrom"/> 换，那时还没有写入历史）。</para>
    /// <para><b>写在 <see cref="_pendingSetup"/> 里的条目都已经在索引里</b>（它们是入队那一刻盖章进索引的），
    /// 这里只负责落盘，不动索引。<b>只摘掉写成功的那几条</b>：写第 k 条失败时前 k 条已经在盘上、也已从队头摘掉，
    /// 第 k 条与之后的留在队里等下次 unit / flush 重试。一次全清会让失败的那条从内存里消失、盘上也没有——那才是真丢。</para>
    /// <para><b>快照 / 写盘 / 摘除三段，禁止 lock 跨 await</b>：锁内只取前缀快照与摘队头，写盘在锁外。
    /// 写盘期间新入队的 setup 序号必然更大（<see cref="_stampSeq"/> 只增），不属于本次前缀；循环再取一次前缀是为了
    /// 认领「写盘期间新进来、序号仍小于 <paramref name="seq"/> 的条目」（只可能出现在 <see cref="long.MaxValue"/> 的补写 unit 上）。</para>
    /// </remarks>
    private async Task WriteHeaderAndPendingAsync(ISessionStore store, long seq, CancellationToken ct)
    {
        SessionHeader? header = null;
        lock (_orderGate)
        {
            if (!_headerWritten) header = _header;
        }

        if (header is not null)
        {
            await store.AppendAsync(header, ct).ConfigureAwait(false);
            lock (_orderGate) _headerWritten = true;
        }

        while (true)
        {
            List<(long Seq, SessionEntry Entry)> batch;
            lock (_orderGate)
            {
                batch = new List<(long Seq, SessionEntry Entry)>();
                foreach (var item in _pendingSetup)
                {
                    if (item.Seq >= seq) break;   // 入队即按序号递增：后面的都 >= seq，前缀到此为止
                    batch.Add(item);
                }
            }

            if (batch.Count == 0) return;

            foreach (var item in batch)
            {
                await store.AppendAsync(item.Entry, ct).ConfigureAwait(false);
                lock (_orderGate)
                {
                    // 每成功一条摘队头一条。写盘期间 Dispose 可能清空过队列，所以先确认队头还是它。
                    if (_pendingSetup.Count > 0 && _pendingSetup[0].Seq == item.Seq) _pendingSetup.RemoveAt(0);
                }
            }
        }
    }

    /// <summary><see cref="FlushAsync"/> 专用：只补写 <see cref="_pendingSetup"/>（含必要的 header），没有目标条目。</summary>
    /// <param name="store">目标存储。</param>
    /// <param name="ct">取消（<see cref="FlushAsync"/> 传 <see cref="CancellationToken.None"/>：已入链的写不撤回）。</param>
    /// <remarks>失败只记一条<b>不带正文</b>的诊断、不抛：flush 的调用面（关闭五步）不该为"补写 setup 失败"多炸一次；
    /// 剩余条目留在队列里，下次 unit / flush 再试。补写失败时没有具体的 target 条目可署名，
    /// 诊断写通用名字 <c>pendingSetup</c>（复用 <see cref="AddWriteFailure(string, Exception)"/> 的重载）。
    /// 取消异常照常上抛（实际传的是 <see cref="CancellationToken.None"/>）。</remarks>
    private async Task DrainOnlyAsync(ISessionStore store, CancellationToken ct)
    {
        try
        {
            await WriteHeaderAndPendingAsync(store, long.MaxValue, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException))
        {
            AddWriteFailure("pendingSetup", ex);
        }
    }

    /// <summary>一条写失败诊断：条目类型（或 <paramref name="what"/> 这个通用名字）+ 异常类型，<b>不带正文</b>。</summary>
    private void AddWriteFailure(string what, Exception failure)
    {
        AddDiagnostic(
            _store?.Location ?? string.Empty,
            "写 " + what + " 失败：" + failure.GetType().Name,
            DiagnosticSeverity.Error);
    }

    /// <summary>一条写失败诊断：条目类型 + 异常类型，<b>不带正文</b>。</summary>
    private void AddWriteFailure(SessionEntry entry, Exception failure) => AddWriteFailure(entry.GetType().Name, failure);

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
