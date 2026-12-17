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

/// <summary>内置只读工具 <c>find</c>（P6 spec §4.7）：按 glob 递归查找虚拟工作区（<c>/skills</c> / <c>/lore</c> / <c>/work</c>）内的文件。</summary>
/// <remarks>
/// <para><b>参数</b>：<c>pattern</c> 缺省 / 空 → <c>"*"</c>；<c>path</c> 缺省 = 根；<c>limit</c> 缺省 1000（<c>null</c> / <c>&lt;= 0</c> 当 1000）。</para>
/// <para><b>搜索范围</b>：<see cref="WorkspacePathResolver.TryResolve"/> 失败 → <see cref="WorkspacePathResolver.OutOfRootMessage"/>；
/// 根 → 三段（skills → lore → work）各根递归枚举<b>文件</b>（不列目录）；非根：某根下命中物理文件 → 只判它一个；命中目录 → 递归；
/// 一个根都不命中 → <c>not found: &lt;path&gt;</c>（<c>/work</c> 段根物理目录尚未创建 → 空文本不报错，同 <c>ls</c>）。</para>
/// <para><b>不读 <c>.gitignore</c></b>、也不按隐藏属性过滤（spec §4.7 有意差异）：
/// <c>Directory.EnumerateFiles(dir, "*", AllDirectories)</c> 全部纳入。</para>
/// <para><b>匹配</b>：每个文件 <c>rel</c> = 相对物理段根的 <c>'/'</c> 路径（= <c>display</c> 去掉 <c>/&lt;segment&gt;/</c> 前缀），
/// <c>display</c> = 虚拟全路径（前导 <c>/</c>）；用 <see cref="GlobMatcher.IsMatch"/> 匹配（pattern 无 <c>/</c> 时按末段名，已由 GlobMatcher 处理）。
/// 多根同 <c>display</c> 去重先到先得；命中按 <c>display</c> <see cref="StringComparer.Ordinal"/> 排序。</para>
/// <para><b>输出</b>：超过 <c>limit</c> 取前 <c>limit</c> 条并在尾部追加 <c>\n[truncated: &lt;shown&gt; of &lt;N&gt; entries]</c>；
/// 以 <c>\n</c> 拼接（零命中 → 空文本）。</para>
/// <para><b>IO 不占主线程</b>：枚举整个包在 <see cref="Task.Run{TResult}(Func{TResult}, CancellationToken)"/> 里。
/// 可恢复错误一律作为 <see cref="AgentToolResult"/>（<c>IsError = true</c>）返回，不抛；意外 IO 异常照常上抛。</para>
/// </remarks>
internal sealed class FindTool : ITool
{
    /// <summary><c>limit</c> 缺省（及 <c>null</c> / <c>&lt;= 0</c>）时的条目上限。</summary>
    internal const int DefaultLimit = 1000;

    // 根的三段，按 spec §4.1 声明序：skills → lore → work。
    private static readonly string[] Segments =
    {
        WorkspacePathResolver.Skills,
        WorkspacePathResolver.Lore,
        WorkspacePathResolver.Work,
    };

    private readonly WorkspacePathResolver _resolver;

    internal FindTool(WorkspacePathResolver resolver)
    {
        _resolver = resolver;
    }

    public string Name => "find";

    public string Description =>
        "Find files by glob pattern in the virtual workspace (/skills, /lore, /work). " +
        "Supports '**' across directories, '*' within a segment, '?' for one character and '{a,b}' alternatives. " +
        "Returns virtual paths with a leading '/', sorted ordinally; .gitignore files are not read. " +
        "Output is truncated to 1000 entries by default.";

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
        var pattern = BuiltinArgs.String(args, "pattern");
        if (string.IsNullOrEmpty(pattern))
        {
            pattern = "*";
        }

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
        return Task.Run(() => Find(vp, pattern, path, requestedLimit), ct);
    }

    /// <summary>枚举 → 过滤 → 去重 → 排序 → 截断 → 拼文本（在 <see cref="Task.Run{TResult}(Func{TResult}, CancellationToken)"/> 内执行）。</summary>
    private AgentToolResult Find(VirtualWorkspacePath vp, string pattern, string? path, int limit)
    {
        var entries = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (vp.IsRoot)
        {
            foreach (var segment in Segments)
            {
                foreach (var root in _resolver.RootsFor(segment))
                {
                    AddDirectoryEntries(entries, seen, segment, root, root, pattern);
                }
            }
        }
        else
        {
            var anyExists = false;
            foreach (var root in _resolver.RootsFor(vp.Segment))
            {
                var physical = _resolver.TryGetPhysical(vp, root);
                if (physical is null)
                {
                    continue;
                }

                if (File.Exists(physical))
                {
                    // 命中物理文件：只判它一个（rel = 段内相对路径），display = 虚拟全路径。
                    anyExists = true;
                    var display = vp.Display;
                    if (seen.Add(display) && GlobMatcher.IsMatch(pattern, vp.Relative))
                    {
                        entries.Add(display);
                    }
                }
                else if (Directory.Exists(physical))
                {
                    anyExists = true;
                    AddDirectoryEntries(entries, seen, vp.Segment, physical, root, pattern);
                }
            }

            if (!anyExists)
            {
                // /work 段根的物理目录在首次 write 前不存在 → 空列表语义（同 ls）；其余资源路径 → not found。
                if (vp.IsSegmentRoot && string.Equals(vp.Segment, WorkspacePathResolver.Work, StringComparison.Ordinal))
                {
                    return BuiltinResults.Text(string.Empty);
                }

                return BuiltinResults.Error("not found: " + path);
            }
        }

        entries.Sort(StringComparer.Ordinal);

        var total = entries.Count;
        var shown = total < limit ? total : limit;
        var lines = new string[shown];
        for (var i = 0; i < shown; i++)
        {
            lines[i] = entries[i];
        }

        var text = string.Join("\n", lines);
        if (shown < total)
        {
            text += "\n[truncated: " + shown + " of " + total + " entries]";
        }

        return BuiltinResults.Text(text);
    }

    /// <summary>递归枚举 <paramref name="directory"/> 下所有文件，按 <paramref name="pattern"/> 过滤后收 <c>display</c> 进 <paramref name="entries"/>。</summary>
    private static void AddDirectoryEntries(
        List<string> entries,
        HashSet<string> seen,
        string segment,
        string directory,
        string root,
        string pattern)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            var rel = ToSlash(Path.GetRelativePath(root, file));
            var display = "/" + segment + "/" + rel;
            if (!seen.Add(display))
            {
                // 多根去重：同一虚拟路径首见先得（按 Roots 声明序）。
                continue;
            }

            if (GlobMatcher.IsMatch(pattern, rel))
            {
                entries.Add(display);
            }
        }
    }

    private static string ToSlash(string path) => path.Replace('\\', '/');

    private static JsonObject BuildParameters() => new JsonObject
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["pattern"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Glob pattern to match files against, e.g. *.md or **/*.cs (default: *)",
            },
            ["path"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Directory or file to search under: /skills, /lore, /work or a subpath (default: /)",
            },
            ["limit"] = new JsonObject
            {
                ["type"] = "integer",
                ["description"] = "Maximum number of entries to return (default: 1000)",
            },
        },
        ["required"] = new JsonArray(),
    };
}
