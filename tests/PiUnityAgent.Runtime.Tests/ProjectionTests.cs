using System;
using System.Collections.Generic;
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
/// <para><b>本阶段的 path 就是完整 path</b>（窗口切分与压缩基线归 P5.6）。所以这里测的"状态旁路扫完整 path"
/// 是用"旁路看得到不产出消息的条目"来表达的：thinking / model 的赋值只可能来自旁路。</para>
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

    /// <summary>本阶段刻意不实现的三种（压缩 = P5.6、导航 = P5.6、重试 = P5.8）：<b>不产消息 + 进 <c>SkippedKinds</c></b>。</summary>
    /// <remarks>同一种 kind 出现两次，<c>SkippedKinds</c> 里只有一条（去重、首次出现顺序）：诊断是给作者看的，
    /// 一次压缩记一条就够，逐条记会把诊断刷屏。</remarks>
    [Fact]
    public void Compaction_BranchSummary_ContextEdit_are_skipped_and_reported()
    {
        var path = new SessionEntry[]
        {
            new CompactionEntry { Id = "p1", Summary = "前情提要", FirstKeptEntryId = "u1", TimestampUtcTicks = 1 },
            new BranchSummaryEntry { Id = "b1", FromId = "u1", Summary = "另一条支线" },
            new ContextEditEntry { Id = "e1", TargetId = "a1", Replacement = null },
            new CompactionEntry { Id = "p2", Summary = "又压了一次", FirstKeptEntryId = "u2", TimestampUtcTicks = 2 },
        };

        var result = Projector.Project(path, Fallback);

        Assert.Empty(result.Messages);
        Assert.Equal(
            new[] { EntryKind.Compaction, EntryKind.BranchSummary, EntryKind.ContextEdit },
            result.SkippedKinds);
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
            new CompactionEntry { Id = "p1", Summary = body, FirstKeptEntryId = "u1", TimestampUtcTicks = 1 },
        };
        foreach (var kind in Projector.Project(path, Fallback).SkippedKinds)
            facts.ReportDiagnostic("投影跳过 " + kind + "（本阶段不产出消息）");

        var diagnostic = Assert.Single(facts.Diagnostics);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal(string.Empty, diagnostic.SourcePath);   // 不是文件问题，没有路径可贴
        Assert.Equal("投影跳过 Compaction（本阶段不产出消息）", diagnostic.Message);
        Assert.DoesNotContain(body, diagnostic.Message, StringComparison.Ordinal);
    }
}
