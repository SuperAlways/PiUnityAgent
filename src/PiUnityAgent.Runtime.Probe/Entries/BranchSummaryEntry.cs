using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Runtime.Probe.Entries;

/// <summary>分支摘要（<c>20</c> §4 第 6 种）。投影产出 1 条分支摘要，带 <c>FromId</c>。</summary>
public sealed record BranchSummaryEntry : SessionEntry
{
    [JsonPropertyName("fromId")]
    public required string FromId { get; init; }

    [JsonPropertyName("summary")]
    public required string Summary { get; init; }

    /// <summary>扩展私有数据（不发往 LLM）。</summary>
    [JsonPropertyName("details")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonNode? Details { get; init; }

    [JsonPropertyName("usage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Usage? UsageStats { get; init; }

    [JsonPropertyName("fromHook")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? FromHook { get; init; }
}
