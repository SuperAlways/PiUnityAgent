using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Runtime.Host;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>内存版 <see cref="IFileStore"/>：单测宿主用，不碰磁盘。</summary>
/// <remarks>
/// <para><b>两种写模式</b>（<c>28</c> §四）：JSONL 用 <see cref="AppendLineAsync"/>（一行一次 append，尾部半行留到读者侧容忍），
/// 配置 / 快照用 <see cref="WriteAllTextAsync"/>（整份替换）。<b>同一路径不许混用</b>——混用抛 <see cref="InvalidOperationException"/>。</para>
/// <para><b>路径一律相对存档根</b>：以 <c>/</c> 分段，拒绝 <c>..</c>（<see cref="ArgumentException"/>）——<c>28</c> §四 的路径穿越防线在测试宿主上同样成立。</para>
/// <para><b>线程安全</b>：后续 task 有 16 并发的装配测试，两张表统一由 <c>_gate</c> 保护；读方法先在锁内拷快照再逐行让出，锁不跨 <c>await</c>。</para>
/// </remarks>
public sealed class MemoryFileStore : IFileStore
{
    private readonly object _gate = new object();

    // 按行追加（JSONL）：路径 → 行序列。
    private readonly Dictionary<string, List<string>> _lines = new Dictionary<string, List<string>>(StringComparer.Ordinal);

    // 整文件写（配置 / 快照）：路径 → 全文。
    private readonly Dictionary<string, string> _text = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>当前全部内容的副本（路径 → 内容；行模式按 <c>\n</c> 拼回），供断言用。</summary>
    public IReadOnlyDictionary<string, string> Snapshot()
    {
        lock (_gate)
        {
            var copy = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in _text) copy[pair.Key] = pair.Value;
            foreach (var pair in _lines) copy[pair.Key] = string.Join("\n", pair.Value);
            return copy;
        }
    }

    /// <inheritdoc />
    public Task<bool> ExistsAsync(string relativePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = Normalize(relativePath);
        lock (_gate)
        {
            return Task.FromResult(_text.ContainsKey(path) || _lines.ContainsKey(path));
        }
    }

    /// <inheritdoc />
    /// <remarks>文件不存在返回 <c>null</c>；行模式（JSONL）按 <c>\n</c> 拼成全文返回。</remarks>
    public Task<string?> ReadAllTextAsync(string relativePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = Normalize(relativePath);
        lock (_gate)
        {
            if (_text.TryGetValue(path, out var text)) return Task.FromResult<string?>(text);
            if (_lines.TryGetValue(path, out var lines)) return Task.FromResult<string?>(string.Join("\n", lines));
            return Task.FromResult<string?>(null);
        }
    }

    /// <inheritdoc />
    /// <remarks>追加一行，<b>不校验 JSON 合法性</b>——半行容忍是读者的事（<c>28</c> §4.1）。</remarks>
    public Task AppendLineAsync(string relativePath, string line, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = Normalize(relativePath);
        if (line is null) throw new ArgumentNullException(nameof(line));

        lock (_gate)
        {
            // 混用防线：这条路径已是整文件写的（配置 / 快照），再按行追加就是两种模式混用。
            if (_text.ContainsKey(path))
                throw new InvalidOperationException("MemoryFileStore: 同一路径不许混用整文件写与按行追加（" + path + "）");

            if (!_lines.TryGetValue(path, out var list))
            {
                list = new List<string>();
                _lines[path] = list;
            }
            list.Add(line);
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>内存实现：no-op（没有任何缓冲需要刷）。真的 fsync 在 Unity 侧（P5.9）。</remarks>
    public Task FlushAsync(string relativePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Normalize(relativePath);   // 与其余 7 个成员同口径：路径语法（绝对路径 / ..）在门口就拒，不做静默放过
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>模拟原子性：先写临时 key，再整份替换，最后清掉该路径的行缓冲（<c>28</c> §4.3）。</remarks>
    public Task WriteAllTextAsync(string relativePath, string content, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = Normalize(relativePath);
        if (content is null) throw new ArgumentNullException(nameof(content));

        lock (_gate)
        {
            var tempKey = path + ".tmp-" + Guid.NewGuid().ToString("N");
            _text[tempKey] = content;
            _text[path] = _text[tempKey];
            _text.Remove(tempKey);
            _lines.Remove(path);
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>只列<b>直接子项</b>（不递归），返回<b>相对存档根的路径</b>——与其它 6 个成员的 <c>relativePath</c> 同口径，
    /// 拿回来可以直接喂回 <see cref="ReadAllTextAsync"/> / <see cref="ReadLinesAsync"/>，不用自己再拼目录。
    /// <paramref name="searchPattern"/> 支持 <c>*</c> 后缀匹配（<c>*.jsonl</c> / <c>*</c>）。</remarks>
    public Task<IReadOnlyList<string>> ListFilesAsync(string relativeDir, string searchPattern, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var dir = NormalizeDir(relativeDir);
        var pattern = searchPattern ?? "*";

        lock (_gate)
        {
            var names = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var path in _text.Keys) Collect(path);
            foreach (var path in _lines.Keys) Collect(path);
            return Task.FromResult<IReadOnlyList<string>>(new List<string>(names));

            // 拼回被枚举那一层的相对路径：dir 已归一（无尾随 /），所以空串（存档根）没有前缀可拼，否则肯定是 dir + "/"。
            void Collect(string path)
            {
                var slash = path.LastIndexOf('/');
                var fileDir = slash < 0 ? string.Empty : path.Substring(0, slash);
                var name = slash < 0 ? path : path.Substring(slash + 1);
                if (fileDir != dir || !Matches(name, pattern)) return;
                names.Add(dir.Length == 0 ? name : dir + "/" + name);
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>两张表都删；文件不存在不报错（幂等）。</remarks>
    public Task DeleteAsync(string relativePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = Normalize(relativePath);
        lock (_gate)
        {
            _text.Remove(path);
            _lines.Remove(path);
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>文件不存在 → 空序列（不抛）；行模式直接回放，整文件写的按 <c>\n</c> 切开。</remarks>
    public async IAsyncEnumerable<string> ReadLinesAsync(string relativePath, [EnumeratorCancellation] CancellationToken ct)
    {
        var path = Normalize(relativePath);

        string[] snapshot;
        lock (_gate)
        {
            if (_lines.TryGetValue(path, out var lines))
            {
                snapshot = lines.ToArray();
            }
            else if (_text.TryGetValue(path, out var text) && text.Length > 0)
            {
                var split = text.Split('\n');
                if (split.Length > 0 && split[split.Length - 1].Length == 0)
                    Array.Resize(ref split, split.Length - 1);   // 末行换行不算一行
                snapshot = split;
            }
            else
            {
                snapshot = Array.Empty<string>();
            }
        }

        foreach (var line in snapshot)
        {
            ct.ThrowIfCancellationRequested();
            yield return line;
        }

        await Task.CompletedTask;   // 只剩同步拷贝可做，但保持 async 迭代器形状（懒加载、逐行让出）
    }

    // 路径只认 / 分段：绝对路径与 .. 一律拒绝，其余空段 / . 归一掉。
    private static string Normalize(string relativePath)
    {
        if (relativePath is null) throw new ArgumentNullException(nameof(relativePath));
        if (relativePath.Length == 0) throw new ArgumentException("路径不能为空", nameof(relativePath));
        if (relativePath[0] == '/' || relativePath[0] == '\\')
            throw new ArgumentException("路径一律相对存档根，不许绝对路径：" + relativePath, nameof(relativePath));

        var segments = relativePath.Replace('\\', '/').Split('/');
        var kept = new List<string>(segments.Length);
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment == ".") continue;
            if (segment == "..")
                throw new ArgumentException("路径不许含 ..（28 §四 的路径穿越防线）：" + relativePath, nameof(relativePath));
            kept.Add(segment);
        }

        if (kept.Count == 0) throw new ArgumentException("路径不能为空", nameof(relativePath));
        if (kept[0].Length >= 2 && kept[0][1] == ':')
            throw new ArgumentException("路径一律相对存档根，不许盘符：" + relativePath, nameof(relativePath));

        return string.Join("/", kept.ToArray());
    }

    // 目录允许空串 = 存档根。
    private static string NormalizeDir(string relativeDir)
    {
        if (relativeDir is null) throw new ArgumentNullException(nameof(relativeDir));
        if (relativeDir.Length == 0 || relativeDir == "/" || relativeDir == ".") return string.Empty;
        return Normalize(relativeDir);
    }

    // 只支持整名与 "*" 后缀通配（"*" / "*.jsonl"），够单测用；其余当精确名。
    private static bool Matches(string name, string pattern)
    {
        if (pattern.Length == 0 || pattern == "*") return true;
        if (pattern[0] == '*') return name.EndsWith(pattern.Substring(1), StringComparison.Ordinal);
        return string.Equals(name, pattern, StringComparison.Ordinal);
    }
}
