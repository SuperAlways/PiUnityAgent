using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;
using QueueMode = PiUnityAgent.Core.Agent.QueueMode;

namespace PiUnityAgent.Runtime.Tests;

// SessionHost（P5.1 Task 6）：本阶段唯一有并发语义的类。十一条断言对应 spec 的 G1-G5：
// T1/T2/T13 建与取（同 key 同对象、null options 归一化）、T3 并发只装配一次、T4/T5 换档与全关的差别、
// T7 销毁后拒收、T12 两版（顺序版 + 反射注入的 in-flight 版）、DeleteAsync 的三条（返回值 / 五步 trace / 失败时留住条目）。
// 会话本身是空壳（P5.1），所以能断的只有容器：谁在里面、同一个 key 拿到的是不是同一个对象、换档后 WorldId 与 _live。
//
// 唯一的反射在 T12 真并发版：换档在 P5.1 没有真 await 点（空壳 DisposeAsync 返回已完成的 ValueTask），
// 顺序调用永远造不出"换档进行中"的窗口——只能把 _live 里那个 Lazy 换成一个不会自己完成的 TCS，让换档真的停在五步的 ④。
// 反射只在测试侧：生产代码没有为测试开任何钩子（也不该开）。
public sealed class SessionHostTests
{
    private static SessionHost NewHost(AssemblyTrace? trace = null, string world = "w1")
        => trace is null
            ? new SessionHost(new TestHost(), new PiSettings(), world)
            : new SessionHost(new TestHost(), new PiSettings(), world, trace);

    [Fact]
    public async Task GetOrCreate_returns_a_session()     // T1
    {
        await using var h = NewHost();
        Assert.NotNull(await h.GetOrCreateSessionAsync("k", null, default));
    }

    [Fact]
    public async Task Same_key_returns_the_same_object()   // T2
    {
        await using var h = NewHost();
        var a = await h.GetOrCreateSessionAsync("k", null, default);
        var b = await h.GetOrCreateSessionAsync("k", null, default);
        Assert.Same(a, b);
    }

    // T3：16 个并发调用只装配一次。用 trace 的 "store" 步计数，比数对象更硬
    // （数对象在"造了两个、返回一个"的 bug 下也会通过）。
    [Fact]
    public async Task Concurrent_callers_assemble_exactly_once()   // T3
    {
        var trace = new AssemblyTrace();
        await using var h = NewHost(trace);
        var tasks = Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() => h.GetOrCreateSessionAsync("k", null, default)))
            .ToArray();
        var all = await Task.WhenAll(tasks);
        Assert.Single(all.Distinct());
        // Assert.Single(集合, 谓词) 而不是 Assert.Single(集合.Where(...))：后者是 xUnit2031 警告，
        // 而本仓要求 build 0 警告。语义完全相同（"恰好一条 store"）。
        Assert.Single(trace.Steps, s => s == "store");
    }

    [Fact]
    public async Task SetWorld_changes_world_and_clears_live()      // T4
    {
        await using var h = NewHost();
        await h.GetOrCreateSessionAsync("k", null, default);
        Assert.Equal(1, h.LiveCount);
        await h.SetWorldAsync("w2", default);
        Assert.Equal("w2", h.WorldId);
        Assert.Equal(0, h.LiveCount);
    }

    [Fact]
    public async Task CloseAll_clears_live_but_keeps_world()        // T5
    {
        await using var h = NewHost();
        await h.GetOrCreateSessionAsync("k", null, default);
        await h.CloseAllAsync(default);
        Assert.Equal(0, h.LiveCount);
        Assert.Equal("w1", h.WorldId);
    }

    [Fact]
    public async Task GetOrCreate_after_dispose_throws()            // T7
    {
        var h = NewHost();
        await h.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => h.GetOrCreateSessionAsync("k", null, default));
    }

    // T12（顺序版）：换档**结束之后**才来的 GetOrCreate 拿到新档对象。
    // 注意这条没有并发区分力：P5.1 的 SetWorldAsync 一口气同步跑完，`during` 本来就晚于换档结束，
    // 它的绿来自"`_live` 被清空"。真正钉住"排队"的是紧随其后的那条。
    [Fact]
    public async Task GetOrCreate_during_switch_waits_and_lands_in_the_new_world()   // T12（顺序版）
    {
        await using var h = NewHost();
        var old = await h.GetOrCreateSessionAsync("k", null, default);

        var switching = h.SetWorldAsync("w2", default);
        var during = h.GetOrCreateSessionAsync("k", null, default);
        await Task.WhenAll(switching, during);

        Assert.NotSame(old, await during);
        Assert.Equal("w2", h.WorldId);
    }

    // T12（真并发版）：换档**进行中**来的 GetOrCreate 必须等门，且拿到的是新档的对象（ledger Ruling 1）。
    // 顺序调用造不出 in-flight 窗口（空壳 DisposeAsync 同步完成），所以把 _live["k"] 换成一个不会自己完成的 Lazy：
    // 换档会在第 ④ 步 await 它，于是真的停在五步中间。放手（hold.SetResult）之前，GetOrCreate 只能等在门外。
    // 变异实测：干净实现绿；GetOrCreate 不持门 → 红；恢复 Ruling 1 禁止的门外快路径 → 红（两条都红在 NotSame）。
    [Fact]
    public async Task GetOrCreate_during_switch_waits_at_the_gate()   // T12（真并发版）
    {
        await using var h = NewHost();
        var old = await h.GetOrCreateSessionAsync("k", null, default);

        // RunContinuationsAsynchronously：SetResult 之后两条续跑都回线程池，不在 SetResult 的调用栈上内联。
        var hold = new TaskCompletionSource<IAgentSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var field = typeof(SessionHost).GetField("_live", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var live = (ConcurrentDictionary<string, Lazy<Task<IAgentSession>>>)field.GetValue(h)!;
        live["k"] = new Lazy<Task<IAgentSession>>(() => hold.Task);

        var switching = h.SetWorldAsync("w2", default);
        Assert.False(switching.IsCompleted);        // 换档真的停在 ④，没跑完

        var during = h.GetOrCreateSessionAsync("k", null, default);
        Assert.False(during.IsCompleted);           // 有门就必须排队（这行只是文档：注入的 Lazy 未完成，无门时它也不完成）

        hold.SetResult(old);                        // 放行 ④
        await Task.WhenAll(switching, during);

        Assert.NotSame(old, await during);          // 真正有区分力的一行：旧档对象没有被交出去
        Assert.Equal(1, h.LiveCount);               // 注入的那条已被 ⑤ 清掉，留下的是新档那一条
        Assert.Equal("w2", h.WorldId);
    }

    // T13：null options = 最小配置（spec §4.6）。
    [Fact]
    public async Task Null_options_make_a_minimal_session()          // T13
    {
        await using var h = NewHost();
        var s = Assert.IsType<AgentSession>(await h.GetOrCreateSessionAsync("k", null, default));
        Assert.Equal("k", s.Options.SessionKey);
        Assert.Equal("", s.Options.SystemPrompt);
        Assert.Empty(s.Options.Tools);
    }

    // §4.1：没有条目直接 false（连 trace 都不记）；有条目 → 先关闭（五步的 ①②③）→ 最后才从 _live 移出。
    // trace 那三条与 SetWorldAsync 共用同一套名字，顺序即契约。
    [Fact]
    public async Task Delete_returns_false_when_nothing_was_live()  // §4.1
    {
        var trace = new AssemblyTrace();
        await using var h = NewHost(trace);

        Assert.False(await h.DeleteAsync("nope", default));
        Assert.Empty(trace.Steps);                                  // 没条目 = 一步都不记

        await h.GetOrCreateSessionAsync("k", null, default);         // 装配 9 步：store..agent（P5.3 起多了 events）
        var beforeDelete = trace.Steps.Count;
        Assert.Equal(9, beforeDelete);

        Assert.True(await h.DeleteAsync("k", default));
        Assert.Equal(0, h.LiveCount);
        Assert.Equal(
            new[] { "close:mark", "close:abort", "close:flush" },
            trace.Steps.Skip(beforeDelete).ToArray());               // 恰好三条，顺序对
        Assert.Equal(beforeDelete + 3, trace.Steps.Count);
    }

    // §4.1 的失败语义（`18` L305）：**先关后删**——关闭没走完就抛，条目必须留在 `_live` 里（可重试）。
    // 反过来（先 TryRemove 再关）在这一条上会是 0 条，所以这条是"顺序"的唯一可观测证据。
    // 用"建不起来的条目"模拟失败：本阶段造不出一个 DisposeAsync 会抛的 IAgentSession（55 个成员，P5.2 才有）。
    [Fact]
    public async Task Delete_keeps_the_entry_when_close_fails()
    {
        var h = NewHost();
        await h.GetOrCreateSessionAsync("k", null, default);

        var field = typeof(SessionHost).GetField("_live", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var live = (ConcurrentDictionary<string, Lazy<Task<IAgentSession>>>)field.GetValue(h)!;
        live["k"] = new Lazy<Task<IAgentSession>>(() => throw new InvalidOperationException("装配失败"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => h.DeleteAsync("k", default));
        Assert.Equal(1, h.LiveCount);                               // 条目还在：删除失败不摘条

        live.TryRemove("k", out _);                                 // 清掉毒条目，让 await using 能干净收尾
        await h.DisposeAsync();
    }

    // 装配失败不能毒化 key：Lazy 会把工厂抛的异常**永久缓存**，条目留在 _live 里就等于这个 key 永远死了
    // （后来者不管传什么 options 都拿到第一次那个异常；Delete / CloseAll / Dispose 全跟着抛）。
    // 用 store 读盘失败造第一次失败（装配期的真实失败点：步骤 ② 的 ReadAllAsync），第二次用 null options 必须成功。
    [Fact]
    public async Task Failed_assembly_does_not_poison_the_key()
    {
        await using var h = NewHost();

        var bad = new AgentSessionOptions("k", string.Empty, Array.Empty<ITool>())
        {
            Store = new ThrowingReadStore(),   // 装配真实失败点：store 读盘抛 IOException
        };
        var ex = await Assert.ThrowsAsync<IOException>(() => h.GetOrCreateSessionAsync("k", bad, default));
        Assert.Equal("测试注入的读盘失败", ex.Message);
        Assert.Equal(0, h.LiveCount);           // 失败即摘条：不摘，这个 key 就永久死了

        // 同一个 key、换成合法 options：重新装配，拿到非 null。
        Assert.NotNull(await h.GetOrCreateSessionAsync("k", null, default));
        Assert.Equal(1, h.LiveCount);
    }

    [Fact]
    public async Task Non_empty_Extensions_assembles_and_registers_handlers()
    {
        await using var h = NewHost();
        var ext = new RecordingExtension((host, _) =>
        {
            host.On(AgentSessionEventKind.ToolEnded, _ => { });
            return Task.CompletedTask;
        });
        var options = new AgentSessionOptions("k", string.Empty, Array.Empty<ITool>())
        {
            Extensions = new IExtension[] { ext },
        };

        var session = await h.GetOrCreateSessionAsync("k", options, default);

        Assert.NotNull(session);
        Assert.Equal(1, h.LiveCount);
        Assert.True(session.HasExtensionHandlers(AgentSessionEventKind.ToolEnded));
    }

    // —— P5.4 Task 9：AgentSession 的 13 个成员 + BeginClosing + IModelPort 注入 ——

    // 模型运行时（P5.5 起的生产实现）经 internal 5 参 ctor 注入（生产 3 参 ctor 自建 new ModelRuntime(host)，
    // 见 Production_ctor_has_no_model_port_and_run_fails_closed）。
    // 每个用例都经 GetOrCreateSessionAsync 走完整装配链：装配 → AgentSession 转发 → AgentLoop。
    private static SessionHost NewModelHost(FauxModelPort port, IFileStore? files = null, string world = "w1")
    {
        var host = new TestHost(files);
        return new SessionHost(host, new PiSettings(), world, null, TestModelRuntime.ForFaux(port.Faux, host));
    }

    // Faux 默认模型的引用：ModelRuntime.Resolve(null) 恒 null（T1 / spec §7.5）——与 P5.4 的 FauxModelPort（null = 取第一个模型）
    // 不同。所以经 ModelRuntime 跑 run 的用例必须在 options 里显式给 ModelOptions.Default（"全局默认模型"是调用方的事）。
    private static readonly ModelRef FauxDefaultModel = new(Faux.DefaultProvider, Faux.DefaultModelId);

    /// <summary>带 <c>ModelOptions.Default = faux/faux-1</c> 的最小 options（经 <c>ModelRuntime</c> 跑 run 的用例共用）。</summary>
    private static AgentSessionOptions FauxOptions(string key, string prompt = "")
        => new(key, prompt, Array.Empty<ITool>()) { Model = new ModelOptions { Default = FauxDefaultModel } };

    private static FauxResponseStep[] Reply(string text)
        => new[] { new FauxResponseStep.Response(Faux.AssistantMessage(text)) };

    private const string SessionPath = "World_w1/sessions/k.jsonl";

    /// <summary>生产 ctor 现在建了 <c>ModelRuntime</c>，但 options 没有 <c>ModelOptions.Default</c> → <c>Resolve(null)</c> 仍 null
    /// → <c>RunAsync</c> 在 ④ fail-closed（spec §7.5 / §4.10；原因换成了 Default 为空）。</summary>
    [Fact]
    public async Task Production_ctor_has_no_model_port_and_run_fails_closed()
    {
        await using var h = NewHost();
        var session = await h.GetOrCreateSessionAsync("k", null, default);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => session.RunAsync(new UserTrigger("hi"), CancellationToken.None));
    }

    /// <summary>T52：生产 <c>SessionHost</c> 的会话暴露四个窄口（同一个 <c>ModelRuntime</c> 宿主）；无 <c>ModelOptions.Default</c> 时 run 仍 fail-closed。</summary>
    [Fact]
    public async Task Production_host_exposes_the_four_narrow_ports_on_its_sessions()
    {
        await using var h = NewHost();
        var session = await h.GetOrCreateSessionAsync("k", null, default);
        Assert.NotNull(session.ModelCatalog);
        Assert.NotNull(session.ModelCatalogAdmin);
        Assert.NotNull(session.Credentials);
        Assert.NotNull(session.LlmGateway);
        Assert.Same(session.ModelCatalog, session.ModelCatalogAdmin);  // 同一个 ModelRuntime 宿主
    }

    /// <summary>T6：<c>Status</c> / <c>Messages</c> 是 <c>_loop.State</c> 的转发——跑一轮后 Status 有真值、Messages 3 条。</summary>
    [Fact]
    public async Task Status_and_Messages_come_from_the_loop()
    {
        var port = new FauxModelPort();
        await using var h = NewModelHost(port);
        var session = await h.GetOrCreateSessionAsync("k", FauxOptions("k", "你是药老"), default);

        Assert.Equal(AgentPhase.Idle, session.Status.Phase);
        Assert.Equal("k", session.Status.SessionKey);
        Assert.Empty(session.Messages);

        port.Faux.SetResponses(Reply("呵呵"));

        await session.RunAsync(new UserTrigger("药老，在吗？"), CancellationToken.None);

        Assert.Equal(AgentPhase.Idle, session.Status.Phase);
        Assert.Equal(1, session.Status.TurnIndex);
        Assert.Equal(Faux.DefaultModelId, session.Status.ModelName);
        Assert.Equal(Faux.DefaultProvider, session.Status.ProviderName);
        Assert.Equal(128_000, session.Status.ContextWindow);

        var messages = session.Messages;
        Assert.Equal(3, messages.Count);
        Assert.IsType<SystemMessage>(messages[0]);
        Assert.IsType<UserMessage>(messages[1]);
        Assert.IsType<AssistantMessage>(messages[2]);
    }

    /// <summary>T8：<c>SessionId</c> 两次读相同，且等于落盘 header 的 Id（恢复语义：沿用 header.Id）。</summary>
    [Fact]
    public async Task SessionId_is_the_header_id()
    {
        var files = new MemoryFileStore();
        var port = new FauxModelPort();
        await using var h = NewModelHost(port, files);
        var session = await h.GetOrCreateSessionAsync("k", FauxOptions("k"), default);

        var before = session.SessionId;
        Assert.False(string.IsNullOrEmpty(before));
        Assert.Equal(before, session.SessionId);                   // 还没落盘也稳定

        port.Faux.SetResponses(Reply("ok"));
        await session.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        Assert.Equal(before, session.SessionId);                   // 落盘之后仍是同一个 id
        Assert.Equal(SessionPath, session.SessionFile);

        var persisted = await new JsonlSessionStore(files, SessionPath).ReadAllAsync(CancellationToken.None);
        var header = Assert.IsType<SessionHeader>(persisted[0]);
        Assert.Equal(header.Id, session.SessionId);                // = 落盘 header 的 Id
    }

    /// <summary>T9：<c>DisplayName</c> 原样取 <c>options.DisplayName</c>；没给就是 null（<c>Minimal</c> 不补默认值）。</summary>
    [Fact]
    public async Task DisplayName_comes_from_options_and_is_null_by_default()
    {
        await using var h = NewModelHost(new FauxModelPort());

        var named = await h.GetOrCreateSessionAsync(
            "named",
            new AgentSessionOptions("named", string.Empty, Array.Empty<ITool>()) { DisplayName = "药老" },
            default);
        Assert.Equal("药老", named.DisplayName);

        var unnamed = await h.GetOrCreateSessionAsync("unnamed", null, default);
        Assert.Null(unnamed.DisplayName);
    }

    /// <summary>T10 / T11：<c>GetQueued</c> 只读转发到队列快照；<c>ClearQueue</c> 经 loop 清空并刷新 <c>Status</c>。</summary>
    [Fact]
    public async Task GetQueued_and_ClearQueue_forward()
    {
        await using var h = NewModelHost(new FauxModelPort());
        var session = await h.GetOrCreateSessionAsync("k", null, default);

        Assert.Empty(session.GetQueued());

        var steer = new UserTrigger("插一句");
        var followUp = new UserTrigger("补一句");
        Assert.Equal(EnqueueDisposition.Queued, session.EnqueueSteer(steer));
        Assert.Equal(EnqueueDisposition.Queued, session.EnqueueFollowUp(followUp));

        var queued = session.GetQueued();
        Assert.Equal(2, queued.Count);
        Assert.Same(steer, queued[0].Trigger);
        Assert.Equal(QueueSlot.Steer, queued[0].Slot);
        Assert.Same(followUp, queued[1].Trigger);
        Assert.Equal(QueueSlot.FollowUp, queued[1].Slot);
        Assert.NotEqual(0, queued[0].EnqueuedAtUtcTicks);
        Assert.Equal(2, session.Status.PendingMessageCount);       // 入队同步 Status

        var cleared = session.ClearQueue();                        // 有损版：返回并清空
        Assert.Equal(2, cleared.Count);
        Assert.Same(steer, cleared[0].Trigger);
        Assert.Same(followUp, cleared[1].Trigger);
        Assert.Empty(session.GetQueued());
        Assert.Equal(0, session.Status.PendingMessageCount);       // 经 loop 的 RefreshQueueState：队列与 Status 同步
    }

    /// <summary>控制裁决（Task 8 移交）：<c>SetQueuePolicy</c> 经 loop 设策略并刷新 <c>Status.QueuePolicy</c>，返回生效值。</summary>
    [Fact]
    public async Task SetQueuePolicy_updates_status_and_returns_the_effective_value()
    {
        await using var h = NewModelHost(new FauxModelPort());
        var session = await h.GetOrCreateSessionAsync("k", null, default);

        // 默认照 pi：两条队列都是 OneAtATime
        Assert.Equal(QueueMode.OneAtATime, session.Status.QueuePolicy.Steering);
        Assert.Equal(QueueMode.OneAtATime, session.Status.QueuePolicy.FollowUp);

        var policy = new QueuePolicy(QueueMode.All, QueueMode.OneAtATime);
        var effective = session.SetQueuePolicy(policy);

        Assert.Equal(policy, effective);
        Assert.Equal(policy, session.Status.QueuePolicy);          // 不是只改 Queue.Policy 字段：Status 也刷新
    }

    /// <summary>控制裁决（Task 8 移交）：<c>ClearQueue</c> 必须走 loop 的刷新路径——不然 <c>WaitForIdleAsync</c> 的等待者永远醒不来。</summary>
    [Fact]
    public async Task ClearQueue_wakes_a_waiting_WaitForIdle()
    {
        await using var h = NewModelHost(new FauxModelPort());
        var session = await h.GetOrCreateSessionAsync("k", null, default);

        session.EnqueueSteer(new UserTrigger("排着"));
        var waiting = session.WaitForIdleAsync(CancellationToken.None);
        Assert.False(waiting.IsCompleted);                         // 队列非空 → 不算空闲（§4.8 五项）

        session.ClearQueue();

        var finished = await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(waiting, finished);                            // 叫醒等待者重查五项
        await waiting;
    }

    /// <summary>T21：<c>BeginClosing</c> 转给 loop 后 <c>Enqueue*</c> 返回 <c>Rejected</c>、<c>RunAsync</c> 抛（§4.11）。</summary>
    [Fact]
    public async Task Enqueue_after_BeginClosing_is_rejected()
    {
        await using var h = NewModelHost(new FauxModelPort());
        var session = (AgentSession)await h.GetOrCreateSessionAsync("k", null, default);

        session.BeginClosing();
        session.BeginClosing();                                    // 幂等：重复调不抛

        Assert.Equal(EnqueueDisposition.Rejected, session.EnqueueSteer(new UserTrigger("迟到的 steer")));
        Assert.Equal(EnqueueDisposition.Rejected, session.EnqueueFollowUp(new UserTrigger("迟到的 follow-up")));
        Assert.Empty(session.GetQueued());
        Assert.Equal(0, session.Status.PendingMessageCount);

        // 关闸不是"只拒收"：RunAsync 也抛（BeginClosing 真的转给了 AgentLoop）
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => session.RunAsync(new UserTrigger("迟到的 run"), CancellationToken.None));
    }

    /// <summary>端到端第一次：<c>GetOrCreateSessionAsync</c>（宿主注入 store + models）→ <c>RunAsync</c> → entries。</summary>
    [Fact]
    public async Task Run_through_the_session_completes()
    {
        var files = new MemoryFileStore();
        var port = new FauxModelPort();
        await using var h = NewModelHost(port, files);
        port.Faux.SetResponses(Reply("呵呵，小友来了"));

        var session = await h.GetOrCreateSessionAsync(
            "yaolao/chat",
            FauxOptions("yaolao/chat", "你是药老"),
            default);

        var result = await session.RunAsync(new UserTrigger("药老，在吗？"), CancellationToken.None);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("呵呵，小友来了", result.FinalText);
        Assert.Equal(Faux.DefaultModelId, session.Status.LastUsedModel);
        Assert.Equal("World_w1/sessions/yaolao_chat.jsonl", session.SessionFile);   // 宿主注入的 store 落了盘

        var entries = session.GetRecentEntries(50, new[] { EntryKind.Message }).OfType<MessageEntry>().ToArray();
        Assert.Equal(2, entries.Length);                           // 一问一答各落一条 MessageEntry
        Assert.Equal("user", entries[0].Message.Role);
        Assert.Equal("assistant", entries[1].Message.Role);
        // R17（Task 6）：PrepareRequest 在 user 与 assistant 之间落一条 model_context_snapshot，
        // assistant 的父是 snapshot、snapshot 的父是 user（父链仍是一条线）。
        var snapshot = Assert.Single(((AgentSession)session).Facts.Index.Path.OfType<CustomEntry>(),
            c => c.CustomType == ContextSnapshotRecorder.CustomType);
        Assert.Equal(entries[0].Id, snapshot.ParentId);
        Assert.Equal(snapshot.Id, entries[1].ParentId);
    }

    /// <summary>T11（到期改写，spec §4.5 / §4.10，D-279）：<c>WorldGeneration</c> 来自可选的宿主源
    /// <see cref="IWorldGenerationSource"/>——默认 <see cref="TestHost"/> 不实现 → 0；实现的宿主：新建会话读一次、每次 run 起点再读一次。</summary>
    [Fact]
    public async Task Status_WorldGeneration_comes_from_the_optional_host_source()
    {
        // ① 默认 TestHost（不实现 IWorldGenerationSource）建会话 + 跑一轮 → 仍是 0。
        var defaultPort = new FauxModelPort();
        await using (var h = NewModelHost(defaultPort))
        {
            var session = await h.GetOrCreateSessionAsync("k", FauxOptions("k"), default);

            Assert.Equal(0, session.Status.WorldGeneration);           // 跑之前

            defaultPort.Faux.SetResponses(Reply("ok"));
            await session.RunAsync(new UserTrigger("hi"), CancellationToken.None);

            Assert.Equal(0, session.Status.WorldGeneration);           // 跑完一轮仍是 0
        }

        // ② 宿主实现 IWorldGenerationSource（值 7）→ 新建会话即读到 7；
        // ③ 宿主改 8 → 下一次 run 起点刷新为 8（不跑就不变）。
        var port = new FauxModelPort();
        var worldHost = new WorldHost(new TestHost());
        await using (var h = new SessionHost(worldHost, new PiSettings(), "w1", null, TestModelRuntime.ForFaux(port.Faux, worldHost)))
        {
            var session = await h.GetOrCreateSessionAsync("k", FauxOptions("k"), default);

            Assert.Equal(7, session.Status.WorldGeneration);

            worldHost.WorldGeneration = 8;
            Assert.Equal(7, session.Status.WorldGeneration);           // 工厂只读一次；run 起点才再读

            port.Faux.SetResponses(Reply("ok"));
            await session.RunAsync(new UserTrigger("hi"), CancellationToken.None);

            Assert.Equal(8, session.Status.WorldGeneration);
        }
    }

    /// <summary>T23：<c>GetCurrentPartialAsync</c> 转发 <c>State.Partial</c>——慢流中非 null，run 之后 null。</summary>
    [Fact]
    public async Task GetCurrentPartialAsync_sees_the_streaming_partial_and_null_after()
    {
        var port = new FauxModelPort(new FauxProvider(new FauxProviderOptions
        {
            TokensPerSecond = 100,
            MinTokenSize = 1,
            MaxTokenSize = 1,
        }));
        await using var h = NewModelHost(port);
        port.Faux.SetResponses(Reply(new string('a', 60)));

        var session = await h.GetOrCreateSessionAsync("k", FauxOptions("k"), default);
        var run = session.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        // 轮询到第一段非空文本（TextStart 的空 partial 不算）：慢流每块之间有真实延迟，轮询能稳稳抓到。
        AssistantMessage? seen = null;
        while (!run.IsCompleted && seen is null)
        {
            if (await session.GetCurrentPartialAsync(CancellationToken.None) is AssistantMessage current
                && current.Content.OfType<TextContent>().Any(t => t.Text.Length > 0))
            {
                seen = current;
                break;
            }

            await Task.Delay(5);
        }

        var result = await run;

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.NotNull(seen);
        Assert.Null(await session.GetCurrentPartialAsync(CancellationToken.None));
    }

    /// <summary><c>AbortAsync</c> / <c>WaitForIdleAsync</c> 转发到 loop：空闲时 abort 返回"没停到 run"，wait 立即返回。</summary>
    [Fact]
    public async Task Abort_and_WaitForIdle_forward_to_the_loop()
    {
        await using var h = NewModelHost(new FauxModelPort());
        var session = await h.GetOrCreateSessionAsync("k", null, default);

        var abort = await session.AbortAsync();

        Assert.False(abort.StoppedRun);                            // 没有活跃 run：不抛、立即返回（§4.7 ①）
        Assert.Equal(0, abort.WaitedMs);

        var waiting = session.WaitForIdleAsync(CancellationToken.None);
        Assert.True(waiting.IsCompleted);                          // 空闲 → 直接返回（§4.8）
        await waiting;
    }

    /// <summary>终审 Finding C：导出要求空闲——慢流 run 进行中 <c>ExportJsonlAsync</c> 抛 <see cref="InvalidOperationException"/>；空闲时照常成功。</summary>
    [Fact]
    public async Task ExportJsonl_requires_idle()
    {
        var files = new MemoryFileStore();
        var port = SlowPort();
        await using var h = NewModelHost(port, files);
        var session = await h.GetOrCreateSessionAsync("k", FauxOptions("k"), default);

        // 先跑完一轮（落过盘、有内容）再在空闲时导出：照常成功
        port.Faux.SetResponses(Reply("ok"));
        await session.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        var idlePath = await session.ExportJsonlAsync("World_w1/sessions/export-idle.jsonl", CancellationToken.None);
        Assert.Equal("World_w1/sessions/export-idle.jsonl", idlePath);
        Assert.True(files.Snapshot().ContainsKey(idlePath));

        // 慢流 run 进行中：Phase != Idle → 抛
        port.Faux.SetResponses(Reply(new string('e', 200)));
        var run = session.RunAsync(new UserTrigger("again"), CancellationToken.None);
        await WaitUntil(() => session.Status.Phase == AgentPhase.Streaming);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => session.ExportJsonlAsync("World_w1/sessions/export-inflight.jsonl", CancellationToken.None));
        Assert.False(files.Snapshot().ContainsKey("World_w1/sessions/export-inflight.jsonl"));

        await session.AbortAsync();
        Assert.Equal(RunStatus.Aborted, (await run).Status);

        // 收尾回到空闲：再导出照常成功
        var afterPath = await session.ExportJsonlAsync("World_w1/sessions/export-after.jsonl", CancellationToken.None);
        Assert.Equal("World_w1/sessions/export-after.jsonl", afterPath);
        Assert.True(files.Snapshot().ContainsKey(afterPath));
    }

    // —— P5.4 Task 10：DisposeAsync 五步 + SessionHost.CloseLiveAsync（spec §4.9 / 23 附二）——

    /// <summary>§4.9 / 23 附二：flush 必须在关闸 → abort → 等门<b>之后</b>——它是最后一条 store 调用，之后不再有 append。</summary>
    /// <remarks>
    /// <para><b>为什么用慢流</b>：让 dispose 发生在 run 正在流式的窗口里。顺序反了（先 flush 再 abort/等门）时，
    /// flush 会撞在 run 中途——<c>PhaseAtFlush</c> 不是 <see cref="AgentPhase.Idle"/>，而且之后那次 assistant 落盘
    /// 会出现在 flush 之后（旧实现更直接：flush 之后 run 继续跑，status 是 Completed 而不是 Aborted）。</para>
    /// <para><b>为什么 "flush 之后不再 append" 能区分顺序</b>：新顺序里 <c>QuiesceAsync</c> 等到门排空（run 已收尾、
    /// 已定稿的 assistant 已落盘）才做 ③ flush；反过来的实现会让 run 的后续 append 落在 flush 之后。</para>
    /// </remarks>
    [Fact]
    public async Task Flush_is_the_last_store_call_when_disposing()
    {
        var files = new MemoryFileStore();
        var port = SlowPort();
        var store = new RecordingStore(new JsonlSessionStore(files, SessionPath));
        await using var h = NewModelHost(port, files);
        var opts = FauxOptions("k") with { Store = store };
        var session = await h.GetOrCreateSessionAsync("k", opts, default);
        store.PhaseAtFlushProbe = () => session.Status.Phase;

        port.Faux.SetResponses(Reply(new string('z', 200)));       // 100 字/秒 × 1 字/块 → 约 2 秒窗口
        var run = session.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        await WaitUntil(() => session.Status.Phase == AgentPhase.Streaming);

        var disposeTask = ((IAsyncDisposable)session).DisposeAsync().AsTask();
        var finished = await Task.WhenAny(disposeTask, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.Same(disposeTask, finished);                        // 不无限等：abort + 等门后自己收尾
        await disposeTask;

        Assert.Equal(RunStatus.Aborted, (await run).Status);       // ② abort 真的打在在飞的 run 上

        var calls = store.Calls;
        var lastFlush = Array.LastIndexOf(calls, "flush");
        Assert.True(lastFlush >= 0, "store.FlushAsync 一次都没被调用：" + string.Join(",", calls));
        Assert.DoesNotContain("append", calls.Skip(lastFlush + 1));   // flush 之后不再出现 AppendAsync
        Assert.Equal(lastFlush, calls.Length - 1);                     // flush 是最后一条 store 调用
        Assert.Equal(AgentPhase.Idle, store.PhaseAtFlush);             // ③ 在等门之后：flush 那一刻 run 已收尾
    }

    /// <summary>§4.9：销毁之后再 <c>RunAsync</c> 抛 <c>InvalidOperationException</c>（closing 已被 DisposeAsync 的 ① 标上）。</summary>
    [Fact]
    public async Task Run_after_Dispose_throws()
    {
        await using var h = NewModelHost(new FauxModelPort());
        var session = await h.GetOrCreateSessionAsync("k", null, default);

        await ((IAsyncDisposable)session).DisposeAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => session.RunAsync(new UserTrigger("hi"), CancellationToken.None));
        Assert.Equal(EnqueueDisposition.Rejected, session.EnqueueSteer(new UserTrigger("迟到的 steer")));
    }

    /// <summary>T27：run1 慢流 + run2 排队 + <c>DisposeAsync</c> → run2 抛 <see cref="InvalidOperationException"/>，且没写任何 entry。</summary>
    /// <remarks>
    /// <para><b>②′ 重判的端到端证据</b>（spec §4.2 / §7.9）：run2 在 run1 还持门时发出，落在"等门"上；
    /// <c>DisposeAsync</c> 的 ① 标 closing 不持门 → ② abort run1 → 门一放，run2 拿到门重判 <c>_closing</c> → 抛 → 放门。</para>
    /// <para><b>run1 必须是 Aborted</b>：没有 ② abort 的实现在 run1 自然流完后才放开 run2，run1 的终态会是 Completed；
    /// 同时条目只有 run1 的一问一答（run2 连投影都没进）。</para>
    /// </remarks>
    [Fact]
    public async Task Queued_run_does_not_start_after_closing()
    {
        var files = new MemoryFileStore();
        var port = SlowPort();
        await using var h = NewModelHost(port, files);
        var session = await h.GetOrCreateSessionAsync("k", FauxOptions("k"), default);
        port.Faux.SetResponses(Reply(new string('t', 200)));

        var run1 = session.RunAsync(new UserTrigger("first"), CancellationToken.None);
        await WaitUntil(() => session.Status.Phase == AgentPhase.Streaming);

        var run2 = session.RunAsync(new UserTrigger("second"), CancellationToken.None);   // 排在门后
        var disposeTask = ((IAsyncDisposable)session).DisposeAsync().AsTask();
        var finished = await Task.WhenAny(disposeTask, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.Same(disposeTask, finished);
        await disposeTask;

        await Assert.ThrowsAsync<InvalidOperationException>(() => run2);
        Assert.Equal(RunStatus.Aborted, (await run1).Status);

        // run2 没写 entry：条目只有 run1 的一问一答（assistant 是 Aborted 终态）。
        var entries = session.GetRecentEntries(50, new[] { EntryKind.Message }).OfType<MessageEntry>().ToArray();
        Assert.Equal(2, entries.Length);
        Assert.Equal("user", entries[0].Message.Role);
        Assert.Equal("assistant", entries[1].Message.Role);
        Assert.Equal(StopReason.Aborted, Assert.IsType<AssistantMessage>(entries[1].Message).StopReason);
    }

    /// <summary>§4.9：<c>DisposeAsync</c> 幂等——第二次直接返回，不抛、也不再 flush。</summary>
    [Fact]
    public async Task Dispose_is_idempotent()
    {
        var files = new MemoryFileStore();
        var port = new FauxModelPort();
        var store = new RecordingStore(new JsonlSessionStore(files, SessionPath));
        await using var h = NewModelHost(port, files);
        var opts = FauxOptions("k") with { Store = store };
        var session = await h.GetOrCreateSessionAsync("k", opts, default);

        port.Faux.SetResponses(Reply("ok"));
        await session.RunAsync(new UserTrigger("hi"), CancellationToken.None);   // 落过盘，flush 真的会碰 store

        await ((IAsyncDisposable)session).DisposeAsync();
        await ((IAsyncDisposable)session).DisposeAsync();   // 幂等：第二次不抛也不重拆

        Assert.Equal(1, store.Calls.Count(c => c == "flush"));
        var callsAfterSecond = store.Calls.Length;
        await ((IAsyncDisposable)session).DisposeAsync();
        Assert.Equal(callsAfterSecond, store.Calls.Length);   // 第三次连 store 都不碰
    }

    /// <summary>终审 Finding D：并发 <c>DisposeAsync</c> 只能进去一次——<c>Interlocked.Exchange</c> 守卫下 flush 恰好 1 次、全部调用不抛。</summary>
    /// <remarks>竞态窗口在「读状态 → 置位」几条指令之间：用起跑闸门把 8 个调用同时放行、重复 20 轮加宽覆盖。
    /// 单核 / 低争用机器上可能不命中，但 check-then-set 的旧实现一旦被打中就会多进几次、flush 计数 &gt; 1。</remarks>
    [Fact]
    public async Task Concurrent_DisposeAsync_flushes_exactly_once()
    {
        for (var round = 0; round < 20; round++)
        {
            var files = new MemoryFileStore();
            var port = new FauxModelPort();
            var store = new RecordingStore(new JsonlSessionStore(files, SessionPath));
            await using var h = NewModelHost(port, files);
            var opts = FauxOptions("k") with { Store = store };
            var session = await h.GetOrCreateSessionAsync("k", opts, default);

            port.Faux.SetResponses(Reply("ok"));
            await session.RunAsync(new UserTrigger("hi"), CancellationToken.None);   // 落过盘，flush 真的会碰 store

            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var disposers = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            {
                await start.Task.ConfigureAwait(false);
                await ((IAsyncDisposable)session).DisposeAsync().ConfigureAwait(false);
            })).ToArray();

            start.SetResult(true);
            await Task.WhenAll(disposers);   // 任一调用抛都会在这里炸

            Assert.Equal(1, store.Calls.Count(c => c == "flush"));
        }
    }

    /// <summary>回归：换档把旧会话关掉——<c>_live</c> 空、旧会话不可再 Run、在飞的 run 被 abort。</summary>
    /// <remarks>旧实现（CloseLive 只 flush + 旧 DisposeAsync 不 abort）里，在飞 run 会自己流完变成 Completed；这里钉 Aborted。</remarks>
    [Fact]
    public async Task SetWorld_closes_old_sessions()
    {
        var files = new MemoryFileStore();
        var port = SlowPort();
        await using var h = NewModelHost(port, files);
        var session = (AgentSession)await h.GetOrCreateSessionAsync("k", FauxOptions("k"), default);

        port.Faux.SetResponses(Reply(new string('s', 200)));
        var run = session.RunAsync(new UserTrigger("old"), CancellationToken.None);
        await WaitUntil(() => session.Status.Phase == AgentPhase.Streaming);

        var switching = h.SetWorldAsync("w2", default);
        var finished = await Task.WhenAny(switching, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.Same(switching, finished);                          // 换档不卡在慢流上
        await switching;

        Assert.Equal("w2", h.WorldId);
        Assert.Equal(0, h.LiveCount);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => session.RunAsync(new UserTrigger("late"), CancellationToken.None));
        Assert.Equal(EnqueueDisposition.Rejected, session.EnqueueSteer(new UserTrigger("late steer")));
        Assert.Equal(RunStatus.Aborted, (await run).Status);       // 旧会话的在飞 run 被 ② abort 了
    }

    // —— 帮手 ——

    /// <summary>等一个条件成立（轮询）；超时抛 <see cref="TimeoutException"/>，让"没等到"变成失败而不是挂住。</summary>
    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException($"条件在 {timeoutMs}ms 内没有成立");
            await Task.Delay(2);
        }
    }

    /// <summary>慢速 Faux 端口：每块 1 个字符、每秒 100 块 → 流式持续几百毫秒以上，够在 run 中途打 Dispose / 换档。</summary>
    private static FauxModelPort SlowPort()
        => new FauxModelPort(new FauxProvider(new FauxProviderOptions
        {
            TokensPerSecond = 100,
            MinTokenSize = 1,
            MaxTokenSize = 1,
        }));

    /// <summary>测试内可设世代的假宿主：四样能力转发给内部 <see cref="TestHost"/>，并实现 <see cref="IWorldGenerationSource"/>（默认 7）。</summary>
    private sealed class WorldHost : IPiUnityHost, IWorldGenerationSource
    {
        private readonly TestHost _inner;

        internal WorldHost(TestHost inner) => _inner = inner;

        public IFileStore Files => _inner.Files;
        public ILlmTransport Transport => _inner.Transport;
        public IMainThread MainThread => _inner.MainThread;
        public ISnapshotSource Snapshot => _inner.Snapshot;

        public long WorldGeneration { get; set; } = 7;
    }

    /// <summary>记录 store 调用顺序（"append" / "flush"），并可探测 flush 那一刻的会话 Phase（测"③ 在等门之后"）。</summary>
    private sealed class RecordingStore : ISessionStore
    {
        private readonly ISessionStore _inner;
        private readonly object _gate = new object();
        private readonly List<string> _calls = new List<string>();

        internal RecordingStore(ISessionStore inner) => _inner = inner;

        /// <summary>flush 那一刻读一次调用方的 Phase（只取第一次）。</summary>
        internal Func<AgentPhase>? PhaseAtFlushProbe { get; set; }

        /// <summary>第一次 <c>FlushAsync</c> 被调用时的 Phase 读数。</summary>
        internal AgentPhase? PhaseAtFlush { get; private set; }

        /// <summary>到目前为止的调用名快照（按发生顺序）。</summary>
        internal string[] Calls
        {
            get { lock (_gate) return _calls.ToArray(); }
        }

        public string? Location => _inner.Location;

        public bool Exists => _inner.Exists;

        public Task AppendAsync(FileEntry entry, CancellationToken ct)
        {
            lock (_gate) _calls.Add("append");
            return _inner.AppendAsync(entry, ct);
        }

        public Task<IReadOnlyList<FileEntry>> ReadAllAsync(CancellationToken ct) => _inner.ReadAllAsync(ct);

        public Task FlushAsync(CancellationToken ct)
        {
            lock (_gate)
            {
                _calls.Add("flush");
                PhaseAtFlush ??= PhaseAtFlushProbe?.Invoke();
            }

            return _inner.FlushAsync(ct);
        }

        public Task DeleteAsync(CancellationToken ct) => _inner.DeleteAsync(ct);
    }

    /// <summary>读盘恒抛 IOException 的 store：模拟装配期的真实失败点（步骤 ② 的 <c>ReadAllAsync</c>）。</summary>
    private sealed class ThrowingReadStore : ISessionStore
    {
        public string? Location => "World_w1/sessions/k.jsonl";
        public bool Exists => true;
        public Task AppendAsync(FileEntry entry, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<FileEntry>> ReadAllAsync(CancellationToken ct)
            => throw new IOException("测试注入的读盘失败");
        public Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
        public Task DeleteAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
