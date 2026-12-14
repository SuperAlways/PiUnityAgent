using System.Collections.Concurrent;
using System.Reflection;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;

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

    // 装配失败不能毒化 key：Lazy 会把工厂同步抛的异常**永久缓存**，条目留在 _live 里就等于这个 key 永远死了
    // （后来者不管传什么 options 都拿到第一次那个异常；Delete / CloseAll / Dispose 全跟着抛）。
    // 用 P5.1 唯一可达的装配失败造第一次失败（非空 Extensions → NotSupportedException），第二次用 null options 必须成功。
    [Fact]
    public async Task Failed_assembly_does_not_poison_the_key()
    {
        await using var h = NewHost();

        var bad = new AgentSessionOptions("k", string.Empty, Array.Empty<ITool>())
        {
            Extensions = new[] { (IExtension)null! },   // 本阶段对非空 Extensions 显式拒绝（注册归 P5.7）
        };
        // 异常原样抛：NotSupportedException 正好，不能是别的东西包了一层。
        await Assert.ThrowsAsync<NotSupportedException>(() => h.GetOrCreateSessionAsync("k", bad, default));
        Assert.Equal(0, h.LiveCount);                   // 失败即摘条：不摘，这个 key 就永久死了

        // 同一个 key、换成合法 options：重新装配，拿到非 null。
        Assert.NotNull(await h.GetOrCreateSessionAsync("k", null, default));
        Assert.Equal(1, h.LiveCount);
    }
}
