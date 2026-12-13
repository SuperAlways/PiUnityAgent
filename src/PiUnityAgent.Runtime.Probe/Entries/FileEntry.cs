using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Runtime.Probe.Entries;

/// <summary>
/// 会话文件条目的根。**两层多态的根层**（照 Pi.NET <c>SessionEntries.cs</c> 的 C# 写法）：
/// <c>FileEntry</c>（根，含 header）→ <c>SessionEntry</c>（中间抽象，11 种）。
/// <para>
/// 判别字段是 <c>type</c>，由 <see cref="JsonPolymorphicAttribute"/> 声明——对应 <c>20</c> §2 的
/// 「<c>Type</c>：序列化时的判别字段」。
/// </para>
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(SessionHeader), "session")]
[JsonDerivedType(typeof(MessageEntry), "message")]
[JsonDerivedType(typeof(ThinkingLevelChangeEntry), "thinking_level_change")]
[JsonDerivedType(typeof(ModelChangeEntry), "model_change")]
[JsonDerivedType(typeof(UsageEntry), "usage")]
[JsonDerivedType(typeof(CompactionEntry), "compaction")]
[JsonDerivedType(typeof(BranchSummaryEntry), "branch_summary")]
[JsonDerivedType(typeof(CustomEntry), "custom")]
[JsonDerivedType(typeof(CustomMessageEntry), "custom_message")]
[JsonDerivedType(typeof(ContextEditEntry), "context_edit")]
[JsonDerivedType(typeof(LabelEntry), "label")]
[JsonDerivedType(typeof(SessionInfoEntry), "session_info")]
public abstract record FileEntry
{
    protected FileEntry() { }
}
