using System.Text.Json.Serialization;

namespace PiUnityAgent.Runtime.Entries;

/// <summary>11 种 entry 的抽象基类：三个公共字段（20 §2；spec §3.3。名字统一为 <c>SessionEntry</c>，D-240）。</summary>
/// <remarks>
/// <para><b>与 pi / Pi.NET 的三处有意差异</b>：<c>Id</c> 非空（8 位 hex，session 内唯一）、
/// <c>ParentId</c> 为 <c>null</c> 表示根、<c>TimestampUtcTicks</c> 是 <c>long</c> 而不是 ISO 字符串（20 §2.3）。</para>
/// <para><b>写法偏离（spec §4.2）</b>：20 §2 的 <c>required</c> 是"必填"的文档记号，代码用 <c>init</c> + 默认值——
/// <c>required</c> 是 C# 11，mod 在 Unity 内置编译器（C# 9）里编不过。</para>
/// <para><b>JSON 特性分两处</b>：判别字段 <c>type</c> 与 12 个 <c>[JsonDerivedType]</c> 挂在根
/// <see cref="FileEntry"/> 上（spec §4.1 纪律 1：只挂根，不重复挂）；本层只有一个 <c>[JsonPropertyName]</c>——
/// <see cref="TimestampUtcTicks"/> 的线名是 <c>timestamp</c>，camelCase 策略覆盖不到。</para>
/// </remarks>
public abstract record SessionEntry : FileEntry
{
    /// <summary>8 位 hex，session 内唯一（20 §2.1：随机 + 碰撞重试，不加 <c>seq</c>——顺序由文件给）。</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>父条目 id；<c>null</c> = 根（只有第一条），其余一律写「写入那一刻的 leaf」（D-282）。</summary>
    public string? ParentId { get; init; }

    /// <summary>Unix <b>毫秒</b>（<c>20</c> §2.3 的代码是 <c>ToUnixTimeMilliseconds()</c>）。
    /// <b>名字里的 Ticks 是历史遗留</b>——不要用 <c>new DateTime(ticks)</c> / <c>TimeSpan.FromTicks</c>，
    /// 换算只用 <c>DateTimeOffset.FromUnixTimeMilliseconds</c>。</summary>
    /// <remarks>线名是 <c>timestamp</c>（<c>20</c> §1.3 的示例），<b>不是</b> <c>timestampUtcTicks</c>：
    /// camelCase 策略覆盖不到"名字本身就换了"的这一个，所以单独标。</remarks>
    [JsonPropertyName("timestamp")]
    public long TimestampUtcTicks { get; init; }
}

/// <summary>会话文件头：文件第一行，必须自包含（20 §1.2）。</summary>
/// <remarks>
/// <para>不继承 <see cref="SessionEntry"/>——它不是 entry，是那条 <c>{"type":"session",...}</c> 行；
/// 但继承 <see cref="FileEntry"/>——它是文件行，不是 entry。
/// 也刻意不是 11 种之一：反射断言数的是"<see cref="SessionEntry"/> 的非抽象子类 = 11"。</para>
/// <para>header 无效（第一行解析失败或 <c>type != "session"</c>）要抛错，中间行坏才跳过 + diagnostic（20 §1.4）——
/// 这条区别靠本类型与 entry 的分层表达。</para>
/// </remarks>
public sealed record SessionHeader : FileEntry
{
    /// <summary>格式版本，从 1 开始（20 §1.2：我们从 1 带起，省得以后特判"没有版本号的旧格式"）。</summary>
    public int Version { get; init; }

    /// <summary>SessionId（第 3 层），与 <see cref="Key"/> 无关。</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>世界 id（第 1 层；冗余于目录名——Host 换档时按它判断哪些 session 要一起关，20 §1.1）。</summary>
    public string WorldId { get; init; } = string.Empty;

    /// <summary>业务键（第 2 层，原始 key 未 sanitize）；路径可能被手改，文件内的 <see cref="Key"/> 才是权威（20 §1.2）。</summary>
    public string Key { get; init; } = string.Empty;

    /// <summary>创建时刻（UTC ticks）。</summary>
    public long CreatedAtUtcTicks { get; init; }

    /// <summary>fork 来源会话的 <see cref="Id"/>；<c>null</c> = 原创。会话级，不是 entry 的 <c>parentId</c>（20 §1.2）。</summary>
    public string? ParentSessionId { get; init; }
}
