using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;

namespace PiUnityAgent.Runtime.Tests;

// SessionHost（P5.1 Task 6）：本阶段唯一有并发语义的类。九个断言分别对应 spec 的 G1-G5：
// T1/T2/T13 建与取（同 key 同对象、null options 归一化）、T3 并发只装配一次、T4/T5 换档与全关的差别、
// T7 销毁后拒收、T12 换档期间排队、最后一条 DeleteAsync 的返回值（§4.1）。
// 会话本身是空壳（P5.1），所以能断的只有容器：谁在里面、同一个 key 拿到的是不是同一个对象、换档后 WorldId 与 _live。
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

    // T12：换档进行中来的 GetOrCreate 排队，拿到的是新档的会话，不是旧档对象。
    [Fact]
    public async Task GetOrCreate_during_switch_waits_and_lands_in_the_new_world()   // T12
    {
        await using var h = NewHost();
        var old = await h.GetOrCreateSessionAsync("k", null, default);

        var switching = h.SetWorldAsync("w2", default);
        var during = h.GetOrCreateSessionAsync("k", null, default);
        await Task.WhenAll(switching, during);

        Assert.NotSame(old, await during);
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

    [Fact]
    public async Task Delete_returns_false_when_nothing_was_live()  // §4.1
    {
        await using var h = NewHost();
        Assert.False(await h.DeleteAsync("nope", default));
        await h.GetOrCreateSessionAsync("k", null, default);
        Assert.True(await h.DeleteAsync("k", default));
        Assert.Equal(0, h.LiveCount);
    }
}
