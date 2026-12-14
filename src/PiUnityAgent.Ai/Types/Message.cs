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
    /// <remarks>
    /// <para>判别符名为 <c>role</c>，而本属性在 camelCase 策略下也映射成 <c>role</c>——两者抢同一个元数据名，
    /// STJ 会抛 <c>InvalidOperationException: … contains property 'role' that conflicts with an existing
    /// metadata property name</c>（<b>不是</b>"多写一个字段"）。</para>
    /// <para><c>[JsonIgnore]</c> 必须标在<b>每个 override</b> 上：STJ 看的是运行时最派生的那个成员，
    /// 基类的特性不会继承下来。</para>
    /// <para>这一条是 P5.2 开 camelCase 时才暴露的（P5.0/P5.1 从没序列化过 <see cref="Message"/>）。</para>
    /// </remarks>
    [JsonIgnore]
    public abstract string Role { get; }

    /// <summary>Unix timestamp in milliseconds.</summary>
    public required long Timestamp { get; init; }
}
