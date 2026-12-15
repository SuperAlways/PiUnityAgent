using System;
using System.Collections.Generic;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Facts;

namespace PiUnityAgent.Runtime.Host.Assembly;

/// <summary>一次上下文 token 估算的结果：估算值 + 它是不是来自实测 usage（<c>spec §4.6</c>）。</summary>
/// <param name="Tokens">估算出的 token 数。</param>
/// <param name="FromUsage"><c>true</c> = 命中最后一条有效 assistant 的实测 usage（其后消息仍按字符估）；
/// <c>false</c> = 没有可用的实测 usage，整段按字符估算。</param>
internal readonly record struct TokenEstimate(int Tokens, bool FromUsage);

/// <summary>token 估算纯函数（<c>spec §4.6</c>）：字符数 / 4 向上取整；能实测就实测，测不到才估。</summary>
/// <remarks>
/// <para><b>纯静态、无状态、无 IO</b>：它只回答"这段上下文大概多少 token"，不做预算 / 截断 / 压缩决策——
/// 那些是 <c>Compactor</c> 与默认策略的事。口径移植自 pi.net 的
/// <c>EstimateTokens / EstimateContextTokens / CalculateContextTokens</c>。</para>
/// <para><b>混合估算</b>：<see cref="EstimateContextTokens"/> 从后往前找最后一条<b>有效 assistant</b>
/// （<see cref="StopReason"/> 不是 <see cref="StopReason.Aborted"/> / <see cref="StopReason.Error"/>，且 usage 合计 &gt; 0），
/// 以它的实测 usage 为基线，再加上其后每条消息的 <see cref="EstimateMessage"/>；一条都没有才全量按字符估算。
/// 有实测 usage 时它已经包含 system / tools，调用方不要再重复加。</para>
/// <para><b>图片块不读正文</b>：<see cref="ImageContent"/> 恒按 <see cref="ImageBlockChars"/> 字符折算——
/// 一张图值多少 token 与 base64 字节数无关，读 <c>Data</c> 既慢又错。</para>
/// </remarks>
internal static class TokenEstimator
{
    /// <summary>一个图片块折算的字符数（不读 <see cref="ImageContent.Data"/>）。</summary>
    internal const int ImageBlockChars = 4800;

    /// <summary>字符数 → token 数：每 4 字符 1 token、向上取整；<c>&lt;= 0</c> → 0。</summary>
    /// <remarks>加 3 用 <c>long</c> 算：<paramref name="chars"/> 接近 <see cref="int.MaxValue"/> 时加法不会溢出成负数。</remarks>
    internal static int EstimateChars(int chars)
        => chars <= 0 ? 0 : (int)(((long)chars + 3) / 4);

    /// <summary>文本 → token 数（<see cref="EstimateChars"/> 的字符串入口）；<c>null</c> / 空串 → 0。</summary>
    internal static int EstimateText(string? text)
        => text is null ? 0 : EstimateChars(text.Length);

    /// <summary>一条消息的 token 估算值（<c>spec §4.6</c>）；<c>null</c> 与未知类型 → 0。</summary>
    internal static int EstimateMessage(Message? message) => message switch
    {
        SystemMessage system => EstimateChars(SystemChars(system)),
        UserMessage user => EstimateChars(UserChars(user)),
        AssistantMessage assistant => EstimateChars(BlocksChars(assistant.Content)),
        ToolResultMessage tool => EstimateChars(BlocksChars(tool.Content)),
        _ => 0,
    };

    /// <summary>一组消息的估算值之和（逐条 <see cref="EstimateMessage"/>）。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="messages"/> 为 <c>null</c>。</exception>
    internal static int EstimateMessages(IReadOnlyList<Message> messages)
    {
        if (messages is null) throw new ArgumentNullException(nameof(messages));

        var total = 0;
        for (var i = 0; i < messages.Count; i++) total += EstimateMessage(messages[i]);
        return total;
    }

    /// <summary>一次响应的 usage → 上下文 token 数（照 pi.net）。</summary>
    /// <remarks>
    /// <para><see cref="Usage.TotalTokens"/> 非 0 时优先用它（有的供应商只报总数）；否则四分量求和：
    /// <see cref="Usage.Input"/> + <see cref="Usage.Output"/> + <see cref="Usage.CacheRead"/> + <see cref="Usage.CacheWrite"/>。</para>
    /// <para><c>null</c> → 0（不是"未知"的异常路径：没有 usage 就按没有实测值处理）。</para>
    /// </remarks>
    internal static int CalculateContextTokens(Usage? usage)
        => usage is null
            ? 0
            : usage.TotalTokens != 0
                ? usage.TotalTokens
                : usage.Input + usage.Output + usage.CacheRead + usage.CacheWrite;

    /// <summary>混合估算一段对话的上下文 token 数（<c>spec §4.6</c>）。</summary>
    /// <param name="conversation">按时间顺序排列的对话消息。</param>
    /// <returns>估算值 + 是否来自实测 usage。</returns>
    /// <remarks>
    /// <para><b>为什么从后往前找</b>：最后一条有效 assistant 的 usage 最接近"下一次请求会带多少上下文"；
    /// 其后追加的消息（新的 user 提示、失败 / 中止的 assistant、工具结果）还没被任何 usage 覆盖，只能逐条按字符估。</para>
    /// <para><b>无效 assistant 仍计入尾部估算</b>：<see cref="StopReason.Aborted"/> / <see cref="StopReason.Error"/> 的那一条
    /// 不能当 usage 基线，但它本身的正文仍在对话里，所以"之后每条 <see cref="EstimateMessage"/>"照常包括它；
    /// 全量回退时同样照常计入。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="conversation"/> 为 <c>null</c>。</exception>
    internal static TokenEstimate EstimateContextTokens(IReadOnlyList<Message> conversation)
    {
        if (conversation is null) throw new ArgumentNullException(nameof(conversation));

        for (var i = conversation.Count - 1; i >= 0; i--)
        {
            if (conversation[i] is not AssistantMessage assistant) continue;
            if (assistant.StopReason == StopReason.Aborted || assistant.StopReason == StopReason.Error) continue;

            var usageTokens = CalculateContextTokens(assistant.Usage);
            if (usageTokens <= 0) continue;

            var tokens = usageTokens;
            for (var j = i + 1; j < conversation.Count; j++) tokens += EstimateMessage(conversation[j]);
            return new TokenEstimate(tokens, true);
        }

        return new TokenEstimate(EstimateMessages(conversation), false);
    }

    /// <summary>system 消息的字符数：正文 + 本刻新增的工具定义 + 本刻移除的工具名。</summary>
    /// <remarks>新增工具计 <c>Name + Description + Parameters(JSON)</c>，移除工具只计 <c>Name</c>——它们都会出现在渲染后的 system 文本里。</remarks>
    private static int SystemChars(SystemMessage system)
    {
        var chars = EntrySerializer.ExtractText(system.Content).Length;

        if (system.ToolsAdded is not null)
        {
            foreach (var tool in system.ToolsAdded)
            {
                chars += tool.Name.Length + tool.Description.Length + tool.Parameters.ToJsonString().Length;
            }
        }

        if (system.ToolsRemoved is not null)
        {
            foreach (var tool in system.ToolsRemoved) chars += tool.Name.Length;
        }

        return chars;
    }

    /// <summary>user 消息的字符数：字符串型取长度，块数组逐块 <see cref="BlockChars"/> 求和。</summary>
    private static int UserChars(UserMessage user) => user.Content switch
    {
        MessageContent.Text text => text.Value.Length,
        MessageContent.Blocks blocks => BlocksChars(blocks.Value),
        _ => 0,
    };

    /// <summary>块数组的字符数之和；<c>null</c> 视作空。</summary>
    private static int BlocksChars(IReadOnlyList<ContentBlock>? blocks)
    {
        if (blocks is null) return 0;

        var chars = 0;
        for (var i = 0; i < blocks.Count; i++) chars += BlockChars(blocks[i]);
        return chars;
    }

    /// <summary>单个内容块的字符数；未知块与 <c>null</c> → 0。</summary>
    private static int BlockChars(ContentBlock? block) => block switch
    {
        TextContent text => text.Text.Length,
        ThinkingContent thinking => thinking.Thinking.Length,
        ToolCall call => call.Name.Length + call.Arguments.ToJsonString().Length,
        ImageContent => ImageBlockChars,
        _ => 0,
    };
}
