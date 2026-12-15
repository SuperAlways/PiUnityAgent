using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;
using Xunit;

namespace PiUnityAgent.Runtime.Tests;

file sealed class SideEffectTool : ITool
{
    internal SideEffectTool(string name, SideEffectKind sideEffect) { Name = name; SideEffect = sideEffect; }
    public string Name { get; }
    public string Description => string.Empty;
    public JsonObject Parameters { get; } = new JsonObject();
    public SideEffectKind SideEffect { get; }
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;
    public JsonNode? PrepareArguments(JsonObject raw) => null;
    public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
        => Task.FromResult(new AgentToolResult());
}

public sealed class BranchSummarizerTests
{
    private static MessageEntry User(string text)
        => new MessageEntry { Message = new UserMessage { Content = MessageContent.From(text), Timestamp = 1 } };

    private static MessageEntry Assistant(string text)
        => new MessageEntry { Message = Faux.AssistantMessage(text) };

    private static (BranchSummarizer Summarizer, SessionFacts Facts, RecordingModelPort Port, FauxProvider Faux, ToolRegistry Registry)
        Make(ITool[]? tools = null)
    {
        var faux = new FauxProvider();
        var port = new RecordingModelPort(new FauxModelPort(faux));
        var facts = SessionFacts.Create(null, "w", "k", null);
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        var options = new AgentSessionOptions("k", "你是药老", tools ?? Array.Empty<ITool>());
        var registry = new ToolRegistry(Array.Empty<ITool>(), tools ?? Array.Empty<ITool>(), facts, state, events, Array.Empty<IToolGuard>(), "k");
        var controller = new ModelController(facts, state, events, options, port);
        var summarizer = new BranchSummarizer(facts, state, events, port, controller, options, registry);
        return (summarizer, facts, port, faux, registry);
    }

    [Fact]
    public async Task Collect_returns_the_abandoned_entries_in_chronological_order()
    {
        var (_, facts, _, _, _) = Make();
        var u1 = (MessageEntry)await facts.AppendAsync(User("u1"), CancellationToken.None);
        var a1 = (MessageEntry)await facts.AppendAsync(Assistant("a1"), CancellationToken.None);
        var u2 = (MessageEntry)await facts.AppendAsync(User("u2"), CancellationToken.None);
        var a2 = (MessageEntry)await facts.AppendAsync(Assistant("a2"), CancellationToken.None);

        var abandoned = BranchSummarizer.Collect(facts, a2.Id, a1.Id);

        Assert.Equal(new[] { u2.Id, a2.Id }, abandoned.Select(e => e.Id));
        Assert.Empty(BranchSummarizer.Collect(facts, null, a1.Id));
        Assert.Equal(new[] { u1.Id, a1.Id, u2.Id, a2.Id }, BranchSummarizer.Collect(facts, a2.Id, null).Select(e => e.Id));
    }

    [Fact]
    public async Task Drift_counts_only_successful_accumulative_writes_and_builds_the_note()
    {
        var (_, facts, _, _, registry) = Make(new ITool[]
        {
            new SideEffectTool("give_item", SideEffectKind.Accumulative),
            new SideEffectTool("read", SideEffectKind.Idempotent),
        });
        var call = Faux.AssistantMessage(new ContentBlock[]
        {
            Faux.ToolCall("give_item", new JsonObject(), "c1"),
            Faux.ToolCall("read", new JsonObject(), "c2"),
        }, StopReason.ToolUse);
        var entries = new SessionEntry[]
        {
            new MessageEntry { Message = call },
            new MessageEntry { Message = new ToolResultMessage { ToolCallId = "c1", ToolName = "give_item", IsError = false, Timestamp = 1, Content = Array.Empty<ContentBlock>() } },
            new MessageEntry { Message = new ToolResultMessage { ToolCallId = "c2", ToolName = "read", IsError = false, Timestamp = 1, Content = Array.Empty<ContentBlock>() } },
        };

        Assert.Equal(1, BranchSummarizer.CountDriftWrites(entries, registry));
        Assert.Equal("自该位置之后，世界已发生变化（1 次写入）。", BranchSummarizer.DriftNote(1));
        Assert.Null(BranchSummarizer.DriftNote(0));

        var failedResult = new SessionEntry[]
        {
            new MessageEntry { Message = call },
            new MessageEntry { Message = new ToolResultMessage { ToolCallId = "c1", ToolName = "give_item", IsError = true, Timestamp = 1, Content = Array.Empty<ContentBlock>() } },
        };
        Assert.Equal(0, BranchSummarizer.CountDriftWrites(failedResult, registry));
        _ = facts;
    }

    [Fact]
    public async Task Generate_asks_the_model_with_a_one_system_one_user_transcript_and_skips_tool_results()
    {
        var (summarizer, _, port, faux, _) = Make();
        faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("分支摘要")) });
        var entries = new SessionEntry[]
        {
            User("玩家说了什么"),
            Assistant("助手回了什么"),
            new MessageEntry { Message = new ToolResultMessage { ToolCallId = "c1", ToolName = "read", IsError = false, Timestamp = 1, Content = new ContentBlock[] { new TextContent { Text = "长工具结果" } } } },
        };

        var output = await summarizer.GenerateAsync(entries, "简短点", CancellationToken.None);

        Assert.NotNull(output);
        Assert.Equal("分支摘要", output!.Summary);
        Assert.NotNull(output.Usage);
        var transcript = port.Transcripts.Single();
        Assert.Equal(2, transcript.Count);
        var system = Assert.IsType<SystemMessage>(transcript[0]);
        Assert.Equal(BranchSummarizer.BranchSummarySystemPrompt, Assert.IsType<MessageContent.Text>(system.Content).Value);
        var prompt = Assert.IsType<MessageContent.Text>(Assert.IsType<UserMessage>(transcript[1]).Content).Value;
        Assert.Contains("以下是被放弃分支的对话", prompt);
        Assert.Contains("[User]: 玩家说了什么", prompt);
        Assert.Contains("[Assistant]: 助手回了什么", prompt);
        Assert.DoesNotContain("长工具结果", prompt);
        Assert.Contains("额外要求：简短点", prompt);
    }

    [Fact]
    public async Task Generate_returns_null_on_failure_and_abort_stops_the_running_call()
    {
        var (summarizer, _, _, faux, _) = Make();
        faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage("x", StopReason.Error, errorMessage: "boom")),
            new FauxResponseStep.Factory(async (_, opts, _, _) =>
            {
                await Task.Delay(Timeout.Infinite, opts!.CancellationToken).ConfigureAwait(false);
                return Faux.AssistantMessage("never");
            }),
        });
        var entries = new SessionEntry[] { User("一") };

        Assert.Null(await summarizer.GenerateAsync(entries, null, CancellationToken.None));

        var gated = summarizer.GenerateAsync(entries, null, CancellationToken.None);
        await Task.Delay(20);
        await summarizer.AbortAsync();
        Assert.Null(await gated);
    }
}
