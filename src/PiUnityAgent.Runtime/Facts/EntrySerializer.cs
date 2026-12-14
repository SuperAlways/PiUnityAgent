using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Entries;

namespace PiUnityAgent.Runtime.Facts;

// JSONL 的序列化口：一行 = 一条 FileEntry（spec §4.1）。全仓唯一的 JsonSerializerOptions 就在这里。
// 依赖方向（spec §3.3）：Facts/ 碰 Entries/ + Ai.Types + Host 的两个端口（IFileStore / ISessionStore），
// 不碰 Host/AgentSession.cs（否则 store 反依赖会话，装配环）。

/// <summary>文件行的序列化 / 反序列化 / 文本提取（spec §4.1 / §4.5）。</summary>
/// <remarks>
/// <para><b>选项全仓只有这一份</b>：多份选项 = 同一个类型在不同代码路径写出不同形状，而落盘格式一旦发布就冻结。
/// 因此别的层要序列化 entry，只能经这里，不许自己 <c>new JsonSerializerOptions</c>。</para>
/// <para><b>不设 <c>DefaultIgnoreCondition</c></b>（<c>33</c> 发现 4，探针踩过）：<see cref="SessionEntry.ParentId"/>
/// 是"值为 null 但必须出现"的字段——被 <c>WhenWritingNull</c> 省略后，读回时那条缺少属性的行整行判坏。
/// 真正可选的字段若要省略，各自带 <c>[JsonIgnore(Condition = WhenWritingNull)]</c>，与全局开关无关。</para>
/// <para><b>只能按 <see cref="FileEntry"/> 序列化</b>：多态元数据只挂在根上（spec §4.1 纪律 1），
/// 声明成 <see cref="SessionEntry"/> 再写就<b>丢掉 <c>type</c> 判别符</b>——那行读回来是一份没有类型的 JSON。</para>
/// </remarks>
internal static class EntrySerializer
{
    /// <summary>序列化选项：全仓唯一一份（见类型注释）。</summary>
    /// <remarks>
    /// <para><b>camelCase</b>：pi 全线 camelCase，<c>20</c> §1.3 的示例也是（<c>"id"</c> / <c>"parentId"</c> /
    /// <c>"timestamp"</c>）。落盘是人要看、要 grep、要 diff 的文件，不是线协议——键名得是小写驼峰。</para>
    /// <para><b>不转义中文</b>：默认 encoder 把 <c>药老</c> 写成 <c>\u836F\u8001</c>，玩家打开文件看不懂，
    /// 也没法 grep（<c>20</c> §1.3 理由④「人能看、能 grep、能 diff」）。<c>UnsafeRelaxedJsonEscaping</c> 的
    /// "Unsafe" 指"内容嵌进 HTML 不安全"——我们写的是文件、不进 HTML，正是它该用的场景。</para>
    /// <para><b>仍然不设 <c>DefaultIgnoreCondition</c></b>：见类型注释（<c>ParentId</c> 必须是 <c>null</c> 也要出现）。</para>
    /// </remarks>
    internal static readonly JsonSerializerOptions Json = new JsonSerializerOptions
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>写成一行 JSON（不含换行符；行尾的 <c>\n</c> 由写侧负责，它是 commit point）。</summary>
    internal static string Serialize(FileEntry entry) => JsonSerializer.Serialize(entry, Json);

    /// <summary>读一行 JSON。</summary>
    /// <param name="line">一行 JSON（不含行尾 <c>\n</c>，行尾由读侧切掉）。</param>
    /// <param name="failure">失败时是<b>实际吞掉的那个异常的类型名</b>（<c>JsonException</c> / <c>NotSupportedException</c>），
    /// 成功时是空串。没有异常但也没有条目的两种情形都标 <c>NullLine</c>：<paramref name="line"/> 本身是 <c>null</c>
    /// （读侧守卫），或这一行是<b>字面量 <c>null</c></b>（合法 JSON，STJ 返回 null 而不抛）。</param>
    /// <returns>解析成功返回条目；坏行返回 <c>null</c>，<b>不抛</b>。</returns>
    /// <remarks>
    /// <para><b>两种异常都要吞</b>：读侧的语义是"一行坏 = 跳过这一行"，不该依赖 STJ 在哪个版本抛哪一种。</para>
    /// <list type="bullet">
    /// <item><see cref="JsonException"/>：半行 / 坏 JSON / 缺必填属性——崩溃留下的未提交写（spec §4.2，T4）；
    /// 空行（文件末尾的 <c>\n</c>）也走这条，<c>""</c> 不是合法 JSON。</item>
    /// <item><see cref="NotSupportedException"/>：STJ 无法确定多态类型时抛——<c>{}</c>（缺 <c>type</c>）与
    /// 内层消息缺 <c>role</c> 各是一条（后者正对应 <c>20</c> §2.2「作者可能手改文件」）。
    /// 与 <see cref="JsonException"/> 的区别是实现细节、且<b>随运行时版本变</b>（本仓测试宿主跑 .NET 10 的
    /// STJ 10，Unity 侧是 netstandard2.1 + STJ 8.0.5 NuGet），所以两个 catch 都留，不依赖"哪个版本抛哪个"。</item>
    /// </list>
    /// <para><b>为什么把类型带出来（<paramref name="failure"/>）</b>：诊断摘要要写"这行为什么没用"。固定写死
    /// <c>JsonException</c> 在 <c>{}</c> 这条路上是假话（它抛的是 <see cref="NotSupportedException"/>），而"手改丢了
    /// <c>type</c>"恰恰是最常见的坏法。带出来的只是**这一次实际吞掉的类型名**——它随 STJ 版本漂移，所以下游只该
    /// 把它当线索，不该当稳定分类。</para>
    /// </remarks>
    internal static FileEntry? TryDeserialize(string line, out string failure)
    {
        failure = string.Empty;

        if (line is null)   // 上游可能给 null；读侧语义是一律不抛
        {
            failure = "NullLine";
            return null;
        }

        try
        {
            var entry = JsonSerializer.Deserialize<FileEntry>(line, Json);

            // 字面量 null 是**合法 JSON**：STJ 返回 null 而不抛，failure 若留空，摘要就成了 "L2: "（冒号后空）。
            if (entry is null) failure = "NullLine";

            return entry;
        }
        catch (JsonException)
        {
            failure = nameof(JsonException);
            return null;
        }
        catch (NotSupportedException)
        {
            failure = nameof(NotSupportedException);
            return null;
        }
    }

    /// <summary>取一段内容的纯文本（<c>SearchText</c> / <c>ForkPoints</c> 的摘要都走它，spec §4.5 / §4.8）。</summary>
    /// <returns>字符串型取原样；数组型拼所有 <see cref="TextContent.Text"/>；<c>null</c> 与其余形态（图片等）返回空串。</returns>
    internal static string ExtractText(MessageContent? content)
    {
        switch (content)
        {
            case null:
                return string.Empty;
            case MessageContent.Text text:
                return text.Value;
            case MessageContent.Blocks blocks:
                return JoinText(blocks.Value);
            default:
                return string.Empty;
        }
    }

    /// <summary>拼数组里所有文本块；非文本块（图片 / 思考 / 工具调用）跳过。</summary>
    private static string JoinText(IReadOnlyList<ContentBlock> blocks)
    {
        var sb = new StringBuilder();
        foreach (var block in blocks)
        {
            if (block is TextContent text) sb.Append(text.Text);
        }

        return sb.ToString();
    }
}
