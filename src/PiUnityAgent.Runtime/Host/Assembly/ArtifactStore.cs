using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Contracts;

namespace PiUnityAgent.Runtime.Host.Assembly;

// 工具结果全文的 artifact 仓库（36 §6.1 / spec §4.11 · §7.13，T44 / T45）。
// 框架内置实现，不进注册面：IArtifactStore 不在 9 个实现面接口里（36 §6.1「不给注册面」）。
//
// 五条不能改错的规则：
//  ① 内容寻址：id = SHA256(UTF8(存下来的 text)) 的前 16 位小写 hex（前 8 字节 → 手工 "x2" 拼：
//     netstandard2.1 没有 Convert.ToHexString）。同一内容存两次不重写、元数据以第一次为准（ToolName 不覆盖）。
//  ② 只存文本：只取 TextContent.Text 依序拼；ImageContent / ThinkingContent / ToolCall 忽略（36 §6.1 规则 2）。
//  ③ 单条 1 MB 上限：按**字符边界**截断到「前缀字节 ≤ 1 MB − suffix 字节」再拼 TruncatedSuffix；id 按截断后的 text 算。
//  ④ 独立配额（单条 1 MB / 单会话 32 MB / 单会话 200 条，36 §6.3）：超限时按
//     (LastReadAtUtcTicks, CreatedAtUtcTicks, 插入序号) 升序淘汰到 80% 水位；淘汰要连盘上的文件一起删——
//     只删内存等于盘上无限涨，MaxSessionBytes 形同虚设。
//  ⑤ 线程安全：AfterToolCall 在并发 thunk 里跑（36 §2.3），所有成员由 _gate 保护。
//     锁内不许跨 await；无目录模式（sessionLocation == null）只在进程内字典里存 text（不碰 files）。
//
// 目录（36 §6.2）：<sessionLocation 去掉 .jsonl>.artifacts/<id>.txt —— 与 jsonl 同级，删会话时一并删。
// 例：World_w1/sessions/yaolao/chat.jsonl → World_w1/sessions/yaolao/chat.artifacts/<id>.txt。

/// <summary>工具结果的 artifact 仓库（36 §6.1，R18a）：内容寻址 + 独立配额淘汰 + 有界流式读。</summary>
/// <remarks>
/// <para><b>四种存储形态</b>：<paramref name="sessionLocation"/> 非 <c>null</c> 时落 <see cref="IFileStore"/>
/// （目录 = 去掉末尾 <c>.jsonl</c> 再拼 <c>.artifacts/</c>，文件 = 目录 + <c>id + ".txt"</c>）；
/// 为 <c>null</c> 时是进程内字典（<c>id → text</c>），<b>不碰 files</b>（<see cref="Store"/> 与
/// <see cref="ReadAsync"/> 都只在字典里进出）。<b>内存盘的失败语义</b>：字典没有 IO 可失败，天然满足。</para>
/// <para><b>元数据以第一次为准</b>：同一内容第二次 <see cref="Store"/> 直接返回同一个 id，
/// 不重写文件、不更新 <see cref="ArtifactMeta.ToolName"/>（<see cref="IArtifactStore"/> 的硬规则 ①）。</para>
/// <para><b>为什么有 <see cref="_gate"/> 保护全部成员</b>：<c>AfterToolCall</c> 在并发 thunk 里跑，
/// <see cref="Store"/> 可能被多个线程同时调；<see cref="ReadAsync"/> 的每行时间戳更新与
/// <see cref="TryGetMeta"/> 的读也要与淘汰互斥——否则会读到"已被淘汰却又写了时间戳"的条目。
/// 锁内不做 <c>await</c>：<see cref="ReadAsync"/> 的等待在锁外，只有 <see cref="Store"/> 的同步写盘那一处
/// 用 <c>.GetAwaiter().GetResult()</c>（原因见该方法 remarks）。</para>
/// </remarks>
internal sealed class ArtifactStore : IArtifactStore
{
    /// <summary>单条 artifact 的字节上限（1 MB，36 §6.3）：超了说明工具本身有问题，截断并加 <see cref="TruncatedSuffix"/>。</summary>
    internal const int MaxBytesPerArtifact = 1024 * 1024;

    /// <summary>单会话总量上限（32 MB，36 §6.3）：约 32 个满额 artifact。</summary>
    internal const long MaxSessionBytes = 32L * 1024 * 1024;

    /// <summary>单会话条数上限（200，36 §6.3）：防"一万个小 artifact"。</summary>
    internal const int MaxArtifacts = 200;

    /// <summary>截断标记：追加在按字符边界截断后的前缀末尾（本身计入 1 MB 上限）。</summary>
    internal const string TruncatedSuffix = "\n[... truncated at 1 MB]";

    // 截断前要预留的字节数（suffix 是全 ASCII，但用 UTF-8 算不靠"目测是 ASCII"这个约定）。
    private static readonly int SuffixBytes = Encoding.UTF8.GetByteCount(TruncatedSuffix);

    // 唯一的锁：Store / ReadAsync 的时间戳更新 / TryGetMeta / 淘汰全部从这里进出。
    private readonly object _gate = new object();

    // 文件端口；sessionLocation == null 时用不到（但构造仍要非 null——接口形状统一，省掉一层空判断）。
    private readonly IFileStore _files;

    // artifact 目录（以 '/' 结尾，如 "World_w1/sessions/yaolao/chat.artifacts/"）；null = 进程内模式。
    private readonly string? _dir;

    // id → 条目。StringComparer.Ordinal：id 是固定小写 hex，不需要文化相关比较。
    private readonly Dictionary<string, Artifact> _artifacts = new Dictionary<string, Artifact>(StringComparer.Ordinal);

    // 当前全部 artifact 的字节数之和（与 _artifacts 同锁维护；淘汰判定用，不每次遍历求和）。
    private long _totalBytes;

    // 插入序号：给 (LastReadAtUtcTicks, CreatedAtUtcTicks) 打平的淘汰排序兜底（单调递增，从不复用）。
    private long _nextSequence;

    /// <summary>建一个仓库。</summary>
    /// <param name="files">文件端口（有目录时读写 artifact 文件；无目录时不用）。</param>
    /// <param name="sessionLocation">会话文件的相对路径（如 <c>World_w1/sessions/yaolao/chat.jsonl</c>）；
    /// <c>null</c> = 进程内模式（只在字典里存，不碰 <paramref name="files"/>）。</param>
    /// <exception cref="ArgumentNullException"><paramref name="files"/> 为 <c>null</c>。</exception>
    internal ArtifactStore(IFileStore files, string? sessionLocation)
    {
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _dir = BuildDirectory(sessionLocation);
    }

    /// <summary>存一份工具结果：返回稳定 id（= 截断后文本的 SHA-256 前 16 位小写 hex）。</summary>
    /// <param name="content">工具结果的块列表；<b>只取 <see cref="TextContent.Text"/></b> 依序拼，其余块忽略（无文本 → <c>""</c>）。</param>
    /// <param name="toolName">产生这份结果的工具名；只在第一次存这个 id 时记下。</param>
    /// <returns>artifact id（同内容多次调用返回同一个 id）。</returns>
    /// <remarks>
    /// <para><b>截断先于哈希</b>：UTF-8 字节数超过 <see cref="MaxBytesPerArtifact"/> 时，先按字符边界截到
    /// 「前缀字节 ≤ 上限 − <see cref="TruncatedSuffix"/> 字节」并拼上 suffix，再拿<b>存下来的那份 text</b> 算 id
    /// 与 <see cref="ArtifactMeta.Bytes"/>——这样 id 与真正能读到的内容一致，两个不同超长文本若前缀相同
    /// 会得到同一个 id（存的本就是同一份截断结果）。</para>
    /// <para><b>已存在同 id → 秒返回</b>：不重写文件、不覆盖 <see cref="ArtifactMeta.ToolName"/>、不刷新
    /// <see cref="ArtifactMeta.CreatedAtUtcTicks"/>、不触发配额淘汰（没有新增占用）。</para>
    /// <para><b>配额检查在写入前</b>（36 §6.3）：<c>count + 1 &gt; <see cref="MaxArtifacts"/></c> 或
    /// <c>totalBytes + bytes &gt; <see cref="MaxSessionBytes"/></c> 时，按
    /// <c>(LastReadAtUtcTicks, CreatedAtUtcTicks, 插入序号)</c> 升序淘汰，直到
    /// <c>count + 1 ≤ <see cref="MaxArtifacts"/> * 4 / 5</c> 且
    /// <c>totalBytes + bytes ≤ <see cref="MaxSessionBytes"/> * 4 / 5</c>（80% 水位，36 §6.3）。
    /// 淘汰会同时删内存条目与盘上文件（有目录时）。</para>
    /// <para><b>写盘用 <c>.GetAwaiter().GetResult()</c> 是同步接口所迫</b>：<see cref="IArtifactStore.Store"/>
    /// 是冻结的同步签名（见 <see cref="Contracts.IArtifactStore"/>），而 <see cref="IFileStore.WriteAllTextAsync"/>
    /// 是异步成员。这里在锁内启动并等它完成，前提是 <see cref="IFileStore"/> 的本地实现（<c>MemoryFileStore</c>
    /// 等）该写同步完成——它不是真正的异步 IO，等待不会把线程交出去，也不会出现"续体要拿同一把锁"的死锁。
    /// 锁内除此之外没有别的 <c>await</c>；淘汰删除的文件端口调用同理。<b>不要</b>在锁内写 <c>await</c>，
    /// 也不要让被等的任务回调进本实例。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="content"/> 为 <c>null</c>。</exception>
    public string Store(IReadOnlyList<ContentBlock> content, string toolName)
    {
        if (content is null) throw new ArgumentNullException(nameof(content));

        var text = ExtractText(content);
        if (Encoding.UTF8.GetByteCount(text) > MaxBytesPerArtifact)
            text = TruncateUtf8(text, MaxBytesPerArtifact - SuffixBytes) + TruncatedSuffix;

        var bytes = Encoding.UTF8.GetByteCount(text);
        var id = ContentId(text);

        lock (_gate)
        {
            if (_artifacts.ContainsKey(id)) return id;

            if (_artifacts.Count + 1 > MaxArtifacts || _totalBytes + bytes > MaxSessionBytes)
                EvictLocked(bytes);

            if (_dir is not null)
            {
                // 同步接口所迫：见 remarks。等待在锁内只此一处，且只在写完/删完才记内存条目。
                _files.WriteAllTextAsync(ArtifactPath(id), text, CancellationToken.None).GetAwaiter().GetResult();
            }

            var artifact = new Artifact(
                new ArtifactMeta(
                    id,
                    bytes,
                    DateTime.UtcNow.Ticks,
                    0,
                    toolName ?? string.Empty),
                _nextSequence++,
                _dir is null ? text : null);

            _artifacts[id] = artifact;
            _totalBytes += bytes;
            return id;
        }
    }

    /// <summary>有界流式读：从第 <paramref name="offset"/> 行起最多给 <paramref name="limit"/> 行。</summary>
    /// <param name="artifactId">artifact id。</param>
    /// <param name="offset">跳过前多少行；<c>&lt; 0</c> 当 <c>0</c>。</param>
    /// <param name="limit">最多给多少行；<c>&lt;= 0</c> = 不限。</param>
    /// <param name="ct">取消。</param>
    /// <returns>逐行序列；<b>未知 / 已淘汰 / <c>null</c> 的 id → 空序列，不抛</b>。</returns>
    /// <remarks>
    /// <para><b>有界</b>：不整文件读进内存——有目录时走 <see cref="IFileStore.ReadLinesAsync"/> 逐行让出；
    /// 无目录时字典里的 text 也只是进程内已有的那份（按行切出来逐行给）。<b>流式</b>：调用方拿到一行处理一行。</para>
    /// <para><b>每 yield 一行更新 <see cref="ArtifactMeta.LastReadAtUtcTicks"/></b>（锁内、yield 之前）：
    /// 淘汰按这个时间戳挑"最久没读的"（36 §6.3），读到一半停止时已经给出的行也算读过。
    /// 更新时间戳与淘汰互斥：并发淘汰掉的条目不会被写回（<see cref="MarkRead"/> 里查不到就丢弃）。</para>
    /// <para><b>偏移 / 上限在两种模式同一口径</b>：跳过前 <paramref name="offset"/> 行，最多给
    /// <paramref name="limit"/> 行（<c>&lt;= 0</c> 不限）；<paramref name="offset"/> 超过总行数 → 空序列。</para>
    /// </remarks>
    public IAsyncEnumerable<string> ReadAsync(string artifactId, int offset, int limit, CancellationToken ct)
        => ReadCore(artifactId, offset < 0 ? 0 : offset, limit, ct);

    /// <summary>取元数据快照；<b>不更新</b> <see cref="ArtifactMeta.LastReadAtUtcTicks"/>。</summary>
    /// <param name="artifactId">artifact id；<c>null</c> 也返回 <c>null</c>（不抛）。</param>
    /// <returns>命中 → 当时的 <see cref="ArtifactMeta"/>（不可变 record，即快照）；未知 / 已淘汰 → <c>null</c>。</returns>
    public ArtifactMeta? TryGetMeta(string artifactId)
    {
        if (artifactId is null) return null;

        lock (_gate)
        {
            return _artifacts.TryGetValue(artifactId, out var artifact) ? artifact.Meta : null;
        }
    }

    /// <summary>读的本体（异步迭代器）：按模式和 offset / limit 逐行让出。</summary>
    /// <param name="artifactId">artifact id（已知非 <c>null</c> 的调用方不必再判，这里仍兜底）。</param>
    /// <param name="offset">已归一为非负的跳过量。</param>
    /// <param name="limit">已归一的 limit（<c>&lt;= 0</c> 不限）。</param>
    /// <param name="ct">取消（同时作为枚举器取消令牌）。</param>
    /// <remarks>
    /// <para><b>先查 <see cref="_artifacts"/> 再读</b>：未知 id 直接空序列（不碰盘、不抛）；同时把"已淘汰"与
    /// "文件被外部删了"统一成空序列——entry 里的指针会悬空是设计接受的状态（36 §6.3）。</para>
    /// <para><b>无目录模式从 <see cref="Artifact.Text"/> 读</b>：按 <c>'\n'</c> 切、末尾空行不算一行——与
    /// <c>MemoryFileStore.ReadLinesAsync</c> 同口径（测试对两种模式给同样的期望）。</para>
    /// <para><b>锁外 yield</b>：读快照/存在性只在锁里取，逐行让出时不再持锁（避免消费者在锁内做事）；
    /// 每行让出前才拿一次锁更新 <see cref="Artifact.Meta"/> 的时间戳。</para>
    /// </remarks>
    private async IAsyncEnumerable<string> ReadCore(
        string artifactId,
        int offset,
        int limit,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (artifactId is null) yield break;

        Artifact? artifact;
        lock (_gate)
        {
            _artifacts.TryGetValue(artifactId, out artifact);
        }

        if (artifact is null) yield break;

        if (_dir is null)
        {
            var skipped = 0;
            var yielded = 0;
            foreach (var line in SplitLines(artifact.Text ?? string.Empty))
            {
                ct.ThrowIfCancellationRequested();
                if (skipped < offset) { skipped++; continue; }
                if (limit > 0 && yielded >= limit) yield break;

                MarkRead(artifactId);
                yielded++;
                yield return line;
            }
            yield break;
        }

        var path = ArtifactPath(artifactId);
        var seen = 0;
        var taken = 0;
        await foreach (var line in _files.ReadLinesAsync(path, ct).ConfigureAwait(false))
        {
            if (seen < offset) { seen++; continue; }
            if (limit > 0 && taken >= limit) yield break;

            MarkRead(artifactId);
            taken++;
            yield return line;
        }
    }

    // 每让出一行更新一次 LastReadAtUtcTicks（锁内）：条目已被并发淘汰就什么都不做（不能把它"写回"）。
    private void MarkRead(string artifactId)
    {
        lock (_gate)
        {
            if (_artifacts.TryGetValue(artifactId, out var artifact))
                artifact.Meta = artifact.Meta with { LastReadAtUtcTicks = DateTime.UtcNow.Ticks };
        }
    }

    // 配额淘汰（调用方已持有 _gate）：按 (LastReadAtUtcTicks, CreatedAtUtcTicks, 插入序号) 升序删到 80% 水位。
    // 先排序快照再逐个删：避免每删一个就全表重扫（O(n²)）；水位条件用"含新条目"的口径（count + 1 / totalBytes + bytes）。
    // 有目录时连盘上文件一起删（36 §6.3「删 artifact」不能只删内存）；DeleteAsync 的同步等待同样是同步接口所迫。
    private void EvictLocked(long incomingBytes)
    {
        if (_artifacts.Count == 0) return;

        var victims = new List<Artifact>(_artifacts.Values);
        victims.Sort(CompareForEviction);

        foreach (var victim in victims)
        {
            if (_artifacts.Count + 1 <= MaxArtifacts * 4 / 5 &&
                _totalBytes + incomingBytes <= MaxSessionBytes * 4 / 5)
                break;

            var id = victim.Meta.ArtifactId;
            _artifacts.Remove(id);
            _totalBytes -= victim.Meta.Bytes;

            if (_dir is not null)
            {
                _files.DeleteAsync(ArtifactPath(id), CancellationToken.None).GetAwaiter().GetResult();
            }
        }
    }

    // 淘汰排序：最久没读的优先；没读过的（LastReadAtUtcTicks == 0）天然排最前。
    // CreatedAtUtcTicks 打平（同一 tick 内连存多条）时用插入序号兜底——保证"最旧先删"确定可测。
    private static int CompareForEviction(Artifact left, Artifact right)
    {
        var byRead = left.Meta.LastReadAtUtcTicks.CompareTo(right.Meta.LastReadAtUtcTicks);
        if (byRead != 0) return byRead;

        var byCreated = left.Meta.CreatedAtUtcTicks.CompareTo(right.Meta.CreatedAtUtcTicks);
        if (byCreated != 0) return byCreated;

        return left.Sequence.CompareTo(right.Sequence);
    }

    // 目录规则（36 §6.2 / spec §4.11）：去掉末尾 ".jsonl"（忽略大小写）再拼 ".artifacts/"。
    // sessionLocation == null → null（进程内模式）。不以 .jsonl 结尾时原样拼（调用方给的路径不是会话文件时也给出确定目录）。
    private static string? BuildDirectory(string? sessionLocation)
    {
        if (sessionLocation is null) return null;

        const string JsonlSuffix = ".jsonl";
        var stem = sessionLocation.EndsWith(JsonlSuffix, StringComparison.OrdinalIgnoreCase)
            ? sessionLocation.Substring(0, sessionLocation.Length - JsonlSuffix.Length)
            : sessionLocation;

        return stem + ".artifacts/";
    }

    // 文件相对路径：目录已含尾随 '/'，拼 id + ".txt"。只在 _dir 非 null 时调。
    private string ArtifactPath(string artifactId) => _dir + artifactId + ".txt";

    // 只取文本块依序拼（36 §6.1 规则 2）：ImageContent（已是 base64 且有 5MB 上限）/ ThinkingContent / ToolCall 忽略。
    // 没有文本块 → 空串（合法内容，id 是空串的哈希）。
    private static string ExtractText(IReadOnlyList<ContentBlock> content)
    {
        StringBuilder? sb = null;
        for (var i = 0; i < content.Count; i++)
        {
            if (content[i] is not TextContent block) continue;

            sb ??= new StringBuilder();
            sb.Append(block.Text);
        }

        return sb is null ? string.Empty : sb.ToString();
    }

    // 按 UTF-8 字符边界截到不超过 maxBytes 字节的前缀：逐字符累加编码后的字节数，超限即停。
    // 高代理 + 低代理成对时作为一个字符（width = 2）整体纳入或整体舍弃，绝不把代理对劈开；
    // 单独的高代理按 width = 1 走——GetByteCount 对未配对代理不抛（按替换字符计）。
    private static string TruncateUtf8(string text, int maxBytes)
    {
        if (maxBytes <= 0) return string.Empty;

        var sb = new StringBuilder(Math.Min(text.Length, maxBytes));
        var used = 0;
        var i = 0;
        while (i < text.Length)
        {
            var width = 1;
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                width = 2;

            var byteCount = Encoding.UTF8.GetByteCount(text, i, width);
            if (used + byteCount > maxBytes) break;

            sb.Append(text, i, width);
            used += byteCount;
            i += width;
        }

        return sb.ToString();
    }

    // 16 位小写 hex：SHA-256 的前 8 字节。netstandard2.1 没有 Convert.ToHexString（.NET 5+），
    // 也没有 SHA256.HashData（.NET 5+），所以是 SHA256.Create() + 手工 b.ToString("x2")
    // （与 EntryIndex.RandomHexId 同路）。hash 的十六进制大小写固定为小写（"x2"），不随区域变。
    private static string ContentId(string text)
    {
        byte[] hash;
        using (var sha256 = SHA256.Create())
        {
            hash = sha256.ComputeHash(Encoding.UTF8.GetBytes(text));
        }

        var sb = new StringBuilder(16);
        for (var i = 0; i < 8; i++) sb.Append(hash[i].ToString("x2"));
        return sb.ToString();
    }

    // 进程内模式的行切分：与 MemoryFileStore.ReadLinesAsync 同口径——按 '\n' 切、末尾空行（结尾换行）不算一行、
    // 空文本 → 空序列（"空文件"与"不存在"在读出的行上等价，与 MemoryFileStore 一致）。
    private static string[] SplitLines(string text)
    {
        if (text.Length == 0) return Array.Empty<string>();

        var split = text.Split('\n');
        if (split.Length > 0 && split[split.Length - 1].Length == 0)
            Array.Resize(ref split, split.Length - 1);
        return split;
    }

    /// <summary>仓库里的一条 artifact：不可变的 id / 字节数 / 创建时间 / 工具名 / 插入序号 + 可变的最后读时间。</summary>
    /// <remarks><see cref="Meta"/> 整份替换（<c>with</c>）：<see cref="TryGetMeta"/> 返回的是当时的不可变
    /// <see cref="ArtifactMeta"/> 引用，之后 <see cref="MarkRead"/> 换新实例，不会改到调用方手里那份快照。</remarks>
    private sealed class Artifact
    {
        internal Artifact(ArtifactMeta meta, long sequence, string? text)
        {
            Meta = meta;
            Sequence = sequence;
            Text = text;
        }

        /// <summary>当前元数据；读时间更新时整份换新（<see cref="ArtifactMeta"/> 是不可变 record）。</summary>
        internal ArtifactMeta Meta;

        /// <summary>插入序号（淘汰排序的最终兜底，单调递增）。</summary>
        internal long Sequence { get; }

        /// <summary>进程内模式下的全文；有目录模式为 <c>null</c>（内容在文件里，不重复占内存）。</summary>
        internal string? Text { get; }
    }
}
