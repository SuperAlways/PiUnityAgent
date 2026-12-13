using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Events;

/// <summary>会话事件的外壳：24 种 <see cref="AgentSessionEventKind"/> 共用同一形状（21 §4.2 / 24-b §4.2 顶部，逐字）。</summary>
/// <remarks>
/// <para><b>四个位置参数固定</b>：<see cref="Kind"/> 分流、<see cref="Seq"/> 保序与丢事件检测、
/// <see cref="SessionKey"/> 是业务键（D-256 已收口，<c>string</c>）、<see cref="Payload"/> 按 Kind 装不可变 record。</para>
/// <para><b>载荷为什么是 <c>object?</c></b>：24-b §4.2 的口径是"按 Kind 对应的不可变 record"——订阅者是同一批回调，
/// 按 Kind 分流取载荷；泛型事件流会逼每个订阅者写自己的分发层。5 种 Kind 复用既有 DTO，见 <c>SessionPayloads.cs</c> 文件头。</para>
/// <para><b>本层零 JSON 特性</b>：多态判别与字段名是 P5.2 的事。</para>
/// </remarks>
public sealed record AgentSessionEvent(
    AgentSessionEventKind Kind,
    long Seq,
    string SessionKey,
    object? Payload);
