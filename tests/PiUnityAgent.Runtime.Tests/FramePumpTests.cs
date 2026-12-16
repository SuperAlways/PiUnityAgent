using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

// P5.9 Task 2：帧泵（IFramePump / IFramePumpHost / spec §4.3 / §7.2-7）。
// SessionHost 实现 IFramePump：构造时向实现 IFramePumpHost 的宿主注册、DisposeAsync 注销一次；
// OnFrame 只碰已完成装配的 live 会话（装配中 / 失败的 Lazy 不阻塞不抛），每会话 Drain(64)（21 §7.5）。
public sealed class FramePumpTests
{
    // spec §4.3 / T10：宿主实现 IFramePumpHost → 构造即注册（注册的就是 sessionHost 本身）；
    // DisposeAsync → 注销一次、同引用；重复 DisposeAsync 不重复注销；宿主不实现 IFramePumpHost → 构造与销毁都不抛。
    [Fact]
    public async Task SessionHost_registers_as_frame_pump_and_unregisters_once_on_dispose()
    {
        var pumpHost = new PumpHost();
        var sessionHost = new SessionHost(pumpHost, new PiSettings(), "w1");

        Assert.Single(pumpHost.Registered);
        Assert.Same(sessionHost, pumpHost.Registered[0]);   // sessionHost 是 IFramePump

        await sessionHost.DisposeAsync();

        Assert.Single(pumpHost.Unregistered);
        Assert.Same(sessionHost, pumpHost.Unregistered[0]);

        await sessionHost.DisposeAsync();                    // 幂等：第二次不重复注销

        Assert.Single(pumpHost.Unregistered);

        // 宿主不实现 IFramePumpHost（TestHost）→ 不注册、不注销，行为与 P5.8 相同、不抛。
        var plain = new SessionHost(new TestHost(), new PiSettings(), "w1");
        await plain.DisposeAsync();
    }

    // spec §4.3 / §7.2-7：OnFrame 只处理 IsValueCreated && Value.IsCompletedSuccessfully 的条目。
    // 装配中（永不完成的 Task）与失败的 Lazy 都不碰、不阻塞、不抛。
    [Fact]
    public async Task OnFrame_does_not_touch_unassembled_or_failed_entries()
    {
        var h = new SessionHost(new TestHost(), new PiSettings(), "w1");

        // 同 SessionHostTests T12 的反射手法：把条目塞进 _live（生产代码不为测试开钩子）。
        var field = typeof(SessionHost).GetField("_live", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var live = (ConcurrentDictionary<string, Lazy<Task<IAgentSession>>>)field.GetValue(h)!;
        live["unassembled"] = new Lazy<Task<IAgentSession>>(() => new TaskCompletionSource<IAgentSession>().Task);
        live["failed"] = new Lazy<Task<IAgentSession>>(
            () => Task.FromException<IAgentSession>(new InvalidOperationException("boom")));

        // 永不完成的条目若被 await / 读 Result 就会挂住或抛；这里必须立即返回、不抛。
        ((IFramePump)h).OnFrame(Stopwatch.GetTimestamp());

        // 装配中 / 失败的条目不该被 OnFrame 触发初始化（Lazy 工厂未跑）。
        Assert.False(live["unassembled"].IsValueCreated);
        Assert.False(live["failed"].IsValueCreated);

        // 清理毒条目，让 DisposeAsync 能干净收尾（CloseLiveAsync 会 await 每个条目）。
        live.Clear();
        await h.DisposeAsync();
    }

    // T10：OnFrame 驱动每会话 Drain，订阅者回调在调用 OnFrame 的线程上（= 宿主的 Pump 线程）。
    [Fact]
    public async Task OnFrame_drains_events_for_each_assembled_session_on_calling_thread()
    {
        await using var h = new SessionHost(new TestHost(), new PiSettings(), "w1");
        var session = await h.GetOrCreateSessionAsync("k", null, default);

        var seen = new List<AgentSessionEvent>();
        var cbThread = 0;
        session.Subscribe(e =>
        {
            seen.Add(e);
            cbThread = Environment.CurrentManagedThreadId;
        }, new[] { AgentSessionEventKind.SessionStarted });

        // 装配时已入队的 SessionStarted 在新线程上的 OnFrame 里送达。
        var t = new Thread(() => ((IFramePump)h).OnFrame(Stopwatch.GetTimestamp()));
        t.Start();
        t.Join();

        var evt = Assert.Single(seen);
        Assert.Equal(AgentSessionEventKind.SessionStarted, evt.Kind);
        Assert.Equal(t.ManagedThreadId, cbThread);
    }

    // T11：OnFrame 每会话最多 Drain(64)——100 条分两帧（64 + 36）；队列空后不再回调。
    [Fact]
    public async Task OnFrame_drains_at_most_64_events_per_frame()
    {
        await using var h = new SessionHost(new TestHost(), new PiSettings(), "w1");
        var session = Assert.IsType<AgentSession>(await h.GetOrCreateSessionAsync("k", null, default));

        // 先清掉装配期入队的 SessionStarted（测试只管下面这 100 条）。
        session.Dispatcher.DrainAll();
        Assert.Equal(0, session.Dispatcher.Count);

        var callbacks = 0;
        session.Subscribe(_ => callbacks++, null);
        for (var i = 0; i < 100; i++)
            session.Publish(AgentSessionEventKind.TurnStarted, null);

        ((IFramePump)h).OnFrame(Stopwatch.GetTimestamp());
        Assert.Equal(64, callbacks);
        Assert.Equal(36, session.Dispatcher.Count);

        ((IFramePump)h).OnFrame(Stopwatch.GetTimestamp());
        Assert.Equal(100, callbacks);
        Assert.Equal(0, session.Dispatcher.Count);

        ((IFramePump)h).OnFrame(Stopwatch.GetTimestamp());   // 队列已空：不再回调
        Assert.Equal(100, callbacks);
    }

    /// <summary>实现 <see cref="IFramePumpHost"/> 的测试宿主：转发 <see cref="TestHost"/> 的四属性，记录注册 / 注销调用。</summary>
    private sealed class PumpHost : IPiUnityHost, IFramePumpHost
    {
        private readonly TestHost _inner = new TestHost();
        private readonly object _gate = new object();
        private readonly List<IFramePump> _registered = new List<IFramePump>();
        private readonly List<IFramePump> _unregistered = new List<IFramePump>();

        public IFileStore Files => _inner.Files;
        public ILlmTransport Transport => _inner.Transport;
        public IMainThread MainThread => _inner.MainThread;
        public ISnapshotSource Snapshot => _inner.Snapshot;

        public IFramePump[] Registered { get { lock (_gate) return _registered.ToArray(); } }
        public IFramePump[] Unregistered { get { lock (_gate) return _unregistered.ToArray(); } }

        public void RegisterFramePump(IFramePump pump)
        {
            lock (_gate) _registered.Add(pump);
        }

        public void UnregisterFramePump(IFramePump pump)
        {
            lock (_gate) _unregistered.Add(pump);
        }
    }
}
