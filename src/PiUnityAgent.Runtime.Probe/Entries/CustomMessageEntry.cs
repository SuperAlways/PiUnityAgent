using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Runtime.Probe.Entries;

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

    /// <summary>扩展私有数据（不进模型上下文）。对应 pi <c>details?</c>。</summary>
    [JsonPropertyName("details")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonNode? Details { get; init; }

    /// <summary>UI 展示开关（<c>19</c> A.4e）。</summary>
    [JsonPropertyName("display")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Display { get; init; }

    /// <summary>
    /// <c>false</c> = 进上下文但不进摘要输入。
    /// <para>
    /// <b>这是 pi 没有的字段，也是 11 种 entry 里唯一新增的字段</b>（<c>D-139</c>）：
    /// pi 没有"状态快照"这个概念，所以不需要这个标记。
    /// </para>
    /// </summary>
    [JsonPropertyName("summarizable")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Summarizable { get; init; }
}
