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
        Assert.InRange(stamped.TimestampUtcTicks, before, after);    // 毫秒（不是 DateTime.Ticks）
        Assert.Equal(
            stamped.TimestampUtcTicks,
            DateTimeOffset.FromUnixTimeMilliseconds(stamped.TimestampUtcTicks).ToUnixTimeMilliseconds());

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
}
