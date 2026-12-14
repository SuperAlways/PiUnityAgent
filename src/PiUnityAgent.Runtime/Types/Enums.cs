namespace PiUnityAgent.Runtime.Types;

// 契约枚举层。取值逐字抄文档，出处写在每个枚举的 <summary> 里。
// 只放 enum——本层没有 class 实现（唯一例外是 Polyfills/IsExternalInit.cs）。

/// <summary>会话的五个运行阶段（24-b §3.4，D-236）。</summary>
public enum AgentPhase
{
    Idle,
    Thinking,
    Streaming,
    ToolRunning,
    WaitingMainThread,   // 工具已编组到主线程等结果
}

/// <summary>11 种 entry（19 L1525；顺序以 19 的枚举为准，20 §4 的表顺序不同）。</summary>
public enum EntryKind
{
    Message,
    CustomMessage,
    BranchSummary,
    Compaction,
    ThinkingLevelChange,
    ModelChange,
    Usage,
    Label,
    SessionInfo,
    Custom,
    ContextEdit,
}

/// <summary>24 种会话事件（21 §4.1 是唯一权威）。</summary>
public enum AgentSessionEventKind
{
    // —— 生命周期 2 ——
    SessionStarted,      // 装配完成、扩展已绑定（含"从哪来"）
    SessionClosing,      // 开始关闭（五步的第 1 步）

    // —— 运行 5 ——
    RunStarted,          // 一次 run 开始（含触发源）
    RunEnded,            // 含 RunResult（Completed / Aborted / Failed）
    TurnStarted,         // 一轮模型请求开始
    TurnEnded,           // 一轮结束（含 usage / stopReason）
    PhaseChanged,        // AgentPhase 迁移

    // —— 消息 2 ——
    MessageEnded,        // 一条消息定稿（含 Role）
    EntryAppended,       // 有 entry 写进 session 文件（含 entry 摘要）

    // —— 工具 2 ——
    ToolStarted,         // 含工具名、参数摘要
    ToolEnded,           // 含 isError / durationMs / 结果摘要

    // —— 压缩分支 3 ——
    CompactionStarted,   // 含 reason（类型是 CompactionMode：AfterRun / Interrupt；CompactionTrigger 是 RetryStartedPayload 用的，两者同名不同义）
    CompactionEnded,     // 含 CompactionResult
    Navigated,           // 换了叶子（含 from / to / 是否补了世界漂移说明）

    // —— 重试 3 ——
    RetryScheduled,      // 排定了，等延迟（含 kind / attempt / delayMs / cause）
    RetryStarted,        // 延迟到了，真正开始请求（含 kind / reason）
    RetryEnded,          // 结束（含 kind / success / finalError）

    // —— 模型推理 2 ——（21 原分组名「配置生效」）
    ModelChanged,        // 含 from / to / effectiveThinking
    ThinkingChanged,     // 含 level（clamp 后）

    // —— 命令 2 ——
    CommandStarted,      // 斜杠命令 handler 开始（对应 Status.IsCommandRunning）
    CommandEnded,

    // —— 注入 1 ——
    MessageInjected,     // InjectMessageAsync 成功落盘

    // —— 健康 2 ——
    CrashDetected,       // 含 CrashRecord（启动时补发一次）
    HealthChanged,       // 含 HealthReport（判定变化时才发）
}

/// <summary>一次 run 的「起因」（19 A.4a）。</summary>
public enum TriggerKind
{
    User,       // 玩家输入（输入框、按钮菜单选了一句）
    System,     // 框架/游戏事件（过月、世界事件、定时）
    Injected,   // 扩展注入后要求开一轮（InjectedMessage.TriggerTurn = true）
    Retry,      // 自动重试（不由外部发起）
}

/// <summary>一次 run 的结局（21 L144 / D-268①）。</summary>
public enum RunStatus
{
    Completed,
    Aborted,
    Failed,
}

/// <summary>为什么 abort（23 §六）。</summary>
public enum AbortReason
{
    Caller,
    SessionClosing,
    Supervisor,
    ModUnload,
}

/// <summary>投递结果：收到或被拒（23 §二）。</summary>
public enum EnqueueDisposition
{
    Queued,
    Rejected,
}

/// <summary>触发源在队列里的位置（21 §4.2 / 24-b §4.2。Direct = RunAsync 直接调，不来自队列 —— 23 曾漏它，见 D-272）。</summary>
public enum QueueSlot
{
    Direct,
    Steer,
    FollowUp,
}

/// <summary>待消费消息属于哪个队列（19 L1699/L1708 只给了用法，取值文档未写——按 pi 的两队列定为 Steer / FollowUp）。</summary>
public enum QueueKind
{
    Steer,
    FollowUp,
}

/// <summary>压缩的时机（19 A.4c）。</summary>
public enum CompactionMode
{
    AfterRun,    // 默认：排队到本轮结束再压（不打断正在生成的回复）
    Interrupt,   // 照 pi：先 abort 整段，再压（干净，但打断）
}

/// <summary>压缩任务的结果（19 A.4c）。</summary>
public enum CompactionStatus
{
    Completed,         // 压完了
    NothingToCompact,  // 太短，没什么可压
    AlreadyCompacted,  // 已是压缩后的状态
    Cancelled,         // 被 AbortCompactionAsync 取消
    Failed,            // 模型调用失败 / 摘要超时
}

/// <summary>压缩的触发原因（24-b §4.2.1；仅 RetryStartedPayload 在 Kind == Compaction 时带）。</summary>
public enum CompactionTrigger
{
    Manual,      // 玩家 / mod 显式调 CompactAsync
    Threshold,   // 上下文超阈值自动压
    Overflow,    // 请求因超窗失败后压
}

/// <summary>mod 对模型的约束强度（19 A.4b）。</summary>
public enum ModelPolicy
{
    Suggested,   // 默认：mod 只是建议，玩家可换 provider 与模型
    Required,    // mod 定死：玩家能在同 provider 内换模型，但不能换家
}

/// <summary>恢复会话时原模型不可用怎么办（19 A.4b）。</summary>
public enum RestorePolicy
{
    Fallback,    // 默认：用 settings 默认 + 插一条系统提示
    Strict,      // 拒绝恢复（说书人这类要求文风连续的场景）
}

/// <summary>GenerationParams 里哪几个字段被显式设置（19 A.4b）。</summary>
[Flags]
public enum ParamMask
{
    None = 0,
    MaxOutputTokens = 1,
    Temperature = 2,
    TopP = 4,
    Stop = 8,
    All = 15,
}

/// <summary>SetModelAsync 的结果（19 A.4b）。</summary>
public enum ModelChangeStatus
{
    AppliedNow,   // loop 空闲 → 立刻生效
    Queued,       // run 中 → 下一个请求前生效
    Rejected,     // 校验没过（不在 catalog / 没 key / 标记不可用），没排队
}

/// <summary>虚拟模型路由这次请求的理由（19 A.4e3）。</summary>
public enum ModelRouteReason
{
    User,          // 用户消息后的第一个请求
    Continuation,  // loop 内其余请求（工具结果之后）
    Retry,         // 失败重试（含压缩后因超窗重试）
    Direct,        // loop 外的请求（压缩摘要、扩展调用）
}

/// <summary>工具从哪来（19 L1824 行内注释 / D-268④）。</summary>
public enum ToolSource
{
    Builtin,
    Extension,
    Custom,
}

/// <summary>工具的副作用档位（23 §5.1，D-183）。</summary>
public enum SideEffectKind
{
    None,           // 纯计算：算数值、格式化、查表
    Idempotent,     // 读 / 覆盖写：read / grep / write（默认）
    Accumulative,   // 累加改：give_item / adjust_favor ← 走预写 + 可能进隔离
}

/// <summary>恢复时"查回执"的三档结论（23 §5.1）。</summary>
public enum ReconcileVerdict
{
    Applied,
    NotApplied,
    Unknown,
}

/// <summary>能落进 Details.code 的三种工具失败（36 §2.1，D-226）——成员名就是 Details.code 的字符串常量。</summary>
public enum ToolFailureCode
{
    tool_execution_failed,        // R2 的 ITool → AgentTool 适配器自己 catch
    tool_result_invalid,          // 框架闸门在 AfterToolCall 查 Content 块类型
    tool_result_limit_exceeded,   // 框架闸门截断时写
}

/// <summary>重试的是哪一类（24-b §4.2.1；与"为什么重试"（Cause）正交）。</summary>
public enum RetryKind
{
    ModelRequest,
    Compaction,
    BranchSummary,
}

/// <summary>只有这四类错误可重试（19 A.4d；AuthError / BadRequest / ModelNotFound 不在枚举里——重试只会烧钱）。</summary>
public enum RetryableError
{
    RateLimit,
    ServerError,
    Timeout,
    NetworkError,
}

/// <summary>缓存预热的档位（19 A.4e2；框架默认 Off）。</summary>
public enum CacheWarmingMode
{
    Off,        // 框架默认：不预热（不替 mod 花钱）
    Streaming,  // 只在一个 run 还没结束时续
    Idle,       // 空闲时也续（赌玩家会回来）
}

/// <summary>预热状态的三个取值（19 L851 行内注释 / D-268③）。</summary>
public enum CacheWarmingState
{
    Inactive,
    Scheduled,
    Refreshing,
}

/// <summary>一次"续不续"的决定（19 A.4e2）。</summary>
public enum CacheWarmingAction
{
    Warm,
    Stop,
}

/// <summary>决策所处的阶段（19 A.4e2）。</summary>
public enum CacheWarmingPhase
{
    Streaming,
    Idle,
}

/// <summary>崩溃的三类（19 L2067；第三个 ThreadDeath 是我们加的）。</summary>
public enum CrashKind
{
    UncaughtException,
    FatalError,
    ThreadDeath,
}

/// <summary>健康判定（19 L2052，判定由框架做）。</summary>
public enum HealthVerdict
{
    Healthy,
    Degraded,
    Stuck,
    Faulted,
}

/// <summary>健康问题的七个取值（19 L2053 + 21 §7.3 的 EventBacklog）。</summary>
public enum HealthIssue
{
    None,
    NoHeartbeat,
    MainThreadBlocked,
    RepeatedFailure,
    UnresolvedQuarantine,
    CrashDetected,
    EventBacklog,       // 事件队列积压/丢事件（21 §7.3）
}

/// <summary>资源诊断的严重度（19 L1949）。</summary>
public enum DiagnosticSeverity
{
    Info,
    Warning,
    Error,
}

/// <summary>凭据的三档状态（37 §五 / A.5b，D-244）；与 Ai 的 AuthType（2 值）是两个类型，不做别名。</summary>
public enum AuthKind
{
    None,     // 未配置——UI 要能显示这个状态，所以它是一个值而不是 null
    ApiKey,
    OAuth,
}

/// <summary>自定义 provider 的认证方式（37 §六）；<c>ApiKeyHeader</c> 的 header 名在 <c>CustomProvider.ApiKeyHeaderName</c>。</summary>
/// <remarks>为什么不是写死的 <c>x-api-key</c>：header 名可配，枚举值不该写死一个具体名字（37 §六）。<c>None</c> = 本地服务（Ollama / LM Studio）不要认证。</remarks>
public enum AuthScheme
{
    Bearer,
    ApiKeyHeader,
    None,
}

/// <summary>会话怎么开始的（24-b §4.2.1，SessionStartedPayload.Origin）。</summary>
public enum SessionOrigin
{
    New,        // 新建
    Restored,   // 从 JSONL 恢复
    Rewoken,    // 框架重启后唤醒（14 §4.2 的 watchdog 路径）
}

/// <summary>会话为什么关闭（24-b §4.2.1，SessionClosingPayload.Reason）。</summary>
public enum SessionCloseReason
{
    ModRequested,   // mod 主动关
    WorldChanged,   // 存档切换
    Shutdown,       // 进程退出
    Failed,         // 失败后关闭
}

/// <summary>消息角色（24-b §4.2.1，MessageEndedPayload.Role；D-267③ 与 ChatRole 合一）。</summary>
public enum MessageRole
{
    User,
    Assistant,
    ToolResult,
    Custom,
}

/// <summary>历史翻页的方向（D-268②；默认 Backward，见 HistoryQuery）。</summary>
public enum HistoryDirection
{
    Backward,
    Forward,
}

/// <summary>隔离区的人工裁决（23 §七）。</summary>
public enum QuarantineVerdict
{
    Applied,
    NotApplied,
    Retry,
}

/// <summary>ReloadAsync 的重载范围（19 A.5c；刻意不含 Extensions）。</summary>
[Flags]
public enum ReloadScope
{
    Settings = 1,    // settings.json / auth.json / models.json
    Resources = 2,   // skill / prompt / 世界书文件（重新扫目录）
    Templates = 4,   // 系统提示词模板
    All = Settings | Resources | Templates,
}
