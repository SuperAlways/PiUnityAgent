using System.Reflection;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

// 对外收口对象（P5.1 Task 4）：P5.1 它只有形状，P5.2–P5.8 把 55 个成员逐个接线完毕（throw 9 → 0，P5.8 收口）。
// 真行为：DisposeAsync（P5.1）+ 7 个 facts 成员（P5.2 转发到 SessionFacts）+ Subscribe（P5.3 转发到 EventDispatcher）
// + 运行面 13 个成员（P5.4 转发到 AgentLoop / SessionState / TriggerQueue）+ 模型 / 工具面 13 个成员（P5.5 转发到
// ModelRuntime / AgentLoop / ToolRegistry）+ 上下文 / 压缩面 8 个成员（P5.6 转发到 ContextAssembler / AgentLoop）
// + 扩展面 3 个成员（P5.7 转发到 ExtensionRegistry）+ P5.8 全 9 个成员：隔离裁决与注入 2 个（ResolveQuarantineAsync /
// InjectMessageAsync）、自动重试 2 个（SetAutoRetryEnabled / AbortRetryAsync）、缓存预热 1 个（SetCacheWarmingMode）、
// 健康与崩溃 2 个（GetHealthAsync / GetCrashesAsync）、诊断与统计 2 个（BuildDiagnosticsAsync → DiagnosticsBuilder /
// GetSessionStatsAsync → SessionStatsReader）。
// 三件断言：① 四个面都实现了、且对外成员正好 55 个（23 + 23 + 9）；② `implemented` 名单正好覆盖 55 个成员、剩余 0 个 throw，
// 且 `AgentSession` 的方法体里不再残留带 `P5.8:` 前缀的 `NotImplementedException`（T59）；③ DisposeAsync 幂等、且真把五个部件释放了。
public sealed class AgentSessionSkeletonTests
{
    [Fact]
    public void Implements_the_three_faces()
    {
        var t = typeof(AgentSession);
        Assert.True(typeof(IAgentSessionRead).IsAssignableFrom(t));
        Assert.True(typeof(IAgentSessionControl).IsAssignableFrom(t));
        Assert.True(typeof(IAgentSessionAdmin).IsAssignableFrom(t));
        Assert.True(typeof(IAsyncDisposable).IsAssignableFrom(t));

        // 23（Read）+ 23（Control）+ 9（Admin）= 55。DisposeAsync 由 Admin 与 IAsyncDisposable 合并成一个
        // 实现要求，C# 只让它出现一次——所以这里数出来正好 55，不是 56。
        Assert.Equal(55, PublicMembers(t).Length);

        // internal 属性不进 55（internal 不算对外面），但装配与测试要靠它们（现有四个）：
        // Key（SessionHost 断言"同 key 同对象"）/ Options（工厂与测试回读）/
        // Facts（P5.2 加，SessionHost 调 Flush/Delete）/ Dispatcher（P5.3 加，端到端测试用）。
        var (session, options) = NewSkeletonWithOptions();
        Assert.Equal("k", session.Key);
        Assert.Same(options, session.Options);
    }

    // P5.8 之前：每个<b>还没接线</b>的成员体只有一句带阶段号的 throw（spec §4.3）。P5.8 收口后 `implemented` 名单
    // 正好覆盖 55 个成员、剩余 0 个 throw；但名单与 `Assert.Equal(0, …)` 一条都不删——它仍是 55 个成员的唯一台账
    // （整条删掉 / 放宽都会让"某个成员悄悄退回 throw"或"某个成员被误删"再也查不出来），并额外扫描方法体里的
    // `ldstr "P5.8:"` 字面量，确认没有带阶段号的 throw 残留（T59）。
    [Fact]
    public void Every_member_throws_with_its_owning_stage()
    {
        // P5.2 接线的 7 个 + P5.3 的 Subscribe + P5.4 的 13 个运行面成员 + P5.5 的 13 个模型 / 工具成员
        // + P5.6 的 8 个上下文 / 压缩成员 + P5.7 的 3 个扩展面成员 + P5.8 的 9 个成员
        // （ResolveQuarantineAsync / InjectMessageAsync / SetAutoRetryEnabled / AbortRetryAsync / SetCacheWarmingMode /
        // GetHealthAsync / GetCrashesAsync / BuildDiagnosticsAsync / GetSessionStatsAsync）+ 唯一有真行为的
        // DisposeAsync = 55 个不抛的成员（throw 9 → 0，P5.8 全接完）。
        var implemented = new[]
        {
            nameof(IAgentSessionRead.SessionFile),              // P5.2 → SessionFacts.SessionFile
            nameof(IAgentSessionRead.SessionName),              // P5.2 → SessionFacts.SessionName
            nameof(IAgentSessionRead.GetHistoryAsync),          // P5.2 → SessionFacts.HistoryAsync
            nameof(IAgentSessionRead.GetRecentEntries),         // P5.2 → SessionFacts.Tail
            nameof(IAgentSessionRead.GetForkPointsAsync),       // P5.2 → SessionFacts.ForkPoints
            nameof(IAgentSessionControl.SetSessionName),        // P5.2 → SessionFacts.SetSessionName
            nameof(IAgentSessionAdmin.ExportJsonlAsync),        // P5.2 → SessionFacts.ExportAsync
            nameof(IAgentSessionRead.Subscribe),                // P5.3 → EventDispatcher.Subscribe（守卫在 dispatcher 里）
            nameof(IAsyncDisposable.DisposeAsync),              // P5.1 → flush + 倒序释放五个部件
            nameof(IAgentSessionRead.Status),                   // P5.4 → AgentLoop.State.Status
            nameof(IAgentSessionRead.Messages),                 // P5.4 → AgentLoop.State.Messages
            nameof(IAgentSessionRead.GetCurrentPartialAsync),   // P5.4 → AgentLoop.State.Partial
            nameof(IAgentSessionRead.SessionId),                // P5.4 → SessionFacts.SessionId
            nameof(IAgentSessionRead.DisplayName),              // P5.4 → Options.DisplayName
            nameof(IAgentSessionRead.GetQueued),                // P5.4 → AgentLoop.Queue.Snapshot
            nameof(IAgentSessionControl.EnqueueSteer),          // P5.4 → AgentLoop.Enqueue(Steer)
            nameof(IAgentSessionControl.EnqueueFollowUp),       // P5.4 → AgentLoop.Enqueue(FollowUp)
            nameof(IAgentSessionControl.ClearQueue),            // P5.4 → AgentLoop.ClearQueue
            nameof(IAgentSessionControl.SetQueuePolicy),        // P5.4 → AgentLoop.SetQueuePolicy
            nameof(IAgentSessionControl.RunAsync),              // P5.4 → AgentLoop.RunAsync
            nameof(IAgentSessionControl.AbortAsync),            // P5.4 → AgentLoop.AbortAsync
            nameof(IAgentSessionControl.WaitForIdleAsync),      // P5.4 → AgentLoop.WaitForIdleAsync
            nameof(IAgentSessionRead.ListAvailableModelsAsync), // P5.5 → ModelRuntime.GetAvailableAsync
            nameof(IAgentSessionRead.GetToolCatalogAsync),      // P5.5 → ToolRegistry.GetCatalogAsync
            nameof(IAgentSessionRead.GetAvailableThinkingLevels), // P5.5 → AgentLoop.GetAvailableThinkingLevels
            nameof(IAgentSessionRead.ModelCatalog),             // P5.5 → ModelRuntime
            nameof(IAgentSessionRead.LlmGateway),               // P5.5 → ModelRuntime
            nameof(IAgentSessionControl.SetActiveTools),        // P5.5 → ToolRegistry.SetActiveTools
            nameof(IAgentSessionControl.RunToolAsync),          // P5.5 → ToolRegistry.RunToolAsync
            nameof(IAgentSessionControl.SetModel),              // P5.5 → AgentLoop.SetModel
            nameof(IAgentSessionControl.SetThinkingLevel),      // P5.5 → AgentLoop.SetThinkingLevel
            nameof(IAgentSessionControl.SetGenerationParams),   // P5.5 → AgentLoop.SetGenerationParams
            nameof(IAgentSessionControl.SetModelScope),         // P5.5 → AgentLoop.SetModelScope
            nameof(IAgentSessionAdmin.Credentials),             // P5.5 → ModelRuntime
            nameof(IAgentSessionAdmin.ModelCatalogAdmin),       // P5.5 → ModelRuntime
            nameof(IAgentSessionRead.GetResourceCatalogAsync),  // P5.6 → ContextAssembler.GetCatalogAsync
            nameof(IAgentSessionRead.GetContextUsageAsync),     // P5.6 → AgentLoop.GetContextUsageAsync
            nameof(IAgentSessionRead.BuildContextPreviewAsync), // P5.6 → AgentLoop.BuildContextPreviewAsync
            nameof(IAgentSessionControl.CompactAsync),          // P5.6 → AgentLoop.CompactAsync
            nameof(IAgentSessionControl.AbortCompactionAsync),  // P5.6 → AgentLoop.AbortCompactionAsync
            nameof(IAgentSessionControl.AbortBranchSummaryAsync), // P5.6 → AgentLoop.AbortBranchSummaryAsync
            nameof(IAgentSessionControl.SetAutoCompactionEnabled), // P5.6 → AgentLoop.SetAutoCompactionEnabled
            nameof(IAgentSessionControl.NavigateTreeAsync),     // P5.6 → AgentLoop.NavigateTreeAsync
            nameof(IAgentSessionAdmin.RegisterExtensionAsync),  // P5.7 → ExtensionRegistry.RegisterAsync
            nameof(IAgentSessionAdmin.ReloadAsync),             // P5.7 → ExtensionRegistry.ReloadAsync
            nameof(IAgentSessionAdmin.HasExtensionHandlers),    // P5.7 → ExtensionRegistry.HasHandlers
            nameof(IAgentSessionAdmin.ResolveQuarantineAsync),  // P5.8 → AgentLoop.ResolveQuarantineAsync
            nameof(IAgentSessionControl.InjectMessageAsync),    // P5.8 → AgentLoop.InjectMessageAsync
            nameof(IAgentSessionControl.SetAutoRetryEnabled),   // P5.8 → AgentLoop.SetAutoRetryEnabled
            nameof(IAgentSessionControl.AbortRetryAsync),       // P5.8 → AgentLoop.AbortRetryAsync
            nameof(IAgentSessionControl.SetCacheWarmingMode),    // P5.8 → AgentLoop.SetCacheWarmingMode
            nameof(IAgentSessionRead.GetHealthAsync),            // P5.8 → AgentLoop.GetHealthAsync
            nameof(IAgentSessionRead.GetCrashesAsync),           // P5.8 → AgentLoop.GetCrashesAsync
            nameof(IAgentSessionAdmin.BuildDiagnosticsAsync),    // P5.8 → DiagnosticsBuilder.BuildAsync
            nameof(IAgentSessionRead.GetSessionStatsAsync),      // P5.8 → SessionStatsReader.Read
        };

        var members = PublicMembers(typeof(AgentSession))
            .Where(m => !implemented.Contains(MemberName(m), StringComparer.Ordinal))
            .ToArray();

        // 55 减掉 55 个已接线 = 0 个 throw（P5.8 全接完）。这个数字变了只有两种可能：接了一个（该改台账）或漏了一个（该红）。
        var remaining = members.Length;
        Assert.Equal(0, remaining);
        foreach (var m in members)
        {
            var ex = Assert.Throws<TargetInvocationException>(() => m.Invoke(NewSkeleton(), BuildArgs(m)));
            var inner = Assert.IsType<NotImplementedException>(ex.InnerException);
            Assert.Matches(@"^P5\.8:", inner.Message);

            // message 里点名的是成员自己（属性访问器去掉 get_ 前缀）——防"整段复制后忘改名字"。
            Assert.Contains(MemberName(m), inner.Message, StringComparison.Ordinal);
        }

        // 反过来钉一次台账：55 个已接线的名字必须真的在 55 个成员里（否则除名写错一个字母 / 漏一个名字，
        // `Assert.Equal(0, …)` 与这条都会红）。
        var all = PublicMembers(typeof(AgentSession)).Select(MemberName).ToArray();
        Assert.Equal(55, implemented.Length);
        Assert.Equal(55, all.Length);
        foreach (var name in implemented)
            Assert.Contains(name, all);

        // T59：`AgentSession` 的方法体里不再残留带 `P5.8:` 前缀的 `NotImplementedException` 字面量。
        var staleLiterals = typeof(AgentSession)
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .SelectMany(StringLiterals)
            .Where(s => s.StartsWith("P5.8:", StringComparison.Ordinal))
            .ToArray();
        Assert.Empty(staleLiterals);
    }

    // 读一个方法 IL 里的 ldstr（0x72）字面量：只用来确认 `AgentSession` 里不再有 "P5.8:" 的 throw 字面量残留。
    private static IEnumerable<string> StringLiterals(MethodInfo method)
    {
        var body = method.GetMethodBody();
        var il = body?.GetILAsByteArray();
        if (il is null) yield break;

        for (var i = 0; i + 4 < il.Length; i++)
        {
            if (il[i] != 0x72) continue;   // ldstr <4 字节 token>
            var token = BitConverter.ToInt32(il, i + 1);
            string? literal = null;
            try
            {
                literal = method.Module.ResolveString(token);
            }
            catch
            {
                // 0x72 可能只是别的指令操作数里的一个字节：解析失败就跳过。
            }

            if (literal is not null) yield return literal;
        }
    }

    [Fact]
    public async Task DisposeAsync_is_idempotent_and_disposes_parts()
    {
        var host = new TestHost();
        var facts = SessionFacts.Create(null, "w1", "k", files: null);
        var ctx = new ContextAssembler(facts, null);
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        var tools = new ToolRegistry(Array.Empty<ITool>(), Array.Empty<ITool>(), facts, state, events, Array.Empty<IToolGuard>(), "k");
        var loop = new AgentLoop(facts, ctx, tools, Array.Empty<IToolGuard>(), AgentSessionOptions.Minimal("k"), host, events, models: null, state);
        var ext = new ExtensionRegistry(facts, state, ctx, tools, events, loop);
        var session = new AgentSession("k", facts, ctx, tools, loop, ext, events, new AgentSessionOptions("k", "", Array.Empty<ITool>()), TestModelRuntime.Create());

        await session.DisposeAsync();
        await session.DisposeAsync();   // 幂等：第二次直接 return，不抛也不重拆

        // 五个部件的 Dispose 只是"置销毁位 + 清字段"，没有可观测的对外状态——只能看私有位。
        // 终审 Finding D 起 AgentLoop 的销毁位是 int（Interlocked.Exchange 原子置位），其余三件仍是 bool。
        foreach (var part in new object[] { ext, loop, tools, ctx, facts })
        {
            Assert.True(IsDisposed(part), part.GetType().Name + " 没被 DisposeAsync 释放");
        }
    }

    /// <summary><c>23</c> 附二：<b>flush 抛了也必须把五个部件拆完</b>，异常等全部步骤走完再上抛。</summary>
    /// <remarks>
    /// <para>反过来的写法（flush 一抛就跳过五件）在生产上意味着"对象已 disposed、资源一个没放、重试被幂等守卫挡住"——
    /// 一次 IO 失败换整条会话的永久泄漏。<see cref="DisposeAsync_is_idempotent_and_disposes_parts"/> 用的是
    /// <c>store == null</c> 的 facts（<c>FlushAsync</c> 第一句就 return），永远走不到这条路，所以单独一条。</para>
    /// <para>第二条断言同样重要：异常上抛之后<b>再调一次不抛、也不再拆</b>——守卫在 flush 之前，
    /// 失败不会把幂等改成"可重试"。</para>
    /// </remarks>
    [Fact]
    public async Task Dispose_still_disposes_every_part_when_the_flush_throws()
    {
        var files = new MemoryFileStore();
        var facts = SessionFacts.Create(
            new ThrowingFlushStore(new JsonlSessionStore(files, "World_w1/sessions/k.jsonl")), "w1", "k", files);
        var ctx = new ContextAssembler(facts, null);
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        var tools = new ToolRegistry(Array.Empty<ITool>(), Array.Empty<ITool>(), facts, state, events, Array.Empty<IToolGuard>(), "k");
        var loop = new AgentLoop(facts, ctx, tools, Array.Empty<IToolGuard>(), AgentSessionOptions.Minimal("k"), new TestHost(), events, models: null, state);
        var ext = new ExtensionRegistry(facts, state, ctx, tools, events, loop);
        var session = new AgentSession("k", facts, ctx, tools, loop, ext, events, new AgentSessionOptions("k", "", Array.Empty<ITool>()), TestModelRuntime.Create());

        // 先把 header 写出去：没落过盘的会话 FlushAsync 直接返回（"flush 不建文件"），那就测不到这条路。
        await facts.AppendAsync(
            new MessageEntry { Id = "u1", Message = new UserMessage { Content = MessageContent.From("药老，在吗？"), Timestamp = 1 } },
            CancellationToken.None);

        var ex = await Assert.ThrowsAsync<IOException>(() => session.DisposeAsync().AsTask());
        Assert.Equal("测试注入的 flush 失败", ex.Message);   // 原样上抛，不换类型

        // 五件全部拆了（一个都没因为上面的异常被跳过）
        foreach (var part in new object[] { ext, loop, tools, ctx, facts })
        {
            Assert.True(IsDisposed(part), part.GetType().Name + " 没被 DisposeAsync 释放");
        }

        await session.DisposeAsync();   // 幂等：守卫在 flush 之前，第二次直接返回（不抛也不重拆）
    }

    /// <summary>包一层真实 store：<c>FlushAsync</c> 恒抛（测 <c>DisposeAsync</c> 的失败路径）。</summary>
    private sealed class ThrowingFlushStore : ISessionStore
    {
        private readonly ISessionStore _inner;

        public ThrowingFlushStore(ISessionStore inner) => _inner = inner;

        public string? Location => _inner.Location;

        public bool Exists => _inner.Exists;

        public Task AppendAsync(FileEntry entry, CancellationToken ct) => _inner.AppendAsync(entry, ct);

        public Task<IReadOnlyList<FileEntry>> ReadAllAsync(CancellationToken ct) => _inner.ReadAllAsync(ct);

        public Task FlushAsync(CancellationToken ct) => throw new IOException("测试注入的 flush 失败");

        public Task DeleteAsync(CancellationToken ct) => _inner.DeleteAsync(ct);
    }

    // 读一个部件的私有"已销毁"位：AgentLoop 用 int `_disposed`（终审 Finding D：Interlocked.Exchange），其余部件是 bool `_disposed`。
    private static bool IsDisposed(object part)
    {
        var flag = part.GetType().GetField("_disposed", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(flag);
        var value = flag!.GetValue(part);
        return value is bool disposed ? disposed : (int)value! == 1;
    }

    // 55 个成员的"对外面"：方法（不含属性访问器这类特殊名）+ 属性本身。
    // 过滤器与 Every_member_throws_with_its_owning_stage 共用，避免两处各写一遍再漂移。
    private static MethodInfo[] PublicMembers(Type t) =>
        t.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => !m.IsSpecialName && m.DeclaringType == t)
            .Concat(t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.DeclaringType == t)
                .Select(p => p.GetMethod!))
            .ToArray();

    // 成员名：属性访问器去掉 get_ 前缀（对外面里属性与方法是同一份清单，见 PublicMembers）。
    private static string MemberName(MethodInfo m)
        => m.Name.StartsWith("get_", StringComparison.Ordinal) ? m.Name[4..] : m.Name;

    // 反射调用只需要"凑够参数"：成员体一句 throw，永远读不到这些值。
    private static object?[] BuildArgs(MethodInfo m) =>
        m.GetParameters().Select(p => DefaultOf(p.ParameterType)).ToArray();

    // string → ""、值类型（int / enum / CancellationToken）→ default、引用类型 → null。
    private static object? DefaultOf(Type t) =>
        t == typeof(string) ? string.Empty
        : t.IsValueType ? Activator.CreateInstance(t)
        : null;

    private static AgentSession NewSkeleton() => NewSkeletonWithOptions().Session;

    private static (AgentSession Session, AgentSessionOptions Options) NewSkeletonWithOptions()
    {
        var host = new TestHost();
        var facts = SessionFacts.Create(null, "w1", "k", files: null);
        var ctx = new ContextAssembler(facts, null);
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        var tools = new ToolRegistry(Array.Empty<ITool>(), Array.Empty<ITool>(), facts, state, events, Array.Empty<IToolGuard>(), "k");
        var loop = new AgentLoop(facts, ctx, tools, Array.Empty<IToolGuard>(), AgentSessionOptions.Minimal("k"), host, events, models: null, state);
        var ext = new ExtensionRegistry(facts, state, ctx, tools, events, loop);
        var opts = new AgentSessionOptions("k", "", Array.Empty<ITool>());
        return (new AgentSession("k", facts, ctx, tools, loop, ext, events, opts, TestModelRuntime.Create()), opts);
    }

    [Fact]
    public async Task P56_eight_members_work_end_to_end_through_the_session()
    {
        var faux = new FauxProvider();
        faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage("第一回合")),
            new FauxResponseStep.Response(Faux.AssistantMessage("第二回合")),
            new FauxResponseStep.Response(Faux.AssistantMessage("摘要")),
        });
        var runtime = TestModelRuntime.ForFaux(faux);
        var options = new AgentSessionOptions("k", "你是药老", Array.Empty<ITool>())
        {
            Model = new ModelOptions { Default = new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId) },
        };
        var session = (AgentSession)await AgentSessionFactory.BuildAsync("k", options, "w1", new TestHost(), trace: null, CancellationToken.None, runtime);
        try
        {
            Assert.Empty((await session.GetResourceCatalogAsync(CancellationToken.None)).Skills);
            Assert.NotNull(await session.BuildContextPreviewAsync(CancellationToken.None));
            Assert.NotNull(await session.GetContextUsageAsync(CancellationToken.None));
            Assert.True(session.SetAutoCompactionEnabled(true));
            Assert.True(session.Status.AutoCompactionEnabled);

            await session.RunAsync(new UserTrigger(new string('a', 60)), CancellationToken.None);
            await session.RunAsync(new UserTrigger(new string('b', 60)), CancellationToken.None);

            var compact = await session.CompactAsync(CompactionMode.AfterRun, new CompactionParameters(TargetRatio: 0.0001f), CancellationToken.None);
            Assert.Equal(CompactionStatus.Completed, compact.Status);
            await session.AbortCompactionAsync();
            await session.AbortBranchSummaryAsync();

            var firstUser = session.Facts.Index.Path.OfType<MessageEntry>().First(e => e.Message is UserMessage);
            await session.NavigateTreeAsync(firstUser.Id, new NavigateOptions(Summarize: false), CancellationToken.None);
            Assert.Equal(firstUser.Id, session.Facts.Index.LeafId);
            Assert.NotEmpty(session.Messages);
        }
        finally
        {
            await ((IAsyncDisposable)session).DisposeAsync();
        }
    }
}
