using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Runtime.Probe.Entries;

/// <summary>
/// 会话改名（<c>20</c> §4 第 11 种）。<c>SetSessionName</c> 追加一条。
/// <para>
/// <b>曾被砍过又恢复</b>（<c>ANTI-PATTERNS</c> A-8）：mod 会在剧情推进时改名，
/// 「玩家不给会话命名」推不出「场景不存在」。
/// </para>
/// </summary>
public sealed record SessionInfoEntry : SessionEntry
{
    [JsonPropertyName("name")]
    public string? Name { get; init; }
}
