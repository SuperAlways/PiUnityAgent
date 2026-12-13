using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Runtime.Probe.Entries;

/// <summary>给某个位置起名（<c>20</c> §4 第 10 种）。UI 的树视图靠它显示 / 过滤。</summary>
public sealed record LabelEntry : SessionEntry
{
    [JsonPropertyName("targetId")]
    public required string TargetId { get; init; }

    [JsonPropertyName("label")]
    public string? Label { get; init; }
}
