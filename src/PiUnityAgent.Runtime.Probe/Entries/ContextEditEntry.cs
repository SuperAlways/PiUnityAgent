using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Runtime.Probe.Entries;

/// <summary>
/// 上下文编辑（<c>20</c> §4 第 9 种）。
/// <para>
/// 它不改原 entry，只改「投影时那条 entry 贡献什么」——<c>replacement == null</c> 表示
/// 投影时把目标整个省略。用途只有一个：**重试时把失败的那次助手尝试摘掉**。
/// </para>
/// </summary>
public sealed record ContextEditEntry : SessionEntry
{
    [JsonPropertyName("targetId")]
    public required string TargetId { get; init; }

    [JsonPropertyName("replacement")]
    public ContextEditReplacement? Replacement { get; init; }
}

/// <summary><c>context_edit</c> 的替换体。<c>null</c> 整体表示「省略目标」。</summary>
public sealed record ContextEditReplacement
{
    /// <summary>替换后的内容。<b>薄切片未定具体形态</b>（pi 是 <c>ContextEditableContent</c>）。</summary>
    [JsonPropertyName("content")]
    public required JsonNode Content { get; init; }
}
