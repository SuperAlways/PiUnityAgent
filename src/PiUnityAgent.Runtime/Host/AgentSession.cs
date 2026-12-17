using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host;

// 第 ⑦ 步的收口对象（18 §二 L86-119 / spec §4.3）：六步装配完，mod 只能看到这一个 public 类型。
// P5.1 交付形状（55 个成员一句 throw + DisposeAsync 真释放）；P5.2 把事实层的 7 个成员接上 SessionFacts——
// 它们此后是真实的读面 / 写面（一句话转发，本类不做判断）；P5.3 再接 Subscribe（转发 EventDispatcher）；
// P5.4 把运行面的 13 个成员接上 AgentLoop（State / Queue / RunAsync / AbortAsync / WaitForIdleAsync /
// ClearQueue / SetQueuePolicy），另加 internal BeginClosing；P5.5 把模型面与工具面的 13 个成员接上
// ModelRuntime（ListAvailableModelsAsync / ModelCatalog / LlmGateway / Credentials / ModelCatalogAdmin）与
// AgentLoop / ToolRegistry（GetAvailableThinkingLevels / SetModel / SetThinkingLevel / SetGenerationParams /
// SetModelScope / GetToolCatalogAsync / SetActiveTools / RunToolAsync）；P5.6 把上下文与压缩面的 8 个成员接上
// ContextAssembler / AgentLoop（GetResourceCatalogAsync / GetContextUsageAsync / BuildContextPreviewAsync /
// CompactAsync / AbortCompactionAsync / AbortBranchSummaryAsync / SetAutoCompactionEnabled / NavigateTreeAsync）；
// P5.7 把扩展面的 3 个成员接上 ExtensionRegistry（RegisterExtensionAsync / ReloadAsync / HasExtensionHandlers）；
// P5.8 把隔离裁决 1 个成员接上 AgentLoop（ResolveQuarantineAsync）、注入 1 个成员接上 AgentLoop（InjectMessageAsync）、
// 把自动重试 2 个成员接上 AgentLoop（SetAutoRetryEnabled / AbortRetryAsync）、缓存预热 1 个成员接上 AgentLoop（SetCacheWarmingMode）、
// 健康与崩溃 2 个成员接上 AgentLoop（GetHealthAsync / GetCrashesAsync）、诊断 1 个成员接上 DiagnosticsBuilder（BuildDiagnosticsAsync）、
// 统计 1 个成员接上 SessionStatsReader（GetSessionStatsAsync）——55 个成员全部可用，带阶段号的 throw 已清零（P5.8 0 剩）。
// 每个 throw 的 message 形如 "P5.4: RunAsync / 19 A.4"——阶段号取自 39 的归属表（spec §4.3 明写"x 是该成员在 39 里的
// 归属阶段"），斜杠后是文档坐标，给 P5.3–P5.8 的 implementer 当入口索引（P5.8 收口后此类 throw 已不存在）。
// 每个未接线的成员体只有一句 throw：不留待办标记、不返回默认值、不写空实现（反目标 §2.3——"看起来能跑"比"明确没写"贵得多）。

/// <summary>会话的对外对象（<c>19</c> A.9b / <c>18</c> §二 第 ⑦ 步，<b>55 个成员</b>）。</summary>
/// <remarks>
/// <para><b>P5.2 的接线面</b>：<see cref="SessionFile"/> / <see cref="SessionName"/> / <see cref="GetHistoryAsync"/> /
/// <see cref="GetRecentEntries"/> / <see cref="GetForkPointsAsync"/> / <see cref="SetSessionName"/> /
/// <see cref="ExportJsonlAsync"/> 七个成员一句话转发到 <see cref="SessionFacts"/>——本类不判断、不缓存、不换算，
/// 事实的真相只有一处。<b>P5.3 的接线面</b>：<see cref="Subscribe"/> 转发到 <see cref="EventDispatcher"/>，
/// 生产端那一侧是 <see cref="Publish"/>（<c>internal</c>：mod 不能伪造事件）。
/// <see cref="DisposeAsync"/> 走五步：① 标 closing → ② abort → ②′ 等门 → ③ flush → ④ 作废订阅并倒序释放。<b>P5.4 的接线面</b>：<see cref="Status"/> /
/// <see cref="Messages"/> / <see cref="GetCurrentPartialAsync"/> 转发 <see cref="AgentLoop.State"/>；<see cref="GetQueued"/> /
/// <see cref="EnqueueSteer"/> / <see cref="EnqueueFollowUp"/> / <see cref="ClearQueue"/> / <see cref="SetQueuePolicy"/> 经
/// <see cref="AgentLoop"/>（刷新 <c>Status</c> 与 <c>SignalIdle</c> 在 loop 那一侧，本类不碰队列字段）；<see cref="RunAsync"/> /
/// <see cref="AbortAsync"/> / <see cref="WaitForIdleAsync"/> 转发 loop；<see cref="SessionId"/> → <see cref="SessionFacts.SessionId"/>；
/// <see cref="DisplayName"/> → <see cref="Options"/>；关闸 <c>internal</c> <see cref="BeginClosing"/> 转发 loop。
/// <b>P5.5 的接线面</b>：<see cref="ListAvailableModelsAsync"/> / <see cref="ModelCatalog"/> / <see cref="LlmGateway"/> /
/// <see cref="Credentials"/> / <see cref="ModelCatalogAdmin"/> 转发 <see cref="ModelRuntime"/>（四个窄口返回同一个实例）；
/// <see cref="GetAvailableThinkingLevels"/> / <see cref="SetModel"/> / <see cref="SetThinkingLevel"/> /
/// <see cref="SetGenerationParams"/> / <see cref="SetModelScope"/> 转发 <see cref="AgentLoop"/>；
/// <see cref="GetToolCatalogAsync"/> / <see cref="SetActiveTools"/> / <see cref="RunToolAsync"/> 转发 <see cref="ToolRegistry"/>。
/// <b>P5.6 的接线面</b>：<see cref="GetResourceCatalogAsync"/> 转发 <see cref="ContextAssembler"/>；
/// <see cref="GetContextUsageAsync"/> / <see cref="BuildContextPreviewAsync"/> / <see cref="CompactAsync"/> /
/// <see cref="AbortCompactionAsync"/> / <see cref="AbortBranchSummaryAsync"/> / <see cref="SetAutoCompactionEnabled"/> /
/// <see cref="NavigateTreeAsync"/> 转发 <see cref="AgentLoop"/>。
/// <b>P5.7 的接线面</b>：<see cref="RegisterExtensionAsync"/> / <see cref="ReloadAsync"/> /
/// <see cref="HasExtensionHandlers"/> 转发 <see cref="ExtensionRegistry"/>。
/// <b>P5.8 的接线面</b>：<see cref="ResolveQuarantineAsync"/> / <see cref="InjectMessageAsync"/> 转发 <see cref="AgentLoop"/>；
/// <see cref="SetAutoRetryEnabled"/> / <see cref="AbortRetryAsync"/> / <see cref="SetCacheWarmingMode"/> 转发 <see cref="AgentLoop"/>；
/// <see cref="GetHealthAsync"/> / <see cref="GetCrashesAsync"/> 转发 <see cref="AgentLoop"/>；
/// <see cref="BuildDiagnosticsAsync"/> 转发 <see cref="DiagnosticsBuilder"/>、<see cref="GetSessionStatsAsync"/> 转发 <see cref="SessionStatsReader"/>
/// ——55 个成员全部接线完毕（P5.8 剩 0 个 throw）。</para>
/// <para><b>message 里的阶段号是契约，不是注释</b>（spec §4.3）：P5.3–P5.8 的 implementer 靠它分清"这里还没轮到"
/// 与"这里写错了"。裸的 <see cref="NotImplementedException"/> 会被当成 bug 修，带阶段号的会被当成进度；
/// P5.8 收口后 55 个成员全部可用，本类不再有带阶段号的 throw。</para>
/// <para><b>构造函数 <c>internal</c></b>（spec §7.3）：<c>public</c> 类不给 mod 开构造口——mod 只能经
/// <see cref="ISessionHost"/> 拿实例。装配的九个入参（P5.5 第 9 个是 <see cref="ModelRuntime"/>）仍是内部形状，一公开就成了要记账的契约；
/// 而 <c>internal</c> 构造函数配 <c>public</c> 类不触发 CS0051，正好是"外部看得见类型、看不见入口"。</para>
/// <para><b>本类只声明这 55 个成员</b>：多一个 public 成员就多一条冻结的对外承诺（<c>19</c> A.9b 的账只能在
/// P5.2–P5.8 里逐个还，不许在收口对象上开旁路）。四个 <c>internal</c> 属性（<see cref="Key"/> / <see cref="Options"/> /
/// <see cref="Facts"/> / <see cref="Dispatcher"/>）不进 public 面，也不算在这 55 个里。</para>
/// </remarks>
public sealed class AgentSession : IAgentSession
{
    // 装配顺序是 facts → context → tools → loop → extensions（依赖在下），释放必须倒着来：
    // 先摘掉挂在别人身上的，再拆被挂的。
    private readonly SessionFacts _facts;
    private readonly ContextAssembler _context;
    private readonly ToolRegistry _tools;
    private readonly AgentLoop _loop;
    private readonly ExtensionRegistry _extensions;
    private readonly ModelRuntime _models;

    // 装配序列第 2 步的件（P5.3，紧跟 store）：与传给 loop / extensions 的是同一个实例。本类只做两件事——
    // 把 Subscribe / Publish 转发给它，以及在 DisposeAsync 里作废它（订阅随会话走）。
    private readonly EventDispatcher _dispatcher;

    /// <summary>销毁状态：<c>0</c> = 未拆，<c>1</c> = 已拆（<see cref="Interlocked.Exchange(ref int, int)"/> 原子置位，终审 Finding D）。</summary>
    private int _disposeState;

    /// <summary>第 ⑦ 步的唯一入口：只存引用、不解析；只有 <paramref name="models"/> 在门口判空（13 个转发的目标，恒非空）。</summary>
    /// <remarks><c>internal</c> 的理由见类型 remarks（spec §7.3）；测试靠 <c>InternalsVisibleTo</c> 进来。</remarks>
    internal AgentSession(
        string key,
        SessionFacts facts,
        ContextAssembler context,
        ToolRegistry tools,
        AgentLoop loop,
        ExtensionRegistry extensions,
        EventDispatcher dispatcher,
        AgentSessionOptions options,
        ModelRuntime models)
    {
        Key = key;
        _facts = facts;
        _context = context;
        _tools = tools;
        _loop = loop;
        _extensions = extensions;
        _dispatcher = dispatcher;
        Options = options;
        _models = models ?? throw new ArgumentNullException(nameof(models));
    }

    /// <summary>业务键（<c>GetOrCreate</c> 的键，D-257）；<c>SessionHost</c> 用它断言"同 key 同对象"。</summary>
    /// <remarks><b>不算 55 个对外成员</b>：<c>internal</c> 不进 public 面，只给同程序集的容器与测试看。</remarks>
    internal string Key { get; }

    /// <summary>装配时用的那份 options（<c>SessionHost</c> 与测试都要回读它）。</summary>
    /// <remarks>存的是<b>传进来那一个引用</b>，不是拷贝——options 是 <c>init</c> 属性的不可变 record，回读必须同源。</remarks>
    internal AgentSessionOptions Options { get; }

    /// <summary>事实底座（第 ② 步的 <see cref="SessionFacts"/>）：本类不复制它的任何状态。</summary>
    /// <remarks>
    /// <para><b>不算 55 个对外成员</b>：<c>internal</c> 不进 public 面，同 <see cref="Key"/> / <see cref="Options"/> 的口径。</para>
    /// <para><b>谁在用</b>：<see cref="SessionHost.DeleteAsync"/> 要拿 <see cref="SessionFacts.Store"/> 删文件；
    /// 关闭五步的 ③ flush 已经在 <see cref="DisposeAsync"/> 内部（spec §4.9：五步只在一个方法里，容器不再单独 flush）。
    /// 那七个 public 成员只暴露事实的<b>投影</b>，删文件与 flush 不属于任何公开面，所以只能走这个内部口。</para>
    /// </remarks>
    internal SessionFacts Facts => _facts;

    /// <summary>事件分发器（<b>仅供测试与 P5.4–P5.8 的接线</b>；不进 55 个成员——它是 <c>internal</c>）。</summary>
    /// <remarks><b>为什么不给 mod</b>：<c>Drain</c> 的驱动权归 <c>Hosts.Unity.Update</c>（P5.9），<c>Publish</c> 只给框架自己。
    /// 但「<see cref="Subscribe"/> 真的把 <c>kinds</c> 交给了分发器」这件事只有拿到<b>同一个实例</b>才观测得到
    /// （测试要自己 <c>Drain</c>），所以开这个内部口——与 <see cref="Facts"/> 同一口径。</remarks>
    internal EventDispatcher Dispatcher => _dispatcher;

    // —— 快照 · 每帧一个引用（19 A.3）——

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>（spec §4.1）：快照的真相在 <see cref="SessionState.Status"/>；本类不缓存、不复制、不换算。</remarks>
    public AgentStatus Status => _loop.State.Status;

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>：COW 快照的换引用点在 <see cref="SessionState"/>；本类只把当前那份引用交出去。</remarks>
    public IReadOnlyList<Message> Messages => _loop.State.Messages;

    // —— 只读值（19 A.3）——

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>：新会话是构造时发的 Guid，恢复之后是落盘 header 的 Id——两条都在
    /// <see cref="SessionFacts.SessionId"/>，本类不生成、不缓存。</remarks>
    public string SessionId => _facts.SessionId;

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>：懒创建与"内存 store 恒 null"两条判定都在 <see cref="SessionFacts.SessionFile"/>，本类不复制。
    /// 不必在这里碰 <c>store.Exists</c>（裁决 9）——那个属性一生只该被问一次，问的人也不是本类。</remarks>
    public string? SessionFile => _facts.SessionFile;

    /// <inheritdoc />
    /// <remarks><b>三级兜底的第一级</b>（<c>SessionName ?? DisplayName ?? Key 末段</c>，spec §4.6）：后两级由消费方拼，
    /// 本成员只给文件里最后一条 <c>SessionInfo</c> 的名字（<see cref="SessionFacts.SessionName"/>）。
    /// 把兜底拼进来就等于让"没名字"与"名字正好等于显示名"在调用方看起来一样。</remarks>
    public string? SessionName => _facts.SessionName;

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>：原样回读 options 里给的那一份——<c>null</c> 就是没给，不派生也不兜底
    /// （<c>SessionName ?? DisplayName ?? Key 末段</c> 的三级兜底由消费方拼，spec §4.6）。</remarks>
    public string? DisplayName => Options.DisplayName;

    // —— 同步查询 · 本地队列（19 A.3）——

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>：<see cref="TriggerQueue.Snapshot"/> 本身就是只读快照（副本、不清队列）；本类不缓存队列。</remarks>
    public IReadOnlyList<QueuedTrigger> GetQueued() => _loop.Queue.Snapshot();

    // —— 查询 · async（19 A.3）——

    /// <inheritdoc />
    /// <remarks>委托目标是 <see cref="IModelCatalog.GetAvailableAsync"/>（D-248）：合并 + 凭据过滤都在 <see cref="ModelRuntime"/>，本类只交 <paramref name="ct"/>。</remarks>
    public Task<IReadOnlyList<ModelInfo>> ListAvailableModelsAsync(CancellationToken ct)
        => _models.GetAvailableAsync(ct);

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>（spec §4.6）：翻的是<b>当前分支</b>、游标不含自己、末页 <c>NextCursor == null</c>
    /// ——三条都在 <see cref="SessionFacts.HistoryAsync"/>，本类只交参数。</remarks>
    public Task<HistoryPage> GetHistoryAsync(HistoryQuery q, CancellationToken ct)
        => _facts.HistoryAsync(q, ct);

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>：<c>max &lt;= 0</c> → 空、<c>kinds == null</c> → 除 <c>Custom</c> 外全部，
    /// 两条口径都在 <see cref="SessionFacts.Tail"/>（<c>19</c> v5.32 收口）——在这里再写一遍就是两处真相。</remarks>
    public IReadOnlyList<SessionEntry> GetRecentEntries(int max = 50, IReadOnlyCollection<EntryKind>? kinds = null)
        => _facts.Tail(max, kinds);

    /// <inheritdoc />
    public Task<ResourceCatalog> GetResourceCatalogAsync(CancellationToken ct) => _context.GetCatalogAsync(ct);

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>：快照构造、<c>IsActive</c> 与 <c>Source</c> 的口径都在 <see cref="ToolRegistry.GetCatalogAsync"/>。</remarks>
    public Task<IReadOnlyList<ToolInfo>> GetToolCatalogAsync(CancellationToken ct)
        => _tools.GetCatalogAsync(ct);

    /// <inheritdoc />
    /// <remarks><b>纯内存读</b>（<see cref="SessionFacts.ForkPoints"/> 不碰 IO）：<paramref name="ct"/> 在门口检查一次，
    /// 其余没有可取消的等待——与 <see cref="SessionFacts.HistoryAsync"/> 的开头同口径。</remarks>
    public Task<IReadOnlyList<ForkPoint>> GetForkPointsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(_facts.ForkPoints());
    }

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>（spec §4.9.2）：只算当前分支、计数 / usage 聚合 / <c>LastActiveAt</c> 都在
    /// <see cref="SessionStatsReader.Read"/>；本类只做 disposed 守卫（<see cref="AgentLoop.ThrowIfDisposed"/>）后交参数。</remarks>
    public Task<SessionStats> GetSessionStatsAsync(CancellationToken ct)
    {
        _loop.ThrowIfDisposed();
        return Task.FromResult(SessionStatsReader.Read(_facts, ct));
    }

    /// <inheritdoc />
    public Task<ContextUsage> GetContextUsageAsync(CancellationToken ct) => _loop.GetContextUsageAsync(ct);

    /// <inheritdoc />
    public Task<ContextPreview> BuildContextPreviewAsync(CancellationToken ct) => _loop.BuildContextPreviewAsync(ct);

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>（spec §4.1）：读 <see cref="SessionState.Partial"/> 的当前引用；不判断、不缓存。
    /// 纯内存读、没有可取消的等待，<paramref name="ct"/> 本类不判；半成品是定稿前的一次整体换引用，交出去之后不再被改。</remarks>
    public Task<Message?> GetCurrentPartialAsync(CancellationToken ct)
        => Task.FromResult(_loop.State.Partial);

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>（spec §4.8.1）：判定（优先级 / 文案 / 差分发 <c>HealthChanged</c>）都在 <see cref="AgentLoop.GetHealthAsync"/>；
    /// 本类不缓存、不判断。</remarks>
    public Task<HealthReport> GetHealthAsync(CancellationToken ct)
        => _loop.GetHealthAsync(ct);

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>（spec §4.8.2）：读 <c>crashes.json</c>（旧 → 新；缺文件 / 坏 JSON → 空）在 <see cref="AgentLoop.GetCrashesAsync"/>。</remarks>
    public Task<IReadOnlyList<CrashRecord>> GetCrashesAsync(CancellationToken ct)
        => _loop.GetCrashesAsync(ct);

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>：恒六档（<c>Minimal → Max</c>）、不因当前模型而变——口径在 <see cref="AgentLoop.GetAvailableThinkingLevels"/>。</remarks>
    public IReadOnlyList<ThinkingLevel> GetAvailableThinkingLevels()
        => _loop.GetAvailableThinkingLevels();

    // —— 听 · 唯一有副作用的读面成员（19 A.3b）——

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>（spec §4.5）：「已作废」的守卫在 <see cref="EventDispatcher.Subscribe"/> 的<b>锁内</b>，
    /// 本类不再判 <c>_disposeState</c>——在这里判会留下「读到 false → 别的线程清表 → 订进空表」的窗口。
    /// 本成员只拦一件：<paramref name="listener"/> 为 <c>null</c>。</remarks>
    public IDisposable Subscribe(
        Action<AgentSessionEvent> listener,
        IReadOnlyCollection<AgentSessionEventKind>? kinds = null)
    {
        if (listener is null) throw new ArgumentNullException(nameof(listener));
        return _dispatcher.Subscribe(listener, kinds);
    }

    /// <summary>生产端的门（<c>21</c> §7.4）：一条转发到分发器。</summary>
    /// <remarks><b><c>internal</c> 是刻意的</b>：mod 不能伪造事件——订阅者收到的每一条都来自框架自己的代码。
    /// 已作废时 <see cref="EventDispatcher.Publish"/> 静默丢弃（不抛：生产端可能是 loop 线程在收尾）。</remarks>
    internal void Publish(AgentSessionEventKind kind, object? payload)
        => _dispatcher.Publish(kind, payload);

    // —— 窄接口 · 能力不是零件（19 A.3）——

    /// <inheritdoc />
    /// <remarks><b>同一个宿主</b>：与 <see cref="ModelCatalogAdmin"/> / <see cref="Credentials"/> / <see cref="LlmGateway"/> 返回的是同一个
    /// <see cref="ModelRuntime"/> 实例（一个类实现四个窄口，spec §4.3）——另造一个对象会分裂目录与凭据状态。</remarks>
    public IModelCatalog ModelCatalog => _models;

    /// <inheritdoc />
    public ILlmGateway LlmGateway => _models;

    // —— 运行（19 A.4）——

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>：九步（守卫 / 单 runner 锁 / 取模型 / 投影 / 事件 / 收尾）全在 <see cref="AgentLoop.RunAsync"/>；
    /// 本类不判 <c>_closing</c>、不拦 <c>ct</c>。</remarks>
    public Task<RunResult> RunAsync(IAgentTrigger trigger, CancellationToken ct)
        => _loop.RunAsync(trigger, ct);

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>：入队 + 刷新 <c>Status.PendingMessageCount</c> + 叫醒空闲等待者都在 <see cref="AgentLoop.Enqueue"/>；
    /// 关闸之后的 <c>Rejected</c> 由 <see cref="TriggerQueue.Accepting"/> 判。</remarks>
    public EnqueueDisposition EnqueueSteer(IAgentTrigger trigger)
        => _loop.Enqueue(trigger, QueueSlot.Steer);

    /// <inheritdoc />
    public EnqueueDisposition EnqueueFollowUp(IAgentTrigger trigger)
        => _loop.Enqueue(trigger, QueueSlot.FollowUp);

    /// <inheritdoc />
    /// <remarks><b>经 loop 的 <see cref="AgentLoop.ClearQueue"/></b>（控制裁决，Task 8 移交）：不许直接 <c>_loop.Queue.Clear()</c>——
    /// 那会漏掉 <c>Status.PendingMessageCount</c> 的刷新与 <c>SignalIdle()</c> 的叫醒。</remarks>
    public IReadOnlyList<QueuedTrigger> ClearQueue()
        => _loop.ClearQueue();

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>：快照当前 run、取消、等一次收口（带 <c>AbortTimeout</c>）都在 <see cref="AgentLoop.AbortAsync"/>；
    /// 没有活跃 run 时它是合法的空报告，不是错误。</remarks>
    public Task<AbortResult> AbortAsync(AbortReason reason = AbortReason.Caller)
        => _loop.AbortAsync(reason);

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>：查全五项（<c>Phase</c> / 压缩 / 重试 / 队列 / 隔离）与"<c>ct</c> 只取消等待"都在
    /// <see cref="AgentLoop.WaitForIdleAsync"/>。</remarks>
    public Task WaitForIdleAsync(CancellationToken ct)
        => _loop.WaitForIdleAsync(ct);

    // —— 工具集（19 A.4）——

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>：未注册名字忽略 + 诊断、<c>Status.ActiveToolNames</c> 刷新、active 快照换引用都在 <see cref="ToolRegistry.SetActiveTools"/>。</remarks>
    public IReadOnlyList<string> SetActiveTools(IReadOnlyList<string> names)
        => _tools.SetActiveTools(names);

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>：Guard 链、解析范围（全注册表）、事件与 usage 记账都在 <see cref="ToolRegistry.RunToolAsync"/>。</remarks>
    public Task<AgentToolResult> RunToolAsync(string name, JsonNode args, CancellationToken ct)
        => _tools.RunToolAsync(name, args, ct);

    // —— 模型与推理（19 A.4b）——

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>：「空闲立刻生效 / run 在跑则排队 / 被拒」的判定与三槽都在 <see cref="AgentLoop.SetModel"/>。</remarks>
    public ModelChangeOutcome SetModel(ModelRef model)
        => _loop.SetModel(model);

    /// <inheritdoc />
    public ThinkingLevel SetThinkingLevel(ThinkingLevel level)
        => _loop.SetThinkingLevel(level);

    /// <inheritdoc />
    public GenerationParams SetGenerationParams(GenerationParams p)
        => _loop.SetGenerationParams(p);

    /// <inheritdoc />
    public IReadOnlyList<ModelRef> SetModelScope(IReadOnlyList<ModelRef> scope)
        => _loop.SetModelScope(scope);

    /// <inheritdoc />
    /// <remarks><b>经 loop 的 <see cref="AgentLoop.SetQueuePolicy"/></b>（控制裁决，Task 8 移交）：不许直接写 <c>_loop.Queue.Policy</c>——
    /// 那会把 <c>Status.QueuePolicy</c> 留成旧值。返回的是队列里实际生效的那份。</remarks>
    public QueuePolicy SetQueuePolicy(QueuePolicy policy)
        => _loop.SetQueuePolicy(policy);

    // —— 压缩与分支（19 A.4c）——

    /// <inheritdoc />
    public Task<CompactionResult> CompactAsync(CompactionMode mode = CompactionMode.AfterRun, CompactionParameters? p = null, CancellationToken ct = default)
        => _loop.CompactAsync(mode, p, ct);

    /// <inheritdoc />
    public Task AbortCompactionAsync() => _loop.AbortCompactionAsync();

    /// <inheritdoc />
    public Task AbortBranchSummaryAsync() => _loop.AbortBranchSummaryAsync();

    /// <inheritdoc />
    public bool SetAutoCompactionEnabled(bool enabled) => _loop.SetAutoCompactionEnabled(enabled);

    /// <inheritdoc />
    public Task NavigateTreeAsync(string targetId, NavigateOptions opts, CancellationToken ct) => _loop.NavigateTreeAsync(targetId, opts, ct);

    // —— 重试与命名（19 A.4d）——

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>：会话级自动重试开关（spec §4.4.1 / §7.2-28）——<see cref="AgentLoop.SetAutoRetryEnabled"/> 写开关与
    /// <c>Status.AutoRetryEnabled</c> 并返回生效值；<c>policy.Enabled</c> 只作创建时初值。</remarks>
    public bool SetAutoRetryEnabled(bool enabled)
        => _loop.SetAutoRetryEnabled(enabled);

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>：<see cref="AgentLoop.AbortRetryAsync"/> 取消当前重试的取消源（退避 / 在飞重试请求 → run 以
    /// <c>Failed</c> 收尾）；没有重试在跑时是已完成的 Task（spec §4.4.1）。</remarks>
    public Task AbortRetryAsync()
        => _loop.AbortRetryAsync();

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>：本成员是同步的（<c>19</c> L624 冻结），所以只入队、不 await IO——
    /// "先更索引、后落盘"与"文件没建时进 <c>_pendingSetup</c>"两条都在 <see cref="SessionFacts.SetSessionName"/>。</remarks>
    public void SetSessionName(string name) => _facts.SetSessionName(name);

    // —— 缓存预热（19 A.4e2）——

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>：枚举报值校验（未知档 → <see cref="ArgumentOutOfRangeException"/>）、按档协调当前排定
    /// （<c>OnModeChanged</c>）与 <c>Status.CacheWarming</c> 的写入都在 <see cref="AgentLoop.SetCacheWarmingMode"/> /
    /// <see cref="CacheWarmer"/>（spec §4.5）。</remarks>
    public CacheWarmingMode SetCacheWarmingMode(CacheWarmingMode mode)
        => _loop.SetCacheWarmingMode(mode);

    // —— 消息注入（19 A.4e）——

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>：三入口同一路径（<c>AgentSession</c> / <c>IToolContext</c> / <c>IExtensionHost</c>）——
    /// 空闲立即写 <c>custom_message</c>、忙时排队、<c>ExcludeFromContext</c> 投影跳过、<c>TriggerTurn</c> 后台起一轮，
    /// 全部在 <see cref="AgentLoop.InjectMessageAsync"/>（spec §4.6）。</remarks>
    public Task InjectMessageAsync(InjectedMessage msg, CancellationToken ct)
        => _loop.InjectMessageAsync(msg, ct);

    // —— 扩展与重载（19 A.5 / A.5c）——

    /// <inheritdoc />
    public Task RegisterExtensionAsync(IExtension ext, CancellationToken ct)
        => _extensions.RegisterAsync(ext, ct);

    /// <inheritdoc />
    public Task ReloadAsync(ReloadScope scope, CancellationToken ct)
        => _extensions.ReloadAsync(scope, ct);

    /// <inheritdoc />
    public bool HasExtensionHandlers(AgentSessionEventKind kind)
        => _extensions.HasHandlers(kind);

    // —— 导出、诊断、隔离（19 A.5 / 23 §七）——

    /// <inheritdoc />
    /// <remarks><b>先查空闲、再转发</b>（spec §4.8 / 终审 Finding C）：<see cref="Status"/>.Phase 不是
    /// <see cref="AgentPhase.Idle"/> 就抛 <see cref="InvalidOperationException"/>——P5.4 有了真的 in-flight run，
    /// 在它中途导出会得到半截分支。通过之后纯转发：只导<b>当前分支</b>与"拒写回源文件"两条（Ruling 11）都在
    /// <see cref="SessionFacts.ExportAsync"/>。</remarks>
    /// <exception cref="InvalidOperationException">会话不空闲（<see cref="Status"/>.Phase != Idle）。</exception>
    public Task<string> ExportJsonlAsync(string? outputPath, CancellationToken ct)
    {
        if (_loop.State.Status.Phase != AgentPhase.Idle)
            throw new InvalidOperationException("导出要求会话空闲（Phase != Idle：有 run 在跑或尚未收尾）");

        return _facts.ExportAsync(outputPath, ct);
    }

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>（spec §4.9.1）：8 字段拼装、脱敏、崩溃 / 资源诊断 / 两计数 / 最近快照都在
    /// <see cref="DiagnosticsBuilder.BuildAsync"/>；不要求空闲（只读快照），disposed → ODE、预取消 ct → OCE。</remarks>
    public Task<Diagnostics> BuildDiagnosticsAsync(CancellationToken ct)
    {
        _loop.ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        return DiagnosticsBuilder.BuildAsync(_facts, _loop.State, _context, _loop.CrashLog, ct, _loop.WorkspaceRoot);
    }

    /// <inheritdoc />
    /// <remarks><b>纯转发</b>：空闲判定（<c>_gate.Wait(0)</c>）、持门、三裁决与 <c>SignalIdle</c> 都在
    /// <see cref="AgentLoop.ResolveQuarantineAsync"/>（spec §4.2.4）。</remarks>
    public Task ResolveQuarantineAsync(string inputId, QuarantineVerdict verdict, string? note, CancellationToken ct)
        => _loop.ResolveQuarantineAsync(inputId, verdict, note, ct);

    // —— 两个窄接口 · 写 key / 改目录（19 A.5b）——

    /// <inheritdoc />
    public ICredentialStore Credentials => _models;

    /// <inheritdoc />
    public IModelCatalogAdmin ModelCatalogAdmin => _models;

    // —— 销毁（23 附二）——

    /// <summary>关闭第 ① 步（spec §4.9 / §4.8.3）：标 closing、拒收新触发、首次调用发 <c>SessionClosing{reason}</c>；<b>幂等</b>、不持门。一句话转给 <see cref="AgentLoop.BeginClosing"/>。</summary>
    /// <param name="reason">关闭原因（<see cref="DisposeAsync"/> 默认 <see cref="SessionCloseReason.ModRequested"/>；容器路径显式传）。</param>
    /// <remarks><b><c>internal</c> 是刻意的</b>（不进 55 个对外成员）：调用方是 <see cref="DisposeAsync"/> 与
    /// <see cref="SessionHost"/> 的关闭路径（P5.4 Task 10）——mod 不自己关闸，关闸是销毁的前置。
    /// 首个原因优先：容器先带原因调过之后，<see cref="DisposeAsync"/> 第 ① 步的默认调用不覆盖它、也不重复发事件。</remarks>
    internal void BeginClosing(SessionCloseReason reason = SessionCloseReason.ModRequested) => _loop.BeginClosing(reason);

    /// <summary>帧泵入口（<c>internal</c>，P5.9 spec §4.3）：宿主每帧经 <see cref="SessionHost.OnFrame"/> 调一次，本帧最多送 64 条事件，随后驱动看门狗。</summary>
    /// <param name="nowTicks"><c>Stopwatch.GetTimestamp()</c> 口径；先 <c>Drain(64)</c> 再交给看门狗（<see cref="AgentLoop.WatchdogTick"/>，spec §4.6）。</param>
    /// <remarks>
    /// <b>每帧上限 64 是 <c>21</c> §7.5 的契约</b>：<see cref="EventDispatcher.Drain"/> 在<b>调用线程</b>上回调订阅者
    /// （Unity 主线程 / Net8 主循环），多的留在队列里下一帧继续；分发器已作废时 <c>Drain</c> 返回 0、不抛。
    /// 看门狗返回的后台任务由 loop 自己吞异常（不 await、不阻塞本帧）。
    /// </remarks>
    internal void OnFrame(long nowTicks)
    {
        _dispatcher.Drain(64);
        _ = _loop.WatchdogTick(nowTicks);
    }

    /// <summary>关闭五步：① 标 closing → ② abort → ②′ 等门（带超时）→ ③ flush → ④ 作废订阅并倒序释放五个部件；<b>任何一步抛都不中断后续步骤</b>，走完再汇总上抛。</summary>
    /// <remarks>
    /// <para><b>①②②′ 在最前</b>（spec §4.9 / <c>23</c> 附二）：<see cref="BeginClosing"/> 拒收新触发（幂等，<c>SessionHost</c>
    /// 可能已调过）；<see cref="AgentLoop.QuiesceAsync"/> 取消在飞的 run 并等它释放单 runner 门（<c>AbortTimeout</c>，
    /// 超时也继续，不无限等）。<b>顺序不可反</b>：先等门再 abort 会死锁（门在正在跑的 run 手里，而它不会自己停）；
    /// 先 flush 再 abort 会让在飞的写落在 flush 之后。① 不持门，所以 <c>RunAsync</c> 拿门后重判一次 <c>_closing</c>（§4.2 ②′）。</para>
    /// <para><b>③ flush 在等门之后</b>（spec §5 表第 5 行）：<see cref="SessionFacts.Dispose"/> 是同步的、<b>不 await 任何东西</b>
    /// （它只放引用），所以"等完在飞的写"只能由这里先做。顺序反了就是丢最后几条——一份会话最后写的那条
    /// <c>session_info</c> / 消息正好是玩家最想保住的。<c>CancellationToken.None</c>：销毁不设取消窗口，
    /// 半截的 flush 与没 flush 一样糟。</para>
    /// <para><b>倒序，不是正序</b>：装配是 facts → context → tools → loop → extensions（依赖在下），
    /// 拆的时候先摘挂在别人身上的（extensions 挂着 facts/context/tools），最后才拆被挂的 facts。
    /// 正序拆会让扩展在 <c>Dispose</c> 里摸到已经 <c>null</c> 的聚合——P5.7 起这就是 bug。</para>
    /// <para><b>每步独立（<c>23</c> 附二）</b>：<i>任何一步抛异常都不能中断后续步骤</i>（pi 的原话：
    /// <i>Dispose must succeed even if an abort hook throws</i>）。所以 flush 与五件的 <c>Dispose</c> 各自包一层
    /// try/catch，第一个异常记下来、继续走；<b>五步走完再把第一个异常原样上抛</b>（不换类型、不吞）。
    /// 反过来写（flush 一抛就跳过五件）的后果是"对象已 disposed、资源一个没放、而且重试被幂等守卫挡住"——
    /// 一次 IO 失败换来整条会话的永久泄漏。</para>
    /// <para><b>作废订阅在拆件之前</b>（P5.3 / spec §4.6 的第 ③ 步）：<c>extensions</c> 拆卸时可能发事件（P5.7 的
    /// 销毁钩子），先作废它们就<b>静默丢弃</b>而不是"入队后永不投递"——后者会让 <c>Count</c> 在关闭后还涨。
    /// <see cref="EventDispatcher.Dispose"/> 不抛，所以它既不包 try/catch 也不进 <c>failure</c> 链。</para>
    /// <para><b>重复调用直接返回</b>：<c>_disposeState</c> 用 <see cref="Interlocked.Exchange(ref int, int)"/> 先置位再 flush / 拆
    /// （终审 Finding D：先读后置的检查会让两个并发 <see cref="DisposeAsync"/> 都进来各自 flush / 拆；第二个还可能先返回，
    /// 让 <c>SessionHost.DeleteAsync</c> 在第一个还在 flush 时就删文件）。所以第二次进来既不再 flush 也不重拆。
    /// 五个部件的 <c>Dispose</c> 本身也幂等（P5.1 空壳的约定），但本类不靠它们兜底。<b>守卫必须在 flush 之前</b>：
    /// 放到后面的话"flush 抛了"就等于"下次还能再来一遍"，幂等就变成了重试语义——而重试不是这个方法的事。</para>
    /// <para><b>两个接口要求合并成一个实现</b>：<see cref="IAgentSessionAdmin.DisposeAsync"/> 与
    /// <see cref="IAsyncDisposable.DisposeAsync"/> 签名相同（<c>ValueTask DisposeAsync()</c>），C# 只要求一个实现。</para>
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0) return;

        // 第一个失败的步骤原样留着（23 附二：全部走完再汇总异常）。只记第一个，后面的不覆盖。
        Exception? failure = null;

        // 第 ① 步：标 closing、拒收新触发（幂等；SessionHost 的关闭路径可能已带原因调过——首次原因优先，不重复发 SessionClosing；不持门）。
        try
        {
            BeginClosing(SessionCloseReason.ModRequested);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        // 第 ② ②′ 步：abort 当前 run + 等门排空（带 AbortTimeout，超时不无限等、不抛）。
        // 必须在 flush 之前：否则在飞的 run 会在 flush 之后继续 append（spec §4.9 / §4.2 ②′）。
        try
        {
            await _loop.QuiesceAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure ??= ex;
        }

        // 第 ③ 步：flush。唯一会 await、唯一真的碰 IO 的一步，也是唯一在真实盘上会抛的一步。
        try
        {
            await _facts.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure ??= ex;
        }

        // 第 ④ 步：作废订阅（spec §4.6）。此后 Drain 恒 0、Subscribe 抛、Publish 静默丢弃。
        // 位置必须在五件之前：extensions 拆卸时可能发事件，那时订阅已死，事件只是丢弃而不是「入队后永不投递」。
        // Finding 4：空闲会话的 DisposeAsync 全程没有 await 点（Quiesce / Flush 同步完成），宿主主线程的 Drain
        // 永远轮不到——第 ① 步入队的 SessionClosing 会被紧接着的 Dispose 作废、订阅者永远收不到。所以作废之前
        // 先把已入队的事件同步送达还活着的订阅者（有界：只送此刻队列里的，回调里新 Publish 的留给 Dispose 丢弃）。
        // DrainAll 回调在锁外执行，回调里退订 / Publish / 再 DisposeAsync 都不会死锁；Dispose 仍是终态。
        try
        {
            _dispatcher.DrainAll();
        }
        catch (Exception ex)
        {
            // 订阅者异常已在 Drain 内吞并计数；这里只兜底，不让收尾事件分发挡住后续拆件。
            failure ??= ex;
        }

        _dispatcher.Dispose();

        // 第 ⑤ 步：1 extensions（挂着 facts / context / tools）→ 2 loop（挂着它们 + host）→ 3 tools → 4 context → 5 facts。
        // 每一件都单独兜：P5.1 的 Dispose 是幂等空壳（不抛），但 23 附二不靠"它们不抛"这个前提。
        DisposeQuietly(_extensions, ref failure);
        DisposeQuietly(_loop, ref failure);
        DisposeQuietly(_tools, ref failure);
        DisposeQuietly(_context, ref failure);
        DisposeQuietly(_facts, ref failure);

        // 五步都走过了才抛：异常保留原始堆栈（ExceptionDispatchInfo 而不是 throw failure）。
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    /// <summary>拆一个部件；抛了就把<b>第一个</b>异常记进 <paramref name="failure"/>，不打断后面的部件。</summary>
    /// <remarks>先到先得（<c>failure ??= ex</c>）：第一个异常最接近根因，后面那些多半是它的连锁反应。</remarks>
    private static void DisposeQuietly(IDisposable part, ref Exception? failure)
    {
        try
        {
            part.Dispose();
        }
        catch (Exception ex)
        {
            failure ??= ex;
        }
    }
}
