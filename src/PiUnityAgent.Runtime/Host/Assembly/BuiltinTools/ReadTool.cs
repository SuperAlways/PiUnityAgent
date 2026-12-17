using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly.BuiltinTools;

/// <summary>内置只读工具 <c>read</c>（P6 spec §4.4）：读 <c>/skills</c> / <c>/lore</c> / <c>/work</c> 下的文本或图片，或 <c>artifact://&lt;id&gt;</c>。</summary>
/// <remarks>
/// <para><b>三条路径</b>：① <c>artifact://</c> 前缀（Ordinal）先判——不参与虚拟根越界校验、不读盘，查 <see cref="IArtifactStore"/>
/// 后走与文本相同的切片 / 截断；② 其余走 <see cref="WorkspacePathResolver"/>，对 <c>RootsFor(Segment)</c> 按序找第一个存在的物理文件；
/// ③ 读到 bytes 后先 <see cref="ImageSniffer.SniffImageMime"/>（图片 → 文本块 + <see cref="ImageContent"/>），再
/// <see cref="ImageSniffer.LooksBinary"/>（拒绝 MZ / ZIP / PDF / NUL 字节），最后按 UTF-8 文本切行。</para>
/// <para><b>双限截断</b>：对切片后的行调 <see cref="Truncate.Head"/>（2000 行 / 50 KB）；被 Head 截断 → 追加
/// <c>[truncated: &lt;shown&gt; of &lt;N&gt; lines]</c> + 续读提示；仅被 <c>limit</c> 截断 → 追加
/// <c>[&lt;remaining&gt; more lines in file. Use offset=&lt;next&gt; to continue.]</c>。</para>
/// <para><b>IO 不占主线程</b>：找物理文件 + <see cref="File.ReadAllBytes(string)"/> 整个包在 <see cref="Task.Run{TResult}(Func{TResult}, CancellationToken)"/> 里。
/// 可恢复错误一律作为 <see cref="AgentToolResult"/>（<c>IsError = true</c>）返回，不抛。</para>
/// </remarks>
internal sealed class ReadTool : ITool
{
    private const string ArtifactScheme = "artifact://";

    private readonly WorkspacePathResolver _resolver;
    private readonly IArtifactStore _artifacts;

    internal ReadTool(WorkspacePathResolver resolver, IArtifactStore artifacts)
    {
        _resolver = resolver;
        _artifacts = artifacts;
    }

    public string Name => "read";

    public string Description =>
        "Read a text or image file from the virtual workspace (/skills, /lore, /work) or from an artifact (artifact://<id>). " +
        "Supports a 1-indexed line offset and a line limit; text output is capped at 2000 lines or 50 KB.";

    public JsonObject Parameters { get; } = BuildParameters();

    public SideEffectKind SideEffect => SideEffectKind.Idempotent;

    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

    public JsonNode? PrepareArguments(JsonObject raw) => null;

    public async Task<AgentToolResult> ExecuteAsync(
        ToolInvocation invocation,
        IToolContext ctx,
        CancellationToken ct)
    {
        var args = invocation.Arguments;
        var path = BuiltinArgs.String(args, "path");
        if (path is null)
        {
            return BuiltinResults.Error("path is required");
        }

        var offset = BuiltinArgs.Int(args, "offset") ?? 1;
        if (offset < 1)
        {
            offset = 1;
        }

        var limit = BuiltinArgs.Int(args, "limit");

        return path.StartsWith(ArtifactScheme, StringComparison.Ordinal)
            ? await ReadArtifactAsync(path, offset, limit, ct).ConfigureAwait(false)
            : await ReadFileAsync(path, offset, limit, ct).ConfigureAwait(false);
    }

    private async Task<AgentToolResult> ReadArtifactAsync(string path, int offset, int? limit, CancellationToken ct)
    {
        var id = path.Substring(ArtifactScheme.Length);
        if (_artifacts.TryGetMeta(id) is null)
        {
            return BuiltinResults.Error("artifact not found or evicted: " + id);
        }

        // 全量收集后走与文本相同的切片 / 截断（不参与虚拟根越界校验）。
        var lines = new List<string>();
        await foreach (var line in _artifacts.ReadAsync(id, 0, 0, ct).ConfigureAwait(false))
        {
            lines.Add(line);
        }

        return Slice(lines, lines.Count, offset, limit);
    }

    private async Task<AgentToolResult> ReadFileAsync(string path, int offset, int? limit, CancellationToken ct)
    {
        if (!_resolver.TryResolve(path, out var vp))
        {
            return BuiltinResults.Error(WorkspacePathResolver.OutOfRootMessage);
        }

        if (vp.IsRoot || vp.IsSegmentRoot)
        {
            return BuiltinResults.Error("not found: " + path);
        }

        // 找第一个存在的物理文件 + 读全量字节都在线程池上做（不占主线程）；找不到 → null。
        var bytes = await Task.Run<byte[]?>(() =>
        {
            foreach (var root in _resolver.RootsFor(vp.Segment))
            {
                var physical = _resolver.TryGetPhysical(vp, root);
                if (physical is not null && File.Exists(physical))
                {
                    return File.ReadAllBytes(physical);
                }
            }

            return null;
        }, ct).ConfigureAwait(false);

        if (bytes is null)
        {
            return BuiltinResults.Error("not found: " + path);
        }

        // 先图片（扩展名 + magic）：BMP 等图片字节可能含 NUL，不能被 LooksBinary 抢先判成二进制。
        var mime = ImageSniffer.SniffImageMime(path, bytes);
        if (mime is not null)
        {
            if (bytes.Length > ImageSniffer.MaxImageBytes)
            {
                return BuiltinResults.Error("image exceeds 5 MB provider limit");
            }

            return BuiltinResults.Blocks(
                new TextContent { Text = "Read image file [" + mime + "]" },
                new ImageContent { Data = Convert.ToBase64String(bytes), MimeType = mime });
        }

        if (ImageSniffer.LooksBinary(bytes))
        {
            return BuiltinResults.Error("binary file, not readable as text");
        }

        // 按 '\n' 切行；尾随换行产生的末尾空串不算一行。
        var split = Encoding.UTF8.GetString(bytes).Split('\n');
        var total = split.Length;
        if (total > 0 && split[total - 1].Length == 0)
        {
            total--;
        }

        return Slice(split, total, offset, limit);
    }

    /// <summary>文本 / artifact 共用的切片与截断：越界校验 → offset/limit 切片 → <see cref="Truncate.Head"/> → 续读提示。</summary>
    /// <param name="lines">行数组（可能有尾部未用的元素）。</param>
    /// <param name="total">有效总行数（<c>lines[0 .. total]</c>）。</param>
    /// <param name="offset">已归一到 ≥ 1 的 1-indexed 起始行号。</param>
    /// <param name="limit">行数上限；<c>null</c> 或 <c>&lt;= 0</c> = 不限。</param>
    private static AgentToolResult Slice(IReadOnlyList<string> lines, int total, int offset, int? limit)
    {
        if (offset > total)
        {
            return BuiltinResults.Error("Offset " + offset + " is beyond end of file (" + total + " lines total)");
        }

        var start = offset - 1;
        var remaining = total - start;
        var take = limit is > 0 && limit.Value < remaining ? limit.Value : remaining;
        var selected = new List<string>(take);
        for (var i = 0; i < take; i++)
        {
            selected.Add(lines[start + i]);
        }

        var head = Truncate.Head(selected);
        var body = head.Text;
        if (head.Truncated)
        {
            body += "\n\n[truncated: " + head.ShownLines + " of " + selected.Count + " lines]\nUse offset="
                + (offset + head.ShownLines) + " to continue.";
        }
        else if (limit is > 0 && selected.Count < remaining)
        {
            body += "\n\n[" + (remaining - selected.Count) + " more lines in file. Use offset="
                + (offset + selected.Count) + " to continue.]";
        }

        return BuiltinResults.Text(body);
    }

    private static JsonObject BuildParameters() => new JsonObject
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["path"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Path to read: /skills/..., /lore/..., /work/... or artifact://<id>",
            },
            ["offset"] = new JsonObject
            {
                ["type"] = "integer",
                ["description"] = "Line number to start reading from (1-indexed)",
            },
            ["limit"] = new JsonObject
            {
                ["type"] = "integer",
                ["description"] = "Maximum number of lines to read",
            },
        },
        ["required"] = new JsonArray("path"),
    };
}
