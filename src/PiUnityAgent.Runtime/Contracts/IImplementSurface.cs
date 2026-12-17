using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Contracts;

// 其余实现面接口（spec §2.1 的 IImplementSurface.cs）：mod 实现、框架调用。
// 出处：IToolGuard = 24 §8.3.1（D-196）；IContextSection + IContextSectionContext = 24 §8.2.2（D-193）；
// ICompactionStrategy = 24 §8.2.3（D-194 / D-234）；IPromptTemplate = 24 §8.2.4（D-195）；
// IExactToolRepeatPolicy = 36 §3.3（R16）；IArtifactStore + ArtifactMeta = 36 §6.1（R18a）。
// 成员数：IToolGuard 1 / IContextSection 4 / IContextSectionContext 3 / ICompactionStrategy 2 /
// IPromptTemplate 5 / IExactToolRepeatPolicy 3 / IArtifactStore 3。
// 两个 record（CommandDefinition 是注册面的参数、ArtifactMeta 是 IArtifactStore 的返回）也放本文件——
// spec §2.1 的文件树把 CommandDefinition 归在这里，ArtifactMeta 与它的接口同出一节（36 §6.1），放一起便于对账。

/// <summary>工具护栏（24 §8.3.1，<b>1 个成员</b>，D-196）：<b>只做授权</b>，不做别的。</summary>
/// <remarks>
/// <para><b>拒绝的理由要回给模型</b>（作为 <c>IsError = true</c> 的 toolResult），不是静默拒绝——模型能看到并换个方式做。</para>
/// <para>不属于它的事：工作区内的参数校验归工具自己；"谁调了什么"归 <c>toolResult</c>。
/// <c>start_combat</c> 要玩家点确认、防循环的频率限制才归它。</para>
/// </remarks>
public interface IToolGuard
{
    /// <summary>裁决一次调用：<c>null</c> = 放行；非 <c>null</c> = 拒绝（理由回给模型）。</summary>
    ValueTask<ToolGuardDecision?> CheckAsync(
        ToolInvocation invocation,
        IToolContext ctx,
        CancellationToken ct);
}

/// <summary>上下文分段（24 §8.2.2，<b>4 个成员</b>）：往 system prompt 里<b>加一段</b>，不改别人的。</summary>
/// <remarks>
/// <para><b>三条硬约束（D-193）</b>：① <see cref="Build"/> 同步、不能调 LLM；② 不能碰 Unity API（跑在后台线程）；
/// ③ <b>只加不改</b>——改别人的会破坏前缀缓存、顺序不确定、无法审计。</para>
/// <para>代价（已知并接受）：不能做向量检索召回（embedding 要调 API）。关键词打分够用——江湖有灵就是关键词。</para>
/// </remarks>
public interface IContextSection
{
    /// <summary>段名（诊断与去重用）。</summary>
    string Name { get; }

    /// <summary>排位：稳定段小、现场段大。</summary>
    int Order { get; }

    /// <summary>关掉时框架整段跳过（不是建一个空段）。</summary>
    bool IsEnabled { get; }

    /// <summary>产出一段文本。同步——装配在后台线程，异步会打乱分段顺序。</summary>
    string Build(IContextSectionContext ctx);
}

/// <summary>分段组装时能看到的三个值（24 §8.2.2，<b>3 个成员</b>）。</summary>
/// <remarks>全是快照 / 只读副本：分段不能顺着引用去改会话状态。</remarks>
public interface IContextSectionContext
{
    /// <summary>会话状态快照（不是活引用）。</summary>
    AgentStatus Status { get; }

    /// <summary>只读副本（<c>AgentMessage</c> 是文档别名，代码里是 <see cref="Message"/>）。</summary>
    IReadOnlyList<Message> RecentMessages { get; }

    /// <summary>上次压缩的摘要；<c>null</c> = 还没压过。</summary>
    string? CurrentSummary { get; }
}

/// <summary>压缩策略（24 §8.2.3，<b>2 个成员</b>，D-194 / D-234）。</summary>
/// <remarks>
/// <para><b><see cref="Plan"/> 是纯函数</b>：可单测、不调模型、<see cref="SummarizeAsync"/> 可 mock。</para>
/// <para><b>声明「保留点」不声明「删除集」</b>：删除集可能算错（漏删 / 多删），保留点是单点。</para>
/// </remarks>
public interface ICompactionStrategy
{
    /// <summary>切点计算（纯函数）：给定窗口与预算，产出"压哪些、从哪保留"。</summary>
    CompactionPlan Plan(CompactionInput input);

    /// <summary>真压：把 <see cref="CompactionPlan.EntriesToCompact"/> 的完整内容交给模型，产出摘要。</summary>
    Task<CompactionOutput> SummarizeAsync(CompactionPlan plan, CancellationToken ct);
}

/// <summary>提示词模板（24 §8.2.4，<b>5 个成员</b>，D-195）：<b>展开文本</b>成一条 user message，无副作用。</summary>
/// <remarks>
/// <para>与 <see cref="CommandDefinition"/> 的分工：模板展开文本、命令执行代码。</para>
/// <para><b>用 <c>SourceId</c> 不用 pi 的 <c>filePath</c></b>：我们的资源是多 root（<c>29</c> §七），
/// 绝对路径会泄露机器信息且跨机器不稳定。</para>
/// </remarks>
public interface IPromptTemplate
{
    /// <summary>模板名（斜杠调用 / 目录列表里的名字）。</summary>
    string Name { get; }

    /// <summary>给模型 / UI 看的一句话说明。</summary>
    string Description { get; }

    /// <summary>参数提示（如 <c>&lt;file&gt;</c>）；<c>null</c> = 这个模板不接参数。</summary>
    string? ArgumentHint { get; }

    /// <summary>模板正文，含 <c>{args}</c> 占位符。</summary>
    string Content { get; }

    /// <summary>来源标识（如 <c>"skills/review.md"</c>；D-195，不是绝对路径）。</summary>
    string SourceId { get; }
}

/// <summary>精确重复工具调用的策略（36 §3.3，R16，<b>3 个成员</b>）：<b>mod 声明阈值，框架执行</b>。</summary>
/// <remarks>
/// <para><b>三个成员，不多给</b>。特别是<b>不给 <c>AdvisoryText</c></b>——文案是框架的（<c>29</c> §九「不为想象建抽象层」）。</para>
/// <para>框架默认值（mod 不注册时）：劝 3 / 终止 5 / 豁免 <c>{ "read", "ls", "grep" }</c>。
/// <b>至多一个</b>：注册两个抛 <c>InvalidOperationException</c>（它只有一个消费者）。</para>
/// </remarks>
public interface IExactToolRepeatPolicy
{
    /// <summary>连续几次开始劝（框架默认 3）。</summary>
    int AdvisoryThreshold { get; }

    /// <summary>连续几次终止（框架默认 5；偏保守——宁可晚停，不要早停）。</summary>
    int TerminationThreshold { get; }

    /// <summary>豁免名单（内置只读工具"再确认一下"是正常行为，不该被劝）。</summary>
    IReadOnlyCollection<string> ExemptToolNames { get; }
}

/// <summary>工具结果的 artifact 仓库（36 §6.1，R18a，<b>3 个成员</b>）：<b>框架内置实现，不开放注册</b>。</summary>
/// <remarks>
/// <para><b>四条硬规则</b>：① 内容哈希做 ID（同内容存两次不重复；元数据以第一次为准）；② 只存文本
/// （<c>ImageContent</c> 已是 base64 且有 5MB 上限）；③ 有界流式读（读大文件不影响别的）；④ 线程安全
/// （<c>AfterToolCall</c> 在并发 thunk 里跑）。</para>
/// <para>它不在 9 个实现面接口里——是框架闸门的配套，mod 不需要替换（<c>29</c> §九）。</para>
/// </remarks>
public interface IArtifactStore
{
    /// <summary>存：返回稳定 ID（= 内容 SHA-256 前 16 位 hex）。</summary>
    string Store(IReadOnlyList<ContentBlock> content, string toolName);

    /// <summary>读：有界 + 流式（不整文件读进内存）。</summary>
    IAsyncEnumerable<string> ReadAsync(string artifactId, int offset, int limit, CancellationToken ct);

    /// <summary>元数据；<c>null</c> = 没存过这个 id。</summary>
    ArtifactMeta? TryGetMeta(string artifactId);
}

/// <summary>一条 artifact 的元数据（36 §6.1，<b>5 个字段</b>）。</summary>
/// <remarks>元数据<b>以第一次为准</b>——同一内容第二次 <see cref="Store"/> 时不覆盖 <see cref="ToolName"/>。</remarks>
public sealed record ArtifactMeta(
    string ArtifactId,
    long Bytes,
    long CreatedAtUtcTicks,
    long LastReadAtUtcTicks,
    string ToolName);

/// <summary>一个可注册的斜杠命令（24 §8.3.2，<b>4 个字段</b>）：<b>处理型</b>——执行代码，可能有副作用。</summary>
/// <remarks>
/// <para>Unity 里没有命令行，但聊天框里有文本指令（<c>/help</c> / <c>/status</c> / <c>/reset</c>）。</para>
/// <para><b>刻意不做强类型参数解析</b>（<c>18</c> §三之二·补）：<see cref="CommandInvocation.Args"/> 原样给，
/// 复杂解析 mod 自己写——强类型参数会把"加个命令"变成"写一个解析器"。</para>
/// </remarks>
public sealed record CommandDefinition
{
    /// <summary>命令名（不带斜杠）。</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>给玩家 / UI 看的一句话说明；<c>null</c> = 没有。</summary>
    public string? Description { get; init; }

    /// <summary>参数提示；<c>null</c> = 不接参数。</summary>
    public string? ArgumentHint { get; init; }

    /// <summary>处理函数。<c>null!</c> 只为顶住 CS8618——<c>Func</c> 是抽象类型，造不出"空 handler"（D-274 情形①）。</summary>
    public Func<CommandInvocation, ICommandContext, CancellationToken, Task> Handler { get; init; } = null!;
}
