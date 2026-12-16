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
}
