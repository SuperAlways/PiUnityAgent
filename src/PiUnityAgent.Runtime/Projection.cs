using System;
using System.Collections.Generic;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Runtime;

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
    // 占位值：历史消息被重放时，这些字段不参与模型推理
    private const string ReplayApi = "replay";
    private const string ReplayProvider = "replay";
    private const string ReplayModel = "replay";

    public static IReadOnlyList<Message> ToMessages(IEnumerable<SessionEntry> entries)
    {
        var messages = new List<Message>();
        foreach (var e in entries)
        {
            if (e.Kind != "message" || e.Text is null) continue;

            switch (e.Role)
            {
                case "user":
                    messages.Add(new UserMessage
                    {
                        Content = MessageContent.From(e.Text),
                        Timestamp = e.Timestamp,      // entry 里存了，可以无损还原
                    });
                    break;

                case "assistant":
                    messages.Add(new AssistantMessage
                    {
                        Content = new ContentBlock[] { new TextContent { Text = e.Text } },
                        Timestamp = e.Timestamp,
                        Api = ReplayApi,
                        Provider = ReplayProvider,
                        Model = ReplayModel,
                        Usage = new Usage(),
                        StopReason = StopReason.Stop,
                    });
                    break;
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
