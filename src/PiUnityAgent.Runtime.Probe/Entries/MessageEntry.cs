using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Runtime.Probe.Entries;

/// <summary>消息条目（<c>20</c> §4 第 1 种）。</summary>
public sealed record MessageEntry : SessionEntry
{
    /// <summary>整条消息；投影时 <c>role</c> 保留（含 system）。</summary>
    [JsonPropertyName("message")]
    public required Message Message { get; init; }
}
