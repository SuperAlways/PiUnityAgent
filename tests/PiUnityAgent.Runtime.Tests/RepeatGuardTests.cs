using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Agent;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;
using Xunit;

namespace PiUnityAgent.Runtime.Tests;

public sealed class CanonicalJsonTests
{
    [Fact]
    public void Keys_are_ordinal_sorted_compact_and_arrays_keep_order()
    {
        var node = new JsonObject
        {
            ["b"] = 1,
            ["a"] = 2,
            ["arr"] = new JsonArray(JsonValue.Create(3), JsonValue.Create(1), JsonValue.Create(2)),
        };

        Assert.Equal("{\"a\":2,\"arr\":[3,1,2],\"b\":1}", CanonicalJson.Serialize(node));
    }

    [Fact]
    public void Numbers_bools_null_and_missing_key_vs_explicit_null()
    {
        Assert.Equal("{\"d\":1.5,\"i\":1,\"n\":-3,\"one\":1}", CanonicalJson.Serialize(new JsonObject
        {
            ["one"] = 1.0,
            ["d"] = 1.5,
            ["i"] = 1,
            ["n"] = -3,
        }));
        Assert.Equal("true", CanonicalJson.Serialize(JsonValue.Create(true)));
        Assert.Equal("false", CanonicalJson.Serialize(JsonValue.Create(false)));
        Assert.Equal("null", CanonicalJson.Serialize(null));
        Assert.Equal("{\"a\":1}", CanonicalJson.Serialize(new JsonObject { ["a"] = 1 }));
        Assert.Equal("{\"a\":1,\"b\":null}", CanonicalJson.Serialize(new JsonObject { ["a"] = 1, ["b"] = null }));
        Assert.NotEqual(
            CanonicalJson.Serialize(new JsonObject { ["a"] = 1 }),
            CanonicalJson.Serialize(new JsonObject { ["a"] = 1, ["b"] = null }));
    }

    [Fact]
    public void Strings_use_minimal_json_escapes_and_keep_unicode_raw()
    {
        Assert.Equal(
            "{\"s\":\"a\\\"b\\\\c\\nd中文\"}",
            CanonicalJson.Serialize(new JsonObject { ["s"] = "a\"b\\c\nd中文" }));
    }

    [Fact]
    public void Nested_objects_are_sorted_recursively()
    {
        var node = new JsonObject { ["z"] = new JsonObject { ["y"] = 1, ["x"] = 2 } };
        Assert.Equal("{\"z\":{\"x\":2,\"y\":1}}", CanonicalJson.Serialize(node));
    }
}

file sealed class TestRepeatPolicy : IExactToolRepeatPolicy
{
    internal TestRepeatPolicy(int advisory, int termination, IReadOnlyCollection<string> exempt)
    {
        AdvisoryThreshold = advisory;
        TerminationThreshold = termination;
        ExemptToolNames = exempt;
    }

    public int AdvisoryThreshold { get; }
    public int TerminationThreshold { get; }
    public IReadOnlyCollection<string> ExemptToolNames { get; }
}

public sealed class RepeatGuardTests
{
    private static AssistantMessage AssistantOf(ToolCall call)
        => new()
        {
            Content = new ContentBlock[] { call },
            Api = string.Empty,
            Provider = "p",
            Model = "m",
            Usage = new Usage(),
            StopReason = StopReason.ToolUse,
            Timestamp = 1,
        };

    private static BeforeToolCallContext Ctx(string tool, JsonObject? args = null)
    {
        var a = args ?? new JsonObject();
        var call = new ToolCall { Id = "c1", Name = tool, Arguments = a };
        return new BeforeToolCallContext(
            AssistantOf(call), call, a,
            new AgentContext { Messages = new List<Message>() });
    }

    [Fact]
    public void Default_thresholds_advisory_at_3_and_termination_at_5()
    {
        var guard = new RepeatGuard();
        for (var i = 1; i <= 2; i++) Assert.Null(guard.CheckBeforeCall(Ctx("gift")));
        Assert.Null(guard.TryTakeAdvisory());

        Assert.Null(guard.CheckBeforeCall(Ctx("gift")));      // 3 → 劝
        Assert.Equal(
            "你在重复调用同一个工具（gift，参数完全相同，已连续 3 次）。请重新评估计划。",
            guard.TryTakeAdvisory());
        Assert.Null(guard.TryTakeAdvisory());                 // 取走即清空

        Assert.Null(guard.CheckBeforeCall(Ctx("gift")));      // 4 → 仍劝
        Assert.NotNull(guard.TryTakeAdvisory());

        var blocked = guard.CheckBeforeCall(Ctx("gift"));     // 5 → 终止
        Assert.NotNull(blocked);
        Assert.True(blocked!.Block);
        Assert.True(blocked.Terminate);
        Assert.Equal("Repeated identical call to gift 5 times.", blocked.Reason);
    }

    [Fact]
    public void Key_change_resets_count_and_custom_policy_replaces_defaults()
    {
        var guard = new RepeatGuard();
        guard.SetPolicy(new TestRepeatPolicy(2, 3, new[] { "read" }));

        guard.CheckBeforeCall(Ctx("gift", new JsonObject { ["n"] = 1 }));
        Assert.Null(guard.TryTakeAdvisory());
        guard.CheckBeforeCall(Ctx("gift", new JsonObject { ["n"] = 1 }));   // 2 → 劝
        Assert.Contains("已连续 2 次", guard.TryTakeAdvisory()!);

        guard.CheckBeforeCall(Ctx("gift", new JsonObject { ["n"] = 2 }));   // key 变 → 1
        Assert.Null(guard.TryTakeAdvisory());

        guard.Reset();                                                       // 每 run 清零（不清策略）
        guard.CheckBeforeCall(Ctx("gift", new JsonObject { ["n"] = 2 }));   // 1
        Assert.Null(guard.TryTakeAdvisory());
        guard.CheckBeforeCall(Ctx("gift", new JsonObject { ["n"] = 2 }));   // 2 → 劝
        Assert.Contains("已连续 2 次", guard.TryTakeAdvisory()!);
        var third = guard.CheckBeforeCall(Ctx("gift", new JsonObject { ["n"] = 2 }));   // 3 → 终止（策略 3）
        Assert.NotNull(third);
        Assert.Equal("Repeated identical call to gift 3 times.", third!.Reason);

        // 豁免：read 在自定义名单里 → 10 次不劝不拦
        for (var i = 0; i < 10; i++) Assert.Null(guard.CheckBeforeCall(Ctx("read")));
        Assert.Null(guard.TryTakeAdvisory());

        // 豁免工具夹在中间使相邻断掉
        guard.Reset();
        guard.CheckBeforeCall(Ctx("gift", new JsonObject { ["n"] = 9 }));
        guard.CheckBeforeCall(Ctx("gift", new JsonObject { ["n"] = 9 }));
        Assert.NotNull(guard.TryTakeAdvisory());          // 2 → 劝
        guard.CheckBeforeCall(Ctx("read"));                // 相邻断：key 变
        guard.CheckBeforeCall(Ctx("gift", new JsonObject { ["n"] = 9 }));  // count = 1
        Assert.Null(guard.TryTakeAdvisory());
    }

    [Fact]
    public void Null_policy_returns_to_defaults()
    {
        var guard = new RepeatGuard();
        guard.SetPolicy(new TestRepeatPolicy(1, 2, new[] { "gift" }));
        Assert.Null(guard.CheckBeforeCall(Ctx("gift")));
        Assert.Null(guard.TryTakeAdvisory());             // 豁免：1 次也不劝

        guard.SetPolicy(null);                            // 只换策略；计数状态保留（上一条豁免调用已让 count=1）
        guard.CheckBeforeCall(Ctx("gift"));               // count=2
        Assert.Null(guard.TryTakeAdvisory());
        guard.CheckBeforeCall(Ctx("gift"));               // count=3 → 默认 3 劝
        Assert.NotNull(guard.TryTakeAdvisory());
    }

    [Fact]
    public void Canonicalization_failure_is_fail_open_resets_state_and_reports_diagnostic()
    {
        var diagnostics = new List<string>();
        var guard = new RepeatGuard(diagnostics.Add, _ => throw new InvalidOperationException("坏参数"));

        Assert.Null(guard.CheckBeforeCall(Ctx("gift")));
        Assert.Null(guard.TryTakeAdvisory());
        Assert.Equal(new[] { "R16 参数规范化失败已跳过：InvalidOperationException" }, diagnostics);
    }
}

file sealed class LoopCountingTool : ITool
{
    internal LoopCountingTool(string name) => Name = name;
    internal int Executions { get; private set; }
    public string Name { get; }
    public string Description => string.Empty;
    public JsonObject Parameters { get; } = new JsonObject();
    public SideEffectKind SideEffect => SideEffectKind.Idempotent;
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;
    public JsonNode? PrepareArguments(JsonObject raw) => null;
    public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
    {
        Executions++;
        return Task.FromResult(new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "ok" } } });
    }
}

public sealed class RepeatGuardLoopTests
{
    private const string Advisory3 = "你在重复调用同一个工具（gift，参数完全相同，已连续 3 次）。请重新评估计划。";

    private static string TextOf(ToolResultMessage m)
        => string.Concat(m.Content.OfType<TextContent>().Select(t => t.Text));

    private static FauxResponseStep[] Steps(params AssistantMessage[] messages)
        => messages.Select(m => (FauxResponseStep)new FauxResponseStep.Response(m)).ToArray();

    private static AssistantMessage Call(string tool, int n, string id)
        => Faux.AssistantMessage(Faux.ToolCall(tool, new JsonObject { ["n"] = n }, id), StopReason.ToolUse);

    private static void RegisterPolicy(ExtensionTestRig rig, IExactToolRepeatPolicy policy)
        => rig.Register(new RecordingExtension((host, _) => { host.RegisterExactToolRepeatPolicy(policy); return Task.CompletedTask; }));

    [Fact]
    public async Task Default_thresholds_inject_advisory_at_3_and_terminate_at_5()
    {
        var gift = new LoopCountingTool("gift");
        using var rig = new ExtensionTestRig(tools: new ITool[] { gift }, record: true);
        var events = new List<AgentSessionEvent>();
        using var sub = rig.Events.Subscribe(events.Add, null);
        rig.Faux.SetResponses(Steps(Call("gift", 1, "c1"), Call("gift", 1, "c2"), Call("gift", 1, "c3"), Call("gift", 1, "c4"), Call("gift", 1, "c5"), Faux.AssistantMessage("done")));

        var run = await rig.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        while (rig.Events.Drain(64) > 0) { }

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal(4, gift.Executions);
        var results = rig.Facts.Tail(50, new[] { EntryKind.Message }).OfType<MessageEntry>()
            .Select(e => e.Message).OfType<ToolResultMessage>().ToArray();
        Assert.Equal(5, results.Length);
        Assert.False(results[0].IsError);
        Assert.True(results[4].IsError);
        Assert.Equal("Repeated identical call to gift 5 times.", TextOf(results[4]));

        // 计数 3 与 4 都落在 [advisory, termination) → 各暂存一条劝告并在下一次请求前注入（spec §4.7 第 6 步 / §7.5）。
        var advisories = rig.Facts.Index.Path.OfType<CustomMessageEntry>()
            .Where(c => c.CustomType == "tool_repeat_advisory").ToArray();
        Assert.Equal(2, advisories.Length);
        var advisory = advisories[0];
        Assert.Equal(Advisory3, EntrySerializer.ExtractText(advisory.Content));
        Assert.Equal(false, advisory.Display);
        Assert.Equal(false, advisory.Summarizable);
        Assert.Equal("你在重复调用同一个工具（gift，参数完全相同，已连续 4 次）。请重新评估计划。",
            EntrySerializer.ExtractText(advisories[1].Content));

        Assert.Contains(rig.Recording!.Transcripts, t => t.Count > 0
            && t[^1] is UserMessage u && EntrySerializer.ExtractText(u.Content) == Advisory3);

        var appended = events.Where(e => e.Kind == AgentSessionEventKind.EntryAppended)
            .Select(e => (EntrySummary)e.Payload!).Where(s => s.Kind == EntryKind.CustomMessage).ToArray();
        Assert.Equal(2, appended.Length);
        Assert.Equal(advisory.Id, appended[0].EntryId);
        Assert.Equal(advisory.TimestampUtcTicks, appended[0].TimestampUtcTicks);
        var injected = events.Where(e => e.Kind == AgentSessionEventKind.MessageInjected)
            .Select(e => Assert.IsType<MessageInjectedPayload>(e.Payload!)).ToArray();
        Assert.Equal(2, injected.Length);
        foreach (var payload in injected)
        {
            Assert.Equal("tool_repeat_advisory", payload.CustomType);
            Assert.False(payload.Display);
            Assert.False(payload.Summarizable);
            Assert.False(payload.TriggerTurn);
        }

        Assert.True(events.Where(e => e.Kind == AgentSessionEventKind.ToolEnded)
            .Select(e => (ToolEndedPayload)e.Payload!).Last().IsError);
    }

    [Fact]
    public async Task Two_or_fewer_identical_calls_do_not_advise()
    {
        var gift = new LoopCountingTool("gift");
        using var rig = new ExtensionTestRig(tools: new ITool[] { gift }, record: true);
        rig.Faux.SetResponses(Steps(Call("gift", 1, "c1"), Call("gift", 1, "c2"), Faux.AssistantMessage("done")));
        await rig.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        Assert.Equal(2, gift.Executions);
        Assert.DoesNotContain(rig.Facts.Index.Path.OfType<CustomMessageEntry>(), c => c.CustomType == "tool_repeat_advisory");
    }

    [Fact]
    public async Task Reset_rules_key_change_cross_batch_exempt_and_cross_run()
    {
        // ① 参数变 → 重新计数
        var gift = new LoopCountingTool("gift");
        using var rig = new ExtensionTestRig(tools: new ITool[] { gift }, record: true);
        rig.Faux.SetResponses(Steps(Call("gift", 1, "c1"), Call("gift", 1, "c2"), Call("gift", 2, "c3"), Call("gift", 2, "c4"), Faux.AssistantMessage("done")));
        await rig.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        Assert.Equal(4, gift.Executions);
        Assert.DoesNotContain(rig.Facts.Index.Path.OfType<CustomMessageEntry>(), c => c.CustomType == "tool_repeat_advisory");

        // ② 跨批累计：同一 assistant 批内两次 + 下一轮一次 → 第 3 次劝
        var gift2 = new LoopCountingTool("gift");
        using var rig2 = new ExtensionTestRig(tools: new ITool[] { gift2 }, record: true);
        var batch = new ContentBlock[]
        {
            Faux.ToolCall("gift", new JsonObject { ["n"] = 1 }, "c1"),
            Faux.ToolCall("gift", new JsonObject { ["n"] = 1 }, "c2"),
        };
        rig2.Faux.SetResponses(Steps(
            Faux.AssistantMessage(batch, StopReason.ToolUse),
            Call("gift", 1, "c3"),
            Faux.AssistantMessage("done")));
        await rig2.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        Assert.Equal(3, gift2.Executions);
        Assert.Single(rig2.Facts.Index.Path.OfType<CustomMessageEntry>(), c => c.CustomType == "tool_repeat_advisory");

        // ③ 跨 run 清零：run1 两次同参 → run2 第 1 次同参不劝
        var gift3 = new LoopCountingTool("gift");
        using var rig3 = new ExtensionTestRig(tools: new ITool[] { gift3 }, record: true);
        rig3.Faux.SetResponses(Steps(Call("gift", 1, "c1"), Call("gift", 1, "c2"), Faux.AssistantMessage("done")));
        await rig3.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        rig3.Faux.SetResponses(Steps(Call("gift", 1, "c3"), Faux.AssistantMessage("done")));
        await rig3.Loop.RunAsync(new UserTrigger("again"), CancellationToken.None);
        Assert.Equal(3, gift3.Executions);
        Assert.DoesNotContain(rig3.Facts.Index.Path.OfType<CustomMessageEntry>(), c => c.CustomType == "tool_repeat_advisory");

        // ④ 豁免 read：10 次同参不劝不拦；read 夹在两 gift 间使相邻断掉
        var gift4 = new LoopCountingTool("gift");
        var read = new LoopCountingTool("read");
        using var rig4 = new ExtensionTestRig(tools: new ITool[] { gift4, read }, record: true);
        var readSteps = new List<FauxResponseStep>();
        for (var i = 0; i < 10; i++) readSteps.Add(new FauxResponseStep.Response(Call("read", 1, "r" + i)));
        readSteps.Add(new FauxResponseStep.Response(Faux.AssistantMessage("done")));
        rig4.Faux.SetResponses(readSteps.ToArray());
        await rig4.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        Assert.Equal(10, read.Executions);
        Assert.DoesNotContain(rig4.Facts.Index.Path.OfType<CustomMessageEntry>(), c => c.CustomType == "tool_repeat_advisory");

        var gift5 = new LoopCountingTool("gift");
        var read5 = new LoopCountingTool("read");
        using var rig5 = new ExtensionTestRig(tools: new ITool[] { gift5, read5 }, record: true);
        rig5.Faux.SetResponses(Steps(Call("gift", 1, "c1"), Call("gift", 1, "c2"), Call("read", 1, "c3"), Call("gift", 1, "c4"), Faux.AssistantMessage("done")));
        await rig5.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        Assert.Equal(3, gift5.Executions);
        Assert.DoesNotContain(rig5.Facts.Index.Path.OfType<CustomMessageEntry>(), c => c.CustomType == "tool_repeat_advisory");
    }

    [Fact]
    public async Task Custom_policy_replaces_thresholds_and_exempt_list()
    {
        // 自定义 2/3 + 豁免 gift → gift 连 5 次不劝不拦
        var gift = new LoopCountingTool("gift");
        using var rig = new ExtensionTestRig(tools: new ITool[] { gift }, record: true);
        RegisterPolicy(rig, new TestRepeatPolicy(2, 3, new[] { "gift" }));
        rig.Faux.SetResponses(Steps(Call("gift", 1, "c1"), Call("gift", 1, "c2"), Call("gift", 1, "c3"), Call("gift", 1, "c4"), Call("gift", 1, "c5"), Faux.AssistantMessage("done")));
        await rig.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        Assert.Equal(5, gift.Executions);
        Assert.DoesNotContain(rig.Facts.Index.Path.OfType<CustomMessageEntry>(), c => c.CustomType == "tool_repeat_advisory");

        // 自定义 2/3 非豁免：第 2 次后劝（「已连续 2 次」）、第 3 次拦（2 次执行）
        var gift2 = new LoopCountingTool("gift");
        using var rig2 = new ExtensionTestRig(tools: new ITool[] { gift2 }, record: true);
        RegisterPolicy(rig2, new TestRepeatPolicy(2, 3, new[] { "read" }));
        rig2.Faux.SetResponses(Steps(Call("gift", 1, "c1"), Call("gift", 1, "c2"), Call("gift", 1, "c3"), Faux.AssistantMessage("done")));
        await rig2.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        Assert.Equal(2, gift2.Executions);
        var advisory = Assert.Single(rig2.Facts.Index.Path.OfType<CustomMessageEntry>(), c => c.CustomType == "tool_repeat_advisory");
        Assert.Contains("已连续 2 次", EntrySerializer.ExtractText(advisory.Content));
        var results = rig2.Facts.Tail(50, new[] { EntryKind.Message }).OfType<MessageEntry>()
            .Select(e => e.Message).OfType<ToolResultMessage>().ToArray();
        Assert.Equal("Repeated identical call to gift 3 times.", TextOf(results[2]));

        // 阈值 1：第 1 次后即劝；自定义豁免名单取代默认（read 不再豁免）
        var read = new LoopCountingTool("read");
        using var rig3 = new ExtensionTestRig(tools: new ITool[] { read }, record: true);
        RegisterPolicy(rig3, new TestRepeatPolicy(1, 3, new[] { "gift" }));
        rig3.Faux.SetResponses(Steps(Call("read", 1, "c1"), Faux.AssistantMessage("done")));
        await rig3.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        var first = Assert.Single(rig3.Facts.Index.Path.OfType<CustomMessageEntry>(), c => c.CustomType == "tool_repeat_advisory");
        Assert.Contains("已连续 1 次", EntrySerializer.ExtractText(first.Content));
        Assert.Contains("read", EntrySerializer.ExtractText(first.Content));
    }
}
