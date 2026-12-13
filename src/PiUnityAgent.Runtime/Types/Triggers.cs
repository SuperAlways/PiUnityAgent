using System;
using System.Collections.Generic;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Runtime.Types;

/// <summary>一次 run 的「起因」（19 A.4a；spec §3.7 逐字）。</summary>
/// <remarks>
/// <para><b>为什么是接口不是 record</b>：<see cref="TriggerKind"/> 决定 UI 怎么显示（玩家说的话 vs 系统提示 vs 重试），
/// 但"转成什么消息"各家可能不同（系统触发可能一次给多条、角色可能不是 user）——接口给了这个空间，record 会锁死。</para>
/// <para>探针（<c>Runtime.Probe</c>）那版只有 <c>string Text</c>，且 <c>SystemTrigger</c> 同名不同形——不要照抄（31 §六 / D-252）。</para>
/// </remarks>
public interface IAgentTrigger
{
    /// <summary>触发源类别。UI 靠它决定气泡样式；<see cref="TriggerKind.Retry"/> 不显示（19 A.4a）。</summary>
    TriggerKind Kind { get; }

    /// <summary>转成要发给模型的消息批次——loop 只需要这一个（19 A.4a）。</summary>
    IReadOnlyList<Message> ToMessages();
}

/// <summary>玩家输入（态 B）：一句话。<c>new UserTrigger("我该练什么")</c>。</summary>
public sealed record UserTrigger(string Text) : IAgentTrigger
{
    /// <inheritdoc />
    public TriggerKind Kind => TriggerKind.User;

    /// <summary>一句话 → 一条 <see cref="UserMessage"/>。</summary>
    /// <remarks>时间戳取调用时刻：本方法在投递前调用一次，没有更早的真实时刻可用。</remarks>
    public IReadOnlyList<Message> ToMessages() => new Message[]
    {
        new UserMessage
        {
            Content = MessageContent.From(Text),
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        },
    };
}

/// <summary>框架 / 游戏事件触发（态 A，如过月、世界事件）：一次可给多条消息，角色不一定是 user。</summary>
public sealed record SystemTrigger(IReadOnlyList<Message> Messages, string Reason) : IAgentTrigger
{
    /// <inheritdoc />
    public TriggerKind Kind => TriggerKind.System;

    /// <summary>原样返回构造时给的消息批次（不拷贝：批次的不可变由调用方保证）。</summary>
    public IReadOnlyList<Message> ToMessages() => Messages;
}

/// <summary><c>InjectMessageAsync</c> 内部构造的触发（<c>InjectedMessage.TriggerTurn = true</c>）；mod 一般不直接 new。</summary>
public sealed record InjectedTrigger(string CustomType) : IAgentTrigger
{
    /// <inheritdoc />
    public TriggerKind Kind => TriggerKind.Injected;

    /// <summary>空批次：注入的消息已经落盘进会话，这里只表示"开一轮"。</summary>
    public IReadOnlyList<Message> ToMessages() => Array.Empty<Message>();
}
