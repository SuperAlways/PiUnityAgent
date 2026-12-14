using System;
using System.Collections.Generic;
using PiUnityAgent.Runtime.Entries;

namespace PiUnityAgent.Runtime.Types;

// 会话读面的值类型：翻页 / 分叉点 / 上下文用量 / 统计 / 健康 / 崩溃。
// 出处：24-b §3.4 下方 + §4.3 表（逐字抄 19 B.6.3 / B.6.10 / L1490-1522）。
// 默认值口径（spec §4.2 / D-274）：禁 required；非空 string = string.Empty；列表 = Array.Empty<T>()；
// 抽象类型或"空值是无效值"才用 null!，且每处带注释。本文件零 JSON 特性（P5.2）。

/// <summary>历史翻页的查询：游标 + 方向 + 过滤器（19 L1511；D-268②）。</summary>
/// <remarks>
/// <para><b>mod 构造它</b>，所以是位置参数 + 默认值（spec §4.2）。</para>
/// <para><b>写法挤压（D-271）</b>：24-b / 19 写的是 <c>IReadOnlySet&lt;MessageRole&gt;?</c>，
/// 而 <c>IReadOnlySet&lt;T&gt;</c> 是 .NET 5 才有的类型，<c>netstandard2.1</c> 里不存在（实测 CS0234）——
/// 本层降为 <c>IReadOnlyCollection&lt;T&gt;?</c>：语义不变（只读集合），丢的只是 <c>Contains</c> 方法
/// （候选值 ≤ 11 个，调用方 LINQ 判就行）。类型名一改，调用方传 <c>HashSet&lt;T&gt;</c> 仍然成立。</para>
/// </remarks>
public sealed record HistoryQuery(
    string? Cursor = null,                                   // 当前分支上的 entryId；分支外的 id 抛 ArgumentException
    int Limit = 50,
    HistoryDirection Direction = HistoryDirection.Backward,
    string? SearchText = null,
    IReadOnlyCollection<MessageRole>? Roles = null,           // 只对 message 生效（D-267③：ChatRole 已合一）
    IReadOnlyCollection<EntryKind>? Kinds = null);            // null = 除 Custom 以外的全部（19 v5.32 收口 / 20 §4.6.7）

/// <summary>一页历史：items 是 entry <b>原料</b>，不是投好的 UI 项（19 L1519）。</summary>
public sealed record HistoryPage(
    IReadOnlyList<SessionEntry> Items,
    string? NextCursor,
    bool HasMore);

/// <summary>一个可回退的分叉点（19 L1499）。</summary>
/// <remarks><c>DiscardedCount</c> 是 mod 自己算不出来的数——"从这里分叉会丢掉几条"，确认弹窗要用。</remarks>
public sealed record ForkPoint(
    string EntryId,
    string Text,
    DateTimeOffset Timestamp,
    int TurnIndex,
    int DiscardedCount);

/// <summary>上下文占用 + 三分类分段明细（19 B.6.3）。</summary>
/// <remarks><c>Tokens</c> 可空：压缩后 / 首次响应前是"不知道"，不是 0（pi 的 <c>getContextUsage()</c> 同款语义）。</remarks>
public sealed record ContextUsage(
    int? Tokens,
    int ContextWindow,
    int? Percent,
    IReadOnlyList<SectionUsage> Sections);

/// <summary>分段明细的一行（19 B.6.3）：<c>IsEstimated</c> 让 UI 能显示 <c>~</c>。</summary>
public sealed record SectionUsage(string Name, int Tokens, bool IsEstimated);

/// <summary>token 四类 + 合计（19 B.6.3）。与 <c>Ai.Types.Usage</c> 分开：这是统计面板的窄值。</summary>
public sealed record TokenUsage(int Input, int Output, int CacheRead, int CacheWrite, int Total);

/// <summary>会话统计：只算<b>当前分支</b>（19 B.6.3；pi 遍历全部 entries 会把放弃的分支也算进去）。</summary>
public sealed record SessionStats(
    string SessionId,
    int UserMessages,
    int AssistantMessages,
    int ToolCalls,
    int ToolResults,
    int TotalMessages,
    TokenUsage Tokens,
    decimal Cost,
    DateTimeOffset? LastActiveAt);

/// <summary>上下文预览。字段待 <c>TODO</c> #39（等 29 的四段结构定完）。</summary>
/// <remarks>
/// <para><b>有意为空 record（spec §3.5）</b>：只有 <c>BuildContextPreviewAsync</c> 一个消费者，
/// <c>24-b</c> §五 已判"挂账"——编字段等于绕过那次判断。</para>
/// <para>空 record 让签名成立，同时把"形状未定"留在文档层（<c>TODO</c> #39）。</para>
/// </remarks>
public sealed record ContextPreview;

/// <summary>本地排障报告。字段待 <c>TODO</c> #36（36 §4.5 只给了约束，不是字段）。</summary>
/// <remarks>
/// <para><b>有意为空 record（spec §3.5）</b>：36 §4.5 给的是"最多 5 条、只含哈希 + 计数 + 模型名、不含原文"的
/// <b>约束</b>，不是字段清单。</para>
/// <para>与 <see cref="ContextPreview"/> 同一处理：签名成立，形状留待 <c>TODO</c> #36。</para>
/// </remarks>
public sealed record Diagnostics;

/// <summary>一条崩溃记录（19 B.6.10）：进程重启后内存全丢，只有盘上留得下。</summary>
public sealed record CrashRecord
{
    /// <summary>崩溃 id。</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>发生时刻（UTC ticks）。</summary>
    public long TimestampUtcTicks { get; init; }

    /// <summary>三类之一（<c>UncaughtException</c> / <c>FatalError</c> / <c>ThreadDeath</c>）。</summary>
    public CrashKind Kind { get; init; }

    /// <summary>错误原文。</summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>调用栈；null = 拿不到。</summary>
    public string? Stack { get; init; }

    /// <summary>当时的业务键（pi 这里是 cwd）；null = 不属于任何会话。</summary>
    public string? SessionKey { get; init; }

    /// <summary>是否已通过 <c>CrashDetected</c> 事件通知过（"只通知一次"由框架维护）。</summary>
    public bool Notified { get; init; }
}

/// <summary>健康判定报告（19 B.6.10）：判定由框架做，消费者只读结论。</summary>
/// <remarks>原始值（<c>LastHeartbeatTicks</c> / <c>ConsecutiveFailures</c>）已经在 <see cref="AgentStatus"/> 里，这里补的是判定。</remarks>
public sealed record HealthReport
{
    /// <summary>四档判定（<c>Healthy</c> / <c>Degraded</c> / <c>Stuck</c> / <c>Faulted</c>）。</summary>
    public HealthVerdict Verdict { get; init; }

    /// <summary>六种问题之一；<c>None</c> = 没问题。</summary>
    public HealthIssue Issue { get; init; }

    /// <summary>距离上一次心跳多少毫秒（原始事实，供 UI 显示）。</summary>
    public int SinceLastHeartbeatMs { get; init; }

    /// <summary>给玩家看的一句话；null = 无补充说明。</summary>
    public string? Detail { get; init; }
}
