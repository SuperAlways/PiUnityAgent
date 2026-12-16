using System;
using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

/// <summary>崩溃日志（spec §4.8.2 / <c>19</c> B.6.10）：<c>crashes.json</c>，最多 5 条 / 7 天，跨会话共享。</summary>
/// <remarks>
/// <para><b>位置</b>：<see cref="IFileStore"/> 相对路径 <see cref="RelativePath"/>（host 根，跨存档 / 跨会话共享"上次崩了"这一事实）；
/// 每 <c>SessionHost</c> 一份实例，<c>AgentSessionFactory</c> 直接调用点未传时自建一份（同一 <c>host.Files</c>）。</para>
/// <para><b>线格式</b>：JSON 数组，camelCase 键
/// <c>{ "id", "timestampUtcTicks" (Unix 毫秒), "kind" ("UncaughtException"/"FatalError"/"ThreadDeath"), "message", "stack", "sessionKey", "notified" }</c>；
/// 用本类自己的 <see cref="JsonSerializerOptions"/>（camelCase + <c>UnsafeRelaxedJsonEscaping</c> + <see cref="JsonStringEnumConverter"/>）——
/// <see cref="EntrySerializer"/> 的选项没有枚举转换器，会让 <c>kind</c> 写成数字。</para>
/// <para><b>尽力而为</b>：读失败（缺文件 / 坏 JSON / IO 异常）→ 空列表，不抛；写失败吞掉（<see cref="RecordAsync"/> 返回 <c>null</c>、
/// <see cref="TakeUnnotifiedAsync"/> 的标记写回失败无害）。崩溃记录是排障副本，不能把收尾路径炸掉。</para>
/// <para><b>并发写</b>：同一实例的 <see cref="RecordAsync"/> / <see cref="TakeUnnotifiedAsync"/> 都持一把 <see cref="SemaphoreSlim"/>(1,1)——
/// 两者都是"读 → 改 → 整份覆盖写"，不串行化就会互相盖掉。</para>
/// </remarks>
internal sealed class CrashLog
{
    /// <summary>相对 <see cref="IFileStore"/> 根的路径（host 根，不在 <c>World_&lt;id&gt;/</c> 下）。</summary>
    internal const string RelativePath = "crashes.json";

    /// <summary>最多保留几条（最近 N 条，旧 → 新）。</summary>
    internal const int MaxRecords = 5;

    /// <summary>记录的最长存活时间（超过 7 天的在写入时丢弃，也不参与"未通知"查找）。</summary>
    internal static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    private static readonly long MaxAgeMs = (long)MaxAge.TotalMilliseconds;

    private static readonly JsonSerializerOptions WireJson = new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly IFileStore _files;
    private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

    /// <summary>建一份指向 <paramref name="files"/> 的崩溃日志（<c>crashes.json</c>）。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="files"/> 为 <c>null</c>。</exception>
    internal CrashLog(IFileStore files)
    {
        _files = files ?? throw new ArgumentNullException(nameof(files));
    }

    /// <summary>读回存着的记录（旧 → 新）；缺文件 / 坏 JSON / IO 失败 → 空列表，不抛。</summary>
    internal async Task<IReadOnlyList<CrashRecord>> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await ReadCoreAsync().ConfigureAwait(false);
    }

    /// <summary>追加一条未通知崩溃记录：读 → 追加 → 丢 &gt;7 天 → 截到最近 5 条 → 整份覆盖写。</summary>
    /// <returns>落盘的记录；写失败（任何 IO 异常）→ <c>null</c>（尽力而为，不抛）。</returns>
    internal async Task<CrashRecord?> RecordAsync(CrashKind kind, string message, string? stack, string? sessionKey, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var record = new CrashRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            TimestampUtcTicks = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Kind = kind,
            Message = message ?? string.Empty,
            Stack = stack,
            SessionKey = sessionKey,
            Notified = false,
        };

        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var existing = await ReadCoreAsync().ConfigureAwait(false);
                var next = new List<CrashRecord>(existing.Count + 1);
                foreach (var old in existing)
                {
                    if (record.TimestampUtcTicks - old.TimestampUtcTicks <= MaxAgeMs) next.Add(old);
                }

                next.Add(record);
                if (next.Count > MaxRecords) next.RemoveRange(0, next.Count - MaxRecords);

                await _files
                    .WriteAllTextAsync(RelativePath, JsonSerializer.Serialize(next, WireJson), ct)
                    .ConfigureAwait(false);
                return record;
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>取最新一条未通知且未过期（<c>now - timestamp &lt;= 7 天</c>）的记录，并把<b>所有</b>未通知记录标 <c>Notified = true</c> 写回。</summary>
    /// <param name="nowUnixMs">当前时刻（Unix 毫秒）。</param>
    /// <param name="ct">取消。</param>
    /// <returns>该条记录（取回时的快照，<c>Notified = false</c>）；没有可通知的 → <c>null</c>。写回失败无害（仍返回该条）。</returns>
    internal async Task<CrashRecord?> TakeUnnotifiedAsync(long nowUnixMs, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var records = await ReadCoreAsync().ConfigureAwait(false);

                CrashRecord? found = null;
                for (var i = records.Count - 1; i >= 0; i--)
                {
                    var candidate = records[i];
                    if (candidate.Notified) continue;
                    if (nowUnixMs - candidate.TimestampUtcTicks > MaxAgeMs) continue;
                    found = candidate;
                    break;
                }

                if (found is null) return null;

                var marked = new List<CrashRecord>(records.Count);
                foreach (var record in records)
                    marked.Add(record.Notified ? record : record with { Notified = true });

                try
                {
                    await _files
                        .WriteAllTextAsync(RelativePath, JsonSerializer.Serialize(marked, WireJson), ct)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // 标记写回失败无害（尽力而为）：下一次打开可能再通知一次，但不是丢数据。
                }

                return found;
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>读 + 解析（不抛）：缺文件 / 空串 / 坏 JSON / 缺字段 → 空或能解析出的那部分（跳过 null 元素）。</summary>
    private async Task<List<CrashRecord>> ReadCoreAsync()
    {
        string? text;
        try
        {
            text = await _files.ReadAllTextAsync(RelativePath, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            return new List<CrashRecord>();
        }

        if (string.IsNullOrWhiteSpace(text)) return new List<CrashRecord>();

        try
        {
            var parsed = JsonSerializer.Deserialize<List<CrashRecord?>>(text, WireJson);
            var records = new List<CrashRecord>();
            if (parsed is not null)
            {
                foreach (var item in parsed)
                {
                    if (item is not null) records.Add(item);
                }
            }

            return records;
        }
        catch
        {
            return new List<CrashRecord>();
        }
    }
}
