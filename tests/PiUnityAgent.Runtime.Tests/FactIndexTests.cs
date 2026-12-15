using System;
using System.Collections.Generic;
using System.Linq;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Types;
using Xunit;

namespace PiUnityAgent.Runtime.Tests;

/// <summary><see cref="EntryIndex"/>：只判"对象成不成树"（spec §4.5），一行 IO 都不碰。</summary>
/// <remarks>
/// <para><b>全部用手写的 entry 列表构造</b>，不经过 <c>JsonlSessionStore</c>：索引的输入是"已经解析好的对象"，
/// 经过 store 只会把"行 ⇄ 对象"的问题混进来（Task 2 的测试已经在管那一层）。</para>
/// <para><b>Id 用可读的短串</b>（<c>u1</c> / <c>a1</c> / <c>s1</c>）：索引不校验格式，生产里的 8 位 hex 由
/// <see cref="EntryIndex.Stamp{T}"/> 负责。</para>
/// </remarks>
public class FactIndexTests
{
    // —— 三个小工厂：只填断言关心的字段（Id / ParentId / Message / 时间）——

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

    private static SessionInfoEntry Info(string id, string? parentId, string? name)
        => new SessionInfoEntry { Id = id, ParentId = parentId, Name = name };

    private static MessageEntry ToolResult(string id, string? parentId, long timestamp)
        => new MessageEntry
        {
            Id = id,
            ParentId = parentId,
            TimestampUtcTicks = timestamp,
            Message = new ToolResultMessage
            {
                ToolCallId = "call-1",
                ToolName = "read",
                Content = new ContentBlock[] { new TextContent { Text = "结果" } },
                IsError = false,
                Timestamp = timestamp,
            },
        };

    private static MessageEntry SystemPrompt(string id, string? parentId, long timestamp)
        => new MessageEntry
        {
            Id = id,
            ParentId = parentId,
            TimestampUtcTicks = timestamp,
            Message = new SystemMessage { Content = MessageContent.From("系统提示"), Timestamp = timestamp },
        };

    private static MessageEntry Leaf(string id, string? parentId)
        => new MessageEntry { Id = id, ParentId = parentId, TimestampUtcTicks = 1,
            Message = new UserMessage { Content = MessageContent.From(id), Timestamp = 1 } };

    private static string[] Ids(IEnumerable<SessionEntry> entries) => entries.Select(e => e.Id).ToArray();

    /// <summary>按序吐出候选的 <see cref="Func{TResult}"/>：让 <c>NewId</c> 的碰撞重试可确定性地钉住。</summary>
    private static Func<string> Candidates(params string[] ids)
    {
        var i = 0;
        return () => ids[i++];
    }

    [Fact]
    public void First_entry_is_the_root_and_the_last_one_is_the_leaf()
    {
        var index = new EntryIndex(new SessionEntry[]
        {
            User("a1", null, "开场", 1),
            Assistant("a2", "a1", 2),
            User("a3", "a2", "继续", 3),
        });

        Assert.Null(index.Get("a1")!.ParentId);
        Assert.Equal("a3", index.LeafId);
        Assert.Equal(new[] { "a1", "a2", "a3" }, Ids(index.Path));
        Assert.Equal(0, index.OrphanCount);
    }

    [Fact]
    public void Session_info_is_skipped_by_Path_but_still_holds_the_leaf()
    {
        // T8 / D-282：session_info 是正常的链节点（parentId 写当时的 leaf），但 Path 按 kind 跳过它。
        // 两件事必须同时成立——只做"跳过"不做"推进 leaf"就是改名后重开历史全丢。
        var index = new EntryIndex(new SessionEntry[]
        {
            User("a1", null, "开场", 1),
            Info("s1", "a1", "第一章"),
            Assistant("a2", "s1", 2),     // 链从被跳过的节点继续往下走
            Info("s2", "a2", "第二章"),   // 末条是 session_info → 它才是 leaf
        });

        Assert.Equal(new[] { "a1", "a2" }, Ids(index.Path));
        Assert.Equal("s2", index.LeafId);
        Assert.NotNull(index.Get("s2"));
        Assert.Equal("第二章", index.LatestSessionName);
    }

    [Fact]
    public void Append_advances_the_leaf_even_for_session_info()
    {
        // T8 的另一半：构造里那条规则（leaf 逐条推进、不看 kind）在**写路径**上同样成立。
        // 变异体是"session_info 跳过它所以不推进 leaf"（D-282 的经典错法）——只删 Append 的推进，这条就红。
        var index = new EntryIndex(Array.Empty<SessionEntry>());

        index.Append(User("u1", null, "开场", 1));
        index.Append(Info("s1", "u1", "改名"));

        Assert.Equal("s1", index.LeafId);                 // leaf 被 session_info 抢到
        Assert.Equal(new[] { "u1" }, Ids(index.Path));    // 但 Path 里没有它
        Assert.Equal("改名", index.LatestSessionName);    // 写路径的第一半：索引更新完名字就可见（不等落盘）

        // 链不断在它身上：下一条的父是 session_info，而不是"跳过它之后的上一个可见节点"。
        var next = index.Stamp(User(string.Empty, null, "继续", 0));
        Assert.Equal("s1", next.ParentId);
    }

    [Fact]
    public void Append_keeps_Stamp_and_Path_consistent()
    {
        // 生产里的唯一写法：每条都 Stamp → Append。链、leaf、Path 三者必须与文件顺序一致。
        var index = new EntryIndex(Array.Empty<SessionEntry>());

        var first = index.Stamp(User(string.Empty, null, "第一句", 0));
        index.Append(first);

        var second = index.Stamp(ToolResult(string.Empty, null, 0));
        index.Append(second);

        var third = index.Stamp(User(string.Empty, null, "第二句", 0));
        index.Append(third);

        Assert.Equal(first.Id, second.ParentId);     // parentId = 上一条（Stamp 从 leaf 取）
        Assert.Equal(second.Id, third.ParentId);
        Assert.Equal(third.Id, index.LeafId);
        Assert.Equal(new[] { first.Id, second.Id, third.Id }, Ids(index.Path));   // Count == 3 且 root→leaf
    }

    [Fact]
    public void A_missing_parent_drops_only_that_entry_not_its_children()
    {
        // T23：5 条，a3 的 parentId 被手改成文件里不存在的 "ghost"。
        // 判定拿"文件里出现过的全部 id"，不拿 _byId——否则 a4 的父（a3）不在 _byId 里，会连带把它也删掉（级联）。
        var index = new EntryIndex(new SessionEntry[]
        {
            User("a1", null, "第一句", 1),
            Assistant("a2", "a1", 2),
            User("a3", "ghost", "被手改坏的那条", 3),
            Assistant("a4", "a3", 4),
            User("a5", "a4", "最后一句", 5),
        });

        Assert.Equal(1, index.OrphanCount);
        Assert.Null(index.Get("a3"));       // 只有它被丢
        Assert.NotNull(index.Get("a4"));    // 子条目照常保留
        Assert.NotNull(index.Get("a5"));

        Assert.Equal("a5", index.LeafId);
        Assert.Equal(new[] { "a4", "a5" }, Ids(index.Path));   // 父链走到 a3 就断，Path 止于断点

        // 断点之后的条目仍在 _order 里 → Tail 看得见（孤立不级联的另一半）
        Assert.Equal(new[] { "a1", "a2", "a4", "a5" }, Ids(index.Tail(int.MaxValue, null)));
    }

    [Fact]
    public void Tail_excludes_Custom_by_default_and_includes_it_when_asked()
    {
        var index = new EntryIndex(new SessionEntry[]
        {
            User("a1", null, "开场", 1),
            Assistant("a2", "a1", 2),
            new CustomEntry { Id = "c1", ParentId = "a2", CustomType = "test.snapshot" },
            User("a3", "c1", "继续", 3),
        });

        Assert.Empty(index.Tail(0, null));                                              // max <= 0 → 空
        Assert.Equal(new[] { "a2", "a3" }, Ids(index.Tail(2, null)));                   // 从末尾倒取，结果按文件顺序给
        Assert.Equal(new[] { "a1", "a2", "a3" }, Ids(index.Tail(10, null)));            // 默认不含 Custom（19 v5.32）
        Assert.Equal(new[] { "c1" }, Ids(index.Tail(10, new[] { EntryKind.Custom })));  // 显式要才有
        Assert.Equal(
            new[] { "a1", "a2", "c1", "a3" },
            Ids(index.Tail(10, new[] { EntryKind.Message, EntryKind.Custom })));        // 两个都要
    }

    [Fact]
    public void LatestSessionName_wins_by_file_order()
    {
        var renamed = new EntryIndex(new SessionEntry[]
        {
            User("a1", null, "开场", 1),
            Info("s1", "a1", "第一章"),
            Info("s2", "s1", "第二章"),
        });
        Assert.Equal("第二章", renamed.LatestSessionName);

        // 末条 SessionInfo.Name = null 是"清空名字"：按文件顺序它最新，所以答案是 null，不回退到"第一章"。
        var cleared = new EntryIndex(new SessionEntry[]
        {
            User("a1", null, "开场", 1),
            Info("s1", "a1", "第一章"),
            Info("s2", "s1", null),
        });
        Assert.Null(cleared.LatestSessionName);

        Assert.Null(new EntryIndex(Array.Empty<SessionEntry>()).LatestSessionName);
    }

    [Fact]
    public void Fork_points_are_user_messages_with_turn_index_and_discarded_count()
    {
        // T11：4 条对话 u1 / a1 / u2 / a2 → 2 个分叉点。
        // DiscardedCount 按定义（spec §4.5 的表 / task-3-brief Step 3）= 该条之后 Path 上的对话条目数
        // （MessageEntry 且 user | assistant）：u1 之后是 a1 + u2 + a2 = 3，u2 之后只剩 a2 = 1。
        // 简报的示例写"u1 == 2（它之后的 u2、a2）"，与本段的定义对不上——按定义实现，差异记在 task-3-report §五.2。
        var index = new EntryIndex(new SessionEntry[]
        {
            User("u1", null, "第一句", 1_700_000_000_123),
            Assistant("a1", "u1", 2),
            User("u2", "a1", new string('长', 130), 3),   // 超过 120 → 摘要截断
            Assistant("a2", "u2", 4),
        });

        var points = index.ForkPoints();

        Assert.Equal(2, points.Count);

        Assert.Equal("u1", points[0].EntryId);
        Assert.Equal(0, points[0].TurnIndex);
        Assert.Equal(3, points[0].DiscardedCount);
        Assert.Equal("第一句", points[0].Text);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_123), points[0].Timestamp);

        Assert.Equal("u2", points[1].EntryId);
        Assert.Equal(1, points[1].TurnIndex);
        Assert.Equal(1, points[1].DiscardedCount);
        Assert.Equal(120, points[1].Text.Length);
    }

    [Fact]
    public void Only_user_and_assistant_messages_count_as_conversation()
    {
        // spec §4.5 单独写了"DiscardedCount 为什么只数对话"：四个排除项逐个压住（变异体把它们放宽成
        // "是 MessageEntry 就算"，这里必须红）。
        Assert.True(EntryIndex.IsConversation(User("u1", null, "问", 1)));
        Assert.True(EntryIndex.IsConversation(Assistant("a1", "u1", 2)));
        Assert.False(EntryIndex.IsConversation(ToolResult("t1", "a1", 3)));
        Assert.False(EntryIndex.IsConversation(SystemPrompt("s1", "t1", 4)));
        Assert.False(EntryIndex.IsConversation(Info("i1", "s1", "改名")));   // 根本不是 MessageEntry

        // 端到端一半：样本里插一条工具结果，DiscardedCount 不能把它算进去（a1 + u2 + a2 = 3，不是 4）。
        var index = new EntryIndex(new SessionEntry[]
        {
            User("u1", null, "问", 1),
            Assistant("a1", "u1", 2),
            ToolResult("t1", "a1", 3),
            User("u2", "t1", "再问", 4),
            Assistant("a2", "u2", 5),
        });

        var points = index.ForkPoints();
        Assert.Equal(2, points.Count);
        Assert.Equal(3, points[0].DiscardedCount);
        Assert.Equal(1, points[1].DiscardedCount);
    }

    [Fact]
    public void Stamp_fills_id_parent_and_millisecond_timestamp()
    {
        // T21
        var index = new EntryIndex(new SessionEntry[] { User("u1", null, "开场", 1) });

        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var stamped = index.Stamp(new SessionInfoEntry { Name = "改名" });
        var after = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        Assert.Equal("u1", stamped.ParentId);                        // parentId = 写入那一刻的 leaf
        Assert.Equal(typeof(SessionInfoEntry), stamped.GetType());   // with 保持运行时的具体类型
        Assert.Matches("^[0-9a-f]{8}$", stamped.Id);                 // 8 位小写 hex
        // 毫秒（不是 DateTime.Ticks）：两个界都是 ToUnixTimeMilliseconds()，ticks 值（≈6.4e17）进不了这个区间。
        // 只留这条——"FromUnixTimeMilliseconds 再 ToUnixTimeMilliseconds 自往返"对区间内任何值恒成立，是恒真断言（review I3）。
        Assert.InRange(stamped.TimestampUtcTicks, before, after);

        // 空索引：第一条没有父（parentId = null 只有一个合法来源，就是"还没有 leaf"）。
        Assert.Null(new EntryIndex(Array.Empty<SessionEntry>()).Stamp(new SessionInfoEntry { Name = "x" }).ParentId);

        // NewId 的真实生成器：8 位 hex，且不撞上已经发出去的 id（20 抽自 16^8，撞上的概率可忽略）。
        var taken = new HashSet<string>();
        for (var i = 0; i < 20; i++)
        {
            var id = EntryIndex.NewId(taken);
            Assert.Matches("^[0-9a-f]{8}$", id);
            Assert.DoesNotContain(id, taken);
            taken.Add(id);
        }

        // 碰撞重试：候选由测试注入才钉得住。第一次撞 "aaaaaaaa" → 重抽到 "bbbbbbbb"。
        Assert.Equal(
            "bbbbbbbb",
            EntryIndex.NextFreeId(new HashSet<string> { "aaaaaaaa" }, Candidates("aaaaaaaa", "aaaaaaaa", "bbbbbbbb")));

        // 抽满 100 次仍撞 → 退回 Guid("N")（32 位 hex），不再重试。
        Assert.Matches("^[0-9a-f]{32}$", EntryIndex.NextFreeId(new HashSet<string> { "aaaaaaaa" }, () => "aaaaaaaa"));
    }

    // 读侧从 P5.4 起来自 Unity 主线程（GetRecentEntries / GetHistoryAsync / ExportJsonlAsync），
    // 而写侧仍在 loop 线程——所以索引必须自持一把锁，不能只靠"读侧自己拿快照"的约定。
    // 写者只做 Append（不改 leaf 以外的东西），读者只做 Tail / Path / ForkPoints——生产里被跨线程读的就是这三个。
    //
    // 与计划里的片段有两处偏离，都是为了这条测试真的能红（实测都在 12 核 x86-64 上量过）：
    //  ① 每条给唯一 Id。Append 的约定是"已经 Stamp 过的 entry"（Id 是 8 位 hex，非空不重复）；
    //     片段里省略 Id（= 空串），2000 次只会覆盖 _byId[""] 同一个键、_byId 一次都不扩容，于是只剩 _order 扩容可撞。
    //  ② 写 50000 条而不是 2000 条。2000 条 append 是微秒级，写者早退了，三个读线程才热身——
    //     实测 2000 条（不论唯一 Id 与否）在无锁实现下**稳定通过**，等于没有断言力；50000 条下无锁实现稳定失败
    //     （见任务报告的 RED：KeyNotFoundException / ArgumentNullException，Index 的半截状态被读到）。
    //
    // 已知局限（与 P5.3 的 Seq 并发测试同一条）：DOTNET_PROCESSOR_COUNT=1（单核）下这条测试可能存活——
    // 单核上 Task 之间几乎只在调度点切换，落不进扩容窗口。它**不是**变异测试的靶子，是回归网：
    // 多核机器上一旦把锁去掉，failures 会非零。
    [Fact]
    public async Task Concurrent_reads_during_appends_do_not_throw()
    {
        var index = new EntryIndex(Array.Empty<SessionEntry>());
        var failures = 0;
        var writer = Task.Run(() =>
        {
            for (var i = 0; i < 50000; i++)
                index.Append(new MessageEntry
                {
                    Id = i.ToString(),
                    Message = new UserMessage { Content = MessageContent.From("x"), Timestamp = i },
                });
        });
        // 读线程的 lambda 参数不能叫 _：那会让下面的 `_ = ...` 变成"给 int 赋值"而不是弃元。
        var readers = Enumerable.Range(0, 3).Select(readerIndex => Task.Run(() =>
        {
            for (var i = 0; i < 2000; i++)
            {
                try { _ = index.Tail(50, null); _ = index.Path; _ = index.ForkPoints(); }
                catch { Interlocked.Increment(ref failures); }
            }
        })).ToArray();

        await Task.WhenAll(readers.Append(writer));
        Assert.Equal(0, failures);
    }

    // 单线程契约：盖的章必须取自"此刻的 leaf"，盖完立刻推进 leaf——两件事在同一把锁里。
    // 这两条单独钉住，是因为并发测试只能说明"没丢消息"，说不出到底是哪一半错了。
    [Fact]
    public void AppendFresh_takes_the_parent_from_the_current_leaf_and_advances_it()
    {
        var index = new EntryIndex(Array.Empty<SessionEntry>());

        var first = index.AppendFresh(new MessageEntry
        {
            Message = new UserMessage { Content = MessageContent.From("第一句"), Timestamp = 1 },
        });

        Assert.IsType<MessageEntry>(first);          // with 保持运行时的具体类型（与 Stamp 同一条）
        Assert.Matches("^[0-9a-f]{8}$", first.Id);   // 发号走的是同一套 NewId
        Assert.Null(first.ParentId);                 // 空索引：第一条没有父
        Assert.Equal(first.Id, index.LeafId);        // 已经进索引：leaf 就是它

        var second = index.AppendFresh(new MessageEntry
        {
            Message = new UserMessage { Content = MessageContent.From("第二句"), Timestamp = 2 },
        });

        Assert.Equal(first.Id, second.ParentId);     // 有 leaf：父取自"此刻的 leaf"
        Assert.Equal(second.Id, index.LeafId);
        Assert.Equal(new[] { first.Id, second.Id }, Ids(index.Path));

        // 改名走同一条路：parent = 上一条，leaf 推进到 session_info，而 Path 照 D-282 跳过它（③）。
        var rename = index.AppendFresh(new SessionInfoEntry { Name = "改名" });

        Assert.Equal(second.Id, rename.ParentId);
        Assert.Equal(rename.Id, index.LeafId);
        Assert.Equal("改名", index.LatestSessionName);   // 立刻可见（先索引后落盘的"索引"这一半）
        Assert.Equal(new[] { first.Id, second.Id }, Ids(index.Path));
    }

    // 并发：主线程改名（AppendFresh）× loop 追加消息（Stamp + Append）。
    // 若改名是"两次加锁"（先 Stamp 拿 parent、再 Append 推 leaf），中间可以整段插进一条消息：
    // 消息的 parent 与改名相同 → 改名后追加 → leaf = 改名 → 从 leaf 往回走的父链上**没有这条消息**。
    // 而它已经落盘（文件顺序在改名之前），重载后 BuildIndex 仍然给同一条链 → 永久掉出投影（D-282 同类）。
    // 所以断言：收尾时每一条 MessageEntry 的 Id 都还在 Path 上。改名自己掉出去是允许的（名字走 LatestSessionName）。
    //
    // 已知局限（同 P5.3 / 本文件另一条并发测试）：单核（DOTNET_PROCESSOR_COUNT=1）下两个线程几乎不并行，
    // 窗口很难撞上，这条可能存活。它不是变异测试的靶子，是回归网——实测把 AppendFresh 写成
    // "Stamp + Append 两次加锁"时，这条立刻红（丢了 275 / 2000 条）。
    [Fact]
    public async Task Concurrent_rename_during_message_appends_never_drops_a_message_from_the_path()
    {
        const int Rounds = 2000;   // 2000 次实测：两次加锁的实现下稳定红（~20 ms），一次加锁下稳定绿（连跑 5 次）

        var index = new EntryIndex(Array.Empty<SessionEntry>());
        var messageIds = new List<string>(Rounds);

        var renamer = Task.Run(() =>
        {
            for (var i = 0; i < Rounds; i++)
                index.AppendFresh(new SessionInfoEntry { Name = "n" + i });
        });

        var appender = Task.Run(() =>
        {
            for (var i = 0; i < Rounds; i++)
            {
                var stamped = index.Stamp(new MessageEntry
                {
                    Message = new UserMessage { Content = MessageContent.From("m" + i), Timestamp = i },
                });

                index.Append(stamped);
                messageIds.Add(stamped.Id);   // 只有本线程碰这个列表
            }
        });

        await Task.WhenAll(renamer, appender);

        var onPath = new HashSet<string>(Ids(index.Path), StringComparer.Ordinal);
        var missing = new List<string>();
        foreach (var id in messageIds) if (!onPath.Contains(id)) missing.Add(id);

        Assert.True(
            missing.Count == 0,
            "丢了 " + missing.Count + " / " + messageIds.Count + " 条消息（不在 Path 上）：" +
            string.Join(",", missing.Take(5)) + "；Path 长度 " + onPath.Count);
    }

    [Fact]
    public void PathTo_SetLeaf_AppendFreshAt_and_FindCommonAncestor()
    {
        var index = new EntryIndex(new SessionEntry[] { Leaf("u1", null), Leaf("a1", "u1"), Leaf("u2", "a1") });

        Assert.Equal(new[] { "u1", "a1", "u2" }, index.PathTo("u2").Select(e => e.Id));
        Assert.Equal(new[] { "u1", "a1" }, index.PathTo("a1").Select(e => e.Id));
        Assert.Empty(index.PathTo(null));
        Assert.Empty(index.PathTo("nope"));

        Assert.Equal("a1", index.FindCommonAncestor("u2", "a1"));   // a1 是 u2 的祖先 → 公共祖先 = a1
        Assert.Equal("a1", index.FindCommonAncestor("a1", "a1"));
        Assert.Null(index.FindCommonAncestor("u2", null));
        Assert.Null(index.FindCommonAncestor(null, null));

        index.SetLeaf("u1");
        Assert.Equal("u1", index.LeafId);
        Assert.Throws<ArgumentException>(() => index.SetLeaf("nope"));
        index.SetLeaf(null);
        Assert.Null(index.LeafId);

        var added = index.AppendFreshAt("a1", new LabelEntry { TargetId = "a1", Label = "名字" });
        Assert.Matches("^[0-9a-f]{8}$", added.Id);
        Assert.Equal("a1", added.ParentId);
        Assert.Equal(added.Id, index.LeafId);
        Assert.Equal(new[] { "u1", "a1", added.Id }, index.PathTo(added.Id).Select(e => e.Id));
        Assert.Throws<ArgumentNullException>(() => index.AppendFreshAt(null!, new LabelEntry { Label = "x" }));
        Assert.Throws<ArgumentException>(() => index.AppendFreshAt("nope", new LabelEntry { Label = "x" }));
    }
}
