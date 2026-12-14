using System.Text.Json.Serialization;

namespace PiUnityAgent.Ai.Types;

/// <summary>A user message. Content is text or text/image blocks.</summary>
public sealed record UserMessage : Message
{
    // [JsonIgnore] 必须在最派生的 override 上重标：STJ 只看运行时最派生的那个声明，
    // Message.Role 上的特性管不到这里（否则会与判别符 "role" 重复写一遍）。
    [JsonIgnore]
    public override string Role => "user";

    /// <summary>Text or text/image blocks.</summary>
    public required MessageContent Content { get; init; }
}
