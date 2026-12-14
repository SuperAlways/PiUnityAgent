using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Host;

namespace PiUnityAgent.Runtime.Facts;

// 导出 = 把"当前分支"写成一份**新文件**（23 附六 §三 / spec §4.8）。三件事只在这里发生，各有一条理由：
//  ① 内容只取 index.Path（root→leaf），**不是**文件里的全部行——被放弃的分支留在原文件里可审计（D-127 ①），不进导出。
//  ② 一次 WriteAllTextAsync 写完，**不逐行 AppendLineAsync**：导出是整份替换语义的新文件，
//     而 MemoryFileStore 对"同一路径混用两种写模式"会当场抛 InvalidOperationException（P5.1 的防线）。
//  ③ 返回**相对路径**（与 ISessionStore.Location 同口径）：绝对根只在 IPiUnityHost 手里，交出去等于泄虚拟根（spec §4.8）。

/// <summary>把当前分支导成一份新的 JSONL 文件，返回写出的<b>相对路径</b>（spec §4.8）。</summary>
/// <remarks>
/// <para><b>只导当前分支</b>：玩家看到的永远是根到叶的一条路径。<see cref="EntryIndex.Path"/> 已经是 root→leaf 顺序
/// （索引那边的 <c>Reverse()</c> 就为了这个），这里<b>不再反转</b>——再反一次得到的是 leaf→root 的文件，
/// 读回来第一步就找不到 header（它是第一行）。</para>
/// <para><b>一次写完</b>：<see cref="IFileStore.WriteAllTextAsync"/> 而不是逐行 <see cref="IFileStore.AppendLineAsync"/>。
/// 两种写模式在 <c>MemoryFileStore</c> 里互斥（同路径混用会抛），而导出本来就是"要么整份在、要么没有"的文件。</para>
/// <para><b>行尾归这里</b>：<see cref="EntrySerializer.Serialize"/> 返回的行<b>不带</b>换行，<c>\n</c> 由本类补——
/// 每一行都以它结尾，<b>末行也有</b>（行尾的 <c>\n</c> 是 commit point；读侧把末尾空行跳过，不会多出一条坏行）。</para>
/// <para><b>不判"要求空闲"</b>：那条属于调用方（<c>SessionFacts</c> 的 <c>ExportJsonlAsync</c>：一段完成的对话才有意义）。
/// 本类只认传进来的 <c>index</c> 的当前 leaf——P5.2 的 <c>RunAsync</c> 还是 <c>throw</c>，"天然空闲"。</para>
/// </remarks>
internal static class JsonlExporter
{
    /// <summary>导出当前分支，返回写出的相对路径。</summary>
    /// <param name="files">写目标。<c>IFileStore</c> 只收相对路径（绝对路径 / <c>..</c> 在它的门口被拒）。</param>
    /// <param name="source">被导出的会话：<b>只读它的 <see cref="ISessionStore.Location"/></b>（默认目录），不读它的内容——
    /// 内容走 <paramref name="index"/>，因为文件最后一行不一定是当前 leaf（<c>navigateTree</c> 之后就不是，D-127 ③）。</param>
    /// <param name="index">当前会话的索引；导出的是它的 <see cref="EntryIndex.Path"/>，不是整棵树。</param>
    /// <param name="header">照抄原样写第一行（Version / Id / WorldId / Key / CreatedAt / ParentSessionId 都不重新生成，spec §4.8）。</param>
    /// <param name="outputPath"><c>null</c> = 由 <paramref name="source"/> 的 <see cref="ISessionStore.Location"/> 推一个默认名；
    /// 给了就原样用（本类不校验路径语法，那是 <see cref="IFileStore"/> 的单一真相）。</param>
    /// <param name="ct">取消。</param>
    /// <returns>写出的路径，与 <see cref="ISessionStore.Location"/> 同口径的<b>相对路径</b>。</returns>
    /// <exception cref="ArgumentNullException">任一引用参数为 <c>null</c>。</exception>
    /// <exception cref="InvalidOperationException"><paramref name="outputPath"/> 为 <c>null</c> 且 <paramref name="source"/> 没有物理位置
    /// （内存实现的 <see cref="ISessionStore.Location"/> 是 <c>null</c>）——<b>不 fallback</b> 到任何默认路径，见 <see cref="DefaultPath"/>。</exception>
    internal static async Task<string> ExportAsync(
        IFileStore files,
        ISessionStore source,
        EntryIndex index,
        SessionHeader header,
        string? outputPath,
        CancellationToken ct)
    {
        if (files is null) throw new ArgumentNullException(nameof(files));
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (index is null) throw new ArgumentNullException(nameof(index));
        if (header is null) throw new ArgumentNullException(nameof(header));

        ct.ThrowIfCancellationRequested();

        var path = outputPath ?? DefaultPath(source, header);

        await files.WriteAllTextAsync(path, BuildContent(index, header), ct).ConfigureAwait(false);

        return path;
    }

    /// <summary>整份内容：header 一行 + <see cref="EntryIndex.Path"/> 的每一行，都以 <c>\n</c> 结尾。</summary>
    /// <remarks>先取一次 <see cref="EntryIndex.Path"/> 的快照再遍历：它每次 get 都重新走父链（索引有意不缓存），
    /// 遍历一份会变的列表等于让"写第 n 行"和"数第 n 行"对不上。</remarks>
    private static string BuildContent(EntryIndex index, SessionHeader header)
    {
        var path = index.Path;

        var sb = new StringBuilder();
        AppendLine(sb, header);
        foreach (var entry in path) AppendLine(sb, entry);

        return sb.ToString();
    }

    /// <summary>一行 JSON + <c>\n</c>。</summary>
    /// <remarks>形参声明成 <see cref="FileEntry"/> 而不是 <see cref="SessionEntry"/>：多态判别符只挂在根上（spec §4.1 纪律 1），
    /// 这也是 <see cref="EntrySerializer.Serialize"/> 的口径——按派生类型写会丢掉 <c>type</c>。</remarks>
    private static void AppendLine(StringBuilder sb, FileEntry entry)
        => sb.Append(EntrySerializer.Serialize(entry)).Append('\n');

    /// <summary><c>&lt;Location 的目录&gt;/&lt;sanitized-key&gt;-export-&lt;unixms&gt;.jsonl</c>。</summary>
    /// <remarks>
    /// <para><b>目录自己切，不用 <see cref="System.IO.Path.GetDirectoryName(string)"/></b>：它的分隔符跟随平台——
    /// Windows 上实测 <c>GetDirectoryName("World_w1/sessions/k.jsonl")</c> 回的是 <c>World_w1\sessions</c>，
    /// 而 <see cref="IFileStore"/> 的路径口径只有 <c>/</c>；混起来会让返回的路径与 <see cref="ISessionStore.Location"/> 不是一个形状。
    /// <see cref="string.LastIndexOf(char)"/> 切一刀就够。</para>
    /// <para><b>没有物理位置就抛</b>：内存 store 的 <c>Location</c> 是 <c>null</c>，此时<b>没有</b>正确的默认路径——
    /// 猜一个（存档根？临时目录？）会把文件写到玩家意想不到的地方，比失败更糟。这种 store 只能显式给 <c>outputPath</c>。</para>
    /// <para><b>文件名那一段必须与 <c>SessionHost</c> 用同一套 <see cref="JsonlSessionStore.Sanitize"/></b>：key 里的 <c>/</c> 不替掉，
    /// 导出会落到 <c>…/yaolao/chat-export-….jsonl</c> 这样的子目录里。</para>
    /// <para><b>同一毫秒导两次 = 同一个文件名</b>（后者覆盖前者）。导出是人的操作，不为此加序号——加了就多一个"哪份是新的"的问题。</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException"><paramref name="source"/> 的 <see cref="ISessionStore.Location"/> 是 <c>null</c>。</exception>
    private static string DefaultPath(ISessionStore source, SessionHeader header)
    {
        var location = source.Location;
        if (location is null)
            throw new InvalidOperationException("内存 store 没有物理位置，必须给 outputPath");

        var slash = location.LastIndexOf('/');
        var dir = slash < 0 ? string.Empty : location.Substring(0, slash);

        var name = JsonlSessionStore.Sanitize(header.Key)
                   + "-export-"
                   + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                   + ".jsonl";

        // Location 本身就是文件名（没有目录段）时不许拼出前导 '/'——那在 IFileStore 眼里是绝对路径，会在门口被拒。
        return dir.Length == 0 ? name : dir + "/" + name;
    }
}
