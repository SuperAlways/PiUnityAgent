using System.Text;
using System.Text.Json.Nodes;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Agent;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

// 工具运行时（P5.5 Task 7 起）：文件内私有 StubTool 供 ToolAdapter / ToolRegistry / AgentLoop 的测试共用。
file sealed class StubTool : ITool
{
    internal StubTool(string name, string description = "", ToolExecutionMode executionMode = ToolExecutionMode.Sequential)
    {
        Name = name;
        Description = description;
        ExecutionMode = executionMode;
    }

    public string Name { get; set; }
    public string Description { get; set; }
    public JsonObject Parameters { get; set; } = new JsonObject { ["type"] = "object" };
    public SideEffectKind SideEffect { get; set; } = SideEffectKind.Idempotent;
    public ToolExecutionMode ExecutionMode { get; set; }

    public Func<JsonObject, JsonNode?>? Prepare { get; set; }

    public Func<ToolInvocation, IToolContext, CancellationToken, Task<AgentToolResult>>? OnExecute { get; set; }

    public JsonNode? PrepareArguments(JsonObject raw) => Prepare?.Invoke(raw);

    public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
        => OnExecute is null
            ? Task.FromResult(new AgentToolResult())
            : OnExecute(invocation, ctx, ct);
}

public sealed class ToolAdapterTests
{
    [Fact]
    public async Task ToAgentTool_maps_the_six_gaps_and_builds_the_invocation()
    {
        var tool = new StubTool("echo", "描述", ToolExecutionMode.Parallel)
        {
            Prepare = raw => new JsonObject { ["prepared"] = raw["raw"]?.DeepClone() },
        };
        ToolInvocation? seen = null;

        var agentTool = ToolAdapter.ToAgentTool(tool, (_, inv, _) =>
        {
            seen = inv;
            return Task.FromResult(new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "ok" } } });
        });

        Assert.Equal("echo", agentTool.Name);
        Assert.Equal("echo", agentTool.Label);
        Assert.Equal("描述", agentTool.Description);
        Assert.Same(tool.Parameters, agentTool.Parameters);
        Assert.Equal(ToolExecutionMode.Parallel, agentTool.ExecutionMode);
        Assert.Null(agentTool.ConstrainedSampling);
        Assert.Null(agentTool.OutputSchema);
        Assert.Null(agentTool.Replay);

        var prepared = agentTool.PrepareArguments!(new JsonObject { ["raw"] = 1 });
        Assert.Equal(1, prepared!["prepared"]!.GetValue<int>());

        var args = new JsonObject { ["x"] = 2 };
        var result = await agentTool.Execute("call-1", args, CancellationToken.None, null);

        Assert.False(result.IsError);
        Assert.Equal("call-1", seen!.ToolCallId);
        Assert.Equal("call-1", seen.InputId);          // InputId = ToolCallId（非空时）
        Assert.Equal("echo", seen.Name);
        Assert.Same(args, seen.Arguments);
    }

    [Fact]
    public async Task ToAgentTool_normalizes_exceptions_and_null_results_to_tool_execution_failed()
    {
        var throwing = ToolAdapter.ToAgentTool(new StubTool("t"), (_, _, _) =>
            throw new InvalidOperationException("boom"));
        var r1 = await throwing.Execute("c1", new JsonObject(), CancellationToken.None, null);
        Assert.True(r1.IsError);
        Assert.Contains("boom", ToolAdapter.TextOf(r1.Content));
        Assert.Equal("tool_execution_failed", r1.Details!["code"]!.GetValue<string>());

        var returningNull = ToolAdapter.ToAgentTool(new StubTool("t"), (_, _, _) => Task.FromResult<AgentToolResult>(null!));
        var r2 = await returningNull.Execute("c2", new JsonObject(), CancellationToken.None, null);
        Assert.True(r2.IsError);
        Assert.Contains("tool returned null", ToolAdapter.TextOf(r2.Content));
        Assert.Equal("tool_execution_failed", r2.Details!["code"]!.GetValue<string>());
    }

    [Fact]
    public void Summarize_truncates_to_two_hundred_chars_and_InputIdOf_derives_a_stable_id()
    {
        Assert.Equal("", ToolAdapter.Summarize(null));
        Assert.Equal("short", ToolAdapter.Summarize("short"));
        var longText = new string('a', 500);
        var summary = ToolAdapter.Summarize(longText);
        Assert.Equal(201, summary.Length);             // 200 + "…"
        Assert.EndsWith("…", summary);

        Assert.Equal("call-9", ToolAdapter.InputIdOf("call-9"));
        var derived = ToolAdapter.InputIdOf("");
        Assert.StartsWith("rt-", derived);
        Assert.Equal(11, derived.Length);
    }

    [Fact]
    public void Summarize_truncates_by_character_and_appends_the_ellipsis()
    {
        Assert.Equal(200 + 1, ToolAdapter.Summarize(new string('b', 201)).Length);
        Assert.Equal(new string('b', 200) + "…", ToolAdapter.Summarize(new string('b', 201)));
    }

    [Fact]
    public void ToAgentTool_translates_null_PrepareArguments_into_raw_passthrough()
    {
        var tool = new StubTool("echo");     // Prepare 不设 → ITool.PrepareArguments 返回 null（契约：不加工）
        var agentTool = ToolAdapter.ToAgentTool(tool, (_, _, _) => Task.FromResult(new AgentToolResult()));
        var raw = new JsonObject { ["x"] = 1 };

        var prepared = agentTool.PrepareArguments!(raw);

        Assert.NotNull(prepared);
        Assert.Same(raw, prepared);          // 不是 null，也不是拷贝：原样返回同一个对象
    }
}

// 工具运行时下半（P5.5 Task 9 起）：Guard 链 / RunToolAsync / ToolContext / 嵌套调用。
// 文件内私有便利类（同一文件的测试共用）。
file sealed class DelegateTool : ITool
{
    private readonly Func<ToolInvocation, CancellationToken, Task<AgentToolResult>> _execute;

    internal DelegateTool(string name, Func<ToolInvocation, CancellationToken, Task<AgentToolResult>> execute)
    {
        Name = name;
        _execute = execute;
    }

    public string Name { get; }
    public string Description => string.Empty;
    public JsonObject Parameters { get; } = new JsonObject();
    public SideEffectKind SideEffect => SideEffectKind.Idempotent;
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

    public JsonNode? PrepareArguments(JsonObject raw) => null;

    public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
        => _execute(invocation, ct);
}

file sealed class RecordingGuard : IToolGuard
{
    private readonly ToolGuardDecision?[] _decisions;
    private int _next;

    internal RecordingGuard(List<string> calls, params ToolGuardDecision?[] decisions)
    {
        Calls = calls;
        _decisions = decisions;
    }

    internal List<string> Calls { get; }

    public ValueTask<ToolGuardDecision?> CheckAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
    {
        Calls.Add(invocation.Name);
        var decision = _next < _decisions.Length ? _decisions[_next] : null;
        _next++;
        return new ValueTask<ToolGuardDecision?>(decision);
    }
}

/// <summary>Guard that makes one nested call through <see cref="IToolContext.ExecuteToolAsync"/> for a chosen parent tool, then allows.</summary>
/// <remarks>只对 <c>_parentToolName</c> 发起嵌套调用：嵌套管线会再进 Guard（<c>BeforeToolCall</c>），不设防会递归到配额上限。</remarks>
file sealed class NestedCallingGuard : IToolGuard
{
    private readonly string _parentToolName;
    private readonly string _nestedToolName;
    private readonly JsonObject _nestedArgs;

    internal NestedCallingGuard(string parentToolName, string nestedToolName, JsonObject nestedArgs)
    {
        _parentToolName = parentToolName;
        _nestedToolName = nestedToolName;
        _nestedArgs = nestedArgs;
    }

    internal AgentToolCallOutcome? NestedOutcome { get; private set; }

    public async ValueTask<ToolGuardDecision?> CheckAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
    {
        if (string.Equals(invocation.Name, _parentToolName, StringComparison.Ordinal))
            NestedOutcome = await ctx.ExecuteToolAsync(_nestedToolName, _nestedArgs, ct).ConfigureAwait(false);
        return null;
    }
}

file static class ToolRegistryFixtures
{
    internal static (ToolRegistry Registry, SessionFacts Facts, SessionState State, EventDispatcher Events) Create(
        ITool[] tools, IToolGuard[]? guards = null)
    {
        const string key = "k";
        var facts = SessionFacts.Create(null, "w1", key, null);
        var events = new EventDispatcher(key);
        var state = new SessionState(key, events);
        var registry = new ToolRegistry(
            Array.Empty<ITool>(),
            tools,
            facts,
            state,
            events,
            guards ?? Array.Empty<IToolGuard>(),
            key);
        return (registry, facts, state, events);
    }
}

public sealed class ToolRuntimeTests
{
    private static AgentToolResult Ok(string text) => new AgentToolResult
    {
        Content = new ContentBlock[] { new TextContent { Text = text } },
    };

    private static List<AgentSessionEvent> DrainAll(EventDispatcher events)
    {
        var drained = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(drained.Add, null);
        events.Drain(64);
        return drained;
    }

    [Fact]
    public async Task RunToolAsync_runs_the_guard_chain_and_emits_events_without_touching_history()
    {
        var calls = new List<string>();
        var guard = new RecordingGuard(calls, new ToolGuardDecision { Reason = "blocked" });
        var echoCalled = 0;
        var echo = new DelegateTool("echo", (_, _) => { echoCalled++; return Task.FromResult(Ok("echoed")); });
        var (registry, facts, state, events) = ToolRegistryFixtures.Create(
            tools: new ITool[] { echo }, guards: new IToolGuard[] { guard });

        var result = await registry.RunToolAsync("echo", new JsonObject { ["x"] = 1 }, CancellationToken.None);
        var drained = DrainAll(events);

        Assert.True(result.IsError);
        Assert.Equal("blocked", ToolAdapter.TextOf(result.Content));
        Assert.Equal(0, echoCalled);
        Assert.Single(guard.Calls);
        var started = drained.Single(e => e.Kind == AgentSessionEventKind.ToolStarted).Payload as ToolStartedPayload;
        var ended = drained.Single(e => e.Kind == AgentSessionEventKind.ToolEnded).Payload as ToolEndedPayload;
        Assert.False(string.IsNullOrEmpty(started!.CallId));
        Assert.Null(started.ParentCallId);
        Assert.True(ended!.IsError);
        Assert.Equal(started.CallId, ended.CallId);
        Assert.Empty(state.Messages);
        Assert.Empty(facts.Index.Path);
        Assert.Null(state.Status.CurrentTool);
        Assert.Equal(AgentPhase.Idle, state.Status.Phase);
    }

    [Fact]
    public async Task RunToolAsync_passes_through_when_a_guard_allows()
    {
        var calls = new List<string>();
        var guard = new RecordingGuard(calls);
        var echo = new DelegateTool("echo", (_, _) => Task.FromResult(Ok("echoed")));
        var (registry, facts, state, events) = ToolRegistryFixtures.Create(
            tools: new ITool[] { echo }, guards: new IToolGuard[] { guard });

        var result = await registry.RunToolAsync("echo", new JsonObject { ["x"] = 1 }, CancellationToken.None);
        var drained = DrainAll(events);

        Assert.False(result.IsError);
        Assert.Equal("echoed", ToolAdapter.TextOf(result.Content));
        Assert.Equal(new[] { "echo" }, calls);
        Assert.Equal(2, drained.Count);
        Assert.Equal(AgentSessionEventKind.ToolStarted, drained[0].Kind);
        Assert.Equal(AgentSessionEventKind.ToolEnded, drained[1].Kind);
        var started = Assert.IsType<ToolStartedPayload>(drained[0].Payload);
        var ended = Assert.IsType<ToolEndedPayload>(drained[1].Payload);
        Assert.StartsWith("run-", started.CallId);
        Assert.Equal(12, started.CallId.Length);
        Assert.Equal(started.CallId, ended.CallId);
        Assert.Equal("echo", started.ToolName);
        Assert.Equal("echo", ended.ToolName);
        Assert.Null(started.ParentCallId);
        Assert.Null(ended.ParentCallId);
        Assert.False(ended.IsError);
        Assert.True(ended.DurationMs >= 0);
        Assert.Contains("x", started.ArgsSummary);
        Assert.Equal("echoed", ended.ResultSummary);
        Assert.Empty(state.Messages);
        Assert.Empty(facts.Index.Path);
        Assert.Null(state.Status.CurrentTool);
        Assert.Equal(AgentPhase.Idle, state.Status.Phase);
    }

    [Fact]
    public async Task RunToolAsync_preserves_arguments_when_PrepareArguments_returns_null()
    {
        // DelegateTool 按契约实现 PrepareArguments => null（「不加工」）：完整管线必须把原参数交给工具。
        ToolInvocation? seen = null;
        var echo = new DelegateTool("echo", (inv, _) =>
        {
            seen = inv;
            return Task.FromResult(Ok("echoed"));
        });
        var (registry, _, state, _) = ToolRegistryFixtures.Create(tools: new ITool[] { echo });

        var result = await registry.RunToolAsync("echo", new JsonObject { ["x"] = 7 }, CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Equal("echoed", ToolAdapter.TextOf(result.Content));
        Assert.NotNull(seen);
        Assert.Equal(7, seen!.Arguments!["x"]!.GetValue<int>());
        Assert.Empty(state.Messages);
    }

    [Fact]
    public async Task Unknown_tool_or_bad_arguments_returns_an_error()
    {
        var echoCalled = 0;
        var echo = new DelegateTool("echo", (_, _) => { echoCalled++; return Task.FromResult(Ok("echoed")); });
        var (registry, facts, state, events) = ToolRegistryFixtures.Create(tools: new ITool[] { echo });

        var missing = await registry.RunToolAsync("missing", new JsonObject(), CancellationToken.None);
        Assert.True(missing.IsError);
        Assert.Equal("Tool missing not found", ToolAdapter.TextOf(missing.Content));

        var scalar = await registry.RunToolAsync("echo", JsonValue.Create(1)!, CancellationToken.None);
        Assert.True(scalar.IsError);
        Assert.Equal("tool arguments must be a JSON object", ToolAdapter.TextOf(scalar.Content));

        var none = await registry.RunToolAsync("echo", null!, CancellationToken.None);
        Assert.True(none.IsError);
        Assert.Equal("tool arguments must be a JSON object", ToolAdapter.TextOf(none.Content));

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => registry.RunToolAsync(null!, new JsonObject(), CancellationToken.None));

        Assert.Equal(0, echoCalled);
        Assert.Empty(DrainAll(events));
        Assert.Empty(state.Messages);
        Assert.Empty(facts.Index.Path);

        registry.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => registry.RunToolAsync("echo", new JsonObject(), CancellationToken.None));
    }

    [Fact]
    public async Task Guard_chain_runs_in_order_and_short_circuits()
    {
        var firstCalls = new List<string>();
        var secondCalls = new List<string>();
        var thirdCalls = new List<string>();
        var first = new RecordingGuard(firstCalls);                                            // null = 放行
        var second = new RecordingGuard(secondCalls, new ToolGuardDecision { Reason = "denied-by-second" });
        var third = new RecordingGuard(thirdCalls, new ToolGuardDecision { Reason = "should-not-run" });
        var echoCalled = 0;
        var echo = new DelegateTool("echo", (_, _) => { echoCalled++; return Task.FromResult(Ok("echoed")); });
        var (registry, facts, _, _) = ToolRegistryFixtures.Create(
            tools: new ITool[] { echo }, guards: new IToolGuard[] { first, second, third });

        var result = await registry.RunToolAsync("echo", new JsonObject(), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal("denied-by-second", ToolAdapter.TextOf(result.Content));
        Assert.Equal(0, echoCalled);
        Assert.Equal(new[] { "echo" }, firstCalls);
        Assert.Equal(new[] { "echo" }, secondCalls);
        Assert.Empty(thirdCalls);
        Assert.Empty(facts.Diagnostics);

        // 第一个就拒绝 → 后面的 Guard 不再被调。
        var denyFirstCalls = new List<string>();
        var afterCalls = new List<string>();
        var denyFirst = new RecordingGuard(denyFirstCalls, new ToolGuardDecision { Reason = "first-denied" });
        var after = new RecordingGuard(afterCalls);
        var (registry2, _, _, _) = ToolRegistryFixtures.Create(
            tools: new ITool[] { echo }, guards: new IToolGuard[] { denyFirst, after });

        var result2 = await registry2.RunToolAsync("echo", new JsonObject(), CancellationToken.None);

        Assert.True(result2.IsError);
        Assert.Equal("first-denied", ToolAdapter.TextOf(result2.Content));
        Assert.Equal(new[] { "echo" }, denyFirstCalls);
        Assert.Empty(afterCalls);
        Assert.Equal(0, echoCalled);
    }

    [Fact]
    public async Task RequireUserConfirmation_is_denied_with_a_diagnostic()
    {
        var calls = new List<string>();
        var guard = new RecordingGuard(calls, new ToolGuardDecision { Reason = "needs-confirm", RequireUserConfirmation = true });
        var echoCalled = 0;
        var echo = new DelegateTool("echo", (_, _) => { echoCalled++; return Task.FromResult(Ok("echoed")); });
        var (registry, facts, _, events) = ToolRegistryFixtures.Create(
            tools: new ITool[] { echo }, guards: new IToolGuard[] { guard });

        var result = await registry.RunToolAsync("echo", new JsonObject(), CancellationToken.None);
        var drained = DrainAll(events);

        Assert.True(result.IsError);
        Assert.Equal("needs-confirm", ToolAdapter.TextOf(result.Content));
        Assert.Equal(0, echoCalled);
        var diagnostic = Assert.Single(facts.Diagnostics);
        Assert.Contains("echo", diagnostic.Message);
        Assert.Contains("要求用户确认", diagnostic.Message);
        Assert.Contains("按拒绝处理", diagnostic.Message);
        var ended = Assert.IsType<ToolEndedPayload>(drained.Single(e => e.Kind == AgentSessionEventKind.ToolEnded).Payload);
        Assert.True(ended.IsError);
    }

    [Fact]
    public async Task RunToolAsync_accounts_tool_usage_into_session_state()
    {
        var echo = new DelegateTool("echo", (_, _) => Task.FromResult(new AgentToolResult
        {
            Content = new ContentBlock[] { new TextContent { Text = "used" } },
            Usage = new Usage { Input = 7, Output = 3, TotalTokens = 10 },
        }));
        var (registry, _, state, _) = ToolRegistryFixtures.Create(tools: new ITool[] { echo });
        Assert.Equal(0, state.Usage.TotalTokens);

        var result = await registry.RunToolAsync("echo", new JsonObject(), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.NotNull(result.Usage);
        Assert.Equal(7, state.Usage.Input);
        Assert.Equal(3, state.Usage.Output);
        Assert.Equal(10, state.Usage.TotalTokens);
    }

    [Fact]
    public async Task ToolContext_exposes_snapshots_and_serializes_custom_entries()
    {
        IToolContext? captured = null;
        string? probeId = null;
        string? otherId = null;
        string? emptyId = null;
        IReadOnlyList<CustomEntrySnapshot>? notes = null;
        IReadOnlyList<CustomEntrySnapshot>? capped = null;
        IReadOnlyList<CustomEntrySnapshot>? others = null;
        IReadOnlyList<CustomEntrySnapshot>? none = null;
        string? currentToolDuring = null;

        var probe = new StubTool("probe")
        {
            OnExecute = (_, ctx, _) =>
            {
                captured = ctx;
                currentToolDuring = ctx.Status.CurrentTool;
                probeId = ctx.AppendEntry("probe.note", new { Text = "你好", Count = 2 });
                otherId = ctx.AppendEntry("probe.other", new JsonObject { ["k"] = 1 });
                emptyId = ctx.AppendEntry("probe.note");
                notes = ctx.GetCustomEntries("probe.note");
                capped = ctx.GetCustomEntries("probe.note", max: 1);
                others = ctx.GetCustomEntries("probe.other");
                none = ctx.GetCustomEntries("probe.note", max: 0);
                return Task.FromResult(Ok("probed"));
            },
        };

        var (registry, facts, state, events) = ToolRegistryFixtures.Create(tools: new ITool[] { probe });
        state.SetModel("model-x", "provider-y", 128000);
        state.PublishMessages(new Message[]
        {
            new UserMessage { Content = MessageContent.From("hi"), Timestamp = 1 },
        });

        var result = await registry.RunToolAsync("probe", new JsonObject(), CancellationToken.None);
        var drained = DrainAll(events);

        Assert.False(result.IsError);
        Assert.NotNull(captured);
        Assert.Equal("k", captured!.SessionKey);
        Assert.Same(state.Status, captured.Status);
        Assert.Equal("provider-y", captured.Status.ProviderName);
        Assert.Equal("model-x", captured.Status.ModelName);
        Assert.Equal("probe", currentToolDuring);
        Assert.Null(state.Status.CurrentTool);
        Assert.Same(state.Messages, captured.RecentMessages);
        Assert.Single(captured.RecentMessages);
        Assert.NotNull(captured.Documents);

        // AppendEntry：8-hex id、序列化成 JsonNode、立刻进 Path；别 type 隔离；max 生效；max <= 0 为空。
        Assert.NotNull(probeId);
        Assert.Equal(8, probeId!.Length);
        Assert.All(probeId, ch => Assert.True(Uri.IsHexDigit(ch)));
        Assert.NotEqual(probeId, otherId);
        Assert.NotEqual(probeId, emptyId);
        Assert.Equal(3, facts.Index.Path.Count);
        Assert.All(facts.Index.Path, e => Assert.IsType<CustomEntry>(e));

        Assert.NotNull(notes);
        Assert.Equal(new[] { probeId, emptyId }, notes!.Select(n => n.EntryId));
        var data = Assert.IsType<JsonObject>(notes[0].Data);
        Assert.Equal("你好", data["text"]!.GetValue<string>());
        Assert.Equal(2, data["count"]!.GetValue<int>());
        Assert.Null(notes[1].Data);
        Assert.Equal(facts.Get(probeId)!.TimestampUtcTicks, notes[0].TimestampUtcTicks);

        Assert.NotNull(capped);
        Assert.Equal(new[] { emptyId }, capped!.Select(n => n.EntryId));
        Assert.NotNull(others);
        Assert.Equal(new[] { otherId }, others!.Select(n => n.EntryId));
        Assert.Equal(1, ((JsonObject)others[0].Data!)["k"]!.GetValue<int>());
        Assert.NotNull(none);
        Assert.Empty(none!);

        // AppendEntry 不发 EntryAppended（这里只有 RunToolAsync 的两条工具事件）。
        Assert.DoesNotContain(drained, e => e.Kind == AgentSessionEventKind.EntryAppended);
        Assert.Equal(2, drained.Count);
    }

    [Fact]
    public async Task AppendEntry_lands_in_the_branch_without_EntryAppended()
    {
        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, "sessions/tool-context.jsonl");
        var facts = SessionFacts.Create(store, "w1", "k", files);
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        var registry = new ToolRegistry(
            Array.Empty<ITool>(), Array.Empty<ITool>(), facts, state, events, Array.Empty<IToolGuard>(), "k");
        var invocation = new ToolInvocation("call-1", "call-1", "probe", new JsonObject());
        var ctx = new ToolContext(facts, state, "k", invocation, new NestedCallRecorder("call-1"), registry);

        // 还没对话：AppendEntry 只进索引与 _pendingSetup，不建文件（懒创建）。
        var beforeId = ctx.AppendEntry("probe.note", new { Phase = "before" });
        Assert.False(store.Exists);
        Assert.Null(facts.SessionFile);
        Assert.Contains(facts.Index.Path, e => e.Id == beforeId);

        // 令会话已有 header：一条 user 消息触发首写（header → 排队的 custom → 这条消息）。
        await facts.AppendAsync(new MessageEntry
        {
            Message = new UserMessage { Content = MessageContent.From("hi"), Timestamp = 1 },
        }, CancellationToken.None);
        Assert.True(store.Exists);

        // 已建 header：立刻进 Path（leaf 末尾），Flush 后能在文件里读回。
        var afterId = ctx.AppendEntry("probe.note", new { Phase = "after" });
        Assert.Equal(8, afterId.Length);
        var entry = Assert.Single(facts.Index.Path.OfType<CustomEntry>(), c => c.Id == afterId);
        Assert.Equal("probe.note", entry.CustomType);
        Assert.Equal("after", ((JsonObject)entry.Data!)["phase"]!.GetValue<string>());
        Assert.Same(entry, facts.Index.Path[facts.Index.Path.Count - 1]);

        await facts.FlushAsync(CancellationToken.None);
        var read = await store.ReadAllAsync(CancellationToken.None);
        Assert.Contains(read.OfType<CustomEntry>(), c => c.Id == afterId && c.CustomType == "probe.note");
        Assert.Contains(read.OfType<CustomEntry>(), c => c.Id == beforeId && c.CustomType == "probe.note");

        // 读回按分支顺序（旧→新）。
        var notes = ctx.GetCustomEntries("probe.note");
        Assert.Equal(new[] { beforeId, afterId }, notes.Select(n => n.EntryId));

        // 不发 EntryAppended。
        var drained = DrainAll(events);
        Assert.DoesNotContain(drained, e => e.Kind == AgentSessionEventKind.EntryAppended);

        Assert.Throws<ArgumentNullException>(() => ctx.AppendEntry(null!));
    }

    [Fact]
    public async Task InjectMessageAsync_routes_to_the_attached_injector()
    {
        var (registry, facts, state, _) = ToolRegistryFixtures.Create(tools: Array.Empty<ITool>());
        var seen = new List<InjectedMessage>();
        registry.AttachInjector((m, c) =>
        {
            seen.Add(m);
            return Task.CompletedTask;
        });
        var ctx = new ToolContext(
            facts, state, "k",
            new ToolInvocation("call-1", "call-1", "probe", new JsonObject()),
            new NestedCallRecorder("call-1"), registry);

        var msg = new InjectedMessage("hi", "test.type");
        await ctx.InjectMessageAsync(msg, CancellationToken.None);
        Assert.Same(msg, Assert.Single(seen));

        // 未接线的注册表 → InvalidOperationException("注入通道未接线")；接线拒收 null
        var (bare, _, _, _) = ToolRegistryFixtures.Create(tools: Array.Empty<ITool>());
        Assert.Throws<ArgumentNullException>(() => bare.AttachInjector(null!));
        var bareCtx = new ToolContext(
            facts, state, "k",
            new ToolInvocation("call-1", "call-1", "probe", new JsonObject()),
            new NestedCallRecorder("call-1"), bare);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => bareCtx.InjectMessageAsync(msg, CancellationToken.None));
        Assert.Equal("注入通道未接线", ex.Message);
    }

    [Fact]
    public async Task Agent_tool_snapshots_follow_registration_order_and_active_set()
    {
        var (registry, _, _, _) = ToolRegistryFixtures.Create(tools: new ITool[]
        {
            new DelegateTool("a", (_, _) => Task.FromResult(Ok("a"))),
            new DelegateTool("b", (_, _) => Task.FromResult(Ok("b"))),
        });

        Assert.Equal(new[] { "a", "b" }, registry.AllAgentTools.Select(t => t.Name));
        Assert.Equal(new[] { "a", "b" }, registry.ActiveAgentTools.Select(t => t.Name));
        Assert.Same(registry.AllAgentTools[0], registry.ActiveAgentTools[0]);
        var initialActive = registry.ActiveAgentTools;
        Assert.Same(initialActive, registry.ActiveAgentTools);

        registry.SetActiveTools(new[] { "b" });
        Assert.NotSame(initialActive, registry.ActiveAgentTools);
        Assert.Equal(new[] { "b" }, registry.ActiveAgentTools.Select(t => t.Name));
        Assert.Same(registry.AllAgentTools[1], registry.ActiveAgentTools[0]);   // 适配器缓存：同一次注册同一实例
        Assert.Equal(new[] { "a", "b" }, registry.AllAgentTools.Select(t => t.Name));

        registry.SetActiveTools(Array.Empty<string>());
        Assert.Empty(registry.ActiveAgentTools);
        Assert.Equal(new[] { "a", "b" }, registry.AllAgentTools.Select(t => t.Name));
    }

    [Fact]
    public async Task Nested_calls_run_through_the_pipeline_and_record_results()
    {
        var guardCalls = new List<string>();
        var guard = new RecordingGuard(guardCalls);
        var innerCalled = 0;
        IToolContext? innerCtx = null;
        var inner = new StubTool("inner")
        {
            Prepare = raw => raw,       // “不加工”以原参数返回（StubTool 的默认 Prepare 返回 null 会被 Core 归一成空对象）
            OnExecute = (inv, ctx, _) =>
            {
                innerCalled++;
                innerCtx = ctx;
                return Task.FromResult(Ok("inner-ok:" + inv.Arguments!["x"]!.GetValue<int>()));
            },
        };
        var (registry, facts, state, events) = ToolRegistryFixtures.Create(
            tools: new ITool[] { inner }, guards: new IToolGuard[] { guard });

        var parent = new ToolInvocation("call-parent", "call-parent", "outer", new JsonObject());
        var recorder = new NestedCallRecorder(parent.ToolCallId);
        var args = new JsonObject { ["x"] = 7 };

        var outcome = await registry.ExecuteNestedAsync(parent, recorder, "inner", args, CancellationToken.None);
        var drained = DrainAll(events);

        Assert.False(outcome.IsError);
        Assert.Equal("inner-ok:7", ToolAdapter.TextOf(outcome.Result.Content));
        Assert.Equal(1, innerCalled);
        Assert.Equal(new[] { "inner" }, guardCalls);
        Assert.Equal("inner", outcome.ToolCall.Name);
        Assert.StartsWith("nst-", outcome.ToolCall.Id);
        Assert.Equal(12, outcome.ToolCall.Id.Length);
        Assert.Equal(7, outcome.ToolCall.Arguments["x"]!.GetValue<int>());
        Assert.NotNull(innerCtx);
        Assert.Equal("k", innerCtx!.SessionKey);

        var argsBytes = Encoding.UTF8.GetByteCount(args.ToJsonString());
        Assert.Equal(1, recorder.CallCount);
        Assert.Equal(argsBytes, recorder.TotalArgsBytes);
        Assert.True(recorder.Complete);
        var snapshot = recorder.Snapshot();
        Assert.NotNull(snapshot);
        Assert.True(snapshot!.Complete);
        var record = Assert.Single(snapshot.Calls);
        Assert.Equal(outcome.ToolCall.Id, record.Id);
        Assert.Equal("inner", record.Name);
        Assert.Equal(NestedToolCallStatus.Ok, record.Status);
        Assert.NotNull(record.DurationMs);
        Assert.True(record.DurationMs >= 0);
        Assert.Null(record.Error);
        Assert.Equal(7, record.Arguments!["x"]!.GetValue<int>());
        Assert.Null(record.ArgumentsBytes);

        Assert.Equal(2, drained.Count);
        var started = Assert.IsType<ToolStartedPayload>(drained[0].Payload);
        var ended = Assert.IsType<ToolEndedPayload>(drained[1].Payload);
        Assert.Equal(AgentSessionEventKind.ToolStarted, drained[0].Kind);
        Assert.Equal(AgentSessionEventKind.ToolEnded, drained[1].Kind);
        Assert.Equal(outcome.ToolCall.Id, started.CallId);
        Assert.Equal(outcome.ToolCall.Id, ended.CallId);
        Assert.Equal("inner", started.ToolName);
        Assert.Equal("inner", ended.ToolName);
        Assert.Equal(parent.ToolCallId, started.ParentCallId);
        Assert.Equal(parent.ToolCallId, ended.ParentCallId);
        Assert.False(ended.IsError);
        Assert.Equal("inner-ok:7", ended.ResultSummary);
        Assert.Contains("x", started.ArgsSummary);

        // 局部递归器不登记进暂存表（只有顶层递归器进表）。
        Assert.Null(registry.TryTakeNestedCalls(outcome.ToolCall.Id));
        Assert.Null(registry.TryTakeNestedCalls(parent.ToolCallId));
        Assert.Empty(state.Messages);
        Assert.Empty(facts.Index.Path);
        Assert.Equal(AgentPhase.Idle, state.Status.Phase);
        Assert.Null(state.Status.CurrentTool);
    }

    [Fact]
    public async Task Nested_unknown_tool_and_failing_tool_are_recorded_as_errors()
    {
        var failing = new DelegateTool("fail", (_, _) => Task.FromResult(AgentToolResult.FromError("boom")));
        var throwing = new DelegateTool("throws", (_, _) => throw new InvalidOperationException("kaput"));
        var (registry, _, _, events) = ToolRegistryFixtures.Create(tools: new ITool[] { failing, throwing });
        var parent = new ToolInvocation("call-p", "call-p", "outer", new JsonObject());
        var recorder = new NestedCallRecorder("call-p");

        var missing = await registry.ExecuteNestedAsync(parent, recorder, "missing", null, CancellationToken.None);
        Assert.True(missing.IsError);
        Assert.Equal("Tool missing not found", ToolAdapter.TextOf(missing.Result.Content));
        Assert.StartsWith("nst-", missing.ToolCall.Id);

        var badArgs = await registry.ExecuteNestedAsync(parent, recorder, "fail", JsonValue.Create("x"), CancellationToken.None);
        Assert.True(badArgs.IsError);
        Assert.Equal("tool arguments must be a JSON object", ToolAdapter.TextOf(badArgs.Result.Content));

        var failed = await registry.ExecuteNestedAsync(parent, recorder, "fail", new JsonObject(), CancellationToken.None);
        Assert.True(failed.IsError);
        Assert.Equal("boom", ToolAdapter.TextOf(failed.Result.Content));

        var threw = await registry.ExecuteNestedAsync(parent, recorder, "throws", new JsonObject(), CancellationToken.None);
        Assert.True(threw.IsError);
        Assert.Contains("kaput", ToolAdapter.TextOf(threw.Result.Content));

        var snapshot = recorder.Snapshot();
        Assert.NotNull(snapshot);
        Assert.True(snapshot!.Complete);
        Assert.Equal(4, snapshot.Calls.Count);
        Assert.All(snapshot.Calls, c => Assert.Equal(NestedToolCallStatus.Error, c.Status));
        Assert.Equal("Tool missing not found", snapshot.Calls[0].Error);
        Assert.Equal("tool arguments must be a JSON object", snapshot.Calls[1].Error);
        Assert.Equal("boom", snapshot.Calls[2].Error);
        Assert.Contains("kaput", snapshot.Calls[3].Error!);
        Assert.Equal(4, recorder.CallCount);

        // 未知工具与非对象参数不进管线（不发事件）；后两个走了管线。
        Assert.Equal(4, DrainAll(events).Count);
    }

    [Fact]
    public async Task Nested_quota_rejections_mark_unfinished_and_truncate_error()
    {
        var innerCalled = 0;
        var inner = new DelegateTool("inner", (_, _) => { innerCalled++; return Task.FromResult(Ok("ok")); });
        var (registry, _, _, events) = ToolRegistryFixtures.Create(tools: new ITool[] { inner });
        var parent = new ToolInvocation("call-parent", "call-parent", "outer", new JsonObject());

        // 1) 第 257 次被拒（前 256 次照常执行）。
        var countRecorder = new NestedCallRecorder("call-parent");
        for (var i = 0; i < NestedCallRecorder.MaxCalls; i++)
        {
            var ok = await registry.ExecuteNestedAsync(parent, countRecorder, "inner", new JsonObject(), CancellationToken.None);
            Assert.False(ok.IsError);
        }

        Assert.Equal(NestedCallRecorder.MaxCalls, countRecorder.CallCount);
        Assert.Equal(NestedCallRecorder.MaxCalls, innerCalled);
        Assert.True(countRecorder.Complete);

        var eventsBefore = events.Count;
        var overCount = await registry.ExecuteNestedAsync(parent, countRecorder, "inner", new JsonObject(), CancellationToken.None);
        var overCountText = ToolAdapter.TextOf(overCount.Result.Content);

        Assert.True(overCount.IsError);
        Assert.StartsWith("nested call limit exceeded", overCountText);
        Assert.True(overCountText.Length <= NestedCallRecorder.MaxErrorChars);
        Assert.Equal(NestedCallRecorder.MaxCalls, innerCalled);       // 不执行
        Assert.Equal(eventsBefore, events.Count);                      // 不发事件
        Assert.False(countRecorder.Complete);
        Assert.Equal(NestedCallRecorder.MaxCalls, countRecorder.CallCount);
        Assert.StartsWith("nst-", overCount.ToolCall.Id);

        var countSnapshot = countRecorder.Snapshot();
        Assert.NotNull(countSnapshot);
        Assert.False(countSnapshot!.Complete);
        Assert.Equal(NestedCallRecorder.MaxCalls + 1, countSnapshot.Calls.Count);
        var rejected = countSnapshot.Calls[countSnapshot.Calls.Count - 1];
        Assert.Equal(overCount.ToolCall.Id, rejected.Id);
        Assert.Equal("inner", rejected.Name);
        Assert.Equal(NestedToolCallStatus.Unfinished, rejected.Status);
        Assert.StartsWith("nested call limit exceeded", rejected.Error!);
        Assert.Equal(Encoding.UTF8.GetByteCount(new JsonObject().ToJsonString()), rejected.ArgumentsBytes!.Value);
        Assert.Null(rejected.Arguments);

        // 2) 单次参数 > 8KB。
        var calledBeforeBig = innerCalled;
        var bigRecorder = new NestedCallRecorder("call-parent");
        var big = new JsonObject { ["s"] = new string('a', NestedCallRecorder.MaxArgsBytes) };
        var bigBytes = Encoding.UTF8.GetByteCount(big.ToJsonString());
        Assert.True(bigBytes > NestedCallRecorder.MaxArgsBytes);

        var tooBig = await registry.ExecuteNestedAsync(parent, bigRecorder, "inner", big, CancellationToken.None);

        Assert.True(tooBig.IsError);
        Assert.StartsWith("nested call limit exceeded", ToolAdapter.TextOf(tooBig.Result.Content));
        Assert.Equal(calledBeforeBig, innerCalled);
        Assert.False(bigRecorder.Complete);
        Assert.Equal(0, bigRecorder.CallCount);
        var bigSnapshot = bigRecorder.Snapshot();
        Assert.NotNull(bigSnapshot);
        Assert.False(bigSnapshot!.Complete);
        var bigRecord = Assert.Single(bigSnapshot.Calls);
        Assert.Equal(NestedToolCallStatus.Unfinished, bigRecord.Status);
        Assert.Equal(bigBytes, bigRecord.ArgumentsBytes!.Value);
        Assert.Null(bigRecord.Arguments);

        // 3) 累计参数 > 32KB（每次都在 8KB 以内）。
        var calledBeforeTotal = innerCalled;
        var totalRecorder = new NestedCallRecorder("call-parent");
        var chunk = new JsonObject { ["s"] = new string('b', 7000) };
        var chunkBytes = Encoding.UTF8.GetByteCount(chunk.ToJsonString());
        Assert.True(chunkBytes <= NestedCallRecorder.MaxArgsBytes);

        var accepted = 0;
        while (totalRecorder.TotalArgsBytes + chunkBytes <= NestedCallRecorder.MaxTotalArgsBytes)
        {
            var ok = await registry.ExecuteNestedAsync(parent, totalRecorder, "inner", chunk, CancellationToken.None);
            Assert.False(ok.IsError);
            accepted++;
        }

        Assert.Equal(4, accepted);
        Assert.Equal(calledBeforeTotal + 4, innerCalled);
        var overTotal = await registry.ExecuteNestedAsync(parent, totalRecorder, "inner", chunk, CancellationToken.None);

        Assert.True(overTotal.IsError);
        Assert.StartsWith("nested call limit exceeded", ToolAdapter.TextOf(overTotal.Result.Content));
        Assert.False(totalRecorder.Complete);
        Assert.Equal(4, totalRecorder.CallCount);
        Assert.Equal(calledBeforeTotal + 4, innerCalled);
        var totalSnapshot = totalRecorder.Snapshot();
        Assert.NotNull(totalSnapshot);
        Assert.False(totalSnapshot!.Complete);
        var totalRejected = totalSnapshot.Calls[totalSnapshot.Calls.Count - 1];
        Assert.Equal(NestedToolCallStatus.Unfinished, totalRejected.Status);
        Assert.Equal(chunkBytes, totalRejected.ArgumentsBytes!.Value);

        // 4) 错误文本截断到 500 字符。
        var longError = new DelegateTool("loud", (_, _) => Task.FromResult(AgentToolResult.FromError(new string('e', 2000))));
        var (registry2, _, _, _) = ToolRegistryFixtures.Create(tools: new ITool[] { inner, longError });
        var loudRecorder = new NestedCallRecorder("call-parent");
        var loud = await registry2.ExecuteNestedAsync(parent, loudRecorder, "loud", new JsonObject(), CancellationToken.None);

        Assert.True(loud.IsError);
        var loudSnapshot = loudRecorder.Snapshot();
        Assert.NotNull(loudSnapshot);
        var loudRecord = Assert.Single(loudSnapshot!.Calls);
        Assert.Equal(NestedToolCallStatus.Error, loudRecord.Status);
        Assert.Equal(NestedCallRecorder.MaxErrorChars, loudRecord.Error!.Length);
        Assert.Equal(new string('e', NestedCallRecorder.MaxErrorChars), loudRecord.Error);

        // 5) 超长工具名触发的配额拒绝也截断到 500。
        var longName = "very-long-tool-" + new string('n', 600);
        var longNameRecorder = new NestedCallRecorder("call-parent");
        var rejectedLong = await registry2.ExecuteNestedAsync(parent, longNameRecorder, longName, big, CancellationToken.None);

        Assert.True(rejectedLong.IsError);
        var rejectedLongText = ToolAdapter.TextOf(rejectedLong.Result.Content);
        Assert.Equal(NestedCallRecorder.MaxErrorChars, rejectedLongText.Length);
        Assert.StartsWith("nested call limit exceeded", rejectedLongText);
        var longNameSnapshot = longNameRecorder.Snapshot();
        Assert.NotNull(longNameSnapshot);
        var longNameRecord = Assert.Single(longNameSnapshot!.Calls);
        Assert.Equal(NestedToolCallStatus.Unfinished, longNameRecord.Status);
        Assert.Equal(NestedCallRecorder.MaxErrorChars, longNameRecord.Error!.Length);
        Assert.Equal(rejectedLongText, longNameRecord.Error);
    }

    [Fact]
    public async Task Nested_calls_use_parent_call_id_chain()
    {
        AgentToolCallOutcome? innerOutcome = null;
        var inner = new DelegateTool("inner", (_, _) => Task.FromResult(Ok("inner-done")));
        var outer = new StubTool("outer")
        {
            OnExecute = async (_, ctx, ct) =>
            {
                innerOutcome = await ctx.ExecuteToolAsync("inner", new JsonObject { ["k"] = 1 }, ct);
                return Ok("outer-done");
            },
        };
        var (registry, facts, state, events) = ToolRegistryFixtures.Create(tools: new ITool[] { outer, inner });

        var result = await registry.RunToolAsync("outer", new JsonObject(), CancellationToken.None);
        var drained = DrainAll(events);

        Assert.False(result.IsError);
        Assert.Equal("outer-done", ToolAdapter.TextOf(result.Content));
        Assert.NotNull(innerOutcome);
        Assert.False(innerOutcome!.IsError);
        Assert.Equal("inner-done", ToolAdapter.TextOf(innerOutcome.Result.Content));

        Assert.Equal(4, drained.Count);
        var outerStarted = Assert.IsType<ToolStartedPayload>(drained[0].Payload);
        var innerStarted = Assert.IsType<ToolStartedPayload>(drained[1].Payload);
        var innerEnded = Assert.IsType<ToolEndedPayload>(drained[2].Payload);
        var outerEnded = Assert.IsType<ToolEndedPayload>(drained[3].Payload);
        Assert.Equal(AgentSessionEventKind.ToolStarted, drained[0].Kind);
        Assert.Equal(AgentSessionEventKind.ToolStarted, drained[1].Kind);
        Assert.Equal(AgentSessionEventKind.ToolEnded, drained[2].Kind);
        Assert.Equal(AgentSessionEventKind.ToolEnded, drained[3].Kind);

        Assert.Equal("outer", outerStarted.ToolName);
        Assert.Null(outerStarted.ParentCallId);
        Assert.StartsWith("run-", outerStarted.CallId);
        Assert.Equal(12, outerStarted.CallId.Length);

        Assert.Equal("inner", innerStarted.ToolName);
        Assert.Equal(outerStarted.CallId, innerStarted.ParentCallId);
        Assert.StartsWith("nst-", innerStarted.CallId);
        Assert.NotEqual(outerStarted.CallId, innerStarted.CallId);

        Assert.Equal(innerStarted.CallId, innerEnded.CallId);
        Assert.Equal(outerStarted.CallId, innerEnded.ParentCallId);
        Assert.Equal("inner", innerEnded.ToolName);
        Assert.False(innerEnded.IsError);
        Assert.Equal("inner-done", innerEnded.ResultSummary);

        Assert.Equal(outerStarted.CallId, outerEnded.CallId);
        Assert.Null(outerEnded.ParentCallId);
        Assert.Equal("outer", outerEnded.ToolName);
        Assert.False(outerEnded.IsError);
        Assert.Equal("outer-done", outerEnded.ResultSummary);

        Assert.Empty(state.Messages);
        Assert.Empty(facts.Index.Path);
        Assert.Null(state.Status.CurrentTool);
        Assert.Equal(AgentPhase.Idle, state.Status.Phase);

        // RunToolAsync 结束后自己把顶层递归器取走（不悬挂）。
        Assert.Null(registry.TryTakeNestedCalls(outerStarted.CallId));
    }

    [Fact]
    public async Task Grandchild_calls_are_dropped_and_only_direct_children_attach()
    {
        var cCalled = 0;
        var c = new DelegateTool("c", (_, _) => { cCalled++; return Task.FromResult(Ok("c-done")); });
        var b = new StubTool("b")
        {
            OnExecute = async (_, ctx, ct) =>
            {
                var inner = await ctx.ExecuteToolAsync("c", new JsonObject(), ct);
                Assert.False(inner.IsError);
                Assert.Equal("c-done", ToolAdapter.TextOf(inner.Result.Content));
                return Ok("b-done");
            },
        };
        var a = new StubTool("a")
        {
            OnExecute = async (_, ctx, ct) =>
            {
                var inner = await ctx.ExecuteToolAsync("b", new JsonObject(), ct);
                Assert.False(inner.IsError);
                Assert.Equal("b-done", ToolAdapter.TextOf(inner.Result.Content));
                return Ok("a-done");
            },
        };
        var (registry, _, _, events) = ToolRegistryFixtures.Create(tools: new ITool[] { a, b, c });

        // 顶层 A（走 Core 的那条路：调适配器 Execute）→ B → C。
        var adapterA = registry.AllAgentTools.Single(t => t.Name == "a");
        var resultA = await adapterA.Execute("call-a", new JsonObject(), CancellationToken.None, null);

        Assert.False(resultA.IsError);
        Assert.Equal("a-done", ToolAdapter.TextOf(resultA.Content));
        Assert.Equal(1, cCalled);

        // A 的 Snapshot 只有直接子调用 B（C 不挂上来）。
        var nestedA = registry.TryTakeNestedCalls("call-a");
        Assert.NotNull(nestedA);
        Assert.True(nestedA!.Complete);
        var onlyB = Assert.Single(nestedA.Calls);
        Assert.Equal("b", onlyB.Name);
        Assert.Equal(NestedToolCallStatus.Ok, onlyB.Status);
        Assert.DoesNotContain(nestedA.Calls, r => r.Name == "c");

        var drained = DrainAll(events);
        var bStarted = drained
            .Where(e => e.Kind == AgentSessionEventKind.ToolStarted)
            .Select(e => Assert.IsType<ToolStartedPayload>(e.Payload))
            .Single(p => p.ToolName == "b");
        Assert.Equal("call-a", bStarted.ParentCallId);
        var cStarted = drained
            .Where(e => e.Kind == AgentSessionEventKind.ToolStarted)
            .Select(e => Assert.IsType<ToolStartedPayload>(e.Payload))
            .Single(p => p.ToolName == "c");
        Assert.Equal(bStarted.CallId, cStarted.ParentCallId);

        // B 的局部递归器随 B 结束丢弃：不登记进暂存表。
        Assert.Null(registry.TryTakeNestedCalls(bStarted.CallId));

        // 当 B 自己就是顶层调用时，它的 Snapshot 里有直接子调用 C（每层只挂直接子调用）。
        var adapterB = registry.AllAgentTools.Single(t => t.Name == "b");
        var resultB = await adapterB.Execute("call-b", new JsonObject(), CancellationToken.None, null);
        Assert.False(resultB.IsError);
        var nestedB = registry.TryTakeNestedCalls("call-b");
        Assert.NotNull(nestedB);
        var onlyC = Assert.Single(nestedB!.Calls);
        Assert.Equal("c", onlyC.Name);
        Assert.Equal(NestedToolCallStatus.Ok, onlyC.Status);
        Assert.Equal(2, cCalled);
    }

    [Fact]
    public async Task Top_level_tool_records_multiple_nested_calls_in_order()
    {
        var leafCalled = 0;
        var leaf = new DelegateTool("leaf", (_, _) => { leafCalled++; return Task.FromResult(Ok("leaf")); });
        var side = new DelegateTool("side", (_, _) => Task.FromResult(Ok("side")));
        var middle = new StubTool("middle")
        {
            OnExecute = async (_, ctx, ct) =>
            {
                var r = await ctx.ExecuteToolAsync("leaf", new JsonObject(), ct);
                Assert.False(r.IsError);
                return Ok("middle");
            },
        };
        var outer = new StubTool("outer")
        {
            OnExecute = async (_, ctx, ct) =>
            {
                var first = await ctx.ExecuteToolAsync("middle", new JsonObject(), ct);
                Assert.False(first.IsError);
                var second = await ctx.ExecuteToolAsync("side", new JsonObject(), ct);
                Assert.False(second.IsError);
                var third = await ctx.ExecuteToolAsync("middle", new JsonObject(), ct);
                Assert.False(third.IsError);
                return Ok("outer");
            },
        };
        var (registry, _, _, _) = ToolRegistryFixtures.Create(tools: new ITool[] { outer, middle, side, leaf });

        var adapter = registry.AllAgentTools.Single(t => t.Name == "outer");
        var result = await adapter.Execute("call-outer", new JsonObject(), CancellationToken.None, null);

        Assert.False(result.IsError);
        Assert.Equal(2, leafCalled);
        var nested = registry.TryTakeNestedCalls("call-outer");
        Assert.NotNull(nested);
        Assert.True(nested!.Complete);
        Assert.Equal(new[] { "middle", "side", "middle" }, nested.Calls.Select(c => c.Name));
        Assert.All(nested.Calls, c => Assert.Equal(NestedToolCallStatus.Ok, c.Status));
        Assert.DoesNotContain(nested.Calls, c => c.Name == "leaf");
        Assert.Null(registry.TryTakeNestedCalls("call-outer"));
    }
}

// AgentLoop 工具接线（P5.5 Task 10）：context.Tools / Guard 钩子 / 工具事件 / NestedCalls 补挂。
public sealed class AgentLoopToolTests
{
    private static AgentToolResult Ok(string text) => new AgentToolResult
    {
        Content = new ContentBlock[] { new TextContent { Text = text } },
    };

    /// <summary>订阅后把队列排空（<c>Drain</c> 单次上限 64，多轮事件超过 64 条）。</summary>
    private static List<AgentSessionEvent> DrainAll(EventDispatcher events)
    {
        var drained = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(drained.Add, null);
        while (events.Drain(64) > 0)
        {
        }

        return drained;
    }

    [Fact]
    public async Task Model_initiated_tool_call_runs_end_to_end_with_ordered_events()
    {
        var echo = new DelegateTool("echo", (inv, _) => Task.FromResult(Ok("echoed:" + inv.Arguments!.ToJsonString())));
        var faux = new FauxProvider();
        faux.SetResponses(new[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("echo", new JsonObject { ["x"] = 1 }, "call-1"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });
        var (loop, _, events, facts) = TestLoop.Create(models: new FauxModelPort(faux), tools: new ITool[] { echo });

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        var seen = DrainAll(events);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("done", result.FinalText);

        var startedEvent = seen.Single(e => e.Kind == AgentSessionEventKind.ToolStarted);
        var endedEvent = seen.Single(e => e.Kind == AgentSessionEventKind.ToolEnded);
        var started = Assert.IsType<ToolStartedPayload>(startedEvent.Payload);
        var ended = Assert.IsType<ToolEndedPayload>(endedEvent.Payload);

        Assert.Equal("call-1", started.CallId);
        Assert.Equal("echo", started.ToolName);
        Assert.Null(started.ParentCallId);
        Assert.Equal("{\"x\":1}", started.ArgsSummary);

        Assert.Equal(started.CallId, ended.CallId);
        Assert.Equal("echo", ended.ToolName);
        Assert.Null(ended.ParentCallId);
        Assert.False(ended.IsError);
        Assert.True(ended.DurationMs >= 0);
        Assert.Equal("echoed:{\"x\":1}", ended.ResultSummary);

        var toolResultEntry = facts.Tail(50, new[] { EntryKind.Message }).OfType<MessageEntry>()
            .Select(e => e.Message).OfType<ToolResultMessage>().Single();
        Assert.Equal("call-1", toolResultEntry.ToolCallId);
        Assert.Equal("echo", toolResultEntry.ToolName);
        Assert.False(toolResultEntry.IsError);
        Assert.Equal("echoed:{\"x\":1}", ToolAdapter.TextOf(toolResultEntry.Content));
        Assert.Null(toolResultEntry.NestedCalls);

        var messageEnded = seen.Single(e => e.Kind == AgentSessionEventKind.MessageEnded
            && ((MessageEndedPayload)e.Payload!).Role == MessageRole.ToolResult);
        Assert.True(startedEvent.Seq < endedEvent.Seq);
        Assert.True(endedEvent.Seq < messageEnded.Seq);
    }

    [Fact]
    public async Task Tool_events_and_status_reflect_running_tool()
    {
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new DelegateTool("slow", async (_, _) =>
        {
            entered.TrySetResult(true);
            await release.Task.ConfigureAwait(false);
            return Ok("slow-done");
        });
        var (loop, port, events, _) = TestLoop.Create(tools: new ITool[] { slow });
        port.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("slow", new JsonObject(), "call-slow"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });

        var run = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(AgentPhase.ToolRunning, loop.State.Status.Phase);
        Assert.Equal("slow", loop.State.Status.CurrentTool);

        release.TrySetResult(true);
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(AgentPhase.Idle, loop.State.Status.Phase);
        Assert.Null(loop.State.Status.CurrentTool);

        var seen = DrainAll(events);
        var started = Assert.IsType<ToolStartedPayload>(seen.Single(e => e.Kind == AgentSessionEventKind.ToolStarted).Payload);
        var ended = Assert.IsType<ToolEndedPayload>(seen.Single(e => e.Kind == AgentSessionEventKind.ToolEnded).Payload);
        Assert.Equal("slow", started.ToolName);
        Assert.Equal(started.CallId, ended.CallId);
        Assert.Contains(seen, e => e.Kind == AgentSessionEventKind.PhaseChanged
            && e.Payload is PhaseChangedPayload p && p.From == AgentPhase.Thinking && p.To == AgentPhase.ToolRunning);
        Assert.Contains(seen, e => e.Kind == AgentSessionEventKind.PhaseChanged
            && e.Payload is PhaseChangedPayload p && p.From == AgentPhase.ToolRunning && p.To == AgentPhase.Thinking);
    }

    [Fact]
    public async Task Args_and_result_summaries_are_truncated()
    {
        var tool = new DelegateTool("long", (_, _) => Task.FromResult(Ok(new string('r', 500))));
        var (loop, port, events, _) = TestLoop.Create(tools: new ITool[] { tool });
        port.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(
                Faux.ToolCall("long", new JsonObject { ["payload"] = new string('a', 500) }, "call-long"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        var seen = DrainAll(events);

        Assert.Equal(RunStatus.Completed, result.Status);
        var started = Assert.IsType<ToolStartedPayload>(seen.Single(e => e.Kind == AgentSessionEventKind.ToolStarted).Payload);
        var ended = Assert.IsType<ToolEndedPayload>(seen.Single(e => e.Kind == AgentSessionEventKind.ToolEnded).Payload);

        Assert.True(started.ArgsSummary.Length <= 201);
        Assert.EndsWith("…", started.ArgsSummary);
        Assert.True(ended.ResultSummary.Length <= 201);
        Assert.EndsWith("…", ended.ResultSummary);
        Assert.Equal(new string('r', 200) + "…", ended.ResultSummary);
    }

    [Fact]
    public async Task Tool_set_changes_are_declared_and_removed_tool_is_not_found()
    {
        var gateEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new DelegateTool("gate", async (_, _) =>
        {
            gateEntered.TrySetResult(true);
            await gateRelease.Task.ConfigureAwait(false);
            return Ok("gate-done");
        });
        var otherCalled = 0;
        var other = new DelegateTool("other", (_, _) => { otherCalled++; return Task.FromResult(Ok("other-done")); });
        var (registry, facts, state, events) = ToolRegistryFixtures.Create(tools: new ITool[] { gate, other });

        var faux = new FauxProvider();
        faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("gate", new JsonObject(), "call-gate"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("after-gate")),
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("other", new JsonObject(), "call-other"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });
        var port = new TranscriptCapturingPort(new FauxModelPort(faux));
        var loop = CreateLoop(registry, facts, state, events, port);

        // 第一轮：模型调 gate（阻塞）→ 期间把 active 集改成只有 gate。
        var firstRun = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        await gateEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var effective = registry.SetActiveTools(new[] { "gate" });
        Assert.Equal(new[] { "gate" }, effective);
        gateRelease.TrySetResult(true);
        var firstResult = await firstRun.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(RunStatus.Completed, firstResult.Status);
        Assert.Equal("after-gate", firstResult.FinalText);

        // 第二轮：模型仍调 other —— 已不在 active 集 → 工具结果 "Tool other not found"。
        var secondResult = await loop.RunAsync(new UserTrigger("again"), CancellationToken.None);
        Assert.Equal(RunStatus.Completed, secondResult.Status);
        Assert.Equal("done", secondResult.FinalText);

        Assert.Equal(new[] { "gate" }, state.Status.ActiveToolNames);
        Assert.Equal(0, otherCalled);

        var requests = port.Requests;
        Assert.Equal(4, requests.Count);

        // 第一轮请求：前导 SystemMessage 声明了两个工具。
        var firstAdded = Assert.Single(requests[0].OfType<SystemMessage>(), m => m.ToolsAdded is { Count: > 0 });
        Assert.Equal(new[] { "gate", "other" }, firstAdded.ToolsAdded!.Select(t => t.Name));

        // 第二轮请求：PrepareNextTurn 把新 active 集带进去 → Core 追加一条 ToolsRemoved("other")。
        var removed = Assert.Single(requests[1].OfType<SystemMessage>(), m => m.ToolsRemoved is { Count: > 0 });
        Assert.Equal(new[] { "other" }, removed.ToolsRemoved!.Select(t => t.Name));
        Assert.Null(removed.ToolsAdded);

        // 第二次 run 里模型调 other 的 toolResult 是 not found。
        var notFound = facts.Tail(100, new[] { EntryKind.Message }).OfType<MessageEntry>()
            .Select(e => e.Message).OfType<ToolResultMessage>()
            .Single(m => m.ToolCallId == "call-other");
        Assert.True(notFound.IsError);
        Assert.Equal("Tool other not found", ToolAdapter.TextOf(notFound.Content));
        Assert.Equal("other", notFound.ToolName);
    }

    [Fact]
    public async Task Parent_tool_result_message_carries_nested_calls()
    {
        var inner = new DelegateTool("inner", (inv, _) => Task.FromResult(Ok("inner:" + inv.Arguments!["v"]!.GetValue<int>())));
        var outer = new StubTool("outer")
        {
            OnExecute = async (_, ctx, ct) =>
            {
                var outcome = await ctx.ExecuteToolAsync("inner", new JsonObject { ["v"] = 1 }, ct);
                Assert.False(outcome.IsError);
                Assert.Equal("inner:1", ToolAdapter.TextOf(outcome.Result.Content));
                return Ok("outer-done");
            },
        };
        var (loop, port, events, facts) = TestLoop.Create(tools: new ITool[] { outer, inner });
        port.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("outer", new JsonObject(), "call-outer"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        var seen = DrainAll(events);

        Assert.Equal(RunStatus.Completed, result.Status);

        var outerResult = facts.Tail(50, new[] { EntryKind.Message }).OfType<MessageEntry>()
            .Select(e => e.Message).OfType<ToolResultMessage>()
            .Single(m => m.ToolCallId == "call-outer");
        Assert.False(outerResult.IsError);
        Assert.NotNull(outerResult.NestedCalls);
        Assert.True(outerResult.NestedCalls!.Complete);
        var call = Assert.Single(outerResult.NestedCalls.Calls);
        Assert.Equal("inner", call.Name);
        Assert.Equal(NestedToolCallStatus.Ok, call.Status);
        Assert.NotNull(call.DurationMs);
        Assert.True(call.DurationMs >= 0);
        Assert.False(string.IsNullOrEmpty(call.Id));
        Assert.StartsWith("nst-", call.Id);
        Assert.Equal(1, call.Arguments!["v"]!.GetValue<int>());

        // 内存态（State.Messages）拿到的也是补挂后的副本。
        var inMemory = loop.State.Messages.OfType<ToolResultMessage>().Single(m => m.ToolCallId == "call-outer");
        Assert.NotNull(inMemory.NestedCalls);

        // 嵌套事件带 ParentCallId；顶层事件 ParentCallId 为 null。
        var started = seen.Where(e => e.Kind == AgentSessionEventKind.ToolStarted)
            .Select(e => Assert.IsType<ToolStartedPayload>(e.Payload)).ToArray();
        Assert.Equal(2, started.Length);
        var outerStarted = started.Single(p => p.ToolName == "outer");
        var innerStarted = started.Single(p => p.ToolName == "inner");
        Assert.Null(outerStarted.ParentCallId);
        Assert.Equal("call-outer", innerStarted.ParentCallId);
        Assert.StartsWith("nst-", innerStarted.CallId);
    }

    // —— 终审 Important 1：AgentLoop 的 BeforeToolCall 接线（AgentLoop.cs:506）+ 工厂的 options.Guards 映射（AgentSessionFactory.cs:111）——

    /// <summary>手装一个 loop（可指定 guards 与自定义端口）：工厂 / 循环接线测试用，<see cref="TestLoop.Create"/> 把两个守卫列表都写死成空。</summary>
    private static PiUnityAgent.Runtime.Host.Assembly.AgentLoop CreateLoopWithGuards(
        ToolRegistry registry, SessionFacts facts, SessionState state, EventDispatcher events, IModelPort models,
        IReadOnlyList<IToolGuard> guards, AgentSessionOptions? options = null)
        => new(
            facts,
            new ContextAssembler(facts, null),
            registry,
            guards,
            options ?? new AgentSessionOptions("k", "sys", Array.Empty<ITool>()),
            new TestHost(),
            events,
            models,
            state);

    [Fact]
    public async Task Loop_wires_BeforeToolCall_to_the_registry_guard_chain_and_blocks_the_tool()
    {
        var calls = new List<string>();
        var guard = new RecordingGuard(calls, new ToolGuardDecision { Reason = "blocked by guard" });
        var executeCount = 0;
        var echo = new DelegateTool("echo", (_, _) => { executeCount++; return Task.FromResult(Ok("echoed")); });
        var (registry, facts, state, events) = ToolRegistryFixtures.Create(
            tools: new ITool[] { echo }, guards: new IToolGuard[] { guard });

        var faux = new FauxProvider();
        faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(
                Faux.ToolCall("echo", new JsonObject { ["x"] = 1 }, "call-1"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });
        var loop = CreateLoopWithGuards(registry, facts, state, events, new FauxModelPort(faux), new IToolGuard[] { guard });

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        var seen = DrainAll(events);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("done", result.FinalText);

        // 守卫被问到、工具本体没执行（删掉 AgentLoop.cs:506 的 BeforeToolCall 接线 → 这三条红）。
        Assert.Equal(new[] { "echo" }, calls);
        Assert.Equal(0, executeCount);

        // Core 的 blocked 路径：toolResult 是 IsError，文本就是 Guard 给的 Reason。
        var toolResult = facts.Tail(50, new[] { EntryKind.Message }).OfType<MessageEntry>()
            .Select(e => e.Message).OfType<ToolResultMessage>().Single();
        Assert.Equal("call-1", toolResult.ToolCallId);
        Assert.Equal("echo", toolResult.ToolName);
        Assert.True(toolResult.IsError);
        Assert.Equal("blocked by guard", ToolAdapter.TextOf(toolResult.Content));

        // 顺序路径在 PrepareToolCall 之前发 ToolExecutionStart，被拒也发 ToolExecutionEnd：两个事件都在且成对。
        var started = Assert.IsType<ToolStartedPayload>(seen.Single(e => e.Kind == AgentSessionEventKind.ToolStarted).Payload);
        var ended = Assert.IsType<ToolEndedPayload>(seen.Single(e => e.Kind == AgentSessionEventKind.ToolEnded).Payload);
        Assert.Equal("call-1", started.CallId);
        Assert.Equal("echo", started.ToolName);
        Assert.Null(started.ParentCallId);
        Assert.Equal(started.CallId, ended.CallId);
        Assert.Equal("echo", ended.ToolName);
        Assert.Null(ended.ParentCallId);
        Assert.True(ended.IsError);
        Assert.Equal("blocked by guard", ended.ResultSummary);
    }

    [Fact]
    public async Task Factory_maps_options_Guards_into_the_tool_pipeline()
    {
        var calls = new List<string>();
        var guard = new RecordingGuard(calls);   // 无裁决 = 一律放行
        var echoCalled = 0;
        var echo = new DelegateTool("echo", (_, _) => { echoCalled++; return Task.FromResult(Ok("echoed")); });

        var faux = new FauxProvider();
        faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(
                Faux.ToolCall("echo", new JsonObject(), "call-1"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });
        var runtime = TestModelRuntime.ForFaux(faux);
        var options = new AgentSessionOptions("k", "sys", new ITool[] { echo })
        {
            Model = new ModelOptions { Default = new ModelRef("faux", Faux.DefaultModelId) },
            Guards = new IToolGuard[] { guard },
        };

        // 走真实装配路径（工厂第 ④ 步的 options.Guards → ToolRegistry）：删掉 AgentSessionFactory.cs:111 的映射 → calls 空、这里红。
        var session = await AgentSessionFactory.BuildAsync(
            "k", options, "w1", new TestHost(), trace: null, CancellationToken.None, runtime);
        try
        {
            var result = await session.RunAsync(new UserTrigger("hi"), CancellationToken.None);

            Assert.Equal(RunStatus.Completed, result.Status);
            Assert.Equal("done", result.FinalText);
            Assert.Equal(new[] { "echo" }, calls);
            Assert.Equal(1, echoCalled);
        }
        finally
        {
            await ((IAsyncDisposable)session).DisposeAsync();
        }
    }

    // —— spec §4.11 / §7.14：CheckGuardAsync 与 Execute 共用同一个递归器 ——

    [Fact]
    public async Task Guard_nested_call_is_recorded_on_the_parent_tool_result()
    {
        var innerCalls = 0;
        var inner = new DelegateTool("inner", (inv, _) =>
        {
            innerCalls++;
            return Task.FromResult(Ok("inner:" + inv.Arguments!["v"]!.GetValue<int>()));
        });
        var echo = new DelegateTool("echo", (_, _) => Task.FromResult(Ok("echoed")));
        var guard = new NestedCallingGuard("echo", "inner", new JsonObject { ["v"] = 1 });
        var (registry, facts, state, events) = ToolRegistryFixtures.Create(
            tools: new ITool[] { echo, inner }, guards: new IToolGuard[] { guard });

        var faux = new FauxProvider();
        faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(
                Faux.ToolCall("echo", new JsonObject(), "call-1"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });
        var loop = CreateLoopWithGuards(registry, facts, state, events, new FauxModelPort(faux), new IToolGuard[] { guard });

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("done", result.FinalText);
        Assert.NotNull(guard.NestedOutcome);
        Assert.False(guard.NestedOutcome!.IsError);
        Assert.Equal("inner:1", ToolAdapter.TextOf(guard.NestedOutcome.Result.Content));
        Assert.Equal(1, innerCalls);

        // Guard 里的嵌套调用记在父调用的递归器上 → MessageEnd 补挂到父 ToolResultMessage.NestedCalls。
        var parentResult = facts.Tail(50, new[] { EntryKind.Message }).OfType<MessageEntry>()
            .Select(e => e.Message).OfType<ToolResultMessage>().Single(m => m.ToolCallId == "call-1");
        Assert.False(parentResult.IsError);
        Assert.NotNull(parentResult.NestedCalls);
        var call = Assert.Single(parentResult.NestedCalls!.Calls);
        Assert.Equal("inner", call.Name);
        Assert.Equal(NestedToolCallStatus.Ok, call.Status);
        Assert.Equal(1, call.Arguments!["v"]!.GetValue<int>());
    }

    [Fact]
    public async Task Dispose_during_a_gated_run_does_not_break_the_inflight_run()
    {
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new DelegateTool("gate", async (_, _) =>
        {
            entered.TrySetResult(true);
            await release.Task.ConfigureAwait(false);
            return Ok("gate-done");
        });
        var (loop, port, events, _) = TestLoop.Create(tools: new ITool[] { gate });
        port.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("gate", new JsonObject(), "call-gate"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("final")),
        });

        var run = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        loop.Dispose();
        release.TrySetResult(true);

        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("final", result.FinalText);
        Assert.Equal(AgentPhase.Idle, loop.State.Status.Phase);
        Assert.Null(loop.State.Status.CurrentTool);

        var seen = DrainAll(events);
        var started = Assert.IsType<ToolStartedPayload>(seen.Single(e => e.Kind == AgentSessionEventKind.ToolStarted).Payload);
        var ended = Assert.IsType<ToolEndedPayload>(seen.Single(e => e.Kind == AgentSessionEventKind.ToolEnded).Payload);
        Assert.Equal("call-gate", started.CallId);
        Assert.Equal(started.CallId, ended.CallId);
        Assert.Equal("gate-done", ended.ResultSummary);
        Assert.Contains(seen, e => e.Kind == AgentSessionEventKind.RunEnded);

        // 重复 Dispose 幂等。
        loop.Dispose();
    }

    /// <summary>手装一个 loop（T40 要拿 <see cref="ToolRegistry"/> 引用，<see cref="TestLoop.Create"/> 不暴露它）。</summary>
    private static PiUnityAgent.Runtime.Host.Assembly.AgentLoop CreateLoop(
        ToolRegistry registry, SessionFacts facts, SessionState state, EventDispatcher events, IModelPort models)
        => new PiUnityAgent.Runtime.Host.Assembly.AgentLoop(
            facts,
            new ContextAssembler(facts, null),
            registry,
            Array.Empty<IToolGuard>(),
            new AgentSessionOptions("k", "sys", Array.Empty<ITool>()),
            new TestHost(),
            events,
            models,
            state);

    /// <summary>包一层：每次 <c>Stream</c> 把请求的 transcript 消息拍一份快照（T40 断言工具声明）。</summary>
    private sealed class TranscriptCapturingPort : IModelPort
    {
        private readonly IModelPort _inner;
        private readonly object _gate = new object();
        private readonly List<Message[]> _requests = new List<Message[]>();

        internal TranscriptCapturingPort(IModelPort inner) => _inner = inner;

        internal IReadOnlyList<Message[]> Requests
        {
            get { lock (_gate) return _requests.ToArray(); }
        }

        public Model? Resolve(ModelRef? preferred) => _inner.Resolve(preferred);

        public StreamFn Stream => (model, transcript, options) =>
        {
            lock (_gate) _requests.Add(transcript.Messages.ToArray());
            return _inner.Stream(model, transcript, options);
        };
    }
}
