using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Entries;

namespace PiUnityAgent.Runtime.Types;

// 运行期的值类型：run 的结果 / 队列快照 / 注入 / 导航与压缩 / 资源目录 / 凭据 / 上下文溯源 / 存储键
// + 一个只读端口 IResourceSource（它与 ResourceRoot 同源，放在同一个文件）。
// 出处：24-b §4.3（逐字抄）+ 24-b §3.2（四个拦截点类型，D-239）+ 36 §4.3（ModelContextSnapshot）
// + 38 §2.3 / 08 §7.1（StorageKey）+ 29 §七（ResourceRoot + IResourceSource，D-269②）。
// 默认值口径（spec §4.2 / D-274）：禁 required；非空 string = string.Empty；列表 = Array.Empty<T>()；
// 抽象类型或"空值是无效值"才用 null!，且每处带注释（本文件两处：两个 FirstKeptEntryId 切点）。

/// <summary>一次 run 的结局（23 L772；24-b §4.3）。</summary>
/// <remarks>
/// <c>PendingAtEnd</c> 是 run 结束时还没消费的队列项——UI 要能说"还有 2 句排着"。
/// <c>Usage</c> 全 0 是合法值（失败 / 空响应）。
/// </remarks>
public sealed record RunResult(
    RunStatus Status,
    string? FinalText,
    Usage Usage,
    IReadOnlyList<QueuedTrigger> PendingAtEnd);

/// <summary><c>AbortAsync</c> 的报告（23 §六）：停在哪、等了多久、有没有留下未决写。</summary>
/// <remarks>
/// "停"发生在别的线程，调用方只能拿到报告；<c>QuarantineId</c> 非空 = 留下了未决写、已进隔离区。
/// </remarks>
public sealed record AbortResult(
    bool StoppedRun,
    bool StoppedCompaction,
    bool StoppedRetry,
    int WaitedWriteCount,
    long WaitedMs,
    string? QuarantineId);

/// <summary>队列里的一项（23 L754）：触发源 + 它在哪个槽 + 什么时候进来的。</summary>
/// <remarks><c>QueuedTrigger</c> 只可能取 <c>Steer</c> / <c>FollowUp</c>——<c>Direct</c> 是 <c>RunAsync</c> 直接调，不来自队列（D-272）。</remarks>
public sealed record QueuedTrigger(
    IAgentTrigger Trigger,
    QueueSlot Slot,
    long EnqueuedAtUtcTicks);

/// <summary>待消费队列的只读快照（19 B.6.4）：给 UI 画"还有几句排着"。</summary>
/// <remarks>
/// <para>与 <see cref="QueuedTrigger"/> 分工：这个只有"说了什么 + 在哪个队列"，不带触发源对象。</para>
/// <para><b>本层没有消费者</b>：唯一的 <c>GetPendingMessagesAsync</c> 已由 D-266 判"不补"，
/// <c>GetQueued</c> 返回的是 <see cref="QueuedTrigger"/>。保留它是为 UI 画队列（<c>19</c> A.3），
/// 若 P5.4 发现没有 UI 需要，连类型一起删。</para>
/// </remarks>
public sealed record PendingMessage(
    string Text,
    QueueKind Kind,
    DateTimeOffset EnqueuedAt);

/// <summary>重试策略（<c>24-b</c> §4.3 / <c>19</c> A.4d，<b>6 个字段</b>）。</summary>
/// <remarks>
/// <para><b>为什么在 P5.0 补上</b>：终审发现它是全分支唯一一处"<c>24-b</c> 有、代码没有"的类型——
/// <c>24-b</c> §4.3 列了它、<c>19</c> A.4d 给了完整定义、<c>23</c> L1368 说它要进 <c>PiSettings</c>，
/// 而 <c>39</c> 曾误记"`Ai` 的 <c>Retry.cs</c> 直接用"（那份形状是 `Enabled` / `MaxRetries` /
/// `BaseDelayMs` / `MaxAgentDelayMs`，**不是同一个东西**）。补上之后 <see cref="RetryableError"/> 才有消费者。</para>
/// <para><b>P5.8 起由 <see cref="PiSettings.RetryPolicy"/> 引用</b>（<c>23</c> L1368「进 <c>PiSettings</c>（per-root）」；
/// <c>TODO</c> #53 关，spec §4.11）：<c>PiSettings</c> 从 4 字段变 5 字段，经
/// <c>SessionHost → AgentSessionFactory.BuildAsync → AgentLoop</c> 的内部通道下传。</para>
/// <para><b><see cref="RetryOn"/> 在 init 时防御性复制</b>（P5.8，spec §4.11 / T63）：收进新 <c>HashSet</c> 再转数组交出，
/// 源集合事后被改、或调用方把结果强转回 <c>HashSet</c> 都影响不到本实例；<c>null</c> → 空集（§7.2-23：保守，谁都不重试）。
/// 四类错误的默认集是"语义默认"，改它等于改契约。</para>
/// </remarks>
public sealed record RetryPolicy
{
    /// <summary>总开关；<c>false</c> = 首次失败就报错。</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>最多尝试几次（含首次）。</summary>
    public int MaxAttempts { get; init; } = 3;

    /// <summary>首次退避；之后按 <see cref="Multiplier"/> 递增。</summary>
    public int BaseDelayMs { get; init; } = 1000;

    /// <summary>退避倍数。</summary>
    public float Multiplier { get; init; } = 2f;

    /// <summary>退避上限（30 秒）——再久就不如直接报错让玩家重来。</summary>
    public int MaxDelayMs { get; init; } = 30_000;

    /// <summary>只有这四类可重试（<c>19</c> A.4d）；401/403/400/404 不在枚举里，重试只会烧钱。</summary>
    /// <remarks>init 时复制进新集合再转数组交出（防外部改源集合 / 强转 <c>HashSet</c>）；<c>null</c> → 空集。</remarks>
    public IReadOnlyCollection<RetryableError> RetryOn
    {
        get => _retryOn;
        init => _retryOn = value is null
            ? Array.Empty<RetryableError>()
            : new HashSet<RetryableError>(value).ToArray();
    }

    private RetryableError[] _retryOn = DefaultRetryOn().ToArray();

    /// <summary>四类可重试错误的语义默认集（每次调用给一份新的 <c>HashSet</c>，构造时再定型为数组）。</summary>
    private static HashSet<RetryableError> DefaultRetryOn() => new HashSet<RetryableError>
    {
        RetryableError.RateLimit, RetryableError.ServerError,
        RetryableError.Timeout, RetryableError.NetworkError,
    };
}

/// <summary><c>InjectMessageAsync</c> 的入参（19 A.4e）。</summary>
/// <remarks>
/// <para><b>mod 构造它</b>，所以是位置参数 + 默认值（spec §4.2）。</para>
/// <para><b>三个开关是两个维度，不要混</b>：<c>ExcludeFromContext</c> = 连模型都看不见（只落盘）；
/// <c>Summarizable</c> = 进上下文但不进摘要输入；<c>TriggerTurn</c> = 主动开一轮。
/// <c>ExcludeFromContext = true</c> 时 <c>Summarizable</c> 无意义（实现时短路）。</para>
/// </remarks>
public sealed record InjectedMessage(
    string Text,                                    // 给模型看的内容
    string CustomType,                              // 程序标识（落成 CustomMessageEntry.CustomType）
    string? Source = null,                          // 人类可读来源："玩家执行了命令" / "系统事件"
    bool Display = true,                            // UI 里画不画
    bool Summarizable = true,                       // 是否进摘要输入
    bool TriggerTurn = false,                       // 是否叫醒模型开一轮
    bool ExcludeFromContext = false);               // 记 entry 但不进上下文

/// <summary>扩展读回自己抽屉的一条（19 A.4f）：entry id + 时刻 + 数据。</summary>
public sealed record CustomEntrySnapshot(
    string EntryId,
    long TimestampUtcTicks,
    JsonNode? Data);

/// <summary><c>NavigateTreeAsync</c> 的选项（19 A.4c）；mod 构造它，所以是位置参数 + 默认值。</summary>
public sealed record NavigateOptions(
    bool Summarize = true,                          // 要不要为被放弃的分支写摘要
    string? CustomInstructions = null,
    string? Label = null);

/// <summary><c>CompactAsync</c> 的选项（19 A.4c）；mod 构造它，所以是位置参数 + 默认值。</summary>
/// <remarks><c>TargetRatio</c> = 想压到窗口的百分之多少；null = 用框架默认（0.4）。</remarks>
public sealed record CompactionParameters(
    string? CustomInstructions = null,
    float? TargetRatio = null);

/// <summary>压缩完成后的"结果报告"（19 A.4c；24-b §二 地雷 1 / D-234 / D-235）。</summary>
/// <remarks>
/// <para>它是 <c>CompactAsync</c> 的返回 + <c>CompactionEnded</c> 事件的 payload。与
/// <see cref="CompactionOutput"/>（策略的摘要产物，4 字段）<b>同名不同形已拆开</b>：<c>Status</c> / <c>Elapsed</c> /
/// <c>ModelUsed</c> 三个值策略自己算不出来，不能让 mod 填。</para>
/// <para><b>字段名统一（D-235）</b>：第 2 个字段原叫 <c>CompactionEntryId</c>，统一为 <c>SummaryEntryId</c>
/// （21 §4.2 的 <c>CompactionEnded</c> 行用的就是它，且语义更准：摘要那条 entry 的 id）。
/// <b><c>FirstKeptEntryId</c>（切点）不参与这个统一</b>——两者是不同的 id，但它在这个"结果报告"里没有字段。</para>
/// </remarks>
public sealed record CompactionResult(
    CompactionStatus Status,
    string? SummaryEntryId,
    int TokensBefore,
    int TokensAfter,
    int EntriesSummarized,
    int EntriesKept,
    TimeSpan Elapsed,
    string? ModelUsed,
    string? ErrorMessage);

/// <summary>压缩策略的产物（<c>ICompactionStrategy.SummarizeAsync</c> 的返回；24-b §3.3 / D-234）。</summary>
/// <remarks>
/// <para>与 <see cref="CompactionResult"/>（压缩完成后的结果报告，9 字段）是两个类型——见 <c>24-b</c> §二 地雷 1。
/// 形状逐字抄 `24` §8.2.3，只改名。</para>
/// <para><b>为什么 <c>FirstKeptEntryId</c> 不用 <c>string.Empty</c></b>：它声明的是"从哪条开始保留"，
/// 空串不是"没指定"而是一个<b>错误的切点</b>（投影会从根算起）——按 D-274 情形②写 <c>null!</c>，
/// 只为顶住 CS8618，不代表契约允许 null。</para>
/// </remarks>
public sealed record CompactionOutput
{
    /// <summary>模型生成的摘要，只含叙事。</summary>
    public string Summary { get; init; } = string.Empty;

    /// <summary>声明保留点（单点，不是删除集）。<c>null!</c> 只为顶住 CS8618——空串是无效切点（D-274 情形②）。</summary>
    public string FirstKeptEntryId { get; init; } = null!;

    /// <summary>摘要那次模型调用的用量；null = 没记。</summary>
    public Usage? Usage { get; init; }

    /// <summary>扩展自定义（如记忆条目）；null = 没有。</summary>
    public JsonNode? Details { get; init; }
}

/// <summary><c>ICompactionStrategy.Plan</c> 的入参（24 §8.2.3）：当前窗口 + 预算 + 上次摘要。</summary>
public sealed record CompactionInput
{
    /// <summary>当前窗口（完整内容）。</summary>
    public IReadOnlyList<SessionEntry> Window { get; init; } = Array.Empty<SessionEntry>();

    /// <summary>压缩预算（token）。</summary>
    public int Budget { get; init; }

    /// <summary>上一次的摘要；null = 还没压过。</summary>
    public string? CurrentSummary { get; init; }
}

/// <summary><c>ICompactionStrategy.Plan</c> 的产物（24 §8.2.3，D-194）：要压的完整内容 + 保留点 + 压缩前 token 数。</summary>
/// <remarks>
/// <para><b>给完整 <see cref="SessionEntry"/>，不只给 id</b>（D-194）：<c>SummarizeAsync</c> 本来就要把原文喂给模型，
/// 而且这是"压缩前提炼记忆"的唯一入口。</para>
/// <para><b>声明「保留点」而不是「删除集」</b>：删除集可能算错（漏删 / 多删），保留点是单点。</para>
/// <para><c>FirstKeptEntryId</c> 同 <see cref="CompactionOutput.FirstKeptEntryId"/>：空串是无效切点，
/// 按 D-274 情形②写 <c>null!</c>。</para>
/// </remarks>
public sealed record CompactionPlan
{
    /// <summary>要压掉的那些 entry（完整内容，与 <c>CompactProposal.EntriesToCompact</c> 同源）。</summary>
    public IReadOnlyList<SessionEntry> EntriesToCompact { get; init; } = Array.Empty<SessionEntry>();

    /// <summary>切点：从这条开始保留。<c>null!</c> 只为顶住 CS8618——空串是无效切点（D-274 情形②）。</summary>
    public string FirstKeptEntryId { get; init; } = null!;

    /// <summary>压缩前的 token 数。</summary>
    public int TokensBefore { get; init; }
}

/// <summary>框架即将压缩：把"要压什么"摆给扩展看（24-b §3.2，D-239；<c>OnBeforeCompact</c> 的参数）。</summary>
/// <remarks>
/// <para><b><see cref="EntriesToCompact"/> 给完整内容</b>（D-194）：扩展否决前要看清"要压掉的是什么"，给 id 列表它判不了；
/// 与 <see cref="CompactionPlan.EntriesToCompact"/> 同源。</para>
/// <para><b>判据</b>（<c>18</c> §拦截点表）：<c>OnBeforeCompact</c> <b>只否决这一次</b>——换算法走
/// <see cref="Contracts.ICompactionStrategy"/> 的注册面，不在这里改切点。</para>
/// </remarks>
public sealed record CompactProposal
{
    /// <summary>要压掉的那些 entry（完整内容）。</summary>
    public IReadOnlyList<SessionEntry> EntriesToCompact { get; init; } = Array.Empty<SessionEntry>();

    /// <summary>切点：从这条开始保留。<c>null!</c> 只为顶住 CS8618——空串是无效切点（D-274 情形②）。</summary>
    public string FirstKeptEntryId { get; init; } = null!;

    /// <summary>压缩前的 token 数。</summary>
    public int TokensBefore { get; init; }

    /// <summary>上一次的摘要；<c>null</c> = 还没压过。</summary>
    public string? CurrentSummary { get; init; }

    /// <summary>压缩模式（<see cref="CompactionMode"/>：<c>AfterRun</c> / <c>Interrupt</c>）。</summary>
    public CompactionMode Mode { get; init; }

    /// <summary>玩家 / 调用方给的额外要求；<c>null</c> = 没有。</summary>
    public string? CustomInstructions { get; init; }
}

/// <summary>扩展对一次压缩的答复（24-b §3.2，D-239）：<b>只否决这一次</b>。</summary>
/// <remarks>
/// <para><b>只有 <c>Allow</c> + <c>Reason</c>，没有"改切点"</b>（<c>18</c> §拦截点表）：能改切点就等于换算法，
/// 拦截点会吃掉注册面。</para>
/// <para><see cref="Approve"/> / <see cref="Veto"/> 是 <c>24-b</c> 给的构造便利（模块作者面），不是框架调用点。</para>
/// </remarks>
public sealed record CompactDecision
{
    /// <summary><c>true</c> = 照常压缩；<c>false</c> = 否决这一次（不换算法）。</summary>
    public bool Allow { get; init; }

    /// <summary>否决理由；<b>回给 UI / 日志，不回给模型</b>（压缩被否决时模型不需要知道"有个扩展不同意"）。</summary>
    public string? Reason { get; init; }

    /// <summary>照常压缩。</summary>
    public static CompactDecision Approve() => new() { Allow = true };

    /// <summary>否决这一次，并给出理由。</summary>
    public static CompactDecision Veto(string reason) => new() { Allow = false, Reason = reason };
}

/// <summary>框架即将导航：把"从哪到哪、丢掉什么"摆给扩展看（24-b §3.2，D-239；<c>OnBeforeNavigate</c> 的参数）。</summary>
/// <remarks>判据（<c>18</c> §拦截点表）：它决定<b>世界漂移说明怎么写</b>——"怎么向模型说明世界变了"是 mod 的业务判断。</remarks>
public sealed record NavigateProposal
{
    /// <summary>当前叶子（从哪走）。</summary>
    public string FromLeafId { get; init; } = string.Empty;

    /// <summary>要去的 entry（目标叶子）。</summary>
    public string TargetId { get; init; } = string.Empty;

    /// <summary>被放弃的分支上有多少条（与 <see cref="ForkPoint.DiscardedCount"/> 同源）。</summary>
    public int DiscardedCount { get; init; }

    /// <summary>要不要为被放弃的分支写摘要（= <see cref="NavigateOptions.Summarize"/>）。</summary>
    public bool WillSummarize { get; init; }

    /// <summary>新分支的标签（= <see cref="NavigateOptions.Label"/>）；<c>null</c> = 没给。</summary>
    public string? Label { get; init; }
}

/// <summary>扩展对一次导航的答复（24-b §3.2，D-239）：放不放行 + 世界漂移说明怎么写。</summary>
/// <remarks><see cref="DriftNote"/> <b>可空</b>：框架有默认文案，扩展只在自己有话说时才写（<c>21</c> §4.2 的
/// <c>NavigatedPayload.InjectedDriftNote</c>）。<c>Veto</c> 的理由走同一个字段——<c>Allow = false</c> 时那句话要回给玩家。</remarks>
public sealed record NavigateDecision
{
    /// <summary><c>true</c> = 放行；<c>false</c> = 拒绝这次导航。</summary>
    public bool Allow { get; init; }

    /// <summary>写进 <c>branch_summary</c> entry 的"你换了分支"说明；<c>null</c> = 框架用默认文案。</summary>
    public string? DriftNote { get; init; }

    /// <summary>放行，可选地给一段自定义漂移说明。</summary>
    public static NavigateDecision Approve(string? driftNote = null) => new() { Allow = true, DriftNote = driftNote };

    /// <summary>拒绝这次导航，理由放进 <see cref="DriftNote"/> 回给玩家。</summary>
    public static NavigateDecision Veto(string reason) => new() { Allow = false, DriftNote = reason };
}

/// <summary>资源目录（19 B.6.7）：七个列表，一类资源一栏，不为它加接口成员。</summary>
/// <remarks>
/// <para><b>七个列表的元素类型</b>：<c>Skills</c> / <c>Personas</c> / <c>WorldBooks</c> / <c>Prompts</c> 用
/// <see cref="ResourceItem"/>（资源文件的一级目录项），<c>Commands</c> 用 <see cref="CommandInfo"/>（可调用项），
/// <c>Extensions</c> 用 <see cref="ExtensionInfo"/>，<c>Diagnostics</c> 用 <see cref="ResourceDiagnostic"/>。</para>
/// <para><b><c>Prompts</c> 的一处写法说明</b>：`19` B.6.7 写的是 <c>IReadOnlyList&lt;PromptTemplate&gt;</c>，
/// 而 <c>PromptTemplate</c> 全仓零形状、不在本阶段的类型清单里（模板的契约是 <c>IPromptTemplate</c>，Task 7 才落地）。
/// 本层按同栏的目录项语义用 <see cref="ResourceItem"/> 落地（name / description / sourcePath / modelVisible），
/// 待 <c>IPromptTemplate</c> 定稿后若需要 <c>Content</c> / <c>ArgumentHint</c>，再改这一栏的元素类型。</para>
/// <para>换引用的观察者：<c>ReloadAsync(Resources)</c> 之后这个对象就旧了（19 A.2），UI 要重新拉。</para>
/// </remarks>
public sealed record ResourceCatalog(
    IReadOnlyList<ResourceItem> Skills,
    IReadOnlyList<ResourceItem> Personas,
    IReadOnlyList<ResourceItem> WorldBooks,
    IReadOnlyList<ResourceItem> Prompts,
    IReadOnlyList<CommandInfo> Commands,
    IReadOnlyList<ExtensionInfo> Extensions,
    IReadOnlyList<ResourceDiagnostic> Diagnostics);

/// <summary>资源目录的一项（19 B.6.7）。</summary>
/// <remarks><c>ModelVisible</c> 对应 pi 的 <c>disableModelInvocation</c>（取反）——决定是否进一级目录（进提示词）。</remarks>
public sealed record ResourceItem(
    string Name,
    string? Description,
    string SourcePath,
    bool ModelVisible);

/// <summary>可调用项的一行（19 B.6.7）：斜杠命令与展开型提示词共用。</summary>
/// <remarks><c>IsExpand</c> = true 是展开型（提示词），false 是处理型（跑代码）。</remarks>
public sealed record CommandInfo(
    string Name,
    string? Description,
    string? ArgumentHint,
    bool IsExpand);

/// <summary>加载到的扩展摘要（19 B.6.7 已定决策 1）：工坊要能看"装了哪几个包、各注册几个工具"。</summary>
public sealed record ExtensionInfo(string Name, string? Version, int ToolCount);

/// <summary>资源加载的一条诊断（19 B.6.7）：编译期不报的错（frontmatter 缺字段 / YAML 缩进 / 编码）只能在运行期报。</summary>
public sealed record ResourceDiagnostic(
    string SourcePath,
    string Message,
    DiagnosticSeverity Severity);

/// <summary>某厂商的凭据状态（19 A.5b / 37 §五，D-244）：<b>读不到明文</b>，只有"配没配 + 上次探测结果"。</summary>
public sealed record CredentialStatus(
    bool Configured,
    AuthKind Kind,                                  // None / ApiKey / OAuth
    ProbeResult? LastProbe);                        // 上次 TestAsync 的结果，可为空

/// <summary>一次连通性探测的结果（19 A.5b / 37 §五）。</summary>
/// <remarks><c>TestAsync</c> 真的发一次最小请求——<b>会花钱，不能轮询</b>（37 §五 边界 2）。</remarks>
public sealed record ProbeResult(bool Ok, int? HttpStatus, string? Message);

/// <summary>一次请求的上下文溯源快照（36 §4.3，R17）：三个哈希 + 计数 + 模型名。</summary>
/// <remarks>
/// <para><b>用哈希不存原文</b>：原文可能几十万 token，存不起；而哈希足够回答"两次是不是一样"。
/// 单条约 400 字节，与上下文大小无关。</para>
/// <para><c>ContextHash</c> 只覆盖 <b>system prompt</b>（run 内不变，所以每 run 约 1 条）；
/// <c>09</c> 的 <c>contextDigest</c> 覆盖完整请求体，两者用途不同，不要混。</para>
/// </remarks>
public sealed record ModelContextSnapshot
{
    /// <summary>system prompt 规范化后的 SHA-256。</summary>
    public string ContextHash { get; init; } = string.Empty;

    /// <summary>全部消息数（含历史）。</summary>
    public int MessageCount { get; init; }

    /// <summary>工具集（名字 + 描述 + schema）的 SHA-256。</summary>
    public string ToolsHash { get; init; } = string.Empty;

    /// <summary>物理模型 id。</summary>
    public string ModelName { get; init; } = string.Empty;

    /// <summary>温度等请求参数的 SHA-256。</summary>
    public string ParamsHash { get; init; } = string.Empty;
}

/// <summary>存储路径的三段键（<c>08</c> §7.1；D-255 由 <c>SessionKey</c> 更名而来，D-258 保留三字段形状）。</summary>
/// <remarks>
/// <para><b>它不是业务键</b>：业务键 <c>SessionKey</c> 是 <c>string</c>（D-256，形态如 <c>"yaolao/chat"</c>，带 <c>/</c>）；
/// 本类型是框架<b>生成存储路径的手段</b>——"一个抛、一个转"，同一份数据不可能两种都成立。合成一个就等于让 mod 直接构造存储路径，
/// "路径穿越在类型层面不可能"这道防线就废了。</para>
/// <para><b>本层只冻结三段形状</b>：`08` §7.1 注释里的构造校验（<c>[a-zA-Z0-9_-]{1,64}</c>，不合规直接抛）与
/// <c>ToPath(root)</c> 是存储层（<c>08</c> 的四道防线）的实现，P5.0 只写契约、不写实现（spec §4.1）。</para>
/// </remarks>
public readonly record struct StorageKey(string WorldId, string TaiwuId, string NpcId);

/// <summary>一个资源根：前缀 + 目录（29 §七；D-269②）。</summary>
/// <remarks>
/// 框架不管来源怎么组织，只管"读出来的是什么"——多包场景由 mod 侧合成一个列表，不为每类资源开一个方法。
/// </remarks>
public readonly record struct ResourceRoot(string Prefix, string Directory);

/// <summary>资源来源：只声明"虚拟前缀 → 物理目录"的根列表（29 §七；D-269②）。</summary>
/// <remarks>
/// <para><b>它取代了 <c>19</c> B.6.7 那版四个 <c>Read*</c> 方法</b>（D-269②）：那版把"资源分类"写进了接口——<b>加一类资源就要改接口</b>；
/// 本版是"框架不管来源怎么组织，只管读出来的是什么"。<c>ResourceBlob</c> 一并作废（分类由 <see cref="ResourceCatalog"/> 的七个列表承担）。</para>
/// <para><b>per-session，不是 per-cwd</b>（D-049 / <c>18</c> §三）：药老与说书人可能在同一个游戏目录下，但读不同的人设与世界书。</para>
/// <para><b>为什么给根列表而不是 <c>Resolve(virtualPath)</c> 函数</b>（<c>29</c> §7.1）：给根列表 = 给能力（拼路径与越界校验由框架做一次）；
/// 给解析函数 = 给零件（每个 mod 都要自己正确实现路径拼接 + 越界防护）。</para>
/// </remarks>
public interface IResourceSource
{
    /// <summary>只读根的列表：虚拟前缀 → 物理目录。</summary>
    /// <remarks>例：<c>{ Prefix = "skills", Directory = "D:/Mods/yaolao/skills" }</c> / <c>{ Prefix = "lore", ... }</c>。</remarks>
    IReadOnlyList<ResourceRoot> Roots { get; }
}
