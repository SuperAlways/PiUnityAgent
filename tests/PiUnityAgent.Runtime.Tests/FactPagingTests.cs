using System;
using System.Collections.Generic;
using System.Linq;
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

/// <summary>历史翻页（T10，spec §4.6）：<b>走 <see cref="AgentSession.GetHistoryAsync"/></b>，不是直接调 <c>SessionFacts</c>。</summary>
/// <remarks>
/// <para><b>为什么从这里走</b>：Task 5 已经把翻页逻辑测在 <c>SessionFacts.HistoryAsync</c> 上（<c>FactWiringTests</c> 的四条）。
/// 本文件测的是 <b>P5.2 的接线</b>——mod 唯一能摸到的是 <c>AgentSession</c>，所以六条断言全部经那个 public 成员。
/// 转发写错（漏参数、方向反了、把 <c>Kinds</c> 丢掉）只有在这一层才看得见。</para>
/// <para><b>样本</b>：一条线性分支 m1 → a1 → m2 → a2 → m3（<c>AppendAsync</c> 一路往后接，正好是线性链），
/// 所以"分支顺序"与"文件顺序"一致——翻页断言的期望值可以直接手写，不必再算一遍父链。</para>
/// <para><b>一律用真实实现</b>（<see cref="MemoryFileStore"/> + <see cref="JsonlSessionStore"/>）：翻页读的是内存索引，
/// 但索引是<b>真写盘之后</b>才长出来的，mock 掉 store 就等于绕过了"条目怎么进索引"这一半。</para>
/// </remarks>
public sealed class FactPagingTests
{
    private const string SessionPath = "World_w1/sessions/yaolao_chat.jsonl";

    // —— 三个小工厂：与 FactWiringTests 同口径（只填断言关心的字段）——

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

    /// <summary>一条 5 条的线性分支：m1 → a1 → m2 → a2 → m3（按 append 顺序，旧→新）。</summary>
    private static async Task<(SessionEntry M1, SessionEntry A1, SessionEntry M2, SessionEntry A2, SessionEntry M3)>
        FiveAsync(AgentSession session)
    {
        var m1 = await session.Facts.AppendAsync(User("m1", null, "一", 1), CancellationToken.None);
        var a1 = await session.Facts.AppendAsync(Assistant("a1", "m1", 2), CancellationToken.None);
        var m2 = await session.Facts.AppendAsync(User("m2", null, "二", 3), CancellationToken.None);
        var a2 = await session.Facts.AppendAsync(Assistant("a2", "m2", 4), CancellationToken.None);
        var m3 = await session.Facts.AppendAsync(User("m3", null, "三", 5), CancellationToken.None);
        return (m1, a1, m2, a2, m3);
    }

    /// <summary>游标 <c>null</c> + <c>Backward</c>（默认方向）= 分支<b>尾部</b>那一页。</summary>
    [Fact]
    public async Task Backward_from_null_returns_the_tail_page()
    {
        var session = NewSession();
        var (_, a1, _, a2, m3) = await FiveAsync(session);

        var page = await session.GetHistoryAsync(new HistoryQuery(Limit: 2), CancellationToken.None);

        // 最后两条，旧→新（Items 永远按分支顺序给，见 HistoryAsync 的 remarks）
        Assert.Equal(new[] { a2.Id, m3.Id }, page.Items.Select(e => e.Id).ToArray());
        Assert.True(page.HasMore);                     // 更早还有 m1 / a1
        Assert.Equal(a2.Id, page.NextCursor);          // 本页最旧那条 = 下一次 Backward 的游标
        Assert.DoesNotContain(a1.Id, page.Items.Select(e => e.Id));
    }

    /// <summary>中间游标 + <c>Backward</c>：从游标的<b>前一条</b>开始，游标自己不出现在结果里。</summary>
    [Fact]
    public async Task Backward_from_a_middle_cursor_returns_the_older_page()
    {
        var session = NewSession();
        var (_, _, m2, a2, m3) = await FiveAsync(session);

        var page = await session.GetHistoryAsync(new HistoryQuery(Cursor: m3.Id, Limit: 2), CancellationToken.None);

        Assert.Equal(new[] { m2.Id, a2.Id }, page.Items.Select(e => e.Id).ToArray());
        Assert.True(page.HasMore);                     // 再往前还有 a1 / m1
        Assert.Equal(m2.Id, page.NextCursor);
        Assert.DoesNotContain(m3.Id, page.Items.Select(e => e.Id));   // 游标不含自己（否则翻页会卡在同一条）
    }

    /// <summary>从<b>头</b>（最旧那条）往更早翻：没有更多 → <c>HasMore == false</c> 且 <c>NextCursor == null</c>。</summary>
    /// <remarks>末页还给一个 id 会骗调用方再翻一次空页（§4.6「没有更多 → null」）。</remarks>
    [Fact]
    public async Task Backward_from_the_head_returns_HasMore_false_and_null_cursor()
    {
        var session = NewSession();
        var (m1, _, _, _, _) = await FiveAsync(session);

        var page = await session.GetHistoryAsync(new HistoryQuery(Cursor: m1.Id, Limit: 10), CancellationToken.None);

        Assert.Empty(page.Items);
        Assert.False(page.HasMore);
        Assert.Null(page.NextCursor);
    }

    /// <summary><c>Forward</c> 是相反方向：从游标往后取；不带游标则从根端开始。</summary>
    [Fact]
    public async Task Forward_reverses_the_direction()
    {
        var session = NewSession();
        var (m1, a1, m2, a2, m3) = await FiveAsync(session);

        var page = await session.GetHistoryAsync(
            new HistoryQuery(Cursor: m1.Id, Direction: HistoryDirection.Forward, Limit: 2), CancellationToken.None);

        Assert.Equal(new[] { a1.Id, m2.Id }, page.Items.Select(e => e.Id).ToArray());   // 比 m1 晚的两条
        Assert.True(page.HasMore);
        Assert.Equal(m2.Id, page.NextCursor);          // Forward 是"本页最新那条"

        // 不带游标 + Forward = 从根端整页取，顺序仍是旧→新
        var all = await session.GetHistoryAsync(
            new HistoryQuery(Direction: HistoryDirection.Forward, Limit: 50), CancellationToken.None);
        Assert.Equal(new[] { m1.Id, a1.Id, m2.Id, a2.Id, m3.Id }, all.Items.Select(e => e.Id).ToArray());
        Assert.False(all.HasMore);
        Assert.Null(all.NextCursor);
    }

    /// <summary><c>Kinds</c> 与 <c>Roles</c> 两个过滤器（经 public 成员转发之后仍然生效）。</summary>
    /// <remarks><para><c>Roles</c> 只对 message 生效，且 <see cref="MessageRole"/> 只有四档（没有 System）。</para>
    /// <para><c>Kinds = null</c> 不是"不过滤"：除 <see cref="EntryKind.Custom"/> 外全部（<c>19</c> v5.32）——
    /// 所以下面那条 <c>CustomEntry</c> 不进默认历史，只有显式点名才取得到。</para></remarks>
    [Fact]
    public async Task Kinds_filter_and_role_filter_narrow_the_result()
    {
        var session = NewSession();
        var u1 = await session.Facts.AppendAsync(User("u1", null, "药老，在吗？", 1), CancellationToken.None);
        var a1 = await session.Facts.AppendAsync(Assistant("a1", "u1", 2), CancellationToken.None);
        var u2 = await session.Facts.AppendAsync(User("u2", "a1", "丹药怎么炼？", 3), CancellationToken.None);
        var c1 = await session.Facts.AppendAsync(new CustomEntry { CustomType = "mod.note" }, CancellationToken.None);

        // Kinds 显式给 Message：三条 message，Custom 不在里面
        var messages = await session.GetHistoryAsync(
            new HistoryQuery(Limit: 50, Kinds: new[] { EntryKind.Message }), CancellationToken.None);
        Assert.Equal(new[] { u1.Id, a1.Id, u2.Id }, messages.Items.Select(e => e.Id).ToArray());

        // Roles 只对 message 生效：assistant 被筛掉
        var users = await session.GetHistoryAsync(
            new HistoryQuery(Limit: 50, Roles: new[] { MessageRole.User }), CancellationToken.None);
        Assert.Equal(new[] { u1.Id, u2.Id }, users.Items.Select(e => e.Id).ToArray());

        // Kinds 与 Roles 叠加：两个过滤器是"且"不是"或"
        var both = await session.GetHistoryAsync(
            new HistoryQuery(Limit: 50, Kinds: new[] { EntryKind.Message }, Roles: new[] { MessageRole.Assistant }),
            CancellationToken.None);
        Assert.Equal(a1.Id, Assert.Single(both.Items).Id);

        // Kinds 显式给 Custom：默认历史里没有它，点名才有
        var custom = await session.GetHistoryAsync(
            new HistoryQuery(Limit: 50, Kinds: new[] { EntryKind.Custom }), CancellationToken.None);
        Assert.Equal(c1.Id, Assert.Single(custom.Items).Id);
    }

    /// <summary><c>SearchText</c> 只搜 message 的正文且忽略大小写；<b>非 message 条目不受它影响</b>。</summary>
    /// <remarks>后半条才是这条测试的重点：一开搜索就把思考档位 / 压缩记录全筛掉，UI 会以为会话被清空了
    /// （<see cref="SessionFacts.HistoryAsync"/> 的 remarks）。所以这里放一条 <c>thinking_level_change</c>，
    /// 搜一个 message 里不存在的词——它必须留下来。</remarks>
    [Fact]
    public async Task Search_text_matches_only_message_entries_case_insensitively()
    {
        var session = NewSession();
        var u1 = await session.Facts.AppendAsync(User("u1", null, "药老，在吗？", 1), CancellationToken.None);
        var a1 = await session.Facts.AppendAsync(Assistant("a1", "u1", 2), CancellationToken.None);
        var t1 = await session.Facts.AppendAsync(
            new ThinkingLevelChangeEntry { ThinkingLevel = "high" }, CancellationToken.None);
        var u2 = await session.Facts.AppendAsync(User("u2", null, "Healing Pill", 3), CancellationToken.None);

        // 忽略大小写：小写的查询命中大写的正文。非 message 条目（t1）照常留着——它不受 SearchText 影响
        var found = await session.GetHistoryAsync(
            new HistoryQuery(Limit: 50, SearchText: "healing"), CancellationToken.None);
        Assert.Equal(new[] { t1.Id, u2.Id }, found.Items.Select(e => e.Id).ToArray());
        Assert.DoesNotContain(u1.Id, found.Items.Select(e => e.Id));   // 两条不匹配的 message 被筛掉
        Assert.DoesNotContain(a1.Id, found.Items.Select(e => e.Id));

        // 只搜 message 的正文："high" 只出现在 t1 的 ThinkingLevel 里（那不是正文），所以命中的只有 t1
        var thinking = await session.GetHistoryAsync(
            new HistoryQuery(Limit: 50, SearchText: "high"), CancellationToken.None);
        Assert.Equal(t1.Id, Assert.Single(thinking.Items).Id);

        // 一条都没命中时 message 全被筛掉，非 message 仍留着
        var none = await session.GetHistoryAsync(
            new HistoryQuery(Limit: 50, SearchText: "没人在正文里说过这句"), CancellationToken.None);
        Assert.Equal(t1.Id, Assert.Single(none.Items).Id);
        Assert.DoesNotContain(u1.Id, none.Items.Select(e => e.Id));
        Assert.DoesNotContain(a1.Id, none.Items.Select(e => e.Id));
    }

    /// <summary>造一个接了真实 store 的会话（<c>AgentSession</c> 的 <c>internal</c> 构造函数：测试靠 InternalsVisibleTo 进来）。</summary>
    private static AgentSession NewSession()
    {
        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, SessionPath);
        var facts = SessionFacts.Create(store, "w1", "yaolao/chat", files);
        var context = new ContextAssembler(facts, null);
        // P5.3：三个构造拿<b>同一个</b>分发器（它们是一套装配，不是三份）。
        var events = new EventDispatcher("yaolao/chat");
        // P5.5：SessionState 提前到装配链——ToolRegistry 与 loop 共用同一份（key 用业务键 "yaolao/chat"）。
        var state = new SessionState("yaolao/chat", events);
        var tools = new ToolRegistry(Array.Empty<ITool>(), Array.Empty<ITool>(), facts, state, events, Array.Empty<IToolGuard>(), "yaolao/chat");
        var loop = new AgentLoop(facts, context, tools, Array.Empty<IToolGuard>(), AgentSessionOptions.Minimal("k"), new TestHost(), events, models: null, state);
        var extensions = new ExtensionRegistry(facts, state, context, tools, events, loop);
        var options = new AgentSessionOptions("yaolao/chat", string.Empty, Array.Empty<ITool>());
        return new AgentSession("yaolao/chat", facts, context, tools, loop, extensions, events, options, TestModelRuntime.Create());
    }
}
