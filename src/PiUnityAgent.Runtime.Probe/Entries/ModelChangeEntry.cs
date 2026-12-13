using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Runtime.Probe.Entries;

/// <summary>模型切换（<c>20</c> §4 第 3 种）。投影产出 <c>[]</c>，走状态旁路。</summary>
public sealed record ModelChangeEntry : SessionEntry
{
    [JsonPropertyName("provider")]
    public required string Provider { get; init; }

    [JsonPropertyName("modelId")]
    public required string ModelId { get; init; }
}
