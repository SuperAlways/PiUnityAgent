using System.Reflection;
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

// P5.9 Task 4：域 B 主线程工具（IMainThreadTool 编组）。
// T12 目录如实 / T13 顶层模型调用（线程 / WaitingMainThread / 预写先于派发 / InFlightWrite）/ T14 边界。
// 与 spec §4.4 / §7.2-9 / §7.4 的 T12–T14 一一对应。夹具全部 file 作用域，不污染其它测试文件。

/// <summary>测试用 <see cref="IMainThread"/>：<see cref="IsMainThread"/> 可配；每次 <c>InvokeAsync</c> 起一个专用新线程
/// 同步跑 action 并 <c>Join</c>，记录线程 id；action 的异常原样落到返回的 Task 上。</summary>
file sealed class RecordingMainThread : IMainThread
{
    private readonly bool _isMainThread;
    private readonly List<int> _threadIds = new List<int>();
    private int _invokeCount;
    private int _lastThreadId = -1;

    internal RecordingMainThread(bool isMainThread = false) => _isMainThread = isMainThread;

    public bool IsMainThread => _isMainThread;

    /// <summary><see cref="InvokeAsync(Func{Task}, CancellationToken)"/> / 泛型重载被调的总次数（含被取消而直接返回的那次）。</summary>
    internal int InvokeCount => Volatile.Read(ref _invokeCount);

    /// <summary>最近一次专用线程的 <see cref="Environment.CurrentManagedThreadId"/>；没起过线程 → -1。</summary>
    internal int LastThreadId => Volatile.Read(ref _lastThreadId);

    /// <summary>起过的所有专用线程 id（按起线程顺序）。</summary>
    internal IReadOnlyList<int> ThreadIds
    {
        get { lock (_threadIds) return _threadIds.ToArray(); }
    }

    public Task InvokeAsync(Func<Task> action, CancellationToken ct)
        => InvokeCore(async () =>
        {
            await action().ConfigureAwait(false);
            return true;
        }, ct);

    public Task<T> InvokeAsync<T>(Func<Task<T>> action, CancellationToken ct)
        => InvokeCore(action, ct);

    private Task<T> InvokeCore<T>(Func<Task<T>> action, CancellationToken ct)
    {
        if (action is null) throw new ArgumentNullException(nameof(action));
        Interlocked.Increment(ref _invokeCount);
        if (ct.IsCancellationRequested) return Task.FromCanceled<T>(ct);

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var threadId = Environment.CurrentManagedThreadId;
            Volatile.Write(ref _lastThreadId, threadId);
            lock (_threadIds) _threadIds.Add(threadId);
            try
            {
                var task = action();
                if (task is null)
                {
                    tcs.TrySetException(new InvalidOperationException("InvokeAsync action returned a null Task"));
                    return;
                }

                // 同步阻塞（action 返回的 Task 也在这里等完）：模拟 QueueMainThread.Drain 的文件语义之外、
                // 测试侧"主线程确实跑完了才回来"的确定性。
                tcs.TrySetResult(task.GetAwaiter().GetResult());
            }
            catch (OperationCanceledException oce)
            {
                tcs.TrySetCanceled(oce.CancellationToken);
            }
            catch (Exception ex)
            {
                // 单异常 + TrySetException：await 方拿到原异常（不是 AggregateException），类型与消息都保留。
                tcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "RecordingMainThread-dedicated",
        };

        thread.Start();
        thread.Join();
        return tcs.Task;
    }
}

/// <summary>域 B 探测工具：<see cref="ITool"/> + <see cref="IMainThreadTool"/>，记录执行 / 对账线程、执行瞬间的 Phase。</summary>
file sealed class MainThreadProbeTool : ITool, IMainThreadTool
{
    internal MainThreadProbeTool(string name, SideEffectKind sideEffect = SideEffectKind.Accumulative)
    {
        Name = name;
        SideEffect = sideEffect;
    }

    public string Name { get; }
    public string Description => string.Empty;
    public JsonObject Parameters { get; } = new JsonObject { ["type"] = "object" };
    public SideEffectKind SideEffect { get; }
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

    public JsonNode? PrepareArguments(JsonObject raw) => null;

    internal Func<ToolInvocation, IToolContext, CancellationToken, Task<AgentToolResult>>? OnExecute { get; set; }
    internal Func<ToolInvocation, IToolContext, CancellationToken, ValueTask<ToolReconcile>>? OnReconcile { get; set; }

    internal int ExecuteCalls { get; private set; }
    internal int ReconcileCalls { get; private set; }
    internal int? LastExecuteThreadId { get; private set; }
    internal int? LastReconcileThreadId { get; private set; }
    internal AgentPhase? LastExecutePhase { get; private set; }
    internal ToolInvocation? LastInvocation { get; private set; }

    public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
    {
        ExecuteCalls++;
        LastExecuteThreadId = Environment.CurrentManagedThreadId;
        LastExecutePhase = ctx.Status.Phase;
        LastInvocation = invocation;
        return OnExecute is null ? Task.FromResult(Ok("ok:" + Name)) : OnExecute(invocation, ctx, ct);
    }

    public ValueTask<ToolReconcile> ReconcileAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
    {
        ReconcileCalls++;
        LastReconcileThreadId = Environment.CurrentManagedThreadId;
        LastInvocation = invocation;
        return OnReconcile is null
            ? new ValueTask<ToolReconcile>(new ToolReconcile(ReconcileVerdict.Unknown, null))
            : OnReconcile(invocation, ctx, ct);
    }

    internal static AgentToolResult Ok(string text) => new AgentToolResult
    {
        Content = new ContentBlock[] { new TextContent { Text = text } },
    };
}

/// <summary>普通 <see cref="ITool"/>（不实现 <see cref="IMainThreadTool"/>）：目录应标 <c>RunsOnMainThread = false</c>。</summary>
file sealed class PlainProbeTool : ITool
{
    internal PlainProbeTool(string name, SideEffectKind sideEffect = SideEffectKind.Idempotent)
    {
        Name = name;
        SideEffect = sideEffect;
    }

    public string Name { get; }
    public string Description => string.Empty;
    public JsonObject Parameters { get; } = new JsonObject { ["type"] = "object" };
    public SideEffectKind SideEffect { get; }
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

    public JsonNode? PrepareArguments(JsonObject raw) => null;

    internal Func<ToolInvocation, IToolContext, CancellationToken, Task<AgentToolResult>>? OnExecute { get; set; }
    internal int ExecuteCalls { get; private set; }

    public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
    {
        ExecuteCalls++;
        return OnExecute is null ? Task.FromResult(MainThreadProbeTool.Ok("ok:" + Name)) : OnExecute(invocation, ctx, ct);
    }
}

/// <summary>本文件的装配 / 反射助手：走真实 <see cref="AgentSessionFactory.BuildAsync"/> 路径（工厂传 <c>host.MainThread</c>）。</summary>
file static class MainThreadFixtures
{
    internal const string SessionPath = "sessions/k.jsonl";

    internal static async Task<AgentSession> NewSessionAsync(
        FauxProvider faux, ITool[] tools, IFileStore files, IMainThread main)
    {
        var store = new JsonlSessionStore(files, SessionPath);
        var host = new TestHost(files: files, main: main);
        var options = new AgentSessionOptions("k", "你是药老", tools)
        {
            Model = new ModelOptions { Default = new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId) },
            Store = store,
        };
        return (AgentSession)await AgentSessionFactory.BuildAsync(
            "k", options, "w1", host, trace: null, CancellationToken.None, TestModelRuntime.ForFaux(faux, host)).ConfigureAwait(false);
    }

    internal static (ToolRegistry Registry, SessionState State, EventDispatcher Events, SessionFacts Facts) NewRegistry(
        ITool[] tools, IMainThread? mainThread = null)
    {
        const string key = "k";
        var facts = SessionFacts.Create(null, "w1", key, null);
        var events = new EventDispatcher(key);
        var state = new SessionState(key, events);
        var registry = new ToolRegistry(
            Array.Empty<ITool>(), tools, facts, state, events, Array.Empty<IToolGuard>(), key, mainThread);
        return (registry, state, events, facts);
    }

    /// <summary>取会话内部的 <see cref="ToolRegistry"/>（<c>AgentSession._tools</c> 是私有字段；读 <c>InFlightWrite</c> 用）。</summary>
    internal static ToolRegistry RegistryOf(AgentSession session)
        => (ToolRegistry)typeof(AgentSession)
            .GetField("_tools", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(session)!;

    internal static List<AgentSessionEvent> DrainAll(EventDispatcher dispatcher)
    {
        var drained = new List<AgentSessionEvent>();
        using var sub = dispatcher.Subscribe(drained.Add, null);
        while (dispatcher.Drain(64) > 0)
        {
        }

        return drained;
    }
}

public sealed class MainThreadToolTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static AgentPhase[] PhaseTos(IEnumerable<AgentSessionEvent> seen)
        => seen.Where(e => e.Kind == AgentSessionEventKind.PhaseChanged)
            .Select(e => Assert.IsType<PhaseChangedPayload>(e.Payload).To)
            .ToArray();

    private static bool IsWaitingPhase(AgentSessionEvent e)
        => e.Kind == AgentSessionEventKind.PhaseChanged
           && e.Payload is PhaseChangedPayload p
           && (p.From == AgentPhase.WaitingMainThread || p.To == AgentPhase.WaitingMainThread);

    // ═══════════════════════════════════════════════════════════════════
    // T12：目录如实 —— IMainThreadTool → RunsOnMainThread = true；普通 ITool → false
    // ═══════════════════════════════════════════════════════════════════

    [Fact]
    public async Task Catalog_marks_IMainThreadTool_as_RunsOnMainThread()
    {
        var main = new RecordingMainThread();
        var faux = new FauxProvider();
        var session = await MainThreadFixtures.NewSessionAsync(
            faux,
            new ITool[] { new MainThreadProbeTool("main_tool"), new PlainProbeTool("plain_tool") },
            new MemoryFileStore(),
            main);
        try
        {
            var catalog = await session.GetToolCatalogAsync(CancellationToken.None);
            Assert.Equal(2, catalog.Count);
            Assert.True(catalog.Single(t => t.Name == "main_tool").RunsOnMainThread);
            Assert.False(catalog.Single(t => t.Name == "plain_tool").RunsOnMainThread);

            // 直接构造的注册表同样如实（标记只看类型，不依赖是否注入 IMainThread）。
            var (registry, _, _, _) = MainThreadFixtures.NewRegistry(
                new ITool[] { new MainThreadProbeTool("main_tool"), new PlainProbeTool("plain_tool") });
            var direct = await registry.GetCatalogAsync(CancellationToken.None);
            Assert.True(direct.Single(t => t.Name == "main_tool").RunsOnMainThread);
            Assert.False(direct.Single(t => t.Name == "plain_tool").RunsOnMainThread);

            // ITool 仍 8 成员（Task 1 的 HostSeamShapeTests / F1 已钉，这里再确认一次标记接口没动它）。
            Assert.Equal(8, ContractShapeTests.MemberCount(typeof(ITool)));
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    // ═══════════════════════════════════════════════════════════════════
    // T13：顶层模型调用 —— 主线程执行 + WaitingMainThread 成对 + 预写先于派发 + InFlightWrite 全程有效
    // ═══════════════════════════════════════════════════════════════════

    [Fact]
    public async Task Top_level_model_call_marshals_tool_to_main_thread_with_waiting_phase_and_prewrite_first()
    {
        var main = new RecordingMainThread();
        var memory = new MemoryFileStore();
        var faux = new FauxProvider();
        var testThreadId = Environment.CurrentManagedThreadId;
        faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(
                Faux.ToolCall("main_tool", new JsonObject { ["n"] = 1 }, "call-main"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });

        ToolRegistry? registry = null;
        var toolThreadId = -1;
        var phaseAtTool = AgentPhase.Idle;
        ToolInvocation? inFlightAtTool = null;
        string? storeTextAtTool = null;
        var probe = new MainThreadProbeTool("main_tool")
        {
            OnExecute = (_, ctx, _) =>
            {
                toolThreadId = Environment.CurrentManagedThreadId;
                phaseAtTool = ctx.Status.Phase;
                inFlightAtTool = registry!.InFlightWrite;
                storeTextAtTool = memory
                    .ReadAllTextAsync(MainThreadFixtures.SessionPath, CancellationToken.None)
                    .GetAwaiter().GetResult();
                return Task.FromResult(MainThreadProbeTool.Ok("main-done"));
            },
        };
        var plain = new PlainProbeTool("plain_tool");

        var session = await MainThreadFixtures.NewSessionAsync(faux, new ITool[] { probe, plain }, memory, main);
        try
        {
            registry = MainThreadFixtures.RegistryOf(session);

            var seen = new List<AgentSessionEvent>();
            using var sub = session.Subscribe(seen.Add, null);

            var result = await session.RunAsync(new UserTrigger("hi"), CancellationToken.None).WaitAsync(Timeout);
            while (session.Dispatcher.Drain(64) > 0)
            {
            }

            Assert.Equal(RunStatus.Completed, result.Status);
            Assert.Equal(1, probe.ExecuteCalls);
            Assert.Equal("call-main", probe.LastInvocation!.ToolCallId);

            // ① 执行线程 = 注入的 IMainThread 专用线程（不是测试 / 线程池线程）；且确实编组过一次。
            Assert.Equal(1, main.InvokeCount);
            Assert.Equal(main.LastThreadId, toolThreadId);
            Assert.NotEqual(testThreadId, toolThreadId);

            // ② 主线程等待期间 Phase = WaitingMainThread；InFlightWrite 仍指向本次调用。
            Assert.Equal(AgentPhase.WaitingMainThread, phaseAtTool);
            Assert.NotNull(inFlightAtTool);
            Assert.Equal(probe.LastInvocation!.ToolCallId, inFlightAtTool!.ToolCallId);
            Assert.Equal("main_tool", inFlightAtTool.Name);

            // ③ 预写（tool_pending → tool_dispatched）在派发之前已落盘：工具执行瞬间读 store 已含两条。
            Assert.NotNull(storeTextAtTool);
            Assert.Contains("tool_pending", storeTextAtTool);
            Assert.Contains("tool_dispatched", storeTextAtTool);
            Assert.True(
                storeTextAtTool!.IndexOf("tool_pending", StringComparison.Ordinal)
                < storeTextAtTool.IndexOf("tool_dispatched", StringComparison.Ordinal));

            // ④ 目录：标记工具如实标 RunsOnMainThread。
            var catalog = await session.GetToolCatalogAsync(CancellationToken.None);
            Assert.True(catalog.Single(t => t.Name == "main_tool").RunsOnMainThread);
            Assert.False(catalog.Single(t => t.Name == "plain_tool").RunsOnMainThread);

            // ⑤ PhaseChanged 成对：ToolRunning → WaitingMainThread → ToolRunning → Thinking（WaitingMainThread 只出现一次）。
            var tos = PhaseTos(seen);
            Assert.Equal(1, tos.Count(p => p == AgentPhase.WaitingMainThread));
            var waitingIndex = Array.IndexOf(tos, AgentPhase.WaitingMainThread);
            Assert.True(waitingIndex > 0 && tos[waitingIndex - 1] == AgentPhase.ToolRunning);
            Assert.True(waitingIndex + 2 < tos.Length);
            Assert.Equal(AgentPhase.ToolRunning, tos[waitingIndex + 1]);
            Assert.Equal(AgentPhase.Thinking, tos[waitingIndex + 2]);
            Assert.Contains(seen, e => e.Kind == AgentSessionEventKind.PhaseChanged
                && e.Payload is PhaseChangedPayload { From: AgentPhase.ToolRunning, To: AgentPhase.WaitingMainThread });
            Assert.Contains(seen, e => e.Kind == AgentSessionEventKind.PhaseChanged
                && e.Payload is PhaseChangedPayload { From: AgentPhase.WaitingMainThread, To: AgentPhase.ToolRunning });

            // ⑥ run 后回到空闲；InFlightWrite 清空；消息顺序仍是 assistant(toolCalls) 紧跟 toolResult。
            Assert.True(session.Status.IsIdle);
            Assert.Equal(AgentPhase.Idle, session.Status.Phase);
            Assert.Null(registry.InFlightWrite);

            var messages = session.Messages;
            var assistantIndex = -1;
            for (var i = 0; i < messages.Count; i++)
            {
                if (messages[i] is AssistantMessage assistant
                    && assistant.Content.OfType<ToolCall>().Any(tc => tc.Id == "call-main"))
                {
                    assistantIndex = i;
                    break;
                }
            }

            Assert.True(assistantIndex >= 0);
            Assert.True(assistantIndex + 1 < messages.Count);
            var toolResult = Assert.IsType<ToolResultMessage>(messages[assistantIndex + 1]);
            Assert.Equal("call-main", toolResult.ToolCallId);
            Assert.Equal("main_tool", toolResult.ToolName);
            Assert.False(toolResult.IsError);
            Assert.Equal("main-done", ToolAdapter.TextOf(toolResult.Content));
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    // ═══════════════════════════════════════════════════════════════════
    // T14：边界（5 个子断言）
    //   (a) 已在主线程 → 内联、无 WaitingMainThread 事件
    //   (b) RunToolAsync / 嵌套 ExecuteToolAsync → 经 IMainThread、不预写、不翻 Phase
    //   (c) 直接构造 ToolRegistry：恢复执行 / 对账经主线程；无 mainThread 时内联
    //   (d) 主线程异常 → tool_execution_failed（IsError）/ 恢复路径 IsError 文本，run 不炸
    //   (e) 预取消 ct → 不悬留 WaitingMainThread、最终 Idle；ct 原样透传 IMainThread
    // ═══════════════════════════════════════════════════════════════════

    [Fact]
    public async Task Main_thread_tool_edges_inline_programmatic_nested_recovery_and_null_main_thread()
    {
        await Inline_when_IsMainThread_is_true_has_no_waiting_phase_event();
        await RunToolAsync_and_nested_calls_marshal_without_prewrite_or_waiting_phase();
        await Recovered_execute_and_reconcile_marshal_and_fall_back_inline();
        await Main_thread_exception_becomes_tool_execution_failed_and_recovered_error_text();
        await Pre_cancelled_ct_is_not_left_in_waiting_main_thread();
    }

    private static async Task Inline_when_IsMainThread_is_true_has_no_waiting_phase_event()
    {
        // (a) IsMainThread == true：DispatchAsync 直接执行 action，不走 InvokeAsync，不翻 WaitingMainThread。
        var main = new RecordingMainThread(isMainThread: true);
        var memory = new MemoryFileStore();
        var faux = new FauxProvider();
        faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(
                Faux.ToolCall("main_tool", new JsonObject(), "call-inline"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });
        var probe = new MainThreadProbeTool("main_tool");
        var session = await MainThreadFixtures.NewSessionAsync(faux, new ITool[] { probe }, memory, main);
        try
        {
            var seen = new List<AgentSessionEvent>();
            using var sub = session.Subscribe(seen.Add, null);

            var result = await session.RunAsync(new UserTrigger("hi"), CancellationToken.None).WaitAsync(Timeout);
            while (session.Dispatcher.Drain(64) > 0)
            {
            }

            Assert.Equal(RunStatus.Completed, result.Status);
            Assert.Equal(1, probe.ExecuteCalls);
            Assert.Equal(0, main.InvokeCount);                 // 内联执行：没有编组调用
            Assert.Equal(-1, main.LastThreadId);
            Assert.Equal(AgentPhase.ToolRunning, probe.LastExecutePhase);
            Assert.DoesNotContain(seen, IsWaitingPhase);
            Assert.Equal(AgentPhase.Idle, session.Status.Phase);
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    private static async Task RunToolAsync_and_nested_calls_marshal_without_prewrite_or_waiting_phase()
    {
        // (b) 程序化 RunToolAsync 与嵌套 ExecuteToolAsync：都经 IMainThread 专用线程；
        //     不预写（即使工具是 Accumulative）、不翻 Phase（无 WaitingMainThread 事件）。
        var main = new RecordingMainThread();
        var memory = new MemoryFileStore();
        var faux = new FauxProvider();
        var currentThread = Environment.CurrentManagedThreadId;
        var mainTool = new MainThreadProbeTool("main_tool");
        var child = new MainThreadProbeTool("main_child");
        var wrapper = new PlainProbeTool("wrapper")
        {
            OnExecute = async (_, ctx, ct) =>
            {
                var outcome = await ctx.ExecuteToolAsync("main_child", new JsonObject { ["x"] = 1 }, ct).ConfigureAwait(false);
                Assert.False(outcome.IsError);
                Assert.Equal("ok:main_child", ToolAdapter.TextOf(outcome.Result.Content));
                return MainThreadProbeTool.Ok("wrapped");
            },
        };
        var session = await MainThreadFixtures.NewSessionAsync(faux, new ITool[] { mainTool, child, wrapper }, memory, main);
        try
        {
            var seen = new List<AgentSessionEvent>();
            using var sub = session.Subscribe(seen.Add, null);

            // ① RunToolAsync 直接调域 B 工具。
            var direct = await session.RunToolAsync("main_tool", new JsonObject(), CancellationToken.None).WaitAsync(Timeout);
            Assert.False(direct.IsError);
            Assert.Equal(1, mainTool.ExecuteCalls);
            Assert.NotEqual(currentThread, mainTool.LastExecuteThreadId!.Value);
            Assert.Equal(main.LastThreadId, mainTool.LastExecuteThreadId!.Value);
            Assert.Equal(AgentPhase.Idle, mainTool.LastExecutePhase);   // RunToolAsync 不碰 Phase
            Assert.Equal(1, main.InvokeCount);

            // ② wrapper（普通 ITool）内嵌调用域 B 子工具 → 子工具也走专用线程。
            var wrapped = await session.RunToolAsync("wrapper", new JsonObject(), CancellationToken.None).WaitAsync(Timeout);
            Assert.False(wrapped.IsError);
            Assert.Equal("wrapped", ToolAdapter.TextOf(wrapped.Content));
            Assert.Equal(1, child.ExecuteCalls);
            Assert.NotEqual(currentThread, child.LastExecuteThreadId!.Value);
            Assert.Contains(child.LastExecuteThreadId!.Value, main.ThreadIds);
            Assert.Equal(2, main.InvokeCount);
            Assert.Equal(2, main.ThreadIds.Count);
            Assert.Equal(AgentPhase.Idle, child.LastExecutePhase);

            // ③ 无 WaitingMainThread 事件、Phase 全程 Idle。
            while (session.Dispatcher.Drain(64) > 0)
            {
            }

            Assert.DoesNotContain(seen, IsWaitingPhase);
            Assert.Equal(AgentPhase.Idle, session.Status.Phase);

            // ④ 不预写：分支（CustomEntry）与存档文件里都没有 tool_pending / tool_dispatched。
            var journaled = session.Facts.Index.Path.OfType<CustomEntry>()
                .Where(c => c.CustomType == "tool_pending" || c.CustomType == "tool_dispatched")
                .ToArray();
            Assert.Empty(journaled);

            var persisted = await memory.ReadAllTextAsync(MainThreadFixtures.SessionPath, CancellationToken.None);
            Assert.True(persisted is null || !persisted.Contains("tool_pending"));
            Assert.True(persisted is null || !persisted.Contains("tool_dispatched"));
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    private static async Task Recovered_execute_and_reconcile_marshal_and_fall_back_inline()
    {
        // (c) 直接构造 ToolRegistry：传 RecordingMainThread → ExecuteRecoveredAsync / ReconcileRecoveredAsync 编组；
        //     不传（7 参）→ 在调用线程内联；显式 null 同样内联。
        var currentThread = Environment.CurrentManagedThreadId;
        var invocation = new ToolInvocation("call-rec", "call-rec", "main_tool", new JsonObject { ["k"] = 1 });

        var recordingMain = new RecordingMainThread();
        var tool = new MainThreadProbeTool("main_tool");
        var (registry, _, _, _) = MainThreadFixtures.NewRegistry(new ITool[] { tool }, recordingMain);

        var exec = await registry.ExecuteRecoveredAsync("main_tool", invocation, CancellationToken.None).WaitAsync(Timeout);
        Assert.False(exec.IsError);
        Assert.Equal("ok:main_tool", ToolAdapter.TextOf(exec.Content));
        Assert.Equal(1, tool.ExecuteCalls);
        Assert.Equal(1, recordingMain.InvokeCount);
        Assert.NotEqual(currentThread, tool.LastExecuteThreadId!.Value);
        Assert.Equal(recordingMain.LastThreadId, tool.LastExecuteThreadId!.Value);

        var reconcile = await registry.ReconcileRecoveredAsync("main_tool", invocation, CancellationToken.None)
            .AsTask().WaitAsync(Timeout);
        Assert.Equal(ReconcileVerdict.Unknown, reconcile.Verdict);
        Assert.Equal(1, tool.ReconcileCalls);
        Assert.Equal(2, recordingMain.InvokeCount);
        Assert.NotEqual(currentThread, tool.LastReconcileThreadId!.Value);
        Assert.Equal(recordingMain.LastThreadId, tool.LastReconcileThreadId!.Value);

        // 7 参构造（不传 mainThread）：直接在调用线程执行成功。
        var inlineTool = new MainThreadProbeTool("main_tool");
        var facts = SessionFacts.Create(null, "w1", "k", null);
        var inlineEvents = new EventDispatcher("k");
        var inlineState = new SessionState("k", inlineEvents);
        var inlineRegistry = new ToolRegistry(
            Array.Empty<ITool>(), new ITool[] { inlineTool }, facts, inlineState, inlineEvents,
            Array.Empty<IToolGuard>(), "k");

        var inlineExec = await inlineRegistry.ExecuteRecoveredAsync("main_tool", invocation, CancellationToken.None);
        Assert.False(inlineExec.IsError);
        Assert.Equal(1, inlineTool.ExecuteCalls);
        Assert.Equal(currentThread, inlineTool.LastExecuteThreadId!.Value);

        var inlineReconcile = await inlineRegistry.ReconcileRecoveredAsync("main_tool", invocation, CancellationToken.None);
        Assert.Equal(ReconcileVerdict.Unknown, inlineReconcile.Verdict);
        Assert.Equal(1, inlineTool.ReconcileCalls);
        Assert.Equal(currentThread, inlineTool.LastReconcileThreadId!.Value);

        // 显式 mainThread: null 与不传等价。
        var nullTool = new MainThreadProbeTool("main_tool");
        var (nullRegistry, _, _, _) = MainThreadFixtures.NewRegistry(new ITool[] { nullTool }, mainThread: null);
        var nullExec = await nullRegistry.ExecuteRecoveredAsync("main_tool", invocation, CancellationToken.None);
        Assert.False(nullExec.IsError);
        Assert.Equal(currentThread, nullTool.LastExecuteThreadId!.Value);
        var nullReconcile = await nullRegistry.ReconcileRecoveredAsync("main_tool", invocation, CancellationToken.None);
        Assert.Equal(ReconcileVerdict.Unknown, nullReconcile.Verdict);
        Assert.Equal(currentThread, nullTool.LastReconcileThreadId!.Value);
    }

    private static async Task Main_thread_exception_becomes_tool_execution_failed_and_recovered_error_text()
    {
        // (d) 主线程上的工具执行抛 InvalidOperationException("main boom")：
        //     run 不炸（toolResult IsError + Details.code），恢复路径返回 IsError 文本。
        var main = new RecordingMainThread();
        var memory = new MemoryFileStore();
        var faux = new FauxProvider();
        var testThreadId = Environment.CurrentManagedThreadId;
        faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(
                Faux.ToolCall("main_tool", new JsonObject(), "call-boom"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("recovered")),
        });
        var probe = new MainThreadProbeTool("main_tool")
        {
            OnExecute = (_, _, _) => throw new InvalidOperationException("main boom"),
        };
        var session = await MainThreadFixtures.NewSessionAsync(faux, new ITool[] { probe }, memory, main);
        try
        {
            var result = await session.RunAsync(new UserTrigger("hi"), CancellationToken.None).WaitAsync(Timeout);
            Assert.Equal(RunStatus.Completed, result.Status);
            Assert.Equal("recovered", result.FinalText);
            Assert.Equal(1, probe.ExecuteCalls);
            Assert.Equal(main.LastThreadId, probe.LastExecuteThreadId!.Value);
            Assert.NotEqual(testThreadId, probe.LastExecuteThreadId!.Value);

            var toolResult = session.Messages.OfType<ToolResultMessage>().Single(m => m.ToolCallId == "call-boom");
            Assert.True(toolResult.IsError);
            Assert.Contains("main boom", ToolAdapter.TextOf(toolResult.Content));
            var details = Assert.IsType<JsonObject>(toolResult.Details);
            Assert.Equal("tool_execution_failed", details["code"]!.GetValue<string>());

            Assert.Equal(AgentPhase.Idle, session.Status.Phase);
            Assert.True(session.Status.IsIdle);
        }
        finally
        {
            await session.DisposeAsync();
        }

        // 直接 ExecuteRecoveredAsync：异常归一为 IsError 文本（含原消息），仍经主线程执行。
        var recoveredMain = new RecordingMainThread();
        var boomTool = new MainThreadProbeTool("main_tool")
        {
            OnExecute = (_, _, _) => throw new InvalidOperationException("main boom"),
        };
        var (registry, _, _, _) = MainThreadFixtures.NewRegistry(new ITool[] { boomTool }, recoveredMain);
        var invocation = new ToolInvocation("call-boom2", "call-boom2", "main_tool", new JsonObject());
        var recovered = await registry.ExecuteRecoveredAsync("main_tool", invocation, CancellationToken.None).WaitAsync(Timeout);

        Assert.True(recovered.IsError);
        Assert.Contains("main boom", ToolAdapter.TextOf(recovered.Content));
        Assert.Equal(1, boomTool.ExecuteCalls);
        Assert.Equal(1, recoveredMain.InvokeCount);
        Assert.Equal(recoveredMain.LastThreadId, boomTool.LastExecuteThreadId!.Value);
    }

    private static async Task Pre_cancelled_ct_is_not_left_in_waiting_main_thread()
    {
        // (e) 预取消的 ct：run 不进入主线程等待、最终 Phase Idle；DispatchAsync 也把 ct 原样交给 IMainThread，
        //     取消后 finally 把 Phase 还原（不悬留 WaitingMainThread）。
        var main = new RecordingMainThread();
        var memory = new MemoryFileStore();
        var faux = new FauxProvider();
        faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(
                Faux.ToolCall("main_tool", new JsonObject(), "call-cancel"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });
        var probe = new MainThreadProbeTool("main_tool");
        var session = await MainThreadFixtures.NewSessionAsync(faux, new ITool[] { probe }, memory, main);
        try
        {
            var seen = new List<AgentSessionEvent>();
            using var sub = session.Subscribe(seen.Add, null);
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => session.RunAsync(new UserTrigger("hi"), cts.Token).WaitAsync(Timeout));
            while (session.Dispatcher.Drain(64) > 0)
            {
            }

            Assert.Equal(0, probe.ExecuteCalls);
            Assert.Equal(0, main.InvokeCount);
            Assert.Equal(AgentPhase.Idle, session.Status.Phase);
            Assert.True(session.Status.IsIdle);
            Assert.DoesNotContain(seen, IsWaitingPhase);
        }
        finally
        {
            await session.DisposeAsync();
        }

        // 直接走适配器 + 预取消 ct（state 已在 ToolRunning）：DispatchAsync 翻 WaitingMainThread 后由 finally 还原；
        // IMainThread 收到的 ct 已取消 → 不执行工具、不悬留 WaitingMainThread。
        var cancelMain = new RecordingMainThread();
        var cancelTool = new MainThreadProbeTool("main_tool");
        var (registry, state, events, _) = MainThreadFixtures.NewRegistry(new ITool[] { cancelTool }, cancelMain);
        state.SetPhase(AgentPhase.ToolRunning);
        _ = MainThreadFixtures.DrainAll(events);             // 丢弃测试前置（Idle → ToolRunning）的那条
        var adapter = registry.AllAgentTools.Single(t => t.Name == "main_tool");
        using var cts2 = new CancellationTokenSource();
        cts2.Cancel();

        var adapterResult = await adapter.Execute("call-cancel-direct", new JsonObject(), cts2.Token, null).WaitAsync(Timeout);

        Assert.True(adapterResult.IsError);
        var adapterDetails = Assert.IsType<JsonObject>(adapterResult.Details);
        Assert.Equal("tool_execution_failed", adapterDetails["code"]!.GetValue<string>());
        Assert.Equal(0, cancelTool.ExecuteCalls);            // ct 已取消：action 不执行
        Assert.Equal(1, cancelMain.InvokeCount);             // 但确实把 ct 交给了注入的 IMainThread
        Assert.Equal(AgentPhase.ToolRunning, state.Status.Phase);   // finally 还原，不悬留 WaitingMainThread
        Assert.Null(registry.InFlightWrite);

        var phases = MainThreadFixtures.DrainAll(events)
            .Where(e => e.Kind == AgentSessionEventKind.PhaseChanged)
            .Select(e => Assert.IsType<PhaseChangedPayload>(e.Payload))
            .ToArray();
        Assert.Equal(
            new[] { AgentPhase.WaitingMainThread, AgentPhase.ToolRunning },
            phases.Select(p => p.To).ToArray());
        Assert.Equal(AgentPhase.ToolRunning, phases[0].From);
        Assert.Equal(AgentPhase.WaitingMainThread, phases[1].From);
    }
}
