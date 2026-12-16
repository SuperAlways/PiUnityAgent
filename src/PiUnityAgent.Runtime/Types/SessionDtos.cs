using System;
using System.Collections.Generic;
using PiUnityAgent.Ai.Types;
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

/// <summary>上下文预览（<c>TODO</c> #39 到期 → P5.6 定形，spec §4.5）：模型此刻看得到什么的一份快照。</summary>
/// <remarks>
/// <para><b>四字段</b>（用户 2026-12-15 拍板）：<see cref="SystemPrompt"/> 是最终 system 文本（四段拼好；有 compaction
/// 快照时取 entry 快照）、<see cref="Messages"/> 是投影后的对话消息（<b>不含 system</b>）、<see cref="Tools"/> 是当前
/// active 工具的目录项（发给模型的那张表）、<see cref="Sections"/> 与 <c>GetContextUsageAsync</c> 同口径的三分类估算。</para>
/// <para><b>请求 messages 的等式</b>（spec §7.16-6）：<c>[SystemMessage(SystemPrompt), ..Messages]</c> 才是发给模型的
/// 请求 messages——system 只出现在 <see cref="SystemPrompt"/>，<see cref="Messages"/> 里没有它（工具集变化时 Core 会另插
/// 一条 <c>SystemMessage{ToolsAdded/Removed}</c> 的工具声明，它不属于 preview，§7.17-1）。</para>
/// <para><b>快照、不是实时</b>：给 UI「看看模型现在看到什么」用；与发给 provider 的那一份不合并。</para>
/// </remarks>
public sealed record ContextPreview(
    string SystemPrompt,
    IReadOnlyList<Message> Messages,
    IReadOnlyList<ToolInfo> Tools,
    IReadOnlyList<SectionUsage> Sections);

/// <summary>本地排障报告（8 字段，P5.8 定形，<c>TODO</c> #36 关；spec §4.9.1 / §4.11）。</summary>
/// <remarks>
/// <para><b>只含哈希 / 计数 / 模型名，不含原文与凭据</b>（36 §4.5）：字段顺序即位置参数顺序（spec §4.9.1）——
/// <c>Environment</c> / <c>ConfigSummary</c> / <c>Crashes</c> / <c>ResourceDiagnostics</c> /
/// <c>PendingWriteCount</c> / <c>UnresolvedQuarantineCount</c> / <c>RecentContextSnapshots</c> / <c>LogTail</c>。</para>
/// <para>拼装与脱敏归 <c>DiagnosticsBuilder</c>（P5.8）；<see cref="LogTail"/> 本期恒空数组（无 trace 管线）。</para>
/// </remarks>
public sealed record Diagnostics(
    string Environment,
    string ConfigSummary,
    IReadOnlyList<CrashRecord> Crashes,
    IReadOnlyList<ResourceDiagnostic> ResourceDiagnostics,
    int PendingWriteCount,
    int UnresolvedQuarantineCount,
    IReadOnlyList<ModelContextSnapshot> RecentContextSnapshots,
    IReadOnlyList<string> LogTail);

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
