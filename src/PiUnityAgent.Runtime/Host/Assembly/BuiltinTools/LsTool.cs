using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly.BuiltinTools;

/// <summary>内置只读工具 <c>ls</c>（P6 spec §4.5）：列虚拟工作区一层目录项（字母序 / 目录 <c>/</c> 后缀 / 含 dotfiles / 文件带大小 / limit）。</summary>
/// <remarks>
/// <para><b>根</b>（<c>vp.IsRoot</c>，即 <c>path</c> 缺省 / 空 / <c>"/"</c>）：恒列 <c>lore/</c> <c>skills/</c> <c>work/</c> 三段
/// （<see cref="StringComparer.Ordinal"/> 排序；三段不论物理目录是否存在）。</para>
/// <para><b>非根</b>：按 <see cref="WorkspacePathResolver.RootsFor"/> 的声明序逐个 <see cref="WorkspacePathResolver.TryGetPhysical"/>；
/// 物理路径是目录 → 枚举直接子项（不递归）：目录 <c>name/</c>、文件 <c>name (size)</c>（<see cref="Truncate.FormatSize"/>，
/// 含 dotfiles）；同名（虚拟相对名）首见先得（多根去重）。一个根都不命中目录时：<c>/work</c> 段根在物理 work 目录尚未创建
/// （首次 <c>write</c> 才按需建）→ 空文本不报错（spec §4.1）；其余 → <c>not found: &lt;path&gt;</c>。
/// 物理路径是文件不做特殊处理——统一按「路径必须是目录」走。</para>
/// <para><b>输出</b>：条目按名字（不含 <c>/</c> 与大小）<see cref="StringComparer.Ordinal"/> 排序；超过 <c>limit</c>
/// （缺省 500；<c>null</c> / <c>&lt;= 0</c> 当 500）取前 <c>limit</c> 条并在尾部追加
/// <c>\n[truncated: &lt;shown&gt; of &lt;N&gt; entries]</c>；整串以 <c>\n</c> 拼接。</para>
/// <para><b>IO 不占主线程</b>：枚举 / 取大小整个包在 <see cref="Task.Run{TResult}(Func{TResult}, CancellationToken)"/> 里。
/// 可恢复错误一律作为 <see cref="AgentToolResult"/>（<c>IsError = true</c>）返回，不抛；意外 IO 异常照常上抛。</para>
/// </remarks>
internal sealed class LsTool : ITool
{
    /// <summary><c>limit</c> 缺省（及 <c>null</c> / <c>&lt;= 0</c>）时的条目上限。</summary>
    internal const int DefaultLimit = 500;

    // 根的三段：名字 + 展示行（恒在，与物理目录是否存在无关）。
    private static readonly (string Name, string Line)[] RootEntries =
    {
        ("lore", "lore/"),
        ("skills", "skills/"),
        ("work", "work/"),
    };

    private readonly WorkspacePathResolver _resolver;

    internal LsTool(WorkspacePathResolver resolver)
    {
        _resolver = resolver;
    }

    public string Name => "ls";

    public string Description =>
        "List the direct entries of a directory in the virtual workspace (/skills, /lore, /work). " +
        "Entries are sorted alphabetically with ordinal comparison; directories end with '/' and files show their size in parentheses. " +
        "Dotfiles are included. Calling ls with no path (or '/') lists the three virtual roots. " +
        "Output is truncated to 500 entries by default.";

    public JsonObject Parameters { get; } = BuildParameters();

    public SideEffectKind SideEffect => SideEffectKind.Idempotent;

    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

    public JsonNode? PrepareArguments(JsonObject raw) => null;

    public Task<AgentToolResult> ExecuteAsync(
        ToolInvocation invocation,
        IToolContext ctx,
        CancellationToken ct)
    {
        var args = invocation.Arguments;
        var path = BuiltinArgs.String(args, "path");
        if (!_resolver.TryResolve(path, out var vp))
        {
            return Task.FromResult(BuiltinResults.Error(WorkspacePathResolver.OutOfRootMessage));
        }

        var limit = BuiltinArgs.Int(args, "limit");
        if (limit is null || limit.Value <= 0)
        {
            limit = DefaultLimit;
        }

        var requestedLimit = limit.Value;
        return Task.Run(() => List(vp, path, requestedLimit), ct);
    }

    /// <summary>收集条目 → 排序 → 截断 → 拼文本（在 <see cref="Task.Run{TResult}(Func{TResult}, CancellationToken)"/> 内执行）。</summary>
    private AgentToolResult List(VirtualWorkspacePath vp, string? path, int limit)
    {
        var entries = new List<(string Name, string Line)>();
        if (vp.IsRoot)
        {
            entries.AddRange(RootEntries);
        }
        else
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var anyDirectory = false;
            foreach (var root in _resolver.RootsFor(vp.Segment))
            {
                var physical = _resolver.TryGetPhysical(vp, root);
                if (physical is null || !Directory.Exists(physical))
                {
                    continue;
                }

                anyDirectory = true;
                foreach (var child in Directory.EnumerateFileSystemEntries(physical))
                {
                    var name = Path.GetFileName(child);
                    if (!seen.Add(name))
                    {
                        // 多根去重：同一虚拟相对名首见先得（按 Roots 声明序）。
                        continue;
                    }

                    entries.Add(Directory.Exists(child)
                        ? (name, name + "/")
                        : (name, name + " (" + Truncate.FormatSize(new FileInfo(child).Length) + ")"));
                }
            }

            if (!anyDirectory)
            {
                // /work 段根的物理目录在首次 write 前不存在 → 空目录语义（spec §4.1）；其余资源路径 → not found。
                if (vp.IsSegmentRoot && string.Equals(vp.Segment, WorkspacePathResolver.Work, StringComparison.Ordinal))
                {
                    return BuiltinResults.Text(string.Empty);
                }

                return BuiltinResults.Error("not found: " + path);
            }
        }

        entries.Sort((left, right) => string.CompareOrdinal(left.Name, right.Name));

        var total = entries.Count;
        var shown = total < limit ? total : limit;
        var lines = new string[shown];
        for (var i = 0; i < shown; i++)
        {
            lines[i] = entries[i].Line;
        }

        var text = string.Join("\n", lines);
        if (shown < total)
        {
            text += "\n[truncated: " + shown + " of " + total + " entries]";
        }

        return BuiltinResults.Text(text);
    }

    private static JsonObject BuildParameters() => new JsonObject
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["path"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Directory to list: /skills, /lore, /work or a subdirectory (default: /)",
            },
            ["limit"] = new JsonObject
            {
                ["type"] = "integer",
                ["description"] = "Maximum number of entries to return (default: 500)",
            },
        },
        ["required"] = new JsonArray(),
    };
}
