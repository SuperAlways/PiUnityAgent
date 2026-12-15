using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;

namespace PiUnityAgent.Runtime.Tests;

// 装配内部件（P5.1 Task 3）：这一阶段它们只有构造函数与 Dispose，所以能断言的只有"造得出来"与"放得干净"。
// 六个部件都是空壳，行为断言（工具真能查、扩展真能注册）归 P5.5 / P5.6 / P5.7——这里断言它们是假的。
public sealed class AssemblyPartsTests
{
    [Fact]
    public void Trace_records_steps_in_order()
    {
        var t = new AssemblyTrace();
        t.Step("store"); t.Step("session");
        Assert.Equal(new[] { "store", "session" }, t.Steps);
    }

    [Fact]
    public void Every_part_can_be_constructed_as_a_shell()
    {
        var host = new TestHost();
        var facts = SessionFacts.Create(null, "w1", "k", files: null);
        var ctx = new ContextAssembler(facts, null);
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        var tools = new ToolRegistry(Array.Empty<ITool>(), Array.Empty<ITool>(), facts, state, events, Array.Empty<IToolGuard>(), "k");
        var loop = new AgentLoop(facts, ctx, tools, Array.Empty<IToolGuard>(), AgentSessionOptions.Minimal("k"), host, events, models: null, state);
        var ext = new ExtensionHost(facts, ctx, tools, events);
        // 断言要有信息：刚 new 出来的对象永远非 null，断不出任何东西。真正值得钉的是这两个初始状态——
        // 构造函数只存引用、不封口（Seal 归装配的第 ⑥ 步），SessionFacts 只存 store、不解引用（第 ① 步传的是 null）。
        Assert.False(ext.IsSealed);
        Assert.Null(facts.Store);
    }

    [Fact]
    public void Dispose_is_idempotent_for_every_part()
    {
        var host = new TestHost();
        var facts = SessionFacts.Create(null, "w1", "k", files: null);
        var ctx = new ContextAssembler(facts, null);
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        var tools = new ToolRegistry(Array.Empty<ITool>(), Array.Empty<ITool>(), facts, state, events, Array.Empty<IToolGuard>(), "k");
        var loop = new AgentLoop(facts, ctx, tools, Array.Empty<IToolGuard>(), AgentSessionOptions.Minimal("k"), host, events, models: null, state);
        var ext = new ExtensionHost(facts, ctx, tools, events);

        ext.Dispose(); ext.Dispose();
        loop.Dispose(); loop.Dispose();
        tools.Dispose(); tools.Dispose();
        ctx.Dispose(); ctx.Dispose();
        facts.Dispose(); facts.Dispose();
    }

    [Fact]
    public void ExtensionHost_seal_is_idempotent()
    {
        var host = new TestHost();
        var facts = SessionFacts.Create(null, "w1", "k", files: null);
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        var ext = new ExtensionHost(
            facts,
            new ContextAssembler(facts, null),
            new ToolRegistry(Array.Empty<ITool>(), Array.Empty<ITool>(), facts, state, events, Array.Empty<IToolGuard>(), "k"),
            events);
        ext.Seal(); ext.Seal();
        Assert.True(ext.IsSealed);
    }
}
