using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json.Nodes;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Agent;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

// R18a 工具结果闸门（36 §5.4 / spec §4.11 · §7.13，T41–T43）：
// AgentLoop 把 `_resultGate.Apply(ctx)` 挂到 AgentLoopConfig.AfterToolCall 上（接线在 Task 13 / P5.7 起在扩展链之后）。
//
// 五条不能改错的规则：
//  ⓪ 先查块类型：任一元素不是 TextContent 也不是 ImageContent（含 null）→ 立即返回单一错误文本
//     + code = tool_result_invalid（IsError: true），先于字节统计与 16 KB 截断（不落 artifact、无指路块）。
//  ① 合法块且文本总量 ≤ 16 KB → 原样放行（返回 null）：不碰 Content / Details，也不存 artifact。
//  ② 超限按 TextContent 块边界保留：整块放得下（kept + blockBytes <= 16 KB）就整块留，放不下就停（之后的文本块不留）；
//     非 TextContent 块不计字节、原样保留。只有「还没收任何文本块、第一块文本自身就超限」才切块——
//     按 UTF-8 字符边界截前缀（不劈代理对），不产生非法 UTF-8。
//  ③ 全文（所有文本块）交给 ArtifactStore.Store(ctx.Result.Content, ctx.ToolCall.Name) 落 artifact；
//     截断版末尾追加一条指路 TextContent（换行就是格式的一部分，别重排）。
//  ④ 截断只改 Content：Details 是 JsonObject → DeepClone 后写 code = tool_result_limit_exceeded（不改调用方原对象）；
//     否则新建 { code }。IsError / Usage / Terminate 不传（= null，由 Core 保留原值；截断不是失败）。
//  ⑤ 无状态：Apply 的中间量全是局部变量，唯一共享字段是线程安全的 ArtifactStore（AfterToolCall 在并发 thunk 里跑）。

/// <summary>R18a 工具结果闸门（<c>spec §4.11 / §7.13</c>）：单条工具结果文本超 16 KB 时按块截断、落 artifact 并附指路块。</summary>
/// <remarks>
/// <para><b>只改 <see cref="AfterToolCallContext.Result"/> 的 Content 视图</b>：返回的
/// <see cref="AfterToolCallResult"/> 只带 <c>Content</c> 与 <c>Details</c>；<c>IsError</c> / <c>Usage</c> /
/// <c>Terminate</c> 保持 <c>null</c>（Core 保留原值）。截断不是失败（<c>36 §5.4</c>）。</para>
/// <para><b>为什么第一块超限要切块、其余只按整块停</b>（<c>spec §7.13</c>）：「按 <c>TextContent</c> 块边界切，不切半个块」
/// 在单块就超 16 KB 时会突破上限——裁决是第一块自身超限时保留它的前 16 KB 字节（按 UTF-8 字符边界截），
/// 之后的文本块一律不留；多块场景保持块边界（第二块放不下就整块不要，不切一半）。</para>
/// <para><b>Details 深拷贝</b>：调用方手里的 <see cref="AgentToolResult.Details"/> 原对象不被改；
/// <c>code</c> 键归框架所有（mod 自定义分类用 <c>Details.modCode</c>）。</para>
/// <para><b>invalid 先于 16 KB 截断</b>：<see cref="Apply"/> 第一步检查 Content 块类型——任一块不是
/// <see cref="TextContent"/> 也不是 <see cref="ImageContent"/>（<c>null</c> 也算）即按 <c>tool_result_invalid</c>
/// 返回（<c>IsError: true</c>、单一错误文本、Details 深拷贝 + <c>code</c>），即使文本超 16 KB 也不落 artifact、不附指路块。</para>
/// <para><b>线程安全</b>：<see cref="Apply"/> 本身无状态（全部中间量是局部变量），并发调用只共享线程安全的
/// <see cref="ArtifactStore"/>；不要在实例上加可变字段。</para>
/// </remarks>
internal sealed class ToolResultGate
{
    /// <summary>单条工具结果文本的 UTF-8 字节上限（16 KB，<c>36 §5.4</c>）：<c>&lt;= 16 KB</c> 原样放行，超了才截。</summary>
    internal const int MaxContentBytes = 16 * 1024;

    // 非法块错误文本（逐字）：只允许文本与图片块。
    private const string InvalidContentText = "Tool result contains unsupported content blocks: only text and image are allowed.";

    // 工具结果全文的 artifact 仓库：超限时把整份 Content 交给它，指路文案里的 id 由它给。
    // 线程安全由 ArtifactStore 自己保证（AfterToolCall 可并发），本类不另加锁。
    private readonly ArtifactStore _artifacts;

    /// <summary>建一个闸门。</summary>
    /// <param name="artifacts">工具结果全文的 artifact 仓库（超限时调它的 <see cref="ArtifactStore.Store"/>）。</param>
    /// <exception cref="ArgumentNullException"><paramref name="artifacts"/> 为 <c>null</c>。</exception>
    internal ToolResultGate(ArtifactStore artifacts)
    {
        _artifacts = artifacts ?? throw new ArgumentNullException(nameof(artifacts));
    }

    /// <summary>检查一次工具结果：先查块类型（非法块 → <c>tool_result_invalid</c>）；合法块时文本总量未超
    /// <see cref="MaxContentBytes"/> → 原样放行；超限 → 截断 + 指路。</summary>
    /// <param name="ctx">AfterToolCall 的上下文（读 <c>Result.Content</c> / <c>Result.Details</c> / <c>ToolCall.Name</c>）。</param>
    /// <returns>非法块 → 单一错误文本 + <c>IsError: true</c> + <c>Details</c>（深拷贝 + <c>code = "tool_result_invalid"</c>）；
    /// 合法块且未超限 → <c>null</c>（不碰原结果、不存 artifact）；合法块且超限 → 只带 <c>Content</c>（保留块 + 指路块）与
    /// <c>Details</c>（深拷贝 + <c>code = "tool_result_limit_exceeded"</c>）的结果。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="ctx"/> 为 <c>null</c>。</exception>
    internal AfterToolCallResult? Apply(AfterToolCallContext ctx)
    {
        if (ctx is null) throw new ArgumentNullException(nameof(ctx));

        var original = ctx.Result.Content;

        // ⓪ 块类型闸门（先于字节统计与 16 KB 截断）：只允许 TextContent / ImageContent；null 元素也算非法。
        for (var i = 0; i < original.Count; i++)
        {
            if (original[i] is not TextContent && original[i] is not ImageContent)
                return InvalidResult(ctx);
        }

        // ① 全部 TextContent 的 UTF-8 字节总和；<= 16 KB 原样放行（不碰、不存 artifact）。
        var totalBytes = 0;
        for (var i = 0; i < original.Count; i++)
        {
            if (original[i] is TextContent text)
                totalBytes += Encoding.UTF8.GetByteCount(text.Text);
        }

        if (totalBytes <= MaxContentBytes) return null;

        // ② 按原块顺序收集：非文本块原样保留（不计字节）；文本块整块放得下就留，放不下就停（之后的文本块不留）；
        //    还没收过任何文本块且第一块文本自身就超限 → 留它的 UTF-8 字符边界前缀（<= 16 KB）后停。
        var content = new List<ContentBlock>();
        var keptBytes = 0;
        var keptAnyText = false;
        var stopped = false;
        for (var i = 0; i < original.Count; i++)
        {
            var block = original[i];
            if (block is not TextContent text)
            {
                content.Add(block);
                continue;
            }

            if (stopped) continue;

            var blockBytes = Encoding.UTF8.GetByteCount(text.Text);
            if (keptBytes + blockBytes <= MaxContentBytes)
            {
                content.Add(block);
                keptBytes += blockBytes;
                keptAnyText = true;
                continue;
            }

            if (!keptAnyText)
            {
                var prefix = TruncateUtf8(text.Text, MaxContentBytes);
                content.Add(text with { Text = prefix });
                keptBytes += Encoding.UTF8.GetByteCount(prefix);
                keptAnyText = true;
            }

            stopped = true;
        }

        // ③ 全文（所有文本块）落 artifact；id 与 ToolName 由仓库按内容寻址给。
        var artifactId = _artifacts.Store(original, ctx.ToolCall.Name);

        // ④ 指路块：一条 TextContent，换行就是格式的一部分（第二、三行以单个空格开头）。
        content.Add(new TextContent { Text = PointerText(totalBytes, keptBytes, artifactId) });

        // ⑤ Details：是 JsonObject 就深拷贝后再写 code（不改调用方原对象），否则新建只带 code 的对象。
        JsonObject newDetails;
        if (ctx.Result.Details is JsonObject obj)
        {
            newDetails = (JsonObject)obj.DeepClone();
            newDetails["code"] = nameof(ToolFailureCode.tool_result_limit_exceeded);
        }
        else
        {
            newDetails = new JsonObject { ["code"] = nameof(ToolFailureCode.tool_result_limit_exceeded) };
        }

        // IsError / Usage / Terminate 不传 = null（Core 保留原值；截断不是失败）。
        return new AfterToolCallResult(Content: content, Details: newDetails);
    }

    // 非法块结果（spec §4.11）：单一错误文本 + IsError: true；Details 是 JsonObject 就深拷贝后写
    // code = tool_result_invalid（不改调用方原对象），否则新建只带 code 的对象。Usage / Terminate / StructuredContent 不传。
    private static AfterToolCallResult InvalidResult(AfterToolCallContext ctx)
    {
        JsonObject newDetails;
        if (ctx.Result.Details is JsonObject obj)
        {
            newDetails = (JsonObject)obj.DeepClone();
            newDetails["code"] = nameof(ToolFailureCode.tool_result_invalid);
        }
        else
        {
            newDetails = new JsonObject { ["code"] = nameof(ToolFailureCode.tool_result_invalid) };
        }

        return new AfterToolCallResult(
            Content: new ContentBlock[] { new TextContent { Text = InvalidContentText } },
            Details: newDetails,
            IsError: true);
    }

    // 指路文案（spec §4.11 逐字）：告诉模型原文多少字节、展示了多少、去哪读全文（artifact:// 路径）或换窄查询。
    private static string PointerText(int totalBytes, int keptBytes, string artifactId)
        => $"[truncated: {totalBytes} bytes total; first {keptBytes} bytes shown.\n Full result stored as artifact {artifactId}; read it with read(path=\"artifact://{artifactId}\")\n or narrow the query.]";

    // 按 UTF-8 字符边界截到不超过 maxBytes 字节的前缀：逐字符累加编码后的字节数，超限即停。
    // 高代理 + 低代理成对时作为一个字符（width = 2）整体纳入或整体舍弃，绝不把代理对劈开；
    // 单独的高代理按 width = 1 走——GetByteCount 对未配对代理不抛（按替换字符计）。
    // 与 ArtifactStore.TruncateUtf8 同算法、各写一份私有实现（不互相公开内部方法，两个文件各自完整）。
    private static string TruncateUtf8(string text, int maxBytes)
    {
        if (maxBytes <= 0) return string.Empty;

        var sb = new StringBuilder(Math.Min(text.Length, maxBytes));
        var used = 0;
        var i = 0;
        while (i < text.Length)
        {
            var width = 1;
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                width = 2;

            var byteCount = Encoding.UTF8.GetByteCount(text, i, width);
            if (used + byteCount > maxBytes) break;

            sb.Append(text, i, width);
            used += byteCount;
            i += width;
        }

        return sb.ToString();
    }
}
