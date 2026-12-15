using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

// ITool → Core AgentTool 的桥（R2 适配器）：工具作者抛异常照常抛，只有这里归一成 tool_execution_failed（36 §2.1）。
// 摘要截断与 InputId 派生也在这里，供 ToolRegistry / AgentLoop 的事件摘要共用。
internal static class ToolAdapter
{
    internal const int SummaryMaxLength = 200;

    internal static AgentTool ToAgentTool(
        ITool tool,
        Func<ITool, ToolInvocation, CancellationToken, Task<AgentToolResult>> execute)
    {
        if (tool == null) throw new ArgumentNullException(nameof(tool));
        if (execute == null) throw new ArgumentNullException(nameof(execute));

        return new AgentTool
        {
            Name = tool.Name,
            Description = tool.Description,
            Parameters = tool.Parameters,
            Label = tool.Name,
            // ITool 的「返回 null = 不加工」在这里翻译成「原样返回 raw」：Core 的 PrepareToolCall 会把
            // AgentTool.PrepareArguments 的 null 归一成 new JsonObject()（ToolExecution.cs:299-302），
            // 不翻译就等于把调用参数清空。
            PrepareArguments = raw => tool.PrepareArguments(raw) ?? raw,
            ExecutionMode = tool.ExecutionMode,
            Execute = async (toolCallId, args, ct, _) =>
            {
                var invocation = new ToolInvocation(toolCallId ?? string.Empty, InputIdOf(toolCallId), tool.Name, args);
                try
                {
                    var result = await execute(tool, invocation, ct).ConfigureAwait(false);
                    return result ?? AgentToolResult.FromError("tool returned null") with { Details = FailureDetails() };
                }
                catch (Exception ex)   // 含 OperationCanceledException：归一成错误结果（36 §2.1：只有适配器 catch 才有 code）
                {
                    return AgentToolResult.FromError(ex.Message) with { Details = FailureDetails() };
                }
            },
        };
    }

    internal static string Summarize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        if (text.Length <= SummaryMaxLength) return text;
        return text.Substring(0, SummaryMaxLength) + "…";
    }

    internal static string TextOf(IReadOnlyList<ContentBlock> content)
    {
        if (content == null || content.Count == 0) return string.Empty;
        var sb = new StringBuilder();
        for (var i = 0; i < content.Count; i++)
        {
            if (content[i] is TextContent text && !string.IsNullOrEmpty(text.Text))
                sb.Append(text.Text);
        }
        return sb.ToString();
    }

    internal static string InputIdOf(string? toolCallId)
    {
        if (!string.IsNullOrEmpty(toolCallId)) return toolCallId!;
        return "rt-" + Guid.NewGuid().ToString("N").Substring(0, 8);
    }

    internal static JsonObject FailureDetails() => new JsonObject { ["code"] = "tool_execution_failed" };
}
