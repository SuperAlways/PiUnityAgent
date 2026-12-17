using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace PiUnityAgent.Runtime.Host.Assembly.BuiltinTools;

/// <summary>工作区三档配额（P6 spec §4.8）：单文件 64 KB / 总量 8 MB / 500 条，按全路径 workRoot 进程级单例。</summary>
/// <remarks>
/// <para><b>同档共享、进程级</b>：<see cref="For"/> 以 <see cref="Path.GetFullPath(string)"/> 归一后的 workRoot 缓存实例，
/// 同一档（<c>World_&lt;id&gt;/work</c>）的多个会话 / 并发写者共账。</para>
/// <para><b>预占 / 覆盖 / 回滚</b>：写路径先 <see cref="TryLease"/> 预占（未落盘也计入总量与条数）；落盘成功后
/// <see cref="QuotaLease.Commit"/> 撤掉预占（占用改由后续扫描的磁盘文件接棒）；失败时 <see cref="QuotaLease.Dispose"/> 回滚预占。</para>
/// <para><b>口径</b>：每次 <see cref="TryLease"/> 在锁内重扫 <see cref="WorkRoot"/> 下全部文件（跳过文件名以 <c>.tmp</c> 结尾的临时文件
/// 与已在 <c>_leases</c> 的路径）得基数，再加所有预占的贡献（每条 <c>newBytes</c> 字节、<c>+1</c> 条），
/// 覆盖已有文件按「新字节 − 旧字节」算增长且不增条数；先判总量再判条数。</para>
/// </remarks>
internal sealed class WorkspaceQuota
{
    /// <summary>单文件上限：64 KB。</summary>
    internal const long MaxFileBytes = 64L * 1024;

    /// <summary>工作区总量上限：8 MB。</summary>
    internal const long MaxTotalBytes = 8L * 1024 * 1024;

    /// <summary>工作区文件条数上限：500。</summary>
    internal const int MaxFiles = 500;

    private static readonly object CacheGate = new object();
    private static readonly Dictionary<string, WorkspaceQuota> Cache =
        new Dictionary<string, WorkspaceQuota>(StringComparer.Ordinal);

    private readonly object _gate = new object();
    private readonly Dictionary<string, LeaseInfo> _leases;

    /// <summary>工作区根的绝对路径（<see cref="For"/> 归一后的 key）。</summary>
    internal string WorkRoot { get; }

    private WorkspaceQuota(string workRoot)
    {
        WorkRoot = workRoot;
        // Windows 路径大小写不敏感：同一文件的两种拼写要命中同一预占；其它平台仍按 Ordinal。
        _leases = new Dictionary<string, LeaseInfo>(
            Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    }

    /// <summary>取 <paramref name="workRoot"/> 对应的进程级配额实例（同全路径同实例）。</summary>
    internal static WorkspaceQuota For(string workRoot)
    {
        var key = Path.GetFullPath(workRoot);
        lock (CacheGate)
        {
            if (!Cache.TryGetValue(key, out var quota))
            {
                quota = new WorkspaceQuota(key);
                Cache[key] = quota;
            }

            return quota;
        }
    }

    /// <summary>单文件档：<paramref name="newBytes"/> 超过 64 KB 返回拒写文案（KB 向上取整），否则 null。</summary>
    internal static string? CheckSingleFile(long newBytes)
    {
        if (newBytes > MaxFileBytes)
        {
            return "quota exceeded: 64 KB per file (current " + ((newBytes + 1023) / 1024) + " KB)";
        }

        return null;
    }

    /// <summary>尝试为写 <paramref name="fullPath"/>（新内容 <paramref name="newBytes"/> 字节）预占配额。</summary>
    /// <returns>成功返回租约且 <paramref name="error"/> 为 null；超限返回 null 并给出带当前用量的文案。</returns>
    internal QuotaLease? TryLease(string fullPath, long newBytes, out string? error)
    {
        var path = Path.GetFullPath(fullPath);

        lock (_gate)
        {
            long baseBytes = 0;
            var baseCount = 0;
            ScanWorkRoot(ref baseBytes, ref baseCount);

            long leasedBytes = 0;
            foreach (var lease in _leases.Values)
            {
                leasedBytes += lease.NewBytes;
            }

            var bytes = baseBytes + leasedBytes;
            var count = baseCount + _leases.Count;

            var existed = File.Exists(path);
            var oldBytes = existed ? new FileInfo(path).Length : 0;

            var totalAfter = bytes + newBytes - oldBytes;
            var countAfter = count + (existed ? 0 : 1);

            if (totalAfter > MaxTotalBytes)
            {
                error = "quota exceeded: 8 MB total (current "
                    + (totalAfter / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture)
                    + " MB, delete some under /work)";
                return null;
            }

            if (!existed && count + 1 > MaxFiles)
            {
                error = "quota exceeded: 500 files per session (current " + count + ")";
                return null;
            }

            _leases[path] = new LeaseInfo(newBytes, existed);
            error = null;
            return new QuotaLease(this, path, totalAfter, countAfter);
        }
    }

    /// <summary>扫 <see cref="WorkRoot"/> 递归全部文件取磁盘基数：跳过 <c>*.tmp</c> 与已预占路径（调用方持 <c>_gate</c>）。</summary>
    private void ScanWorkRoot(ref long bytes, ref int count)
    {
        if (!Directory.Exists(WorkRoot))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(WorkRoot, "*", SearchOption.AllDirectories))
        {
            if (file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || _leases.ContainsKey(file))
            {
                continue;
            }

            long length;
            try
            {
                length = new FileInfo(file).Length;
            }
            catch (IOException)
            {
                continue; // 扫描期间文件被删 / 被占：按不存在计。
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            bytes += length;
            count++;
        }
    }

    /// <summary>一条预占记录。</summary>
    private readonly struct LeaseInfo
    {
        internal LeaseInfo(long newBytes, bool existed)
        {
            NewBytes = newBytes;
            Existed = existed;
        }

        /// <summary>本次写的新内容字节数（预占贡献）。</summary>
        internal long NewBytes { get; }

        /// <summary>预占时目标文件是否已存在（覆盖不增条数）。</summary>
        internal bool Existed { get; }
    }

    /// <summary>配额预占租约：<see cref="Commit"/> 与 <see cref="Dispose"/> 都撤掉预占，先 <see cref="Commit"/> 后 <see cref="Dispose"/> 为 no-op。</summary>
    internal sealed class QuotaLease : IDisposable
    {
        private readonly WorkspaceQuota _owner;
        private readonly string _fullPath;
        private bool _released;

        internal QuotaLease(WorkspaceQuota owner, string fullPath, long totalBytesAfter, int fileCountAfter)
        {
            _owner = owner;
            _fullPath = fullPath;
            TotalBytesAfter = totalBytesAfter;
            FileCountAfter = fileCountAfter;
        }

        /// <summary>本次写完成后的工作区总量（字节，含全部预占）。</summary>
        internal long TotalBytesAfter { get; }

        /// <summary>本次写完成后的工作区文件条数（含全部预占）。</summary>
        internal int FileCountAfter { get; }

        /// <summary>写入已落盘：撤掉预占，占用改由后续磁盘扫描接棒。</summary>
        internal void Commit()
        {
            Release();
        }

        /// <summary>未 <see cref="Commit"/> 的释放即回滚预占；幂等。</summary>
        public void Dispose()
        {
            Release();
        }

        private void Release()
        {
            lock (_owner._gate)
            {
                if (_released)
                {
                    return;
                }

                _released = true;
                _owner._leases.Remove(_fullPath);
            }
        }
    }
}
