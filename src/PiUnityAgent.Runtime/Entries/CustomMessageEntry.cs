using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Runtime.Entries;

/// <summary>
/// 扩展自定义消息（<c>20</c> §4 第 8 种）。**进上下文**，投影时转成一条 <c>UserMessage</c>。
/// </summary>
public sealed record CustomMessageEntry : SessionEntry
{
    [JsonPropertyName("customType")]
    public required string CustomType { get; init; }

    /// <summary>字符串或 TextContent / ImageContent 数组。</summary>
    [JsonPropertyName("content")]
    public MessageContent? Content { get; init; }

    /// <summary>UI 展示开关（<c>19</c> A.4e）。</summary>
    [JsonPropertyName("display")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Display { get; init; }

    /// <summary><c>false</c> = 进上下文但不进摘要输入（pi 没有这个标记，见 <c>D-139</c>）。</summary>
    [JsonPropertyName("summarizable")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Summarizable { get; init; }
}
