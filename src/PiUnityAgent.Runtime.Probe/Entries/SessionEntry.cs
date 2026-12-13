using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Runtime.Probe.Entries;

/// <summary>
/// 11 种 entry 的中间抽象，持有三个公共字段（<c>20</c> §2）。
/// <para>
/// **与 Pi.NET 的三处有意差异**：
/// </para>
/// <list type="bullet">
/// <item><c>Id</c> / <c>ParentId</c> / <c>TimestampUtcTicks</c> 都是 <c>required</c>
/// （Pi.NET 可空，是为了 v1→v2 迁移；我们不做迁移）</item>
/// <item><c>Timestamp</c> 是 <c>long</c>（Pi.NET / pi 是 ISO <c>string</c>）——<c>20</c> §2.3 的对照表：
/// 13 字节 vs 24 字节、整数比较 vs 字符串比较、时区天然 UTC</item>
/// <item>不带 <c>WithTree</c>（迁移用的重建方法）</item>
/// </list>
/// </summary>
public abstract record SessionEntry : FileEntry
{
    /// <summary>8 位 hex，session 内唯一（<c>20</c> §2.1：随机 + 碰撞重试，不加 <c>seq</c>）。</summary>
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    /// <summary>父条目 id；<c>null</c> = 根（<c>20</c> §2.2）。</summary>
    [JsonPropertyName("parentId")]
    public required string? ParentId { get; init; }

    /// <summary>UTC 毫秒时间戳（<c>20</c> §2.3：long ticks，不用 ISO 字符串）。</summary>
    [JsonPropertyName("timestamp")]
    public required long TimestampUtcTicks { get; init; }
}
