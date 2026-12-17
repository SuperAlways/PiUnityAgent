using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Runtime.Host;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>P6 测试用真磁盘 <see cref="IFileStore"/> 最小替身：所有路径相对构造时给的根目录（<see cref="TempWorkspace.Root"/>）。</summary>
/// <remarks>
/// <para><b>语义照 <c>RootedFileStore</c></b>（<c>src/PiUnityAgent.Hosts/RootedFileStore.cs</c> 的同名成员）：
/// 路径 <c>null</c> → <see cref="ArgumentNullException"/>；空串只在 <see cref="ListFilesAsync"/> 的目录参数合法（= 根）；
/// 绝对路径 / 盘符 / 任一段 <c>..</c> → <see cref="ArgumentException"/>；返回的相对路径统一 <c>/</c> 分隔；
/// <see cref="ListFilesAsync"/> 只列一层、<see cref="StringComparer.Ordinal"/> 排序。</para>
/// <para><b>非 sealed + <see cref="WriteAllTextAsync"/> virtual</b>：测试可以在子类里注入写坏（如
/// <c>CorruptingFileStore</c> 少写一行验证轮转校验失败）。其余成员不做 IO 线程调度，直接同步包裹
/// （测试是单线程顺序调用；读写用 UTF-8 无 BOM 与 <c>RootedFileStore</c> 同口径）。</para>
/// </remarks>
public class DiskFileStore : IFileStore
{
    // UTF-8 无 BOM：与 RootedFileStore 同口径（读回原样）。
    private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

    private static readonly char[] PathSeparators = { '/', '\\' };

    private readonly object _gate = new object();

    /// <summary>以 <paramref name="root"/> 为存档根建一个真磁盘 store（目录不存在时由写操作按需创建）。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="root"/> 为 <c>null</c>。</exception>
    /// <exception cref="ArgumentException"><paramref name="root"/> 为空串。</exception>
    public DiskFileStore(string root)
    {
        if (root is null) throw new ArgumentNullException(nameof(root));
        if (root.Length == 0) throw new ArgumentException("存档根目录不能为空", nameof(root));

        RootDirectory = Path.GetFullPath(root);
    }

    /// <summary>存档根的绝对路径（<see cref="Path.GetFullPath(string)"/> 口径）。</summary>
    public string RootDirectory { get; }

    /// <inheritdoc />
    public Task<bool> ExistsAsync(string relativePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = NormalizeKey(relativePath, nameof(relativePath), allowEmpty: false);
        return Task.FromResult(File.Exists(ToFullPath(key)));
    }

    /// <inheritdoc />
    public Task<string?> ReadAllTextAsync(string relativePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = NormalizeKey(relativePath, nameof(relativePath), allowEmpty: false);
        var full = ToFullPath(key);
        if (!File.Exists(full)) return Task.FromResult<string?>(null);
        return Task.FromResult<string?>(File.ReadAllText(full, Utf8NoBom));
    }

    /// <inheritdoc />
    public Task AppendLineAsync(string relativePath, string line, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = NormalizeKey(relativePath, nameof(relativePath), allowEmpty: false);
        if (line is null) throw new ArgumentNullException(nameof(line));

        var full = ToFullPath(key);
        EnsureParentDirectory(full);
        lock (_gate)
        {
            var bytes = Utf8NoBom.GetBytes(line + "\n");
            using (var fs = new FileStream(full, FileMode.Append, FileAccess.Write, FileShare.Read))
            {
                fs.Write(bytes, 0, bytes.Length);
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task FlushAsync(string relativePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = NormalizeKey(relativePath, nameof(relativePath), allowEmpty: false);
        var full = ToFullPath(key);
        lock (_gate)
        {
            if (!File.Exists(full)) return Task.CompletedTask;
            using (var fs = new FileStream(full, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                fs.Flush(true);
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public virtual Task WriteAllTextAsync(string relativePath, string content, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = NormalizeKey(relativePath, nameof(relativePath), allowEmpty: false);
        if (content is null) throw new ArgumentNullException(nameof(content));

        var full = ToFullPath(key);
        EnsureParentDirectory(full);
        lock (_gate)
        {
            File.WriteAllText(full, content, Utf8NoBom);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> ListFilesAsync(string relativeDir, string searchPattern, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var dirKey = NormalizeKey(relativeDir, nameof(relativeDir), allowEmpty: true);
        var pattern = searchPattern ?? "*";

        var dirFull = ToFullPath(dirKey);
        if (!Directory.Exists(dirFull)) return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

        var result = new List<string>();
        foreach (var file in Directory.EnumerateFiles(dirFull, pattern, SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(file);
            result.Add(dirKey.Length == 0 ? name : dirKey + "/" + name);
        }

        result.Sort(StringComparer.Ordinal);
        return Task.FromResult<IReadOnlyList<string>>(result);
    }

    /// <inheritdoc />
    public Task DeleteAsync(string relativePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = NormalizeKey(relativePath, nameof(relativePath), allowEmpty: false);
        var full = ToFullPath(key);
        lock (_gate)
        {
            if (File.Exists(full)) File.Delete(full);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public IAsyncEnumerable<string> ReadLinesAsync(string relativePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = NormalizeKey(relativePath, nameof(relativePath), allowEmpty: false);
        var full = ToFullPath(key);
        return ReadLinesCoreAsync(full, ct);
    }

    private static async IAsyncEnumerable<string> ReadLinesCoreAsync(
        string full,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(full)) yield break;

        using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var reader = new StreamReader(fs, Utf8NoBom, detectEncodingFromByteOrderMarks: false))
        {
            while (true)
            {
                var line = await reader.ReadLineAsync().ConfigureAwait(false);
                if (line is null) yield break;
                ct.ThrowIfCancellationRequested();
                yield return line;
            }
        }
    }

    // 路径归一 + 防线：与 RootedFileStore.NormalizeKey 同款（返回 / 分隔的相对键；允许空串时返回 "" = 存档根）。
    private string NormalizeKey(string relativePath, string paramName, bool allowEmpty)
    {
        if (relativePath is null) throw new ArgumentNullException(paramName);
        if (relativePath.Length == 0)
        {
            if (allowEmpty) return string.Empty;
            throw new ArgumentException("路径不能为空", paramName);
        }

        if (relativePath[0] == '/' || relativePath[0] == '\\' || Path.IsPathRooted(relativePath) || IsDrivePrefixed(relativePath))
            throw new ArgumentException("路径一律相对存档根，不许绝对路径或盘符：" + relativePath, paramName);

        var segments = relativePath.Split(PathSeparators);
        var kept = new List<string>(segments.Length);
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment == ".") continue;
            if (segment == "..")
                throw new ArgumentException("路径不许含 ..（路径穿越防线）：" + relativePath, paramName);
            kept.Add(segment);
        }

        if (kept.Count == 0)
        {
            if (allowEmpty) return string.Empty;
            throw new ArgumentException("路径不能为空", paramName);
        }

        var normalized = string.Join("/", kept.ToArray());
        var full = Path.GetFullPath(Path.Combine(RootDirectory, normalized));
        if (!IsUnderRoot(full))
            throw new ArgumentException("路径越出存档根：" + relativePath, paramName);

        return normalized;
    }

    private static bool IsDrivePrefixed(string path)
        => path.Length >= 2 && path[1] == ':'
           && ((path[0] >= 'A' && path[0] <= 'Z') || (path[0] >= 'a' && path[0] <= 'z'));

    private bool IsUnderRoot(string fullPath)
    {
        if (string.Equals(fullPath, RootDirectory, StringComparison.Ordinal)) return true;
        var prefix = RootDirectory.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
            ? RootDirectory
            : RootDirectory + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(prefix, StringComparison.Ordinal);
    }

    private string ToFullPath(string key)
    {
        if (key.Length == 0) return RootDirectory;
        return Path.Combine(RootDirectory, key.Replace('/', Path.DirectorySeparatorChar));
    }

    private static void EnsureParentDirectory(string fullPath)
    {
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    }
}
