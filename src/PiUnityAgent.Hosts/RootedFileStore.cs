using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Runtime.Host;

namespace PiUnityAgent.Hosts
{
    /// <summary><see cref="IFileStore"/> 的真磁盘实现：所有路径相对同一个存档根，拒绝绝对路径 / 盘符 / <c>..</c> 穿越（spec §4.1）。</summary>
    /// <remarks>
    /// <para><b>路径口径（8 个成员统一）</b>：<c>relativePath</c> / <c>relativeDir</c> 为 <c>null</c> → <see cref="ArgumentNullException"/>；
    /// 空串只在 <see cref="ListFilesAsync"/> 的 <c>relativeDir</c> 合法（= 存档根），其余成员 → <see cref="ArgumentException"/>；
    /// 绝对路径 / 盘符 / 任一段为 <c>..</c> / 拼出的全路径越出根 → <see cref="ArgumentException"/>；合法路径归一为 <c>/</c> 分隔的相对键。</para>
    /// <para><b>写串行</b>：<see cref="AppendLineAsync"/> / <see cref="WriteAllTextAsync"/> / <see cref="FlushAsync"/> / <see cref="DeleteAsync"/>
    /// 按归一化相对键过 per-path <see cref="SemaphoreSlim"/>（同路径串行、不同路径互不阻塞）；读不加路径门。</para>
    /// <para><b>fsync</b>：<see cref="FlushAsync"/> 与 <see cref="WriteAllTextAsync"/> 调 <c>FileStream.Flush(true)</c>（穿透到物理介质）；
    /// <see cref="AppendLineAsync"/> 只关流（进 OS 缓存），真刷盘由调用方按关键条目决定（<c>23</c> §四）。</para>
    /// </remarks>
    public sealed class RootedFileStore : IFileStore
    {
        // UTF-8 无 BOM：落盘不带 0xEF 0xBB 0xBF（读回原样）。
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        private static readonly char[] PathSeparators = { '/', '\\' };

        private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates =
            new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.Ordinal);

        /// <summary>以 <paramref name="rootDirectory"/> 为存档根建一个磁盘 store（目录不存在时由写操作按需创建）。</summary>
        /// <exception cref="ArgumentNullException"><paramref name="rootDirectory"/> 为 <c>null</c>。</exception>
        /// <exception cref="ArgumentException"><paramref name="rootDirectory"/> 为空串。</exception>
        public RootedFileStore(string rootDirectory)
        {
            if (rootDirectory is null) throw new ArgumentNullException(nameof(rootDirectory));
            if (rootDirectory.Length == 0) throw new ArgumentException("存档根目录不能为空", nameof(rootDirectory));

            RootDirectory = Path.GetFullPath(rootDirectory);
        }

        /// <summary>存档根的绝对路径（<see cref="Path.GetFullPath(string)"/> 口径）。</summary>
        public string RootDirectory { get; }

        /// <inheritdoc />
        public Task<bool> ExistsAsync(string relativePath, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var key = NormalizeKey(relativePath, nameof(relativePath), allowEmpty: false);
            // 契约要求对本地文件立即完成（JsonlSessionStore.Exists 同步等它）。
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
        public async Task AppendLineAsync(string relativePath, string line, CancellationToken ct)
        {
            var key = NormalizeKey(relativePath, nameof(relativePath), allowEmpty: false);
            if (line is null) throw new ArgumentNullException(nameof(line));
            ct.ThrowIfCancellationRequested();

            var full = ToFullPath(key);
            EnsureParentDirectory(full);

            var gate = GetGate(key);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var bytes = Utf8NoBom.GetBytes(line + "\n");
                using (var fs = new FileStream(full, FileMode.Append, FileAccess.Write, FileShare.Read))
                {
                    fs.Write(bytes, 0, bytes.Length);
                }
            }
            finally
            {
                gate.Release();
            }
        }

        /// <inheritdoc />
        public async Task FlushAsync(string relativePath, CancellationToken ct)
        {
            var key = NormalizeKey(relativePath, nameof(relativePath), allowEmpty: false);
            ct.ThrowIfCancellationRequested();

            var full = ToFullPath(key);
            var gate = GetGate(key);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!File.Exists(full)) return;
                using (var fs = new FileStream(full, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                {
                    fs.Flush(true);
                }
            }
            finally
            {
                gate.Release();
            }
        }

        /// <inheritdoc />
        public async Task WriteAllTextAsync(string relativePath, string content, CancellationToken ct)
        {
            var key = NormalizeKey(relativePath, nameof(relativePath), allowEmpty: false);
            if (content is null) throw new ArgumentNullException(nameof(content));
            ct.ThrowIfCancellationRequested();

            var full = ToFullPath(key);
            EnsureParentDirectory(full);

            var gate = GetGate(key);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // 同目录临时文件写完并刷盘，再原子替换 / 改名：读者最多看到旧全文或新全文。
                var temp = full + ".tmp-" + Guid.NewGuid().ToString("N");
                try
                {
                    var bytes = Utf8NoBom.GetBytes(content);
                    using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        fs.Write(bytes, 0, bytes.Length);
                        fs.Flush(true);
                    }

                    if (File.Exists(full))
                        File.Replace(temp, full, null);
                    else
                        File.Move(temp, full);
                }
                catch
                {
                    TryDeleteFile(temp);
                    throw;
                }
            }
            finally
            {
                gate.Release();
            }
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
        public async Task DeleteAsync(string relativePath, CancellationToken ct)
        {
            var key = NormalizeKey(relativePath, nameof(relativePath), allowEmpty: false);
            ct.ThrowIfCancellationRequested();

            var full = ToFullPath(key);
            var gate = GetGate(key);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (File.Exists(full)) File.Delete(full);
            }
            finally
            {
                gate.Release();
            }
        }

        /// <inheritdoc />
        /// <remarks>参数校验在调用时立即做（不拖到首次枚举）；逐行流式读取，每行检查取消。</remarks>
        public IAsyncEnumerable<string> ReadLinesAsync(string relativePath, CancellationToken ct)
        {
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

        // 路径归一 + 防线：返回 / 分隔的相对键（允许空串时返回 "" = 存档根）。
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

        private SemaphoreSlim GetGate(string key)
            => _gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch
            {
                // 尽力清理临时文件，不掩盖原始异常。
            }
        }
    }
}
