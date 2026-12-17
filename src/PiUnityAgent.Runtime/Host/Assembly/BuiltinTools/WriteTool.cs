using System;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly.BuiltinTools;

/// <summary>内置写工具 <c>write</c>（P6 spec §4.8）：整文件覆盖写入 <c>/work</c> 下的文件。</summary>
/// <remarks>
/// <para><b>只落 <c>/work</c></b>：<see cref="WorkspacePathResolver"/> 解析失败 / 写 <c>/work</c> 根（指不到具体文件）→
/// <see cref="WorkspacePathResolver.OutOfRootMessage"/>；解析成功但段不是 <c>work</c>（<c>/skills</c>、<c>/lore</c>、<c>/</c>）→
/// <c>write is only allowed under /work</c>。</para>
/// <para><b>三档配额</b>：单文件 64 KB 在进队列前由 <see cref="WorkspaceQuota.CheckSingleFile"/> 先判；
/// 总量 8 MB / 条数 500 在队列内由 <see cref="WorkspaceQuota.TryLease"/> 预占（同 <c>workRoot</c> 进程级共账）；
/// 成功落盘后 <see cref="WorkspaceQuota.QuotaLease.Commit"/>，任何早退 / 异常由 <c>finally</c> 的 <c>Dispose</c> 回滚。</para>
/// <para><b>原子写 + 降级</b>：写同目录 <c>.&lt;name&gt;.&lt;guid&gt;.tmp</c>（无 BOM UTF-8）→ 读回校验 → 已存在用
/// <see cref="File.Replace(string, string, string?)"/>、不存在用 <see cref="File.Move(string, string)"/>；
/// <c>File.Replace</c> 遇 <see cref="IOException"/> / <see cref="PlatformNotSupportedException"/> 才降级为
/// <c>File.Delete</c> + <c>File.Move</c>（降级里再抛不吞，交适配器归一 <c>tool_execution_failed</c>）→ 替换后读回确认。
/// 结果文本里的字节数 / KB / 条数都取自本次实际值与租约读数。</para>
/// <para><b>单文件队列</b>：配额预占 + 写 + 校验整段包在 <see cref="FileMutationQueue.RunAsync{T}"/> 里（同 <c>fullPath</c> FIFO）；
/// 阻塞 IO 在 <see cref="Task.Run{TResult}(Func{TResult})"/> 上跑，不占主线程。<c>ctx</c> 不使用。</para>
/// </remarks>
internal sealed class WriteTool : ITool
{
    private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly WorkspacePathResolver _resolver;

    internal WriteTool(WorkspacePathResolver resolver)
    {
        _resolver = resolver;
    }

    public string Name => "write";

    public string Description =>
        "Write text content to a file under /work (whole-file overwrite; parent directories are created). " +
        "Quotas: 64 KB per file, 8 MB total, 500 files per session.";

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

        var content = BuiltinArgs.String(args, "content");
        if (content is null)
        {
            return BuiltinResults.Error("content is required");
        }

        if (!_resolver.TryResolve(path, out var vp))
        {
            return BuiltinResults.Error(WorkspacePathResolver.OutOfRootMessage);
        }

        // 解析成功但段不是 work（含根 / 与其它段）：只允许 /work。
        if (!string.Equals(vp.Segment, WorkspacePathResolver.Work, StringComparison.Ordinal))
        {
            return BuiltinResults.Error("write is only allowed under /work");
        }

        // /work 段根：指不到具体文件。
        if (string.IsNullOrEmpty(vp.Relative))
        {
            return BuiltinResults.Error(WorkspacePathResolver.OutOfRootMessage);
        }

        var workRoot = _resolver.RootsFor(WorkspacePathResolver.Work)[0];
        var fullPath = _resolver.TryGetPhysical(vp, workRoot);
        if (fullPath is null)
        {
            return BuiltinResults.Error(WorkspacePathResolver.OutOfRootMessage);
        }

        var bytes = (long)Encoding.UTF8.GetByteCount(content);
        var singleFileError = WorkspaceQuota.CheckSingleFile(bytes);
        if (singleFileError is not null)
        {
            return BuiltinResults.Error(singleFileError);
        }

        return await FileMutationQueue.RunAsync(fullPath, async () => await Task.Run(() =>
        {
            var lease = WorkspaceQuota.For(workRoot).TryLease(fullPath, bytes, out var quotaError);
            if (lease is null)
            {
                return BuiltinResults.Error(quotaError!);
            }

            var dir = Path.GetDirectoryName(fullPath)!;
            var tmp = Path.Combine(
                dir,
                "." + Path.GetFileName(fullPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");

            try
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(tmp, content, Utf8NoBom);

                // 替换前校验：tmp 落盘内容与要写内容一致（不一致 → 旧文件未动）。
                if (File.ReadAllText(tmp, Encoding.UTF8) != content)
                {
                    return BuiltinResults.Error("write verification failed");
                }

                try
                {
                    if (File.Exists(fullPath))
                    {
                        File.Replace(tmp, fullPath, null);
                    }
                    else
                    {
                        File.Move(tmp, fullPath);
                    }
                }
                catch (Exception ex) when (ex is PlatformNotSupportedException || ex is IOException)
                {
                    // 降级（如文件系统不支持 Replace）：先删后移；这里的异常不吞，上抛给适配器。
                    if (File.Exists(fullPath))
                    {
                        File.Delete(fullPath);
                    }

                    File.Move(tmp, fullPath);
                }

                // 替换后确认：读回内容不一致 → 可恢复错误（不回滚、不备份）。
                if (File.ReadAllText(fullPath, Encoding.UTF8) != content)
                {
                    return BuiltinResults.Error("write verification failed");
                }

                lease.Commit();
                return BuiltinResults.Text(
                    "Wrote " + bytes + " bytes to " + vp.Display
                    + " (file: " + ((bytes + 1023) / 1024) + " KB / 64 KB, session: "
                    + ((lease.TotalBytesAfter + 1023) / 1024) + " KB / 8 MB, files: "
                    + lease.FileCountAfter + " / 500)");
            }
            finally
            {
                // Commit 后 Dispose 是 no-op；未 Commit 的早退 / 异常在这里回滚预占。
                lease.Dispose();
                try
                {
                    if (File.Exists(tmp))
                    {
                        File.Delete(tmp);
                    }
                }
                catch
                {
                    // 尽力清理临时文件，不掩盖原始结果 / 异常。
                }
            }
        })).ConfigureAwait(false);
    }

    private static JsonObject BuildParameters() => new JsonObject
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["path"] = new JsonObject { ["type"] = "string" },
            ["content"] = new JsonObject { ["type"] = "string" },
        },
        ["required"] = new JsonArray("path", "content"),
    };
}
