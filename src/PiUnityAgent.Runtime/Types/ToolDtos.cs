using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Agent;
using PiUnityAgent.Core.Tools;

namespace PiUnityAgent.Runtime.Types;

// 工具面的值类型 + 命令的窄视图。
// 出处：24-b §4.3（ToolInfo / ToolInvocation / ToolGuardDecision / ToolReconcile）+ 23 §5.1（ToolReconcile）
// + 24 §8.3.1（ToolGuardDecision）/ §8.3.2（CommandInvocation + ICommandContext）。
// 默认值口径（spec §4.2 / D-274）：禁 required；非空 string = string.Empty；列表 = Array.Empty<T>()。

/// <summary>工具目录的一项（19 B.6.6；D-267② 是 11 个字段）。</summary>
/// <remarks>
/// <para><b>11 个字段，一个不少</b>：<c>Label</c>（UI 显示名）与 <c>PromptSnippet</c> / <c>PromptGuidelines</c>
/// 是 pi 的 <c>ToolDefinition</c> 上有、<c>ToolInfo</c> 上没有而被 <c>19</c> 补回来的三项。</para>
/// <para><b><c>ParameterSchema</c> 是 <c>JsonObject</c> 而不是 <c>JsonNode</c></b>（D-268⑥）：它是 JSON Schema，
/// 跟着 <c>ITool.Parameters</c> 走（D-260）——Schema 必然是对象。</para>
/// <para>砍掉的字段：<c>exposure</c>（hidden 用 Face）/ <c>namespace</c> / <c>annotations</c>（MCP）/
/// <c>reachesTools</c> / <c>outputSchema</c>（codemode）/ <c>renderShell</c>（TUI）/ <c>constrainedSampling</c>。</para>
/// </remarks>
public sealed record ToolInfo(
    string Name,
    string Label,                                   // UI 显示名（19：必填，默认 = Name）
    string Description,                             // 给 LLM
    JsonObject ParameterSchema,                     // JSON Schema（D-268⑥：JsonObject）
    ToolSource Source,                              // Builtin / Extension / Custom
    string? SourceName,
    bool RunsOnMainThread,                          // 域 B 标记（碰不碰 UnityEngine）
    ToolExecutionMode ExecutionMode,                // 默认 Sequential（与 pi 相反，D-118）
    bool IsActive,                                  // 这一轮是否激活
    string? PromptSnippet,
    IReadOnlyList<string>? PromptGuidelines);

/// <summary>一次工具调用的四个事实（24 §8.2.1 的 <c>ToolInvocation</c>，D-192）。</summary>
/// <remarks>
/// <para><b>为什么是参数对象而不是散参数</b>：加字段不破坏签名——<c>InputId</c> 就是这么加进来的。</para>
/// <para><c>InputId</c> 由框架给、稳定不变，是<b>幂等键</b>（重试时不变）；<c>ToolCallId</c> 来自 provider。</para>
/// <para><b><c>Arguments</c> 是 <c>JsonNode?</c></b>（D-268⑤）：运行时数据，可能校验失败、可能 null——
/// 与 <c>Parameters</c> 的 <c>JsonObject</c> 不同，那是 schema（必然是对象）。</para>
/// </remarks>
public sealed record ToolInvocation(
    string ToolCallId,
    string InputId,
    string Name,
    JsonNode? Arguments);                           // 已净化、已校验

/// <summary>护栏的裁决（24 §8.3.1，D-196）：<b>拒绝的理由要回给模型</b>，不是静默拒绝。</summary>
public sealed record ToolGuardDecision
{
    /// <summary>回给模型的话（作为 <c>IsError = true</c> 的 toolResult 的文本）。</summary>
    public string Reason { get; init; } = string.Empty;

    /// <summary>要玩家点确认才放行。</summary>
    public bool RequireUserConfirmation { get; init; }
}

/// <summary>恢复时"查回执"的结论（23 §5.1）：判定 + 证据。</summary>
/// <remarks>
/// 是 <c>readonly record struct</c>：三条取值的小值，<c>ReconcileAsync</c> 的默认实现每调用都返回一个。
/// 默认 <see cref="ReconcileVerdict.Unknown"/> = 框架不替你查世界（沉默的默认必须导向最保守）。
/// </remarks>
public readonly record struct ToolReconcile(ReconcileVerdict Verdict, string? Evidence);

/// <summary>一次命令调用的两个事实（spec §4.7-3 现判；被 <c>CommandDefinition.Handler</c> 的签名引用）。</summary>
/// <remarks>
/// <b>刻意不做强类型参数解析</b>（18 §三之二·补）：<c>Args</c> 原样给，复杂解析 mod 自己写——
/// 强类型参数会把"加个命令"变成"写一个解析器"。
/// </remarks>
public sealed record CommandInvocation(string Name, string Args);

/// <summary>命令 handler 拿到的窄视图（24 §8.3.2 / D-197）：<c>≈ IToolContext + SetActiveTools + SetModel</c>。</summary>
/// <remarks>
/// <para><b>D-197 = <c>IToolContext</c> + <c>SetActiveTools</c> + <c>SetModel</c></b>，不给
/// <c>exec</c>（无 shell）/ <c>navigate</c> / <c>fork</c>（在 Admin 面，命令不该直接调）/ <c>withSession</c>（群聊是 mod 自己协调）。</para>
/// <para><b>与 <c>IToolContext</c> 的关系（已知缺口，P5.0 内待收口）</b>：<c>IToolContext</c> 在
/// <c>Contracts/ITool.cs</c>（Task 7）才落地，本层引用不到它，因此这里把 7 个共用成员重复声明了一遍。
/// <b><c>Documents</c> 刻意缺</b>——它的类型 <c>ISharedDocumentStore</c> 与 <c>IToolContext</c> 同生命周期，
/// 按 P5.0 ledger 的裁决放 <c>Contracts/ITool.cs</c>，本层不能抢先定义（会与那里撞名 CS0101）。
/// Task 7 建好 <c>IToolContext</c> 后，本接口应改为 <c>ICommandContext : IToolContext</c> 并删掉这 7 个重复成员，
/// <c>Documents</c> 随继承进来。</para>
/// <para>不给 <c>RunAsync</c>：命令可能在任何时刻被触发（含 run 进行中），直接开跑就是重入（18 §三之二·补）——
/// 要模型做事就返回一段提示词，由框架在正常时机开跑。</para>
/// </remarks>
public interface ICommandContext
{
    /// <summary>业务键（与 <c>IToolContext.SessionKey</c> 同义）。</summary>
    string SessionKey { get; }

    /// <summary>会话状态快照（不是活引用）。</summary>
    AgentStatus Status { get; }

    /// <summary>最近消息的只读副本（loop 切好的）。</summary>
    IReadOnlyList<Message> RecentMessages { get; }

    /// <summary>存一条扩展私有状态，立刻落盘，不进模型上下文。<b>返回 entry id</b>（与 <c>GetCustomEntries</c> 配对）。</summary>
    string AppendEntry(string customType, object? data = null);

    /// <summary>说一句话：落成 <c>custom_message</c> entry，按开关决定进不进上下文 / 摘要 / 叫不叫醒模型。</summary>
    Task InjectMessageAsync(InjectedMessage msg, CancellationToken ct = default);

    /// <summary>读回自己的抽屉：当前分支 + 只返回 <c>custom</c> 类型 + 必须指定 <c>customType</c>。</summary>
    IReadOnlyList<CustomEntrySnapshot> GetCustomEntries(string customType, int max = 50);

    /// <summary>命令内部调一个工具（走完整管线：过 Guard、发事件、记 usage）。失败不抛，看 <c>IsError</c>。</summary>
    ValueTask<AgentToolCallOutcome> ExecuteToolAsync(string name, JsonNode? args, CancellationToken ct = default);

    /// <summary>改这一轮的工具集（传工具名）；返回实际生效的集合（未注册的名字被忽略并产一条 diagnostic）。</summary>
    IReadOnlyList<string> SetActiveTools(IReadOnlyList<string> names);

    /// <summary>换模型（同步投递，轮次边界生效）；<c>Rejected</c> 时看 <c>RejectReason</c>。</summary>
    ModelChangeOutcome SetModel(ModelRef model);
}
