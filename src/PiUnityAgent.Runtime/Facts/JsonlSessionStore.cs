using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Host;

namespace PiUnityAgent.Runtime.Facts;

// JSONL 会话文件的实现面（spec §4.4）：一行 = 一条 FileEntry。本类只做"行 ⇄ 对象"——
// 建索引（EntryIndex）、投影、父链对账都不在这里（那三件要全量才判得出来，见 spec §4.4 末段）。
// 四条不能搬走的约定：
//  ① header 是**第一个非空行**，无效就抛 InvalidDataException；中间行坏只跳过 + 计数（20 §1.4——两种坏行的待遇不同）。
//  ② 写**只走 AppendLineAsync**，全程一种模式。MemoryFileStore 同一路径混用整文件写与按行追加会抛（P5.1 的防线），
//     导出（Task 4）走的是 WriteAllTextAsync + 另一条路径，不是本类。
//  ③ 读**只走 ReadLinesAsync**。ReadAllTextAsync 把行拼回全文时没有尾随 \n（39 §三之二 记的雷），
//     Split('\n') 之后分不清"末行"与"半行"，会把一条完整的最后一行也判成未提交的写。
//  ④ 关键条目追加后 flush（23 §四）：CustomEntry 的 CustomType ∈ {tool_pending, tool_dispatched}。

/// <summary>按行写的会话存储（<see cref="ISessionStore"/> 的默认实现，spec §4.4）：一个文件一行一条 <see cref="FileEntry"/>。</summary>
/// <remarks>
/// <para><b>只收相对路径</b>：绝对路径与 <c>..</c> 的拒绝在 <see cref="IFileStore"/> 里（<c>28</c> §四）；把存档根交给本类
/// 等于绕过那条防线与单文件写队列。路径形如 <c>World_&lt;worldId&gt;/sessions/&lt;sanitized-key&gt;.jsonl</c>（生成归
/// <c>SessionHost</c>，用 <see cref="Sanitize"/>）。</para>
/// <para><b>不做的事</b>：不建目录（第一次 <see cref="AppendAsync"/> 之前文件不存在是合法状态——懒创建，<c>19</c> §B.6.1）、
/// 不校验父链、不排序（顺序就是文件顺序，<c>20</c> §5.2）。</para>
/// <para><b>不是线程安全的</b>：一个实例归一个会话所有（<c>SessionHost</c> 每个 key 一份）。<see cref="LastSkippedLineCount"/> /
/// <see cref="LastSkippedSummaries"/> 是"上次 <see cref="ReadAllAsync"/> 的结果"，并发读时后完成的那次覆盖先完成的；
/// <see cref="Exists"/> 的缓存字段同理（竞态最多让它多问一次盘）。</para>
/// </remarks>
public sealed class JsonlSessionStore : ISessionStore
{
    /// <summary>本实现认的格式版本（<c>20</c> §1.2：从 1 带起，省得以后特判"没有版本号的旧格式"）。</summary>
    private const int SupportedVersion = 1;

    /// <summary>预写日志的两种 CustomType：它们是"派发没派发"的恢复判据（<c>23</c> §四）。</summary>
    private const string ToolPending = "tool_pending";
    private const string ToolDispatched = "tool_dispatched";

    /// <summary>坏行摘要留几条。spec §4.11 只写"最近 N 条"、没给数；20 条够 P5.8 汇总时看出"坏在哪个区段"。</summary>
    /// <remarks><b>代价</b>：坏行极多时摘要只到第 20 条，但 <see cref="LastSkippedLineCount"/> 仍是全量计数——
    /// 计数是判断"这份文件还能不能用"的依据，摘要是给人看的线索。</remarks>
    private const int MaxSkippedSummaries = 20;

    private readonly IFileStore _files;
    private readonly string _relativePath;

    // "文件在不在"的缓存：null = 还没问过，问过就记住（Exists 是同步属性，不许每次打盘——review I-1）。
    // 只记"问盘问到的答案"：自己写过这件事由下面那颗 _written 表达，append 不写这里。
    private bool? _exists;

    // 本实例写过至少一行：写过就必然存在，比缓存更硬（删掉它 Exists 会在 append 之后退回问盘 / 说 false，
    // 「Exists_asks_the_underlying_store_only_once」这条测试钉的就是它）。DeleteAsync 会把它清掉。
    private bool _written;

    private int _skippedLineCount;
    private IReadOnlyList<string> _skippedSummaries = Array.Empty<string>();

    /// <summary>指向 <see cref="IFileStore"/> 上的一条相对路径。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="files"/> 或 <paramref name="relativePath"/> 为 <c>null</c>。</exception>
    /// <exception cref="ArgumentException"><paramref name="relativePath"/> 是空串——它没有合法默认值，空路径在门口就该炸。</exception>
    public JsonlSessionStore(IFileStore files, string relativePath)
    {
        _files = files ?? throw new ArgumentNullException(nameof(files));
        if (relativePath is null) throw new ArgumentNullException(nameof(relativePath));
        if (relativePath.Length == 0) throw new ArgumentException("路径不能为空", nameof(relativePath));

        _relativePath = relativePath;
    }

    /// <inheritdoc />
    /// <remarks>构造时给的那条相对路径（原样，不归一化——归一化是 <see cref="IFileStore"/> 的事，这里再归一一次就成了两份真相）。</remarks>
    public string? Location => _relativePath;

    /// <inheritdoc />
    /// <remarks>
    /// <para><b>为什么可以同步</b>：这个属性<b>一生只问一次盘</b>——问过的答案缓存在 <see cref="_exists"/>，自己写过就
    /// <see cref="_written"/> 直接为真，之后都是纯内存读。所以整条会话生命周期里最多一次同步等待，不是"每次打盘"
    /// （review I-1：<c>SessionFile</c> 逐帧读、<c>SetSessionName</c> 逐次读，若每次打盘就是掉帧 / 死锁面）。</para>
    /// <para><b>端口侧的前提</b>：<see cref="IFileStore.ExistsAsync"/> 必须对本地文件<b>立即完成</b>
    /// （<c>Task.FromResult(File.Exists(...))</c> 这类）——P5.9 的 <c>UnityHost.Files</c> 是契约要求，不是建议。
    /// 带真 <c>await</c> 的实现会让这一次等待落到调用线程上。</para>
    /// <para><b>谁不许把 <see cref="Exists"/> 放进热路径</b>：调用方（<c>SessionFacts</c>）不许逐帧 / 逐 append 问它。
    /// 一遍会话里"文件在不在"的常态答案由调用方自己那颗布尔记（<c>SessionFacts</c> 的"已写过 header"就是那颗）；
    /// 本属性只在"打开会话 / 第一次落盘判定"时问一次。</para>
    /// <para><b>已知失效窗口（不堵）</b>：文件被<b>外部</b>删除（玩家手删、清理工具）后，本实例仍认为它存在，
    /// 后续 <see cref="AppendAsync"/> 会写出一份<b>没有 header</b> 的文件，而 <see cref="ReadAllAsync"/> 对它会
    /// <b>永久</b>抛 <see cref="InvalidDataException"/>（"存在但没有 header"）。<b>不堵这个窗口</b>——堵它要每次
    /// append 都问盘，等于把 I-1 修掉的东西原样装回去。</para>
    /// <para><b>为什么可接受</b>：<c>20</c> §3.3 的删除路径是"整档删除 + 先 Dispose 会话"，外部中途删单个文件不在契约内；
    /// 真发生时诊断里会有这条 <see cref="InvalidDataException"/>，玩家至少看得见。本类的 <see cref="DeleteAsync"/> 会清掉
    /// 两个字段，所以"走框架删"的路径不会触发这个窗口。</para>
    /// </remarks>
    public bool Exists
        => _written || (_exists ??= _files.ExistsAsync(_relativePath, CancellationToken.None).GetAwaiter().GetResult());

    /// <summary>上次 <see cref="ReadAllAsync"/> 跳过的坏行数（不含空行；给 <c>SessionFacts</c> 取诊断用）。</summary>
    /// <remarks>每次读都重置。header 无效时读会抛，两个诊断属性都停在 0 / 空——抛出的那次没有"哪些行坏了"可谈。</remarks>
    internal int LastSkippedLineCount => _skippedLineCount;

    /// <summary>上次 <see cref="ReadAllAsync"/> 的坏行摘要（形如 <c>L4: NotSupportedException</c>，<b>不含行内容</b>）。</summary>
    /// <remarks>
    /// <para><b>为什么不含内容</b>：行里可能整段是玩家对话，而诊断包是给作者看的（<c>23</c> 附六 的脱敏要求，
    /// <c>21</c> §4.2 的三条 payload 纪律之一）。行号 + 原因够定位。</para>
    /// <para><b>标的是实际吞掉的异常类型</b>（<see cref="System.Text.Json.JsonException"/> / <see cref="NotSupportedException"/>），
    /// 由 <see cref="EntrySerializer.TryDeserialize"/> 带出来——固定写 <c>JsonException</c> 会在最常见的
    /// "手改丢了 <c>type</c>"（<c>{}</c>）上说假话（review I-2）。<b>但那两个类型随 STJ 版本漂移</b>（.NET 10 的 STJ 10
    /// 与 Unity 的 STJ 8.0.5 不是同一套触发条件），所以 P5.8 只该把它当"这行为什么没用"的线索，不该当稳定分类，
    /// 更不该拿它去分支。</para>
    /// <para>中途又出现的第二条 header 行另标 <c>NotAnEntry</c>：它是合法 JSON，只是不是 entry。</para>
    /// </remarks>
    internal IReadOnlyList<string> LastSkippedSummaries => _skippedSummaries;

    /// <inheritdoc />
    /// <remarks>
    /// <para><b>关键条目刷盘</b>（<c>23</c> §四，用户拍板）：<see cref="CustomEntry"/> 且 <c>CustomType</c> 是
    /// <c>tool_pending</c> / <c>tool_dispatched</c> 时，追加完立刻 <see cref="IFileStore.FlushAsync"/>。这两条决定
    /// "派发没派发"，丢了就是把"不确定"误判成"确定"，方向错；其余条目丢了只是少看最后一两条，<c>UiDelta</c> 会补。</para>
    /// <para><b>不写 header、不建目录</b>：header 由调用方作为一条 <see cref="FileEntry"/> 自己追加（第一次落盘时
    /// 先写 header，再写等待中的 setup 条目——顺序是 <c>SessionFacts</c> 的不变量，不是本类的）。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> 为 <c>null</c>（没有"空的一行"这种东西）。</exception>
    public async Task AppendAsync(FileEntry entry, CancellationToken ct)
    {
        if (entry is null) throw new ArgumentNullException(nameof(entry));
        ct.ThrowIfCancellationRequested();

        await _files.AppendLineAsync(_relativePath, EntrySerializer.Serialize(entry), ct).ConfigureAwait(false);

        // 追加成功 = 文件一定在：由 _written 表达（比缓存硬，不必问盘；flush 抛了也一样——行已经进了文件）。
        // 这里**不**写 _exists：那一格只记"问盘问到的答案"，两格各管一条路，删掉任何一格都会被测试抓住。
        _written = true;

        if (IsDurable(entry))
            await _files.FlushAsync(_relativePath, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para><b>四种输入的处置</b>（spec §4.4 的判定树）：</para>
    /// <list type="bullet">
    /// <item><b>文件不存在</b> → 空列表，不抛（<c>20</c> §11.1："没有"是新建，不是坏）。</item>
    /// <item><b>只有 header</b> → 只含 header 的 1 元素列表，跳过计数 0。</item>
    /// <item><b>空文件</b>（文件在、一行内容都没有）→ <see cref="InvalidDataException"/>：没有 header 就不是会话文件，
    /// 不当"空会话"糊过去（与"文件不存在"是两件事——<c>20</c> §12.3 的同一处分界）。</item>
    /// <item><b>header 无效</b>（第一个非空行解析不出 <see cref="SessionHeader"/> / <c>Version != 1</c>）
    /// → <see cref="InvalidDataException"/>（<c>20</c> §1.4：玩家的资产坏了必须知道，拒绝唤醒）。</item>
    /// <item><b>中间行坏</b> → 跳过 + 计数 + 摘要，其余照常返回（丢一条比整段打不开好）。</item>
    /// </list>
    /// <para><b>空行不算坏行</b>：文件末尾的换行、手改留下的空行都只是跳过，不进
    /// <see cref="LastSkippedLineCount"/>（它们不含数据）。</para>
    /// <para><b>用 <see cref="IFileStore.ReadLinesAsync"/> 而不是 <c>ReadAllTextAsync().Split('\n')</c></b>：
    /// 后者拼回的全文没有尾随换行（<c>39</c> §三之二 记的雷），末行与"半行"分不开。</para>
    /// </remarks>
    /// <exception cref="InvalidDataException">文件存在但 header 缺失 / 不是 <c>session</c> / 版本不是 1。</exception>
    public async Task<IReadOnlyList<FileEntry>> ReadAllAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // 先重置：这次读如果抛（header 坏），诊断停在 0 / 空，而不是上一份文件的数字。
        _skippedLineCount = 0;
        _skippedSummaries = Array.Empty<string>();

        if (!Exists) return Array.Empty<FileEntry>();

        var entries = new List<FileEntry>();
        var skipped = new List<string>();
        var skippedCount = 0;
        var lineNumber = 0;
        SessionHeader? header = null;

        await foreach (var line in _files.ReadLinesAsync(_relativePath, ct).ConfigureAwait(false))
        {
            lineNumber++;

            if (string.IsNullOrWhiteSpace(line)) continue;

            if (header is null)
            {
                header = EntrySerializer.TryDeserialize(line, out _) as SessionHeader;
                if (header is null)
                    throw new InvalidDataException(
                        "会话文件 " + _relativePath + " 的 header 无效：第 " + lineNumber + " 行不是 {\"type\":\"session\"} 行。");
                if (header.Version != SupportedVersion)
                    throw new InvalidDataException(
                        "会话文件 " + _relativePath + " 的 header 版本是 " + header.Version + "，本实现只认 " + SupportedVersion + "。");

                entries.Add(header);
                continue;
            }

            var entry = EntrySerializer.TryDeserialize(line, out var failure);
            if (entry is null)
            {
                // failure 是**这次实际吞掉的异常类型**（JsonException / NotSupportedException），不是写死的伞名。
                skippedCount++;
                if (skipped.Count < MaxSkippedSummaries) skipped.Add("L" + lineNumber + ": " + failure);
                continue;
            }

            if (entry is SessionEntry sessionEntry)
            {
                entries.Add(sessionEntry);
                continue;
            }

            // 中途又一条 {"type":"session"}：文件被拼接或手改过。它是合法 JSON 但不是 entry，按坏行待遇。
            skippedCount++;
            if (skipped.Count < MaxSkippedSummaries) skipped.Add("L" + lineNumber + ": NotAnEntry");
        }

        // 文件存在、但一行内容都没有（0 字节 / 只有空行）：没有 header 就不是会话文件，不能当"空会话"糊过去。
        if (header is null)
            throw new InvalidDataException("会话文件 " + _relativePath + " 存在但没有 header（空文件）。");

        _skippedLineCount = skippedCount;
        _skippedSummaries = skipped;
        return entries;
    }

    /// <inheritdoc />
    /// <remarks>直接转发（关闭五步的第 ③ 步）：本类没有自己的缓冲，flush 的语义全在 <see cref="IFileStore"/> 的实现里。</remarks>
    public Task FlushAsync(CancellationToken ct) => _files.FlushAsync(_relativePath, ct);

    /// <inheritdoc />
    /// <remarks>
    /// <para>直接转发（幂等：文件不存在不报错）。成功后把"在不在"的缓存清成 <c>false</c>（<see cref="Exists"/> 的第二句是
    /// <see cref="_exists"/>，不清的话下一读还当文件在）。</para>
    /// <para><b>不清 <see cref="LastSkippedLineCount"/> / <see cref="LastSkippedSummaries"/></b>：它们是"上次读"的结果，
    /// 与删文件无关；要看新数字就再读一次。</para>
    /// </remarks>
    public async Task DeleteAsync(CancellationToken ct)
    {
        await _files.DeleteAsync(_relativePath, ct).ConfigureAwait(false);

        _exists = false;
        _written = false;
    }

    /// <summary>把业务键变成文件名的一段：<c>[A-Za-z0-9_-]</c> 之外一律替成 <c>_</c>（spec §4.4）。</summary>
    /// <remarks>
    /// <para><b><c>internal</c> 不是 <c>public</c></b>：<c>public</c> 会给 mod 开一个 <c>24-b</c> 里没有的 API。
    /// 唯一调用方 <c>SessionHost</c> 与本类同程序集，够了。</para>
    /// <para><b>已知风险（spec §4.4 / 待办）</b>：<c>a/b</c> 与 <c>a_b</c> 撞同一个文件。处置照 <c>20</c> §1.2——
    /// 读回时以 header 的 <c>Key</c> 为准（文件内的 key 是权威，路径只作提示），不一致产诊断但<b>不 fail-closed</b>；
    /// 将来给 key 加短 hash 后缀才能根治。</para>
    /// <para><b>不折叠重复的 <c>_</c></b>：折叠会让 <c>a_b</c> 与 <c>a__b</c> 也撞上，碰撞面更大。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> 为 <c>null</c>（<c>SessionKey</c> 非空，D-257）。</exception>
    internal static string Sanitize(string key)
    {
        if (key is null) throw new ArgumentNullException(nameof(key));

        var chars = new char[key.Length];
        for (var i = 0; i < key.Length; i++)
        {
            var c = key[i];
            chars[i] = IsAllowedInFileName(c) ? c : '_';
        }

        return new string(chars);
    }

    // 只放行 ASCII 字母数字与 _ -：中文、点、斜杠、冒号、空格一律替掉（文件名要能跨 Windows / Unity 的各个平台）。
    private static bool IsAllowedInFileName(char c)
        => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-';

    // "关键条目"= 预写日志的那两种（23 §四）。别的 CustomEntry 不刷——否则"关键"退化成"所有自定义条目"。
    private static bool IsDurable(FileEntry entry)
        => entry is CustomEntry custom
           && (string.Equals(custom.CustomType, ToolPending, StringComparison.Ordinal)
               || string.Equals(custom.CustomType, ToolDispatched, StringComparison.Ordinal));
}
