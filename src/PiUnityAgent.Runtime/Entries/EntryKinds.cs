using System.Text.Json.Nodes;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Runtime.Entries;

// 11 种 entry，字段逐个抄 24-b §4.1 的表（两处按裁决修正：CompactionEntry.FirstKeptEntryId 非空、TokensBefore 是 long —— D-237；
// SessionInfoEntry 不加"不参与树"的标记 —— D-268⑦；它照常写 parentId —— D-282）。
// 不写探针的 FileEntry："根 → 中间抽象"那层是 P5.2 序列化的脚手架，这里只有基类 + 11 种。
// 本文件零 JSON 特性——判别符（[JsonDerivedType]）在 FileEntry 上，TimestampUtcTicks 的线名（[JsonPropertyName]）在 SessionEntry 上。
// 默认值口径（spec §4.2 / Review Focus #5）：非空 string 给 = string.Empty——唯一例外是
// CompactionEntry.FirstKeptEntryId（必填、不给空串默认，见该属性）；
// 抽象类型的必填负载（Message / JsonNode）用 null! 顶住 CS8618——造不出一个"空消息"，也不该造；
// 具体类型（Usage）给 new()，与 AgentStatus.QueuePolicy 的写法一致。

/// <summary>第 1 种 · <c>Message</c>：消息条目。投影产出 1 条，原样（role 保留，含 system；20 §6.4）。</summary>
public sealed record MessageEntry : SessionEntry
{
    /// <summary>整条消息。</summary>
    /// <remarks>必填、无默认值：<see cref="Message"/> 是抽象类型，造不出"空消息"——
    /// 写 <c>null!</c> 是为了让编译器闭嘴，不代表契约允许 null。</remarks>
    public Message Message { get; init; } = null!;
}

/// <summary>第 2 种 · <c>CustomMessage</c>：扩展注入的消息。进上下文——投影时转成一条 <c>UserMessage</c>（20 §6.7）。</summary>
public sealed record CustomMessageEntry : SessionEntry
{
    /// <summary>全局命名空间，约定 <c>&lt;modId&gt;.&lt;用途&gt;</c>（D-139）。</summary>
    public string CustomType { get; init; } = string.Empty;

    /// <summary>字符串或 TextContent / ImageContent 数组。</summary>
    public MessageContent? Content { get; init; }

    /// <summary>扩展私有数据；留在 entry 上给 UI 投影读，不进模型上下文（20 §6.7）。</summary>
    public JsonNode? Details { get; init; }

    /// <summary>UI 展示开关（19 A.4e）。</summary>
    public bool? Display { get; init; }

    /// <summary><c>false</c> = 进上下文但不进摘要输入（20 §6.9：它不参与投影，只影响压缩时喂什么）。</summary>
    /// <remarks><b>11 种 entry 里唯一新增的字段</b>（D-139）：pi 没有"状态快照"这个概念。</remarks>
    public bool? Summarizable { get; init; }

    /// <summary><c>true</c> = 投影跳过（只落盘，不进模型上下文）；<c>null</c> / <c>false</c> 正常投影（P5.8，spec §4.11 / 20 §2 / 19 A.4e）。</summary>
    /// <remarks>与 <see cref="Summarizable"/> 是两个维度：<c>Display</c> 管 UI 画不画、<see cref="Summarizable"/> 管压缩输入、本字段管模型上下文。</remarks>
    public bool? ExcludeFromContext { get; init; }
}

/// <summary>第 3 种 · <c>BranchSummary</c>：分支摘要。导航时产出 1 条，带 <c>FromId</c>，让模型知道"你换了分支"（20 §6.4）。</summary>
public sealed record BranchSummaryEntry : SessionEntry
{
    /// <summary>从哪条 entry 分开的（分支点）。</summary>
    public string FromId { get; init; } = string.Empty;

    /// <summary>分支摘要正文。</summary>
    public string Summary { get; init; } = string.Empty;

    /// <summary>扩展私有数据（不发往 LLM）。</summary>
    public JsonNode? Details { get; init; }

    /// <summary>生成本摘要的 LLM 调用的用量（若有）。属性名避让类型名 <see cref="Ai.Types.Usage"/>。</summary>
    public Usage? UsageStats { get; init; }

    /// <summary><c>true</c> = 由扩展生成（pi 生成时为 undefined / false）。</summary>
    public bool? FromHook { get; init; }
}

/// <summary>第 4 种 · <c>Compaction</c>：上下文压缩。7 个字段（20 §4 写"六字段"是错的）；只有索引 0 的 compaction 贡献消息（20 §6.4 / §6.8）。</summary>
/// <remarks>字段名以源码 / pi 为准（<c>SystemMessage</c> / <c>FromHook</c> / <c>Details</c>），必填性以 20 §6.4 的论证为准（24-b §二 地雷 3 / D-237）。</remarks>
public sealed record CompactionEntry : SessionEntry
{
    /// <summary>压缩摘要正文（投影时作为 <c>compactionSummary</c> 那条消息）。</summary>
    public string Summary { get; init; } = string.Empty;

    /// <summary>切点：保留区间第一条被保留条目的 id（单点，不是删除集）。</summary>
    /// <remarks>
    /// <b>必填、刻意不给 <c>string.Empty</c> 默认</b>（D-237）：没有它，投影不知道该从哪开始算（20 §6.4）——
    /// 空串会静默算出错误的起算点。pi 必填，Pi.NET 做成可空是为了 v1→v2 迁移，而"我们不做迁移"（20 §2）。
    /// 写 <c>null!</c> 是为了让编译器闭嘴（CS8618），不代表契约允许 null——空字符串对切点引用是无效值（D-274）。
    /// </remarks>
    public string FirstKeptEntryId { get; init; } = null!;

    /// <summary>压缩前的 token 数。</summary>
    /// <remarks><b><c>long</c> 而不是 <c>int</c></b>（D-237）：与 <c>AgentStatus</c> 的 ticks 统一，<c>int</c> 会溢出。</remarks>
    public long TokensBefore { get; init; }

    /// <summary>该压缩边界处完整的 prompt 与工具状态（pi 原名 <c>systemMessage</c>；为 null 时投影只出 1 条）。</summary>
    public SystemMessage? SystemMessage { get; init; }

    /// <summary><c>true</c> = 由扩展生成（pi 生成时为 undefined / false；<c>CompactionSource</c> 是自造类型，不采用）。</summary>
    public bool? FromHook { get; init; }

    /// <summary>扩展私有数据（如 ArtifactIndex / 结构化压缩的版本标记；<c>CompactionMeta</c> 是自造类型，不采用）。</summary>
    public JsonNode? Details { get; init; }

    /// <summary>生成本摘要的 LLM 调用的用量（若有）。属性名避让类型名 <see cref="Ai.Types.Usage"/>。</summary>
    public Usage? UsageStats { get; init; }
}

/// <summary>第 5 种 · <c>ThinkingLevelChange</c>：思考档位变更。投影产出 <c>[]</c>，走状态旁路（20 §6.6）。</summary>
public sealed record ThinkingLevelChangeEntry : SessionEntry
{
    /// <summary>变更后的档位。存字符串而不是枚举：落盘格式一旦发布就冻结（20 §2）。</summary>
    public string ThinkingLevel { get; init; } = string.Empty;
}

/// <summary>第 6 种 · <c>ModelChange</c>：模型切换。投影产出 <c>[]</c>，走状态旁路（20 §6.6）；最后一条优先。</summary>
public sealed record ModelChangeEntry : SessionEntry
{
    /// <summary>provider id。</summary>
    public string Provider { get; init; } = string.Empty;

    /// <summary>模型 id。</summary>
    public string ModelId { get; init; } = string.Empty;
}

/// <summary>第 7 种 · <c>Usage</c>：不产生消息的 LLM 调用用量（如缓存预热）。投影产出 <c>[]</c>，<c>GetSessionStatsAsync</c> 读（20 §6.4）。</summary>
public sealed record UsageEntry : SessionEntry
{
    /// <summary>任意用量分类，如 <c>cache_warm</c>。</summary>
    public string Kind { get; init; } = string.Empty;

    /// <summary>provider id。</summary>
    public string Provider { get; init; } = string.Empty;

    /// <summary>模型 id。</summary>
    public string Model { get; init; } = string.Empty;

    /// <summary>这次调用的用量。</summary>
    public Usage Usage { get; init; } = new();

    /// <summary>备注；null = 无。</summary>
    public string? Note { get; init; }
}

/// <summary>第 8 种 · <c>Label</c>：给某个位置起名。投影产出 <c>[]</c>，UI 的树视图靠它显示 / 过滤（20 §6.4）。</summary>
public sealed record LabelEntry : SessionEntry
{
    /// <summary>被起名的 entry id。</summary>
    public string TargetId { get; init; } = string.Empty;

    /// <summary>标签文本；null = 不命名（pi 的 <c>label?</c> 可省）。</summary>
    public string? Label { get; init; }
}

/// <summary>第 9 种 · <c>SessionInfo</c>：会话改名（<c>SetSessionName</c> 追加一条）。投影产出 <c>[]</c>（20 §6.4）。</summary>
/// <remarks>
/// <b>不参与会话树，但 <see cref="SessionEntry.ParentId"/> 照常写当前 leaf</b>（<b>D-282</b>）：
/// 「不参与树」靠在 <c>EntryIndex.Path</c>（leaf→root）与投影里按 <c>EntryKind.SessionInfo</c> 跳过实现，
/// <b>不是</b>把 <c>ParentId</c> 置 null——它是末条时 <c>leafId</c> 会落在它身上、<c>Path</c> 只剩自己，
/// <b>改名后重开游戏历史全丢</b>（D-268⑦ 只判了"可空"，v5.38/`24-b` v1.4 的"恒 null"是转述过强）。
/// <b>不加"不参与树"的标记字段</b>：pi 的 <c>session_info</c> 带 <c>parentId</c> 会让"改名"变成一个树节点，
/// 污染 <c>navigateTree</c>——按 Kind 跳过就够，加字段等于把策略写进落盘格式。
/// </remarks>
public sealed record SessionInfoEntry : SessionEntry
{
    /// <summary>会话名；null = 清空名字。</summary>
    public string? Name { get; init; }
}

/// <summary>第 10 种 · <c>Custom</c>：扩展自定义条目。<b>不进上下文</b>——<c>AppendEntry</c> 的落点，投影产出 <c>[]</c>。</summary>
/// <remarks>20 §4.6 的预写日志就落在这里：<c>CustomType</c> = <c>"tool_pending"</c> / <c>"tool_dispatched"</c>。</remarks>
public sealed record CustomEntry : SessionEntry
{
    /// <summary>全局命名空间，约定 <c>&lt;modId&gt;.&lt;用途&gt;</c>（D-139）。</summary>
    public string CustomType { get; init; } = string.Empty;

    /// <summary>扩展私有数据。</summary>
    public JsonNode? Data { get; init; }
}

/// <summary>第 11 种 · <c>ContextEdit</c>：上下文编辑。自己不出消息，只改"投影时目标那条 entry 贡献什么"（20 §4.2 / §6.5）。</summary>
/// <remarks>唯一用途是重试时把失败的那次助手尝试从上下文里摘掉；原 entry 还在文件里，玩家翻历史还能看到。</remarks>
public sealed record ContextEditEntry : SessionEntry
{
    /// <summary>被编辑的 entry id。后出现的覆盖先出现的（append-only 下"最新一条生效"）。</summary>
    public string TargetId { get; init; } = string.Empty;

    /// <summary>替换体；<c>null</c> = 投影时把目标整个省略（20 §6.5）。</summary>
    public ContextEditReplacement? Replacement { get; init; }
}

/// <summary><c>context_edit</c> 的替换体：只换 content，role 与其余字段都不动（20 §6.5）。</summary>
public sealed record ContextEditReplacement
{
    /// <summary>替换后的内容。</summary>
    /// <remarks>具体形态留待 P5.2（pi 是 <c>ContextEditableContent</c>）；必填，无默认值——
    /// <see cref="JsonNode"/> 是抽象类型，写 <c>null!</c> 只为顶住 CS8618，不代表契约允许 null。</remarks>
    public JsonNode Content { get; init; } = null!;
}
