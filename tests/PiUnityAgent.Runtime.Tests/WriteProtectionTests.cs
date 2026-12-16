using System.Text.Json.Nodes;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;

// 写保护 §A（P5.8 Task 3）：Quarantine 扫描 / 计数 / 预写 + ToolRegistry 顶层 Accumulative 接线。
// §B（Task 4）：三态恢复（Quarantine.RecoverAsync）+ 恢复执行 / 对账（ToolRegistry）+ 工厂接线。

namespace PiUnityAgent.Runtime.Tests;

// 写保护 §A（P5.8 Task 3）：Quarantine 扫描 / 计数 / 预写 + ToolRegistry 顶层 Accumulative 接线。
// 夹具：记录调用的 CountingTool（Name / SideEffect 可配）+ 文件内的 WriteProtectionFixtures（可注入 store / guards）。

/// <summary>测试用假工具：记录每次 <see cref="ExecuteAsync"/> 进入（被调次数 + invocation），可选委托执行体。</summary>
file sealed class CountingTool : ITool
{
    private readonly List<ToolInvocation> _calls = new List<ToolInvocation>();

    internal CountingTool(string name, SideEffectKind sideEffect)
    {
        Name = name;
        SideEffect = sideEffect;
    }

    public string Name { get; }
    public string Description => string.Empty;
    public JsonObject Parameters { get; } = new JsonObject { ["type"] = "object" };
    public SideEffectKind SideEffect { get; }
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

    internal int CallCount => _calls.Count;
    internal IReadOnlyList<ToolInvocation> Calls => _calls;

    internal Func<ToolInvocation, IToolContext, CancellationToken, Task<AgentToolResult>>? OnExecute { get; set; }

    public JsonNode? PrepareArguments(JsonObject raw) => null;

    public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
    {
        _calls.Add(invocation);
        return OnExecute is null
            ? Task.FromResult(WriteProtectionTests.Ok("ok:" + invocation.Name))
            : OnExecute(invocation, ctx, ct);
    }
}

/// <summary>测试用假工具：覆盖 <see cref="ITool.ReconcileAsync"/>（可配裁决 / 抛异常），同时记录执行与对账调用。</summary>
internal sealed class ReconcileTool : ITool
{
    private readonly List<ToolInvocation> _calls = new List<ToolInvocation>();
    private readonly List<ToolInvocation> _reconciles = new List<ToolInvocation>();

    internal ReconcileTool(string name, SideEffectKind sideEffect = SideEffectKind.Accumulative)
    {
        Name = name;
        SideEffect = sideEffect;
    }

    public string Name { get; }
    public string Description => string.Empty;
    public JsonObject Parameters { get; } = new JsonObject { ["type"] = "object" };
    public SideEffectKind SideEffect { get; }
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

    internal int CallCount => _calls.Count;
    internal IReadOnlyList<ToolInvocation> Calls => _calls;
    internal IReadOnlyList<ToolInvocation> ReconcileCalls => _reconciles;

    internal Func<ToolInvocation, IToolContext, CancellationToken, Task<AgentToolResult>>? OnExecute { get; set; }
    internal Func<ToolInvocation, IToolContext, CancellationToken, ValueTask<ToolReconcile>>? OnReconcile { get; set; }

    public JsonNode? PrepareArguments(JsonObject raw) => null;

    public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
    {
        _calls.Add(invocation);
        return OnExecute is null
            ? Task.FromResult(WriteProtectionTests.Ok("ok:" + invocation.Name))
            : OnExecute(invocation, ctx, ct);
    }

    public ValueTask<ToolReconcile> ReconcileAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
    {
        _reconciles.Add(invocation);
        if (OnReconcile is null) return new ValueTask<ToolReconcile>(new ToolReconcile(ReconcileVerdict.Unknown, null));
        return OnReconcile(invocation, ctx, ct);
    }
}

/// <summary>手装一个 <see cref="ToolRegistry"/> + 事实底座（可传 store；store=null 表示只进索引）。</summary>
file static class WriteProtectionFixtures
{
    internal static (ToolRegistry Registry, SessionFacts Facts, SessionState State, EventDispatcher Events) Create(
        ITool[] tools, ISessionStore? store = null, IToolGuard[]? guards = null)
    {
        const string key = "k";
        var facts = SessionFacts.Create(store, "w1", key, null);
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

/// <summary>对指定 <c>toolCallId</c> 的 <c>tool_result</c> 追加抛 <see cref="IOException"/> 的 store（恢复逐调用容错测试）。</summary>
file sealed class ThrowOnToolResultStore : ISessionStore
{
    private readonly string _failCallId;

    internal ThrowOnToolResultStore(string failCallId) => _failCallId = failCallId;

    public string? Location => "mem/test.jsonl";
    public bool Exists => true;

    public Task AppendAsync(FileEntry entry, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (entry is MessageEntry { Message: ToolResultMessage result }
            && string.Equals(result.ToolCallId, _failCallId, StringComparison.Ordinal))
        {
            throw new IOException("测试注入：写 tool_result 失败");
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<FileEntry>> ReadAllAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<FileEntry>>(Array.Empty<FileEntry>());

    public Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    public Task DeleteAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>对 <c>tool_pending</c> 的 <see cref="ISessionStore.AppendAsync"/> 抛 <see cref="IOException"/> 的 store（T4）。</summary>
file sealed class ThrowOnPendingStore : ISessionStore
{
    public string? Location => null;
    public bool Exists => true;

    public Task AppendAsync(FileEntry entry, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (entry is CustomEntry custom && custom.CustomType == "tool_pending")
            throw new IOException("测试注入：预写失败");
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<FileEntry>> ReadAllAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<FileEntry>>(Array.Empty<FileEntry>());

    public Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    public Task DeleteAsync(CancellationToken ct) => Task.CompletedTask;
}

public sealed class WriteProtectionTests
{
    private const string PausedMessage =
        "存在未裁决的隔离写，后续 Accumulative 写已暂停；先调用 ResolveQuarantineAsync 裁决";

    internal static AgentToolResult Ok(string text) => new AgentToolResult
    {
        Content = new ContentBlock[] { new TextContent { Text = text } },
    };

    private static JsonObject DataOf(CustomEntry entry)
        => Assert.IsType<JsonObject>(entry.Data);

    private static int IndexOfJournal(IReadOnlyList<SessionEntry> path, string customType, string toolCallId)
    {
        for (var i = 0; i < path.Count; i++)
        {
            if (path[i] is CustomEntry custom
                && custom.CustomType == customType
                && custom.Data is JsonObject data
                && string.Equals(data["toolCallId"]?.GetValue<string>(), toolCallId, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private static int IndexOfToolResult(IReadOnlyList<SessionEntry> path, string toolCallId)
    {
        for (var i = 0; i < path.Count; i++)
        {
            if (path[i] is MessageEntry { Message: ToolResultMessage result }
                && string.Equals(result.ToolCallId, toolCallId, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private static CustomEntry[] JournalEntries(SessionFacts facts, params string[] customTypes)
    {
        var wanted = new HashSet<string>(customTypes, StringComparer.Ordinal);
        return facts.Index.Path.OfType<CustomEntry>().Where(c => wanted.Contains(c.CustomType)).ToArray();
    }

    [Fact]
    public async Task T1_Accumulative_top_level_call_writes_pending_then_dispatched_before_execute()
    {
        SessionFacts? factsRef = null;
        ToolRegistry? registryRef = null;
        AgentLoop? loopRef = null;
        SessionEntry[]? snapshotAtExecute = null;
        ToolInvocation? invocationAtExecute = null;
        ToolInvocation? inFlightAtExecute = null;
        int? pendingWriteCountAtExecute = null;

        var give = new CountingTool("give", SideEffectKind.Accumulative)
        {
            OnExecute = (inv, _, _) =>
            {
                invocationAtExecute = inv;
                snapshotAtExecute = factsRef!.Index.Path.ToArray();
                inFlightAtExecute = registryRef!.InFlightWrite;
                pendingWriteCountAtExecute = loopRef!.State.Status.PendingWriteCount;
                return Task.FromResult(Ok("given"));
            },
        };

        var store = new JsonlSessionStore(new MemoryFileStore(), "sessions/k.jsonl");
        var (loop, port, _, facts, registry) = TestLoop.CreateWithRegistry(store: store, tools: new ITool[] { give });
        factsRef = facts;
        registryRef = registry;
        loopRef = loop;
        port.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(
                Faux.ToolCall("give", new JsonObject { ["amount"] = 5, ["target"] = "村民" }, "call-1"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(1, give.CallCount);
        Assert.NotNull(snapshotAtExecute);
        Assert.NotNull(invocationAtExecute);
        Assert.Equal("call-1", invocationAtExecute!.ToolCallId);
        Assert.Equal("call-1", invocationAtExecute.InputId);
        Assert.NotNull(inFlightAtExecute);
        Assert.Equal("call-1", inFlightAtExecute!.InputId);
        Assert.Equal(1, pendingWriteCountAtExecute);               // 预写后即刷新计数（spec §4.2.1）：执行期间已是 1
        Assert.Null(registry.InFlightWrite);

        // 执行中的快照：pending 在 dispatched 之前，二者都在工具执行前已落进分支。
        var snapshot = snapshotAtExecute!;
        var pendingIndex = IndexOfJournal(snapshot, "tool_pending", "call-1");
        var dispatchedIndex = IndexOfJournal(snapshot, "tool_dispatched", "call-1");
        Assert.True(pendingIndex >= 0);
        Assert.True(dispatchedIndex > pendingIndex);
        Assert.Equal(-1, IndexOfToolResult(snapshot, "call-1"));   // 执行返回前还没有 tool_result

        var pending = Assert.IsType<CustomEntry>(snapshot[pendingIndex]);
        var pendingData = DataOf(pending);
        Assert.Equal("call-1", pendingData["toolCallId"]!.GetValue<string>());
        Assert.Equal("call-1", pendingData["inputId"]!.GetValue<string>());
        Assert.Equal("give", pendingData["tool"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(invocationAtExecute.Arguments, pendingData["args"]));
        Assert.Equal(5, pendingData["args"]!["amount"]!.GetValue<int>());
        Assert.Equal("村民", pendingData["args"]!["target"]!.GetValue<string>());

        var dispatched = Assert.IsType<CustomEntry>(snapshot[dispatchedIndex]);
        var dispatchedData = DataOf(dispatched);
        Assert.Equal("call-1", dispatchedData["toolCallId"]!.GetValue<string>());
        Assert.Equal("call-1", dispatchedData["inputId"]!.GetValue<string>());

        // 执行返回后：tool_result 落在 journal 之后（全分支唯一的 tool_result）；计数归 0。
        var path = facts.Index.Path;
        var resultIndex = IndexOfToolResult(path, "call-1");
        Assert.True(resultIndex > IndexOfJournal(path, "tool_dispatched", "call-1"));
        Assert.Single(path.OfType<MessageEntry>().Select(e => e.Message).OfType<ToolResultMessage>());
        var toolResult = Assert.IsType<ToolResultMessage>(Assert.IsType<MessageEntry>(path[resultIndex]).Message);
        Assert.Equal("give", toolResult.ToolName);
        Assert.False(toolResult.IsError);
        Assert.Equal("given", ToolAdapter.TextOf(toolResult.Content));
        Assert.Equal(1, JournalEntries(facts, "tool_pending", "tool_dispatched").Count(c => c.CustomType == "tool_pending"));
        Assert.Equal(1, JournalEntries(facts, "tool_pending", "tool_dispatched").Count(c => c.CustomType == "tool_dispatched"));
        Assert.Equal(0, loop.State.Status.PendingWriteCount);
        Assert.Equal(0, loop.State.Status.UnresolvedQuarantineCount);
    }

    [Fact]
    public async Task T2_None_and_Idempotent_tools_write_no_pending()
    {
        var noop = new CountingTool("noop", SideEffectKind.None);
        var idem = new CountingTool("idem", SideEffectKind.Idempotent);
        var (loop, port, _, facts) = TestLoop.Create(tools: new ITool[] { noop, idem });
        port.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(new ContentBlock[]
            {
                Faux.ToolCall("noop", new JsonObject(), "call-none"),
                Faux.ToolCall("idem", new JsonObject(), "call-idem"),
            }, StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(1, noop.CallCount);
        Assert.Equal(1, idem.CallCount);
        Assert.Empty(JournalEntries(facts, "tool_pending", "tool_dispatched", "tool_quarantine"));
        Assert.Equal(0, loop.State.Status.PendingWriteCount);
    }

    [Fact]
    public async Task T3_nested_and_programmatic_calls_do_not_journal()
    {
        // ① 程序化调用 RunToolAsync：Accumulative 也不预写（不进对话历史，没有 tool_result 可闭环）。
        var give = new CountingTool("give", SideEffectKind.Accumulative);
        var (registry, facts, _, _) = WriteProtectionFixtures.Create(new ITool[] { give });

        var runResult = await registry.RunToolAsync("give", new JsonObject { ["amount"] = 1 }, CancellationToken.None);

        Assert.False(runResult.IsError);
        Assert.Equal(1, give.CallCount);
        Assert.Empty(JournalEntries(facts, "tool_pending", "tool_dispatched"));

        // ② 嵌套调用：父 Accumulative 顶层调用有 journal（inputId = 父 ToolCallId），子调用没有。
        var give2 = new CountingTool("give2", SideEffectKind.Accumulative);
        var outer = new CountingTool("outer", SideEffectKind.Accumulative)
        {
            OnExecute = async (_, ctx, ct) =>
            {
                var outcome = await ctx.ExecuteToolAsync("give2", new JsonObject { ["n"] = 2 }, ct);
                Assert.False(outcome.IsError);
                return Ok("outer-done");
            },
        };
        var (registry2, facts2, _, _) = WriteProtectionFixtures.Create(new ITool[] { outer, give2 });
        var adapter = registry2.AllAgentTools.Single(t => t.Name == "outer");

        var outerResult = await adapter.Execute("call-parent", new JsonObject(), CancellationToken.None, null);

        Assert.False(outerResult.IsError);
        Assert.Equal(1, outer.CallCount);
        Assert.Equal(1, give2.CallCount);
        var childCall = give2.Calls[0];
        Assert.StartsWith("nst-", childCall.ToolCallId);
        Assert.NotEqual("call-parent", childCall.ToolCallId);

        var journal = JournalEntries(facts2, "tool_pending", "tool_dispatched");
        var pending = Assert.Single(journal, c => c.CustomType == "tool_pending");
        var pendingData = DataOf(pending);
        Assert.Equal("call-parent", pendingData["toolCallId"]!.GetValue<string>());
        Assert.Equal("call-parent", pendingData["inputId"]!.GetValue<string>());
        Assert.Equal("outer", pendingData["tool"]!.GetValue<string>());

        var dispatched = Assert.Single(journal, c => c.CustomType == "tool_dispatched");
        var dispatchedData = DataOf(dispatched);
        Assert.Equal("call-parent", dispatchedData["toolCallId"]!.GetValue<string>());
        Assert.Equal("call-parent", dispatchedData["inputId"]!.GetValue<string>());

        // 子调用的 id 与工具名都不出现在任何 journal 条目里。
        Assert.DoesNotContain(journal, c =>
            c.Data is JsonObject data
            && (string.Equals(data["tool"]?.GetValue<string>(), "give2", StringComparison.Ordinal)
                || string.Equals(data["toolCallId"]?.GetValue<string>(), childCall.ToolCallId, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task InFlightWrite_is_not_cleared_by_concurrent_programmatic_or_non_journaled_calls()
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var give = new CountingTool("give", SideEffectKind.Accumulative)
        {
            OnExecute = async (_, _, _) =>
            {
                await gate.Task;
                return Ok("given");
            },
        };
        var noop = new CountingTool("noop", SideEffectKind.Idempotent);
        var (registry, facts, _, _) = WriteProtectionFixtures.Create(new ITool[] { give, noop });

        var giveAdapter = registry.AllAgentTools.Single(t => t.Name == "give");
        var blocked = giveAdapter.Execute("call-1", new JsonObject { ["amount"] = 5 }, CancellationToken.None, null);

        // 顶层 Accumulative 已预写并进入工具执行（挂起中）：InFlightWrite 指向它。
        var expected = registry.InFlightWrite;
        Assert.NotNull(expected);
        Assert.Equal("call-1", expected!.InputId);

        // ① 程序化 RunToolAsync（被 _suppressJournal 抑制、不预写）在它挂起期间完成 —— 不得清掉 InFlightWrite。
        var runOutcome = await registry.RunToolAsync("noop", new JsonObject(), CancellationToken.None);
        Assert.False(runOutcome.IsError);
        Assert.Equal(1, noop.CallCount);
        Assert.Same(expected, registry.InFlightWrite);

        // ② 顶层 None/Idempotent 调用（不预写）—— 同样不得清掉 InFlightWrite。
        var noopAdapter = registry.AllAgentTools.Single(t => t.Name == "noop");
        var noopResult = await noopAdapter.Execute("call-idem", new JsonObject(), CancellationToken.None, null);
        Assert.False(noopResult.IsError);
        Assert.Equal(2, noop.CallCount);
        Assert.Same(expected, registry.InFlightWrite);

        // 非累加 / 程序化调用不写 journal：分支上只有挂起的那条预写（pending + dispatched，均为 call-1）。
        var journal = JournalEntries(facts, "tool_pending", "tool_dispatched");
        Assert.Equal(2, journal.Length);
        Assert.Single(journal, c => c.CustomType == "tool_pending");
        Assert.Single(journal, c => c.CustomType == "tool_dispatched");
        Assert.All(journal, c => Assert.Equal("call-1", DataOf(c)["toolCallId"]!.GetValue<string>()));
        Assert.Equal((1, 0), Quarantine.Count(facts));

        // 放行挂起的 Accumulative 写：只有它自己能清掉自己那一格。
        gate.SetResult(true);
        var result = await blocked;
        Assert.False(result.IsError);
        Assert.Null(registry.InFlightWrite);
    }

    [Fact]
    public async Task T4_prewrite_failure_does_not_execute_the_tool()
    {
        var give = new CountingTool("give", SideEffectKind.Accumulative);
        var store = new ThrowOnPendingStore();
        var (registry, facts, _, _) = WriteProtectionFixtures.Create(new ITool[] { give }, store: store);

        // 先落一条对话消息：让 header 写出去，后续 custom entry 才会真的走 store.AppendAsync。
        await facts.AppendAsync(new MessageEntry
        {
            Message = new UserMessage { Content = MessageContent.From("hi"), Timestamp = 1 },
        }, CancellationToken.None);

        var adapter = registry.AllAgentTools.Single(t => t.Name == "give");
        var result = await adapter.Execute("call-1", new JsonObject { ["amount"] = 5 }, CancellationToken.None, null);

        Assert.Equal(0, give.CallCount);                          // 工具未执行
        Assert.True(result.IsError);
        Assert.Contains("预写失败", ToolAdapter.TextOf(result.Content));
        var details = Assert.IsType<JsonObject>(result.Details);
        Assert.Equal("tool_execution_failed", details["code"]!.GetValue<string>());
        Assert.Empty(JournalEntries(facts, "tool_pending", "tool_dispatched"));
    }

    [Fact]
    public async Task T5_unresolved_quarantine_pauses_subsequent_accumulative_writes()
    {
        var give = new CountingTool("give", SideEffectKind.Accumulative);
        var idle = new CountingTool("idle", SideEffectKind.Idempotent);
        var (registry, facts, _, _) = WriteProtectionFixtures.Create(new ITool[] { give, idle });

        await facts.AppendAsync(new CustomEntry
        {
            CustomType = "tool_quarantine",
            Data = new JsonObject
            {
                ["inputId"] = "call-q",
                ["toolCallId"] = "call-q",
                ["tool"] = "give",
                ["args"] = new JsonObject { ["amount"] = 1 },
                ["reason"] = "恢复时查回执返回 Unknown",
                ["quarantinedAtUtcTicks"] = 1L,
            },
        }, CancellationToken.None);

        var giveAdapter = registry.AllAgentTools.Single(t => t.Name == "give");
        var blocked = await giveAdapter.Execute("call-1", new JsonObject { ["amount"] = 5 }, CancellationToken.None, null);

        Assert.Equal(0, give.CallCount);                          // 不执行
        Assert.True(blocked.IsError);
        Assert.Equal(PausedMessage, ToolAdapter.TextOf(blocked.Content));
        Assert.Empty(JournalEntries(facts, "tool_pending", "tool_dispatched"));   // 不写新 pending

        // 另一 Idempotent 工具照常执行。
        var idleAdapter = registry.AllAgentTools.Single(t => t.Name == "idle");
        var okResult = await idleAdapter.Execute("call-2", new JsonObject(), CancellationToken.None, null);
        Assert.False(okResult.IsError);
        Assert.Equal(1, idle.CallCount);
    }

    [Fact]
    public async Task WriteQuarantineAsync_writes_six_camel_case_keys_with_original_args()
    {
        var (_, facts, _, _) = WriteProtectionFixtures.Create(Array.Empty<ITool>());
        var args = new JsonObject { ["amount"] = 3, ["target"] = "铁匠" };
        var invocation = new ToolInvocation("call-q", "call-q", "give", args);

        await Quarantine.WriteQuarantineAsync(facts, invocation, "Abort 超时：工具未在期限内收口");

        var entry = Assert.Single(facts.Index.Path.OfType<CustomEntry>(), c => c.CustomType == "tool_quarantine");
        var data = DataOf(entry);
        Assert.Equal(new[] { "inputId", "toolCallId", "tool", "args", "reason", "quarantinedAtUtcTicks" }, data.Select(p => p.Key));
        Assert.Equal("call-q", data["inputId"]!.GetValue<string>());
        Assert.Equal("call-q", data["toolCallId"]!.GetValue<string>());
        Assert.Equal("give", data["tool"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(args, data["args"]));
        Assert.Equal("Abort 超时：工具未在期限内收口", data["reason"]!.GetValue<string>());
        Assert.True(data["quarantinedAtUtcTicks"]!.GetValue<long>() > 0);
        Assert.Equal((0, 1), Quarantine.Count(facts));
    }

    [Fact]
    public async Task T18_counts_reflect_pending_and_quarantine_on_the_branch()
    {
        var (_, facts, state, _) = WriteProtectionFixtures.Create(Array.Empty<ITool>());

        await facts.AppendAsync(new CustomEntry
        {
            CustomType = "tool_pending",
            Data = new JsonObject
            {
                ["toolCallId"] = "call-1",
                ["inputId"] = "call-1",
                ["tool"] = "give",
                ["args"] = new JsonObject(),
            },
        }, CancellationToken.None);
        await facts.AppendAsync(new CustomEntry
        {
            CustomType = "tool_quarantine",
            Data = new JsonObject
            {
                ["inputId"] = "call-q",
                ["toolCallId"] = "call-q",
                ["tool"] = "give",
                ["args"] = new JsonObject(),
                ["reason"] = "恢复时查回执返回 Unknown",
                ["quarantinedAtUtcTicks"] = 1L,
            },
        }, CancellationToken.None);

        Assert.Equal((1, 1), Quarantine.Count(facts));
        Quarantine.RefreshCounts(facts, state);
        Assert.Equal(1, state.Status.PendingWriteCount);
        Assert.Equal(1, state.Status.UnresolvedQuarantineCount);
        Assert.False(state.Status.IsIdle);

        // 补第一条的 tool_result → pending 归 0，quarantine 仍未裁决。
        await facts.AppendAsync(new MessageEntry
        {
            Message = new ToolResultMessage
            {
                ToolCallId = "call-1",
                ToolName = "give",
                Content = Array.Empty<ContentBlock>(),
                IsError = false,
                Timestamp = 2,
            },
        }, CancellationToken.None);
        Assert.Equal((0, 1), Quarantine.Count(facts));

        // 补隔离那一条的 tool_result → 两者归 0，IsIdle 恢复。
        await facts.AppendAsync(new MessageEntry
        {
            Message = new ToolResultMessage
            {
                ToolCallId = "call-q",
                ToolName = "give",
                Content = Array.Empty<ContentBlock>(),
                IsError = false,
                Timestamp = 3,
            },
        }, CancellationToken.None);
        Assert.Equal((0, 0), Quarantine.Count(facts));
        Quarantine.RefreshCounts(facts, state);
        Assert.Equal(0, state.Status.PendingWriteCount);
        Assert.Equal(0, state.Status.UnresolvedQuarantineCount);
        Assert.True(state.Status.IsIdle);
    }

    // —— §B：三态恢复（P5.8 Task 4）——

    private static async Task AppendAssistantToolCallsAsync(SessionFacts facts, params ToolCall[] calls)
    {
        var blocks = new ContentBlock[calls.Length];
        for (var i = 0; i < calls.Length; i++) blocks[i] = calls[i];
        await facts.AppendAsync(new MessageEntry
        {
            Message = Faux.AssistantMessage(blocks, StopReason.ToolUse),
        }, CancellationToken.None);
    }

    private static Task AppendPendingEntryAsync(SessionFacts facts, string callId, string tool, JsonObject? args)
        => facts.AppendAsync(new CustomEntry
        {
            CustomType = "tool_pending",
            Data = new JsonObject
            {
                ["toolCallId"] = callId,
                ["inputId"] = callId,
                ["tool"] = tool,
                ["args"] = args?.DeepClone(),
            },
        }, CancellationToken.None);

    private static Task AppendDispatchedEntryAsync(SessionFacts facts, string callId)
        => facts.AppendAsync(new CustomEntry
        {
            CustomType = "tool_dispatched",
            Data = new JsonObject { ["toolCallId"] = callId, ["inputId"] = callId },
        }, CancellationToken.None);

    private static Task AppendToolResultEntryAsync(SessionFacts facts, string callId, string toolName, string text, bool isError)
        => facts.AppendAsync(new MessageEntry
        {
            Message = new ToolResultMessage
            {
                ToolCallId = callId,
                ToolName = toolName,
                Content = new ContentBlock[] { new TextContent { Text = text } },
                IsError = isError,
                Timestamp = 1,
            },
        }, CancellationToken.None);

    private static ToolResultMessage SingleToolResult(SessionFacts facts, string callId)
    {
        var matches = facts.Index.Path.OfType<MessageEntry>().Select(e => e.Message).OfType<ToolResultMessage>()
            .Where(r => string.Equals(r.ToolCallId, callId, StringComparison.Ordinal)).ToArray();
        return Assert.Single(matches);
    }

    [Fact]
    public async Task T6_recovery_executes_pending_only_call_with_same_input_id()
    {
        var give = new CountingTool("give", SideEffectKind.Accumulative);
        var (registry, facts, state, _) = WriteProtectionFixtures.Create(new ITool[] { give });
        var callArgs = new JsonObject { ["amount"] = 1 };
        var pendingArgs = new JsonObject { ["amount"] = 2, ["target"] = "铁匠" };
        await AppendAssistantToolCallsAsync(facts, Faux.ToolCall("give", callArgs, "call-1"));
        await AppendPendingEntryAsync(facts, "call-1", "give", pendingArgs);

        var recovered = await Quarantine.RecoverAsync(facts, registry, state, CancellationToken.None);

        Assert.Equal(new QuarantineRecoveryResult(1, 0, 0), recovered);
        Assert.Equal(1, give.CallCount);
        var invocation = give.Calls[0];
        Assert.Equal("call-1", invocation.ToolCallId);
        Assert.Equal("call-1", invocation.InputId);
        Assert.Equal("give", invocation.Name);
        Assert.True(JsonNode.DeepEquals(pendingArgs, invocation.Arguments));   // args 取 pending 的原文，不是 ToolCall 里的

        var path = facts.Index.Path;
        var pendingIndex = IndexOfJournal(path, "tool_pending", "call-1");
        var dispatchedIndex = IndexOfJournal(path, "tool_dispatched", "call-1");
        var resultIndex = IndexOfToolResult(path, "call-1");
        Assert.True(pendingIndex >= 0);
        Assert.True(dispatchedIndex > pendingIndex);
        Assert.True(resultIndex > dispatchedIndex);

        // pending 仍只有原来那一条（不重复写）；dispatched 是补的一条。
        Assert.Single(JournalEntries(facts, "tool_pending"));
        var dispatched = Assert.Single(JournalEntries(facts, "tool_dispatched"));
        var dispatchedData = DataOf(dispatched);
        Assert.Equal("call-1", dispatchedData["toolCallId"]!.GetValue<string>());
        Assert.Equal("call-1", dispatchedData["inputId"]!.GetValue<string>());

        var toolResult = SingleToolResult(facts, "call-1");
        Assert.Equal("give", toolResult.ToolName);
        Assert.False(toolResult.IsError);
        Assert.Equal("ok:give", ToolAdapter.TextOf(toolResult.Content));
        Assert.True(toolResult.Timestamp > 0);
        Assert.Equal(0, state.Status.PendingWriteCount);
        Assert.Equal(0, state.Status.UnresolvedQuarantineCount);
    }

    [Fact]
    public async Task T7_recovery_executes_call_without_any_journal_entry()
    {
        var give = new CountingTool("give", SideEffectKind.Accumulative);
        var (registry, facts, state, _) = WriteProtectionFixtures.Create(new ITool[] { give });
        var callArgs = new JsonObject { ["amount"] = 7, ["target"] = "村民" };
        await AppendAssistantToolCallsAsync(facts, Faux.ToolCall("give", callArgs, "call-1"));

        var recovered = await Quarantine.RecoverAsync(facts, registry, state, CancellationToken.None);

        Assert.Equal(new QuarantineRecoveryResult(1, 0, 0), recovered);
        Assert.Equal(1, give.CallCount);
        Assert.Equal("call-1", give.Calls[0].InputId);
        Assert.True(JsonNode.DeepEquals(callArgs, give.Calls[0].Arguments));

        var path = facts.Index.Path;
        var pendingIndex = IndexOfJournal(path, "tool_pending", "call-1");
        var dispatchedIndex = IndexOfJournal(path, "tool_dispatched", "call-1");
        var resultIndex = IndexOfToolResult(path, "call-1");
        Assert.True(pendingIndex >= 0);
        Assert.True(dispatchedIndex > pendingIndex);
        Assert.True(resultIndex > dispatchedIndex);

        var pendingData = DataOf((CustomEntry)path[pendingIndex]);
        Assert.Equal("give", pendingData["tool"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(callArgs, pendingData["args"]));

        var toolResult = SingleToolResult(facts, "call-1");
        Assert.False(toolResult.IsError);
        Assert.Equal("ok:give", ToolAdapter.TextOf(toolResult.Content));
        Assert.Equal(0, state.Status.PendingWriteCount);
        Assert.True(state.Status.IsIdle);
    }

    private static ReconcileTool ReconcileToolReturning(string name, ReconcileVerdict verdict, string? evidence)
    {
        return new ReconcileTool(name)
        {
            OnReconcile = (_, _, _) => new ValueTask<ToolReconcile>(new ToolReconcile(verdict, evidence)),
        };
    }

    [Fact]
    public async Task T8_recovery_reconciles_applied_with_evidence()
    {
        var give = ReconcileToolReturning("give", ReconcileVerdict.Applied, "世界已改");
        var (registry, facts, state, _) = WriteProtectionFixtures.Create(new ITool[] { give });
        var args = new JsonObject { ["amount"] = 5 };
        await AppendAssistantToolCallsAsync(facts, Faux.ToolCall("give", args, "call-1"));
        await AppendPendingEntryAsync(facts, "call-1", "give", args);
        await AppendDispatchedEntryAsync(facts, "call-1");

        var recovered = await Quarantine.RecoverAsync(facts, registry, state, CancellationToken.None);

        Assert.Equal(new QuarantineRecoveryResult(0, 1, 0), recovered);
        Assert.Equal(0, give.CallCount);
        var reconcileCall = Assert.Single(give.ReconcileCalls);
        Assert.Equal("call-1", reconcileCall.ToolCallId);
        Assert.Equal("call-1", reconcileCall.InputId);
        Assert.Equal("give", reconcileCall.Name);
        Assert.True(JsonNode.DeepEquals(args, reconcileCall.Arguments));

        var toolResult = SingleToolResult(facts, "call-1");
        Assert.Equal("give", toolResult.ToolName);
        Assert.False(toolResult.IsError);
        Assert.Equal("世界已改", ToolAdapter.TextOf(toolResult.Content));
        Assert.Empty(JournalEntries(facts, "tool_quarantine"));
        Assert.Equal(0, state.Status.PendingWriteCount);
        Assert.Equal(0, state.Status.UnresolvedQuarantineCount);
    }

    [Fact]
    public async Task T8b_reconcile_applied_without_evidence_uses_default_text()
    {
        var give = ReconcileToolReturning("give", ReconcileVerdict.Applied, null);
        var (registry, facts, state, _) = WriteProtectionFixtures.Create(new ITool[] { give });
        var args = new JsonObject { ["amount"] = 5 };
        await AppendAssistantToolCallsAsync(facts, Faux.ToolCall("give", args, "call-1"));
        await AppendPendingEntryAsync(facts, "call-1", "give", args);
        await AppendDispatchedEntryAsync(facts, "call-1");

        var recovered = await Quarantine.RecoverAsync(facts, registry, state, CancellationToken.None);

        Assert.Equal(new QuarantineRecoveryResult(0, 1, 0), recovered);
        var toolResult = SingleToolResult(facts, "call-1");
        Assert.False(toolResult.IsError);
        Assert.Equal("已生效（恢复对账：Applied）", ToolAdapter.TextOf(toolResult.Content));
        Assert.Empty(JournalEntries(facts, "tool_quarantine"));
    }

    [Fact]
    public async Task T9_recovery_reconciles_not_applied_as_error_result()
    {
        var give = ReconcileToolReturning("give", ReconcileVerdict.NotApplied, "没有落地");
        var (registry, facts, state, _) = WriteProtectionFixtures.Create(new ITool[] { give });
        var args = new JsonObject { ["amount"] = 5 };
        await AppendAssistantToolCallsAsync(facts, Faux.ToolCall("give", args, "call-1"));
        await AppendPendingEntryAsync(facts, "call-1", "give", args);
        await AppendDispatchedEntryAsync(facts, "call-1");

        var recovered = await Quarantine.RecoverAsync(facts, registry, state, CancellationToken.None);

        Assert.Equal(new QuarantineRecoveryResult(0, 1, 0), recovered);
        Assert.Equal(0, give.CallCount);   // 不自动重放
        var toolResult = SingleToolResult(facts, "call-1");
        Assert.True(toolResult.IsError);
        Assert.Equal("未生效（恢复对账：NotApplied，未重放）", ToolAdapter.TextOf(toolResult.Content));
        Assert.Empty(JournalEntries(facts, "tool_quarantine"));
        Assert.Equal(0, state.Status.PendingWriteCount);
        Assert.Equal(0, state.Status.UnresolvedQuarantineCount);
        Assert.True(state.Status.IsIdle);
    }

    [Fact]
    public async Task T10_recovery_quarantines_unknown_and_counts_move()
    {
        // CountingTool 不覆盖 ReconcileAsync → 默认 ITool 实现返回 Unknown。
        var give = new CountingTool("give", SideEffectKind.Accumulative);
        var (registry, facts, state, _) = WriteProtectionFixtures.Create(new ITool[] { give });
        var args = new JsonObject { ["amount"] = 9, ["target"] = "药老" };
        await AppendAssistantToolCallsAsync(facts, Faux.ToolCall("give", args, "call-1"));
        await AppendPendingEntryAsync(facts, "call-1", "give", args);
        await AppendDispatchedEntryAsync(facts, "call-1");

        var recovered = await Quarantine.RecoverAsync(facts, registry, state, CancellationToken.None);

        Assert.Equal(new QuarantineRecoveryResult(0, 0, 1), recovered);
        Assert.Equal(0, give.CallCount);
        Assert.Equal(-1, IndexOfToolResult(facts.Index.Path, "call-1"));

        var quarantine = Assert.Single(JournalEntries(facts, "tool_quarantine"));
        var data = DataOf(quarantine);
        Assert.Equal(new[] { "inputId", "toolCallId", "tool", "args", "reason", "quarantinedAtUtcTicks" }, data.Select(p => p.Key));
        Assert.Equal("call-1", data["inputId"]!.GetValue<string>());
        Assert.Equal("call-1", data["toolCallId"]!.GetValue<string>());
        Assert.Equal("give", data["tool"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(args, data["args"]));
        Assert.Equal("恢复时查回执返回 Unknown", data["reason"]!.GetValue<string>());
        Assert.True(data["quarantinedAtUtcTicks"]!.GetValue<long>() > 0);

        Assert.Equal(1, state.Status.UnresolvedQuarantineCount);
        Assert.Equal(1, state.Status.PendingWriteCount);
        Assert.False(state.Status.IsIdle);
    }

    [Fact]
    public async Task T11_recovery_quarantines_when_tool_is_missing_or_reconcile_throws()
    {
        var thrower = new ReconcileTool("boom")
        {
            OnReconcile = (_, _, _) => throw new InvalidOperationException("测试注入：对账失败"),
        };
        var (registry, facts, state, _) = WriteProtectionFixtures.Create(new ITool[] { thrower });
        var argsGone = new JsonObject { ["amount"] = 1 };
        var argsBoom = new JsonObject { ["amount"] = 2 };
        await AppendAssistantToolCallsAsync(facts,
            Faux.ToolCall("gone", argsGone, "call-gone"),
            Faux.ToolCall("boom", argsBoom, "call-boom"));

        await AppendPendingEntryAsync(facts, "call-gone", "gone", argsGone);
        await AppendDispatchedEntryAsync(facts, "call-gone");
        await AppendPendingEntryAsync(facts, "call-boom", "boom", argsBoom);
        await AppendDispatchedEntryAsync(facts, "call-boom");

        var recovered = await Quarantine.RecoverAsync(facts, registry, state, CancellationToken.None);   // 不抛

        Assert.Equal(new QuarantineRecoveryResult(0, 0, 2), recovered);
        var quarantines = JournalEntries(facts, "tool_quarantine");
        Assert.Equal(2, quarantines.Length);

        var gone = Assert.Single(quarantines, c => DataOf(c)["toolCallId"]!.GetValue<string>() == "call-gone");
        Assert.Equal("工具 gone 不存在，无法查回执", DataOf(gone)["reason"]!.GetValue<string>());
        Assert.Equal("gone", DataOf(gone)["tool"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(argsGone, DataOf(gone)["args"]));

        var boom = Assert.Single(quarantines, c => DataOf(c)["toolCallId"]!.GetValue<string>() == "call-boom");
        Assert.Equal("恢复时查回执抛出 InvalidOperationException", DataOf(boom)["reason"]!.GetValue<string>());
        Assert.Equal("boom", DataOf(boom)["tool"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(argsBoom, DataOf(boom)["args"]));

        Assert.Equal(-1, IndexOfToolResult(facts.Index.Path, "call-gone"));
        Assert.Equal(-1, IndexOfToolResult(facts.Index.Path, "call-boom"));
        Assert.Equal(2, state.Status.UnresolvedQuarantineCount);
        Assert.False(state.Status.IsIdle);
    }

    [Fact]
    public async Task T12_recovery_continues_after_one_call_throws()
    {
        var bad = new CountingTool("bad", SideEffectKind.Accumulative)
        {
            OnExecute = (_, _, _) => Task.FromException<AgentToolResult>(new Exception("boom")),
        };
        var good = new CountingTool("good", SideEffectKind.Accumulative);
        var (registry, facts, state, _) = WriteProtectionFixtures.Create(new ITool[] { bad, good });
        var badArgs = new JsonObject { ["amount"] = 1 };
        var goodArgs = new JsonObject { ["amount"] = 2 };
        await AppendAssistantToolCallsAsync(facts,
            Faux.ToolCall("bad", badArgs, "call-1"),
            Faux.ToolCall("good", goodArgs, "call-2"));
        await AppendPendingEntryAsync(facts, "call-1", "bad", badArgs);
        await AppendPendingEntryAsync(facts, "call-2", "good", goodArgs);

        var recovered = await Quarantine.RecoverAsync(facts, registry, state, CancellationToken.None);   // 不抛

        Assert.Equal(new QuarantineRecoveryResult(2, 0, 0), recovered);
        Assert.Equal(1, bad.CallCount);
        Assert.Equal(1, good.CallCount);

        var first = SingleToolResult(facts, "call-1");
        Assert.True(first.IsError);
        Assert.Contains("boom", ToolAdapter.TextOf(first.Content));

        var second = SingleToolResult(facts, "call-2");
        Assert.False(second.IsError);
        Assert.Equal("ok:good", ToolAdapter.TextOf(second.Content));

        Assert.Equal(0, state.Status.PendingWriteCount);
        Assert.Empty(JournalEntries(facts, "tool_quarantine"));
    }

    [Fact]
    public async Task T13_recovery_writes_no_events()
    {
        var give = new CountingTool("give", SideEffectKind.Accumulative);
        var (registry, facts, state, events) = WriteProtectionFixtures.Create(new ITool[] { give });
        await AppendAssistantToolCallsAsync(facts, Faux.ToolCall("give", new JsonObject { ["amount"] = 1 }, "call-1"));

        var received = new List<AgentSessionEvent>();
        using var subscription = events.Subscribe(evt => received.Add(evt), null);

        var recovered = await Quarantine.RecoverAsync(facts, registry, state, CancellationToken.None);

        Assert.Equal(1, recovered.Executed);
        Assert.Equal(0, events.Count);   // 恢复期不发布任何事件（分发器队列为空）
        Assert.Equal(0, events.Drain());
        Assert.Empty(received);
    }

    [Fact]
    public async Task T18b_recovery_data_corruption_diagnostic()
    {
        var give = new CountingTool("give", SideEffectKind.Accumulative);
        var idem = new CountingTool("idem", SideEffectKind.Idempotent);
        var (registry, facts, state, _) = WriteProtectionFixtures.Create(new ITool[] { give, idem });
        await AppendAssistantToolCallsAsync(facts,
            Faux.ToolCall("give", new JsonObject { ["amount"] = 1 }, "call-1"),
            Faux.ToolCall("idem", new JsonObject(), "call-2"));
        await AppendToolResultEntryAsync(facts, "call-1", "give", "given", false);
        await AppendToolResultEntryAsync(facts, "call-2", "idem", "ok", false);

        var recovered = await Quarantine.RecoverAsync(facts, registry, state, CancellationToken.None);

        Assert.Equal(new QuarantineRecoveryResult(0, 0, 0), recovered);
        Assert.Equal(0, give.CallCount);
        Assert.Equal(0, idem.CallCount);

        Assert.Single(facts.Diagnostics, d => d.Message == "数据损坏：give 的 tool_result 早于 tool_pending");
        Assert.DoesNotContain(facts.Diagnostics, d => d.Message.Contains("idem"));   // Idempotent / None 不预写是正常
    }

    [Fact]
    public async Task Factory_recovery_runs_during_build_before_session_is_returned()
    {
        var files = new MemoryFileStore();
        const string path = "World_w1/sessions/k.jsonl";
        var giveArgs = new JsonObject { ["amount"] = 1 };
        var healArgs = new JsonObject { ["amount"] = 2, ["target"] = "村民" };

        await files.AppendLineAsync(path, EntrySerializer.Serialize(new SessionHeader
        {
            Version = 1,
            Id = "sid-1",
            WorldId = "w1",
            Key = "k",
            CreatedAtUtcTicks = 1,
        }), CancellationToken.None);
        await files.AppendLineAsync(path, EntrySerializer.Serialize(new MessageEntry
        {
            Id = "a1",
            ParentId = null,
            TimestampUtcTicks = 2,
            Message = Faux.AssistantMessage(new ContentBlock[]
            {
                Faux.ToolCall("give", giveArgs, "call-1"),
                Faux.ToolCall("heal", healArgs, "call-2"),
            }, StopReason.ToolUse),
        }), CancellationToken.None);

        // call-1：pending + dispatched（无 result）→ 对账 Unknown → 隔离。
        await files.AppendLineAsync(path, EntrySerializer.Serialize(new CustomEntry
        {
            Id = "p1",
            ParentId = "a1",
            TimestampUtcTicks = 3,
            CustomType = "tool_pending",
            Data = new JsonObject
            {
                ["toolCallId"] = "call-1",
                ["inputId"] = "call-1",
                ["tool"] = "give",
                ["args"] = giveArgs.DeepClone(),
            },
        }), CancellationToken.None);
        await files.AppendLineAsync(path, EntrySerializer.Serialize(new CustomEntry
        {
            Id = "d1",
            ParentId = "p1",
            TimestampUtcTicks = 4,
            CustomType = "tool_dispatched",
            Data = new JsonObject { ["toolCallId"] = "call-1", ["inputId"] = "call-1" },
        }), CancellationToken.None);

        // call-2：只有 pending（确定没派发）→ 补 dispatched、执行、落 tool_result。
        await files.AppendLineAsync(path, EntrySerializer.Serialize(new CustomEntry
        {
            Id = "p2",
            ParentId = "d1",
            TimestampUtcTicks = 5,
            CustomType = "tool_pending",
            Data = new JsonObject
            {
                ["toolCallId"] = "call-2",
                ["inputId"] = "call-2",
                ["tool"] = "heal",
                ["args"] = healArgs.DeepClone(),
            },
        }), CancellationToken.None);

        var give = new CountingTool("give", SideEffectKind.Accumulative);   // 默认 ReconcileAsync → Unknown
        var heal = new CountingTool("heal", SideEffectKind.Accumulative);
        var host = new TestHost(files);
        await using var sessionHost = new SessionHost(host, new PiSettings(), "w1");
        var session = (AgentSession)await sessionHost.GetOrCreateSessionAsync(
            "k", new AgentSessionOptions("k", "sys", new ITool[] { give, heal }), CancellationToken.None);

        // 恢复在 GetOrCreateSessionAsync 返回前就跑完：返回时分支与计数已是恢复后的状态。
        Assert.Equal(0, give.CallCount);
        Assert.Equal(1, heal.CallCount);
        Assert.Equal("call-2", heal.Calls[0].ToolCallId);
        Assert.Equal("call-2", heal.Calls[0].InputId);
        Assert.Equal(2, heal.Calls[0].Arguments!["amount"]!.GetValue<int>());
        Assert.Equal("村民", heal.Calls[0].Arguments!["target"]!.GetValue<string>());

        var branch = session.Facts.Index.Path;
        var toolResult = Assert.Single(branch.OfType<MessageEntry>().Select(e => e.Message).OfType<ToolResultMessage>());
        Assert.Equal("call-2", toolResult.ToolCallId);
        Assert.Equal("heal", toolResult.ToolName);
        Assert.False(toolResult.IsError);
        Assert.Equal("ok:heal", ToolAdapter.TextOf(toolResult.Content));

        var quarantine = Assert.Single(branch.OfType<CustomEntry>(), c => c.CustomType == "tool_quarantine");
        var quarantineData = DataOf(quarantine);
        Assert.Equal("call-1", quarantineData["inputId"]!.GetValue<string>());
        Assert.Equal("give", quarantineData["tool"]!.GetValue<string>());
        Assert.Equal("恢复时查回执返回 Unknown", quarantineData["reason"]!.GetValue<string>());

        Assert.Equal(1, session.Status.UnresolvedQuarantineCount);
        Assert.Equal(1, session.Status.PendingWriteCount);
        Assert.False(session.Status.IsIdle);
    }

    [Fact]
    public async Task Recovery_skips_call_that_already_has_quarantine()
    {
        var give = new CountingTool("give", SideEffectKind.Accumulative);
        var (registry, facts, state, _) = WriteProtectionFixtures.Create(new ITool[] { give });
        var args = new JsonObject { ["amount"] = 1 };
        await AppendAssistantToolCallsAsync(facts, Faux.ToolCall("give", args, "call-1"));
        await AppendPendingEntryAsync(facts, "call-1", "give", args);
        await AppendDispatchedEntryAsync(facts, "call-1");
        await facts.AppendAsync(new CustomEntry
        {
            CustomType = "tool_quarantine",
            Data = new JsonObject
            {
                ["inputId"] = "call-1",
                ["toolCallId"] = "call-1",
                ["tool"] = "give",
                ["args"] = args.DeepClone(),
                ["reason"] = "恢复时查回执返回 Unknown",
                ["quarantinedAtUtcTicks"] = 1L,
            },
        }, CancellationToken.None);

        var recovered = await Quarantine.RecoverAsync(facts, registry, state, CancellationToken.None);

        Assert.Equal(new QuarantineRecoveryResult(0, 0, 0), recovered);
        Assert.Equal(0, give.CallCount);
        Assert.Single(JournalEntries(facts, "tool_quarantine"));
        Assert.Equal(-1, IndexOfToolResult(facts.Index.Path, "call-1"));
        Assert.Equal(1, state.Status.UnresolvedQuarantineCount);
        Assert.Equal(1, state.Status.PendingWriteCount);
        Assert.False(state.Status.IsIdle);
    }

    [Fact]
    public async Task Recovery_pending_only_with_missing_tool_writes_error_result()
    {
        var (registry, facts, state, _) = WriteProtectionFixtures.Create(Array.Empty<ITool>());
        var args = new JsonObject { ["amount"] = 1 };
        await AppendAssistantToolCallsAsync(facts, Faux.ToolCall("gone", args, "call-1"));
        await AppendPendingEntryAsync(facts, "call-1", "gone", args);

        var recovered = await Quarantine.RecoverAsync(facts, registry, state, CancellationToken.None);

        Assert.Equal(new QuarantineRecoveryResult(1, 0, 0), recovered);
        Assert.Single(JournalEntries(facts, "tool_dispatched"));
        var toolResult = SingleToolResult(facts, "call-1");
        Assert.True(toolResult.IsError);
        Assert.Equal("gone", toolResult.ToolName);
        Assert.Equal("工具 gone 不存在，未执行", ToolAdapter.TextOf(toolResult.Content));
        Assert.Equal(0, state.Status.PendingWriteCount);
        Assert.True(state.Status.IsIdle);
    }

    [Fact]
    public async Task Recovery_continues_after_write_failure_and_reports_diagnostic_without_message_text()
    {
        var first = new CountingTool("first", SideEffectKind.Accumulative);
        var second = new CountingTool("second", SideEffectKind.Accumulative);
        var store = new ThrowOnToolResultStore("call-1");
        var (registry, facts, state, _) = WriteProtectionFixtures.Create(new ITool[] { first, second }, store: store);
        var args = new JsonObject { ["amount"] = 1 };
        await AppendAssistantToolCallsAsync(facts,
            Faux.ToolCall("first", args, "call-1"),
            Faux.ToolCall("second", args, "call-2"));
        await AppendPendingEntryAsync(facts, "call-1", "first", args);
        await AppendPendingEntryAsync(facts, "call-2", "second", args);

        var recovered = await Quarantine.RecoverAsync(facts, registry, state, CancellationToken.None);   // 不抛

        Assert.Equal(new QuarantineRecoveryResult(1, 0, 0), recovered);   // 只计已闭环的第二条
        Assert.Equal(1, first.CallCount);
        Assert.Equal(1, second.CallCount);
        Assert.Equal(-1, IndexOfToolResult(facts.Index.Path, "call-1"));
        var secondResult = SingleToolResult(facts, "call-2");
        Assert.False(secondResult.IsError);
        Assert.Equal("ok:second", ToolAdapter.TextOf(secondResult.Content));

        Assert.Single(facts.Diagnostics, d => d.Message == "恢复调用 call-1 失败：IOException");
        Assert.DoesNotContain(facts.Diagnostics, d => d.Message.Contains("测试注入"));   // 诊断不带正文
    }
}
