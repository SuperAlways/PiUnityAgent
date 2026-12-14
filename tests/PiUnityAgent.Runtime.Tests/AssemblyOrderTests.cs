using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;

namespace PiUnityAgent.Runtime.Tests;

// 六步装配（P5.1 Task 5）：六个部件在 P5.1 都是空壳，所以唯一能断的是"顺序"与"最小配置"。
// 顺序断言（G5）用 AssemblyTrace；最小配置断言（spec §4.6）用 AgentSessionOptions.Minimal——
// null → 最小配置的归一化在 SessionHost（Task 6），本层只收非空 options。
public sealed class AssemblyOrderTests
{
    // 六步的顺序就是契约（18 §二）。六个部件都是空壳，所以除了顺序没有别的可断。
    [Fact]
    public async Task Assembly_runs_the_six_steps_in_order()
    {
        var trace = new AssemblyTrace();
        var opts = new AgentSessionOptions("k", "sys", Array.Empty<ITool>());
        await AgentSessionFactory.BuildAsync("k", opts, "w1", new TestHost(), trace, default);

        Assert.Equal(
            new[] { "store", "events", "session", "context", "tools", "guards", "loop", "extensions", "agent" },
            trace.Steps);
    }

    // spec §4.6：null options = 最小配置（SessionKey = key, SystemPrompt = "", Tools 空）。
    [Fact]
    public async Task Null_options_become_a_minimal_configuration()
    {
        var trace = new AssemblyTrace();
        var s = await AgentSessionFactory.BuildAsync("yaolao/chat", AgentSessionOptions.Minimal("yaolao/chat"), "w1", new TestHost(), trace, default);
        var a = Assert.IsType<AgentSession>(s);
        Assert.Equal("yaolao/chat", a.Key);
        Assert.Equal("", a.Options.SystemPrompt);
        Assert.Empty(a.Options.Tools);
    }
}
