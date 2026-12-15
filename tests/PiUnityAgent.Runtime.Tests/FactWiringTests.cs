using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Contracts;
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

    /// <summary>并发：主线程改名 × loop 的首条消息（懒创建那一刻）——名字不许丢，也不许写乱。</summary>
    /// <remarks>
    /// <para><b>为什么这条会红</b>：P5.4 起 <c>SetSessionName</c> 是主线程可调的 public 同步方法，而 loop 同时在池线程上
    /// <c>AppendAsync</c>。两者的写窗口只有懒创建那一刻（<c>!_headerWritten</c>），都往 <c>_pendingSetup</c> 里 Add；
    /// 而 <c>WriteSetupFirstAsync</c> 跨 <c>await</c> 按索引遍历这份列表、最后 <c>RemoveRange</c> 摘掉已写的。
    /// 不锁的话，Add 撞进"遍历 / 摘除"里就会漏写或直接被 <c>RemoveRange</c> 吞掉——名字既不在文件里、也不在队列里。</para>
    /// <para><b>每轮一份全新的 SessionFacts</b>：文件一建起来 <c>_headerWritten</c> 就为真，之后改名走 <c>_pendingWrites</c>，
    /// 不再是这条要测的窗口。所以要靠轮数堆碰撞概率，不能在同一实例上循环。</para>
    /// <para><b>两个线程用同一道起跑线</b>（<see cref="ManualResetEventSlim"/>）：不加它时两边的窗口经常错开，
    /// 200 轮也撞不上一次；加了才在每轮里真正把 Add 塞进遍历/摘除中间。</para>
    /// <para>断言口径（不削弱）：<b>没有异常</b>，且 <c>ReadAllAsync</c> 读回来的条目里<b>有一条 <see cref="SessionInfoEntry"/>、
    /// <c>Name == "n"</c></b>。名字落下去了就算赢——行序（改名在消息前）由 <c>First_write_order_is_header_then_pending_then_the_trigger</c> 钉。</para>
    /// </remarks>
    [Fact]
    public async Task Concurrent_SetSessionName_and_first_append_does_not_lose_the_name()
    {
        const int Rounds = 500;

        for (var round = 0; round < Rounds; round++)
        {
            var files = new MemoryFileStore();
            var store = new JsonlSessionStore(files, SessionPath);
            var facts = SessionFacts.Create(store, "w1", "yaolao/chat", files);

            using var start = new ManualResetEventSlim(false);

            var renamer = Task.Run(() =>
            {
                start.Wait();
                facts.SetSessionName("n");
            });

            var appender = Task.Run(async () =>
            {
                start.Wait();
                await facts.AppendAsync(User("u1", null, "药老，在吗？", 1), CancellationToken.None);
            });

            start.Set();
            await Task.WhenAll(renamer, appender);   // 任何一边抛（NullReferenceException / ArgumentOutOfRangeException）都算红
            await facts.FlushAsync(CancellationToken.None);

            // 文件必须存在，且里面有那条改名。
            Assert.True(await files.ExistsAsync(SessionPath, CancellationToken.None));
            var entries = await store.ReadAllAsync(CancellationToken.None);

            var info = entries.OfType<SessionInfoEntry>().ToList();
            Assert.True(
                info.Count == 1 && info[0].Name == "n",
                "第 " + round + " 轮：文件里的 session_info 是 " +
                (info.Count == 0 ? "（一条都没有）" : string.Join(",", info.Select(e => e.Name ?? "<null>"))) +
                "；总行数 " + entries.Count);

            Assert.Single(entries.OfType<MessageEntry>());   // 消息本身不许丢（触发的就是它）
            Assert.Equal("n", facts.SessionName);            // 内存侧也还是它
        }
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

    /// <summary>I1（review 后改行为）：`GetHistoryAsync` 只翻<b>当前分支</b>，被放弃的分支不进历史。</summary>
    /// <remarks><para>样本与 <c>Export_writes_header_plus_the_current_branch_only</c> 同形：文件 5 条
    /// （<c>u1 a1 u2 a2 u3</c>），<c>u2/a2</c> 是 <c>u1</c> 之后分叉、又被放弃的线，leaf 是 <c>u3</c>，所以分支只有 3 条。</para>
    /// <para>走 <c>LoadFrom</c> 而不是 <c>AppendAsync</c>：分叉是 P5.4 的 navigate 造的，<c>AppendAsync</c> 只会一路往后接。</para>
    /// <para>为什么这条必须存在：`GetHistoryAsync` 是 mod 唯一的历史读面（`EntryIndex.Path` 是 internal），
    /// 而"重新生成"之后旧回答与新回答若并排出现，`Kinds` / `Roles` / `SearchText` 一个都筛不掉。</para></remarks>
    [Fact]
    public async Task History_only_returns_the_current_branch()
    {
        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, SessionPath);

        await files.AppendLineAsync(SessionPath, EntrySerializer.Serialize(Header()), CancellationToken.None);
        await files.AppendLineAsync(SessionPath, EntrySerializer.Serialize(User("u1", null, "药老，在吗？", 1)), CancellationToken.None);
        await files.AppendLineAsync(SessionPath, EntrySerializer.Serialize(Assistant("a1", "u1", 2)), CancellationToken.None);
        await files.AppendLineAsync(SessionPath, EntrySerializer.Serialize(User("u2", "u1", "被放弃的提问", 3)), CancellationToken.None);
        await files.AppendLineAsync(SessionPath, EntrySerializer.Serialize(Assistant("a2", "u2", 4)), CancellationToken.None);
        await files.AppendLineAsync(SessionPath, EntrySerializer.Serialize(User("u3", "a1", "那丹药呢？", 5)), CancellationToken.None);

        var facts = SessionFacts.Create(store, "w1", "yaolao/chat", files);
        facts.LoadFrom(await store.ReadAllAsync(CancellationToken.None));

        Assert.Equal(3, facts.Index.Path.Count);   // 分支：u1 → a1 → u3（文件里是 5 条）

        var page = await facts.HistoryAsync(new HistoryQuery(Limit: 50), CancellationToken.None);

        Assert.Equal(3, page.Items.Count);                                     // ← 改之前这里是 5
        Assert.Equal(new[] { "u1", "a1", "u3" }, page.Items.Select(e => e.Id).ToArray());   // 分支顺序（旧→新）
        Assert.False(page.HasMore);
        Assert.Null(page.NextCursor);
    }

    /// <summary>I4：`Backward` + 中间游标——从游标的<b>前一条</b>开始取，游标自己不出现在结果里。</summary>
    [Fact]
    public async Task History_backward_from_a_middle_cursor_starts_before_it()
    {
        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, SessionPath);
        var facts = SessionFacts.Create(store, "w1", "yaolao/chat", files);

        // 分支：m1 → a1 → m2 → a2 → m3（AppendAsync 一路往后接，正好是线性分支）
        var m1 = await facts.AppendAsync(User("m1", null, "一", 1), CancellationToken.None);
        await facts.AppendAsync(Assistant("a1", "m1", 2), CancellationToken.None);
        var m2 = await facts.AppendAsync(User("m2", null, "二", 3), CancellationToken.None);
        var a2 = await facts.AppendAsync(Assistant("a2", "m2", 4), CancellationToken.None);
        var m3 = await facts.AppendAsync(User("m3", null, "三", 5), CancellationToken.None);

        var page = await facts.HistoryAsync(new HistoryQuery(Cursor: m3.Id, Limit: 2), CancellationToken.None);

        Assert.Equal(new[] { m2.Id, a2.Id }, page.Items.Select(e => e.Id).ToArray());   // 比 m3 早的最近两条，旧→新
        Assert.True(page.HasMore);                                                     // 更早还有 a1 / m1
        Assert.Equal(m2.Id, page.NextCursor);                                          // 本页最早那条
        Assert.DoesNotContain(m3.Id, page.Items.Select(e => e.Id));                     // 游标自己不给
    }

    /// <summary>I4：末页 `HasMore == false` 且 `NextCursor == null`（§4.6「没有更多 → null」）。</summary>
    /// <remarks>两页翻到底：第一页给游标，第二页给 null。末页还给一个 id 会骗调用方再翻一次空页。</remarks>
    [Fact]
    public async Task History_last_page_has_no_more_and_a_null_cursor()
    {
        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, SessionPath);
        var facts = SessionFacts.Create(store, "w1", "yaolao/chat", files);

        var m1 = await facts.AppendAsync(User("m1", null, "一", 1), CancellationToken.None);
        var a1 = await facts.AppendAsync(Assistant("a1", "m1", 2), CancellationToken.None);
        var m2 = await facts.AppendAsync(User("m2", null, "二", 3), CancellationToken.None);

        var first = await facts.HistoryAsync(new HistoryQuery(Limit: 2), CancellationToken.None);
        Assert.Equal(new[] { a1.Id, m2.Id }, first.Items.Select(e => e.Id).ToArray());   // 末尾 2 条
        Assert.True(first.HasMore);
        Assert.Equal(a1.Id, first.NextCursor);

        var last = await facts.HistoryAsync(new HistoryQuery(Cursor: first.NextCursor, Limit: 2), CancellationToken.None);
        Assert.Single(last.Items);
        Assert.Equal(m1.Id, last.Items[0].Id);
        Assert.False(last.HasMore);
        Assert.Null(last.NextCursor);   // ← 这一版之前给的是 m1.Id
    }

    /// <summary>I4：`Kinds` / `Roles` / `SearchText` 三个过滤器（review 说 T10 不会覆盖它们）。</summary>
    /// <remarks><para><c>Kinds == null</c> 不是"不过滤"：除 <see cref="EntryKind.Custom"/> 外全部（<c>19</c> v5.32）。
    /// 这条顺便证明 `Custom` 条目不会混进默认历史。</para>
    /// <para><c>Roles</c> 只对 message 生效；<c>SearchText</c> 只搜 message 的正文且忽略大小写；
    /// <c>Limit &lt;= 0</c> 视为 1。</para></remarks>
    [Fact]
    public async Task History_filters_narrow_by_kind_role_and_case_insensitive_text()
    {
        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, SessionPath);
        var facts = SessionFacts.Create(store, "w1", "yaolao/chat", files);

        var u1 = await facts.AppendAsync(User("u1", null, "药老，在吗？", 1), CancellationToken.None);
        var a1 = await facts.AppendAsync(Assistant("a1", "u1", 2), CancellationToken.None);
        var u2 = await facts.AppendAsync(User("u2", "a1", "Healing Pill", 3), CancellationToken.None);
        var c1 = await facts.AppendAsync(new CustomEntry { CustomType = "mod.note" }, CancellationToken.None);

        // 默认：除 Custom 外全部
        var all = await facts.HistoryAsync(new HistoryQuery(Limit: 50), CancellationToken.None);
        Assert.Equal(new[] { u1.Id, a1.Id, u2.Id }, all.Items.Select(e => e.Id).ToArray());
        Assert.DoesNotContain(c1.Id, all.Items.Select(e => e.Id));

        // Kinds 显式给 Custom：只剩它
        var custom = await facts.HistoryAsync(
            new HistoryQuery(Limit: 50, Kinds: new[] { EntryKind.Custom }), CancellationToken.None);
        Assert.Equal(c1.Id, Assert.Single(custom.Items).Id);

        // Roles 只对 message 生效：assistant 被筛掉
        var users = await facts.HistoryAsync(
            new HistoryQuery(Limit: 50, Roles: new[] { MessageRole.User }), CancellationToken.None);
        Assert.Equal(new[] { u1.Id, u2.Id }, users.Items.Select(e => e.Id).ToArray());

        // SearchText：只搜 message 正文，忽略大小写（"healing" 命中 "Healing Pill"）
        var searched = await facts.HistoryAsync(
            new HistoryQuery(Limit: 50, SearchText: "healing"), CancellationToken.None);
        Assert.Equal(u2.Id, Assert.Single(searched.Items).Id);

        // Limit <= 0 视为 1，取的是分支末尾那一条
        var one = await facts.HistoryAsync(new HistoryQuery(Limit: 0), CancellationToken.None);
        Assert.Equal(u2.Id, Assert.Single(one.Items).Id);
    }

    /// <summary>I3：header 里的 key 与请求的 key 不一致 → 一条诊断，然后<b>按 header 走</b>（<c>20</c> §1.2 / spec §4.4）。</summary>
    /// <remarks><para><c>JsonlSessionStore</c> 只拿一条 sanitize 过的相对路径，不知道原始 key；`LoadFrom` 是唯一
    /// 同时看得见构造时的 <c>_key</c> 与 <c>header.Key</c> 的地方，所以判定只能在这里做。</para>
    /// <para><b>不贴文件路径</b>：路径只作提示，而且它那一截就是 key 的 sanitize 结果（<c>a/b</c> 与 <c>a_b</c> 撞名时
    /// 贴上去只会绕晕人）。说清"哪两个 key"就够了。</para></remarks>
    [Fact]
    public async Task A_header_key_that_differs_from_the_request_is_reported_as_a_diagnostic()
    {
        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, SessionPath);

        await files.AppendLineAsync(SessionPath, EntrySerializer.Serialize(new SessionHeader
        {
            Version = 1,
            Id = "deadbeef",
            WorldId = "w1",
            Key = "other/key",              // 与下面 Create 的 key 不同（路径是 yaolao_chat.jsonl）
            CreatedAtUtcTicks = 1764000000000L,
        }), CancellationToken.None);

        var facts = SessionFacts.Create(store, "w1", "yaolao/chat", files);
        facts.LoadFrom(await store.ReadAllAsync(CancellationToken.None));

        var diagnostic = Assert.Single(facts.Diagnostics);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Contains("other/key", diagnostic.Message);        // 说清是哪个 key
        Assert.Contains("yaolao/chat", diagnostic.Message);
        Assert.DoesNotContain("World_w1", diagnostic.Message);     // 不贴文件路径
        Assert.DoesNotContain(".jsonl", diagnostic.Message);
        Assert.Equal(string.Empty, diagnostic.SourcePath);

        Assert.Equal("other/key", facts.Header.Key);              // 以 header 为准，不抛
    }

    // ———————————————————————————————————————————————————————————————————————————
    // SessionHost 的接线（P5.2 Task 6）：store 注入 / 7 个成员的对外面 / ③ 真 flush / 删文件 / 读盘恢复
    // 这一组一律**经 ISessionHost 拿会话**——工厂与容器怎么拼的只有从这条路上才看得见。
    // ———————————————————————————————————————————————————————————————————————————

    /// <summary>T7 的成员面：<c>SessionFile</c> 懒创建——首条对话之前是 <c>null</c>，之后是灌进去的那条路径。</summary>
    /// <remarks>路径不是调用方给的，是容器算的：<c>World_&lt;worldId&gt;/sessions/&lt;sanitize(key)&gt;.jsonl</c>。
    /// 断言整条路径（而不是"非 null"）顺手钉住三件事：worldId 真的传进了工厂、key 过了 <c>Sanitize</c>、
    /// 目录形状没变。</remarks>
    [Fact]
    public async Task Session_file_is_null_before_the_first_message_and_set_after()
    {
        var files = new MemoryFileStore();
        await using var h = new SessionHost(new TestHost(files), new PiSettings(), "w1");
        var session = Assert.IsType<AgentSession>(await h.GetOrCreateSessionAsync("yaolao/chat", null, default));

        Assert.Null(session.SessionFile);            // 懒创建：没聊过就没有文件
        Assert.Empty(files.Snapshot());              // 也不是"建了个空文件"

        await session.Facts.AppendAsync(User("u1", null, "药老，在吗？", 1), CancellationToken.None);

        Assert.Equal("World_w1/sessions/yaolao_chat.jsonl", session.SessionFile);
        Assert.True(await files.ExistsAsync(session.SessionFile!, CancellationToken.None));   // 真的写了，不是只回了个名字
    }

    /// <summary>T12：<c>SessionName</c> <b>只给三级兜底的第一级</b>，后两级由消费方拼。</summary>
    /// <remarks>
    /// <para>三级 = <c>SessionName ?? DisplayName ?? Key 末段</c>（spec §4.6）。第 2 级是
    /// <see cref="AgentSessionOptions.DisplayName"/>（<c>DisplayName</c> 成员归 P5.4，现在 throw），第 3 级是 key 末段
    /// （消费方从 <see cref="AgentSession.Key"/> 切）。拼进 <c>SessionName</c> 会让"没名字"与"名字正好等于显示名"分不出来。</para>
    /// <para>"清空名字"（末条 <c>Name</c> 为 <c>null</c> → 本成员回 <c>null</c>、不回退上一条）在 <b>public 面不可达</b>：
    /// <see cref="IAgentSessionControl.SetSessionName"/> 的参数是非空 <c>string</c>。那条路只在 <c>SessionFacts</c>
    /// 自己那一层（<c>FactIndexTests</c> 的口径），本测试不替它编一个 <c>null!</c>。</para>
    /// </remarks>
    [Fact]
    public async Task Session_name_falls_back_through_three_levels()
    {
        var files = new MemoryFileStore();
        await using var h = new SessionHost(new TestHost(files), new PiSettings(), "w1");
        var opts = new AgentSessionOptions("yaolao/chat", string.Empty, Array.Empty<ITool>())
        {
            DisplayName = "药老",
        };
        var session = Assert.IsType<AgentSession>(await h.GetOrCreateSessionAsync("yaolao/chat", opts, default));

        Assert.Null(session.SessionName);                    // 第 1 级：文件里一条 session_info 都没有
        Assert.Equal("药老", session.Options.DisplayName);    // 第 2 级：本层只把它留在 options 里，不并进 SessionName
        Assert.Equal("yaolao/chat", session.Key);            // 第 3 级：末段 "chat" 由消费方切

        session.SetSessionName("药老本名");
        Assert.Equal("药老本名", session.SessionName);       // 第 1 级非空 → 后两级不参与

        session.SetSessionName("药老本名二");
        Assert.Equal("药老本名二", session.SessionName);     // 末条 session_info 生效（不是第一条）
    }

    /// <summary>T15：换档五步的第 ③ 步**真的等 flush**，而且等它的时候档还没换。</summary>
    /// <remarks>
    /// <para>两条断言各钉一半：<c>switching.IsCompleted == false</c> + <c>FlushCalls == 1</c> 证明"③ 不是空转"（它在等），
    /// <c>FirstFlushWorldId == "w1"</c> 证明"③ 在改档之前"（<c>_worldId = worldId</c> 是第 ⑤ 步之后的事）。</para>
    /// <para>先聊一句才让这把闸门有意义：没落过盘的会话 <c>FlushAsync</c> 直接返回（"flush 不建文件"），
    /// 那就测不到 ③ 是否被 await。</para>
    /// <para><b>P5.4 Task 10 起总数是 1 不是 2</b>（spec §4.9）：五步收进 <c>AgentSession.DisposeAsync</c> 内部
    /// （<c>CloseLiveAsync</c> 只调 <c>BeginClosing</c> + <c>DisposeAsync</c>，不再自己 <c>FlushAsync</c>），
    /// 所以 flush 只有 <c>DisposeAsync</c> 的 ③ 这一次。原先的 "2" 编码的是 CloseLive 与 DisposeAsync 的有意重复 flush，
    /// 那条重复已被 spec §4.9 删除——断言收紧成"恰好一次"，仍然钉住换档会等在 flush 上、且在 flush 时还是旧档。</para>
    /// </remarks>
    [Fact]
    public async Task Set_world_flushes_before_switching()
    {
        var files = new MemoryFileStore();
        var store = new GatedFlushStore(new JsonlSessionStore(files, SessionPath));
        await using var h = new SessionHost(new TestHost(files), new PiSettings(), "w1");
        store.WorldId = () => h.WorldId;

        var opts = new AgentSessionOptions("yaolao/chat", string.Empty, Array.Empty<ITool>()) { Store = store };
        var session = Assert.IsType<AgentSession>(await h.GetOrCreateSessionAsync("yaolao/chat", opts, default));
        await session.Facts.AppendAsync(User("u1", null, "药老，在吗？", 1), CancellationToken.None);

        store.Close();                                  // 让 ③ 卡住（不会自己完成）
        var switching = h.SetWorldAsync("w2", default);

        Assert.False(switching.IsCompleted);            // 真的停在 ③：flush 没回来就不改档
        Assert.Equal(1, store.FlushCalls);              // 恰好这一次（后面的都发生在放行之后）
        Assert.Equal("w1", store.FirstFlushWorldId);    // ← flush 那一刻读到的还是旧档
        Assert.Equal("w1", h.WorldId);

        store.Open();
        await switching;

        Assert.Equal("w2", h.WorldId);                  // 五步走完才改档
        Assert.Equal(0, h.LiveCount);

        // 一次 flush：就在 DisposeAsync 的 ③（spec §4.9：容器不再单独 flush，flush 在 abort / 等门之后）。
        // 少一次或两次都说明五步被拆到两个类里了——上面 "IsCompleted == false" 分辨不出这一点，总数才是存在性证据。
        Assert.Equal(1, store.FlushCalls);
    }

    /// <summary><c>DeleteAsync</c> 真的把会话文件删了（不是只把它移出 <c>_live</c>）。</summary>
    /// <remarks><b>这条是"store 必须在 DisposeAsync 之前取"的唯一证据</b>：<see cref="SessionFacts.Dispose"/> 会把
    /// <c>_store</c> 置 <c>null</c>，先 Dispose 再读 <c>Facts.Store</c> 的实现会拿到 <c>null</c> —— 文件留着、
    /// <c>DeleteAsync</c> 照样返回 <c>true</c>，而那是最贵的一种假成功。</remarks>
    [Fact]
    public async Task Delete_removes_the_session_file()
    {
        var files = new MemoryFileStore();
        await using var h = new SessionHost(new TestHost(files), new PiSettings(), "w1");
        var session = Assert.IsType<AgentSession>(await h.GetOrCreateSessionAsync("yaolao/chat", null, default));

        await session.Facts.AppendAsync(User("u1", null, "药老，在吗？", 1), CancellationToken.None);
        var path = session.Facts.SessionFile!;
        Assert.True(await files.ExistsAsync(path, CancellationToken.None));

        Assert.True(await h.DeleteAsync("yaolao/chat", default));

        Assert.False(await files.ExistsAsync(path, CancellationToken.None));   // 文件没了
        Assert.Empty(files.Snapshot());
        Assert.Equal(0, h.LiveCount);
    }

    /// <summary>第 ② 步真的读盘：文件在 → 索引、<c>SessionId</c>、历史都从文件恢复。</summary>
    /// <remarks>盖的是"装配时恢复一份已有会话"这条以前完全没走过的路（P5.1 的 <c>Create</c> 只建空索引）：
    /// <c>Header</c> 与 <c>SessionId</c> 必须沿用文件里那一份（<c>20</c> §11.2——否则 mod 存的 id 全失效）。</remarks>
    [Fact]
    public async Task Resume_reads_the_file_back_into_the_index()
    {
        var files = new MemoryFileStore();
        await files.AppendLineAsync(SessionPath, EntrySerializer.Serialize(Header()), CancellationToken.None);
        await files.AppendLineAsync(SessionPath, EntrySerializer.Serialize(User("u1", null, "药老，在吗？", 1)), CancellationToken.None);
        await files.AppendLineAsync(SessionPath, EntrySerializer.Serialize(Assistant("a1", "u1", 2)), CancellationToken.None);

        await using var h = new SessionHost(new TestHost(files), new PiSettings(), "w1");
        var session = Assert.IsType<AgentSession>(await h.GetOrCreateSessionAsync("yaolao/chat", null, default));

        Assert.Equal("8f3a7c21", session.Facts.SessionId);       // header 的 Id，不是新发的 Guid
        Assert.Equal(SessionPath, session.SessionFile);           // 文件已经在了（不是懒创建的空会话）
        Assert.Equal(2, session.GetRecentEntries(10).Count);      // GetRecentEntries 也通了

        var page = await session.GetHistoryAsync(new HistoryQuery(Limit: 50), CancellationToken.None);
        Assert.Equal(new[] { "u1", "a1" }, page.Items.Select(e => e.Id).ToArray());
        Assert.False(page.HasMore);
        Assert.Null(page.NextCursor);
    }

    /// <summary>I2：<c>GetForkPointsAsync</c> 经 <c>AgentSession</c> 出去，且只数<b>当前分支</b>上的 user 消息。</summary>
    /// <remarks>
    /// <para>样本与 <c>History_only_returns_the_current_branch</c> 同形：文件 5 条（<c>u1 a1 u2 a2 u3</c>），
    /// <c>u2/a2</c> 是 <c>u1</c> 之后分叉又被放弃的一条线，leaf 是 <c>u3</c>（挂 <c>a1</c>）。
    /// 分支 = <c>u1 → a1 → u3</c>，里面有 2 条 user 消息 → 2 个分叉点；被放弃的 <c>u2</c> 一条都不许出现
    /// （玩家点它的"回退"会跳进一个已经不在分支上的位置）。</para>
    /// <para>走 <c>LoadFrom</c> 而不是 <c>AppendAsync</c>：分叉是 P5.4 的 navigate 造的，<c>AppendAsync</c> 只会一路往后接。
    /// 这条钉的是<b>接线</b>（成员真的转发出去了），算法的口径在 <c>FactIndexTests</c>。</para>
    /// </remarks>
    [Fact]
    public async Task Fork_points_come_from_the_current_branch_only()
    {
        var files = new MemoryFileStore();
        await files.AppendLineAsync(SessionPath, EntrySerializer.Serialize(Header()), CancellationToken.None);
        await files.AppendLineAsync(SessionPath, EntrySerializer.Serialize(User("u1", null, "药老，在吗？", 1)), CancellationToken.None);
        await files.AppendLineAsync(SessionPath, EntrySerializer.Serialize(Assistant("a1", "u1", 2)), CancellationToken.None);
        await files.AppendLineAsync(SessionPath, EntrySerializer.Serialize(User("u2", "u1", "被放弃的提问", 3)), CancellationToken.None);
        await files.AppendLineAsync(SessionPath, EntrySerializer.Serialize(Assistant("a2", "u2", 4)), CancellationToken.None);
        await files.AppendLineAsync(SessionPath, EntrySerializer.Serialize(User("u3", "a1", "那丹药呢？", 5)), CancellationToken.None);

        await using var h = new SessionHost(new TestHost(files), new PiSettings(), "w1");
        var session = Assert.IsType<AgentSession>(await h.GetOrCreateSessionAsync("yaolao/chat", null, default));

        var points = await session.GetForkPointsAsync(CancellationToken.None);

        Assert.Equal(2, points.Count);                       // 分支上 2 条 user，不是文件里的 3 条
        Assert.Equal(new[] { "u1", "u3" }, points.Select(p => p.EntryId).ToArray());   // root→leaf 顺序
        Assert.Equal(new[] { 0, 1 }, points.Select(p => p.TurnIndex).ToArray());
        Assert.Equal("药老，在吗？", points[0].Text);
        Assert.DoesNotContain("u2", points.Select(p => p.EntryId));   // 被放弃的那条不在当前分支上
    }

    /// <summary>I2：<c>ExportJsonlAsync</c> 经 <c>AgentSession</c> 出去，写的是<b>当前分支</b>、返回相对路径。</summary>
    /// <remarks>
    /// <para>导出是"header + <see cref="EntryIndex.Path"/>"，与历史 / 分叉点同一个家族的口径；行数断言直接用
    /// <c>1 + Path.Count</c>，而不是写死 4——分支变长时这条测试仍然说的是同一件事。</para>
    /// <para>相对路径的三条判据（<c>IFileStore</c> 的口径）：没有盘符冒号、不以 <c>/</c> 开头、分隔符只用 <c>/</c>。
    /// 源会话文件必须还在且一字未变（Ruling 11：导出写的是另一份文件）。</para>
    /// </remarks>
    [Fact]
    public async Task Export_through_AgentSession_writes_the_current_branch()
    {
        var files = new MemoryFileStore();
        await using var h = new SessionHost(new TestHost(files), new PiSettings(), "w1");
        var session = Assert.IsType<AgentSession>(await h.GetOrCreateSessionAsync("yaolao/chat", null, default));

        // AppendAsync 会 Stamp（重发 id 与 parentId），所以 id 从返回值拿，不能用手写的那几个
        var u1 = await session.Facts.AppendAsync(User("u1", null, "药老，在吗？", 1), CancellationToken.None);
        var a1 = await session.Facts.AppendAsync(Assistant("a1", "u1", 2), CancellationToken.None);
        var u2 = await session.Facts.AppendAsync(User("u2", "a1", "那丹药呢？", 3), CancellationToken.None);
        var source = files.Snapshot()[SessionPath];

        var path = await session.ExportJsonlAsync(null, CancellationToken.None);   // null = 由 Location 推默认名

        Assert.DoesNotContain(":", path);
        Assert.False(path.StartsWith("/", StringComparison.Ordinal));
        Assert.DoesNotContain("\\", path);
        Assert.StartsWith("World_w1/sessions/yaolao_chat-export-", path);
        Assert.EndsWith(".jsonl", path);

        // 导出整份写出（WriteAllTextAsync，末行带 \n），所以先把尾随换行去掉再数行
        var lines = files.Snapshot()[path].TrimEnd('\n').Split('\n');
        Assert.Equal(1 + session.Facts.Index.Path.Count, lines.Length);   // header + 当前分支（3 条 message）
        Assert.Equal(4, lines.Length);
        Assert.Contains("\"type\":\"session\"", lines[0]);

        // 分支顺序（root→leaf），不是"随便三条"：导出必须按 Path 写，且 u1/a1/u2 一条不少
        Assert.Contains("\"id\":\"" + u1.Id + "\"", lines[1]);
        Assert.Contains("\"id\":\"" + a1.Id + "\"", lines[2]);
        Assert.Contains("\"id\":\"" + u2.Id + "\"", lines[3]);           // leaf 在最后一行
        Assert.Contains("那丹药呢？", lines[3]);

        Assert.Equal(source, files.Snapshot()[SessionPath]);             // 源文件一字未变
    }

    /// <summary>I3：删文件失败 → <b>不摘条</b>（可重试）；第二次把文件真删掉才返回 true。</summary>
    /// <remarks>
    /// <para>第一次：<c>IFileStore.DeleteAsync</c> 抛 → 异常上抛、<c>_live.TryRemove</c> 不执行 → 条目仍在，文件也还在。</para>
    /// <para>第二次：会话已经关过了（<c>DisposeAsync</c> 幂等，直接返回），所以 <c>Facts.Store</c> 已是 null——
    /// store 必须从 <c>Options.Store</c> 回退取，否则这一遍会"返回 true 而文件还在"（最贵的假成功，
    /// 只是从第一次挪到了第二次）。这条断言就是那个回退的存在性证据。</para>
    /// </remarks>
    [Fact]
    public async Task Delete_retries_the_file_deletion_after_a_transient_failure()
    {
        var files = new FlakyDeleteFileStore(new MemoryFileStore());
        await using var h = new SessionHost(new TestHost(files), new PiSettings(), "w1");
        var session = Assert.IsType<AgentSession>(await h.GetOrCreateSessionAsync("yaolao/chat", null, default));

        await session.Facts.AppendAsync(User("u1", null, "药老，在吗？", 1), CancellationToken.None);
        var path = session.Facts.SessionFile!;
        Assert.True(await files.ExistsAsync(path, CancellationToken.None));

        files.FailDeletes = 1;
        var ex = await Assert.ThrowsAsync<IOException>(() => h.DeleteAsync("yaolao/chat", default));
        Assert.Equal("测试注入的删文件失败", ex.Message);          // 原样上抛，不吞也不换类型

        Assert.Equal(1, h.LiveCount);                             // 条目还在：失败停在"可重试"
        Assert.True(await files.ExistsAsync(path, CancellationToken.None));   // 文件也还在（没有假装删掉了）

        Assert.True(await h.DeleteAsync("yaolao/chat", default)); // 第二次（不再抛）真的删掉
        Assert.Equal(0, h.LiveCount);
        Assert.False(await files.ExistsAsync(path, CancellationToken.None));
    }

    /// <summary>I3 的另一半 / I1 的容器侧：一个会话的 flush 抛了，<b>其余会话照样关</b>（<c>23</c> 附二）。</summary>
    /// <remarks>
    /// <para>两个会话的 store <b>都</b>抛，是为了让断言与 <c>ConcurrentDictionary</c> 的枚举顺序无关：旧写法里
    /// 第一个抛就把循环打断，另一个必然留着没拆（哪个是"第一个"都成立）；新写法两个都拆。</para>
    /// <para>换档本身仍然失败（异常原样上抛、<see cref="SessionHost.WorldId"/> 不变）——"关得干净"与"换档成功"
    /// 是两件事，前者优先（否则容器里留着一批关不掉的对象）。</para>
    /// </remarks>
    [Fact]
    public async Task Set_world_still_closes_every_session_when_one_flush_throws()
    {
        var files = new MemoryFileStore();
        await using var h = new SessionHost(new TestHost(files), new PiSettings(), "w1");

        var sessions = new List<AgentSession>();
        foreach (var key in new[] { "a/chat", "b/chat" })
        {
            var store = new GatedFlushStore(
                new JsonlSessionStore(files, "World_w1/sessions/" + key.Replace('/', '_') + ".jsonl"))
            {
                ThrowOnFlush = true,
            };
            var opts = new AgentSessionOptions(key, string.Empty, Array.Empty<ITool>()) { Store = store };
            sessions.Add(Assert.IsType<AgentSession>(await h.GetOrCreateSessionAsync(key, opts, default)));
        }

        // 两个都要写过 header：一遍都没落过盘的会话 FlushAsync 第一句就 return，测不到这条路
        foreach (var session in sessions)
            await session.Facts.AppendAsync(User("u1", null, "药老，在吗？", 1), CancellationToken.None);

        var ex = await Assert.ThrowsAsync<IOException>(() => h.SetWorldAsync("w2", default));
        Assert.Equal("测试注入的 flush 失败", ex.Message);   // 原样上抛

        Assert.Equal("w1", h.WorldId);                       // 换档失败 → 档不换
        Assert.Equal(0, h.LiveCount);                        // 但容器已清空（⑤ 在 finally）

        foreach (var session in sessions)
        {
            // 终审 Finding D：AgentSession 的销毁位是 int `_disposeState`（Interlocked.Exchange 原子置位），1 = 已拆。
            var flag = typeof(AgentSession).GetField("_disposeState", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.True((int)flag!.GetValue(session)! == 1, "有一个会话的 ④ 被前一个会话的 flush 异常跳过了");
        }
    }

    // 一整份文件的每一行（JSONL 用 \n 拼回，见 MemoryFileStore.Snapshot）。
    private static string[] Lines(MemoryFileStore files, string path) => files.Snapshot()[path].Split('\n');

    /// <summary>包一层真实 <see cref="IFileStore"/>：前 N 次 <c>DeleteAsync</c> 抛（测"删失败 → 条目留着 → 重试"）。</summary>
    private sealed class FlakyDeleteFileStore : IFileStore
    {
        private readonly IFileStore _inner;

        public FlakyDeleteFileStore(IFileStore inner) => _inner = inner;

        /// <summary>还要失败几次（每失败一次减一）。</summary>
        public int FailDeletes { get; set; }

        public Task<bool> ExistsAsync(string relativePath, CancellationToken ct) => _inner.ExistsAsync(relativePath, ct);

        public Task<string?> ReadAllTextAsync(string relativePath, CancellationToken ct) => _inner.ReadAllTextAsync(relativePath, ct);

        public Task AppendLineAsync(string relativePath, string line, CancellationToken ct) => _inner.AppendLineAsync(relativePath, line, ct);

        public Task FlushAsync(string relativePath, CancellationToken ct) => _inner.FlushAsync(relativePath, ct);

        public Task WriteAllTextAsync(string relativePath, string content, CancellationToken ct) => _inner.WriteAllTextAsync(relativePath, content, ct);

        public Task<IReadOnlyList<string>> ListFilesAsync(string relativeDir, string searchPattern, CancellationToken ct)
            => _inner.ListFilesAsync(relativeDir, searchPattern, ct);

        public async Task DeleteAsync(string relativePath, CancellationToken ct)
        {
            if (FailDeletes > 0)
            {
                FailDeletes--;
                throw new IOException("测试注入的删文件失败");
            }

            await _inner.DeleteAsync(relativePath, ct).ConfigureAwait(false);
        }

        public IAsyncEnumerable<string> ReadLinesAsync(string relativePath, CancellationToken ct)
            => _inner.ReadLinesAsync(relativePath, ct);
    }
    private sealed class GatedFlushStore : ISessionStore
    {
        private readonly ISessionStore _inner;
        private TaskCompletionSource<bool>? _gate;

        public GatedFlushStore(ISessionStore inner) => _inner = inner;

        /// <summary>第一次 <see cref="FlushAsync"/> 发生时 <see cref="WorldId"/> 的读数（关闭五步的 ③ 必须在改档之前）。</summary>
        public string? FirstFlushWorldId { get; private set; }

        /// <summary><see cref="FlushAsync"/> 被调用了几次（P5.4 Task 10 起五步只在 <c>DisposeAsync</c> 内部，所以是一次）。</summary>
        public int FlushCalls { get; private set; }

        /// <summary>读当前档的回调（在 flush 那一刻调用，取的是"当时"的档）。</summary>
        public Func<string>? WorldId { get; set; }

        /// <summary>每一次 flush 都抛（测"一个会话抛了不跳过其余"）。</summary>
        public bool ThrowOnFlush { get; set; }

        /// <summary>卡住之后的每一次 flush：先等闸门，再真正刷。</summary>
        public void Close() => _gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>放行（闸门一经放行就一直开着）。</summary>
        public void Open() => _gate?.TrySetResult(true);

        public string? Location => _inner.Location;

        public bool Exists => _inner.Exists;

        public Task AppendAsync(FileEntry entry, CancellationToken ct) => _inner.AppendAsync(entry, ct);

        public Task<IReadOnlyList<FileEntry>> ReadAllAsync(CancellationToken ct) => _inner.ReadAllAsync(ct);

        public async Task FlushAsync(CancellationToken ct)
        {
            FlushCalls++;
            FirstFlushWorldId ??= WorldId?.Invoke();

            if (ThrowOnFlush) throw new IOException("测试注入的 flush 失败");

            if (_gate is { } gate) await gate.Task.ConfigureAwait(false);

            await _inner.FlushAsync(ct).ConfigureAwait(false);
        }

        public Task DeleteAsync(CancellationToken ct) => _inner.DeleteAsync(ct);
    }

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

    [Fact]
    public async Task AppendWithParent_async_writes_under_the_given_parent_and_moves_leaf()
    {
        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, "World_w1/sessions/k.jsonl");
        var facts = SessionFacts.Create(store, "w1", "k", files);
        var u1 = await facts.AppendAsync(new MessageEntry { Id = "u1", Message = new UserMessage { Content = MessageContent.From("一"), Timestamp = 1 } }, CancellationToken.None);
        await facts.AppendAsync(new MessageEntry { Id = "a1", Message = new UserMessage { Content = MessageContent.From("二"), Timestamp = 2 } }, CancellationToken.None);

        var branch = await facts.AppendWithParentAsync(u1.Id, new BranchSummaryEntry { FromId = u1.Id, Summary = "支线" }, CancellationToken.None);

        Assert.Equal(u1.Id, branch.ParentId);
        Assert.Equal(branch.Id, facts.Index.LeafId);
        Assert.Equal(new[] { u1.Id, branch.Id }, facts.Index.Path.Select(e => e.Id));
        await facts.FlushAsync(CancellationToken.None);
        var all = await store.ReadAllAsync(CancellationToken.None);
        Assert.Contains(all, e => e is BranchSummaryEntry b && b.Id == branch.Id && b.ParentId == u1.Id);
        Assert.Throws<ArgumentNullException>(() => facts.AppendWithParentSync(null!, new LabelEntry { Label = "x" }));
        Assert.Throws<ArgumentException>(() => facts.AppendWithParentSync("missing", new LabelEntry { Label = "x" }));
    }

    [Fact]
    public async Task AppendWithParent_sync_is_visible_immediately_and_written_on_flush()
    {
        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, "World_w1/sessions/k.jsonl");
        var facts = SessionFacts.Create(store, "w1", "k", files);
        var u1 = await facts.AppendAsync(new MessageEntry { Message = new UserMessage { Content = MessageContent.From("一"), Timestamp = 1 } }, CancellationToken.None);

        var label = facts.AppendWithParentSync(u1.Id, new LabelEntry { TargetId = u1.Id, Label = "名字" });
        Assert.Equal(u1.Id, label.ParentId);
        Assert.Equal(label.Id, facts.Index.LeafId);
        await facts.FlushAsync(CancellationToken.None);
        var all = await store.ReadAllAsync(CancellationToken.None);
        Assert.Contains(all, e => e is LabelEntry l && l.Id == label.Id && l.ParentId == u1.Id);
    }
}

public sealed class CustomEntryReadTests
{
    private static async Task<SessionFacts> SeedAsync()
    {
        var facts = SessionFacts.Create(null, "w1", "k", null);
        await facts.AppendAsync(new CustomEntry { CustomType = "mymod.state", Data = new JsonObject { ["a"] = 1 } }, CancellationToken.None);
        await facts.AppendAsync(new CustomEntry { CustomType = "other", Data = new JsonObject { ["x"] = 1 } }, CancellationToken.None);
        await facts.AppendAsync(new CustomEntry { CustomType = "mymod.state", Data = new JsonObject { ["a"] = 2 } }, CancellationToken.None);
        await facts.AppendAsync(new CustomEntry { CustomType = "mymod.state", Data = new JsonObject { ["a"] = 3 } }, CancellationToken.None);
        return facts;
    }

    [Fact]
    public async Task Returns_last_max_matching_custom_entries_old_to_new_with_id_and_timestamp()
    {
        var facts = await SeedAsync();

        var all = facts.GetCustomEntries("mymod.state", 50);
        Assert.Equal(new[] { 1, 2, 3 }, all.Select(s => s.Data!["a"]!.GetValue<int>()));
        var customs = facts.Index.Path.OfType<CustomEntry>().Where(c => c.CustomType == "mymod.state").ToArray();
        Assert.Equal(customs[0].Id, all[0].EntryId);
        Assert.Equal(customs[0].TimestampUtcTicks, all[0].TimestampUtcTicks);

        Assert.Equal(new[] { 2, 3 }, facts.GetCustomEntries("mymod.state", 2).Select(s => s.Data!["a"]!.GetValue<int>()));
        Assert.Single(facts.GetCustomEntries("other", 10));
        Assert.Empty(facts.GetCustomEntries("unknown", 10));
        Assert.Empty(facts.GetCustomEntries("mymod.state", 0));
        Assert.Empty(facts.GetCustomEntries(null!, 10));   // null customType 无匹配、不抛
    }
}
