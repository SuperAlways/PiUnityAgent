using System;
using System.Collections.Generic;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Probe.Entries;

namespace PiUnityAgent.Runtime.Probe;

/// <summary>
/// entries → messages 的投影（`20` §6「投影四步链」的最小实现）。
/// <para>
/// **薄切片暴露的问题**：<see cref="SessionEntry"/> 只存 <c>Text</c>，
/// 而 <see cref="AssistantMessage"/> 有 6 个 required 字段（Api / Provider / Model / Usage / StopReason）。
/// </para>
/// <para>
/// **判断**：<c>Usage</c> / <c>StopReason</c> **不影响模型输入**（模型只看 role + content），
/// 所以用占位值可接受。但如果将来要做「历史 usage 统计」，就必须把它们存进 entry。
/// </para>
/// </summary>
public static class Projection
{
    /// <summary>
    /// 投影：entries → messages（`20` §6 的投影表，薄切片只实现 <c>message</c> 这一种）。
    /// <para>
    /// 其余 10 种按 `20` §6 的表：<c>thinking_level_change</c> / <c>model_change</c> / <c>usage</c> /
    /// <c>label</c> / <c>session_info</c> / <c>custom</c> 投影产出 <c>[]</c>（状态走旁路）；
    /// <c>compaction</c> / <c>branch_summary</c> / <c>custom_message</c> / <c>context_edit</c> 待补。
    /// </para>
    /// </summary>
    public static IReadOnlyList<Message> ToMessages(IEnumerable<FileEntry> entries)
    {
        var messages = new List<Message>();
        foreach (var e in entries)
        {
            switch (e)
            {
                case MessageEntry m:
                    messages.Add(m.Message);
                    break;
                // 其余类型：投影产出 [] 或待补
            }
        }

        return messages;
    }

    /// <summary>从 assistant 消息里抽纯文本（薄切片只处理 TextContent）。</summary>
    public static string? ExtractAssistantText(Message? message)
    {
        if (message is not AssistantMessage assistant) return null;

        var parts = new List<string>();
        foreach (var block in assistant.Content)
        {
            if (block is TextContent text && !string.IsNullOrEmpty(text.Text))
                parts.Add(text.Text);
        }

        return parts.Count == 0 ? null : string.Concat(parts);
    }
}
