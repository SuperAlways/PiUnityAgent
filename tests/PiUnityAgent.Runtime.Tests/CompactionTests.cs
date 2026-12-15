using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;
using Xunit;

namespace PiUnityAgent.Runtime.Tests;

public sealed class DefaultCompactionStrategyTests
{
    private static MessageEntry U(string id, string text) => new()
    {
        Id = id, TimestampUtcTicks = 1,
        Message = new UserMessage { Content = MessageContent.From(text), Timestamp = 1 },
    };

    private static MessageEntry Asst(string id, string text) => new()
    {
        Id = id, TimestampUtcTicks = 2, Message = Faux.AssistantMessage(text),
    };

    private static (DefaultCompactionStrategy Strategy, RecordingModelPort Rec, FauxProvider Faux, SessionFacts Facts)
        Make(string persona = "你是药老")
    {
        var faux = new FauxProvider();
        var rec = new RecordingModelPort(new FauxModelPort(faux));
        var facts = SessionFacts.Create(null, "w", "k", null);
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        var options = new AgentSessionOptions("k", persona, Array.Empty<ITool>());
        var controller = new ModelController(facts, state, events, options, rec);
        var strategy = new DefaultCompactionStrategy(facts, rec, controller, state, options);
        return (strategy, rec, faux, facts);
    }

    [Fact]
    public void Plan_cuts_at_turn_starts_and_keeps_the_recent_window()
    {
        var (strategy, _, _, _) = Make();
        var window = new SessionEntry[] { U("u1", new string('a', 40)), Asst("a1", new string('b', 40)), U("u2", new string('c', 40)), Asst("a2", new string('d', 40)) };

        var plan = strategy.Plan(new CompactionInput { Window = window, Budget = 12 });

        Assert.Equal("u2", plan.FirstKeptEntryId);
        Assert.Equal(new[] { "u1", "a1" }, plan.EntriesToCompact.Select(e => e.Id));
        Assert.Equal(40, plan.TokensBefore);
        // 不重叠 + 并集 = window
        var kept = window.SkipWhile(e => e.Id != plan.FirstKeptEntryId).Select(e => e.Id);
        Assert.Empty(plan.EntriesToCompact.Select(e => e.Id).Intersect(kept));
        Assert.Equal(window.Select(e => e.Id), plan.EntriesToCompact.Select(e => e.Id).Concat(kept));
    }

    [Fact]
    public void Plan_never_cuts_on_a_tool_result_and_drops_a_leading_compaction()
    {
        var (strategy, _, _, _) = Make();
        var toolResult = new MessageEntry { Id = "tr1", TimestampUtcTicks = 3, Message = new ToolResultMessage { ToolCallId = "c1", ToolName = "grep", IsError = false, Timestamp = 1, Content = new ContentBlock[] { new TextContent { Text = new string('t', 40) } } } };
        var window = new SessionEntry[] { U("u1", new string('a', 40)), Asst("a1", new string('b', 40)), toolResult, U("u2", new string('c', 40)), Asst("a2", new string('d', 40)) };

        var plan = strategy.Plan(new CompactionInput { Window = window, Budget = 5 });

        Assert.Equal("u2", plan.FirstKeptEntryId);                        // 不是 toolResult
        Assert.Equal(new[] { "u1", "a1", "tr1" }, plan.EntriesToCompact.Select(e => e.Id));

        var withOld = new SessionEntry[] { new CompactionEntry { Id = "p0", Summary = "旧", FirstKeptEntryId = "u1" }, U("u1", new string('a', 40)), Asst("a1", new string('b', 40)), U("u2", new string('c', 40)), Asst("a2", new string('d', 40)) };
        var plan2 = strategy.Plan(new CompactionInput { Window = withOld, Budget = 5 });
        Assert.Equal("u2", plan2.FirstKeptEntryId);
        Assert.Equal(new[] { "u1", "a1" }, plan2.EntriesToCompact.Select(e => e.Id));   // 前导 compaction 不进摘要输入
    }

    [Fact]
    public void Plan_swallows_adjacent_empty_metadata_entries_into_the_kept_side_and_returns_empty_when_nothing_fits()
    {
        var (strategy, _, _, _) = Make();
        var window = new SessionEntry[]
        {
            U("u1", new string('a', 40)), Asst("a1", new string('b', 40)),
            new ModelChangeEntry { Id = "m1", Provider = "p", ModelId = "m" },
            U("u2", new string('c', 40)), Asst("a2", new string('d', 40)),
        };
        var plan = strategy.Plan(new CompactionInput { Window = window, Budget = 15 });
        Assert.Equal("m1", plan.FirstKeptEntryId);
        Assert.Equal(new[] { "u1", "a1" }, plan.EntriesToCompact.Select(e => e.Id));

        Assert.Empty(strategy.Plan(new CompactionInput { Window = Array.Empty<SessionEntry>(), Budget = 10 }).EntriesToCompact);
        Assert.Empty(strategy.Plan(new CompactionInput { Window = window, Budget = 1_000_000 }).EntriesToCompact);
        Assert.Empty(strategy.Plan(new CompactionInput { Window = new SessionEntry[] { U("u1", new string('a', 40)), Asst("a1", new string('b', 40)) }, Budget = 1 }).EntriesToCompact);   // cutIndex=0 → 空
    }

    [Fact]
    public async Task Summarize_builds_a_two_message_request_and_serializes_filtered_conversation()
    {
        var (strategy, rec, faux, _) = Make();
        faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("摘要结果")) });
        var entries = new SessionEntry[]
        {
            new MessageEntry { Id = "s0", Message = new SystemMessage { Content = MessageContent.From("人设不该进摘要"), Timestamp = 1 } },
            new MessageEntry { Id = "u0", Message = new UserMessage { Content = MessageContent.From("hi"), Timestamp = 1 } },
            new MessageEntry
            {
                Id = "a0", Message = Faux.AssistantMessage(new ContentBlock[]
                {
                    Faux.Thinking("秘密思考"), Faux.Text("好的"),
                    Faux.ToolCall("edit", new JsonObject { ["path"] = "a.ts" }, "c1"),
                }, StopReason.ToolUse),
            },
            new MessageEntry { Id = "t0", Message = new ToolResultMessage { ToolCallId = "c1", ToolName = "edit", IsError = false, Timestamp = 1, Content = new ContentBlock[] { new TextContent { Text = new string('t', 3000) } } } },
            new CustomMessageEntry { Id = "c0", CustomType = "x", Content = MessageContent.From("状态快照"), Summarizable = false },
            new CustomMessageEntry { Id = "c1", CustomType = "y", Content = MessageContent.From("状态更新"), Summarizable = true },
        };

        var output = await strategy.SummarizeAsync(new CompactionPlan { EntriesToCompact = entries, FirstKeptEntryId = "keep-me", TokensBefore = 100 }, CancellationToken.None);

        Assert.Equal("摘要结果", output.Summary);
        Assert.Equal("keep-me", output.FirstKeptEntryId);
        Assert.NotNull(output.Usage);
        var details = Assert.IsType<JsonObject>(output.Details);
        Assert.Equal(100, details["tokensBefore"]!.GetValue<int>());
        Assert.Equal(6, details["entriesSummarized"]!.GetValue<int>());
        Assert.Equal("faux-1", details["modelUsed"]!.GetValue<string>());

        var transcript = rec.Transcripts.Single();
        Assert.Equal(2, transcript.Count);
        var system = Assert.IsType<SystemMessage>(transcript[0]);
        Assert.Equal(DefaultCompactionStrategy.SummarizationSystemPrompt, Assert.IsType<MessageContent.Text>(system.Content).Value);
        Assert.DoesNotContain("你是药老", Assert.IsType<MessageContent.Text>(system.Content).Value);
        var prompt = Assert.IsType<MessageContent.Text>(Assert.IsType<UserMessage>(transcript[1]).Content).Value;
        Assert.Contains("[User]: hi", prompt);
        Assert.Contains("[Assistant]: 好的", prompt);
        Assert.Contains("[Assistant tool calls]: edit(path=\"a.ts\")", prompt);
        Assert.Contains("[Tool result]: ", prompt);
        Assert.Contains("[... 1000 more characters truncated]", prompt);
        Assert.DoesNotContain(new string('t', 2001), prompt);
        Assert.DoesNotContain("秘密思考", prompt);
        Assert.DoesNotContain("人设不该进摘要", prompt);
        Assert.DoesNotContain("状态快照", prompt);
        Assert.Contains("状态更新", prompt);
        Assert.Contains("## 当前情境", prompt);
        Assert.Contains("## 需要记住的细节", prompt);
        Assert.DoesNotContain("PRESERVE", prompt);
    }

    [Fact]
    public async Task Summarize_switches_to_the_incremental_template_when_a_previous_summary_exists()
    {
        var (strategy, rec, faux, facts) = Make();
        faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("新摘要")) });
        await facts.AppendAsync(new MessageEntry { Message = Faux.AssistantMessage("旧对话") }, CancellationToken.None);
        await facts.AppendAsync(new CompactionEntry { FirstKeptEntryId = "x", Summary = "上一份摘要", TokensBefore = 10 }, CancellationToken.None);

        await strategy.SummarizeAsync(new CompactionPlan
        {
            EntriesToCompact = new SessionEntry[] { new MessageEntry { Message = new UserMessage { Content = MessageContent.From("新话题"), Timestamp = 1 } } },
            FirstKeptEntryId = "k", TokensBefore = 20,
        }, CancellationToken.None);

        var prompt = Assert.IsType<MessageContent.Text>(Assert.IsType<UserMessage>(rec.Transcripts.Single()[1]).Content).Value;
        Assert.Contains("上一份摘要", prompt);
        Assert.Contains("PRESERVE", prompt);
        Assert.Contains("ADD", prompt);
        Assert.Contains("UPDATE", prompt);
        Assert.Contains("新话题", prompt);
    }

    [Fact]
    public async Task Configure_appends_the_custom_instruction_line()
    {
        var (strategy, rec, faux, _) = Make();
        faux.SetResponses(new[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage("一")),
            new FauxResponseStep.Response(Faux.AssistantMessage("二")),
        });
        var plan = new CompactionPlan { EntriesToCompact = new SessionEntry[] { U("u1", "喂") }, FirstKeptEntryId = "k", TokensBefore = 5 };

        strategy.Configure("重点写悬赏任务");
        await strategy.SummarizeAsync(plan, CancellationToken.None);
        Assert.Contains("额外要求：重点写悬赏任务", Assert.IsType<MessageContent.Text>(Assert.IsType<UserMessage>(rec.Transcripts[0][1]).Content).Value);

        strategy.Configure(null);
        await strategy.SummarizeAsync(plan, CancellationToken.None);
        Assert.DoesNotContain("额外要求", Assert.IsType<MessageContent.Text>(Assert.IsType<UserMessage>(rec.Transcripts[1][1]).Content).Value);
    }
}
