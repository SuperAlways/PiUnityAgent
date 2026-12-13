using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Runtime.Types;

// 模型面的值类型：目录元数据 / 价格 / 生成参数 / 装配选项 / 切换结果 / 虚拟模型路由 / 缓存预热。
// 出处：24-b §4.3（ModelInfo / ModelPricing / GenerationParams / ModelChangeOutcome / ModelRoute* /
// VirtualModelDefinition / CacheWarming*）+ 37 §三 / §五 / §七（ModelInfo / ModelPricing / ProbeResult 所在文件）。
// VirtualModelDefinition 取 24-b §4.4 的 7 字段 / Task 版（D-268；24 §8.3.3 那版 4 字段 / ValueTask 是 P4.1 早期稿，已废）。
// 默认值口径（spec §4.2 / D-274）：禁 required；非空 string = string.Empty；列表 = Array.Empty<T>()。

/// <summary>模型静态元数据（37 §三）：全是编译期常量或用户配置，不含凭据、不含 baseUrl 覆盖（D-143）。</summary>
/// <remarks>
/// <para>它是 <see cref="ModelRef"/>（键）→ 元数据的解析结果，<c>IModelCatalog.Resolve</c> 的返回。</para>
/// <para><c>ThinkingLevels</c> 是<b>字段</b>不是方法（D-243）：档位是静态事实，与 <c>SupportsThinking</c> 同一种东西。
/// 空列表 = 不支持思考（<c>Off</c> 不是"一个档位"，是"没开思考"）。</para>
/// </remarks>
public sealed record ModelInfo(
    ModelRef Ref,
    string DisplayName,
    int ContextWindow,                              // 虚拟模型：首轮用定义值，之后用物理模型的
    int MaxOutputTokens,
    bool SupportsThinking,
    IReadOnlyList<ThinkingLevel> ThinkingLevels,
    bool SupportsTools,
    bool IsVirtual,                                 // 这个条目要经过 route 才能发请求
    ModelPricing? Pricing);                         // 可空：自定义模型常常不知道价

/// <summary>每百万 token 的价格（37 §七）。不含 <c>Ai</c> 的阶梯价——那是 <c>Ai</c> 的细节（<c>TODO</c> #46）。</summary>
public sealed record ModelPricing(
    double InputPerMillion,
    double OutputPerMillion,
    double CacheReadPerMillion,
    double CacheWritePerMillion);

/// <summary>一次请求的生成参数（19 A.4b）。</summary>
/// <remarks>
/// <para><b>mod 构造它</b>，所以是位置参数 + 默认值（spec §4.2）。全字段可空 = "这一项不指定"。</para>
/// <para><b>刻意不含 Thinking</b>：思考等级只走 <c>SetThinkingLevel</c> 一条路，避免两个来源改同一状态（D-107）。</para>
/// </remarks>
public sealed record GenerationParams(
    int? MaxOutputTokens = null,
    float? Temperature = null,
    float? TopP = null,
    IReadOnlyList<string>? Stop = null);

/// <summary>会话装配时的模型策略（18 §ModelOptions；19 A.4b 的三方交汇点）。</summary>
/// <remarks>
/// 六个字段全是"事实"（默认哪个 / 允许玩家改什么 / 不可用怎么办），不是"这一轮该用哪个"——
/// 后者是虚拟模型路由（<see cref="VirtualModelDefinition"/>），按 <c>PRINCIPLES</c> §2.3 不能进 options。
/// </remarks>
public sealed record ModelOptions
{
    /// <summary>mod 建议用哪个；null = 用全局默认模型。</summary>
    public ModelRef? Default { get; init; }

    /// <summary>玩家能否换 provider（默认 <see cref="ModelPolicy.Suggested"/>）。</summary>
    public ModelPolicy Policy { get; init; } = ModelPolicy.Suggested;

    /// <summary>请求参数推荐；null = 全用框架默认。</summary>
    public GenerationParams? Params { get; init; }

    /// <summary>哪些参数开放给玩家改（默认一个都不开放）。</summary>
    public ParamMask OpenToPlayer { get; init; } = ParamMask.None;

    /// <summary>恢复会话时原模型不可用怎么办（默认降级 + 插一条系统提示）。</summary>
    public RestorePolicy Restore { get; init; } = RestorePolicy.Fallback;

    /// <summary>缓存预热档位；框架默认 <see cref="CacheWarmingMode.Off"/>——不替 mod 花钱（D-149）。</summary>
    public CacheWarmingMode CacheWarming { get; init; } = CacheWarmingMode.Off;
}

/// <summary><c>SetModel</c> 的结果（19 A.4b）：立刻生效 / 排队 / 被拒。</summary>
public sealed record ModelChangeOutcome(
    ModelChangeStatus Status,
    ModelRef? From,
    ModelRef? To,
    ThinkingLevel EffectiveThinkingLevel,
    string? RejectReason);

/// <summary>虚拟模型路由器看到的这一轮请求（19 A.4e3；24-b §4.3）。</summary>
/// <remarks>
/// <para><b>字段名里的 <c>Messages</c> 是 <c>Ai.Types.Message</c></b>：<c>24-b</c> / <c>19</c> 写的
/// <c>AgentMessage</c> 是文档别名（24-b §十-1），代码里没有这个类型。</para>
/// <para><c>Messages</c> 给<b>全量</b>（含 system）：路由要看内容（pi 的 classifier 拿首条用户消息判复杂度）。</para>
/// <para><c>State</c> 是 <c>JsonNode</c>：状态是扩展自己的形状，框架只管存取（存 <c>custom</c> entry，跟分支走）。</para>
/// </remarks>
public sealed record ModelRouteRequest
{
    /// <summary>选中的虚拟模型。</summary>
    public ModelRef Selected { get; init; }

    /// <summary>当前思考档位（clamp 后）。</summary>
    public ThinkingLevel ThinkingLevel { get; init; }

    /// <summary>这次请求的理由（<c>User</c> / <c>Continuation</c> / <c>Retry</c> / <c>Direct</c>）。</summary>
    public ModelRouteReason Reason { get; init; }

    /// <summary>上次成功的物理模型；null = 还没有。</summary>
    public ModelRef? Previous { get; init; }

    /// <summary>上次路由状态（从 branch 读回）；null = 第一次。</summary>
    public JsonNode? State { get; init; }

    /// <summary>本轮完整上下文（含 system）。<c>AgentMessage</c> 是文档别名，代码里是 <see cref="Message"/>。</summary>
    public IReadOnlyList<Message> Messages { get; init; } = Array.Empty<Message>();

    /// <summary>失败的那次请求；仅 <see cref="ModelRouteReason.Retry"/> 时有值。</summary>
    public FailedRequestInfo? Failed { get; init; }
}

/// <summary>路由结果：一个已注册且有凭据的<b>物理</b>模型（19 A.4e3）。</summary>
public sealed record ModelRoute(
    ModelRef Model,
    ThinkingLevel ThinkingLevel,
    JsonNode? State = null);                        // null = 保持上次状态

/// <summary>失败的那次请求（19 A.4e3）：含 <c>StopReason</c> 与 <c>ErrorMessage</c>，路由据此避开。</summary>
public sealed record FailedRequestInfo(
    ModelRef Model,
    ThinkingLevel ThinkingLevel,
    AssistantMessage Message);

/// <summary>虚拟模型的定义（24-b §4.4 的 7 字段 / <c>Task</c> 版；D-268）。</summary>
/// <remarks>
/// <para><b>为什么是 7 字段而不是 <c>24</c> §8.3.3 的 4 字段</b>：那版是 P4.1 的早期稿（<c>ValueTask</c> + <c>MaxTokens</c>），
/// 已被 <c>19</c> A.4e3 取代；<c>24-b</c> 是 12-13 的冻结版（<c>24-b</c> §4.4 已注明"不改文档，因为 24 §8.3.3 的定位是待定"）。</para>
/// <para><b>路由可以是 async</b>：路由本身可能调模型（分类器）——这是它不能做成纯函数的原因。</para>
/// </remarks>
public sealed record VirtualModelDefinition
{
    /// <summary>挂靠的厂商 id（可挂在已有厂商下）。</summary>
    public string Provider { get; init; } = string.Empty;

    /// <summary>虚拟模型 id（不得与物理模型重名）。</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>UI 显示名。</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>上下文窗口；null = 首轮未知，用物理模型的。</summary>
    public int? ContextWindow { get; init; }

    /// <summary>最大输出 token；null = 用物理模型的。</summary>
    public int? MaxOutputTokens { get; init; }

    /// <summary>支持的思考档位；null = 用物理模型的。</summary>
    public IReadOnlyList<ThinkingLevel>? ThinkingLevels { get; init; }

    /// <summary>路由器：给定这一轮的请求，返回要用的物理模型。</summary>
    /// <remarks><c>Func</c> 是委托（抽象类型），造不出"空路由器"——写 <c>null!</c> 只为顶住 CS8618，
    /// 不代表契约允许 null（D-274 情形①）。</remarks>
    public Func<ModelRouteRequest, CancellationToken, Task<ModelRoute>> Route { get; init; } = null!;
}

/// <summary>预热状态（19 A.4e2）：三态 + 上次决策 + 扩展是否改过档。</summary>
public sealed record CacheWarmingStatus(
    CacheWarmingState State,                        // Inactive / Scheduled / Refreshing
    string? Reason,                                 // 为什么没在预热
    long? NextWarmAtTicks,
    CacheWarmingDecision? Decision,                 // 上一次决策（含期望收益）
    bool ExtensionOverride);                        // 扩展改过 action（照搬 pi 的 extensionOverride）

/// <summary>一次"续不续"的完整分析（19 A.4e2）：给 Status 看全量，给扩展只给前四个（23 §6.2.4）。</summary>
public sealed record CacheWarmingDecision(
    CacheWarmingPhase Phase,
    decimal WarmCost,
    decimal MissCost,
    float ContinuationProbability,
    decimal ExpectedSavings,
    bool EconomicsAvailable,                        // 价格或 prompt 大小未知时为 false
    CacheWarmingAction Action);

/// <summary>预热决策钩子的 payload（<c>23</c> §6.2.4；<c>IExtensionHost.OnCacheWarmingDecision</c> 的参数）。</summary>
/// <remarks>
/// <para><b>只有四个字段</b>（<c>23</c> §6.2.4 的代码块，逐字）：其余信息（模型、上下文大小、是否 idle）扩展从
/// <c>AgentStatus</c> 与 <c>IModelCatalog</c> 自己拿——<b>不塞进 payload，避免它变成"什么都给"的胖对象</b>。</para>
/// <para><b>它是决策钩子不是事件</b>（<c>18</c> 的决策点表第 5 项）：要读扩展的返回值，所以不进 <c>AgentSessionEvent</c>。</para>
/// <para><c>Action</c> 是<b>框架的建议</b>：扩展可以双向覆盖（框架说 <c>Stop</c>，扩展可说 <c>Warm</c>）；
/// <c>EconomicsAvailable == false</c> 时强行 warm 可能白花钱（<c>23</c> §6.2.4 的警告）。</para>
/// <para>触发时机：<b>只在预热定时器到点、真准备发那次续命请求之前</b>——不是每轮请求前。</para>
/// </remarks>
public sealed record CacheWarmingDecisionEvent(
    decimal WarmCost,
    decimal MissCost,
    float ContinuationProbability,
    CacheWarmingAction Action);                    // 框架的建议

/// <summary>扩展对一次预热决策的答复（spec §4.7-3 现判；被 <c>OnCacheWarmingDecision</c> 的签名引用）。</summary>
/// <remarks>
/// 形状依据：`23` §6.2.4 的语义表——扩展可以双向覆盖（框架说 <c>Stop</c>，扩展可说 <c>Warm</c>），
/// 且三种 stop 的 reason 要区分（"stopped by extension" 等），所以是 <c>Action</c> + <c>Reason</c> 两个值。
/// 文档未给字段名（全仓零形状），按 spec 的 <c>(CacheWarmingAction, string? Reason)</c> 落地并在此登记。
/// </remarks>
public sealed record CacheWarmingDecisionEventResult(
    CacheWarmingAction Action,
    string? Reason);
