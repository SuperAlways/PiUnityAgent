using System.Text.Json.Nodes;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;

namespace PiUnityAgent.Runtime.Host.Assembly.BuiltinTools;

/// <summary>内置文件工具共用的 <see cref="AgentToolResult"/> 构造助手（P6 spec §4.3）。</summary>
/// <remarks>
/// 可恢复错误一律<b>作为正常工具结果返回</b>（文本 + <see cref="AgentToolResult.IsError"/>），不抛异常；
/// 真正的异常（IO 意外、bug）照常抛，归 <c>R2</c> 适配器归一 <c>tool_execution_failed</c>。
/// </remarks>
internal static class BuiltinResults
{
    /// <summary>成功文本结果：<c>Content = [TextContent{Text=text}]</c>，<c>IsError = false</c>。</summary>
    internal static AgentToolResult Text(string text) => new()
    {
        Content = new ContentBlock[] { new TextContent { Text = text } },
    };

    /// <summary>可恢复错误结果：形态同 <see cref="Text"/>，但 <c>IsError = true</c>（文案照 spec §4.3 错误表逐字）。</summary>
    internal static AgentToolResult Error(string message) => new()
    {
        Content = new ContentBlock[] { new TextContent { Text = message } },
        IsError = true,
    };

    /// <summary>原样透传多个内容块（如 <c>read</c> 的文本 + 图片），<c>IsError = false</c>。</summary>
    internal static AgentToolResult Blocks(params ContentBlock[] blocks) => new()
    {
        Content = blocks,
    };
}

/// <summary>内置文件工具的参数读取助手：<c>args</c> 非 <c>JsonObject</c>、缺键或类型不符时一律走 <c>null</c> / <c>fallback</c>，不抛。</summary>
internal static class BuiltinArgs
{
    /// <summary>读字符串参数；缺键 / 非字符串 / <paramref name="args"/> 非对象 → <c>null</c>。</summary>
    internal static string? String(JsonNode? args, string name)
    {
        if (args is JsonObject obj
            && obj.TryGetPropertyValue(name, out var node)
            && node is JsonValue value
            && value.TryGetValue<string>(out var text))
        {
            return text;
        }

        return null;
    }

    /// <summary>读整数参数（<see cref="JsonValue"/> 可转 <c>int</c> 才算）；缺键 / 类型不符 / <paramref name="args"/> 非对象 → <c>null</c>。</summary>
    internal static int? Int(JsonNode? args, string name)
    {
        if (args is JsonObject obj
            && obj.TryGetPropertyValue(name, out var node)
            && node is JsonValue value
            && value.TryGetValue<int>(out var number))
        {
            return number;
        }

        return null;
    }

    /// <summary>读布尔参数；缺键 / 类型不符（含字符串当 bool）/ <paramref name="args"/> 非对象 → <paramref name="fallback"/>。</summary>
    internal static bool Bool(JsonNode? args, string name, bool fallback)
    {
        if (args is JsonObject obj
            && obj.TryGetPropertyValue(name, out var node)
            && node is JsonValue value
            && value.TryGetValue<bool>(out var flag))
        {
            return flag;
        }

        return fallback;
    }
}
