using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Events;

// 24 种事件里 19 种需要新建 payload，字段逐个抄 24-b §4.2 的表（字段名逐字抄 21 §4.2）。
// 另外 5 种复用既有 DTO，不在这里：
//   RunEnded→RunResult / CompactionEnded→CompactionResult / CrashDetected→CrashRecord / HealthChanged→HealthReport（Task 5 的 DTO）
//   EntryAppended→EntrySummary（本文件最后一个类型，不以 "Payload" 结尾，所以不计入 19）
// AgentSessionEvent.Payload 是 object?，本层不引用那四个尚未建的类型。
// 默认值口径（spec §4.2 / D-274）：非空 string 给 = string.Empty；具体 record（Usage）给 new()；
// 抽象类型（IAgentTrigger）用 null! 并注明只为顶住 CS8618。
// 本文件零 JSON 特性（[JsonDerivedType] / [JsonPropertyName] 都在 P5.2）。

/// <summary><c>SessionStarted</c> 的载荷：装配完成、扩展已绑定（21 §4.2）。</summary>
public sealed record SessionStartedPayload
{
    /// <summary>业务键（第 2 层；与外壳的 <see cref="AgentSessionEvent.SessionKey"/> 同值，订阅者不必回头读外壳）。</summary>
    public string SessionKey { get; init; } = string.Empty;

    /// <summary>会话 id（第 3 层，与 SessionKey 无关）。</summary>
    public string SessionId { get; init; } = string.Empty;

    /// <summary>会话怎么开始的（<c>New</c> / <c>Restored</c> / <c>Rewoken</c>）。</summary>
    public SessionOrigin Origin { get; init; }

    /// <summary>恢复时已读回的 entry 条数；新建为 0。</summary>
    public int EntryCount { get; init; }
}

/// <summary><c>SessionClosing</c> 的载荷：开始关闭（五步的第 1 步）。</summary>
public sealed record SessionClosingPayload
{
    /// <summary>关闭原因（<c>ModRequested</c> / <c>WorldChanged</c> / <c>Shutdown</c> / <c>Failed</c>）。</summary>
    public SessionCloseReason Reason { get; init; }
}

/// <summary><c>RunStarted</c> 的载荷：一次 run 开始，带触发源与它在队列里的位置。</summary>
public sealed record RunStartedPayload
{
    /// <summary>这轮是谁发起的。</summary>
    /// <remarks>必填、无默认值：<see cref="IAgentTrigger"/> 是接口，造不出"空触发源"——
    /// 写 <c>null!</c> 只为顶住 CS8618，不代表契约允许 null（D-274）。</remarks>
    public IAgentTrigger Trigger { get; init; } = null!;

    /// <summary>从哪来（<c>Direct</c> = RunAsync 直接调，<c>Steer</c> / <c>FollowUp</c> 来自队列，D-272）。</summary>
    public QueueSlot Slot { get; init; }
}

/// <summary><c>TurnStarted</c> 的载荷：一轮模型请求开始。</summary>
public sealed record TurnStartedPayload
{
    /// <summary>本轮 run 内的第几次模型请求（与 <see cref="AgentStatus.TurnIndex"/> 同义）。</summary>
    public int TurnIndex { get; init; }

    /// <summary>这一轮用的模型（虚拟模型已路由到物理模型）。</summary>
    public ModelRef Model { get; init; }
}

/// <summary><c>TurnEnded</c> 的载荷：一轮结束（带用量与停止原因）。</summary>
public sealed record TurnEndedPayload
{
    /// <summary>与 <see cref="TurnStartedPayload.TurnIndex"/> 配对。</summary>
    public int TurnIndex { get; init; }

    /// <summary>这一轮的用量；全 0 是合法值（失败 / 空响应）。</summary>
    public Usage Usage { get; init; } = new();

    /// <summary>provider 的停止原因原文（<c>stop</c> / <c>toolUse</c> / <c>maxTokens</c> …）；null = 没拿到。</summary>
    public string? StopReason { get; init; }
}

/// <summary><c>PhaseChanged</c> 的载荷：<see cref="AgentPhase"/> 迁移。</summary>
public sealed record PhaseChangedPayload
{
    /// <summary>迁移前。</summary>
    public AgentPhase From { get; init; }

    /// <summary>迁移后。</summary>
    public AgentPhase To { get; init; }
}

/// <summary><c>MessageEnded</c> 的载荷：一条消息定稿（只带角色，不带正文）。</summary>
public sealed record MessageEndedPayload
{
    /// <summary>消息 id；正文去 <c>GetHistoryAsync</c> 拉（纪律①：带摘要不带正文）。</summary>
    public string MessageId { get; init; } = string.Empty;

    /// <summary>角色（D-267③：<c>ChatRole</c> 已合并进 <see cref="MessageRole"/>，不另立枚举）。</summary>
    public MessageRole Role { get; init; }

    /// <summary>这条消息里有没有工具调用——UI 据此决定要不要等 <c>ToolStarted</c>。</summary>
    public bool HasToolCalls { get; init; }
}

/// <summary><c>ToolStarted</c> 的载荷：工具名 + 参数摘要（截断）。</summary>
public sealed record ToolStartedPayload
{
    /// <summary>provider 给的调用 id；与 <c>ToolEnded</c> 配对。</summary>
    public string CallId { get; init; } = string.Empty;

    /// <summary>工具名。</summary>
    public string ToolName { get; init; } = string.Empty;

    /// <summary>参数摘要（截断后的字符串，不是完整 JSON）。</summary>
    public string ArgsSummary { get; init; } = string.Empty;

    /// <summary>嵌套调用才有：父工具调用的 <see cref="CallId"/>（21 §九之二）；null = 顶层。</summary>
    public string? ParentCallId { get; init; }
}

/// <summary><c>ToolEnded</c> 的载荷：终态（错误 / 耗时 / 结果摘要）。</summary>
public sealed record ToolEndedPayload
{
    /// <summary>与 <see cref="ToolStartedPayload.CallId"/> 配对。</summary>
    public string CallId { get; init; } = string.Empty;

    /// <summary>工具名（<c>ToolStarted</c> 之后可能已被改动，这里再带一次）。</summary>
    public string ToolName { get; init; } = string.Empty;

    /// <summary>是否以错误结束。</summary>
    public bool IsError { get; init; }

    /// <summary>耗时（毫秒）。</summary>
    public long DurationMs { get; init; }

    /// <summary>结果摘要（截断后的字符串，不是完整结果）。</summary>
    public string ResultSummary { get; init; } = string.Empty;

    /// <summary>嵌套调用才有：父工具调用的 id（21 §九之二）；null = 顶层。</summary>
    public string? ParentCallId { get; init; }
}

/// <summary><c>CompactionStarted</c> 的载荷：压缩开始，带时机与压缩前 token 数。</summary>
public sealed record CompactionStartedPayload
{
    /// <summary>压缩的时机（<c>AfterRun</c> / <c>Interrupt</c>）。</summary>
    /// <remarks>字段名逐字抄 21 §4.2（它写 <c>Reason</c> 但没给类型）；类型按 <see cref="CompactionMode"/> 定
    /// （24-b §4.2 勘误 / §十 待定 5）——<c>CompactAsync</c> 的第一个参数就是它。
    /// 它与 <see cref="RetryStartedPayload.Reason"/>（<see cref="CompactionTrigger"/>）同名不同义，不要混。</remarks>
    public CompactionMode Reason { get; init; }

    /// <summary>压缩前估算的 token 数。</summary>
    public int EstimatedTokensBefore { get; init; }
}

/// <summary><c>Navigated</c> 的载荷：换了叶子（会话树导航）。</summary>
public sealed record NavigatedPayload
{
    /// <summary>导航前的叶子 entry id。</summary>
    public string FromLeafId { get; init; } = string.Empty;

    /// <summary>导航后的叶子 entry id。</summary>
    public string ToLeafId { get; init; } = string.Empty;

    /// <summary>是否补了一条"世界已漂移"的说明（18 的 <c>OnBeforeNavigate</c> 拦下来的 <c>DriftNote</c>）。</summary>
    public bool InjectedDriftNote { get; init; }
}

/// <summary><c>RetryScheduled</c> 的载荷：排定了，等延迟。</summary>
public sealed record RetryScheduledPayload
{
    /// <summary>重试的是哪一类（与 <see cref="Cause"/> 正交：Kind 说"重试什么"，Cause 说"为什么失败"）。</summary>
    public RetryKind Kind { get; init; }

    /// <summary>这是第几次重试（从 1 起）。</summary>
    public int Attempt { get; init; }

    /// <summary>策略允许的上限。</summary>
    public int MaxAttempts { get; init; }

    /// <summary>本次退避时长（毫秒）。</summary>
    public int DelayMs { get; init; }

    /// <summary>失败原因（"为什么重试"，与 Kind 正交）。</summary>
    public string Cause { get; init; } = string.Empty;
}

/// <summary><c>RetryStarted</c> 的载荷：延迟到了，真正开始请求。</summary>
public sealed record RetryStartedPayload
{
    /// <summary>重试的是哪一类。</summary>
    public RetryKind Kind { get; init; }

    /// <summary>仅 <see cref="RetryKind.Compaction"/> 带：压缩的触发原因（<c>Manual</c> / <c>Threshold</c> / <c>Overflow</c>）；其余为 null。</summary>
    public CompactionTrigger? Reason { get; init; }
}

/// <summary><c>RetryEnded</c> 的载荷：重试结束。</summary>
public sealed record RetryEndedPayload
{
    /// <summary>重试的是哪一类。</summary>
    public RetryKind Kind { get; init; }

    /// <summary>这次重试是否成功。</summary>
    public bool Success { get; init; }

    /// <summary>最终失败的错误原文；成功为 null。</summary>
    public string? FinalError { get; init; }
}

/// <summary><c>ModelChanged</c> 的载荷：模型切换生效（含 clamp 后的思考档位）。</summary>
public sealed record ModelChangedPayload
{
    /// <summary>切换前的模型；null = 首次选定（没有"前一个"）。</summary>
    public ModelRef? From { get; init; }

    /// <summary>切换后的模型。</summary>
    public ModelRef To { get; init; }

    /// <summary>实际生效的思考档位（已按新模型的能力 clamp）。</summary>
    public ThinkingLevel EffectiveThinking { get; init; }
}

/// <summary><c>ThinkingChanged</c> 的载荷：思考档位变更。</summary>
public sealed record ThinkingChangedPayload
{
    /// <summary>变更后的档位（clamp 后，即真正发给模型的档位）。</summary>
    public ThinkingLevel Level { get; init; }
}

/// <summary><c>CommandStarted</c> 的载荷：斜杠命令 handler 开始（对应 <c>Status.IsCommandRunning</c>）。</summary>
public sealed record CommandStartedPayload
{
    /// <summary>命令名。</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>原始参数串（未解析、未拆分，由 handler 自己解释）。</summary>
    public string Args { get; init; } = string.Empty;
}

/// <summary><c>CommandEnded</c> 的载荷：斜杠命令 handler 结束。</summary>
public sealed record CommandEndedPayload
{
    /// <summary>命令名。</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>handler 是否成功（异常 = false）。</summary>
    public bool Ok { get; init; }

    /// <summary>耗时（毫秒）。</summary>
    public long DurationMs { get; init; }
}

/// <summary><c>MessageInjected</c> 的载荷：<c>InjectMessageAsync</c> 成功落盘（四个开关全带）。</summary>
public sealed record MessageInjectedPayload
{
    /// <summary>全局命名空间，约定 <c>&lt;modId&gt;.&lt;用途&gt;</c>（D-139）。</summary>
    public string CustomType { get; init; } = string.Empty;

    /// <summary>是否在 UI 里展示。</summary>
    public bool Display { get; init; }

    /// <summary>是否进摘要输入（压缩时喂给摘要模型）。</summary>
    public bool Summarizable { get; init; }

    /// <summary>是否因此开一轮（<c>true</c> 时框架构造 <c>InjectedTrigger</c> 触发 run）。</summary>
    public bool TriggerTurn { get; init; }
}

/// <summary><c>EntryAppended</c> 的载荷：只带摘要，不带整条 entry（21 §9.2.1）。</summary>
/// <remarks>不以 <c>Payload</c> 结尾——它是 5 个复用既有 DTO 的 Kind 之一，且是其中唯一由本层新建的那个。</remarks>
public sealed record EntrySummary
{
    /// <summary>entry id（8 位 hex）；内容去 <c>GetHistoryAsync</c> 拉。</summary>
    public string EntryId { get; init; } = string.Empty;

    /// <summary>11 种 entry 的哪一种。</summary>
    public EntryKind Kind { get; init; }

    /// <summary>写入时刻（UTC ticks）。</summary>
    public long TimestampUtcTicks { get; init; }
}
