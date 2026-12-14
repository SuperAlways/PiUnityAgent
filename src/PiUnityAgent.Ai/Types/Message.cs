using System.Text.Json.Serialization;

namespace PiUnityAgent.Ai.Types;

/// <summary>
/// Base type for all messages the model can see.
/// </summary>
/// <remarks>
/// <para>
/// <b>2026-12-13 补多态序列化</b>：薄切片（<c>31</c>）暴露的缺口——entry 要存整条
/// <see cref="Message"/>，而此前它没有任何 JSON 特性，反序列化直接抛
/// <c>NotSupportedException</c>。<c>MessageContent</c> 早就有
/// <c>MessageContentJsonConverter</c>，<c>Message</c> 却漏了。
/// </para>
/// <para>
/// 判别符用 <c>role</c>（与 TS 线路形状一致）。<c>Role</c> 是只读抽象属性，
/// 由派生类型各自返回常量；STJ 写出判别符后读回时按它选类型。
/// </para>
/// </remarks>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "role")]
[JsonDerivedType(typeof(SystemMessage), "system")]
[JsonDerivedType(typeof(UserMessage), "user")]
[JsonDerivedType(typeof(AssistantMessage), "assistant")]
[JsonDerivedType(typeof(ToolResultMessage), "toolResult")]
public abstract record Message
{
    /// <summary>Wire role name: system, user, assistant, or toolResult.</summary>
    /// <remarks>判别符由 <c>[JsonPolymorphic]</c> 写成 <c>role</c>，这里<b>不该</b>再序列化一份。
    /// <b>注意 STJ 只看运行时最派生的声明</b>：本特性对抽象成员有效，但四个 override 必须各自重标一次
    /// <c>[JsonIgnore]</c>，否则会多写一个 <c>"Role":"user"</c>（2026-12-14 实测）。</remarks>
    [JsonIgnore]
    public abstract string Role { get; }

    /// <summary>Unix timestamp in milliseconds.</summary>
    public required long Timestamp { get; init; }
}
