using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;
using Xunit;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>Facts 的接线面：导出（spec §4.8）。Task 5 起 <c>SessionFacts</c> 的懒创建 / 两个队列也加在这个文件里。</summary>
/// <remarks>
/// <para><b>为什么从"线"开始</b>：序列化 / 存储 / 索引三层各有专门的测试文件（<c>FactSerializationTests</c> / <c>FactIndexTests</c>），
/// 本文件只测"接起来之后行为对不对"——导出是第一条这样的线（Task 5 是第二条）。</para>
/// <para><b>一律用真实实现</b>（<see cref="MemoryFileStore"/> + <see cref="JsonlSessionStore"/> + <see cref="EntryIndex"/>）：
/// 导出测的是"写出去的那份文件长什么样"，mock 掉任何一层，断言就退化成"我把参数传下去了"。</para>
/// </remarks>
public class FactWiringTests
{
    private const string SessionPath = "World_w1/sessions/yaolao_chat.jsonl";

    // header 自己 new（Task 4 早于 Task 5）：它是 public record + init 属性，不经过任何工厂。
    private static SessionHeader Header() => new SessionHeader
    {
        Version = 1,
        Id = "8f3a7c21",
        WorldId = "w1",
        Key = "yaolao/chat",
        CreatedAtUtcTicks = 1764000000000L,
    };

    // —— 三个小工厂：只填断言关心的字段（Id / ParentId / 正文 / 时间），与 FactIndexTests 同口径 ——

    private static MessageEntry User(string id, string? parentId, string text, long timestamp)
        => new MessageEntry
        {
            Id = id,
            ParentId = parentId,
            TimestampUtcTicks = timestamp,
            Message = new UserMessage { Content = MessageContent.From(text), Timestamp = timestamp },
        };

    private static MessageEntry Assistant(string id, string? parentId, long timestamp)
        => new MessageEntry
        {
            Id = id,
            ParentId = parentId,
            TimestampUtcTicks = timestamp,
            Message = new AssistantMessage
            {
                Content = new ContentBlock[] { new TextContent { Text = "嗯" } },
                Api = "test",
                Provider = "test",
                Model = "test",
                Usage = new Usage(),
                StopReason = StopReason.Stop,
                Timestamp = timestamp,
            },
        };

    /// <summary>导出 = header + 当前分支。<b>被放弃的两条（u2 / a2）一条都不许进文件。</b></summary>
    [Fact]
    public async Task Export_writes_header_plus_the_current_branch_only()
    {
        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, SessionPath);

        // 文件顺序（= append 顺序）：u1 → a1 → u2 → a2 → u3。
        // u2 与 a2 是 u1 之后分叉、又被放弃的一条线，不在当前分支上；leaf 是最后一条 u3。
        var entries = new List<SessionEntry>
        {
            User("u1", null, "药老，在吗？", 1),
            Assistant("a1", "u1", 2),
            User("u2", "u1", "被放弃的提问", 3),
            Assistant("a2", "u2", 4),
            User("u3", "a1", "那丹药呢？", 5),
        };
        var index = new EntryIndex(entries);

        const string target = "World_w1/sessions/yaolao_chat-export.jsonl";
        var path = await JsonlExporter.ExportAsync(files, store, index, Header(), target, CancellationToken.None);

        Assert.Equal(target, path);
        var text = await files.ReadAllTextAsync(path, CancellationToken.None);
        Assert.NotNull(text);

        // 每行都以 \n 结尾（含末行），且没有空行——"行数"才是干净的 1 + Path.Count
        Assert.EndsWith("\n", text);
        Assert.DoesNotContain("\n\n", text);
        var lines = text.TrimEnd('\n').Split('\n');

        // 5 条 entry 里只有 3 条在当前分支上，再加 header 那行
        Assert.Equal(1 + index.Path.Count, lines.Length);
        Assert.Equal(4, lines.Length);

        // 第 1 行是文件头，其余是这一条分支上的 message
        Assert.Contains("\"type\":\"session\"", lines[0]);
        for (var i = 1; i < lines.Length; i++) Assert.Contains("\"type\":\"message\"", lines[i]);

        // 顺序是 Path 的 root→leaf（u1 → a1 → u3），不是文件顺序（u1 a1 u2 a2 u3），也不是反过来。
        // 反过来写的话第一行就不是 header 了，读回来整份判坏——所以这条顺序断言是"再 Reverse 一次"的守卫。
        var branchIds = new[] { "u1", "a1", "u3" };
        for (var i = 0; i < branchIds.Length; i++)
            Assert.Contains("\"id\":\"" + branchIds[i] + "\"", lines[i + 1]);

        // 被放弃的两条：id 与正文都不在里面（正文是最硬的证据——id 短，可能被别处的字面量偶然包含）
        foreach (var abandoned in new[] { "u2", "a2", "被放弃的提问" })
            Assert.DoesNotContain(abandoned, text);
    }

    /// <summary>默认路径是<b>相对路径</b>，且目录来自 <c>Location</c>、文件名里的 key 被 sanitize。</summary>
    [Fact]
    public async Task Export_returns_a_relative_path_not_an_absolute_one()
    {
        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, SessionPath);
        var index = new EntryIndex(new SessionEntry[] { User("u1", null, "药老，在吗？", 1) });

        var path = await JsonlExporter.ExportAsync(files, store, index, Header(), null, CancellationToken.None);

        // "相对"的三条判据：没有盘符冒号、不以 '/' 开头、分隔符只用 '/'（IFileStore 的口径，也是 Location 的口径）
        Assert.DoesNotContain(":", path);
        Assert.False(path.StartsWith("/", StringComparison.Ordinal));
        Assert.DoesNotContain("\\", path);

        // 目录来自 Location（World_w1/sessions）+ <sanitized-key>-export-<unixms>.jsonl。
        // key 是 "yaolao/chat"：'/' 不替成 '_' 的话会落到 sessions/yaolao/chat-export-….jsonl 这个多出来的子目录里。
        Assert.StartsWith("World_w1/sessions/yaolao_chat-export-", path);
        Assert.EndsWith(".jsonl", path);

        // 真的写出去了（不是只算了个名字）
        Assert.True(await files.ExistsAsync(path, CancellationToken.None));

        // 没有物理位置的 store（内存实现）**必须抛**，不许 fallback 到某个玩家想不到的路径。
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            JsonlExporter.ExportAsync(files, new PhysicalPathlessStore(), index, Header(), null, CancellationToken.None));
        Assert.Contains("outputPath", ex.Message);
    }

    // ———————————————————————————————————————————————————————————————————————————
    // SessionFacts：懒创建 / 两个队列 / 诊断（Task 5）
    // 一律用真实实现（MemoryFileStore + JsonlSessionStore）——"什么时候落盘"这件事只有这样才测得出真行为。
    // ———————————————————————————————————————————————————————————————————————————

    /// <summary>T7 / G6：首条 user 或 assistant 消息之前，文件<b>根本不存在</b>。</summary>
    /// <remarks>改名与"非对话条目"（用量 / 思考档位 / 自定义）都只该进内存。把它们写下去等于建一份空会话文件，
    /// 而 <c>19</c> B.6.1 的懒创建要的正是"没聊过就不存在"。</remarks>
    [Fact]
    public async Task Lazy_creation_writes_nothing_until_the_first_user_message()
    {
        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, SessionPath);
        var facts = SessionFacts.Create(store, "w1", "yaolao/chat", files);

        // 刚建：没有文件、没有路径
        Assert.Null(facts.SessionFile);
        Assert.False(store.Exists);
        Assert.Empty(files.Snapshot());

        // 改名 + 一条"不是对话"的用量条目：都只进内存
        facts.SetSessionName("药老");
        await facts.AppendAsync(
            new UsageEntry { Kind = "cache_warm", Provider = "p", Model = "m" },
            CancellationToken.None);

        Assert.Null(facts.SessionFile);
        Assert.False(store.Exists);
        Assert.Empty(files.Snapshot());                                  // 一行都没写（不是"写了空文件"）
        Assert.Equal(2, facts.Tail(10, null).Count);                     // 但内存索引里已经有这两条
        Assert.Equal("药老", facts.SessionName);

        // 首条 user message = 唯一的"聊活"时刻
        await facts.AppendAsync(User("u1", null, "药老，在吗？", 1), CancellationToken.None);

        Assert.Equal(SessionPath, facts.SessionFile);
        Assert.True(store.Exists);
        // header / session_info / usage / message：排队的两条按加入顺序先写，触发的那条最后写
        Assert.Equal(4, Lines(files, SessionPath).Length);
    }

    /// <summary>T20 的前半：改名发生在首条消息之前——既不建文件，也不丢名字。</summary>
    /// <remarks>只"不落盘"会让名字在重启后丢掉；只"落盘"会建出空文件（G6）。两者同时满足唯一的路是
    /// <c>_pendingSetup</c>：缓存在内存、等首条对话一起写。</remarks>
    [Fact]
    public async Task Renaming_before_the_first_message_survives_the_first_write()
    {
        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, SessionPath);
        var facts = SessionFacts.Create(store, "w1", "yaolao/chat", files);

        facts.SetSessionName("药老");

        Assert.Null(facts.SessionFile);          // 懒创建：header 还没写过
        Assert.False(store.Exists);              // 文件真的不存在（不是"存在但 0 行"）
        Assert.Equal("药老", facts.SessionName);  // 但名字立刻可见：索引先更新、落盘后到

        await facts.AppendAsync(User("u1", null, "药老，在吗？", 1), CancellationToken.None);

        var lines = Lines(files, SessionPath);
        Assert.Equal(3, lines.Length);
        Assert.Contains("\"type\":\"session\"", lines[0]);
        Assert.Contains("\"type\":\"session_info\"", lines[1]);
        Assert.Contains("药老", lines[1]);                       // 名字真的落进去了（不是只在内存里）
        Assert.Contains("\"type\":\"message\"", lines[2]);
        Assert.Equal("药老", facts.SessionName);
    }

    /// <summary>T20 的后半：首写顺序 header → <c>_pendingSetup</c>（按加入顺序）→ 触发的那条。</summary>
    /// <remarks><para><b>顺序换了就是断链</b>：条目的 <c>parentId</c> 是"写入那一刻的 leaf"，读回时父节点必须在前面出现过
    /// ——否则整条被判孤立（§4.2 的 ②③④ 那条"不可换"）。所以这里同时断言行序与 <c>parentId</c> 链。</para>
    /// <para>断言 <c>parentId</c> 而不是只断行序：行序对了但 <c>Stamp</c> 的时机错了（先 Stamp 后排队），
    /// 写出的是三条<b>互不相连</b>的记录，文件格式完全合法、读回却只剩最后一条。</para></remarks>
    [Fact]
    public async Task First_write_order_is_header_then_pending_then_the_trigger()
    {
        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, SessionPath);
        var facts = SessionFacts.Create(store, "w1", "yaolao/chat", files);

        facts.SetSessionName("药老");
        var thinking = await facts.AppendAsync(
            new ThinkingLevelChangeEntry { ThinkingLevel = "high" }, CancellationToken.None);
        var message = await facts.AppendAsync(User("u1", null, "药老，在吗？", 1), CancellationToken.None);

        var lines = Lines(files, SessionPath);
        Assert.Equal(4, lines.Length);
        Assert.Contains("\"type\":\"session\"", lines[0]);
        Assert.Contains("\"type\":\"session_info\"", lines[1]);
        Assert.Contains("\"type\":\"thinking_level_change\"", lines[2]);
        Assert.Contains("\"type\":\"message\"", lines[3]);

        var info = Assert.Single(facts.Tail(10, new[] { EntryKind.SessionInfo }));
        Assert.Null(info.ParentId);                       // 首条 entry：根
        Assert.Equal(info.Id, thinking.ParentId);         // 思考档位挂在改名之后
        Assert.Equal(thinking.Id, message.ParentId);      // 消息挂在思考档位之后
    }

    /// <summary>T16 / §4.2 末：写失败的那条<b>不进索引</b>。</summary>
    /// <remarks>否则内存里会出现一条 <c>parentId</c> 指向"文件里不存在"的条目，之后每次 append 都继承这个断链，
    /// resume 时整段被跳过——比丢一条更贵。异常照常抛给调用方（loop 要把失败告诉玩家），诊断另记一条。</remarks>
    [Fact]
    public async Task Append_failure_does_not_put_the_entry_into_the_index()
    {
        var files = new MemoryFileStore();
        var store = new ControlledStore(new JsonlSessionStore(files, SessionPath));
        var facts = SessionFacts.Create(store, "w1", "yaolao/chat", files);

        var first = await facts.AppendAsync(User("u1", null, "第一条", 1), CancellationToken.None);
        Assert.Equal(2, Lines(files, SessionPath).Length);

        store.FailNextAppend = true;
        var ex = await Assert.ThrowsAsync<IOException>(
            () => facts.AppendAsync(User("u2", first.Id, "被拒的提问", 2), CancellationToken.None));
        Assert.Equal("测试注入的写失败", ex.Message);          // 原样抛给调用方，不吞

        Assert.Equal(first.Id, facts.Index.LeafId);           // leaf 没被推走
        Assert.Equal(2, Lines(files, SessionPath).Length);    // 文件也没多一行
        Assert.Single(facts.Tail(10, new[] { EntryKind.Message }));   // 索引里只有第一条

        // 失败进诊断，但诊断不带正文：行 / 条目内容可能是玩家对话（23 附六 的脱敏）
        var diagnostic = Assert.Single(facts.Diagnostics);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.DoesNotContain("被拒的提问", diagnostic.Message);
        Assert.Contains("IOException", diagnostic.Message);  // 带异常类型，够定位
    }

    /// <summary>T15 的前半：<c>FlushAsync</c> = 等完<b>所有</b>排队写 + <c>store.FlushAsync</c>。</summary>
    /// <remarks>只断"最终写进去了"测不出区别（那样的实现在 <c>SetSessionName</c> 里直接 await 也能过）。
    /// 这里让 store 把 append 卡住：Flush 返回前必须是未完成状态，放行之后才落盘。</remarks>
    [Fact]
    public async Task Flush_awaits_every_queued_write()
    {
        var files = new MemoryFileStore();
        var store = new ControlledStore(new JsonlSessionStore(files, SessionPath));
        var facts = SessionFacts.Create(store, "w1", "yaolao/chat", files);

        await facts.AppendAsync(User("u1", null, "药老，在吗？", 1), CancellationToken.None);   // 先把文件建起来
        Assert.Equal(2, Lines(files, SessionPath).Length);

        store.Close();                       // 之后的 append 全卡住（模拟"还在飞的 IO"）
        facts.SetSessionName("药老");
        facts.SetSessionName("药老2");        // 两条都进了 _pendingWrites，一条都还没落
        Assert.Equal(2, Lines(files, SessionPath).Length);

        var flush = facts.FlushAsync(CancellationToken.None);
        Assert.False(flush.IsCompleted);      // 真的在等队列，不是"发出去就返回"

        store.Open();                         // 放行
        await flush;

        Assert.Equal(4, Lines(files, SessionPath).Length);
        var text = files.Snapshot()[SessionPath];
        Assert.Contains("药老", text);
        Assert.Contains("药老2", text);
        Assert.Equal(1, store.FlushCalls);    // 队列等完之后才轮到 store.FlushAsync
    }

    /// <summary>T24 / §4.11：坏行有载体（<see cref="SessionFacts.Diagnostics"/>），且<b>不含行内容</b>。</summary>
    /// <remarks>诊断包是给作者看的（<c>23</c> 附六），而行内容可能整段是玩家对话。所以只有行号 + 实际吞掉的异常类型；
    /// 这条测试里那条坏行是<b>带着正文</b>坏掉的（缺 <c>type</c> 的合法 JSON），正文不许出现在诊断里。</remarks>
    [Fact]
    public async Task Broken_lines_show_up_in_Diagnostics_without_their_content()
    {
        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, SessionPath);

        // 手写一份两行坏掉的文件：header / 好行 / 带正文的坏行 / 好行 / 半行
        await files.AppendLineAsync(SessionPath, EntrySerializer.Serialize(Header()), CancellationToken.None);
        await files.AppendLineAsync(SessionPath, EntrySerializer.Serialize(User("u1", null, "药老，在吗？", 1)), CancellationToken.None);
        await files.AppendLineAsync(SessionPath, "{\"id\":\"u2\",\"content\":\"秘密台词：不要外传\"}", CancellationToken.None);
        await files.AppendLineAsync(SessionPath, EntrySerializer.Serialize(Assistant("a1", "u1", 2)), CancellationToken.None);
        await files.AppendLineAsync(SessionPath, "{\"id\":\"u3\"", CancellationToken.None);

        var loaded = await store.ReadAllAsync(CancellationToken.None);   // 读盘是工厂的事：先把坏行计数刷出来
        Assert.Equal(2, store.LastSkippedLineCount);

        var facts = SessionFacts.Create(store, "w1", "yaolao/chat", files);
        facts.LoadFrom(loaded);

        // 同一个 LoadFrom 的另一半：SessionId 与 Header 都沿用文件里那一份（跨恢复不变，导出照抄）。
        Assert.Equal("8f3a7c21", facts.SessionId);
        Assert.Equal("8f3a7c21", facts.Header.Id);

        Assert.Equal(2, facts.Diagnostics.Count);
        Assert.StartsWith("L3: ", facts.Diagnostics[0].Message);         // 行号：缺 type 的那一行
        Assert.StartsWith("L5: ", facts.Diagnostics[1].Message);         // 行号：半行
        foreach (var diagnostic in facts.Diagnostics)
        {
            // 行号 + **实际吞掉的那个异常类型**，别的什么都没有。
            // 不钉具体是哪个异常：它随 STJ 版本漂移（同一份半行在 8.0.5 与 10 上不是同一种），
            // EntrySerializer 的注释已说明它只该当线索、不该当稳定分类。
            Assert.Matches(@"^L\d+: \w+Exception$", diagnostic.Message);
            Assert.Equal(SessionPath, diagnostic.SourcePath);            // 哪份文件
            Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
            Assert.DoesNotContain("秘密台词", diagnostic.Message);        // 不带正文
        }

        // 坏行被跳过，好行照常在索引里（丢一条比整段打不开好）
        Assert.Equal(2, facts.Tail(10, null).Count);
    }

    /// <summary>Ruling 11：导出<b>不许</b>写回源会话文件——那是一次整份覆盖，被放弃的分支永久消失。</summary>
    /// <remarks>守卫要认"同一个文件的几种写法"（<c>/</c> 与 <c>\</c>、大小写），否则换个写法就绕过去了；
    /// 也不能退化成"一律拒"——正常导出到旁边那份文件必须成。</remarks>
    [Fact]
    public async Task Export_refuses_to_overwrite_the_session_it_exports_from()
    {
        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, SessionPath);
        var facts = SessionFacts.Create(store, "w1", "yaolao/chat", files);

        await facts.AppendAsync(User("u1", null, "药老，在吗？", 1), CancellationToken.None);
        var before = files.Snapshot()[SessionPath];

        foreach (var same in new[] { SessionPath, SessionPath.Replace('/', '\\'), SessionPath.ToUpperInvariant() })
        {
            var ex = await Assert.ThrowsAsync<ArgumentException>(
                () => facts.ExportAsync(same, CancellationToken.None));
            Assert.Contains("源会话", ex.Message);
        }

        Assert.Equal(before, files.Snapshot()[SessionPath]);   // 源文件一个字节都没变

        const string copy = "World_w1/sessions/yaolao_chat-copy.jsonl";
        Assert.Equal(copy, await facts.ExportAsync(copy, CancellationToken.None));
        Assert.True(await files.ExistsAsync(copy, CancellationToken.None));
    }

    // 一整份文件的每一行（JSONL 用 \n 拼回，见 MemoryFileStore.Snapshot）。
    private static string[] Lines(MemoryFileStore files, string path) => files.Snapshot()[path].Split('\n');

    /// <summary>包一层真实 store，注入两件 <see cref="JsonlSessionStore"/> 自己造不出来的事：写失败、写卡住。</summary>
    private sealed class ControlledStore : ISessionStore
    {
        private readonly ISessionStore _inner;
        private TaskCompletionSource<bool>? _gate;

        public ControlledStore(ISessionStore inner) => _inner = inner;

        /// <summary>下一次 <see cref="AppendAsync"/> 直接抛（只抛一次）。</summary>
        public bool FailNextAppend { get; set; }

        /// <summary>追加被调用了几次（含失败的）。</summary>
        public int AppendCalls { get; private set; }

        /// <summary>刷盘被调用了几次。</summary>
        public int FlushCalls { get; private set; }

        /// <summary>卡住之后的每一次 append：先等闸门，再真正写。</summary>
        public void Close() => _gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>放行（闸门一经放行就一直开着）。</summary>
        public void Open() => _gate?.TrySetResult(true);

        public string? Location => _inner.Location;

        public bool Exists => _inner.Exists;

        public async Task AppendAsync(FileEntry entry, CancellationToken ct)
        {
            AppendCalls++;

            if (_gate is { } gate) await gate.Task.ConfigureAwait(false);

            if (FailNextAppend)
            {
                FailNextAppend = false;
                throw new IOException("测试注入的写失败");
            }

            await _inner.AppendAsync(entry, ct).ConfigureAwait(false);
        }

        public Task<IReadOnlyList<FileEntry>> ReadAllAsync(CancellationToken ct) => _inner.ReadAllAsync(ct);

        public Task FlushAsync(CancellationToken ct)
        {
            FlushCalls++;
            return _inner.FlushAsync(ct);
        }

        public Task DeleteAsync(CancellationToken ct) => _inner.DeleteAsync(ct);
    }

    /// <summary>没有物理位置的 <see cref="ISessionStore"/>（内存实现的样子）：导出只读它的 <see cref="Location"/>。</summary>
    private sealed class PhysicalPathlessStore : ISessionStore
    {
        public string? Location => null;

        public bool Exists => false;

        // 导出不该碰这些成员：碰了说明它在读会话内容而不是走 index.Path，这里直接炸掉暴露出来。
        public Task AppendAsync(FileEntry entry, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<FileEntry>> ReadAllAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task FlushAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task DeleteAsync(CancellationToken ct) => throw new NotSupportedException();
    }
}
