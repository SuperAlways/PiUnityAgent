using System;
using System.Collections.Generic;
using System.Linq;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;
using Xunit;

namespace PiUnityAgent.Runtime.Tests;

/// <summary><see cref="Projector"/>：纯函数，把当前分支翻成"模型看得到的 messages"+"状态旁路"（<c>20</c> §6.4 / §6.6）。</summary>
/// <remarks>
/// <para><b>全部用手写的 entry 列表</b>（不走 <c>SessionFacts</c> / store）：输入就是"从 leaf 回溯出来的那条 path"，
/// 经过索引或文件只会把父链与序列化的问题混进来（那两个由 <c>FactIndexTests</c> / <c>FactSerializationTests</c> 管）。</para>
/// <para><b>裁切也在这里测</b>（P5.6）：投影按最后一条 <c>compaction</c> 裁出 <c>contextEntries</c> 再逐条转，
/// 但状态旁路仍扫<b>完整 path</b>（<c>20</c> §6.3 / §6.6）——T11–T16 钉住裁切、摘要包裹与快照标志。</para>
/// </remarks>
public class ProjectionTests
{
    private const ThinkingLevel Fallback = ThinkingLevel.Medium;

    // —— 两个小工厂：只填断言关心的字段（Id / Message / 时间 / 模型）——

    private static MessageEntry User(string id, string text, long timestamp)
        => new MessageEntry
        {
            Id = id,
            TimestampUtcTicks = timestamp,
            Message = new UserMessage { Content = MessageContent.From(text), Timestamp = timestamp },
        };

    private static MessageEntry Assistant(string id, string provider, string model, long timestamp)
        => new MessageEntry
        {
            Id = id,
            TimestampUtcTicks = timestamp,
            Message = new AssistantMessage
            {
                Content = new ContentBlock[] { new TextContent { Text = "……" } },
                Api = "messages",
                Provider = provider,
                Model = model,
                Usage = new Usage(),
                StopReason = StopReason.Stop,
                Timestamp = timestamp,
            },
        };

    /// <summary>把一条投影消息的文本拼出来给断言用（<see cref="UserMessage"/> 的 Text / Blocks，<see cref="AssistantMessage"/> 的文本块）。</summary>
    private static class ProjectorTestText
    {
        public static string Of(Message message) => message switch
        {
            UserMessage user => ContentText(user.Content),
            SystemMessage system => ContentText(system.Content),
            AssistantMessage assistant => BlocksText(assistant.Content),
            ToolResultMessage tool => BlocksText(tool.Content),
            _ => string.Empty,
        };

        private static string ContentText(MessageContent content) => content switch
        {
            MessageContent.Text text => text.Value,
            MessageContent.Blocks blocks => BlocksText(blocks.Value),
            _ => string.Empty,
        };

        private static string BlocksText(IReadOnlyList<ContentBlock> blocks)
            => string.Concat(blocks.OfType<TextContent>().Select(t => t.Text));
    }

    /// <summary>§6.4 的第一行：<c>message</c> 产出 1 条，<b>原样</b>（role 保留）；连时间都不重新盖。</summary>
    [Fact]
    public void MessageEntry_projects_one_message_verbatim()
    {
        var entry = User("u1", "药老，在吗？", 1000);

        var result = Projector.Project(new SessionEntry[] { entry }, Fallback);

        var message = Assert.IsType<UserMessage>(Assert.Single(result.Messages));
        Assert.Equal("药老，在吗？", Assert.IsType<MessageContent.Text>(message.Content).Value);
        Assert.Equal(1000, message.Timestamp);
        Assert.Same(entry.Message, message);   // 原样 = 同一个对象，不是"照字段重建一条"
    }

    /// <summary>§6.4 第二行 / §6.7：<c>custom_message</c> 产出 1 条 <see cref="UserMessage"/>，时间取 entry 的。</summary>
    [Fact]
    public void CustomMessageEntry_projects_one_UserMessage()
    {
        var blocks = new ContentBlock[]
        {
            new TextContent { Text = "现在的时间是辰时" },
            new TextContent { Text = "药老对你的好感是 20" },
        };
        var entry = new CustomMessageEntry
        {
            Id = "c1",
            TimestampUtcTicks = 2000,
            CustomType = "yaolao.state",
            Content = MessageContent.From(blocks),
            Display = true,
            Summarizable = true,
        };

        var result = Projector.Project(new SessionEntry[] { entry }, Fallback);

        var message = Assert.IsType<UserMessage>(Assert.Single(result.Messages));
        Assert.Equal(2000, message.Timestamp);   // 消息本身没有时间，取 entry 的
        var projected = Assert.IsType<MessageContent.Blocks>(message.Content);
        Assert.Equal(2, projected.Value.Count);  // Content?.ToBlocks() 原封不动地过去
        Assert.Equal("现在的时间是辰时", Assert.IsType<TextContent>(projected.Value[0]).Text);
    }

    /// <summary>§6.4 / P5.4：九种返回 <c>[]</c> = 六种静默 + 三种跳过（记 <c>SkippedKinds</c>）；这六种是静默的一半，<b>不是</b>跳过（不进 <c>SkippedKinds</c>）。</summary>
    [Fact]
    public void Six_kinds_produce_no_messages()
    {
        var path = new SessionEntry[]
        {
            new ThinkingLevelChangeEntry { Id = "t1", ThinkingLevel = "high" },
            new ModelChangeEntry { Id = "m1", Provider = "openai", ModelId = "gpt-x" },
            new UsageEntry { Id = "g1", Kind = "cache_warm", Provider = "openai", Model = "gpt-x" },
            new LabelEntry { Id = "l1", TargetId = "u1", Label = "开头" },
            new SessionInfoEntry { Id = "s1", Name = "药老" },
            new CustomEntry { Id = "x1", CustomType = "yaolao.pending" },
        };

        var result = Projector.Project(path, Fallback);

        Assert.Empty(result.Messages);
        Assert.Empty(result.SkippedKinds);   // 空产出 ≠ 跳过：这六种本阶段本来就没有 API 能造，不算"克制没做"
    }

    /// <summary>P5.6 / spec §4.7：<c>compaction</c> 与 <c>branch_summary</c> 各自产出消息；只剩 <c>context_edit</c> 还进 <c>SkippedKinds</c>（P5.8）。</summary>
    [Fact]
    public void Only_ContextEdit_is_skipped_and_compaction_produces_messages()
    {
        var path = new SessionEntry[]
        {
            new CompactionEntry { Id = "p1", Summary = "前情提要", FirstKeptEntryId = "u1", TimestampUtcTicks = 1 },
            new BranchSummaryEntry { Id = "b1", FromId = "u1", Summary = "另一条支线", TimestampUtcTicks = 2 },
            new ContextEditEntry { Id = "e1", TargetId = "a1", Replacement = null },
        };

        var result = Projector.Project(path, Fallback);

        Assert.DoesNotContain(result.SkippedKinds, k => k != EntryKind.ContextEdit);
        Assert.Equal(new[] { EntryKind.ContextEdit }, result.SkippedKinds);
        Assert.True(result.HasCompactionSystemSnapshot == false);   // SystemMessage 为 null
        Assert.Collection(result.Messages,
            m => Assert.Equal(Projector.CompactionSummaryPrefix + "前情提要" + Projector.CompactionSummarySuffix, Assert.IsType<MessageContent.Text>(Assert.IsType<UserMessage>(m).Content).Value),
            m => Assert.Equal(Projector.BranchSummaryPrefix + "另一条支线" + Projector.BranchSummarySuffix, Assert.IsType<MessageContent.Text>(Assert.IsType<UserMessage>(m).Content).Value));
    }

    /// <summary>§6.6 / §6.8 第 3 条：状态旁路扫<b>完整 path</b>，且"最后一条 <c>model_change</c> 优先"。</summary>
    /// <remarks>这条测的两件事都只可能来自旁路：thinking / model 不产出消息，assistant 那条产出的是消息本身。</remarks>
    [Fact]
    public void ThinkingLevel_and_Model_come_from_the_full_path()
    {
        var path = new SessionEntry[]
        {
            new ThinkingLevelChangeEntry { Id = "t1", ThinkingLevel = "low" },
            Assistant("a1", "anthropic", "claude-x", 10),
            new ModelChangeEntry { Id = "m1", Provider = "openai", ModelId = "gpt-x" },
            new ThinkingLevelChangeEntry { Id = "t2", ThinkingLevel = "xhigh" },   // 线上是 xhigh，不是 XHigh
            new ThinkingLevelChangeEntry { Id = "t3", ThinkingLevel = "off" },     // 解析不出来 → 保留上一档
        };

        var result = Projector.Project(path, Fallback);

        Assert.Single(result.Messages);                                          // 只有 assistant 那条
        Assert.Equal(ThinkingLevel.XHigh, result.ThinkingLevel);
        Assert.Equal(new ModelRef("openai", "gpt-x"), result.Model);             // 后面的 model_change 覆盖 assistant 记的物理模型
    }

    /// <summary>空 path（新建会话）：fallback 档位 + 空 messages + 没有模型。</summary>
    [Fact]
    public void Empty_path_returns_fallback_thinking_and_empty_messages()
    {
        var result = Projector.Project(Array.Empty<SessionEntry>(), ThinkingLevel.Low);

        Assert.Empty(result.Messages);
        Assert.Empty(result.SkippedKinds);
        Assert.Equal(ThinkingLevel.Low, result.ThinkingLevel);
        Assert.Null(result.Model);
    }

    /// <summary>一条 <c>message</c> 的 <c>content</c> 为 null（手改文件）：<b>补空</b>，不是抛。</summary>
    /// <remarks>投影是每次 run 的必经之路，一条坏数据不该炸掉整次 run（§6.4 的"防手改文件"）。
    /// 连 <c>"message": null</c> 也一并挡住：不产消息，但不抛。</remarks>
    [Fact]
    public void MessageEntry_with_null_Content_projects_an_empty_message()
    {
        var path = new SessionEntry[]
        {
            new MessageEntry { Id = "n1", TimestampUtcTicks = 1, Message = null! },
            new MessageEntry
            {
                Id = "s1",
                TimestampUtcTicks = 2,
                Message = new SystemMessage { Content = null!, Timestamp = 2 },
            },
        };

        var result = Projector.Project(path, Fallback);

        var message = Assert.IsType<SystemMessage>(Assert.Single(result.Messages));
        Assert.Equal(2, message.Timestamp);
        Assert.Empty(Assert.IsType<MessageContent.Blocks>(message.Content).Value);
    }

    /// <summary><c>ReportDiagnostic</c>：一条 <see cref="DiagnosticSeverity.Warning"/>、<c>SourcePath</c> 空串、且<b>不带正文</b>。</summary>
    /// <remarks>诊断包是给作者看的，行内容可能是玩家对话（<c>23</c> 附六）：调用方只拼"哪个 kind / 几条",
    /// 这里断言它照原样落进诊断、且真的没有把正文带进去。</remarks>
    [Fact]
    public void ReportDiagnostic_adds_one_warning_without_the_body()
    {
        using var facts = SessionFacts.Create(null, "w1", "yaolao/chat", null);
        const string body = "玩家说了这句不该进诊断的话";

        // 调用方（P5.x 的 loop）会照 SkippedKinds 拼一句"只有类型、没有正文"的话。
        var path = new SessionEntry[]
        {
            User("a1", body, 1),
            new ContextEditEntry { Id = "e1", TargetId = "a1", Replacement = null },
        };
        foreach (var kind in Projector.Project(path, Fallback).SkippedKinds)
            facts.ReportDiagnostic("投影跳过 " + kind + "（本阶段不产出消息）");

        var diagnostic = Assert.Single(facts.Diagnostics);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal(string.Empty, diagnostic.SourcePath);   // 不是文件问题，没有路径可贴
        Assert.Equal("投影跳过 ContextEdit（本阶段不产出消息）", diagnostic.Message);
        Assert.DoesNotContain(body, diagnostic.Message, StringComparison.Ordinal);
    }

    /// <summary>T12：按最后一条 <c>compaction</c> 裁切——快照 + 摘要 + 保留区间（跳过 system）按序产出。</summary>
    [Fact]
    public void Compaction_crops_the_path_and_prefixes_a_summary_user_message()
    {
        var compaction = new CompactionEntry
        {
            Id = "p1", Summary = "前情提要", FirstKeptEntryId = "c", TimestampUtcTicks = 90,
            SystemMessage = new SystemMessage { Content = MessageContent.From("快照"), Timestamp = 90 },
        };
        // 物理顺序：FirstKept(c) 在 compaction 之前；sysInsideKept 在保留区间内、应被跳过
        var path = new SessionEntry[]
        {
            User("u1", "被压掉", 1), Assistant("a1", "p", "m", 2),
            User("c", "保留一", 3), new MessageEntry { Id = "sys", TimestampUtcTicks = 4, Message = new SystemMessage { Content = MessageContent.From("保留区里的 system"), Timestamp = 4 } },
            Assistant("a2", "p", "m", 5), User("u3", "保留二", 6), compaction,
        };

        var result = Projector.Project(path, Fallback);

        Assert.True(result.HasCompactionSystemSnapshot);
        Assert.Equal(5, result.Messages.Count);   // 快照 + summary + c + a2 + u3（sysInsideKept 跳过）
        Assert.IsType<SystemMessage>(result.Messages[0]);
        var summary = Assert.IsType<UserMessage>(result.Messages[1]);
        Assert.Equal(Projector.CompactionSummaryPrefix + "前情提要" + Projector.CompactionSummarySuffix,
            Assert.IsType<MessageContent.Text>(summary.Content).Value);
        Assert.Equal(90, summary.Timestamp);
        Assert.Equal(new[] { "保留一", "……", "保留二" }, result.Messages.Skip(2).Select(m => ProjectorTestText.Of(m)).ToArray());
    }

    /// <summary>T12 边界：<c>FirstKeptEntryId</c> 指向不存在的条目（手改文件）→ 保留区间为空、不抛。</summary>
    [Fact]
    public void FirstKeptEntryId_missing_keeps_only_the_summary_side_and_does_not_throw()
    {
        var compaction = new CompactionEntry { Id = "p1", Summary = "摘要", FirstKeptEntryId = "gone", TimestampUtcTicks = 1 };
        var result = Projector.Project(new SessionEntry[] { User("u1", "一", 1), compaction }, Fallback);
        var only = Assert.IsType<UserMessage>(Assert.Single(result.Messages));
        Assert.Equal(Projector.CompactionSummaryPrefix + "摘要" + Projector.CompactionSummarySuffix,
            Assert.IsType<MessageContent.Text>(only.Content).Value);
        Assert.False(result.HasCompactionSystemSnapshot);
    }

    /// <summary>T13：只有裁切后索引 0 的 compaction 出消息；保留区里的旧 compaction 出 0 条且不进 <c>SkippedKinds</c>。</summary>
    [Fact]
    public void Only_the_compaction_at_index_zero_emits_messages()
    {
        var oldCompaction = new CompactionEntry { Id = "p0", Summary = "旧摘要", FirstKeptEntryId = "u0", TimestampUtcTicks = 1 };
        var newCompaction = new CompactionEntry
        {
            Id = "p1", Summary = "新摘要", FirstKeptEntryId = "u0", TimestampUtcTicks = 5,
            SystemMessage = new SystemMessage { Content = MessageContent.From("快照"), Timestamp = 5 },
        };
        var path = new SessionEntry[] { User("u0", "旧", 1), oldCompaction, User("u1", "喂", 2), Assistant("a1", "p", "m", 3), newCompaction };

        var result = Projector.Project(path, Fallback);

        // 保留区 = [u0, oldCompaction, u1, a1]：u0 是 FirstKept；oldCompaction 在保留区里 → 0 条且不进 SkippedKinds
        Assert.Equal(5, result.Messages.Count);
        Assert.IsType<SystemMessage>(result.Messages[0]);
        Assert.IsType<UserMessage>(result.Messages[1]);
        Assert.Equal(new[] { "旧", "喂", "……" }, result.Messages.Skip(2).Select(m => ProjectorTestText.Of(m)).ToArray());
        Assert.Empty(result.SkippedKinds);
    }

    /// <summary>T14：<c>SystemMessage == null</c> 的 compaction 只出 summary 一条。</summary>
    [Fact]
    public void Compaction_without_SystemMessage_emits_only_the_summary_message()
    {
        var compaction = new CompactionEntry { Id = "p1", Summary = "摘要", FirstKeptEntryId = "none", TimestampUtcTicks = 1 };
        var result = Projector.Project(new SessionEntry[] { compaction }, Fallback);
        Assert.Single(result.Messages);
        Assert.IsType<UserMessage>(result.Messages[0]);
        Assert.False(result.HasCompactionSystemSnapshot);
    }

    /// <summary>T15：<c>branch_summary</c> 产出一条包裹后的 <see cref="UserMessage"/>；<c>context_edit</c> 仍跳过。</summary>
    [Fact]
    public void BranchSummary_projects_one_wrapped_UserMessage_and_ContextEdit_still_skips()
    {
        var path = new SessionEntry[]
        {
            new BranchSummaryEntry { Id = "b1", FromId = "u1", Summary = "另一条支线", TimestampUtcTicks = 7 },
            new ContextEditEntry { Id = "e1", TargetId = "a1" },
        };
        var result = Projector.Project(path, Fallback);
        var msg = Assert.IsType<UserMessage>(Assert.Single(result.Messages));
        Assert.Equal(Projector.BranchSummaryPrefix + "另一条支线" + Projector.BranchSummarySuffix, Assert.IsType<MessageContent.Text>(msg.Content).Value);
        Assert.Equal(7, msg.Timestamp);
        Assert.Equal(new[] { EntryKind.ContextEdit }, result.SkippedKinds);
    }

    /// <summary>T16：状态旁路仍扫<b>完整 path</b>（裁掉的前缀里的 model_change / thinking_level_change 照样生效）。</summary>
    [Fact]
    public void State_scan_still_reads_the_full_path_across_a_compaction()
    {
        var compaction = new CompactionEntry
        {
            Id = "p1", Summary = "摘要", FirstKeptEntryId = "u1", TimestampUtcTicks = 4,
            SystemMessage = new SystemMessage { Content = MessageContent.From("快照"), Timestamp = 4 },
        };
        var path = new SessionEntry[]
        {
            new ModelChangeEntry { Id = "m1", Provider = "p", ModelId = "m1" },
            new ThinkingLevelChangeEntry { Id = "t1", ThinkingLevel = "high" },
            User("u1", "被保留", 2),
            Assistant("a1", "p", "m1", 3),
            compaction,
        };
        var result = Projector.Project(path, ThinkingLevel.Low);
        Assert.Equal(new ModelRef("p", "m1"), result.Model);
        Assert.Equal(ThinkingLevel.High, result.ThinkingLevel);
    }
}
