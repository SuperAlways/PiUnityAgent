using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Agent;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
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
