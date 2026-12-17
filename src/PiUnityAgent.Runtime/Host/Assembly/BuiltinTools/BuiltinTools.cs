using System.Collections.Generic;
using System.Text.Json.Nodes;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Types;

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

/// <summary>内置工具的统一构造入口（P6 spec §4.9 / §4.10）：工厂第 ④ 步只调这一个方法，不逐个 new。</summary>
/// <remarks>
/// <para><b>顺序固定</b>：<c>read</c> → <c>ls</c> → <c>grep</c> → <c>find</c> → <c>write</c>（配了 runner 时末尾追加 <c>run_command</c>）——
/// 目录序即注册序，用户工具同名时在原位覆盖（<see cref="ToolRegistry"/> 的合并规则，D-045），其余项位置不变。</para>
/// <para><b>共用一份 <see cref="WorkspacePathResolver"/> 与 <see cref="IArtifactStore"/></b>：前者持
/// <c>&lt;workspaceRoot&gt;/World_&lt;worldId&gt;/work</c>（<c>/work</c> 物理根）与 <c>/skills</c> / <c>/lore</c> 资源根；
/// 后者供 <c>read</c> 读 <c>artifact://</c>，同一实例也交给 <see cref="AgentLoop"/>（结果闸门与 <c>read</c> 看到同一份仓库）。</para>
/// <para><b><paramref name="commandRunner"/> 为 <c>null</c> 不注册 <c>run_command</c></b>（5 件）；非 <c>null</c> 在末尾加
/// <see cref="RunCommandTool"/>（6 件）——没有命令系统的会话，模型看不到这个工具。</para>
/// </remarks>
internal static class BuiltinTools
{
    /// <summary>造出固定顺序的内置五工具；配了 <paramref name="commandRunner"/> 时末尾多一件 <c>run_command</c>。</summary>
    /// <param name="workspaceRoot">存档根绝对路径（宿主 <see cref="IWorkspaceRootSource.WorkspaceRoot"/>）。</param>
    /// <param name="worldId">当前存档 id（<c>/work</c> 定位到 <c>World_&lt;worldId&gt;</c> 下）。</param>
    /// <param name="resources"><c>/skills</c> / <c>/lore</c> 的资源根来源；<c>null</c> = 只有 <c>/work</c> 可解析。</param>
    /// <param name="artifacts"><c>read</c> 的 <c>artifact://</c> 仓库（与 loop 的闸门共用同一实例）。</param>
    /// <param name="commandRunner">命令系统接缝；<c>null</c> = 不注册 <c>run_command</c>，非 <c>null</c> = 末尾追加 <c>RunCommandTool</c>。</param>
    internal static IReadOnlyList<ITool> Create(
        string workspaceRoot,
        string worldId,
        IResourceSource? resources,
        IArtifactStore artifacts,
        ICommandRunner? commandRunner = null)
    {
        var resolver = new WorkspacePathResolver(workspaceRoot, worldId, resources?.Roots);
        var builtin = new List<ITool>
        {
            new ReadTool(resolver, artifacts),
            new LsTool(resolver),
            new GrepTool(resolver),
            new FindTool(resolver),
            new WriteTool(resolver),
        };
        if (commandRunner != null)
        {
            builtin.Add(new RunCommandTool(commandRunner));
        }

        return builtin;
    }
}
