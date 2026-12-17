using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Host.Assembly;

namespace PiUnityAgent.Runtime.Host;

// 会话轮转（P6 spec §4.12 / NOTE #22）：主档超过阈值先归档并校验，确认归档完整后才删主档、换新段。
// 四条不能改错的规则：
//  ① **先归档、校验、再删主档**：归档写坏 / 读回不一致 → 删残留归档、主档原样（返回 false）；
//     删主档失败 → 归档保留、主档仍在（返回 false）。任何一步失败都不阻断会话打开。
//  ② **归档命名**：<name>.<n>.archive.jsonl，n 从 1 起取第一个盘上不存在的；n 越小越旧（k.1 是最早归档的那一段）。
//  ③ **阈值是 static 可改字段**：单测会临时改小（SessionRotationTests 放 [Collection(DisableParallelization = true)] 并 finally 还原）。
//  ④ **进程级串行**：SessionHost 调 RotateIfNeededAsync 前先拿 Gate（轮转读写主档与归档，不能两个会话同时改同一份命名）。

/// <summary>会话轮转（先归档校验后删主档）与 64 MB 健康提示（P6 spec §4.12）。</summary>
/// <remarks>
/// <para><b>为什么在 Host 层</b>：轮转要用到 <see cref="IWorkspaceRootSource"/> 的物理根（<c>workspaceRoot</c>）
/// 与 <see cref="IFileStore"/> 的整份写 / 删 / 列目录，且与 <c>SessionHost</c> 的装配时序绑定；<c>SessionFacts</c>
/// 只暴露 <see cref="SessionFacts.ResetAfterRotation"/> 与 <see cref="SessionFacts.Store"/>，不认识物理路径。</para>
/// <para><b>测试事项</b>：<see cref="RotationThresholdBytes"/> / <see cref="WarnThresholdBytes"/> 是进程级可变静态字段；
/// 改它们的测试必须与其它测试隔离并行（本仓是 xUnit 的 <c>[Collection(DisableParallelization = true)]</c>），并在
/// <c>finally</c> 里还原默认值（<c>32L * 1024 * 1024</c> / <c>64L * 1024 * 1024</c>）。</para>
/// </remarks>
internal static class SessionRotation
{
    /// <summary>主档超过这个字节数才轮转（<c>&lt;=</c> 不轮转）。测试可改——见类型 remarks 的隔离要求。</summary>
    internal static long RotationThresholdBytes = 32L * 1024 * 1024;

    /// <summary>主档超过这个字节数时健康报告 / 诊断给出提示（<c>&lt;=</c> 不提示）。测试可改——见类型 remarks 的隔离要求。</summary>
    internal static long WarnThresholdBytes = 64L * 1024 * 1024;

    /// <summary>进程级轮转门：<see cref="SessionHost"/> 在调 <see cref="RotateIfNeededAsync(string, IFileStore, SessionFacts, CancellationToken)"/> 前拿它，调完释放。</summary>
    internal static readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);

    /// <summary>用默认阈值（<see cref="RotationThresholdBytes"/>）检查并在必要时轮转。</summary>
    internal static Task<bool> RotateIfNeededAsync(
        string workspaceRoot, IFileStore files, SessionFacts facts, CancellationToken ct)
        => RotateIfNeededAsync(workspaceRoot, files, facts, RotationThresholdBytes, ct);

    /// <summary>以 <paramref name="thresholdBytes"/> 为阈值检查并在必要时轮转（小阈值单测入口）。</summary>
    /// <param name="workspaceRoot">存档根（物理路径，<see cref="IFileStore"/> 相对路径的 0）。</param>
    /// <param name="files">文件端口（写归档 / 读回校验 / 清理）。</param>
    /// <param name="facts">会话事实底座：主档位置取 <see cref="SessionFacts.Store"/>；成功换段调 <see cref="SessionFacts.ResetAfterRotation"/>。</param>
    /// <param name="thresholdBytes">阈值：主档长度 <c>&lt;=</c> 它时不轮转。</param>
    /// <param name="ct">取消。取消异常照常上抛（调用方决定对取消的处置）；其它异常一律吞掉并返回 <c>false</c>（不阻断打开）。</param>
    /// <returns><c>true</c> = 已归档且换到新段；<c>false</c> = 没轮转 / 失败（主档与索引保持原样）。</returns>
    internal static async Task<bool> RotateIfNeededAsync(
        string workspaceRoot, IFileStore files, SessionFacts facts, long thresholdBytes, CancellationToken ct)
    {
        if (workspaceRoot is null) throw new ArgumentNullException(nameof(workspaceRoot));

        var location = facts.Store?.Location;
        if (files is null || string.IsNullOrEmpty(location)) return false;

        var fullPath = Path.Combine(workspaceRoot, location!.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(fullPath)) return false;
        if (new FileInfo(fullPath).Length <= thresholdBytes) return false;

        // 归档相对路径：同目录下 <stem>.<n>.archive.jsonl（n 从 1 起第一个不存在的）。
        var slash = location.LastIndexOf('/');
        var dir = slash >= 0 ? location.Substring(0, slash) : string.Empty;
        var fileName = slash >= 0 ? location.Substring(slash + 1) : location;
        var stem = fileName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
            ? fileName.Substring(0, fileName.Length - ".jsonl".Length)
            : fileName;

        string? archiveRel = null;
        var mainDeleted = false;
        try
        {
            for (var n = 1; ; n++)
            {
                var candidate = (dir.Length == 0 ? string.Empty : dir + "/") + stem + "." + n + ".archive.jsonl";
                if (!await files.ExistsAsync(candidate, ct).ConfigureAwait(false))
                {
                    archiveRel = candidate;
                    break;
                }
            }

            var src = await files.ReadAllTextAsync(location, ct).ConfigureAwait(false);
            if (src is null)
            {
                facts.ReportDiagnostic("会话轮转失败：读取主档失败");
                return false;
            }

            await files.WriteAllTextAsync(archiveRel, src, ct).ConfigureAwait(false);

            // 校验：读回归档，行数一致且首行是合法 header 才算写成功（不完整的归档不许换段）。
            var back = await files.ReadAllTextAsync(archiveRel, ct).ConfigureAwait(false);
            if (!ArchiveMatchesSource(src, back))
            {
                await TryDeleteArchiveAsync(files, archiveRel).ConfigureAwait(false);
                facts.ReportDiagnostic("会话轮转失败：归档校验失败");
                return false;   // 主文件未动
            }

            try
            {
                await facts.Store!.DeleteAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;   // 外层 catch 负责清归档并原样上抛
            }
            catch
            {
                facts.ReportDiagnostic("会话轮转失败：删除主档失败");
                return false;   // 删主档失败：归档保留、主文件仍在
            }

            mainDeleted = true;
            facts.ResetAfterRotation();
            return true;
        }
        catch (OperationCanceledException)
        {
            if (!mainDeleted && archiveRel is not null)
                await TryDeleteArchiveAsync(files, archiveRel).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            if (!mainDeleted && archiveRel is not null)
                await TryDeleteArchiveAsync(files, archiveRel).ConfigureAwait(false);
            facts.ReportDiagnostic("会话轮转失败：异常：" + ex.GetType().Name);
            return false;   // 不阻断打开（spec §4.12-4）；失败记诊断（只记类型名，不记正文）
        }
    }

    /// <summary>主档超过 <see cref="WarnThresholdBytes"/>（或显式 <paramref name="warnThresholdBytes"/>）时的健康 / 诊断提示片段。</summary>
    /// <param name="workspaceRoot">存档根；<c>null</c> / 空 → 没有物理工作区，无提示。</param>
    /// <param name="facts">会话事实底座（主档路径取 <see cref="SessionFacts.Store"/> 的 Location）。</param>
    /// <param name="warnThresholdBytes">显式阈值（字节）；<c>null</c> 用 <see cref="WarnThresholdBytes"/>。</param>
    /// <returns>提示文案；不需要提示（根为空 / 没有路径 / 文件不存在 / 未超阈值）返回 <c>null</c>。</returns>
    internal static string? SessionFileSizeWarning(string? workspaceRoot, SessionFacts facts, long? warnThresholdBytes = null)
    {
        if (string.IsNullOrEmpty(workspaceRoot)) return null;

        var location = facts.Store?.Location;
        if (string.IsNullOrEmpty(location)) return null;

        var fullPath = Path.Combine(workspaceRoot!, location!.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(fullPath)) return null;

        var length = new FileInfo(fullPath).Length;
        var threshold = warnThresholdBytes ?? WarnThresholdBytes;
        if (length <= threshold) return null;

        return "session file is " + (length / (1024 * 1024)) + " MB (exceeds 64 MB; rotation pending)";
    }

    /// <summary>归档读回是否与源一致：忽略末尾空行后行数相等，且源 / 归档首行都是合法 <see cref="SessionHeader"/>。</summary>
    private static bool ArchiveMatchesSource(string source, string? archive)
    {
        if (archive is null) return false;

        var sourceLines = SplitLines(source);
        var archiveLines = SplitLines(archive);
        if (sourceLines.Count == 0 || sourceLines.Count != archiveLines.Count) return false;

        return EntrySerializer.TryDeserialize(sourceLines[0], out _) is SessionHeader
            && EntrySerializer.TryDeserialize(archiveLines[0], out _) is SessionHeader;
    }

    /// <summary>按 <c>\n</c> 切行并忽略末尾空行（只用于行数与首行校验；不保留行内容做其它用途）。</summary>
    private static List<string> SplitLines(string text)
    {
        var raw = text.Split('\n');
        var count = raw.Length;
        while (count > 0 && raw[count - 1].Length == 0) count--;

        var lines = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            var line = raw[i];
            if (line.Length > 0 && line[line.Length - 1] == '\r') line = line.Substring(0, line.Length - 1);
            lines.Add(line);
        }

        return lines;
    }

    /// <summary>尽力删归档：清理失败不改变返回值，也不掩盖原始失败（用 <see cref="CancellationToken.None"/> 保证清理不被取消打断）。</summary>
    private static async Task TryDeleteArchiveAsync(IFileStore files, string archiveRel)
    {
        try
        {
            await files.DeleteAsync(archiveRel, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // 尽力清理残留归档。
        }
    }
}
