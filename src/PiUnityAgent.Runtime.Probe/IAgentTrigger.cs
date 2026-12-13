using System;

namespace PiUnityAgent.Runtime.Probe;

/// <summary>
/// 一次运行的输入。**这是我们对 pi 的第一处实质偏离**：
/// pi 的 <c>prompt()</c> 只收文本，而游戏的输入有三种来源（`24` §4.1）。
/// </summary>
public interface IAgentTrigger
{
    /// <summary>本次要送进模型的主文本。</summary>
    string Text { get; }
}

/// <summary>玩家在 UI 里说的一句话（态 B）。</summary>
public sealed record UserInputTrigger(string Text) : IAgentTrigger;

/// <summary>游戏阶段触发（态 A，如过月）——薄切片只把 <c>Label</c> 拼进文本。</summary>
public sealed record SystemTrigger(string Text, string Label) : IAgentTrigger;

/// <summary>一次运行的结果（`24` 的 <c>RunResult</c> 最小形状）。</summary>
public sealed record RunResult
{
    public required string FinalText { get; init; }
    public string? Error { get; init; }
    public bool Succeeded => Error is null;

    public static RunResult Failure(string error) => new() { FinalText = string.Empty, Error = error };
}
