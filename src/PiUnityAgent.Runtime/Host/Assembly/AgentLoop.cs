using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Types;

// 只为消歧：本文件的类叫 AgentLoop，Core 里那个 static partial class 也叫 AgentLoop。
// 本文件**不引 using PiUnityAgent.Core.Agent;**（引了迟早有人把两个当成同一个），要它的类型就写这个别名。
using CoreAgent = PiUnityAgent.Core.Agent;

namespace PiUnityAgent.Runtime.Host.Assembly;

// 六步里的第 ⑤ 步（18 §二）：AgentLoop(session, context, tools, guards, options, host, dispatcher, models) 的落点。
// 类名与 PiUnityAgent.Core.Agent.AgentLoop（static partial class）撞，靠两点消歧：本类在 Host.Assembly 命名空间、
// 且是 internal——不写 using PiUnityAgent.Core.Agent; 就不会有歧义。内部件，不进公共 API。
//
// P5.4 起它真的会跑：RunAsync 的九步是 spec §4.2（顺序即契约），RunResult 的算法是 §4.6.1。
// 事件与状态接线（§4.6 的 7 种事件、Phase 迁移、流式 partial、DroppedEventCount）在 ⑥ / ⑧ 与 EmitAsync 里；
// 控制面（§4.7 AbortAsync、§4.8 WaitForIdleAsync、§4.11 ct 只取消等待、§4.9 的 BeginClosing / QuiesceAsync）在
// RunAsync 外层与文件下半；队列消费在 ⑦ 的两个钩子（Core 的循环决定顺序），PendingAtEnd 在 ⑧ 的 Clear → 报告。

/// <summary>智能体循环：一个会话的运行件（<c>18</c> §二 第 ⑤ 步；spec §4.2 的九步）。</summary>
/// <remarks>
/// <para><b>为什么是 run driver 而不是新建一个 <c>RunCoordinator</c></b>（spec §7.12）：<c>18</c> 的装配伪代码里
/// 它本来就是运行件，只是 P5.1 先交了个空壳。拆成两个类会让"存引用"与"真跑"各持一半，装配链与释放顺序都要多一处。</para>
/// <para><b>不驱动 <c>Core.Agent</c> 门面</b>（spec §7.1）：那个门面的队列是私有字段、<c>Messages</c> 是活数组，
/// 我们要的 <c>PendingAtEnd</c> 与队列快照拿不到，维护镜像就等于有两个真相。这里直接调
/// <c>Core.AgentLoop.RunAsync</c>，队列与 transcript 的唯一真相都留在本层。</para>
/// <para><b>线程：所有状态写入都在 loop 线程</b>。单 runner 锁（<see cref="_gate"/>）保证同一时刻只有一个 run，
/// 而 <see cref="SessionState"/> 的 setter 是"读—改—写"三步、不是原子操作——所以本类<b>只能在拿到门之后</b>碰它们，
/// 这也是下面每个 <c>State.Xxx(...)</c> 都在 try 块里的原因，不是随手缩进。</para>
/// <para><b>控制面有三个入口，规则各不相同</b>（spec §4.7 / §4.8 / §4.11）：
/// <see cref="AbortAsync"/> <b>不接 ct、不持门</b>（门在正在跑的 run 手里，等它就是死锁）；
/// <see cref="WaitForIdleAsync"/> 查全五项、它的 ct 只取消等待；
/// <see cref="RunAsync"/> 的 ct 也<b>只取消等待</b>——能停 run 的只有 <see cref="AbortAsync"/>。</para>
/// <para><b>依赖的用法</b>：<see cref="ToolRegistry"/> 从 P5.5 起在 run 里用（工具快照 / Guard / 嵌套记录）；
/// P5.6 起 <see cref="ContextAssembler"/>（四段 system / 资源目录）与 <see cref="IPiUnityHost"/>.Files（建
/// <see cref="ArtifactStore"/> 供 <see cref="ToolResultGate"/> 落 artifact）也在 run 里用，<see cref="Compactor"/>
/// 在构造时建好（三回调指回本类）；<c>guards</c> 仍一个都不解引用；
/// <paramref name="models"/> 可为 <c>null</c>——那时 ④ 抛（spec §7.5 的 fail-closed）。</para>
/// </remarks>
internal sealed class AgentLoop : IDisposable
{
    /// <summary>单 runner 锁（spec §4.2 ②）：一次 run 一个，第二个 run 排队等它。</summary>
    private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

    /// <summary>队列快照刷新的门（终审 Finding B）：把「读 <c>Queue.Policy</c> / <c>Queue.Count</c> → 写 <c>Status</c>」压成一段。</summary>
    /// <remarks>主线程（<see cref="Enqueue"/> / <see cref="ClearQueue"/> / <see cref="SetQueuePolicy"/>）与 loop 线程
    /// （<see cref="TakeQueuedMessages"/> / ⑧ 的 <see cref="TriggerQueue.Clear"/>）都走 <see cref="RefreshQueueState"/>：
    /// 没有这把门时，旧快照会在另一次刷新之后写回，<c>PendingMessageCount</c> 停在错的值。</remarks>
    private readonly object _queueStateGate = new object();

    /// <summary>健康判定阈值（P5.8 起由 <see cref="PiSettings.HealthPolicy"/> 下传；不传时取 <c>new PiSettings()</c> 的默认）。</summary>
    private readonly HealthPolicy _healthPolicy;

    /// <summary>重试策略（P5.8 起由 <see cref="PiSettings.RetryPolicy"/> 下传；不传时取 <c>new PiSettings()</c> 的默认）。</summary>
    private readonly RetryPolicy _retryPolicy;

    /// <summary>重试判定 / 退避（spec §4.4）：策略快照 + 会话级开关 + 可注入延迟。</summary>
    private readonly RetryController _retry;

    /// <summary>缓存预热（P5.8，spec §4.5）：定时器与续命在它里面；<see cref="Dispose"/> 后置 <c>null</c>。</summary>
    private CacheWarmer? _warmer;

    /// <summary>健康监督（spec §4.8.1）：纯函数判定 + 最近已发布判定的差分（<c>HealthChanged</c> 只在 (Verdict, Issue) 变化时发）。</summary>
    private readonly Supervisor _supervisor;

    /// <summary>崩溃日志（spec §4.8.2）：<c>RunCoreAsync</c> 捕获逃逸异常时写 <c>UncaughtException</c>（尽力而为）。</summary>
    private readonly CrashLog _crashLog;

    /// <summary>会话打开时命中"同 key 的未通知崩溃记录"的会话级标记（spec §4.8.1 / §7.2-27）；会话期内保持。</summary>
    private volatile bool _crashDetectedAtOpen;

    /// <summary>当前重试的取消源（退避 sleep 与重试请求在飞时有效）；<c>null</c> = 没有重试在跑（spec §4.4.1）。</summary>
    /// <remarks>写：loop 线程（重试排定时建、<c>EndRetry</c>/<see cref="Dispose"/> 清）；读：<see cref="AbortAsync"/> /
    /// <see cref="AbortRetryAsync"/>（任意线程）——一律 <see cref="Volatile.Read{T}"/> / <see cref="Interlocked.Exchange{T}(ref T, T)"/>，
    /// 清掉后先 <c>Exchange</c> 再 <c>Dispose</c>，并发 <c>Cancel()</c> 撞到已 Dispose 的 CTS 由 <see cref="ObjectDisposedException"/> 兜住。</remarks>
    private CancellationTokenSource? _retryAbort;

    private SessionFacts? _facts;
    private ContextAssembler? _context;
    private ToolRegistry? _tools;
    private IReadOnlyList<IToolGuard>? _guards;
    private AgentSessionOptions? _options;
    private IPiUnityHost? _host;
    private EventDispatcher? _dispatcher;
    private IModelPort? _models;
    private ModelController? _model;
    private ArtifactStore? _artifacts;
    private ResultGate? _resultGate;
    private Compactor? _compactor;
    private BranchSummarizer? _branch;
    private ExtensionRegistry? _extensions;
    private RepeatGuard? _repeat;
    private ContextSnapshotRecorder? _snapshots;
    private volatile bool _closing;

    /// <summary><c>SessionClosing</c> 只发一次的守卫：<c>0</c> = 未发，<c>1</c> = 已发（<see cref="Interlocked.Exchange(ref int, int)"/> 原子置位）。</summary>
    /// <remarks>先到先得：容器路径（<c>SetWorldAsync</c> / <c>CloseAllAsync</c> / host <c>DisposeAsync</c>）与裸
    /// <c>DisposeAsync</c> / <see cref="QuiesceAsync"/> 可能先后调用 <see cref="BeginClosing"/>——首次调用的原因保留、事件只发一条（spec §4.8.3）。</remarks>
    private int _closingPublished;

    // —— 消息注入（P5.8，spec §4.6 / §7.2-16 / §7.2-24）——
    // 忙时（_gate.CurrentCount == 0：run / 压缩 / 导航 / 注册事务持门）注入的普通消息先进 _pendingInjected，
    // 在各持门操作释放门 / 租约**之后**的统一 flush 点按序落盘（保序：本轮所有 tool_result 之后才出现 custom_message）。
    // _pendingTriggerTurns 是「待起一轮」标记：_opened == false（装配期）时留着，MarkOpened 后由 PumpInjectedTurns 起步。
    // 三者都由 _injectedGate 护；_opened 用 volatile（MarkOpened 写、任意线程读）。
    private readonly object _injectedGate = new object();
    private readonly List<InjectedMessage> _pendingInjected = new List<InjectedMessage>();
    private readonly List<string> _pendingTriggerTurns = new List<string>();
    private volatile bool _opened;

    // 注入批落盘的串行门（F2 residual）：边界 flush 与注入方自排的 drain 可能并发调用 FlushPendingInjectedAsync——
    // 串行化保证批次快照 / 写盘顺序 / 计数收尾不交错（避免两批同时写盘导致后入队的消息先落盘）。
    // 锁序：_gate（drain 占门时）→ _flushGate → _injectedGate；Flush 自身不回头拿 _gate。
    private readonly SemaphoreSlim _flushGate = new SemaphoreSlim(1, 1);

    /// <summary>当前异步流持有会话门（<see cref="_gate"/>）的深度；<c>&gt; 0</c> = 门在手里（spec §4.13；D-353）。</summary>
    /// <remarks>
    /// <para><b>四个入口各自在同一方法内成对 +1 / −1</b>（AsyncLocal 只向被 await 的调用传播，不向调用方回写）：
    /// <see cref="RunCoreAsync"/>（入口 / 外层 finally）、<see cref="CompactAsync"/>（拿门后 / 放门 finally）、
    /// <see cref="NavigateTreeAsync"/>（拿门后 / 放门 finally）、<see cref="ExtensionRegistry.RegisterAsync"/>（拿两道门后 / 释放前）。</para>
    /// <para>判重入（等门会自锁）：<see cref="IsGateReentrant"/> 供扩展注册入口；本类的 <see cref="CompactAsync"/> /
    /// <see cref="NavigateTreeAsync"/> / <see cref="WaitRegistrationLeaseAsync"/> 直接看它。</para>
    /// </remarks>
    private readonly AsyncLocal<int> _runDepth = new AsyncLocal<int>();

    /// <summary>销毁状态：<c>0</c> = 未拆，<c>1</c> = 已拆（<see cref="Interlocked.Exchange"/> 原子置位，终审 Finding D）。</summary>
    private int _disposed;

    /// <summary>看门狗连续重启次数（P5.9 spec §4.6）：<see cref="Interlocked"/> 读写；run <c>Completed</c> 时归零。</summary>
    /// <remarks>「连续」= 自上次 <c>Completed</c> 以来的自动中止次数；失败 / 中止的 run 不清零（spec §4.6）。</remarks>
    private int _watchdogRestarts;

    /// <summary>看门狗中止任务在飞标记（<c>0</c> / <c>1</c>）：<see cref="Interlocked.CompareExchange(ref int, int, int)"/> 防止同一时刻重复排 abort（spec §4.6）。</summary>
    private int _watchdogAbortInFlight;

    /// <summary>看门狗放弃态抢占标记（<c>0</c> / <c>1</c>）：保证 <c>GiveUp</c> 的 <c>FatalError</c> 写点只跑一次；<c>Completed</c> 时归零。</summary>
    private int _watchdogGiveUpClaimed;

    /// <summary>当前活跃的 run（§4.7 ① 的快照对象）或 <c>null</c>。写：loop 线程（持门，并在放门之前清）；读：<see cref="AbortAsync"/>（任意线程）。</summary>
    private ActiveRun? _activeRun;

    /// <summary>空闲信号（§4.8）：会话进入空闲时完成，<see cref="WaitForIdleAsync"/> 等它。</summary>
    /// <remarks>
    /// <para><b>只在"已完成"时换新</b>（<see cref="EnsureIdleSignal"/>）：未完成的那一颗要留给已经在等的人——换了他们永远醒不来。</para>
    /// <para>写用 <see cref="Interlocked"/> / <see cref="Volatile"/>：写者是 loop 线程（run 起止）与等待者（换新），读侧是任意线程。</para>
    /// </remarks>
    private TaskCompletionSource<bool> _idle = NewIdleSignal();

    /// <summary>装配：只存引用（<paramref name="models"/> 可为 <c>null</c> = 没有模型来源）。</summary>
    /// <param name="facts">事实底座（索引 + 落盘）。</param>
    /// <param name="context">上下文装配件（P5.6 起：四段 system 与资源目录）。</param>
    /// <param name="tools">工具册：run 里用它的 active 适配器快照（<c>context.Tools</c> / <c>PrepareNextTurn</c>）、
    /// Guard 链（<c>BeforeToolCall</c>）与嵌套调用记录（<c>TryTakeNestedCalls</c>）；<c>RunCoreAsync</c> 顶部捕获局部引用。</param>
    /// <param name="guards">写保护链（本段不解引用）。</param>
    /// <param name="options">会话装配输入：本段要 <c>SessionKey</c>（状态）、<c>SystemPrompt</c> 与 <c>ThinkingLevel</c>（投影）。</param>
    /// <param name="host">环境适配器（P5.6 起取 <see cref="IPiUnityHost.Files"/> 建 <see cref="ArtifactStore"/>）。</param>
    /// <param name="events">事件分发器：<see cref="SessionState"/> 的 <c>PhaseChanged</c> 由它发；与 <see cref="ExtensionHost"/> /
    /// <see cref="Host.AgentSession"/> 拿的是<b>同一个实例</b>。</param>
    /// <param name="models">模型端口；<c>null</c> = 没有（P5.4 的生产路径，<c>RunAsync</c> 会抛）。</param>
    /// <param name="state">会话运行态；装配链在 <c>session</c> 步造好，与 <see cref="ToolRegistry"/> 共用同一份（P5.5 起）。</param>
    /// <param name="settings">Host 级配置（<see cref="PiSettings"/>，P5.8 起从 <c>SessionHost → AgentSessionFactory → 本 ctor</c> 下传）；
    /// <c>null</c> = 取 <c>new PiSettings()</c> 的默认 <c>HealthPolicy</c> / <c>RetryPolicy</c>——既有直接构造的测试不必改。
    /// <see cref="PiSettings.HealthPolicy"/> / <see cref="PiSettings.RetryPolicy"/> 为 <c>null</c> 时各自回落默认实例（不抛）。</param>
    /// <param name="retryDelay">退避延迟接缝（spec §4.4.4）：<c>null</c> → <see cref="Task.Delay(TimeSpan, CancellationToken)"/>；
    /// 测试注入立即完成或可阻塞的假实现（不传即默认，生产路径不经这里）。</param>
    /// <param name="cacheWarmDelay">预热定时器延迟接缝（spec §4.5）：<c>null</c> → <see cref="Task.Delay(TimeSpan, CancellationToken)"/>。</param>
    /// <param name="cacheWarmNowTicks">预热时钟接缝（spec §4.5）：<c>null</c> → <see cref="Stopwatch.GetTimestamp()"/>。</param>
    /// <param name="crashLog">崩溃日志（spec §4.8.2）：<c>SessionHost</c> 经工厂传入同一实例；<c>null</c> = 自建 <c>new CrashLog(host.Files)</c>
    /// （直接构造 loop 的单测不必改）。</param>
    /// <param name="artifacts">工具结果 artifact 仓库（P6 spec §4.9）：工厂提前造好、与内置 <c>read</c> 共用同一实例；
    /// <c>null</c> = 自建 <c>new ArtifactStore(host.Files, facts.Store?.Location)</c>（直接构造 loop 的单测不必改）。</param>
    /// <remarks>
    /// <para><b>参数从 <c>ModelOptions?</c> 换成整份 <see cref="AgentSessionOptions"/></b>（spec §7.12）：本段要的不止模型，
    /// 还有 <c>SystemPrompt</c> 与 <c>ThinkingLevel</c>——再开两个参数只会让装配链多两处"传什么"。</para>
    /// <para><b><paramref name="options"/> 与 <paramref name="state"/> 判空</b>：<paramref name="options"/> 这一位以前是
    /// <c>ModelOptions?</c>，"传 null"是合法写法；现在它必填，残留的 <c>null</c> 必须在构造当场炸，不能等到第一次 run 的 ⑤ 才
    /// <c>NullReferenceException</c>。<paramref name="state"/> 同理——它从 P5.5 起由工厂注入（第 ④ 步的
    /// <see cref="ToolRegistry"/> 已经拿它写了 <c>ActiveToolNames</c>），loop 不再自己 <c>new</c>，否则两边各有一份状态。</para>
    /// </remarks>
    internal AgentLoop(
        SessionFacts facts,
        ContextAssembler context,
        ToolRegistry tools,
        IReadOnlyList<IToolGuard> guards,
        AgentSessionOptions options,
        IPiUnityHost host,
        EventDispatcher events,
        IModelPort? models,
        SessionState state,
        PiSettings? settings = null,
        Func<TimeSpan, CancellationToken, Task>? retryDelay = null,
        Func<TimeSpan, CancellationToken, Task>? cacheWarmDelay = null,
        Func<long>? cacheWarmNowTicks = null,
        CrashLog? crashLog = null,
        ArtifactStore? artifacts = null)
    {
        if (options is null) throw new ArgumentNullException(nameof(options));
        if (state is null) throw new ArgumentNullException(nameof(state));

        // P5.8 配置通道：SessionHost 的 PiSettings 经工厂的可选参数落到这里；没传（直接构造 loop 的单测）
        // 取 new PiSettings() 的两项默认——与 PiSettings 的默认值只有一个真相。
        // Finding 9：init 属性可被赋 null——两项各自回落默认实例（比构造当场炸更友好，也与「不传 = 默认」同口径）。
        var effectiveSettings = settings ?? new PiSettings();
        _healthPolicy = effectiveSettings.HealthPolicy ?? new HealthPolicy();
        _retryPolicy = effectiveSettings.RetryPolicy ?? new RetryPolicy();

        _facts = facts;
        _context = context;
        _tools = tools;
        _guards = guards;
        _options = options;
        _host = host;
        _dispatcher = events;
        _models = models;

        // SessionState 由装配链在 "session" 步造好（P5.5）：与 ToolRegistry 共用同一份，这里只接引用。
        State = state;
        Queue = new TriggerQueue();

        // 健康监督（P5.8 spec §4.8.1）：判定读同一份 Status；crashDetectedAtOpen 由工厂置位的会话级标记提供。
        _supervisor = new Supervisor(state, _healthPolicy, () => _crashDetectedAtOpen);

        // 自动重试（P5.8 spec §4.4）：策略快照 + 初值开关（= policy.Enabled，只在此读一次；此后会话级开关是唯一判据）。
        // 写进 Status.AutoRetryEnabled——不经 loop 构造的裸 SessionState 仍是 false（SessionStateTests 的零值断言不动）。
        _retry = new RetryController(_retryPolicy, _retryPolicy.Enabled, retryDelay);
        State.SetAutoRetryEnabled(_retry.Enabled);

        // 模型控制五成员 + 三槽（spec §4.6 / §4.7）：控制器自有锁，本类只在 _gate 内调它的 *Now 路径。
        // 构造当场扫一次分支（初值 = 分支最后一条 model_change / assistant 的物理模型），早于任何 run。
        _model = new ModelController(facts, state, events, options, models);

        // P5.6 装配（spec §4.11 / §4.13）：工具结果闸门（host.Files 落 artifact）与压缩编排（三回调指回本类）。
        // Compactor 依赖 _model，必须在它之后建。
        var resolvedHost = host ?? throw new ArgumentNullException(nameof(host));
        _artifacts = artifacts ?? new ArtifactStore(resolvedHost.Files, facts.Store?.Location);
        // 崩溃日志（P5.8 spec §4.8.2）：工厂传同一实例；直接构造 loop 未传时自建一份（同一 host.Files 的 crashes.json）。
        _crashLog = crashLog ?? new CrashLog(resolvedHost.Files);
        _resultGate = new ResultGate(new ToolResultGate(_artifacts), facts);
        _compactor = new Compactor(
            facts, state, events, options, models, _model,
            SnapshotSystemMessage, MeasureTokensAsync, RefreshMessagesFromPath);

        // 分支摘要器（spec §4.10 / §7.11）：落点与事件仍归本类，它只收集 / 数漂移 / 调模型 / 可中止。
        _branch = new BranchSummarizer(facts, state, events, models, _model, options, tools);

        // R16 重复调用守卫（36 §3.3）：诊断回调指回 facts；每个 run 起点在 RunCoreAsync 里 Reset（不动策略）。
        _repeat = new RepeatGuard(facts is null ? null : new Action<string>(facts.ReportDiagnostic));

        // R17 上下文溯源（spec §4.7 / §7.2-13）：装配后先取当前分支最后一条 snapshot 作基线
        // （解析失败当作没有）；PrepareRequest 比对后写、NavigateTreeAsync 后重取。
        _snapshots = facts is null ? null : new ContextSnapshotRecorder(facts);
        _snapshots?.Reseed();

        // 缓存预热（P5.8 spec §4.5）：初值 = options.Model?.CacheWarming ?? Off；扩展决策链按调用时读 _extensions
        // （AttachExtensions 晚于本处，闭包在定时器到点才解引用）。默认延迟 / 时钟可注入（测试用）。
        _warmer = new CacheWarmer(
            facts!,
            State,
            models,
            evt => _extensions?.EvaluateCacheWarmingDecision(evt),
            options.Model?.CacheWarming ?? CacheWarmingMode.Off,
            cacheWarmDelay,
            cacheWarmNowTicks);
    }

    /// <summary>健康判定阈值（P5.8 配置通道的出口；<see cref="PiSettings.HealthPolicy"/> 的快照）。</summary>
    internal HealthPolicy HealthPolicy => _healthPolicy;

    /// <summary>重试策略（P5.8 配置通道的出口；<see cref="PiSettings.RetryPolicy"/> 的快照）。</summary>
    internal RetryPolicy RetryPolicy => _retryPolicy;

    /// <summary>崩溃日志（spec §4.8.2；Task 12 的 <c>BuildDiagnosticsAsync</c> 经 <c>AgentSession → 本属性</c> 读）。</summary>
    internal CrashLog CrashLog => _crashLog;

    /// <summary>宿主给的存档根（P6 <see cref="IWorkspaceRootSource"/>）；不实现 / 未给 → <c>null</c>（无物理工作区）。</summary>
    /// <remarks>轮转（<see cref="SessionRotation"/>）、健康 / 诊断的 64 MB 提示与内置工具共用同一个来源；宿主没实现就是 <c>null</c>。</remarks>
    internal string? WorkspaceRoot => (_host as IWorkspaceRootSource)?.WorkspaceRoot;

    /// <summary>标会话级 <c>crashDetectedAtOpen</c>（spec §4.8.1 / §7.2-27）：工厂在 <c>CrashDetected</c> 命中同 key 记录时调；会话期内保持。</summary>
    internal void MarkCrashDetectedAtOpen() => _crashDetectedAtOpen = true;

    /// <summary>健康报告（spec §4.8.1；<c>AgentSession.GetHealthAsync</c> 的转发目标）：<c>ct</c> 只取消等待。</summary>
    /// <remarks>P6 spec §4.12：主档 &gt; <see cref="SessionRotation.WarnThresholdBytes"/> 时把提示片段拼进 <see cref="HealthReport.Detail"/>
    /// （已有 Detail 用 <c>"; "</c> 接在后面）；<see cref="HealthReport.Verdict"/> / <see cref="HealthReport.Issue"/> 不动——
    /// 轮转是维护提示，不是健康故障。</remarks>
    /// <exception cref="ObjectDisposedException">loop 已 <see cref="Dispose"/>。</exception>
    internal Task<HealthReport> GetHealthAsync(CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        var facts = _facts ?? throw new ObjectDisposedException(nameof(AgentLoop));
        var dispatcher = _dispatcher ?? throw new ObjectDisposedException(nameof(AgentLoop));
        var report = _supervisor.GetHealth(facts, dispatcher);
        var warn = SessionRotation.SessionFileSizeWarning(WorkspaceRoot, facts);
        if (warn is not null)
            report = report with { Detail = string.IsNullOrEmpty(report.Detail) ? warn : report.Detail + "; " + warn };
        return Task.FromResult(report);
    }

    /// <summary>崩溃记录（spec §4.8.2；<c>AgentSession.GetCrashesAsync</c> 的转发目标）：读 <c>crashes.json</c>，旧 → 新。</summary>
    /// <exception cref="ObjectDisposedException">loop 已 <see cref="Dispose"/>。</exception>
    internal Task<IReadOnlyList<CrashRecord>> GetCrashesAsync(CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        return _crashLog.ReadAsync(ct);
    }

    /// <summary>看门狗帧钩子（P5.9 spec §4.6）：由 <c>AgentSession.OnFrame</c> 每帧调；非阻塞，返回本次启动的后台工作完成 Task（无工作返回 <see cref="Task.CompletedTask"/>）。<b>从不抛</b>。</summary>
    /// <param name="nowTicks"><see cref="Stopwatch.GetTimestamp"/> 口径的"现在"。</param>
    /// <remarks>
    /// <para><b>不持门、不阻塞主线程</b>：判定是纯函数 <see cref="Watchdog.Decide"/>；<c>Restart</c> 的 <c>AbortAsync(AbortReason.Supervisor)</c>
    /// 与 <c>CrashLog.RecordAsync</c> 都在后台任务里做（在 Pump 线程同步等 <c>AbortAsync</c> 会等满 <c>AbortTimeout</c>）。</para>
    /// <para><b><c>Restart</c></b>：<see cref="_watchdogAbortInFlight"/> 的 CAS 保证同一时刻只排一个 abort；每次排成功把 <see cref="_watchdogRestarts"/> +1 并记
    /// <see cref="CrashKind.ThreadDeath"/>（消息含判死瞬间的 Phase 与未心跳 ms）。后台任务全 try/catch，不逃出未观测异常。</para>
    /// <para><b><c>GiveUp</c></b>：<c>State.IsWatchdogAbandoned</c> 早退 + <see cref="_watchdogGiveUpClaimed"/> 抢占保证只置位 / 只写一条
    /// <see cref="CrashKind.FatalError"/>（消息含超限时的重启次数）；之后 <c>Supervisor</c> 经 <c>GetHealth</c> 读放弃态给出 <c>Faulted / RepeatedFailure</c>。</para>
    /// <para><b>no-op</b>：<c>_closing</c> 或已 Dispose（<see cref="_disposed"/>）直接返回；<c>Idle</c> / 心跳 0 / 未超时由 <see cref="Watchdog.Decide"/> 判 <c>None</c>。</para>
    /// </remarks>
    internal Task WatchdogTick(long nowTicks)
    {
        if (_closing || Volatile.Read(ref _disposed) != 0) return Task.CompletedTask;

        var state = State;
        var status = state.Status;
        var restarts = Volatile.Read(ref _watchdogRestarts);
        var action = Watchdog.Decide(status, _healthPolicy, restarts, nowTicks);

        if (action == WatchdogAction.Restart)
        {
            if (Interlocked.CompareExchange(ref _watchdogAbortInFlight, 1, 0) != 0) return Task.CompletedTask;
            Interlocked.Increment(ref _watchdogRestarts);

            var elapsedMs = Watchdog.SinceLastHeartbeatMs(status.LastHeartbeatTicks, nowTicks);
            var crashLog = _crashLog;
            var sessionKey = _options?.SessionKey;
            var phase = status.Phase;
            return Task.Run(async () =>
            {
                try
                {
                    try { await AbortAsync(AbortReason.Supervisor).ConfigureAwait(false); } catch { }
                    try
                    {
                        if (crashLog is not null)
                        {
                            await crashLog.RecordAsync(
                                CrashKind.ThreadDeath,
                                "看门狗判定卡死：Phase=" + phase + "，已 " + elapsedMs + "ms 未心跳",
                                stack: null,
                                sessionKey,
                                CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                    catch { }
                }
                finally
                {
                    Interlocked.Exchange(ref _watchdogAbortInFlight, 0);
                }
            });
        }

        if (action == WatchdogAction.GiveUp)
        {
            if (state.IsWatchdogAbandoned) return Task.CompletedTask;
            if (Interlocked.CompareExchange(ref _watchdogGiveUpClaimed, 1, 0) != 0) return Task.CompletedTask;

            state.SetWatchdogAbandoned(true);
            var crashLog = _crashLog;
            var sessionKey = _options?.SessionKey;
            var used = restarts;
            return Task.Run(async () =>
            {
                try
                {
                    if (crashLog is not null)
                    {
                        await crashLog.RecordAsync(
                            CrashKind.FatalError,
                            "看门狗已放弃自动恢复：重启次数超限（" + used + "）",
                            stack: null,
                            sessionKey,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch { }
            });
        }

        return Task.CompletedTask;
    }

    /// <summary>本会话的运行态：<c>Messages</c> / <c>Status</c> / <c>Partial</c>（spec §4.4）。</summary>
    /// <remarks><b>写者只有本类</b>（在 <see cref="_gate"/> 之内）：<c>AgentSession</c> 只转发读面。</remarks>
    internal SessionState State { get; }

    /// <summary>两条待消费队列：steer / followUp（spec §4.3）。</summary>
    /// <remarks><b>入队走 <see cref="Enqueue"/></b>（顺带刷新 <see cref="State"/> 与叫醒空闲等待者）；出队在 <see cref="RunAsync"/>
    /// ⑦ 的两个钩子里（<see cref="TakeQueuedMessages"/>）；收尾 <c>Clear</c> 出来的剩余项进 <see cref="RunResult.PendingAtEnd"/>
    /// （⑧，<c>23</c> 附四）。关闭后拒收入队由 <see cref="BeginClosing"/> 置 <see cref="TriggerQueue.Accepting"/> = <c>false</c>。</remarks>
    internal TriggerQueue Queue { get; }

    /// <summary>模型控制器（spec §4.6 / §4.7）：五个控制成员与三槽的落点。<c>Dispose</c> 后访问抛 <see cref="ObjectDisposedException"/>。</summary>
    /// <remarks>字段在 ctor 里建、在 <see cref="Dispose"/> 里置空；run 路径不读这个属性，而是在 <see cref="RunCoreAsync"/> 顶部捕获局部引用。</remarks>
    internal ModelController Model => _model ?? throw new ObjectDisposedException(nameof(AgentLoop));

    /// <summary>压缩编排（spec §4.8）：<c>RunAsync</c> 的 11 步、<c>AbortAsync</c>、自动阈值与启用槽。<c>Dispose</c> 后访问抛 <see cref="ObjectDisposedException"/>。</summary>
    /// <remarks>字段在 ctor 里建、在 <see cref="Dispose"/> 里置空；run 路径不读这个属性，而是在 <see cref="RunCoreAsync"/> 顶部捕获局部引用。</remarks>
    internal Compactor Compactor => _compactor ?? throw new ObjectDisposedException(nameof(AgentLoop));

    /// <summary>R16 精确重复工具调用守卫（<c>36 §3.3</c>）：run 每起点 <see cref="RepeatGuard.Reset"/> 清零计数状态。<c>Dispose</c> 后访问抛 <see cref="ObjectDisposedException"/>。</summary>
    /// <remarks>字段在 ctor 里建、在 <see cref="Dispose"/> 里置空；run 路径不读这个属性，而是在 <see cref="RunCoreAsync"/> 顶部捕获局部引用。</remarks>
    internal RepeatGuard Repeat => _repeat ?? throw new ObjectDisposedException(nameof(AgentLoop));

    /// <summary>换模型：空闲立刻生效（<c>AppliedNow</c>），run 在跑则排队（<c>Queued</c>）等下一个请求边界（spec §4.7）。</summary>
    /// <param name="model">目标模型。</param>
    /// <returns>应用结果（<c>AppliedNow</c> / <c>Queued</c> / <c>Rejected</c>）。</returns>
    /// <remarks>
    /// <para><b>判空闲 = <see cref="_gate"/>.Wait(0) 成功</b>（spec §4.7）：run 的整个 <see cref="RunCoreAsync"/> 持门，
    /// 「拿到门」与「没有 run」是同一件事的原子快照。拿到门后同步调 <c>SetModelNow</c>（无 await）再放门。</para>
    /// <para><b>先捕获局部 <c>modelController</c></b>：并发 <see cref="Dispose"/> 会把 <see cref="_model"/> 置空，
    /// 捕获后手里的控制器照样能用（不会在判空与调用之间 NRE）。</para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">loop 已 <see cref="Dispose"/>。</exception>
    internal ModelChangeOutcome SetModel(ModelRef model)
    {
        var modelController = Model;
        ModelChangeOutcome outcome;
        if (_gate.Wait(0))
        {
            try
            {
                outcome = modelController.SetModelNow(model);
            }
            finally
            {
                _gate.Release();
                SchedulePostGateDrain();   // 持门窗口里排队的注入 / 待起一轮不能滞留（Finding 2）
            }
        }
        else
        {
            outcome = modelController.SetModelQueued(model);
        }

        // 缓存预热失效（P5.8 spec §4.5）：模型变了（生效或排队）→ 旧排定按 "conversation context changed" 停掉；
        // 被拒（校验没过）什么也没变，不动。
        if (outcome.Status != ModelChangeStatus.Rejected)
            _warmer?.Invalidate("conversation context changed");

        return outcome;
    }

    /// <summary>设思考档位：空闲立刻生效，run 在跑则排队（spec §4.7）。返回实际生效的档位（clamp 后）。</summary>
    /// <param name="level">请求的档位。</param>
    /// <exception cref="ObjectDisposedException">loop 已 <see cref="Dispose"/>。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> 不是六档之一。</exception>
    internal ThinkingLevel SetThinkingLevel(ThinkingLevel level)
    {
        var modelController = Model;
        if (_gate.Wait(0))
        {
            try
            {
                return modelController.SetThinkingLevelNow(level);
            }
            finally
            {
                _gate.Release();
                SchedulePostGateDrain();
            }
        }

        return modelController.SetThinkingLevelQueued(level);
    }

    /// <summary>设生成参数（按 <c>OpenToPlayer</c> 掩码合并）：空闲立刻生效，run 在跑则排队（spec §4.7）。</summary>
    /// <param name="p">玩家请求的值；<c>null</c> 字段 = 不改。</param>
    /// <returns>合并后的生效值。</returns>
    /// <exception cref="ObjectDisposedException">loop 已 <see cref="Dispose"/>。</exception>
    /// <exception cref="ArgumentNullException"><paramref name="p"/> 为 <c>null</c>。</exception>
    internal GenerationParams SetGenerationParams(GenerationParams p)
    {
        var modelController = Model;
        if (_gate.Wait(0))
        {
            try
            {
                return modelController.SetGenerationParamsNow(p);
            }
            finally
            {
                _gate.Release();
                SchedulePostGateDrain();
            }
        }

        return modelController.SetGenerationParamsQueued(p);
    }

    /// <summary>限定可切换的模型集合（纯内存、不判空闲，spec §4.7；存副本、空 = 不限）。</summary>
    /// <param name="scope">模型引用集合。</param>
    /// <returns>内部存的那份拷贝。</returns>
    /// <exception cref="ObjectDisposedException">loop 已 <see cref="Dispose"/>。</exception>
    internal IReadOnlyList<ModelRef> SetModelScope(IReadOnlyList<ModelRef> scope) => Model.SetModelScope(scope);

    /// <summary>全部思考档位（恒六档 <c>Minimal → Max</c>；纯内存、不判空闲，spec §4.6 ⑤）。</summary>
    /// <exception cref="ObjectDisposedException">loop 已 <see cref="Dispose"/>。</exception>
    internal IReadOnlyList<ThinkingLevel> GetAvailableThinkingLevels() => Model.GetAvailableThinkingLevels();

    /// <summary>当前的上下文用量 + 三分类分段估算（spec §4.6；<c>AgentSession.GetContextUsageAsync</c> 的转发目标）。</summary>
    /// <param name="ct">取消：入口检查一次，并透传给工具目录读取。</param>
    /// <returns>用量快照：<c>Tokens</c> 是完整估算（无实测 usage 时含 system / tools），<c>Sections</c> 恒三项。</returns>
    /// <remarks>
    /// <para><b>纯内存 + 一次 <c>GetCatalogAsync</c></b>：现投影、现拼 system，<b>不持 <see cref="_gate"/></b>——
    /// 并发 run 中读到的是某一瞬间的投影（spec §4.5 / §4.6）。</para>
    /// <para><b>与 <c>Status.ContextTokens</c> 可能不同</b>（spec §7.12）：这里是「现在投影」的估算，后者是「上一轮实际 usage」。</para>
    /// <para><b>判空</b>：已 <see cref="Dispose"/> 的 loop 四个依赖字段为 <c>null</c> → <see cref="ObjectDisposedException"/>。</para>
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> 已取消。</exception>
    /// <exception cref="ObjectDisposedException">loop 或工具册已 <see cref="Dispose"/>。</exception>
    /// <exception cref="InvalidOperationException">人设估算超过上下文窗口（<see cref="ContextAssembler.BuildSystemPrompt"/>）。</exception>
    internal async Task<ContextUsage> GetContextUsageAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // 局部捕获 + 判空：Dispose 会把依赖字段置 null（spec §4.9）。
        var facts = _facts ?? throw new ObjectDisposedException(nameof(AgentLoop));
        var options = _options ?? throw new ObjectDisposedException(nameof(AgentLoop));
        if (_context is null) throw new ObjectDisposedException(nameof(AgentLoop));
        var tools = _tools ?? throw new ObjectDisposedException(nameof(AgentLoop));

        var projection = Projector.Project(facts.Index.Path, options.ThinkingLevel,
            r => VirtualModelRouter.IsRegisteredVirtual(_models, r));
        var catalog = await tools.GetCatalogAsync(ct).ConfigureAwait(false);
        var active = catalog.Where(t => t.IsActive).ToArray();

        return ComputeUsage(projection, SystemTextFor(projection), active, State.Status.ContextWindow);
    }

    /// <summary>构建上下文预览（spec §4.5；<c>AgentSession.BuildContextPreviewAsync</c> 的转发目标）。</summary>
    /// <param name="ct">取消：入口检查一次，并透传给工具目录读取。</param>
    /// <returns>预览快照：system 文本、不含 system 的投影消息、active 工具目录项、三分类分段。</returns>
    /// <remarks>
    /// <para><b>快照、不持 <see cref="_gate"/></b>：与 <see cref="GetContextUsageAsync"/> 同一口径，只读
    /// <c>Index.Path</c> 与 <see cref="State"/> 的快照；并发 run 中读到的是某一瞬间的投影（允许）。</para>
    /// <para><b>有压缩快照时</b> system 取快照文本、消息里剥掉那条 system（§7.16-6 的等式）；否则现拼四段。</para>
    /// <para><b>persona 超窗</b>由 <see cref="ContextAssembler.BuildSystemPrompt"/> 抛 <see cref="InvalidOperationException"/>
    /// （与 ⑤ 一致，不被吞掉）。</para>
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> 已取消。</exception>
    /// <exception cref="ObjectDisposedException">loop 或工具册已 <see cref="Dispose"/>。</exception>
    /// <exception cref="InvalidOperationException">人设估算超过上下文窗口（<see cref="ContextAssembler.BuildSystemPrompt"/>）。</exception>
    internal async Task<ContextPreview> BuildContextPreviewAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // 局部捕获 + 判空：Dispose 会把依赖字段置 null（spec §4.9）。
        var facts = _facts ?? throw new ObjectDisposedException(nameof(AgentLoop));
        var options = _options ?? throw new ObjectDisposedException(nameof(AgentLoop));
        if (_context is null) throw new ObjectDisposedException(nameof(AgentLoop));
        var tools = _tools ?? throw new ObjectDisposedException(nameof(AgentLoop));

        var projection = Projector.Project(facts.Index.Path, options.ThinkingLevel,
            r => VirtualModelRouter.IsRegisteredVirtual(_models, r));
        var catalog = await tools.GetCatalogAsync(ct).ConfigureAwait(false);
        var active = catalog.Where(t => t.IsActive).ToArray();

        var systemText = SystemTextFor(projection);
        var messages = projection.HasCompactionSystemSnapshot
            ? projection.Messages.Skip(1).ToArray()
            : projection.Messages;
        var usage = ComputeUsage(projection, systemText, active, State.Status.ContextWindow);

        return new ContextPreview(systemText, messages, active, usage.Sections);
    }

    /// <summary>手动压缩（spec §4.8；<c>AgentSession.CompactAsync</c> 的转发目标）。</summary>
    /// <param name="mode">压缩时机：只允许 <see cref="CompactionMode.AfterRun"/> / <see cref="CompactionMode.Interrupt"/>。</param>
    /// <param name="p">压缩参数（自定义要求 + 目标比例）；<c>null</c> = 默认。</param>
    /// <param name="ct">取消：等门时取消 → 返回 <c>Cancelled</c>（不抛）；拿门后透传给 <see cref="Compactor.RunAsync"/>。</param>
    /// <returns>压缩结果报告；业务失败编码在 <see cref="CompactionResult.Status"/> 里而不抛。</returns>
    /// <remarks>
    /// <para><b>与 run 共用 <see cref="_gate"/></b>（spec §7.6）：<c>AfterRun</c> 在 run 在飞时自然排到本轮结束；
    /// <c>Interrupt</c> 先 <see cref="AbortAsync"/> 停掉当前 run，再等门再压。</para>
    /// <para><b>重入守卫</b>（spec §4.13 / §7.17-10）：run 内（工具 / 钩子）调这里时门在 run 手里，等门会自锁——
    /// 用 <see cref="_runDepth"/> 当场抛 <see cref="InvalidOperationException"/>。</para>
    /// <para><b>可取消的排队</b>（spec §7.17-10）：等门用登记进 <see cref="Compactor"/> pending 集合的 linked CTS；
    /// <see cref="AbortCompactionAsync"/> 取消它 → 立刻以 <c>Cancelled</c> 返回，不会在 abort 之后又自己开压。</para>
    /// <para><b>空闲信号</b>（§7.17-9）：拿门后先备好未完成的信号，放门之后才 <see cref="SignalIdle"/>——
    /// 压缩期间 <c>IsCompacting == true</c> 让 <c>IsIdle</c> 为 false，<see cref="WaitForIdleAsync"/> 的等者要等压缩真正结束才醒。</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> 不是 AfterRun / Interrupt。</exception>
    /// <exception cref="InvalidOperationException">在 run 内调用（重入）。</exception>
    /// <exception cref="ObjectDisposedException">loop 已 <see cref="Dispose"/>。</exception>
    internal async Task<CompactionResult> CompactAsync(CompactionMode mode, CompactionParameters? p, CancellationToken ct)
    {
        if (mode != CompactionMode.AfterRun && mode != CompactionMode.Interrupt)
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "未知的压缩时机");

        var compactor = Compactor;
        if (_runDepth.Value > 0)
            throw new InvalidOperationException("P5.6: 不能在 run 内调 CompactAsync（门在 run 手里，等门会自锁）");

        if (mode == CompactionMode.Interrupt)
            await AbortAsync(AbortReason.Caller).ConfigureAwait(false);

        CompactionResult? result = null;
        var held = false;
        var reqCts = compactor.BeginPending(ct);
        try
        {
            try
            {
                await _gate.WaitAsync(reqCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 等门被取消（调用方 ct 或 AbortCompactionAsync）：立刻以 Cancelled 返回，不抛（spec §7.8）。
                return new CompactionResult(CompactionStatus.Cancelled, null, 0, 0, 0, 0, TimeSpan.Zero, null, null);
            }

            held = true;
            _ = EnsureIdleSignal();

            // 心跳泵（spec §4.8.1）：压缩也可能很久，同样包一段泵；放门之前停泵并等收尾。
            var heartbeatCts = new CancellationTokenSource();
            var heartbeatTask = HeartbeatLoopAsync(heartbeatCts.Token);

            // 持门深度（D-353）：压缩期间 OnBeforeCompact 回调与 run 内同权——回调里重入注册 / 压缩 / 导航
            // 会看到深度 > 0 当场抛，而不是等门自锁。与放门 finally 的 −1 成对（同一方法内）。
            _runDepth.Value = _runDepth.Value + 1;
            try
            {
                result = await compactor.RunAsync(mode, p, reqCts.Token).ConfigureAwait(false);
                // 压缩真的写了新档 → 上下文变了，停掉旧的预热排定（P5.8 spec §4.5）。
                if (result is { Status: CompactionStatus.Completed })
                    _warmer?.Invalidate("conversation context changed");
            }
            finally
            {
                await StopHeartbeatAsync(heartbeatCts, heartbeatTask).ConfigureAwait(false);
                _runDepth.Value = _runDepth.Value - 1;
                _gate.Release();
            }
        }
        finally
        {
            compactor.EndPending(reqCts);

            if (held)
            {
                // 注入排队（P5.8 spec §4.6 / §7.2-24 + Finding 2/3）：门已释放 → 把压缩期间排队的注入按序落盘，
                // 再起待起一轮。flush 异常吞掉记诊断（不盖过压缩的原始异常、也不跳过 Pump），SignalIdle 必达。
                await FinishGateReleaseAsync().ConfigureAwait(false);
            }
        }

        return result!;
    }

    /// <summary>中止正在跑与排队中的压缩，并等正在跑的那一个真正停下（spec §4.8；<c>AgentSession.AbortCompactionAsync</c> 的转发目标）。</summary>
    /// <returns>完成时压缩已停；等门的请求已以 <c>Cancelled</c> 返回。<b>不抛</b>。</returns>
    /// <exception cref="ObjectDisposedException">loop 已 <see cref="Dispose"/>。</exception>
    internal Task AbortCompactionAsync() => Compactor.AbortAsync();

    /// <summary>装配扩展注册表（P5.7）：本方法是<b>唯一</b>一处把 <c>OnBeforeCompact</c> 接到 <see cref="Compactor"/> 上的地方。</summary>
    /// <param name="registry">扩展注册表（<c>ExtensionRegistry.RunBeforeCompactAsync</c> 作为压缩前的裁决链）。</param>
    /// <remarks>
    /// <para><b>为何只在这里接</b>（<c>18</c> §拦截点表）：压缩编排在 <see cref="Compactor"/>，扩展链在
    /// <see cref="ExtensionRegistry"/>；两边各自知道自己的细节，只有装配点知道"谁挂谁"。多接一处就会出现
    /// 两条链或后挂的悄悄盖掉前一个。</para>
    /// <para><b>veto 语义</b>：链返回 <c>Allow = false</c> 时只否决这一次压缩（不换算法、不改进压缩态）；
    /// 全放行或没有扩展 → <c>null</c>，照常压缩。导航前链不挂在这里，由 <see cref="NavigateTreeAsync"/> 在
    /// 可选摘要之前直接问 <see cref="ExtensionRegistry.RunBeforeNavigateAsync"/>。</para>
    /// <para><b>线程</b>：装配期调用（工厂第 ⑧ 步 / 测试夹具）；接上之后 <c>_extensions</c> 由
    /// <see cref="NavigateTreeAsync"/> 在持门时捕获局部引用。已 <see cref="Dispose"/> 的 loop 拒绝接线。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="registry"/> 为 <c>null</c>。</exception>
    /// <exception cref="ObjectDisposedException">loop 已 <see cref="Dispose"/>。</exception>
    internal void AttachExtensions(ExtensionRegistry registry)
    {
        if (registry is null) throw new ArgumentNullException(nameof(registry));
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(AgentLoop));

        _extensions = registry;
        Compactor.SetBeforeCompactHook(registry.RunBeforeCompactAsync);
    }

    /// <summary>会话树导航：挪 leaf、可选写分支摘要 / 漂移说明 / label，并重投影（spec §4.10 / §7.11；<c>AgentSession.NavigateTreeAsync</c> 的转发目标）。</summary>
    /// <param name="targetId">目标 entry id（必须在索引里）。</param>
    /// <param name="opts">导航选项：是否为被放弃分支写摘要、额外要求、新分支标签。</param>
    /// <param name="ct">取消：入口检查一次；摘要生成透传（中途取消 → 返回 <c>null</c>、什么都不落、照常返回）。</param>
    /// <remarks>
    /// <para><b>九步顺序即契约</b>（spec §4.10）：守卫 → 持门（有 run 在跑当场抛，照 pi 不排队）→ 取目标 / 公共祖先 /
    /// 被放弃条目 → 可选摘要（<see cref="State.SetIsCompacting"/> 包住）→ 数漂移写入 → 落点（先挪 leaf，再按需追加
    /// <see cref="BranchSummaryEntry"/> / 漂移说明 <see cref="SystemMessage"/> / <see cref="LabelEntry"/>）→ 重投影 +
    /// 同步状态（模型 / 档位 / <c>ContextTokens</c>）→ 最后发 <see cref="AgentSessionEventKind.Navigated"/>。</para>
    /// <para><b>摘要失败 / 取消什么都不落</b>：<see cref="BranchSummarizer.GenerateAsync"/> 返回 <c>null</c> 时直接返回——
    /// 不改 leaf、不写 entry、不发 <c>Navigated</c>（<see cref="AbortBranchSummaryAsync"/> 的取消也走这一支）。</para>
    /// <para><b>落点一律显式父</b>（<see cref="SessionFacts.AppendWithParentAsync"/>）：先 <c>SetLeaf(targetId)</c>，
    /// 其后每条追加挂在调用方指定的父上并推进 leaf（label 追加在摘要 / 漂移说明之后）。</para>
    /// <para><b><c>OnBeforeNavigate</c> 在 ④ 之后、⑤ 之前问</b>（P5.7）：未接扩展 → 不问；<c>Allow = false</c> → 当场抛
    /// <see cref="InvalidOperationException"/>（消息「导航被扩展拒绝」+ 非空理由），leaf / entry / 事件 / 摘要一律未动。
    /// 放行且 <c>DriftNote</c> 非空 → ⑥ 用它替换默认漂移文案（<c>writes == 0</c> 也按已注入处理）。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="targetId"/> 或 <paramref name="opts"/> 为 <c>null</c>。</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> 已取消。</exception>
    /// <exception cref="InvalidOperationException">在 run 内调用，或当前有 run 在运行；或导航被扩展拒绝（<c>OnBeforeNavigate</c>）。</exception>
    /// <exception cref="ArgumentException"><paramref name="targetId"/> 不在索引里。</exception>
    internal async Task NavigateTreeAsync(string targetId, NavigateOptions opts, CancellationToken ct)
    {
        // ① 守卫（顺序固定）
        if (targetId is null) throw new ArgumentNullException(nameof(targetId));
        if (opts is null) throw new ArgumentNullException(nameof(opts));
        ct.ThrowIfCancellationRequested();
        if (_runDepth.Value > 0)
            throw new InvalidOperationException("P5.6: 不能在 run 内调 NavigateTreeAsync");

        // ② 持门：有 run 在跑当场抛（照 pi，不排队）。门在 run 手里时等它就是自锁，所以 Wait(0)。
        if (!_gate.Wait(0))
            throw new InvalidOperationException("P5.6: 有 run 在运行，等它结束再导航（照 pi）");

        _ = EnsureIdleSignal();

        // 持门深度（D-353）：导航期间 OnBeforeNavigate 回调与 run 内同权——回调里重入注册 / 压缩 / 导航
        // 会看到深度 > 0 当场抛，而不是等门自锁。与放门 finally 的 −1 成对（同一方法内）。
        _runDepth.Value = _runDepth.Value + 1;
        try
        {
            // ③ 局部捕获（Dispose 会把字段置 null；与 RunCoreAsync 同款）
            var facts = _facts!;
            var options = _options!;
            var context = _context!;
            var tools = _tools!;
            var models = _models;
            var modelController = _model!;
            var branch = _branch!;
            var extensionRegistry = _extensions;
            var dispatcher = _dispatcher!;
            var snapshots = _snapshots!;

            var target = facts.Index.Get(targetId)
                ?? throw new ArgumentException($"找不到目标 entry：{targetId}", nameof(targetId));

            // ④ 被放弃的分支 = oldLeaf 父链上 common 之后的部分（root→leaf 正序）
            var oldLeafId = facts.Index.LeafId;
            var common = facts.Index.FindCommonAncestor(oldLeafId, targetId);
            var abandoned = BranchSummarizer.Collect(facts, oldLeafId, common);

            // ④′ 导航前链（OnBeforeNavigate）：在可选摘要之前问扩展——veto 当场抛 InvalidOperationException，
            //     不改 leaf、不写 entry、不发事件（摘要没发生，模型调用计数不动）；放行时非空 DriftNote 留到 ⑥ 覆盖默认文案。
            var navigateProposal = new NavigateProposal
            {
                FromLeafId = oldLeafId ?? string.Empty,
                TargetId = targetId,
                DiscardedCount = abandoned.Count,
                WillSummarize = opts.Summarize && abandoned.Count > 0,
                Label = opts.Label,
            };
            var navigateDecision = extensionRegistry is null
                ? null
                : await extensionRegistry.RunBeforeNavigateAsync(navigateProposal, ct).ConfigureAwait(false);
            if (navigateDecision is { Allow: false })
            {
                var vetoReason = string.IsNullOrEmpty(navigateDecision.DriftNote)
                    ? "导航被扩展拒绝"
                    : "导航被扩展拒绝：" + navigateDecision.DriftNote;
                throw new InvalidOperationException(vetoReason);
            }

            // ⑤ 可选分支摘要：失败 / 取消 → null → 不改 leaf、不写 entry、不发 Navigated
            BranchSummaryOutput? output = null;
            if (opts.Summarize && abandoned.Count > 0)
            {
                State.SetIsCompacting(true);
                try
                {
                    output = await branch.GenerateAsync(abandoned, opts.CustomInstructions, ct).ConfigureAwait(false);
                }
                finally
                {
                    State.SetIsCompacting(false);
                }

                if (output is null) return;
            }

            // ⑥ 漂移：被放弃分支里已成功落地的累加型写
            var writes = BranchSummarizer.CountDriftWrites(abandoned, tools);
            var injected = writes > 0;
            var driftNote = BranchSummarizer.DriftNote(writes);
            // 扩展给了非空 DriftNote → 替换默认文案（哪怕 writes > 0），且 writes == 0 也视为注入。
            if (navigateDecision is { DriftNote: { } extNote } && !string.IsNullOrEmpty(extNote))
            {
                driftNote = extNote;
                injected = true;
            }

            // ⑦ 落点（顺序固定）：先挪 leaf；全走显式父 + CancellationToken.None（与 §7.10 同口径）
            facts.Index.SetLeaf(targetId);
            var newLeaf = targetId;

            if (output is not null)
            {
                var summaryText = injected ? output.Summary + "\n\n" + driftNote : output.Summary;
                var entry = await facts.AppendWithParentAsync(
                    targetId,
                    new BranchSummaryEntry
                    {
                        FromId = common ?? targetId,
                        Summary = summaryText,
                        UsageStats = output.Usage,
                        FromHook = false,
                        Details = null,
                    },
                    CancellationToken.None).ConfigureAwait(false);
                newLeaf = entry.Id;
                dispatcher.Publish(
                    AgentSessionEventKind.EntryAppended,
                    new EntrySummary
                    {
                        EntryId = entry.Id,
                        Kind = EntryKind.BranchSummary,
                        TimestampUtcTicks = entry.TimestampUtcTicks,
                    });
            }
            else if (injected)
            {
                var entry = await facts.AppendWithParentAsync(
                    targetId,
                    new MessageEntry
                    {
                        Message = new SystemMessage
                        {
                            Content = MessageContent.From(driftNote!),
                            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        },
                    },
                    CancellationToken.None).ConfigureAwait(false);
                newLeaf = entry.Id;
                dispatcher.Publish(
                    AgentSessionEventKind.EntryAppended,
                    new EntrySummary
                    {
                        EntryId = entry.Id,
                        Kind = EntryKind.Message,
                        TimestampUtcTicks = entry.TimestampUtcTicks,
                    });
            }

            if (!string.IsNullOrEmpty(opts.Label))
            {
                var label = await facts.AppendWithParentAsync(
                    newLeaf,
                    new LabelEntry { TargetId = newLeaf, Label = opts.Label },
                    CancellationToken.None).ConfigureAwait(false);
                newLeaf = label.Id;
                dispatcher.Publish(
                    AgentSessionEventKind.EntryAppended,
                    new EntrySummary
                    {
                        EntryId = label.Id,
                        Kind = EntryKind.Label,
                        TimestampUtcTicks = label.TimestampUtcTicks,
                    });
            }

            // ⑧ 重投影 + 状态同步：分支带模型线索且解析得出 → 换模型三件套并同步控制器；无线索 → 保留旧模型。
            //    分支线索是已注册虚拟选择（物理 Resolve 恒 null）→ 同样同步虚拟选择：Status 三件套写虚拟 ref
            //    （ContextWindow 取定义值）、档位按虚拟 ThinkingLevels clamp；下一轮 run 之前控制面即分支真实选择。
            var path = facts.Index.Path;
            var projection = Projector.Project(path, options.ThinkingLevel,
                r => VirtualModelRouter.IsRegisteredVirtual(models, r));
            ModelRef? synced = null;
            var syncThinking = projection.ThinkingLevel;
            if (projection.Model is { } branchRef)
            {
                if (models?.Resolve(branchRef) is { } resolved)
                {
                    State.SetModel(resolved.Id, resolved.Provider, resolved.ContextWindow);
                    synced = branchRef;
                }
                else if ((models as IVirtualModelPort)?.FindVirtualModel(branchRef) is { } virtualDef)
                {
                    State.SetModel(branchRef.ModelId, branchRef.Provider, virtualDef.ContextWindow ?? 0);
                    synced = branchRef;
                    syncThinking = VirtualModelRouter.ClampSelectionThinking(projection.ThinkingLevel, virtualDef);
                }
            }

            modelController.SyncBranch(syncThinking, synced);
            State.SetThinkingLevel(syncThinking);
            State.SetContextTokens(null);
            State.PublishMessages(BuildPublished(projection, options, context, State, path));
            RefreshWriteCounts();   // 新分支上的 pending / quarantine 计数（P5.8 写保护）
            snapshots.Reseed();     // R17（spec §7.2-13）：按新分支最后一条 snapshot 重取基线

            // 缓存预热失效（P5.8 spec §4.5）：落点后分支上下文已变，停掉旧排定。
            _warmer?.Invalidate("conversation context changed");

            // ⑨ 最后发 Navigated（ToLeafId 取当前 leaf：label 之后是 label 的 id）
            dispatcher.Publish(
                AgentSessionEventKind.Navigated,
                new NavigatedPayload
                {
                    FromLeafId = oldLeafId ?? string.Empty,
                    ToLeafId = facts.Index.LeafId ?? targetId,
                    InjectedDriftNote = injected,
                });
        }
        finally
        {
            _runDepth.Value = _runDepth.Value - 1;
            _gate.Release();

            // 注入排队（P5.8 spec §4.6 / §7.2-24 + Finding 2/3）：门已释放 → 把导航期间排队的注入按序落盘，
            // 再起待起一轮。flush 异常吞掉记诊断（不盖过导航的原始异常、也不跳过 Pump），SignalIdle 必达。
            await FinishGateReleaseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>中止正在飞的分支摘要，并等它真正停下（spec §4.10 / §7.11；<c>AgentSession.AbortBranchSummaryAsync</c> 的转发目标）。<b>不抛</b>。</summary>
    /// <returns>完成时摘要已停；没有在飞的摘要 → 立即返回。</returns>
    /// <exception cref="ObjectDisposedException">loop 已 <see cref="Dispose"/>。</exception>
    internal Task AbortBranchSummaryAsync() => (_branch ?? throw new ObjectDisposedException(nameof(AgentLoop))).AbortAsync();

    /// <summary>人工裁决一条未裁决隔离（spec §4.2.4 / <c>23</c> §七；<c>AgentSession.ResolveQuarantineAsync</c> 的转发目标）。</summary>
    /// <param name="inputId">隔离的 <c>inputId</c>（当前分支上未裁决 <c>tool_quarantine</c> 的那一条）。</param>
    /// <param name="verdict">裁决：<see cref="QuarantineVerdict.Applied"/> / <see cref="QuarantineVerdict.NotApplied"/> / <see cref="QuarantineVerdict.Retry"/>。</param>
    /// <param name="note">人工备注（可空；Applied / NotApplied 空则用默认文案）。</param>
    /// <param name="ct">取消：入口检查一次（<c>Retry</c> 重放时透传）。</param>
    /// <returns>裁决落盘（及 <c>Retry</c> 重放）完成的 Task。</returns>
    /// <remarks>
    /// <para><b>顺序即契约</b>（spec §4.2.4）：disposed → <c>ArgumentNullException</c> → <c>ct</c> → <b>要求空闲</b>（<see cref="_gate"/>.Wait(0) 失败当场抛
    /// <see cref="InvalidOperationException"/>，不排队）→ 持门调 <see cref="Quarantine.ResolveAsync"/> → 放门 → <see cref="SignalIdle"/>。</para>
    /// <para><b>持门覆盖整个裁决</b>（同步找隔离 + 异步写盘 / 重放）：写下 <c>tool_result</c> 后计数归 0 不会与并发的 run / 导航交错。
    /// 放门在 <c>finally</c>：裁决抛错（未知 inputId / 未知 verdict / 写盘失败）也不会漏门。</para>
    /// <para><b><see cref="SignalIdle"/> 只在裁决成功后调</b>：落盘解除隔离可能让 <c>IsIdle</c> 变 true，要叫醒 <see cref="WaitForIdleAsync"/> 的等者。</para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">loop 已 <see cref="Dispose"/>。</exception>
    /// <exception cref="ArgumentNullException"><paramref name="inputId"/> 为 <c>null</c>。</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> 已取消。</exception>
    /// <exception cref="InvalidOperationException">会话不空闲（有 run / 压缩 / 导航 / 注册事务在跑）；或没有该 <paramref name="inputId"/> 的未裁决隔离。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="verdict"/> 不是三个已定义值之一。</exception>
    internal async Task ResolveQuarantineAsync(string inputId, QuarantineVerdict verdict, string? note, CancellationToken ct)
    {
        ThrowIfDisposed();
        if (inputId is null) throw new ArgumentNullException(nameof(inputId));
        ct.ThrowIfCancellationRequested();

        // 要求空闲、不排队（spec §4.2.4）：门在 run / 压缩 / 导航 / 注册事务手里 → 当场抛。
        if (!_gate.Wait(0))
            throw new InvalidOperationException("裁决隔离要求会话空闲");

        try
        {
            // 局部捕获 + 判空：Dispose 会把依赖字段置 null（spec §4.9）。
            var facts = _facts ?? throw new ObjectDisposedException(nameof(AgentLoop));
            var dispatcher = _dispatcher ?? throw new ObjectDisposedException(nameof(AgentLoop));
            var tools = _tools ?? throw new ObjectDisposedException(nameof(AgentLoop));

            await Quarantine.ResolveAsync(facts, dispatcher, State, tools, inputId, verdict, note, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();

            // Finding 2：裁决（Retry 重放可能很久）期间排队的注入必须在放门后落盘并起待起一轮，
            // 否则 PendingInjectedCount 滞留 → IsIdle 恒 false / WaitForIdleAsync 挂起；
            // FinishGateReleaseAsync 同时负责 SignalIdle（UnresolvedQuarantineCount 归 0 后叫醒等待者）。
            await FinishGateReleaseAsync().ConfigureAwait(false);
        }
    }

    // ═══════════════════════════════════════════════════════════════════
    // 消息注入（P5.8 spec §4.6 / §7.2-16 / §7.2-24）
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>注入一条消息（spec §4.6 / §7.2-16 / §7.2-24；<c>AgentSession</c> / <c>IToolContext</c> / <c>IExtensionHost</c> 三个入口共用）。</summary>
    /// <param name="msg">注入消息（开关：<c>Display</c> / <c>Summarizable</c> / <c>TriggerTurn</c> / <c>ExcludeFromContext</c>）。</param>
    /// <param name="ct">取消：入口检查一次（已取消 → <see cref="OperationCanceledException"/>）。</param>
    /// <returns>
    /// 落盘 / 入队完成的 Task（空闲立即写、忙时入队，都不等 run）；<c>TriggerTurn=true</c> 时后台起的一轮不 await。
    /// </returns>
    /// <remarks>
    /// <para><b>时机</b>：空闲（含装配期）立即写 <c>custom_message</c> entry 并发 <c>EntryAppended</c> / <c>MessageInjected</c>；
    /// 忙（<c>_gate.CurrentCount == 0</c>：run / 压缩 / 导航 / 注册事务持门）时普通消息进内存 <c>_pendingInjected</c>（保序），
    /// 由各持门操作释放门前的 flush 点按序落盘（不会破坏 <c>toolCall</c> → <c>toolResult</c> 相邻）。
    /// <c>ExcludeFromContext=true</c> 投影会跳过它，忙时也立即写。</para>
    /// <para><b>TriggerTurn</b>：空闲且已 <see cref="MarkOpened"/> → 后台 <c>RunAsync(InjectedTrigger)</c>（不 await 调用方）；
    /// 忙 / 装配期（<c>_opened == false</c>）只排「待起一轮」标记，由放门后的 <see cref="PumpInjectedTurns"/> 或
    /// <see cref="MarkOpened"/> 起步。</para>
    /// <para><b>守卫顺序</b>（spec §4.6）：disposed → ODE；<c>msg is null</c> → ANE；<c>ct</c> 已取消 → OCE；
    /// 正在关闭 → <see cref="InvalidOperationException"/>(<c>session is closing</c>)。</para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">loop 已 <see cref="Dispose"/>。</exception>
    /// <exception cref="ArgumentNullException"><paramref name="msg"/> 为 <c>null</c>。</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> 已取消。</exception>
    /// <exception cref="InvalidOperationException">会话正在关闭（<c>session is closing</c>）。</exception>
    internal Task InjectMessageAsync(InjectedMessage msg, CancellationToken ct)
    {
        ThrowIfDisposed();
        if (msg is null) throw new ArgumentNullException(nameof(msg));
        ct.ThrowIfCancellationRequested();
        if (_closing) throw new InvalidOperationException("session is closing");

        return InjectCoreAsync(msg);
    }

    /// <summary><see cref="InjectMessageAsync"/> 的本体（守卫已过）：空闲立即写 / 忙时入队，均不等 run 完成。</summary>
    /// <remarks>
    /// <para><b>F2 residual（判定 busy + 入队原子化）</b>：<c>_gate.CurrentCount == 0</c> 的读取与
    /// <c>_pendingInjected.Add</c> 放在同一把 <c>_injectedGate</c> 里。所有持门操作都在<b>真正放门之后</b>做边界
    /// flush（且 flush 取快照也拿 <c>_injectedGate</c>）：注入方要么在放门前入队（边界 flush 看得见），要么在放门后
    /// 读到空闲走空闲直写——不存在「看到 busy 入队、但边界 flush 已跑完」的永久滞留。</para>
    /// <para><b>自排 drain 兜底</b>：入队后仍尝试 <see cref="DrainPendingInjectedIfGateFreeAsync"/>（门空闲则抢门刷干净；
    /// 门仍被占则它会在放门后收尾）。</para>
    /// </remarks>
    private async Task InjectCoreAsync(InjectedMessage msg)
    {
        var facts = _facts ?? throw new ObjectDisposedException(nameof(AgentLoop));
        var dispatcher = _dispatcher ?? throw new ObjectDisposedException(nameof(AgentLoop));

        bool busy;
        bool queued = false;
        lock (_injectedGate)
        {
            // 与 enqueue 同一临界区：见 remarks 的 F2 residual 说明。锁序 _injectedGate → SessionState._gate。
            busy = _gate.CurrentCount == 0;
            if (busy && !msg.ExcludeFromContext)
            {
                // 忙时普通消息（含 TriggerTurn）：进内存队列（保序），flush 时按序落盘并收集 TriggerTurn 标记。
                // Finding 2b：队列与 State.PendingInjectedCount 同锁更新（在锁外写会被并发 flush 写 0 后回写成 1）。
                _pendingInjected.Add(msg);
                State.SetPendingInjectedCount(_pendingInjected.Count);
                queued = true;
            }
        }

        if (queued)
        {
            // 入队后门可能已经放了（且它的边界 flush 可能已取过快照）：立刻尝试自排 drain——
            // 门空闲则抢门刷干净；门被占则由当前持门操作的放门后边界 flush 收尾。
            await DrainPendingInjectedIfGateFreeAsync().ConfigureAwait(false);
            return;
        }

        await ExtensionRegistry.AppendInjectedMessageAsync(facts, dispatcher, msg).ConfigureAwait(false);

        if (msg.TriggerTurn)
        {
            if (busy || !_opened)
            {
                // 忙时 / 装配期只排标记：放门后的 Pump / MarkOpened 才起步（不在当前 run 里开新 run）。
                lock (_injectedGate) _pendingTriggerTurns.Add(msg.CustomType);
            }
            else
            {
                ScheduleInjectedTurn(msg.CustomType);
            }
        }
    }

    /// <summary>装配完成（工厂构造 <c>AgentSession</c> 之后的最后一句）：此后空闲 <c>TriggerTurn</c> 立即后台起一轮，并放行装配期攒下的标记。</summary>
    internal void MarkOpened()
    {
        _opened = true;
        PumpInjectedTurns();
    }

    /// <summary>把忙时排队的注入按入队顺序落盘（spec §4.6 / §7.2-24），并刷新 <c>PendingInjectedCount</c>。</summary>
    /// <remarks>
    /// <para><b>调用点</b>：<see cref="RunCoreAsync"/>（Core 循环返回之后、⑧ 收尾 / <c>RunEnded</c> 之前，仍持门）、
    /// 各持门操作的<b>放门之后</b>统一收尾（<see cref="FinishGateReleaseAsync"/> / <see cref="DrainPendingInjectedIfGateFreeAsync"/>，
    /// 含 <c>RunCoreAsync</c> 最外层 finally、<see cref="CompactAsync"/> / <see cref="NavigateTreeAsync"/> / <c>ExtensionRegistry.RegisterAsync</c>）。</para>
    /// <para><b>串行</b>（F2 residual）：整段由 <c>_flushGate</c> 串行——边界 flush 与注入方自排 drain 并发时不会互相抢批 / 乱序落盘。</para>
    /// <para><b>TriggerTurn</b>：逐条如实写 <c>MessageInjected.TriggerTurn</c>，并把 customType 记入 <c>_pendingTriggerTurns</c>——
    /// 由各自的放门后调用点 <see cref="PumpInjectedTurns"/> 起步。</para>
    /// </remarks>
    internal async Task FlushPendingInjectedAsync()
    {
        await _flushGate.WaitAsync().ConfigureAwait(false);
        try
        {
            List<InjectedMessage> batch;
            lock (_injectedGate)
            {
                if (_pendingInjected.Count == 0)
                {
                    // Finding 2b：空队列也把计数写回 0（与队列同锁），不留陈旧计数。
                    State.SetPendingInjectedCount(0);
                    return;
                }

                batch = new List<InjectedMessage>(_pendingInjected);
                _pendingInjected.Clear();
            }

            var facts = _facts;
            var dispatcher = _dispatcher;
            var written = 0;

            try
            {
                if (facts is not null && dispatcher is not null)
                {
                    for (; written < batch.Count; written++)
                    {
                        var msg = batch[written];
                        await ExtensionRegistry.AppendInjectedMessageAsync(facts, dispatcher, msg).ConfigureAwait(false);
                        if (msg.TriggerTurn)
                        {
                            lock (_injectedGate) _pendingTriggerTurns.Add(msg.CustomType);
                        }
                    }
                }
                else
                {
                    // Dispose 之后没有落盘对象：与拆件丢弃口径一致，不重排回队列。
                    written = batch.Count;
                }
            }
            catch
            {
                // Finding 3：批中失败不能丢未写的剩余消息——按原顺序放回队头（排在并发新入队的消息之前），计数如实。
                var remaining = batch.Count - written;
                if (remaining > 0)
                {
                    lock (_injectedGate)
                    {
                        _pendingInjected.InsertRange(0, batch.GetRange(written, remaining));
                    }
                }

                throw;
            }
            finally
            {
                lock (_injectedGate)
                {
                    State.SetPendingInjectedCount(_pendingInjected.Count);
                }
                SignalIdle();
            }
        }
        finally
        {
            _flushGate.Release();
        }
    }

    /// <summary>落盘排队注入但吞异常记诊断（不进 <c>RunResult</c> 的收尾路径用）：<c>true</c> = 本次 flush 未抛。</summary>
    internal async Task<bool> FlushPendingInjectedQuietAsync()
    {
        try
        {
            await FlushPendingInjectedAsync().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            // 诊断不带正文（23 附六）：只留异常类型。失败时未写出的消息已由 Flush 放回队头。
            _facts?.ReportDiagnostic("注入队列落盘失败：" + ex.GetType().Name);
            return false;
        }
    }

    /// <summary>放门 / 释放租约之后的统一收尾（Finding 2/3/F2）：门空闲则抢门把排队注入刷干净 → 起待起一轮 → 叫醒空闲等待者。<b>不抛</b>。</summary>
    /// <remarks><b>调用前提</b>：调用方必须已经真正释放 <c>_gate</c>（或注册租约）。若此刻门已被别的操作抢走，
    /// 跳过 flush 交给那个操作的放门后边界（drain 内含多轮循环，迟到的入队会在下一轮被刷走；与注入方的
    /// <c>_injectedGate</c> 同锁握手保证没有漏网）。</remarks>
    internal async Task FinishGateReleaseAsync()
    {
        try
        {
            await DrainPendingInjectedIfGateFreeAsync(includePumpAndSignal: false).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _facts?.ReportDiagnostic("注入队列收尾失败：" + ex.GetType().Name);
        }
        finally
        {
            PumpInjectedTurns();
            SignalIdle();
        }
    }

    /// <summary>若会话门此刻空闲，抓门把排队注入刷干净（循环直到队列空或 flush 失败）；门被占则交给持门操作的边界收尾。</summary>
    /// <param name="includePumpAndSignal"><c>true</c> = 放门后顺带 Pump + SignalIdle（自排 drain 用）；<c>false</c> = 由调用方统一做。</param>
    private async Task DrainPendingInjectedIfGateFreeAsync(bool includePumpAndSignal = true)
    {
        if (!_gate.Wait(0)) return;

        var released = false;
        try
        {
            while (true)
            {
                bool any;
                lock (_injectedGate)
                {
                    any = _pendingInjected.Count > 0;
                    if (!any)
                    {
                        // F2 residual：空队列检查与放门必须在同一把 _injectedGate 里——
                        // 注入方的 busy 判定 + 入队也在这把锁里（二者只能有一方先拿到锁）：
                        //  * 注入方先拿锁 → 看到门仍被本 drain 占着 → 入队 → 本 loop 下一轮看见并刷走；
                        //  * 本 drain 先拿锁 → 放门 → 注入方再拿锁看到门空闲 → 走空闲直写（不进队列）。
                        _gate.Release();
                        released = true;
                    }
                }

                if (!any) break;
                if (!await FlushPendingInjectedQuietAsync().ConfigureAwait(false)) break;
            }
        }
        finally
        {
            if (!released)
            {
                // 异常 / flush 失败退出：仍在同锁内放门，保持与注入方握手的不变量。
                lock (_injectedGate)
                {
                    _gate.Release();
                }
            }

            if (includePumpAndSignal)
            {
                PumpInjectedTurns();
                SignalIdle();
            }
        }
    }

    /// <summary>同步持门操作（<c>SetModel</c> / <c>SetThinkingLevel</c> / <c>SetGenerationParams</c> / <c>SetAutoCompactionEnabled</c>）放门后的异步收尾调度。</summary>
    /// <remarks>这些方法没有 await 可用：若持门窗口里恰好有注入入队 / 待起一轮标记，放门后丢一个后台 drain——
    /// 门已被下一个操作占走时它 <c>Wait(0)</c> 失败直接返回，由那个操作自己的边界收尾（不会在 run 中途 flush）。</remarks>
    private void SchedulePostGateDrain()
    {
        bool needed;
        lock (_injectedGate) needed = _pendingInjected.Count > 0 || _pendingTriggerTurns.Count > 0;
        if (!needed) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await FinishGateReleaseAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _facts?.ReportDiagnostic("注入队列收尾失败：" + ex.GetType().Name);
            }
        });
    }

    /// <summary>放门之后的统一时机：取走「待起一轮」标记，每个 customType 后台起一轮（spec §4.6 / §7.2-24）。</summary>
    /// <remarks>
    /// <para><b>调用点</b>：<see cref="RunCoreAsync"/> 最外层 finally 的 <c>_gate.Release()</c> 之后、
    /// <see cref="CompactAsync"/> / <see cref="NavigateTreeAsync"/> 放门之后、<c>ExtensionRegistry.RegisterAsync</c>
    /// 释放注册租约之后、<see cref="MarkOpened"/> 末尾。<b>不在 <c>RunAsync</c> 的等结果返回后调</b>——调用方 ct
    /// 取消时 run 还在跑，此刻起下一轮会撞门 / 撞压缩校验。</para>
    /// <para><c>_opened == false</c>（装配期）时列表留着，等 <see cref="MarkOpened"/>；closing / disposed 时不再起新 run。</para>
    /// </remarks>
    internal void PumpInjectedTurns()
    {
        if (!_opened) return;
        if (_closing || Volatile.Read(ref _disposed) != 0) return;

        string[] triggers;
        lock (_injectedGate)
        {
            if (_pendingTriggerTurns.Count == 0) return;
            triggers = _pendingTriggerTurns.ToArray();
            _pendingTriggerTurns.Clear();
        }

        foreach (var customType in triggers) StartInjectedRun(customType);
    }

    /// <summary>排一个「待起一轮」：未 <see cref="MarkOpened"/> 时入列等装配完成；否则立即后台起一轮。</summary>
    private void ScheduleInjectedTurn(string customType)
    {
        if (!_opened)
        {
            lock (_injectedGate) _pendingTriggerTurns.Add(customType);
            return;
        }

        StartInjectedRun(customType);
    }

    /// <summary>后台起一轮注入触发的 run（fire-and-forget：不 await、异常记诊断、不炸调用方；spec §4.6）。</summary>
    private void StartInjectedRun(string customType)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await RunAsync(new InjectedTrigger(customType), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _facts?.ReportDiagnostic("注入触发的 run 失败：" + ex.GetType().Name);
            }
        });
    }

    /// <summary>设自动压缩开关：空闲立刻生效（<c>SetEnabledNow</c>），run 在跑则排队（<c>SetEnabledQueued</c>）等下一个边界（spec §4.8 / §7.14）。</summary>
    /// <param name="enabled">开 / 关。</param>
    /// <returns>原样返回 <paramref name="enabled"/>。</returns>
    /// <remarks>
    /// <para>与 <see cref="SetModel"/> 同型：判空闲 = <see cref="_gate"/>.Wait(0) 成功。排队的值由
    /// <see cref="Compactor.ApplyPending"/> 在 run 边界（拿门后 ⑤ 前 / <c>PrepareNextTurn</c>）应用。</para>
    /// <para>不写 entry、不发事件（<c>23</c> 附三 §五）。</para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">loop 已 <see cref="Dispose"/>。</exception>
    internal bool SetAutoCompactionEnabled(bool enabled)
    {
        var compactor = Compactor;
        if (_gate.Wait(0))
        {
            try
            {
                return compactor.SetEnabledNow(enabled);
            }
            finally
            {
                _gate.Release();
                SchedulePostGateDrain();
            }
        }

        return compactor.SetEnabledQueued(enabled);
    }

    /// <summary>设自动重试开关（spec §4.4.1 / §7.2-28；<c>AgentSession.SetAutoRetryEnabled</c> 的转发目标）：同步、不持门、不写 entry / 不发事件。</summary>
    /// <param name="enabled">开 / 关。</param>
    /// <returns>生效值（原样返回 <paramref name="enabled"/>）。</returns>
    /// <remarks>
    /// <para><b>会话级开关是唯一判据</b>：<c>policy.Enabled</c> 只在构造时定初值；这里写 <see cref="_retry"/>.Enabled 与
    /// <see cref="State"/> 的 <c>AutoRetryEnabled</c>。只影响下一次重试判定，不取消已在进行的退避 / 重试请求。</para>
    /// <para>不持 <see cref="_gate"/>：可在任意线程调（与 <see cref="ModelController"/> 的纯内存开关同型）；
    /// <see cref="SessionState"/> 的 setter 自带锁。</para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">loop 已 <see cref="Dispose"/>。</exception>
    internal bool SetAutoRetryEnabled(bool enabled)
    {
        ThrowIfDisposed();
        _retry.Enabled = enabled;
        State.SetAutoRetryEnabled(enabled);
        return enabled;
    }

    /// <summary>放弃当前重试（spec §4.4.1；<c>AgentSession.AbortRetryAsync</c> 的转发目标）。</summary>
    /// <returns>完成时重试的取消源已收到取消；没有重试在跑 → 已完成的 Task（no-op）。</returns>
    /// <remarks>
    /// <para><b>取消源</b> = <see cref="_retryAbort"/>（退避 sleep 的链接令牌与重试请求在飞的链接令牌都由它取消）：
    /// 退避被中止 → run 以 <see cref="RunStatus.Failed"/> 收尾并发 <c>RetryEnded{Success=false}</c>；不在飞的调用是 no-op。</para>
    /// <para>并发的收尾可能已 Dispose CTS：<see cref="ObjectDisposedException"/> 吞掉（等于「已经没什么可中止的」）。</para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">loop 已 <see cref="Dispose"/>。</exception>
    internal Task AbortRetryAsync()
    {
        ThrowIfDisposed();
        var cts = Volatile.Read(ref _retryAbort);
        if (cts is null) return Task.CompletedTask;

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        return Task.CompletedTask;
    }

    /// <summary>设置缓存预热档位（spec §4.5 / §7.2-25；<c>AgentSession.SetCacheWarmingMode</c> 的转发目标）：同步、返回生效值。</summary>
    /// <param name="mode">目标档位（<see cref="CacheWarmingMode.Off"/> / <see cref="CacheWarmingMode.Streaming"/> / <see cref="CacheWarmingMode.Idle"/>）。</param>
    /// <returns><paramref name="mode"/> 原样（生效值）。</returns>
    /// <remarks>协调当前排定（关 / 已 settle 的 run 按档停止，其余保留）在 <see cref="CacheWarmer.SetMode"/> 里；不写 entry、不发事件。</remarks>
    /// <exception cref="ObjectDisposedException">loop 已 <see cref="Dispose"/>。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> 不是三个已定义值之一。</exception>
    internal CacheWarmingMode SetCacheWarmingMode(CacheWarmingMode mode)
    {
        ThrowIfDisposed();
        if (mode != CacheWarmingMode.Off && mode != CacheWarmingMode.Streaming && mode != CacheWarmingMode.Idle)
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "未知的 CacheWarmingMode");

        return (_warmer ?? throw new ObjectDisposedException(nameof(AgentLoop))).SetMode(mode);
    }

    /// <summary>分支上最后一条压缩的摘要；没压过 → <c>null</c>（spec §4.5 / §7.17-7）。</summary>
    /// <param name="path">当前分支（root→leaf）。</param>
    private static string? CurrentSummary(IReadOnlyList<SessionEntry> path)
    {
        for (var i = path.Count - 1; i >= 0; i--)
        {
            if (path[i] is CompactionEntry compaction) return compaction.Summary;
        }

        return null;
    }

    /// <summary>预览与用量共用的 system 文本：有压缩快照取快照，否则现拼四段（spec §4.5）。</summary>
    /// <param name="projection">当前投影；<c>RecentMessages</c> 传的是<b>投影消息</b>，不是上一轮遗留的
    /// <see cref="State"/> 消息。</param>
    private string SystemTextFor(ProjectionResult projection)
    {
        if (projection.HasCompactionSystemSnapshot)
            return EntrySerializer.ExtractText(((SystemMessage)projection.Messages[0]).Content);

        return _context!.BuildSystemPrompt(
            _options!.SystemPrompt,
            State.Status,
            projection.Messages,
            CurrentSummary(_facts!.Index.Path),
            State.Status.ContextWindow);
    }

    /// <summary>按投影 + system 文本 + active 工具算用量与三分类分段（spec §4.6；预览与用量同一函数）。</summary>
    /// <param name="projection">当前投影。</param>
    /// <param name="systemText">最终 system 文本（快照或现拼）。</param>
    /// <param name="activeTools">active 工具目录项（注册序）。</param>
    /// <param name="window">上下文窗口；<c>&lt;= 0</c> → <c>Percent</c> 为 <c>null</c>。</param>
    private static ContextUsage ComputeUsage(
        ProjectionResult projection,
        string systemText,
        IReadOnlyList<ToolInfo> activeTools,
        int window)
    {
        var systemTokens = TokenEstimator.EstimateText(systemText);

        var toolChars = 0;
        for (var i = 0; i < activeTools.Count; i++)
        {
            var tool = activeTools[i];
            toolChars += tool.Name.Length + tool.Description.Length + tool.ParameterSchema.ToJsonString().Length;
        }

        var toolTokens = TokenEstimator.EstimateChars(toolChars);

        // 快照 system 已计入 systemTokens：从消息估算里剥掉它，否则重复计。
        var estimateMessages = projection.HasCompactionSystemSnapshot
            ? projection.Messages.Skip(1).ToArray()
            : projection.Messages;
        var msg = TokenEstimator.EstimateContextTokens(estimateMessages);

        // 实测 usage 已包含 system / tools，不重复加（spec §4.6）；没有实测才三项相加。
        var total = msg.FromUsage ? msg.Tokens : msg.Tokens + systemTokens + toolTokens;
        var percent = window > 0 ? (int?)((long)total * 100 / window) : null;
        var sections = new[]
        {
            new SectionUsage("system", systemTokens, true),
            new SectionUsage("tools", toolTokens, true),
            new SectionUsage("messages", msg.Tokens, !msg.FromUsage),
        };

        return new ContextUsage(total, window, percent, sections);
    }

    /// <summary>压缩时刻现拼的 system 快照（<see cref="Compactor"/> 的 <c>snapshotSystemMessage</c> 回调，spec §7.16）。</summary>
    /// <remarks>写进 <see cref="CompactionEntry.SystemMessage"/>；有压缩快照时先剥掉那条 system 再交给
    /// <see cref="ContextAssembler.BuildSystemPrompt"/> 的 <c>recentMessages</c>。</remarks>
    private SystemMessage SnapshotSystemMessage()
    {
        var path = _facts!.Index.Path;
        var projection = Projector.Project(path, _options!.ThinkingLevel,
            r => VirtualModelRouter.IsRegisteredVirtual(_models, r));
        var recent = projection.HasCompactionSystemSnapshot
            ? projection.Messages.Skip(1).ToArray()
            : projection.Messages;
        var text = _context!.BuildSystemPrompt(
            _options.SystemPrompt ?? string.Empty,
            State.Status,
            recent,
            CurrentSummary(path),
            State.Status.ContextWindow);

        return new SystemMessage
        {
            Content = MessageContent.From(text),
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
    }

    /// <summary><see cref="Compactor"/> 的 <c>measureTokens</c> 回调：与 <see cref="GetContextUsageAsync"/> 同口径的完整 Tokens。</summary>
    private async Task<int?> MeasureTokensAsync()
        => (await GetContextUsageAsync(CancellationToken.None).ConfigureAwait(false)).Tokens;

    /// <summary><see cref="Compactor"/> 的 <c>refreshMessagesFromPath</c> 回调：写档后重投影 + <see cref="SessionState.PublishMessages"/>。</summary>
    /// <remarks><c>_facts/_options/_context</c> 任一为 <c>null</c>（已 <see cref="Dispose"/>）直接返回：回调可能在拆卸期间被调。</remarks>
    private void RefreshMessagesFromPath()
    {
        if (_facts is null || _options is null || _context is null) return;

        var path = _facts.Index.Path;
        var projection = Projector.Project(path, _options.ThinkingLevel,
            r => VirtualModelRouter.IsRegisteredVirtual(_models, r));
        State.PublishMessages(BuildPublished(projection, _options, _context, State, path));
    }

    /// <summary>⑤ / Refresh / Navigate 共用的「按 §4.7 规则组 published 消息列表」：有压缩快照 → 原样返回；否则 <c>[system] + projection.Messages</c>。</summary>
    /// <param name="projection">当前投影。</param>
    /// <param name="options">会话装配选项（人设文本）。</param>
    /// <param name="context">上下文装配件（四段 system）。</param>
    /// <param name="state">会话运行态（<c>Status</c> 的窗口 / 快照交给四段拼装）。</param>
    /// <param name="path">当前分支（root→leaf，供 <see cref="CurrentSummary"/> 取最近摘要）。</param>
    /// <remarks>有快照 → <b>不 prepend、不调 <see cref="ContextAssembler.BuildSystemPrompt"/></b>：快照就是那一刻的 system。</remarks>
    private static IReadOnlyList<Message> BuildPublished(
        ProjectionResult projection,
        AgentSessionOptions options,
        ContextAssembler context,
        SessionState state,
        IReadOnlyList<SessionEntry> path)
    {
        if (projection.HasCompactionSystemSnapshot) return projection.Messages;

        var systemText = context.BuildSystemPrompt(
            options.SystemPrompt ?? string.Empty,
            state.Status,
            projection.Messages,
            CurrentSummary(path),
            state.Status.ContextWindow);

        var published = new List<Message>(projection.Messages.Count + 1)
        {
            new SystemMessage
            {
                Content = MessageContent.From(systemText),
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            },
        };
        published.AddRange(projection.Messages);
        return published;
    }

    /// <summary>入队一条要排的输入（steer / followUp），并同步 <c>Status.PendingMessageCount</c> 与空闲信号（spec §4.3 / §4.4 #29）。</summary>
    /// <param name="trigger">要排队的触发源。</param>
    /// <param name="slot">进哪条队列：<see cref="QueueSlot.Steer"/> / <see cref="QueueSlot.FollowUp"/>（<see cref="QueueSlot.Direct"/> 不进队列）。</param>
    /// <returns><see cref="EnqueueDisposition.Queued"/>；会话 closing 时 <see cref="EnqueueDisposition.Rejected"/>。</returns>
    /// <remarks>
    /// <para><b>为什么不直接调 <see cref="TriggerQueue.Enqueue"/></b>：队列只管存，不认识 <see cref="SessionState"/>——入队后不刷
    /// <c>SetQueueState</c> 的话，<see cref="AgentStatus.PendingMessageCount"/>（以及含它在内的 <c>IsIdle</c>）会停在旧值。</para>
    /// <para><b>可来自主线程</b>：入队的是 UI / mod，出队的是 loop 线程（队列自带一把锁）。刷新后调 <see cref="SignalIdle"/>，
    /// 让正在等空闲的 <see cref="WaitForIdleAsync"/> 按五项重查。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="trigger"/> 为 <c>null</c>。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slot"/> 不是 Steer / FollowUp。</exception>
    internal EnqueueDisposition Enqueue(IAgentTrigger trigger, QueueSlot slot)
    {
        var disposition = Queue.Enqueue(trigger, slot);
        RefreshQueueState();
        return disposition;
    }

    /// <summary><c>ClearQueue</c> 的转发口：清两队列并刷新 <c>Status</c> + 叫醒空闲等待者（控制裁决，Task 8 移交）。</summary>
    /// <remarks>不走这里、直接调 <see cref="TriggerQueue.Clear"/> 会把 <c>PendingMessageCount</c> 留在旧值；
    /// 只清不叫醒的话，正在 <see cref="WaitForIdleAsync"/> 的等待者会一直睡（队列空是五项之一）。</remarks>
    internal IReadOnlyList<QueuedTrigger> ClearQueue()
    {
        var cleared = Queue.Clear();
        RefreshQueueState();
        return cleared;
    }

    /// <summary><c>SetQueuePolicy</c> 的转发口：设策略、刷新 <c>Status.QueuePolicy</c>，返回生效值（控制裁决，Task 8 移交）。</summary>
    /// <remarks><see cref="TriggerQueue.Policy"/> 只设字段、不刷 <c>Status</c>；不经这里写会把 <c>Status.QueuePolicy</c> 留成旧值。
    /// 返回的是队列里实际存下的那份（<see cref="TriggerQueue.Policy"/> 回读），不是入参引用。</remarks>
    internal QueuePolicy SetQueuePolicy(QueuePolicy policy)
    {
        Queue.Policy = policy;
        RefreshQueueState();
        return Queue.Policy;
    }

    /// <summary>⑦ 的队列出队钩子：按 <paramref name="slot"/> 取一批，刷新状态，再把每条 trigger 各转一次消息并拼平。</summary>
    /// <param name="slot">要取的槽（steer / followUp）。</param>
    /// <param name="mode">排空模式：由调用方从 <see cref="TriggerQueue.Policy"/> 现读（Steering / FollowUp 各一个）。</param>
    /// <remarks>
    /// <para><b>顺序与"只补一次"不在这里</b>（<c>23</c> 附五）：steer 先于 followUp、run 将尽才看 followUp 都是 <c>Core</c> 循环的事
    /// （<c>AgentLoop.Run.cs:48-51</c> / <c>:133</c> / <c>:139</c>）；本方法只供数据。</para>
    /// <para><b>出队即刷新</b>：<c>Take</c> 之后立刻 <see cref="RefreshQueueState"/>（<c>PendingMessageCount</c> 回落的离散点）。</para>
    /// </remarks>
    private IReadOnlyList<Message> TakeQueuedMessages(QueueSlot slot, CoreAgent.QueueMode mode)
    {
        var taken = Queue.Take(slot, mode);
        RefreshQueueState();
        return Flatten(taken);
    }

    /// <summary>把出队的 trigger 逐个转成消息并拼平：<b>每条 trigger 只调一次 <see cref="IAgentTrigger.ToMessages"/></b>（D-275）。</summary>
    /// <remarks>
    /// <para><see cref="IAgentTrigger.ToMessages"/> 不是纯函数（<see cref="UserTrigger"/> 会盖 <c>UtcNow</c>，D-275），
    /// 所以只在出队时调、且恰好一次——调两次会让一句话变成两条消息。</para>
    /// <para><see cref="InjectedTrigger"/> 返回空批次 → 贡献 0 条消息，不是 bug（spec §4.3 裁决 3）。</para>
    /// </remarks>
    private static IReadOnlyList<Message> Flatten(IReadOnlyList<QueuedTrigger> taken)
    {
        if (taken.Count == 0) return Array.Empty<Message>();

        var messages = new List<Message>();
        foreach (var queued in taken)
        {
            messages.AddRange(queued.Trigger.ToMessages());
        }

        return messages.Count == 0 ? (IReadOnlyList<Message>)Array.Empty<Message>() : messages;
    }

    /// <summary>按 <see cref="QueuedTrigger.EnqueuedAtUtcTicks"/> 升序（§4.6.1 末行）；同刻保持 <c>Clear</c> 给的顺序（OrderBy 稳定）。</summary>
    private static IReadOnlyList<QueuedTrigger> InEnqueueOrder(IReadOnlyList<QueuedTrigger> pending)
        => pending.Count <= 1
            ? pending
            : pending.OrderBy(item => item.EnqueuedAtUtcTicks).ToArray();

    /// <summary>把队列现状写进 <see cref="State"/>（<c>QueuePolicy</c> + <c>PendingMessageCount</c>），并叫醒空闲等待者（§4.4 #15 / #29）。</summary>
    /// <remarks>
    /// <para>每次入队 / 出队 / 清空之后各调一次（离散点，不在每帧重算）。<see cref="SignalIdle"/> 是 Task 7 交下来的约束：
    /// 队列空了但 run 还没收尾时，<see cref="WaitForIdleAsync"/> 的等待者要靠它醒来重查五项。</para>
    /// <para><b>读队列与写 <see cref="State"/> 在同一把 <see cref="_queueStateGate"/> 里（终审 Finding B）</b>：
    /// 两个线程交错时，A 读到的旧 <see cref="TriggerQueue.Count"/> 可能盖掉 B 刚写的新值——
    /// <c>PendingMessageCount</c> 停在非 0 会让 <c>IsIdle</c> 永假，<c>WaitForIdleAsync</c> 等到下一次队列操作才醒。
    /// <see cref="SignalIdle"/> 留在锁外：它只碰空闲信号，不参与读—改—写。</para>
    /// </remarks>
    private void RefreshQueueState()
    {
        lock (_queueStateGate)
        {
            State.SetQueueState(Queue.Policy, Queue.Count);
        }

        SignalIdle();
    }

    /// <summary>刷新写保护计数（<c>Status.PendingWriteCount</c> / <c>UnresolvedQuarantineCount</c>）：扫当前分支现算，幂等（P5.8，spec §4.2.1）。</summary>
    /// <remarks>
    /// <para><b>调用点都是离散点</b>：<c>EmitAsync</c> 的 <c>MessageEnd</c> 落盘 <see cref="ToolResultMessage"/> 之后、
    /// <c>NavigateTreeAsync</c> 重投影之后、<c>RunCoreAsync</c> ⑧ 收尾与 <c>finally</c>（<c>SignalIdle</c> 之前）。</para>
    /// <para><b>已 <c>Dispose</c> 的 loop 跳过</b>：字段已置空，而关闭超时后仍在飞的 run 收尾还会走到这里——不能抛。</para>
    /// </remarks>
    private void RefreshWriteCounts()
    {
        if (_facts is { } facts) Quarantine.RefreshCounts(facts, State);
    }

    /// <summary>跑一次 run：投影 → <c>Core.AgentLoop.RunAsync</c> → <c>RunResult</c>（spec §4.2 的九步）。</summary>
    /// <param name="trigger">这次 run 的起因；<c>null</c> 当场抛。</param>
    /// <param name="ct">只取消<b>等门与等结果</b>（§4.11）：能停 run 的只有 <see cref="AbortAsync"/>，不是这个 token。</param>
    /// <returns>这次 run 的结局（<c>FinalText</c> / <c>Status</c> / <c>Usage</c> / <c>PendingAtEnd</c>）。</returns>
    /// <remarks>
    /// <para><b>closing 时抛，不返回 <c>Rejected</c></b>（spec §7.2）：<c>RunStatus</c> 只有 Completed / Aborted / Failed，
    /// 没有"没跑"这一档；把生命周期错误塞进 <c>RunResult</c> 会让"跑过但失败"与"根本没跑"变成同一个值。</para>
    /// <para><b>②′ 不是防御性代码</b>（spec §7.9）：关闸（<c>DisposeAsync</c> 的第 ① 步）不持门——它拿不到，门在正在跑的
    /// run 手里。于是"读到 <c>_closing == false</c> → 等门 → 关闸 → 拿到门"是一个真实窗口。只在 ① 判一次的话，排队的
    /// 第二个 run 会在 abort 之后、flush / dispose 期间开跑，而那时 <see cref="SessionFacts"/> 已经 Dispose（<c>_store</c>
    /// 置 null），append 静默变成纯内存。</para>
    /// <para><b>为什么要拆出 <see cref="RunCoreAsync"/></b>：<paramref name="ct"/> 只能取消"等结果"这个 await——
    /// 同一个方法里 await 自己是不可能的，所以 ③–⑨ 交给一个独立的 task，外层用 <see cref="WaitOrCancelAsync{T}"/>
    /// 和 ct 赛跑；ct 赢了只让调用方拿到 <see cref="OperationCanceledException"/>，那个 task 照样跑完并放门。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="trigger"/> 为 <c>null</c>。</exception>
    /// <exception cref="InvalidOperationException">会话正在关闭（① 或 ②′）；或没有可解析的模型（④）。</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> 取消了等门或等结果（run 不会被取消）。</exception>
    internal async Task<RunResult> RunAsync(IAgentTrigger trigger, CancellationToken ct)
    {
        // ① 守卫（顺序按 §4.2）：closing 早失败——此时还没占门，直接抛不会让后来者多等一个来回。
        if (_closing) throw new InvalidOperationException("session is closing");
        if (_compactor is { IsCompacting: true })
            throw new InvalidOperationException("P5.6: 压缩进行中，拒绝新 prompt（23 附四 §六）");
        if (trigger is null) throw new ArgumentNullException(nameof(trigger));

        // ② 等单 runner 锁。ct 的第一段作用到此为止（§4.11）：它取消的是"排队"，不是这次 run。
        await _gate.WaitAsync(ct).ConfigureAwait(false);

        // ②′ 拿门后重判（spec §7.9 / §4.2）：关闸可能发生在"等门"期间。还没进 RunCoreAsync，所以手动还门再抛。
        if (_closing)
        {
            _gate.Release();
            throw new InvalidOperationException("session is closing");
        }

        // ③–⑨ 交给 RunCoreAsync（它持门、并在自己的 finally 里放门）。这里只负责"等结果"（ct 的第二段作用）。
        var runTask = RunCoreAsync(trigger);
        return await WaitOrCancelAsync(runTask, ct).ConfigureAwait(false);
    }

    /// <summary>run 的本体：③–⑨，持门直到放门（spec §4.2）。<b>不接 ct</b>——能停它的只有 <see cref="AbortAsync"/>。</summary>
    /// <remarks>所有异常（④ 的模型解析、emit 的落盘失败若没被接住）都从这个 task 的终态出去；门在 finally 里必放。</remarks>
    private async Task<RunResult> RunCoreAsync(IAgentTrigger trigger)
    {
        // 本次 run 的嵌套深度（spec §4.13）：入口 +1、外层 finally（放门那一处）−1。
        _runDepth.Value = _runDepth.Value + 1;

        // 心跳泵（spec §4.8.1）：进入时启动、离开时取消并等收尾（外层 finally，放门之前）——
        // 长工具 / 流式 / 退避期间没有 Phase 迁移，LastHeartbeatTicks 靠这里推进。
        var heartbeatCts = new CancellationTokenSource();
        var heartbeatTask = HeartbeatLoopAsync(heartbeatCts.Token);
        try
        {
            // ★ 局部捕获（builder check Q3 / spec §4.8-10）：Dispose() 会把字段置 null；关闭超时后仍在飞的 run
            //   靠这里的局部引用跑完。钩子与 EmitAsync 一律用这些局部，不再读字段。
            var facts = _facts!;
            var options = _options!;
            var dispatcher = _dispatcher!;
            var tools = _tools!;
            var models = _models;
            var modelController = _model!;
            var contextAssembler = _context!;
            var compactor = _compactor!;
            var resultGate = _resultGate!;
            var extensionRegistry = _extensions;
            var repeatGuard = _repeat!;
            var snapshots = _snapshots!;

            // 存档世代（P5.9 spec §4.5 / §7.2-8）：每次 run 起点从宿主源再读一次，换档 / 过月后的世代反映到 Status。
            // 局部捕获 _host（Dispose 会把它置 null）：null 或宿主不实现 IWorldGenerationSource 时保持当前快照值（工厂已写过 0）。
            var generationHost = _host;
            if (generationHost is IWorldGenerationSource generationSource)
                State.SetWorldGeneration(generationSource.WorldGeneration);

            // R16 每 run 清零（36 §3.3）：上一轮的重复计数不跨 run 继承；策略不清（mod 声明、框架执行）。
            repeatGuard.Reset();

            // ③ 本次 run 的活跃句柄（§4.2 ③ / §4.7）：AbortAsync 快照它、Cancel 它的 CTS、等它收口。
            //    不能拿调用方的 ct 当 signal（§4.11）：ct 只取消等待，传下去等于给调用方一个它不该有的 abort 权。
            var active = new ActiveRun();
            Volatile.Write(ref _activeRun, active);
            var runToken = active.Token;

            try
            {
                // ④ 之前：把上一次 run 结束前没赶上的排队控制落掉（spec §4.7 / §4.8-1）。**必须在投影之前**——
                //    边界应用会写 model_change / thinking_level_change entry，投影要扫到它们。写 entry 走
                //    await AppendAsync(None)（不接调用方的 token，spec §4.8-5）。
                await modelController.ApplyPendingAsync().ConfigureAwait(false);
                compactor.ApplyPending();

                // ⑤ 投影：当前分支 → 模型看得到的消息 + 状态旁路（§4.5）。纯函数，不认识 store，诊断由这里落账。
                var projection = Projector.Project(facts.Index.Path, options.ThinkingLevel,
                    r => VirtualModelRouter.IsRegisteredVirtual(models, r));

                // ④ 解析链（§7.5 的 fail-closed + §4.8-1）：分支模型 → options.Model.Default → 按 RestorePolicy 回退。
                //    异常从这里直接出 RunAsync（不变成 RunResult.Failed）；「没有模型」不编内置默认——那会让"没配模型"看起来能跑。
                //    P5.9 起若首选（分支模型 / options.Model.Default）命中已注册虚拟模型 → 选虚拟（不调 IModelPort.Resolve）；
                //    物理 model 留 null，本轮实际跑的物理由首轮路由决定（§4.7）。
                Model? model;
                if (TryResolveVirtualStartup(models, projection.Model, options, out var startupSelection, out var startupDef))
                {
                    model = null;
                    var clampedStartup = VirtualModelRouter.ClampSelectionThinking(
                        modelController.EffectiveThinking, startupDef);
                    modelController.SyncBranch(clampedStartup, startupSelection);
                    State.SetModel(startupSelection.ModelId, startupSelection.Provider, startupDef.ContextWindow ?? 0);
                    State.SetThinkingLevel(clampedStartup);
                }
                else
                {
                    // Status 的模型三件套 + 档位（§4.4 #12 / #13 / #21 / #14）。档位取控制器的有效值（§4.8-2：与分支同步，
                    // 初值 = 投影旁路；模型切换会按新模型 clamp 它）。SyncResolved 回写控制器的 _current（§4.6：不记账、不发事件）。
                    // ★ P5.6 起先于四段 system 拼装（spec §4.13-1）：BuildSystemPrompt 的窗口配额读的是 Status.ContextWindow。
                    model = ResolveStartupModel(models, projection.Model, options);
                    State.SetModel(model.Id, model.Provider, model.ContextWindow);
                    modelController.SyncResolved(model);
                    State.SetThinkingLevel(modelController.EffectiveThinking);
                }

                foreach (var kind in projection.SkippedKinds)
                {
                    // 不带正文（23 附六 的脱敏口径）：诊断包是给作者看的，而 entry 正文可能是玩家对话。
                    // P5.8 起 context_edit 已参与投影、不再进 SkippedKinds，这里只剩理论上未知 kind 的兜底。
                    facts.ReportDiagnostic("投影跳过 " + kind + "：本阶段没有该 kind 的正文");
                }

                // 资源目录诊断（spec §4.13-1）：只数非 Info（Warning / Error）进 Status.ResourceErrorCount；扫描走装配件的懒缓存。
                var catalog = await contextAssembler.GetCatalogAsync(CancellationToken.None).ConfigureAwait(false);
                State.SetResourceErrorCount(catalog.Diagnostics.Count(d => d.Severity != DiagnosticSeverity.Info));

                // system 一律给一条，空串也给（31 发现 2 / 20 §11.3）：provider 侧"没有 system"与"system 是空串"
                // 是两种请求形状，后者才是 mod 说"我没有人设"时该发的那个。有压缩快照 → 原样用快照（不 prepend、不重拼）。
                var path = facts.Index.Path;
                var published = BuildPublished(projection, options, contextAssembler, State, path);

                // ★ 三个动作的次序与所有权（这是本方法的硬约束，不是风格）：
                //   ① ResetTurns / SetPartial(null)：SessionState 的 setter 是「读—改—写」，不是原子操作——
                //      只有写者全在 loop 线程才安全，本方法就是那个写者（SessionState 的 remarks 已把这条约束写给调用方）。
                //   ② PublishMessages 接管入参引用：交出去之后一个元素都不许再改，所以下面给 Core 的是另一份副本。
                //   ③ 先发布、后开跑：prompt 是第一条消息时，UI 在 run 期间看到的 Messages 也必须已经有 system（§4.2 ⑤）。
                //   顺序也有出处：ResetTurns 在投影之后（投影不是一轮模型请求，不该占掉 1）、RunStarted 之前（订阅者读到的
                //   TurnIndex 必须属于新 run）。
                State.SetPartial(null);
                State.ResetTurns();
                State.PublishMessages(published);

                // active 集的适配器快照（spec §4.8-3）：空集传空数组而不是 null。取一次给 context 与
                // PrepareNextTurn 的基准共用同一个引用（中途 SetActiveTools 换引用才算"变了"）。
                var activeTools = tools.ActiveAgentTools;
                var context = new CoreAgent.AgentContext
                {
                    // 另拷一份：Core 会往它里面加 prompt / assistant 消息，而 published 已是 State 的 COW 快照。
                    Messages = new List<Message>(published),
                    Tools = activeTools,   // DeclareToolChanges 据此写前导 ToolsAdded 系统消息
                };

                // ⑥ RunStarted{Trigger, Slot=Direct} → PhaseChanged(Idle→Thinking)（§4.6 的第一行）。先发事件再迁移：
                //    订阅者在 RunStarted 回调里读到的还是"开始之前"的 Idle，紧接着的 PhaseChanged 才宣告 Thinking。
                //    ★ 在进入非空闲之前把空闲信号备成"未完成"的那一颗（§4.8 / EnsureIdleSignal 的 remarks）：
                //      等的人要么看见 Idle 直接返回，要么看见 Thinking 后拿到的一定是新的那一颗。
                _ = EnsureIdleSignal();
                dispatcher.Publish(
                    AgentSessionEventKind.RunStarted,
                    new RunStartedPayload { Trigger = trigger, Slot = QueueSlot.Direct });
                State.SetPhase(AgentPhase.Thinking);

                // ⑦ 调 Core 的循环。prompts 只调一次 ToMessages()（D-275）：调两次会让一条 prompt 变成两条消息。
                // 移到 ⑥ 之后：首轮虚拟路由（spec §4.7）在 RunStarted / Phase=Thinking 之后、首次 Core 调用之前，
                // 它要看到 published（含 system）+ 本次 prompts 的完整上下文。
                var prompts = trigger.ToMessages();

                // 工具集在运行期变更后的更新点（spec §4.14）：只有下一个 turn 顶部的 PrepareNextTurn 会刷新
                // context.Tools（不挂 PrepareRequest——首轮声明必须来自 ⑤ 的快照）。基准 = ⑤ 装进 context 的那个引用。
                var lastTools = activeTools;

                // 「本轮实际用的模型」（§4.8-8）：TurnStartedPayload.Model 与 ⑧ 的 SetLastUsedModel 都取它；
                // PrepareNextTurn 应用了排队的模型切换就同步更新（应用点在 TurnStart 之前，首轮与后续轮都对得上）。
                // 物理选择 = ④ 解析出的 model；虚拟选择首轮路由成功前是 null（路由失败时 Core 根本不跑）。
                var currentModel = model;
                Exception? failure = null;
                var requestThinking = modelController.EffectiveThinking;

                // 首轮虚拟路由（spec §4.7）：在 RunStarted / Phase=Thinking 之后、首次 Core 调用之前。
                // 物理选择不调 router；虚拟选择无论成败都在这里决定本轮 config 的 Model / Reasoning。
                if (modelController.TryGetVirtualSelection(out var firstSelection, out var firstDef))
                {
                    var routeMessages = new List<Message>(published);
                    routeMessages.AddRange(prompts);
                    var reason = VirtualModelRouter.ClassifyReason(routeMessages);
                    var previous = VirtualModelRouter.FindPrevious(routeMessages);
                    var state = VirtualModelRouter.ReadState(facts, firstSelection);
                    try
                    {
                        var routed = await VirtualModelRouter.RouteAsync(
                            firstDef,
                            firstSelection,
                            modelController.EffectiveThinking,
                            reason,
                            routeMessages,
                            previous,
                            state,
                            failed: null,
                            models!,
                            facts,
                            runToken).ConfigureAwait(false);
                        currentModel = routed.Physical;
                        modelController.SetRoutedContextWindow(firstSelection, routed.Physical.ContextWindow);
                        requestThinking = routed.Thinking;
                    }
                    catch (VirtualModelRouteException ex)
                    {
                        failure = ex;
                    }
                    catch (OperationCanceledException) when (runToken.IsCancellationRequested)
                    {
                        // 调用方取消：不是路由失败；跳过 Core，⑧ 按 runToken 取消给 Aborted。
                    }
                }

                // 轮次边界（spec §4.7 / §4.8-4）：每轮新 turn 顶部（steering 轮询与 TurnStart 之前）应用控制槽
                // （model → thinking → params），并把工具集快照刷新带进上下文。无变化返回 null（Core 保留原 config）。
                // 不挂 PrepareRequest（Q7：Core 在首个 PrepareRequest 之前就发 TurnStart，那样 TurnStartedPayload.Model 会过时）。
                async Task<CoreAgent.AgentLoopTurnUpdate?> PrepareNextTurnAsync(CoreAgent.AgentTurnContext turn)
                {
                    compactor.ApplyPending();
                    var outcome = await modelController.ApplyPendingAsync().ConfigureAwait(false);
                    if (outcome.Model is not null) currentModel = outcome.Model;

                    // 后续轮虚拟路由（spec §4.7）：每次虚拟选择都路由（即使选择未变——路由器可能因上下文改派物理）。
                    // 路由失败抛 VirtualModelRouteException → 从 Core 逃出到下面的 catch（不记 CrashLog、不进重试）。
                    if (modelController.TryGetVirtualSelection(out var nextSelection, out var nextDef))
                    {
                        var messages = turn.Context.Messages;
                        var routed = await VirtualModelRouter.RouteAsync(
                            nextDef,
                            nextSelection,
                            modelController.EffectiveThinking,
                            VirtualModelRouter.ClassifyReason(messages),
                            messages,
                            VirtualModelRouter.FindPrevious(messages),
                            VirtualModelRouter.ReadState(facts, nextSelection),
                            failed: null,
                            models!,
                            facts,
                            runToken).ConfigureAwait(false);
                        currentModel = routed.Physical;
                        modelController.SetRoutedContextWindow(nextSelection, routed.Physical.ContextWindow);
                        var snapshot = tools.ActiveAgentTools;
                        var toolsChanged = !ReferenceEquals(snapshot, lastTools);
                        lastTools = snapshot;
                        return new CoreAgent.AgentLoopTurnUpdate
                        {
                            Model = routed.Physical,
                            ThinkingLevel = ModelMapping.ToModelThinkingLevel(routed.Thinking),
                            Context = toolsChanged ? turn.Context with { Tools = snapshot } : turn.Context,
                        };
                    }

                    var physicalSnapshot = tools.ActiveAgentTools;
                    var physicalToolsChanged = !ReferenceEquals(physicalSnapshot, lastTools);
                    if (!outcome.Changed && !physicalToolsChanged) return null;

                    lastTools = physicalSnapshot;
                    return new CoreAgent.AgentLoopTurnUpdate
                    {
                        Model = outcome.Model,   // null = 没换模型（Core 保留 config.Model；只改参数时 model / thinking 不被清掉）
                        ThinkingLevel = ModelMapping.ToModelThinkingLevel(modelController.EffectiveThinking),
                        Context = turn.Context with { Tools = physicalSnapshot },
                    };
                }

                /// <summary>工具执行前的三段短路链：R16 重复调用 → <c>IToolGuard</c> 链 → 扩展 <c>OnBeforeToolCall</c>（<c>35</c> §四）。</summary>
                /// <remarks>
                /// <para><b>顺序即契约</b>：R16 先计数（被 Guard 拒的调用也已计过数），命中终止阈值直接返回 <c>Block + Terminate</c>；
                /// 否则问 Guard 链；Guard 放行才轮到扩展链。三段都是「非 null 即短路」。</para>
                /// <para><b>只在顶层跑</b>：<c>ToolRegistry.CreateConfig</c>（<c>RunToolAsync</c> / 嵌套 <c>ExecuteToolAsync</c>）
                /// 仍只带 Guard 链，不走 R16 与扩展链。</para>
                /// <para><b>不在这里写劝告</b>：R16 的劝告文本由 <see cref="RepeatGuard.TryTakeAdvisory"/> 暂存，
                /// 在 <c>PrepareRequest</c>（下一个模型请求之前）才落 <c>custom_message</c> entry 并进当次请求上下文——
                /// 在 <c>BeforeToolCall</c> 里写会破坏 <c>toolCall</c> / <c>toolResult</c> 相邻的序列约束。</para>
                /// </remarks>
                async Task<CoreAgent.BeforeToolCallResult?> BeforeToolCallAsync(CoreAgent.BeforeToolCallContext c, CancellationToken signal)
                {
                    var repeated = repeatGuard.CheckBeforeCall(c);
                    if (repeated is not null) return repeated;
                    var guarded = await tools.CheckGuardAsync(c, signal).ConfigureAwait(false);
                    if (guarded is not null) return guarded;
                    return extensionRegistry is null
                        ? null
                        : await extensionRegistry.RunBeforeToolCallAsync(c, signal).ConfigureAwait(false);
                }

                /// <summary>每个模型请求之前的准备（<c>PrepareRequest</c>）：R16 劝告注入 + <c>OnThinkingLevelSelect</c> 思考档位。</summary>
                /// <remarks>
                /// <para><b>劝告走 entry + 当次上下文</b>：<see cref="RepeatGuard.TryTakeAdvisory"/> 非空时调
                /// <see cref="ExtensionRegistry.AppendInjectedMessageAsync"/> 写一条 <c>custom_message</c> entry（<c>Display=false</c>、
                /// <c>Summarizable=false</c>），再把同文本 <see cref="UserMessage"/> 追加进复制后的当次请求 <c>AgentContext</c>
                /// （不改 <c>req.Context.Messages</c>，也不改 <c>State.Messages</c>）。</para>
                /// <para><b>思考档位是请求级</b>：<see cref="ExtensionRegistry.SelectThinkingLevelAsync"/> 只影响本次请求的
                /// <c>StreamOptions.Reasoning</c>，不写 entry、不发 <c>ThinkingChanged</c>、不改 <c>Status</c>。</para>
                /// <para><b><c>AgentRequestUpdate.Model</c> 恒 <c>null</c></b>：模型切换只归轮次边界（<c>PrepareNextTurn</c>）。</para>
                /// </remarks>
                async Task<CoreAgent.AgentRequestUpdate?> PrepareRequestAsync(CoreAgent.PrepareRequestContext req, CancellationToken signal)
                {
                    CoreAgent.AgentContext? updatedContext = null;
                    var advisory = repeatGuard.TryTakeAdvisory();
                    if (advisory is not null)
                    {
                        var entry = await ExtensionRegistry.AppendInjectedMessageAsync(facts, dispatcher, new InjectedMessage(
                            Text: advisory, CustomType: "tool_repeat_advisory", Source: "exact-tool-repeat",
                            Display: false, Summarizable: false, TriggerTurn: false, ExcludeFromContext: false))
                            .ConfigureAwait(false);

                        var messages = new List<Message>(req.Context.Messages.Count + 1);
                        messages.AddRange(req.Context.Messages);
                        messages.Add(new UserMessage { Content = MessageContent.From(advisory), Timestamp = entry.TimestampUtcTicks });
                        updatedContext = new CoreAgent.AgentContext { Messages = messages, Tools = req.Context.Tools };
                    }

                    ModelThinkingLevel? thinking = extensionRegistry is null
                        ? null
                        : await extensionRegistry.SelectThinkingLevelAsync(req, signal).ConfigureAwait(false);

                    // R17（spec §4.7 / §7.2-12）：在劝告注入与思考档位之后、构造更新之前，按真正发出的
                    // finalContext 与 req.Model 算五字段；与上一条已落盘的四字段比，任一不同才写 custom entry
                    // （不发 EntryAppended；写失败只记诊断、不阻断请求）。
                    var finalContext = updatedContext ?? req.Context;
                    await snapshots.RecordIfChangedAsync(
                        finalContext.Messages,
                        finalContext.Tools,
                        req.Model.Id,
                        modelController.CurrentParams).ConfigureAwait(false);

                    if (updatedContext is null && thinking is null) return null;
                    return new CoreAgent.AgentRequestUpdate { Context = updatedContext, ThinkingLevel = thinking };
                }

                // 首轮路由失败 / 已取消 → 不构造 config、不调 Core（跳过下面的重试外环），直接走 ⑧ 的失败 / 中止收口。
                CoreAgent.AgentLoopConfig? config = null;
                if (failure is null && !runToken.IsCancellationRequested)
                {
                    config = new CoreAgent.AgentLoopConfig
                    {
                        Model = currentModel!,
                        // 我们的投影已经是 LLM 形（20 §6.7：custom_message 直接出 UserMessage），不需要再转一层。
                        ConvertToLlm = messages => Task.FromResult(messages),
                        // 队列消费（23 附五；spec §4.2 的表）：两个钩子只供数据——steer 先于 followUp、"补收只补一次"
                        // 由 Core 的循环决定（AgentLoop.Run.cs:48-51 / :133 / :139）。模式从 Queue.Policy 现读，SetQueuePolicy 即时生效。
                        GetSteeringMessages = () => Task.FromResult(
                            TakeQueuedMessages(QueueSlot.Steer, Queue.Policy.Steering)),
                        GetFollowUpMessages = () => Task.FromResult(
                            TakeQueuedMessages(QueueSlot.FollowUp, Queue.Policy.FollowUp)),
                        ToolExecution = ToolExecutionMode.Sequential,   // 17 §二之四：先定死（并发批归后续阶段）
                        // 写保护链（spec §4.11 / §4.8-4）：R16 → Guard → 扩展 OnBeforeToolCall（上面那个局部函数）；
                        // tools / repeatGuard / extensionRegistry 是顶部捕获的局部引用，不是字段。
                        BeforeToolCall = BeforeToolCallAsync,
                        // 工具结果闸门（spec §4.11）：唯一 AfterToolCall delegate——OnAfterToolCall 扩展链接力在前，
                        // 超 16 KB 截断 + 落 artifact 的 ToolResultGate 在后；resultGate / extensionRegistry 是顶部捕获的局部引用，不是字段。
                        AfterToolCall = (c, signal) => resultGate.RunAsync(c, extensionRegistry, signal),
                        // 请求前更新（spec §4.11）：R16 劝告注入 + OnThinkingLevelSelect 思考档位（上面那个局部函数）。
                        PrepareRequest = PrepareRequestAsync,
                        // 轮次边界：控制槽应用 + 工具集快照刷新（上面那个局部函数）。
                        PrepareNextTurn = PrepareNextTurnAsync,
                        StreamOptions = new SimpleStreamOptions
                        {
                            SessionId = facts.SessionId,                      // Ai 的服务端续接要它
                            Reasoning = requestThinking,                      // 路由物理档位 / 物理选择的有效档位（§4.2 / §4.7）
                        },
                    };
                }

                AssistantMessage? lastAssistant = null;
                string? lastAssistantEntryId = null;   // 失败 assistant 落盘后的 entry id（重试要写 context_edit 指它；spec §4.4.3）
                var usage = new Usage();

                // 最近一次真实请求的快照（P5.8 缓存预热 spec §4.5）：StreamFn 每次被调时更新；MessageEnd 里交给 warmer。
                // 消息列表在 streamFn 里另拷一份（Core 的 transcript 是活列表，会被后续轮次追加）。
                Model? lastRequestModel = null;
                List<Message>? lastRequestMessages = null;
                SimpleStreamOptions? lastRequestOptions = null;

                // emit：Core 的节拍 → spec §4.6 的事件表（TurnStart / MessageUpdate / MessageEnd / TurnEnd）。
                // 这个委托里抛出的任何异常（最要紧的是 AppendAsync 的落盘失败）都由下面 RunAsync 的 catch 接住，
                // 变成 RunResult.Failed —— 不逃出 RunAsync（§4.6「emit 抛了怎么办」）。
                async Task EmitAsync(CoreAgent.AgentEvent @event)
                {
                    switch (@event)
                    {
                        // RunStarted / RunEnded 不来自 Core（在 ⑥ / ⑧ 发）；AgentStart / AgentEnd 不映射（Core 的内部节拍）；
                        // ToolExecutionUpdate 不映射（21 §2.2：P5.4 起暂不提供；保持无 case）；
                        // MessageStart 不发事件（它也不是流式开始的判据）。

                        case CoreAgent.AgentEvent.TurnStart:
                            // TurnIndex 每次 TurnStart +1（§4.4 #4）；载荷读回同一个值（与 AgentStatus.TurnIndex 同义）。
                            State.BeginTurn();
                            dispatcher.Publish(
                                AgentSessionEventKind.TurnStarted,
                                new TurnStartedPayload
                                {
                                    TurnIndex = State.Status.TurnIndex,
                                    // ModelRef 是 (Provider, ModelId) 的值记录，不是 Model 对象本身（§4.6）。
                                    // currentModel = 本轮实际用的模型（PrepareNextTurn 在 TurnStart 之前同步更新，§4.8-8）。
                                    // Core 只在物理选择 / 路由成功后运行，故非 null（首轮路由失败不调 Core）。
                                    Model = new ModelRef(currentModel!.Provider, currentModel.Id),
                                });
                            break;

                        // 属性模式顺带挡住 Message 为 null 的坏数据（模式不匹配，不抛）。
                        case CoreAgent.AgentEvent.MessageUpdate { Message: { } update }:
                            // 只有 delta 才进入 Streaming（§4.4）：MessageStart 不算——初始 prompt 也会 MessageStart。
                            // SetPhase 对同值是空操作（不发事件、不换引用），所以 PhaseChanged 只在第一条 delta 上发一次。
                            State.SetPartial(update);
                            State.SetPhase(AgentPhase.Streaming);
                            break;

                        case CoreAgent.AgentEvent.MessageEnd { Message: { } message }:
                        {
                            // ⓪ 顶层工具结果的 NestedCalls 补挂（spec §4.12 第 6 条 / §4.14）：嵌套调用的记录暂存在
                            //    ToolRegistry 里（执行在 loop 的 emit 之外），到这里取走挂上。只换传给 State / facts 的
                            //    这条副本——下面 MessageEnded 的 HasToolCalls 只对 assistant 有意义，不受影响。
                            if (message is ToolResultMessage toolResult
                                && tools.TryTakeNestedCalls(toolResult.ToolCallId) is { } nested)
                            {
                                message = toolResult with { NestedCalls = nested };
                            }

                            // ① COW 发布：UI 立刻看得见这条定稿消息（§7.3：①② 的顺序不能反，先让 UI 看到再落盘）。
                            State.AppendMessage(message);

                            // ② 落盘拿 id。★ 一律 CancellationToken.None（§7.10）：AppendAsync 开头就 ThrowIfCancellationRequested，
                            //    传 run 的 token 会让已经定稿的消息在写盘前抛出——"停在一个干净的地方"就变成"停在半条消息上"。
                            var entry = await facts.AppendAsync(new MessageEntry { Message = message }, CancellationToken.None)
                                .ConfigureAwait(false);

                            // ③ 两个事件都在落盘之后发：MessageId / EntryId 都要用盖过章的 entry.Id（§7.3），
                            //    且 MessageEnded 严格早于 EntryAppended（21 §五 的 Seq 连续性）。
                            //    角色规则（Fix round 1 的控制裁决）：User / Assistant / ToolResult → MessageEnded + EntryAppended；
                            //    SystemMessage → **只发 EntryAppended**（文件里确实多了一条）、不发 MessageEnded——
                            //    MessageRole 的四档（User / Assistant / ToolResult / Custom）里没有 System，DTO 表达不了，不编造映射。
                            var role = RoleOf(message);
                            if (role.HasValue)
                            {
                                dispatcher.Publish(
                                    AgentSessionEventKind.MessageEnded,
                                    new MessageEndedPayload
                                    {
                                        MessageId = entry.Id,
                                        Role = role.Value,
                                        // 有无工具调用只对 assistant 有意义；其余消息恒 false（§4.6）。
                                        HasToolCalls = message is AssistantMessage assistant
                                            && assistant.Content.OfType<ToolCall>().Any(),
                                    });
                            }

                            dispatcher.Publish(
                                AgentSessionEventKind.EntryAppended,
                                new EntrySummary
                                {
                                    EntryId = entry.Id,
                                    Kind = EntryKind.Message,
                                    TimestampUtcTicks = entry.TimestampUtcTicks,
                                });

                            // tool_result 落盘闭环 tool_pending：刷新写保护计数（P5.8，spec §4.2.1）。
                            if (message is ToolResultMessage) RefreshWriteCounts();

                            // ④ 定稿之后半成品清空（§4.6 的 MessageEnd 四步）。放在发事件之后：订阅者读 partial 时它还是这条。
                            State.SetPartial(null);

                            // 本 run 的用量与"最后一条 assistant"都从这条流上取（而不是取 RunAsync 的返回值）：
                            // 循环中途抛时没有返回值，而 RunResult 仍然要给出一份用量与一个终态。
                            if (message is AssistantMessage assistantMessage)
                            {
                                lastAssistant = assistantMessage;
                                lastAssistantEntryId = entry.Id;   // 重试摘除失败尝试时的 context_edit.TargetId（spec §4.4.3）
                                usage = usage with
                                {
                                    // 只累加 §4.6.1 点名的三个字段：RunResult 是"这次 run 花了多少"的口径，不是会话总账
                                    // （总账在 SessionState.AddUsage，那是另一件事）。
                                    Input = usage.Input + assistantMessage.Usage.Input,
                                    Output = usage.Output + assistantMessage.Usage.Output,
                                    TotalTokens = usage.TotalTokens + assistantMessage.Usage.TotalTokens,
                                };

                                // 缓存预热捕获（P5.8 spec §4.5）：真实请求拿到终态 assistant（非 Error / Aborted）后
                                // 把本次请求的（模型、transcript 快照、生效选项）交给 warmer 排下一次预热。
                                var warmer = _warmer;
                                if (warmer is not null
                                    && assistantMessage.StopReason != StopReason.Error
                                    && assistantMessage.StopReason != StopReason.Aborted
                                    && lastRequestModel is not null
                                    && lastRequestMessages is not null
                                    && lastRequestOptions is not null)
                                {
                                    warmer.OnRequestCompleted(lastRequestModel, lastRequestMessages, lastRequestOptions);
                                }
                            }

                            // ⑤ 定稿之后回 Thinking（spec §4.4 的图：Streaming ──MessageEnd / TurnEnd──▶ Thinking）。
                            // 上面的 AppendAsync 是 await 的：不在这里迁，磁盘写期间 IsStreaming 会一直为 true 而 Partial 已 null。
                            // TurnEnd 的那次 SetPhase(AgentPhase.Thinking) 对同值是空操作，自然早退。
                            State.SetPhase(AgentPhase.Thinking);
                            break;
                        }

                        // 顶层工具调用的起止（spec §4.14）：嵌套调用 / RunToolAsync 由 ToolRegistry 自己发（带非 null 的
                        // ParentCallId），不经过这里的 emit——两边不会重复发。ToolExecutionUpdate 刻意没有 case。
                        case CoreAgent.AgentEvent.ToolExecutionStart start:
                            State.SetCurrentTool(start.ToolName);
                            State.SetPhase(AgentPhase.ToolRunning);
                            dispatcher.Publish(
                                AgentSessionEventKind.ToolStarted,
                                new ToolStartedPayload
                                {
                                    CallId = start.ToolCallId,
                                    ToolName = start.ToolName,
                                    ArgsSummary = ToolAdapter.Summarize(start.Args.ToJsonString()),
                                    ParentCallId = null,
                                });
                            break;

                        case CoreAgent.AgentEvent.ToolExecutionEnd end:
                            State.SetCurrentTool(null);
                            State.SetPhase(AgentPhase.Thinking);
                            dispatcher.Publish(
                                AgentSessionEventKind.ToolEnded,
                                new ToolEndedPayload
                                {
                                    CallId = end.ToolCallId,
                                    ToolName = end.ToolName,
                                    IsError = end.IsError,
                                    DurationMs = end.DurationMs ?? 0,
                                    ResultSummary = ToolAdapter.Summarize(ToolAdapter.TextOf(end.Result.Content)),
                                    ParentCallId = null,
                                });
                            break;

                        case CoreAgent.AgentEvent.TurnEnd { Message: { } turnMessage }:
                            // 会话总账（跨 run 累加）；本 run 的 RunResult.Usage 已在 assistant 的 MessageEnd 上累过，不在这里重复。
                            State.AddUsage(turnMessage.Usage);

                            // 实测上下文 token（spec §4.4 / §4.13）：上一轮实际 usage → Status.ContextTokens（百分比由 Status 现算）。
                            var contextTokens = TokenEstimator.CalculateContextTokens(turnMessage.Usage);
                            if (contextTokens > 0) State.SetContextTokens((int)Math.Min(contextTokens, int.MaxValue));

                            // 先发 TurnEnded 再回 Thinking（§4.4：Streaming 的出口是 TurnEnd），与 ⑧ 的 RunEnded → Idle 同序。
                            dispatcher.Publish(
                                AgentSessionEventKind.TurnEnded,
                                new TurnEndedPayload
                                {
                                    TurnIndex = State.Status.TurnIndex,
                                    Usage = turnMessage.Usage,
                                    // ToWire 是 Ai 的公开扩展方法：载荷里是字符串，不是枚举（§4.6）。
                                    StopReason = turnMessage.StopReason.ToWire(),
                                });
                            State.SetPhase(AgentPhase.Thinking);
                            break;
                    }
                }

                // StreamFn 包装（spec §4.8-7）：生成参数不进 entry / 事件，也不在 Core 的 AgentRequestUpdate 里——
                // 在每次发请求前叠到 SimpleStreamOptions 上（ApplyParamsTo 只覆盖已设置的字段，原对象不被改）。
                // 不是 SimpleStreamOptions 的选项也要保住公共字段（ApiKey / MaxTokens / Temperature / SessionId /
                // CancellationToken / Fetch），否则包一层会把它们悄悄丢掉。端口用顶部捕获的局部 models，不再读字段。
                StreamFn streamFn = (m, transcript, streamOptions) =>
                {
                    var simple = streamOptions as SimpleStreamOptions
                        ?? new SimpleStreamOptions
                        {
                            ApiKey = streamOptions?.ApiKey,
                            MaxTokens = streamOptions?.MaxTokens,
                            Temperature = streamOptions?.Temperature,
                            SessionId = streamOptions?.SessionId,
                            CancellationToken = streamOptions?.CancellationToken ?? default,
                            Fetch = streamOptions?.Fetch,
                        };
                    simple = modelController.ApplyParamsTo(simple);
                    // 捕获本次真实请求（P5.8 缓存预热）：终态 assistant 的 MessageEnd 里交给 warmer。
                    lastRequestModel = m;
                    lastRequestMessages = new List<Message>(transcript.Messages);
                    lastRequestOptions = simple;
                    return models!.Stream(m, transcript, simple);
                };

                // 自动重试外环（P5.8 spec §4.4）：首次走 Core.AgentLoop.RunAsync；失败且可重试 → RetryScheduled →
                // 心跳分段退避（≤1s 一段）→ RetryStarted → context_edit 摘除失败 assistant → Core.AgentLoop.Continue。
                // 一次重试串只在终态发一条 RetryEnded（Success=true/false）；IsRetrying / RetryAttempt / NextRetryAtTicks
                // 只在重试期非零（§4.4.3 / §7.2-5）。所有状态写都在 loop 线程（持门）。
                var retryCount = 0;
                var retryEnded = false;          // 本 run 的 RetryEnded 已发（一次重试串至多一条）
                var stoppedByRetryAbort = false; // 重试被 AbortRetryAsync 取消（run 要走 Failed 而非 Aborted）
                string? lastRetryError = null;   // 最近一次排定重试时的错误文本（在飞取消时的 FinalError）
                CancellationTokenSource? retryAbortCts = null;

                // 重试收尾：清三件套 + 摘并 Dispose 取消源 + 发唯一的 RetryEnded（retryCount == 0 只清状态不发事件）。
                void EndRetry(bool success, string? finalError)
                {
                    if (retryEnded) return;
                    retryEnded = true;
                    var endedCts = Interlocked.Exchange(ref _retryAbort, null);
                    endedCts?.Dispose();
                    State.SetRetryState(false, 0, null);
                    if (retryCount > 0)
                    {
                        dispatcher.Publish(
                            AgentSessionEventKind.RetryEnded,
                            new RetryEndedPayload
                            {
                                Kind = RetryKind.ModelRequest,
                                Success = success,
                                FinalError = success ? null : finalError,
                            });
                    }
                }

                var first = true;
                CancellationTokenSource? attemptLink = null;
                var runConfig = config;
                // 首轮路由失败 / 已取消时 config 为 null：不进循环（不调 Core、不排重试），直接走 ⑧ 的失败 / 中止收口。
                while (runConfig is not null)
                {
                    try
                    {
                        if (first)
                        {
                            await CoreAgent.AgentLoop
                                .RunAsync(prompts, context, runConfig, EmitAsync, runToken, streamFn)
                                .ConfigureAwait(false);
                        }
                        else
                        {
                            // Core 的续跑入口是 RunContinueAsync（带 emit 的 awaitable 形态；公开的 Continue 只给
                            // EventStream、不带 sink）：与 RunAsync 同一套 emit 接上，事件表照常走（spec §4.4.3）。
                            await CoreAgent.AgentLoop
                                .RunContinueAsync(context, runConfig, EmitAsync, attemptLink!.Token, streamFn)
                                .ConfigureAwait(false);
                        }
                    }
                    catch (Exception error)
                    {
                        // 不吞、也不重新抛（§4.6）：RunResult 就是"这次 run 怎么了"的报告载体；重新抛会让调用方
                        // 拿不到已经累出来的 Usage 与终态。真正的异常文本进 LastError。
                        // 逃逸异常记一条崩溃记录（spec §4.8.2；只此一路，模型 StopReason.Error 是正常失败不记）。
                        // 例外（P5.9）：虚拟路由失败（VirtualModelRouteException）与已取消 runToken 的 OCE 不是逃逸崩溃，不记。
                        failure = error;
                        if (error is not VirtualModelRouteException
                            && !(error is OperationCanceledException && runToken.IsCancellationRequested))
                        {
                            await RecordCrashAsync(error, options.SessionKey).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        attemptLink?.Dispose();
                        attemptLink = null;
                    }

                    if (first)
                    {
                        first = false;
                        // Core 的 RunAsync 在 context 的副本上追加 prompt / assistant / tool_result（record 的 with 换列表），
                        // 传进来的 context.Messages 不会被原地改。重试要「同一份 transcript 去掉失败 assistant」→ 从
                        // State.Messages（EmitAsync 的 MessageEnd 逐条追加，等于本轮真实对话）重建一次；之后的 Continue
                        // 会在同一个列表上原地追加，逐次 RemoveAt 即可。
                        context = context with
                        {
                            Messages = new List<Message>(State.Messages),
                            Tools = tools.ActiveAgentTools,
                        };
                    }

                    // 重试请求在飞时被 AbortRetryAsync 取消：Core 产出 Aborted 终态消息，但这不是「用户中止 run」——
                    // 记下原因，⑧ 的 status 映射成 Failed（spec §4.4.1 / §7.2-5）。
                    if (!retryEnded && retryAbortCts is not null
                        && retryAbortCts.IsCancellationRequested && !runToken.IsCancellationRequested
                        && lastAssistant?.StopReason == StopReason.Aborted)
                    {
                        stoppedByRetryAbort = true;
                    }

                    // 判定（spec §4.4.2 的条件 1/2/3/4/5）：Error 且可重试且还有次数 → 排下一次重试；否则终态。
                    if (failure is not null || lastAssistant is null || lastAssistant.StopReason != StopReason.Error) break;
                    if (retryAbortCts is not null && retryAbortCts.IsCancellationRequested && !runToken.IsCancellationRequested)
                    {
                        // AbortRetryAsync 已请求：本轮的失败即使可重试也不再排新重试。
                        stoppedByRetryAbort = true;
                        break;
                    }

                    // Finding 8（spec §4.4.2 #6）：正在关闭 / 本次 run 已被 AbortAsync 取消 → 不排新重试。
                    if (_closing || runToken.IsCancellationRequested) break;
                    if (!_retry.TryDecide(lastAssistant, retryCount, out _, closing: _closing)) break;

                    // Finding 5（spec §4.4.2 #7）：硬前提——摘除失败 assistant 后最后一条必须是 UserMessage 或
                    // ToolResultMessage（Core.AgentLoop.Continue 的校验）。在发 RetryScheduled / RetryStarted /
                    // context_edit 之前查：不满足就按 Failed 收尾，不留孤立事件或多余 context_edit。
                    if (!CanContinueWithoutLastAssistant(context.Messages, lastAssistant)) break;

                    retryCount++;   // 语义：本次要排定的第几次重试（进入判定前 = 已完成的重试次数）
                    var delayMs = _retry.DelayMs(retryCount);
                    lastRetryError = lastAssistant.ErrorMessage;

                    // 退避开始：先换状态再发事件（spec §4.4 / 同 SessionState.SetPhase 的「先状态后发布」口径）——
                    // 订阅者在 RetryScheduled 回调里读到的必须已是「重试中」：IsRetrying / RetryAttempt /
                    // NextRetryAtTicks（Stopwatch 刻度，与 LastHeartbeatTicks 同基线）。
                    State.SetRetryState(
                        true,
                        retryCount,
                        Stopwatch.GetTimestamp() + (long)delayMs * Stopwatch.Frequency / 1000);

                    dispatcher.Publish(
                        AgentSessionEventKind.RetryScheduled,
                        new RetryScheduledPayload
                        {
                            Kind = RetryKind.ModelRequest,
                            Attempt = retryCount,
                            MaxAttempts = Math.Max(0, _retryPolicy.MaxAttempts - 1),
                            DelayMs = delayMs,
                            Cause = string.IsNullOrEmpty(lastAssistant.ErrorMessage) ? "Unknown error" : lastAssistant.ErrorMessage,
                        });

                    var cts = new CancellationTokenSource();
                    var superseded = Interlocked.Exchange(ref _retryAbort, cts);
                    superseded?.Dispose();
                    retryAbortCts = cts;

                    try
                    {
                        await _retry
                            .DelayWithHeartbeatAsync(delayMs, () => State.Beat(), runToken, cts.Token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        if (runToken.IsCancellationRequested)
                        {
                            // AbortAsync / 关闭：run 走 Aborted，FinalError = null（§4.4.3）。
                            EndRetry(false, null);
                        }
                        else
                        {
                            // AbortRetryAsync：run 走 Failed（不是 Aborted），FinalError = 最近错误文本（§4.4.1）。
                            EndRetry(false, lastAssistant.ErrorMessage);
                        }

                        break;
                    }

                    // 退避结束：NextRetryAtTicks 清空；IsRetrying / RetryAttempt 保持到终态之前。
                    State.SetRetryState(true, retryCount, null);
                    dispatcher.Publish(
                        AgentSessionEventKind.RetryStarted,
                        new RetryStartedPayload { Kind = RetryKind.ModelRequest, Reason = null });

                    // 摘除失败尝试（spec §4.4.3 / _omitRecoveryAttempt）：append-only 的 context_edit{Replacement=null}。
                    if (lastAssistantEntryId is null)
                    {
                        // 拿不到失败 assistant 的 entry id → 无法摘除 → 按 Failed 收尾。
                        EndRetry(false, lastAssistant.ErrorMessage);
                        break;
                    }

                    SessionEntry editEntry;
                    try
                    {
                        editEntry = await facts
                            .AppendAsync(new ContextEditEntry { TargetId = lastAssistantEntryId, Replacement = null }, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch (Exception error)
                    {
                        // 落盘失败与 emit 的落盘失败同口径：成为本次 run 的失败原因（不再重试）；同样是逃逸异常 → 记崩溃。
                        failure = error;
                        await RecordCrashAsync(error, options.SessionKey).ConfigureAwait(false);
                        EndRetry(false, lastAssistant.ErrorMessage);
                        break;
                    }

                    dispatcher.Publish(
                        AgentSessionEventKind.EntryAppended,
                        new EntrySummary
                        {
                            EntryId = editEntry.Id,
                            Kind = EntryKind.ContextEdit,
                            TimestampUtcTicks = editEntry.TimestampUtcTicks,
                        });

                    // 同一份 transcript 去掉末尾失败 assistant（引用相等）；原消息留在 entries / State.Messages 里。
                    var messages = context.Messages;
                    if (messages.Count > 0 && ReferenceEquals(messages[messages.Count - 1], lastAssistant))
                        messages.RemoveAt(messages.Count - 1);

                    // Continue 的硬前提（Core.AgentLoop.ValidateContinueContext）：最后一条须是 user / toolResult。
                    // 判定点已前置检查过（Finding 5）；这里保留防御性复核，真不满足也不静默继续。
                    if (!IsUserOrToolResult(messages.Count > 0 ? messages[messages.Count - 1] : null))
                    {
                        EndRetry(false, lastAssistant.ErrorMessage);
                        break;
                    }

                    // 重试请求的取消令牌 = runToken + 本次重试的 abort 令牌（AbortRetryAsync 也能停掉在飞的请求）。
                    attemptLink = CancellationTokenSource.CreateLinkedTokenSource(runToken, cts.Token);

                    // 重试虚拟路由（spec §4.7）：RetryStarted / context_edit / 移除失败 assistant / 硬前提之后，Continue 之前。
                    // 物理选择不调 router；虚拟选择按 Retry 重新路由，成功后本次 Continue 的 config（Model / Reasoning）随之更新。
                    if (modelController.TryGetVirtualSelection(out var retrySelection, out var retryDef))
                    {
                        var failedThinking = lastAssistant.ThinkingLevel is ModelThinkingLevel failedLevel
                            && failedLevel != ModelThinkingLevel.Off
                            ? ModelMapping.ToRuntimeLevel(failedLevel)
                            : modelController.EffectiveThinking;
                        var failed = new FailedRequestInfo(
                            new ModelRef(lastAssistant.Provider, lastAssistant.Model),
                            failedThinking,
                            lastAssistant);
                        try
                        {
                            var routed = await VirtualModelRouter.RouteAsync(
                                retryDef,
                                retrySelection,
                                modelController.EffectiveThinking,
                                ModelRouteReason.Retry,
                                messages,
                                VirtualModelRouter.FindPrevious(messages),
                                VirtualModelRouter.ReadState(facts, retrySelection),
                                failed,
                                models!,
                                facts,
                                attemptLink.Token).ConfigureAwait(false);
                            currentModel = routed.Physical;
                            modelController.SetRoutedContextWindow(retrySelection, routed.Physical.ContextWindow);
                            runConfig = runConfig with
                            {
                                Model = routed.Physical,
                                StreamOptions = runConfig.StreamOptions is null
                                    ? null
                                    : runConfig.StreamOptions with { Reasoning = routed.Thinking },
                            };
                        }
                        catch (VirtualModelRouteException ex)
                        {
                            // 重试路由失败：走 Failed、不记 CrashLog、不再排重试（EndRetry 发唯一一条 RetryEnded）；
                            // lastAssistant 清空让 ⑧ 的 LastError 取路由失败文本（不是上一次请求的失败文本）。
                            failure = ex;
                            EndRetry(false, ex.Message);
                            attemptLink.Dispose();
                            attemptLink = null;
                            lastAssistant = null;
                            lastAssistantEntryId = null;
                            break;
                        }
                        catch (OperationCanceledException)
                        {
                            attemptLink.Dispose();
                            attemptLink = null;
                            if (runToken.IsCancellationRequested)
                            {
                                // runToken 取消：status 走 Aborted、LastError 不覆盖（abort 不是错误）。
                                EndRetry(false, null);
                                lastAssistant = null;
                                lastAssistantEntryId = null;
                            }
                            else
                            {
                                // AbortRetryAsync：与退避期中止同口径——run Failed，FinalError / LastError 都是模型上一次的
                                // 失败文本（不是取消文案）；保留 lastAssistant 让 ⑧ 的 LastError 取它的 ErrorMessage。
                                stoppedByRetryAbort = true;
                                EndRetry(false, lastRetryError);
                            }

                            break;
                        }
                    }

                    // 下一轮：EmitAsync 会给 lastAssistant / lastAssistantEntryId 重新赋值，failure 清零。
                    lastAssistant = null;
                    lastAssistantEntryId = null;
                    failure = null;
                }

                // status 映射 + 重试终态收尾（spec §4.4.3）**先于** FlushPendingInjectedAsync：flush 会落盘忙时排队的
                // 注入（facts.AppendAsync 可抛 IO 等异常）；若排在 flush 之后，异常会跳过收尾，把 IsRetrying=true /
                // _retryAbort / 漏发 RetryEnded 留在终态之后。status 只读局部（runToken / stoppedByRetryAbort /
                // lastAssistant / failure），不依赖 flush 与 ⑧ 的队列清理，提前算安全。
                var status =
                    runToken.IsCancellationRequested ? RunStatus.Aborted
                    : stoppedByRetryAbort ? RunStatus.Failed
                    : lastAssistant?.StopReason == StopReason.Aborted ? RunStatus.Aborted
                    : lastAssistant?.StopReason == StopReason.Error || failure is not null ? RunStatus.Failed
                    : RunStatus.Completed;

                // 重试终态（spec §4.4.3）：成功 → Success=true；终败 / 次数用尽 → Success=false + FinalError；
                // runToken 取消（Aborted）→ Success=false + FinalError=null。循环内已发过的由 retryEnded 挡住。
                if (retryCount > 0 && !retryEnded)
                {
                    if (status == RunStatus.Completed)
                    {
                        EndRetry(true, null);
                    }
                    else if (status == RunStatus.Aborted)
                    {
                        EndRetry(false, null);
                    }
                    else
                    {
                        var finalError = lastAssistant?.StopReason == StopReason.Error
                            ? lastAssistant.ErrorMessage
                            : stoppedByRetryAbort
                                ? lastRetryError
                                : lastAssistant?.ErrorMessage ?? failure?.Message ?? lastRetryError;
                        EndRetry(false, finalError);
                    }
                }

                // 注入排队落盘（P5.8 spec §4.6 / §7.2-24）：Core 循环返回（本轮所有 tool_result 都已落盘）之后、
                // ⑧ 收尾 / RunEnded 之前，把忙时排队的 custom_message 按入队顺序写出——保序：绝不会出现
                // assistant(toolCalls) → custom_message → tool_result 的非法序列。
                // Finding 3：flush 抛异常不能逃出 RunAsync（否则 Phase 卡在非 Idle、不发 RunEnded）：
                // 记成本次 run 的失败原因 → ⑧ 照常发 RunEnded{Failed} 并回 Idle；未写出的注入已由 Flush 放回队头。
                try
                {
                    await FlushPendingInjectedAsync().ConfigureAwait(false);
                }
                catch (Exception flushError)
                {
                    failure ??= flushError;
                    status = RunStatus.Failed;
                }

                // ⑧ 收尾：清队列（23 附四：run 结束必须清空——要么消费、要么报告）→ 算 RunResult（§4.6.1 的三档）
                //    → 发 RunEnded → Phase→Idle → 同步丢弃计数。
                //    剩余项**必须**随 RunResult.PendingAtEnd 交出去：只清不报就是把排队的句子静默丢掉（"投进去了、消失了"），
                //    报告按 EnqueuedAtUtcTicks 升序（§4.6.1 末行）。
                //    刷新在发 RunEnded / 迁 Idle 之前：订阅者读到的 PendingMessageCount 已是 0（IsIdle 才成立）。
                //    清 partial 放在这里兜底：正常路径在 MessageEnd 的 ④ 已清（SetPartial 幂等，重复清无害）；
                //    assistant 落盘抛错时 ④ 走不到，不在这里清就会留下"Phase=Idle 但 Partial 非 null"（违反 T23）。
                State.SetPartial(null);

                var left = Queue.Clear();
                RefreshQueueState();
                RefreshWriteCounts();

                // Failed 取 assistant 的 ErrorMessage，没有就取异常消息；Aborted 不覆盖上一次的 LastError（abort 不是错误）。
                if (status == RunStatus.Failed) State.SetError(lastAssistant?.ErrorMessage ?? failure?.Message);

                // ConsecutiveFailures（spec §4.4.4）：Failed +1、Completed 归 0、Aborted 不变。
                // 看门狗（P5.9 spec §4.6）：Completed 同时清零连续重启计数并解除放弃态（Failed / Aborted 不动）。
                if (status == RunStatus.Failed) State.SetConsecutiveFailures(State.Status.ConsecutiveFailures + 1);
                else if (status == RunStatus.Completed)
                {
                    State.SetConsecutiveFailures(0);
                    Interlocked.Exchange(ref _watchdogRestarts, 0);
                    State.SetWatchdogAbandoned(false);
                    Interlocked.Exchange(ref _watchdogGiveUpClaimed, 0);
                }

                // 「本轮实际用的模型」：PrepareNextTurn 换了模型时 currentModel 已同步（§4.8-8）。
                // 首轮虚拟路由失败 / 取消时 currentModel 仍是 null：不改写上次的 LastUsedModel。
                if (currentModel is not null) State.SetLastUsedModel(currentModel.Id);

                var result = new RunResult(status, FinalText(lastAssistant), usage, InEnqueueOrder(left));
                dispatcher.Publish(AgentSessionEventKind.RunEnded, result);
                State.SetPhase(AgentPhase.Idle);

                // DroppedEventCount 在离散点同步（§4.4 #27）：run 收尾是"这一轮事件都发完了"的时刻。
                // 放在 Phase→Idle 之后读，才把最后一次 PhaseChanged 可能带来的丢弃也数进去。
                State.SetDroppedEventCount((int)dispatcher.DroppedCount);

                // ⑧ 自动压缩（spec §4.8 / §7.14）：开关开 + ContextPercent ≥ 85 才压；在 RunEnded / Phase→Idle 之后、
                // 释放门之前完成（RunAsync 等压缩结束才返回）。先备好未完成的空闲信号——IsCompacting 即将变 true。
                // 被中止的 run 或关闭中的 run 跳过（D-327）：否则会在 AbortAsync / DisposeAsync 等待收口时又发起摘要调用，
                // 把 Abort / Dispose 拖到 AbortTimeout，关闭超时后还可能撞上已释放的 facts。
                if (!_closing && !runToken.IsCancellationRequested)
                {
                    _ = EnsureIdleSignal();
                    var leafBeforeCompaction = facts.Index.LeafId;
                    await compactor.TryAutoCompactAsync(CancellationToken.None).ConfigureAwait(false);
                    // 自动压缩真的写了新档 → 上下文变了，停掉旧排定（与手动 CompactAsync 同口径）。
                    if (!string.Equals(leafBeforeCompaction, facts.Index.LeafId, StringComparison.Ordinal))
                        _warmer?.Invalidate("conversation context changed");
                }

                // 缓存预热收尾（P5.8 spec §4.5）移至下方 finally：即使 ⑧ 中途抛 / TryAutoCompactAsync 抛也必达（Finding 7，幂等）。

                // ⑨ 返回（PendingAtEnd 已在 ⑧ 从 Clear 的返回值算出）。
                return result;
            }
            finally
            {
                // 收尾兜底刷新写保护计数（幂等）：即使 ④–⑧ 中途抛，计数也不停在旧值（在 SignalIdle 之前，等者醒来看到新值）。
                RefreshWriteCounts();

                // Finding 7：预热收尾必须在 finally——⑧ 中途 / 自动压缩抛异常时也要按档位 settle（幂等：run 为 null 即 no-op）。
                try
                {
                    _warmer?.OnAgentSettled();
                }
                catch (Exception ex)
                {
                    _facts?.ReportDiagnostic("预热收尾失败：" + ex.GetType().Name);
                }

                // ③ 的收尾：摘 _activeRun → Dispose CTS → 完成收口信号 → 叫醒空闲等待者。
                // 放在放门之前：AbortAsync 的"等一次收口"等到这里为止，此时 run 的状态与事件都已收完。
                FinishActiveRun(active);
            }
        }
        finally
        {
            // 停心跳泵（spec §4.8.1）：放门之前取消并等它收尾——不留下未观察的后台任务，也不让放门后的静默期被旧泵写心跳。
            await StopHeartbeatAsync(heartbeatCts, heartbeatTask).ConfigureAwait(false);

            // 嵌套深度出栈（spec §4.13）：与入口的 +1 配对，放在放门之前/之后都不影响（AsyncLocal 只沿本执行流）。
            _runDepth.Value = _runDepth.Value - 1;

            // 放门：**唯一一次** Release，且只有真拿到门才会执行到这里。
            // ④–⑦ 里任何一处抛——包括 emit 的落盘失败——都从这里走：门漏一次，这个会话此后再也跑不动。
            _gate.Release();

            // Finding 2/3/F2 residual：注入队列的统一收尾必须在**真正放门之后**——放门前的 flush 会漏掉
            // 「flush 取完快照→放门」窗口里入队的注入（它们看到门被占而进队列，却再没有边界 flush）。
            // FinishGateReleaseAsync = 重新抢空闲门循环刷干净（含自动压缩 / 心跳停泵 / 异常路径期间排队的注入）
            // → 放门 → Pump 待起一轮 → SignalIdle；flush 失败吞掉记诊断，未写出的消息已放回队头。
            await FinishGateReleaseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>心跳泵（spec §4.8.1）：每 <c>min(1s, HeartbeatTimeout / 3)</c>（钳 ≥50ms）到点写一次 <see cref="SessionState.Beat"/>。</summary>
    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        var intervalMs = Math.Max(50.0, Math.Min(1000.0, _healthPolicy.HeartbeatTimeout.TotalMilliseconds / 3.0));
        var interval = TimeSpan.FromMilliseconds(intervalMs);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            State.Beat();
        }
    }

    /// <summary>停泵：取消 → 等它收尾 → 释放 CTS。<b>不抛</b>（收尾失败不能覆盖 run 的终态）。</summary>
    private static async Task StopHeartbeatAsync(CancellationTokenSource cts, Task pump)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            await pump.ConfigureAwait(false);
        }
        catch
        {
            // 泵只吞取消后退出；即使意外抛也不让它从 finally 出去（Dispatcher 已释放 / 门还没放）。
        }

        cts.Dispose();
    }

    /// <summary>写一条 <c>UncaughtException</c> 崩溃记录（spec §4.8.2）：尽力而为，任何失败都不影响 run 的终态。</summary>
    private async Task RecordCrashAsync(Exception error, string sessionKey)
    {
        try
        {
            await _crashLog
                .RecordAsync(CrashKind.UncaughtException, error.Message, error.StackTrace, sessionKey, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch
        {
            // 崩溃记录是排障副本：写失败不能把 run 从 Failed 变成抛异常。
        }
    }

    /// <summary>④ 的首选是否命中已注册虚拟模型（spec §4.7 的启动虚拟选择）：命中则本 run 走虚拟选择，不调物理解析。</summary>
    /// <param name="models">模型端口；<c>null</c> → 恒 <c>false</c>（仍走现行 fail-closed 抛）。</param>
    /// <param name="branchModel">投影给出的分支模型（<c>null</c> = 分支上没有模型线索）。</param>
    /// <param name="options">会话装配选项（<c>Model.Default</c>）。</param>
    /// <param name="selection">命中的虚拟 ref（仅返回 <c>true</c> 时有效）。</param>
    /// <param name="definition">命中的虚拟定义（仅返回 <c>true</c> 时有效）。</param>
    /// <returns><c>true</c> = 首选是已注册虚拟；否则 <c>false</c>（分支模型不可用的回退仍归 <see cref="ResolveStartupModel"/>）。</returns>
    private static bool TryResolveVirtualStartup(
        IModelPort? models,
        ModelRef? branchModel,
        AgentSessionOptions options,
        out ModelRef selection,
        out VirtualModelDefinition definition)
    {
        var preferred = branchModel ?? options.Model?.Default;
        if (models is not null
            && preferred is ModelRef candidate
            && (models as IVirtualModelPort)?.FindVirtualModel(candidate) is { } def)
        {
            selection = candidate;
            definition = def;
            return true;
        }

        selection = default;
        definition = null!;
        return false;
    }

    /// <summary>④ 的解析链（spec §4.8-1）：分支模型 → <c>options.Model.Default</c> → 按 <see cref="RestorePolicy"/> 回退。</summary>
    /// <param name="models">模型端口；<c>null</c> = 没有模型来源（fail-closed：抛）。</param>
    /// <param name="branchModel">投影给出的分支模型（<c>null</c> = 分支上没有模型线索）。</param>
    /// <param name="options">会话装配选项（<c>Model.Default</c> 与 <c>Model.Restore</c>）。</param>
    /// <returns>解析出的模型（恒非 <c>null</c>）。</returns>
    /// <exception cref="InvalidOperationException">没有端口、解析不出，或原模型不可用且 <see cref="RestorePolicy.Strict"/>。</exception>
    /// <remarks>
    /// <para><b><c>preferred == null</c> 也交给端口</b>：<see cref="IModelPort.Resolve"/> 的契约是「<c>null</c> = 用默认」（§4.10）——
    /// 「全局默认是哪个」只有端口实现答得出来（P5.5 的 ModelCatalog 读 settings）。在这里硬判 <c>null</c> 会把
    /// <c>Default == null</c> 时返回默认模型的那类端口（P5.4 起的 faux 端口）堵死。</para>
    /// <para><b>分支模型不可用（<c>RestorePolicy</c>）</b>：<c>Strict</c> → 抛「原模型不可用」（说书人这类要求文风连续的场景
    /// 不悄悄换模型）；<c>Fallback</c>（含未指定）→ 再试 <c>options.Model?.Default</c>（<c>null</c> 同样交给端口答全局默认），
    /// 仍解析不出 → 通用 fail-closed 消息。「插一条系统提示」不做（spec §2.2 的 P5.5 裁决）。</para>
    /// <para><b>异常要出 <c>RunAsync</c></b>：调用点在 <c>Core.AgentLoop.RunAsync</c> 的 try 之外，不会被吞成 <c>RunResult.Failed</c>。</para>
    /// </remarks>
    private static Model ResolveStartupModel(IModelPort? models, ModelRef? branchModel, AgentSessionOptions options)
    {
        const string general = "没有可用的模型：IModelPort 为 null 或解析不出（spec §7.5 的 fail-closed）";
        if (models is null) throw new InvalidOperationException(general);

        var preferred = branchModel ?? options.Model?.Default;
        var resolved = models.Resolve(preferred);
        if (resolved is not null) return resolved;

        if (branchModel is not null && preferred == branchModel)
        {
            // 分支里的模型不可用（如恢复的会话换了一家没有该模型的 provider）。
            if (options.Model?.Restore == RestorePolicy.Strict)
                throw new InvalidOperationException("原模型不可用（RestorePolicy.Strict）");

            var fallback = models.Resolve(options.Model?.Default);
            if (fallback is not null) return fallback;
        }

        throw new InvalidOperationException(general);
    }

    /// <summary>③ 的收尾：摘 <c>_activeRun</c> → Dispose CTS → 完成收口信号 → 叫醒空闲等待者。</summary>
    /// <remarks>
    /// <para><b>顺序不可换</b>：先摘再 Dispose CTS——<see cref="AbortAsync"/> 的快照若发生在摘之前，它的 <c>Cancel()</c>
    /// 可能撞上已 Dispose 的 CTS，那由 <see cref="AbortAsync"/> 捕 <see cref="ObjectDisposedException"/> 兜住
    /// （<c>Core.Agent.Abort</c> 同款竞态）。</para>
    /// <para><b>用 CAS 摘、不用赋值</b>：只有"还是自己"才清——一次迟到的清理不许盖掉下一个 run 的句柄。</para>
    /// <para>调用链保证此时持门（单 runner），所以不会有下一个 run 与本收尾并行。</para>
    /// </remarks>
    private void FinishActiveRun(ActiveRun run)
    {
        Interlocked.CompareExchange(ref _activeRun, null, run);
        run.Cancellation.Dispose();
        run.Completion.TrySetResult(true);

        // 收尾走完（或 ④ 就抛了、根本没开跑）：无论哪种，叫醒空闲等待者重查五项（§4.8）。
        SignalIdle();
    }

    /// <summary>中止当前 run（及压缩 / 分支摘要 / 重试）并等一次收口（spec §4.7 / §4.10 / <c>23</c> 附六）。<b>不接 ct、不持门</b>。</summary>
    /// <param name="reason">为什么 abort（<c>23</c> §六）。当前不按 reason 分流，只为签名完整与后续阶段留位。</param>
    /// <returns>完整报告：有没有停到 run / 压缩（含等门中的）/ 重试、发起瞬间是否有在飞顶层 <c>Accumulative</c> 写（0 / 1）、
    /// 等了多久、超时未收口时写入隔离的 <c>inputId</c>（否则 <c>null</c>）。全程不抛。</returns>
    /// <remarks>
    /// <para><b>不持门</b>：门在正在跑的 run 手里——在这里等门就是死锁（与 §4.9 ①② 必须在 ②′ 之前同一个道理）。</para>
    /// <para><b>不接 ct</b>：abort 是收口动作，不能让调用方取消收口（<c>23</c> 附六 / §4.7）。</para>
    /// <para><b>没有活跃 run 不抛</b>：<c>StoppedRun = false</c> 立即返回（§4.7 ①）——abort 一个已经收场的 run
    /// 是合法竞态，不是错误；但压缩 / 分支摘要 / 重试照样先中止并如实报告（压缩在跑时本来就没有活跃 run）。</para>
    /// <para><b>无条件调压缩 / 分支摘要中止</b>（§4.10 / §7.2-26）：两者都会同时取消等门中的与在飞的；只在
    /// <c>IsCompacting</c> 为真时调会漏掉还在等门的压缩——abort 之后它仍会开跑。<c>StoppedCompaction</c> 在调用前
    /// 按 <c>IsCompacting || HasPendingRequests</c> 快照。</para>
    /// <para><b>超时留隔离</b>：等 <c>AbortTimeout</c> 仍未收口且在飞的顶层 <c>Accumulative</c> 写还在同一个调用上
    /// （<c>InFlightWrite</c> 仍是快照那一条）→ 写 <c>tool_quarantine</c> 并刷新计数；<c>QuarantineId</c> 非空。</para>
    /// </remarks>
    internal async Task<AbortResult> AbortAsync(AbortReason reason = AbortReason.Caller)
    {
        _ = reason;   // 当前无按 reason 分流的行为（签名留给 23 §六 的四档）

        // ① 调用前快照（任何取消之前）：活跃 run / 压缩 / 重试 / 在飞顶层 Accumulative 写 / 起点。
        //    字段在 Dispose 后置空 → 局部捕获判空，不抛。
        var active = Volatile.Read(ref _activeRun);
        var compactor = _compactor;
        var branch = _branch;
        var tools = _tools;
        var facts = _facts;
        var retryAbort = Volatile.Read(ref _retryAbort);

        var stoppedCompaction = compactor is not null && (compactor.IsCompacting || compactor.HasPendingRequests);
        var stoppedRetry = retryAbort is not null;
        var inFlight = tools?.InFlightWrite;
        var started = Stopwatch.GetTimestamp();

        // ② 取消 run 的 CTS。快照与 Cancel 之间 run 可能恰好收尾并 Dispose 了 CTS——ObjectDisposedException =
        //    已经没什么可中止的，吞掉（Core.Agent.Abort 捕的就是这一个）。
        if (active is not null)
        {
            try
            {
                active.Cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        // ②′ 同一次取消也打在重试的取消源上（P5.8）：退避中 AbortAsync 不取消它，退避 sleep 要等满整段才醒；
        //     在飞的重试请求由链接令牌停掉。StoppedRetry 在快照处记（当时是否在重试）。
        if (retryAbort is not null)
        {
            try
            {
                retryAbort.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        // ②″ 无条件中止压缩与分支摘要（两者不抛；同时取消等门中的与在飞的）。不能只在 IsCompacting 时调：
        //     等门中的压缩请求还没进压缩态，漏掉它就会在 abort 之后拿到门又开跑（spec §4.10 / §7.2-26）。
        if (compactor is not null) await compactor.AbortAsync().ConfigureAwait(false);
        if (branch is not null) await branch.AbortAsync().ConfigureAwait(false);

        // ③ 没有活跃 run：压缩 / 分支摘要 / 重试已中止完，报告里 run 与等待都记 0（不抛）。
        if (active is null)
            return new AbortResult(false, stoppedCompaction, stoppedRetry, 0, 0, null);

        // ④ 等一次收口：run 完成或 AbortTimeout 先到，不无限等；超时也继续往下（§4.7 ③）。
        //    AbortTimeout 取 PiSettings.HealthPolicy（P5.8 起由 SessionHost 下传；未传时是该类型的默认 5 秒）。
        var timeout = _healthPolicy.AbortTimeout;
        var timedOut = false;
        using (var delayCts = new CancellationTokenSource())
        {
            var delay = Task.Delay(timeout, delayCts.Token);
            var winner = await Task.WhenAny(active.Completion.Task, delay).ConfigureAwait(false);
            if (ReferenceEquals(winner, delay)) timedOut = true;
            else delayCts.Cancel();   // run 先收口：把计时器撤了
        }

        var waitedMs = (long)((Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency);
        var waitedWriteCount = inFlight is null ? 0 : 1;

        // ⑤ 超时未收口且那条顶层 Accumulative 写还在飞（InFlightWrite 仍是快照那一条）→ 写 tool_quarantine 留待裁决。
        string? quarantineId = null;
        if (timedOut && inFlight is not null && tools is not null && facts is not null
            && ReferenceEquals(tools.InFlightWrite, inFlight))
        {
            await Quarantine.WriteQuarantineAsync(facts, inFlight, "Abort 超时：工具未在期限内收口").ConfigureAwait(false);
            Quarantine.RefreshCounts(facts, State);
            quarantineId = inFlight.InputId;
        }

        // ⑥ 报告：StoppedRun / StoppedCompaction / StoppedRetry / WaitedWriteCount / WaitedMs / QuarantineId（§4.10）。
        return new AbortResult(true, stoppedCompaction, stoppedRetry, waitedWriteCount, waitedMs, quarantineId);
    }

    /// <summary>等会话真的空闲（五项，spec §4.8）；<paramref name="ct"/> 只取消等待，不碰 run（§4.11）。</summary>
    /// <remarks>
    /// <para><b>查全五项</b>：判据是 <see cref="AgentStatus.IsIdle"/>（<c>Phase == Idle</c> + <c>!IsCompacting</c> +
    /// <c>!IsRetrying</c> + <c>PendingMessageCount == 0</c> + <c>UnresolvedQuarantineCount == 0</c>）。
    /// <b>不能只等"没有 run"</b>：空闲时入队一条 steer 会让 <c>IsIdle</c> 变 false，而它要等下一次 run 才被消费。</para>
    /// <para><b>信号形状</b>：一颗 <see cref="TaskCompletionSource{TResult}"/>；进入非空闲前保证它是"未完成"的
    /// （<see cref="EnsureIdleSignal"/>），run 收尾时完成它（<see cref="SignalIdle"/>）。
    /// 被叫醒后<b>重查</b> <c>IsIdle</c>——完成与换新之间可能刚好错过一次，所以拿完信号再查一次（double-check）。</para>
    /// </remarks>
    internal async Task WaitForIdleAsync(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (State.Status.IsIdle) return;

            var signal = EnsureIdleSignal();

            // 拿信号与读状态之间 run 可能刚好收尾（完成信号并换了一颗新的）：再查一次，别把那次唤醒丢了。
            if (State.Status.IsIdle) return;

            await WaitOrCancelAsync(signal.Task, ct).ConfigureAwait(false);
        }
    }

    /// <summary>关闸（spec §4.11 关闭 / §4.9 ①）：此后 <c>RunAsync</c> 抛 <c>InvalidOperationException</c>、<c>Enqueue*</c> 返回 <c>Rejected</c>；首次调用发 <c>SessionClosing{reason}</c>。</summary>
    /// <param name="reason">关闭原因（容器路径显式给；裸 <c>DisposeAsync</c> 默认 <see cref="SessionCloseReason.ModRequested"/>）。</param>
    /// <remarks>
    /// <para><b>幂等</b>（重复调不抛）。<b>不持门</b>：门在正在跑的 run 手里——拿不到也不该拿。</para>
    /// <para><b>首个原因优先、事件只发一次</b>（spec §4.8.3）：<c>SessionHost</c> 先在关闭路径上带原因调本方法，
    /// 随后 <c>AgentSession.DisposeAsync</c> 第 ① 步 / <see cref="QuiesceAsync"/> 的默认调用看到已发布就不再发，
    /// 订阅者只收到一条 <see cref="SessionClosingPayload"/>。事件在 <c>EventDispatcher.Dispose</c>（<c>DisposeAsync</c> 第 ④ 步）之前入队。</para>
    /// <para>因为不持门，<c>RunAsync</c> 拿门后必须重判一次 <c>_closing</c>（②′，§7.9）：否则"读到 false → 等门 → 关闸 → 拿到门"的
    /// 窗口里，排队的第二个 run 会在 abort 之后、flush / dispose 期间开跑。</para>
    /// </remarks>
    internal void BeginClosing(SessionCloseReason reason = SessionCloseReason.ModRequested)
    {
        _closing = true;
        Queue.Accepting = false;

        if (Interlocked.Exchange(ref _closingPublished, 1) == 0)
        {
            var dispatcher = _dispatcher;
            if (dispatcher is not null)
                dispatcher.Publish(AgentSessionEventKind.SessionClosing, new SessionClosingPayload { Reason = reason });
        }
    }

    /// <summary>关闭收口：① 标 closing → ② abort 当前 run → ②′ 等门排空（带 <c>AbortTimeout</c>，超时不无限等）。</summary>
    /// <remarks>
    /// <para><b>为什么在 <c>AgentLoop</c> 里</b>（R3）：<see cref="_gate"/> 是私有字段，<c>AgentSession.DisposeAsync</c> 够不到；
    /// 把关闭三段 ①→②→②′ 合成一个方法，执行的才是"拥有门的那一方"。Task 10 的 <c>DisposeAsync</c> 以它为第一步，
    /// 接着做 ③ flush → ④ 拆件。</para>
    /// <para><b>不拆任何东西、超时不抛</b>：等不到门（run 没在期限内收口）就继续往下——"关不掉比关不干净更糟"（<c>23</c> 附二 / §4.9）。
    /// 排队的第二个 run 若先抢到门，会在自己的 ②′ 重判 <c>_closing</c> → 抛 → 放门（§4.2 ②′）。</para>
    /// </remarks>
    internal async Task QuiesceAsync()
    {
        // ① 标 closing、拒收（不持门）。
        BeginClosing();

        // ② abort 当前 run + 等一次收口（不持门；内部带 AbortTimeout）。
        await AbortAsync(AbortReason.SessionClosing).ConfigureAwait(false);

        // ②′ 等门排空：带超时（② 超时了 run 还活着、门还在它手里，这里无超时就是死锁）。
        var acquired = await _gate.WaitAsync(_healthPolicy.AbortTimeout).ConfigureAwait(false);
        if (acquired)
        {
            _gate.Release();

            // Finding 2/3：关闭前把仍在排队的注入落盘（吞异常记诊断；closing 下 Pump 不再起新 run）。
            await FinishGateReleaseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>当前异步流是否持有会话门（<c>_runDepth &gt; 0</c>）：run / 压缩 / 导航 / 注册事务内为 true（D-353）。</summary>
    /// <remarks>供 <see cref="ExtensionRegistry.RegisterAsync"/> 入口判重入；写者是本类四个入口的成对 +1 / −1。</remarks>
    internal bool IsGateReentrant => _runDepth.Value > 0;

    /// <summary>进入持门范围（深度 +1）：在调用方同一方法内成对调用（AsyncLocal 才向被 await 的调用传播）。</summary>
    internal void EnterGateDepth() => _runDepth.Value = _runDepth.Value + 1;

    /// <summary>离开持门范围（深度 −1），与 <see cref="EnterGateDepth"/> 配对。</summary>
    internal void ExitGateDepth() => _runDepth.Value = _runDepth.Value - 1;

    /// <summary>取注册租约：等 run 门，拿到后占住它直到 <see cref="IDisposable.Dispose"/>（幂等）。</summary>
    /// <param name="ct">取消：只取消等门（<see cref="_gate"/> 的 <c>WaitAsync</c>）。</param>
    /// <returns>租约：<c>Dispose</c> 放门。</returns>
    /// <remarks>
    /// <para><b>等 run 门</b>：生效点在 run / 压缩结束的边界；<b>run 内调用先抛 <see cref="InvalidOperationException"/></b>
    /// （门在 run 手里，等门会自锁——用 <see cref="_runDepth"/> 当场判）；<b>closing → <see cref="InvalidOperationException"/></b>
    /// （拿门后重判：关闸可能发生在等门期间，先还门再抛）。</para>
    /// <para>拿门后返回 <see cref="GateLease"/>：重复 <c>Dispose</c> 只放一次门（<see cref="Interlocked.Exchange(ref int, int)"/> 守卫）。</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">在 run 内调用；或会话正在关闭。</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> 在等门时取消。</exception>
    internal async Task<IDisposable> WaitRegistrationLeaseAsync(CancellationToken ct)
    {
        if (_runDepth.Value > 0)
            throw new InvalidOperationException("不能在 run 内注册扩展（门在 run 手里，等门会自锁）");

        await _gate.WaitAsync(ct).ConfigureAwait(false);

        // 拿门后重判（与 RunAsync 的 ②′ 同款）：关闸可能发生在等门期间；还没把租约交出去，手动还门再抛。
        if (_closing)
        {
            _gate.Release();
            throw new InvalidOperationException("session is closing");
        }

        return new GateLease(_gate);
    }

    /// <summary>要求会话当前空闲：<see cref="_gate"/> 的 <c>Wait(0)</c> 成功则占住它直到租约 <c>Dispose</c>（幂等）。</summary>
    /// <returns>租约：<c>Dispose</c> 放门。</returns>
    /// <remarks>
    /// <para><b>不排队</b>：有 run（或压缩 / 导航）正在持门 → <c>Wait(0)</c> 立即失败 → 抛
    /// <see cref="InvalidOperationException"/>（<c>会话不空闲：有 run 正在运行</c>）。</para>
    /// <para><b>closing 先判</b>：关闸后直接抛 <c>session is closing</c>，不再碰门。</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">会话正在关闭；或当前有 run 正在运行（门被占）。</exception>
    internal IDisposable RequireIdleLease()
    {
        if (_closing) throw new InvalidOperationException("session is closing");
        if (!_gate.Wait(0)) throw new InvalidOperationException("会话不空闲：有 run 正在运行");
        return new GateLease(_gate);
    }

    /// <summary>占空闲租约跑一段异步操作，放门之后统一 flush 待落盘注入 + 起待起一轮 + 叫醒等待者（Finding 2）。</summary>
    /// <param name="action">持门期间要跑的事（<c>ReloadAsync</c> 等）。</param>
    /// <remarks>
    /// <para><see cref="RequireIdleLease"/> 的调用方必须走这里（或自己保证放门后的收尾），否则操作期间排队的注入
    /// 永远滞留在 <c>_pendingInjected</c>：<c>PendingInjectedCount</c> 非 0 → <c>IsIdle</c> 恒 false / <c>WaitForIdleAsync</c> 挂起。</para>
    /// <para>收尾在 <c>finally</c>：<paramref name="action"/> 抛异常也照常放门、flush（吞异常记诊断）并 Pump；原异常原样上抛。</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">会话正在关闭；或当前不空闲（来自 <see cref="RequireIdleLease"/>）。</exception>
    internal async Task RunWithIdleLeaseAsync(Func<Task> action)
    {
        if (action is null) throw new ArgumentNullException(nameof(action));

        var lease = RequireIdleLease();
        try
        {
            await action().ConfigureAwait(false);
        }
        finally
        {
            lease.Dispose();
            await FinishGateReleaseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>取当前未完成的空闲信号；已是完成态（上一轮 idle 发过的）就换一颗新的。</summary>
    /// <remarks>多个等待者并发时 CAS 只换一次——输家重读，大家拿到同一颗未完成的信号。
    /// 只在 <see cref="_idle"/> 上做 CAS/Volatile：写者是 loop 线程与等待者，读侧任意线程。</remarks>
    private TaskCompletionSource<bool> EnsureIdleSignal()
    {
        while (true)
        {
            var current = Volatile.Read(ref _idle);
            if (!current.Task.IsCompleted) return current;

            var fresh = NewIdleSignal();
            if (ReferenceEquals(Interlocked.CompareExchange(ref _idle, fresh, current), current)) return fresh;
        }
    }

    /// <summary>叫醒空闲等待者重查五项（run 收尾时调）。</summary>
    /// <remarks>对已完成或已经换新的信号都是安全的：<c>TrySetResult</c> 是幂等的，返回 <c>false</c> 就代表那颗已经完成了。</remarks>
    private void SignalIdle() => Volatile.Read(ref _idle).TrySetResult(true);

    private static TaskCompletionSource<bool> NewIdleSignal()
        => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>等 <paramref name="task"/> 完成，或 <paramref name="ct"/> 取消——<b>只取消等待，不取消 task</b>（§4.11）。</summary>
    /// <remarks>
    /// <para><c>Task.WaitAsync</c> 是 .NET 6+（D-278 家族，netstandard2.1 没有），手写成 <c>Task.WhenAny(task, ctTcs.Task)</c>：
    /// <c>ctTcs</c> 由 <c>ct.Register</c> 完成，<c>using</c> 里注销（不注销的话回调会一直挂在那颗 token 源上）。</para>
    /// <para>ct 赢时给 <paramref name="task"/> 挂一个只观察异常的续体：调用方走了，后台 run 的失败不该变成
    /// <c>UnobservedTaskException</c>。</para>
    /// </remarks>
    private static async Task<T> WaitOrCancelAsync<T>(Task<T> task, CancellationToken ct)
    {
        if (task.IsCompleted || !ct.CanBeCanceled) return await task.ConfigureAwait(false);

        var ctTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (ct.Register(state => ((TaskCompletionSource<bool>)state!).TrySetResult(true), ctTcs))
        {
            var winner = await Task.WhenAny(task, ctTcs.Task).ConfigureAwait(false);
            if (!ReferenceEquals(winner, task))
            {
                _ = task.ContinueWith(
                    completed => { _ = completed.Exception; },
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);

                throw new OperationCanceledException("等待已取消（run 继续在后台跑，spec §4.11）", ct);
            }

            return await task.ConfigureAwait(false);
        }
    }

    /// <summary>摘除末尾失败 assistant 之后，最后一条是否仍是 <see cref="UserMessage"/> 或 <see cref="ToolResultMessage"/>（spec §4.4.2 #7 / Finding 5）。</summary>
    private static bool CanContinueWithoutLastAssistant(IReadOnlyList<Message> messages, AssistantMessage? lastAssistant)
    {
        var count = messages.Count;
        if (count > 0 && ReferenceEquals(messages[count - 1], lastAssistant)) count--;
        return IsUserOrToolResult(count > 0 ? messages[count - 1] : null);
    }

    private static bool IsUserOrToolResult(Message? message)
        => message is UserMessage || message is ToolResultMessage;

    /// <summary>最后一条 assistant 的正文（<c>TextContent</c> 拼接）；没有 assistant → <c>null</c>（§4.6.1）。</summary>
    /// <remarks>内容为空块时返回空串而不是 <c>null</c>：那是"模型回了但没说话"，与"没有回答"是两种局面。</remarks>
    private static string? FinalText(AssistantMessage? lastAssistant)
        => lastAssistant is null
            ? null
            : string.Concat(lastAssistant.Content.OfType<TextContent>().Select(text => text.Text));

    /// <summary>消息 → <see cref="MessageRole"/>；<see cref="SystemMessage"/> 返回 <c>null</c>（枚举只有四档，没有 System——D-267③）。</summary>
    /// <remarks>返回 <c>null</c> 时 <c>MessageEnd</c> 只发 <c>EntryAppended</c>、跳过 <c>MessageEnded</c>：
    /// 角色没有对应值时不编一个"最接近的"（Fix round 1 控制裁决）。</remarks>
    private static MessageRole? RoleOf(Message message) => message switch
    {
        UserMessage => MessageRole.User,
        AssistantMessage => MessageRole.Assistant,
        ToolResultMessage => MessageRole.ToolResult,
        _ => null,
    };

    /// <summary>已 <see cref="Dispose"/> → <see cref="ObjectDisposedException"/>（控制面入口共用的守卫；P5.8 起）。</summary>
    /// <remarks><c>internal</c>：<c>AgentSession.BuildDiagnosticsAsync</c> / <c>GetSessionStatsAsync</c> 的转发目标是静态助手，
    /// 自身不知道 loop 的销毁位；由 <c>AgentSession</c> 在转发前调本方法维持「disposed → ODE」的统一口径（spec §4.9 / T59）。</remarks>
    internal void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(AgentLoop));
    }

    /// <summary>幂等（重复调用不抛）：把依赖字段置 <c>null</c>、置 <c>_disposed</c>，并<b>关闸</b>。</summary>
    /// <remarks>
    /// <para><b>不 <c>Dispose</c> 分发器</b>：它的生命周期归 <see cref="Host.AgentSession.DisposeAsync"/>（第 ③ 步），
    /// loop 只是三个持有者之一。<b>也不 <c>Dispose</c> 那把门</b>：正在跑的 run 还要 <c>Release</c> 它，
    /// 先拆门会让收尾抛 <see cref="ObjectDisposedException"/>——门没有非托管资源，不拆不会漏。</para>
    /// <para><b>置 <c>_closing</c></b>：拆完之后的 loop 是一个"指向空"的对象，此时 <c>RunAsync</c> 必须明确拒绝
    /// （<c>InvalidOperationException</c>），而不是在 ⑤ 上 <c>NullReferenceException</c>。规范的五步
    /// （<c>DisposeAsync</c> 先标 closing、再 abort、再等门）归 §4.9，其中 ①②②′ 是 <see cref="QuiesceAsync"/>。</para>
    /// <para><b>幂等守卫用 <see cref="Interlocked.Exchange(ref int, int)"/>（终审 Finding D）</b>：先读后置的检查
    /// 会让两个并发 <c>Dispose</c> 都认为自己是第一个，各自去置空同一组字段。</para>
    /// </remarks>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _closing = true;

        _facts = null;
        _context = null;
        _tools = null;
        _guards = null;
        _options = null;
        _host = null;
        _dispatcher = null;
        _models = null;
        _model = null;
        _artifacts = null;
        _resultGate = null;
        _compactor = null;
        _branch = null;
        _extensions = null;
        _repeat = null;
        _snapshots = null;

        // 缓存预热（P5.8 spec §4.5）：撤销定时器与在飞续命（不写状态）；此后不再有预热。
        _warmer?.Cancel();
        _warmer = null;

        // 自动重试（P5.8 spec §4.4）：拆完不再重试；把取消源摘掉并 Dispose（在飞的重试被取消）。
        _retry.Enabled = false;
        var retryAbort = Interlocked.Exchange(ref _retryAbort, null);
        retryAbort?.Dispose();

        // 注入（P5.8 spec §4.6）：关闸后不再起步；排队中的注入随拆件一起丢弃（已无落盘对象），计数归 0。
        _opened = false;
        lock (_injectedGate)
        {
            _pendingInjected.Clear();
            _pendingTriggerTurns.Clear();
            State.SetPendingInjectedCount(0);
        }
    }

    /// <summary>租约：持 <see cref="_gate"/> 的凭据，<see cref="Dispose"/> 时还门（幂等）。</summary>
    /// <remarks>用 <see cref="Interlocked.Exchange(ref int, int)"/> 守卫 <c>_released</c>：重复 <c>Dispose</c> 只还一次门，
    /// 否则会把信号量计数抬过 1（两个 run 同时进）。</remarks>
    private sealed class GateLease : IDisposable
    {
        private readonly SemaphoreSlim _gate;
        private int _released;

        internal GateLease(SemaphoreSlim gate)
        {
            _gate = gate;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) _gate.Release();
        }
    }

    /// <summary>一次 run 的活跃句柄（spec §4.2 ③ / §4.7）：取消源 + 收口信号。</summary>
    /// <remarks>形状参照 <c>Core.Agent</c> 的 <c>ActiveRun</c>：同一个问题（一个 run 的 CTS + 完成信号），那边已验证过。
    /// 只在 <see cref="_gate"/> 内创建与收尾；<see cref="AbortAsync"/> 从任意线程读它。</remarks>
    private sealed class ActiveRun
    {
        internal ActiveRun()
        {
            Token = Cancellation.Token;
        }

        /// <summary>本次 run 的取消源（<see cref="AbortAsync"/> 的 <c>Cancel()</c> 打在这上面）。</summary>
        internal CancellationTokenSource Cancellation { get; } = new CancellationTokenSource();

        /// <summary>本次 run 的 token（创建时缓存一次：收尾 Dispose 之后不再碰 CTS）。</summary>
        internal CancellationToken Token { get; }

        /// <summary>收口信号：run 收尾（含 CTS Dispose）后完成；<see cref="AbortAsync"/> 等它（带超时）。</summary>
        internal TaskCompletionSource<bool> Completion { get; } =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
