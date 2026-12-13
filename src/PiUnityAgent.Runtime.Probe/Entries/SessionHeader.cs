using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Runtime.Probe.Entries;

/// <summary>会话文件头（第一行）。薄切片不带 <c>version</c>（不做 v1→v2 迁移）。</summary>
public sealed record SessionHeader : FileEntry
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }
}
