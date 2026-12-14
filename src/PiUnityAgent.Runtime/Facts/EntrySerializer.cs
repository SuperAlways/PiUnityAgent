using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Entries;

namespace PiUnityAgent.Runtime.Facts;

// JSONL 的序列化口：一行 = 一条 FileEntry（spec §4.1）。全仓唯一的 JsonSerializerOptions 就在这里。
// 依赖方向（spec §3.3）：Facts/ 只碰 Entries/ 与 Ai.Types，不碰 Host/AgentSession.cs。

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
    /// <summary>序列化选项。<b>只有 <see cref="JsonSerializerOptions.WriteIndented"/> 一行</b>——见类型注释里的取舍。</summary>
    internal static readonly JsonSerializerOptions Json = new JsonSerializerOptions
    {
        WriteIndented = false,
    };

    /// <summary>写成一行 JSON（不含换行符；行尾的 <c>\n</c> 由写侧负责，它是 commit point）。</summary>
    internal static string Serialize(FileEntry entry) => JsonSerializer.Serialize(entry, Json);

    /// <summary>读一行 JSON。</summary>
    /// <returns>解析成功返回条目；坏行返回 <c>null</c>，<b>不抛</b>。</returns>
    /// <remarks>
    /// <para><b>两种异常都要吞</b>：读侧的语义是"一行坏 = 跳过这一行"，不该依赖 STJ 在哪个版本抛哪一种。</para>
    /// <list type="bullet">
    /// <item><see cref="JsonException"/>：半行 / 坏 JSON / 缺必填属性——崩溃留下的未提交写（spec §4.2，T4）；
    /// 空行（文件末尾的 <c>\n</c>）也走这条，<c>""</c> 不是合法 JSON。</item>
    /// <item><see cref="NotSupportedException"/>：多态元数据层面的失败（运行时类型不在 <see cref="FileEntry"/> 的
    /// <c>[JsonDerivedType]</c> 名单里等）。<b>实测</b>：STJ 8.0.5 对未知判别串 <c>{"type":"foo"}</c> 抛的是
    /// <see cref="JsonException"/>——这条分支现在没有已知的触发路径，留着是因为换成别的 STJ 版本 / 手改出来的
    /// 怪判别符时它可能改抛这个，而"一个手改的判别符让整次读崩掉"是不接受的结果。</item>
    /// </list>
    /// </remarks>
    internal static FileEntry? TryDeserialize(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<FileEntry>(line, Json);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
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
