using System.Text.Json.Serialization;

namespace PiUnityAgent.Runtime.Entries;

// 文件行的联合根（spec §4.1）：[JsonPolymorphic] 只能挂在共同基类上，而 SessionEntry（11 种）与
// SessionHeader 互不相干——于是 12 种"文件行"共享这一个零字段根。
// 零字段是硬约束：它唯一的职责是被下面 12 个 [JsonDerivedType] 挂（Test：FileEntry_has_zero_fields_and_12_derived_types）。
// 只挂根、不在 SessionEntry 上重复挂一遍（spec §4.1 纪律 1；Pi.NET 挂两遍是为了"按 entry 读归档文件"那个入口，我们暂没有）。
// 判别串逐字照 Pi.NET SessionEntries.cs:31-43，落盘格式一旦发布就冻结——改一个字母就是换格式。

/// <summary>会话文件里一行能装的全部东西：<see cref="SessionHeader"/>（第 1 行）+ 11 种 entry。</summary>
/// <remarks>
/// <para><b>两层多态</b>：根 <c>FileEntry</c> → 中间抽象 <see cref="SessionEntry"/>（11 种）+ <see cref="SessionHeader"/>。
/// 中间那层不进 <c>[JsonDerivedType]</c> 列表——STJ 按运行时类型匹配到最近的已注册派生类型，11 种各自命中。</para>
/// <para><b>零字段</b>：加任何属性都会让"<c>FileEntry</c> 零字段"那条反射断言变红，也会把 header 与 entry 的差异塞进根里。</para>
/// </remarks>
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
    /// <summary>给 <see cref="SessionEntry"/> / <see cref="SessionHeader"/> 的继承用；外部造不出"一条空文件行"。</summary>
    protected FileEntry() { }
}
