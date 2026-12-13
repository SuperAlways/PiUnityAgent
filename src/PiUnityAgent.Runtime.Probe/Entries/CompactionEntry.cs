using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Runtime.Probe.Entries;

/// <summary>
/// 上下文压缩条目（<c>20</c> §4 第 5 种）。
/// <para>
/// **⚠️ <c>20</c> §4 写「六字段」是错的**——核 pi <c>session-manager.ts:91-104</c> 是 **7 个字段**；
/// 且 <c>20</c> §6 投影表把第 7 个写成 <c>SystemBase</c>，pi 原名是 <c>systemMessage</c>。
/// 按「冲突以 pi 为准」（<c>32</c> Q4）修正。
/// </para>
/// </summary>
public sealed record CompactionEntry : SessionEntry
{
    [JsonPropertyName("summary")]
    public required string Summary { get; init; }

    /// <summary>保留区间第一条被保留条目的 id（pi 必填，Pi.NET 因 v1 遗留做成可空）。</summary>
    [JsonPropertyName("firstKeptEntryId")]
    public string? FirstKeptEntryId { get; init; }

    [JsonPropertyName("tokensBefore")]
    public required long TokensBefore { get; init; }

    /// <summary>扩展私有数据（如 ArtifactIndex / 结构化压缩的版本标记）。</summary>
    [JsonPropertyName("details")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonNode? Details { get; init; }

    /// <summary>生成本摘要的 LLM 调用的用量（若有）。</summary>
    [JsonPropertyName("usage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Usage? UsageStats { get; init; }

    /// <summary>true 表示由扩展生成（pi 生成时为 undefined/false）。</summary>
    [JsonPropertyName("fromHook")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? FromHook { get; init; }

    /// <summary>该压缩边界处完整的 prompt 与工具状态。</summary>
    [JsonPropertyName("systemMessage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SystemMessage? SystemMessage { get; init; }
}
