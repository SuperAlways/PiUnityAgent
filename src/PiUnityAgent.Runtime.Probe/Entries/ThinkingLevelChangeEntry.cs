using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Runtime.Probe.Entries;

/// <summary>思考档位变更（<c>20</c> §4 第 2 种）。投影产出 <c>[]</c>，走状态旁路。</summary>
public sealed record ThinkingLevelChangeEntry : SessionEntry
{
    [JsonPropertyName("thinkingLevel")]
    public required string ThinkingLevel { get; init; }
}
