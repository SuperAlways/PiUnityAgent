using System.Collections.Generic;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Agent;

namespace PiUnityAgent.Runtime.Types;

/// <summary>队列排空策略：两个队列各一个模式（D-075；19 B.6.5）。</summary>
/// <remarks>
/// 形状逐字抄 19 B.6.5：<c>record QueuePolicy(QueueMode Steering = OneAtATime, QueueMode FollowUp = OneAtATime)</c>。
/// <c>All</c> → 排队的三句一次全给；<c>OneAtATime</c> → 一次一句，模型看到反应后再给下一句。
/// <c>QueueMode</c> 是 <see cref="PiUnityAgent.Core.Agent.QueueMode"/>，本层不重定义。
/// </remarks>
public sealed record QueuePolicy(
    QueueMode Steering = QueueMode.OneAtATime,    // pi 默认：一条一条
    QueueMode FollowUp = QueueMode.OneAtATime);

/// <summary>
/// 会话状态的只读快照：33 个存值 + 3 个派生（24-b §3.4，D-236 / D-267① / D-285；P5.8 补第 33 个 CacheWarming；冻结形状）。
/// </summary>
/// <remarks>
/// <para>三条规则（19 §四）：不可变（<c>record</c> + <c>init</c>）、不含对象引用、不含 Unity 类型。</para>
/// <para><b>写法偏离（spec §4.2）</b>：24-b 的 <c>required</c> 是"必填"的文档记号，代码一律 <c>init</c> + 默认值——
/// <c>required</c> 是 C# 11，mod 在 Unity 内置编译器（C# 9）里编不过。非空 <c>string</c> 给 <c>string.Empty</c>。</para>
/// <para><b>为什么派生而不是字段</b>：<see cref="IsIdle"/> / <see cref="HasUnresolvedQuarantine"/> 是由别的值算出来的结论，
/// 存成字段就要在每条 return 路径上记得改。</para>
/// <para><b>发布频率</b>：只在离散事件（阶段切换 / 轮次 / 工具 / 重试 / 预算）上换引用，不在 delta 上更新。</para>
/// </remarks>
public sealed record AgentStatus
{
    // —— 运行态（B 面）——
    /// <summary>当前阶段；默认 <see cref="AgentPhase.Idle"/>。</summary>
    public AgentPhase Phase { get; init; }
    /// <summary>旁路：可与任何 Phase 并存。</summary>
    public bool IsCompacting { get; init; }
    /// <summary>旁路：正在退避重试。</summary>
    public bool IsRetrying { get; init; }
    /// <summary>本轮 run 内的第几次模型请求。</summary>
    public int TurnIndex { get; init; }
    /// <summary>正在跑的工具名；null = 没有工具在跑。</summary>
    public string? CurrentTool { get; init; }
    /// <summary>当前重试是第几次（0 = 不在重试）。</summary>
    public int RetryAttempt { get; init; }
    /// <summary>最近一次错误的文本；null = 无错误。</summary>
    public string? LastError { get; init; }
    /// <summary>斜杠命令 handler 正在跑（非 bash）。</summary>
    public bool IsCommandRunning { get; init; }
    /// <summary>有命令输出待回给模型（v5.33 补，替 pi 的 hasPendingBashMessages）。</summary>
    public bool HasPendingCommandOutput { get; init; }

    // —— 身份（A 面）——
    /// <summary>业务键（D-256：是 string，不是类型）。24-b 的 <c>required</c> → <c>init</c> + 非空默认。</summary>
    public string SessionKey { get; init; } = string.Empty;
    /// <summary>太吾世界代数（存档世代的单调计数）。</summary>
    /// <remarks>P5.4：<b>恒 0</b>——没有生产者（spec §4.4 第 11 行 / §8-1），P5.9 才写；本阶段不许顺手写脏。</remarks>
    public long WorldGeneration { get; init; }

    // —— 模型与配置（C 面）——
    /// <summary>模型 id（轻量；详情走 <c>IModelCatalog.Resolve</c>）。</summary>
    public string ModelName { get; init; } = string.Empty;
    /// <summary>provider id。</summary>
    public string ProviderName { get; init; } = string.Empty;
    /// <summary>clamp 后的实际档位。</summary>
    public ThinkingLevel ThinkingLevel { get; init; }
    /// <summary>两个队列的排空模式；默认 <see cref="PiUnityAgent.Core.Agent.QueueMode.OneAtATime"/>（pi 默认）。</summary>
    public QueuePolicy QueuePolicy { get; init; } = new();
    /// <summary>限定的模型集合（引用不复制）；默认空 = 不限制 SetModel（19 B.6.5 已定决策 2）。</summary>
    public IReadOnlyList<ModelRef> ModelScope { get; init; } = Array.Empty<ModelRef>();
    /// <summary>最近一次实际跑过的模型（"配置 A 实际跑 B"）；null = 还没跑过。</summary>
    public string? LastUsedModel { get; init; }
    /// <summary>自动压缩开关。</summary>
    public bool AutoCompactionEnabled { get; init; }
    /// <summary>自动重试开关。</summary>
    public bool AutoRetryEnabled { get; init; }

    // —— 上下文与成本（E 面）——
    /// <summary>当前上下文 token 数；null = 未知（压缩后 / 首次响应前）。</summary>
    public int? ContextTokens { get; init; }
    /// <summary>上下文窗口大小（v0.1 改名：ContextBudget → ContextWindow）。</summary>
    public int ContextWindow { get; init; }
    /// <summary>上下文占用百分比 0–100；null = 未知。</summary>
    public int? ContextPercent { get; init; }

    // —— 工具与命令（F 面）——
    /// <summary>当前可用工具名（字符串副本，不含工具对象）。</summary>
    public IReadOnlyList<string> ActiveToolNames { get; init; } = Array.Empty<string>();
    /// <summary>资源加载失败的条数（19 B.6.7 已定决策 3；D-267 定为 int）</summary>
    public int ResourceErrorCount { get; init; }

    // —— 健康（I 面）——
    /// <summary>最近一次心跳（Ticks）。</summary>
    public long LastHeartbeatTicks { get; init; }
    /// <summary>连续失败次数。</summary>
    public int ConsecutiveFailures { get; init; }
    /// <summary>因队列满而被丢弃的事件数（<c>21</c> §7.3）。<b>单调只增</b>；订阅者看事件的 <c>Seq</c> 空洞也能自己算。</summary>
    public int DroppedEventCount { get; init; }
    /// <summary>非空 = 正在退避，UI 算倒计时。</summary>
    public long? NextRetryAtTicks { get; init; }
    /// <summary>缓存预热状态；<c>null</c> = Off / 未启用（P5.8 第 33 个存值；19 §四 / 23 §6.2.5 / D-156）。</summary>
    public CacheWarmingStatus? CacheWarming { get; init; }

    // —— 四个计数（派生谓词的输入，也是 UI 直接要的数字）——
    /// <summary>待消费消息总数：steer + followUp + 等待注入。</summary>
    public int PendingMessageCount { get; init; }
    /// <summary>其中"已注入、等下一轮进上下文"的那部分。</summary>
    public int PendingInjectedCount { get; init; }
    /// <summary>未决的 Accumulative 写（有 tool_pending 无 tool_result，23 §四）。</summary>
    public int PendingWriteCount { get; init; }
    /// <summary>未裁决的隔离（有 tool_quarantine 无 tool_result，23 §七）。</summary>
    public int UnresolvedQuarantineCount { get; init; }

    // —— 派生 · 不存字段 ——
    /// <summary>是否正在流式输出。</summary>
    public bool IsStreaming => Phase == AgentPhase.Streaming;

    /// <summary>是否有未裁决的隔离（23 §七：有未裁决隔离时不算空闲）。</summary>
    public bool HasUnresolvedQuarantine => UnresolvedQuarantineCount > 0;

    /// <summary>是否真的空闲：Phase 空闲、不在压缩/重试、没有待消费消息、没有未裁决隔离。</summary>
    public bool IsIdle => Phase == AgentPhase.Idle && !IsCompacting && !IsRetrying
                       && PendingMessageCount == 0 && !HasUnresolvedQuarantine;
}
