using System;
using System.Text.Json.Serialization;

namespace PiUnityAgent.Runtime;

/// <summary>
/// 一条会话事实。薄切片只做两种：<c>session</c>（头）与 <c>message</c>（对话）。
/// 对应 `20` §4 的 11 种 entry——这里只实现最小子集。
/// </summary>
public sealed record SessionEntry
{
    /// <summary>稳定 id（薄切片用 "e_" + Guid）。</summary>
    public required string Id { get; init; }

    /// <summary>"session" | "message"。</summary>
    public required string Kind { get; init; }

    public long Timestamp { get; init; }

    /// <summary>message 专属："user" | "assistant"。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Role { get; init; }

    /// <summary>message 专属：纯文本（薄切片不存 blocks）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; init; }

    public static SessionEntry Message(string role, string text, long? ts = null) => new()
    {
        Id = "e_" + Guid.NewGuid().ToString("N").Substring(0, 12),
        Kind = "message",
        Timestamp = ts ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        Role = role,
        Text = text,
    };

    public static SessionEntry Header() => new()
    {
        Id = "e_" + Guid.NewGuid().ToString("N").Substring(0, 12),
        Kind = "session",
        Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
    };
}
