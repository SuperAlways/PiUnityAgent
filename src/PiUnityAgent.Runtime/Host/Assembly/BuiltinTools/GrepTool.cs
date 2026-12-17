using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly.BuiltinTools;

/// <summary>内置只读工具 <c>grep</c>（P6 spec §4.6）：在虚拟工作区（<c>/skills</c> / <c>/lore</c> / <c>/work</c>）内按行搜正则 / 字面量。</summary>
/// <remarks>
/// <para><b>参数</b>：<c>pattern</c> 必填（缺 → <c>pattern is required</c>）；<c>path</c> 缺省 = 根；<c>glob</c> 可空；
/// <c>ignoreCase</c> / <c>literal</c> 缺省 <c>false</c>；<c>context</c> 缺省 0（<c>&lt; 0</c> 当 0）；<c>limit</c> 缺省 100（<c>&lt;= 0</c> 当 100）。</para>
/// <para><b>正则</b>：<see cref="Regex"/> 带 <see cref="RegexOptions.CultureInvariant"/> 与 1s 超时；坏正则（构造期
/// <see cref="ArgumentException"/>）→ <c>invalid pattern: &lt;message&gt;</c>；匹配期 <see cref="RegexMatchTimeoutException"/>
/// → <c>pattern timed out after 1s; try a simpler pattern</c>；<c>literal</c> 时先 <see cref="Regex.Escape"/>。</para>
/// <para><b>搜索范围</b>：<see cref="WorkspacePathResolver.TryResolve"/> 失败 → <see cref="WorkspacePathResolver.OutOfRootMessage"/>；
/// 根 → 三段（skills → lore → work）各根递归；目录 / 段根 → 各根下递归（不存在的根跳过）；物理路径是文件 → 只搜该文件。
/// 递归枚举 <c>Directory.EnumerateFiles(dir, "*", AllDirectories)</c>；display = <c>/</c> + 段 + <c>/</c> + 段内相对路径（<c>/</c> 分隔），
/// 多根同 display 去重先到先得；候选按 display <see cref="StringComparer.Ordinal"/> 排序。</para>
/// <para><b>过滤</b>：读 bytes → <see cref="ImageSniffer.LooksBinary"/> 跳过二进制；按 UTF-8 切行（同 <c>read</c>：<c>'\n'</c> 切分、尾随空串不算一行）；
/// <c>glob</c> 非空时用段内相对路径匹配 <see cref="GlobMatcher.IsMatch"/>。</para>
/// <para><b>输出</b>：match 行 <c>display:lineNo: text</c>、context 行 <c>display-lineNo- text</c>（1-indexed，文本经
/// <see cref="Truncate.CutLine"/> 截 500 字符）；按文件 display Ordinal、文件内行号升序；每个 match 前后各最多 <c>context</c> 行（去重升序）。
/// match 数达到 <c>limit</c> 即停并追加 <c>\n[&lt;limit&gt; matches limit reached]</c>；零匹配 → 空文本。</para>
/// <para><b>IO 不占主线程</b>：枚举 / 读文件 / 匹配整个包在 <see cref="Task.Run{TResult}(Func{TResult}, CancellationToken)"/> 里。
/// 可恢复错误一律作为 <see cref="AgentToolResult"/>（<c>IsError = true</c>）返回，不抛。</para>
/// </remarks>
internal sealed class GrepTool : ITool
{
    /// <summary><c>limit</c> 缺省（及 <c>null</c> / <c>&lt;= 0</c>）时的 match 上限。</summary>
    internal const int DefaultLimit = 100;

    /// <summary>单次正则匹配的超时（spec §4.6：1s <c>matchTimeout</c>）。</summary>
    internal static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    // 根的三段，按 spec §4.1 声明序：skills → lore → work。
    private static readonly string[] Segments =
    {
        WorkspacePathResolver.Skills,
        WorkspacePathResolver.Lore,
        WorkspacePathResolver.Work,
    };

    private readonly WorkspacePathResolver _resolver;

    internal GrepTool(WorkspacePathResolver resolver)
    {
        _resolver = resolver;
    }

    public string Name => "grep";

    public string Description =>
        "Search file contents in the virtual workspace (/skills, /lore, /work) with a regular expression or a literal string. " +
        "Returns matches as 'path:line: text' (1-indexed) and optional context lines as 'path-line- text'. " +
        "Supports glob filtering, case-insensitive and literal modes, a 1 second regex timeout, skips binary files, " +
        "truncates long lines to 500 characters and stops after 100 matches by default.";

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
        if (pattern is null)
        {
            return Task.FromResult(BuiltinResults.Error("pattern is required"));
        }

        var path = BuiltinArgs.String(args, "path");
        if (!_resolver.TryResolve(path, out var vp))
        {
            return Task.FromResult(BuiltinResults.Error(WorkspacePathResolver.OutOfRootMessage));
        }

        var glob = BuiltinArgs.String(args, "glob");
        var ignoreCase = BuiltinArgs.Bool(args, "ignoreCase", false);
        var literal = BuiltinArgs.Bool(args, "literal", false);
        var context = BuiltinArgs.Int(args, "context") ?? 0;
        if (context < 0)
        {
            context = 0;
        }

        var limit = BuiltinArgs.Int(args, "limit") ?? DefaultLimit;
        if (limit <= 0)
        {
            limit = DefaultLimit;
        }

        Regex regex;
        try
        {
            var options = (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None)
                | RegexOptions.CultureInvariant;
            regex = new Regex(literal ? Regex.Escape(pattern) : pattern, options, MatchTimeout);
        }
        catch (ArgumentException ex)
        {
            // 坏正则：可恢复错误，不给模型挖坑（不让异常走 tool_execution_failed）。
            return Task.FromResult(BuiltinResults.Error("invalid pattern: " + ex.Message));
        }

        return Task.Run(() => Search(regex, vp, glob, context, limit), ct);
    }

    /// <summary>枚举候选 → 排序 → 逐文件匹配 → 组装输出（在 <see cref="Task.Run{TResult}(Func{TResult}, CancellationToken)"/> 内执行）。</summary>
    private AgentToolResult Search(Regex regex, VirtualWorkspacePath vp, string? glob, int context, int limit)
    {
        try
        {
            var candidates = CollectCandidates(vp, glob);
            var output = new List<string>();
            var total = 0;

            foreach (var candidate in candidates)
            {
                var bytes = File.ReadAllBytes(candidate.Physical);
                if (ImageSniffer.LooksBinary(bytes))
                {
                    continue;
                }

                // 按 '\n' 切行；尾随换行产生的末尾空串不算一行（同 read）。
                var split = Encoding.UTF8.GetString(bytes).Split('\n');
                var lineCount = split.Length;
                if (lineCount > 0 && split[lineCount - 1].Length == 0)
                {
                    lineCount--;
                }

                // 找 match 行（0-based），收满 limit 即停。
                var matchIndexes = new List<int>();
                for (var i = 0; i < lineCount; i++)
                {
                    if (regex.IsMatch(split[i]))
                    {
                        matchIndexes.Add(i);
                        total++;
                        if (total >= limit)
                        {
                            break;
                        }
                    }
                }

                if (matchIndexes.Count == 0)
                {
                    continue;
                }

                AppendFileOutput(output, candidate.Display, split, lineCount, matchIndexes, context);

                if (total >= limit)
                {
                    break;
                }
            }

            if (total == 0)
            {
                return BuiltinResults.Text(string.Empty);
            }

            var text = string.Join("\n", output);
            if (total >= limit)
            {
                // 简化定义：只要 match 数达到 limit 就追加提示（不区分是否真的还有更多）。
                text += "\n[" + limit + " matches limit reached]";
            }

            return BuiltinResults.Text(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return BuiltinResults.Error("pattern timed out after 1s; try a simpler pattern");
        }
    }

    /// <summary>把单个文件的 match 行与 context 行按行号升序拼入 <paramref name="output"/>（context 跨 match 重叠只出一次）。</summary>
    private static void AppendFileOutput(
        List<string> output,
        string display,
        string[] split,
        int lineCount,
        List<int> matchIndexes,
        int context)
    {
        var isMatch = new bool[lineCount];
        foreach (var index in matchIndexes)
        {
            isMatch[index] = true;
        }

        var included = new SortedSet<int>();
        foreach (var index in matchIndexes)
        {
            var from = context > index ? 0 : index - context;
            var to = index + context;
            if (to >= lineCount)
            {
                to = lineCount - 1;
            }

            for (var i = from; i <= to; i++)
            {
                included.Add(i);
            }
        }

        foreach (var index in included)
        {
            var lineNo = index + 1;
            var line = Truncate.CutLine(split[index]);
            output.Add(isMatch[index]
                ? display + ":" + lineNo + ": " + line
                : display + "-" + lineNo + "- " + line);
        }
    }

    /// <summary>枚举搜索范围内的候选文件：display（虚拟全路径）+ 物理路径；多根同 display 先到先得，按 display Ordinal 排序。</summary>
    private List<Candidate> CollectCandidates(VirtualWorkspacePath vp, string? glob)
    {
        var candidates = new List<Candidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (vp.IsRoot)
        {
            // 根：三段全搜（skills → lore → work）。
            foreach (var segment in Segments)
            {
                foreach (var root in _resolver.RootsFor(segment))
                {
                    AddDirectoryCandidates(candidates, seen, segment, root, root, glob);
                }
            }
        }
        else
        {
            foreach (var root in _resolver.RootsFor(vp.Segment))
            {
                var physical = _resolver.TryGetPhysical(vp, root);
                if (physical is null)
                {
                    continue;
                }

                if (File.Exists(physical))
                {
                    // 命中物理文件：只搜那一个，display = 虚拟全路径。
                    var display = vp.Display;
                    if (seen.Add(display) && MatchesGlob(glob, vp.Relative))
                    {
                        candidates.Add(new Candidate(physical, display));
                    }
                }
                else
                {
                    AddDirectoryCandidates(candidates, seen, vp.Segment, physical, root, glob);
                }
            }
        }

        candidates.Sort((left, right) => string.CompareOrdinal(left.Display, right.Display));
        return candidates;
    }

    /// <summary>递归枚举 <paramref name="root"/> 下所有文件，<c>display = "/" + segment + "/" + 相对该根的 '/' 路径</c>。</summary>
    private static void AddDirectoryCandidates(
        List<Candidate> candidates,
        HashSet<string> seen,
        string segment,
        string directory,
        string root,
        string? glob)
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

            if (!MatchesGlob(glob, rel))
            {
                continue;
            }

            candidates.Add(new Candidate(file, display));
        }
    }

    private static bool MatchesGlob(string? glob, string relativePath)
        => string.IsNullOrEmpty(glob) || GlobMatcher.IsMatch(glob, relativePath);

    private static string ToSlash(string path) => path.Replace('\\', '/');

    private static JsonObject BuildParameters() => new JsonObject
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["pattern"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Regular expression (or literal string when literal is true) to search for",
            },
            ["path"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "File or directory to search: /skills, /lore, /work or a subpath (default: /)",
            },
            ["glob"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Glob pattern to filter files (e.g. *.md, **/*.cs)",
            },
            ["ignoreCase"] = new JsonObject
            {
                ["type"] = "boolean",
                ["description"] = "Case-insensitive search (default: false)",
            },
            ["literal"] = new JsonObject
            {
                ["type"] = "boolean",
                ["description"] = "Treat pattern as a literal string instead of a regular expression (default: false)",
            },
            ["context"] = new JsonObject
            {
                ["type"] = "integer",
                ["description"] = "Number of lines of context before and after each match (default: 0)",
            },
            ["limit"] = new JsonObject
            {
                ["type"] = "integer",
                ["description"] = "Maximum number of matches to return (default: 100)",
            },
        },
        ["required"] = new JsonArray("pattern"),
    };

    private readonly struct Candidate
    {
        internal Candidate(string physical, string display)
        {
            Physical = physical;
            Display = display;
        }

        internal string Physical { get; }

        internal string Display { get; }
    }
}
