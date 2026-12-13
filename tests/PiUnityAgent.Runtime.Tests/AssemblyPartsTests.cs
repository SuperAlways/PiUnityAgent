using PiUnityAgent.Runtime.Contracts;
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
        var facts = SessionFacts.Open(null);
        var ctx = new ContextAssembler(facts, null);
        var tools = new ToolRegistry(Array.Empty<ITool>(), Array.Empty<ITool>());
        var loop = new AgentLoop(facts, ctx, tools, Array.Empty<IToolGuard>(), null, host);
        var ext = new ExtensionHost(facts, ctx, tools);
        Assert.NotNull(ext);
    }

    [Fact]
    public void Dispose_is_idempotent_for_every_part()
    {
        var host = new TestHost();
        var facts = SessionFacts.Open(null);
        var ctx = new ContextAssembler(facts, null);
        var tools = new ToolRegistry(Array.Empty<ITool>(), Array.Empty<ITool>());
        var loop = new AgentLoop(facts, ctx, tools, Array.Empty<IToolGuard>(), null, host);
        var ext = new ExtensionHost(facts, ctx, tools);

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
        var facts = SessionFacts.Open(null);
        var ext = new ExtensionHost(facts, new ContextAssembler(facts, null), new ToolRegistry(Array.Empty<ITool>(), Array.Empty<ITool>()));
        ext.Seal(); ext.Seal();
        Assert.True(ext.IsSealed);
    }
}
