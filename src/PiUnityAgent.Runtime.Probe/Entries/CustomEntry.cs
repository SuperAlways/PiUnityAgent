using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Runtime.Probe.Entries;

/// <summary>
/// 扩展自定义条目（<c>20</c> §4 第 7 种）。**不进上下文**——<c>AppendEntry</c> 的落点。
/// <para>
/// <c>20</c> §4.6 的预写日志就落在这里：<c>customType</c> = <c>"tool_pending"</c> / <c>"tool_dispatched"</c>。
/// </para>
/// </summary>
public sealed record CustomEntry : SessionEntry
{
    /// <summary>全局命名空间，约定 <c>&lt;modId&gt;.&lt;用途&gt;</c>（<c>D-139</c>）。</summary>
    [JsonPropertyName("customType")]
    public required string CustomType { get; init; }

    [JsonPropertyName("data")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonNode? Data { get; init; }
}
