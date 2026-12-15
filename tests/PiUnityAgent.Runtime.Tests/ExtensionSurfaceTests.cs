using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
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
using Xunit;
using AgentLoop = PiUnityAgent.Runtime.Host.Assembly.AgentLoop;

namespace PiUnityAgent.Runtime.Tests;

file sealed class LeaseProbeTool : ITool
{
    private readonly Func<CancellationToken, Task<AgentToolResult>> _execute;
    internal LeaseProbeTool(string name, Func<CancellationToken, Task<AgentToolResult>> execute) { Name = name; _execute = execute; }
    public string Name { get; }
    public string Description => string.Empty;
    public JsonObject Parameters { get; } = new JsonObject();
    public SideEffectKind SideEffect => SideEffectKind.Idempotent;
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;
    public JsonNode? PrepareArguments(JsonObject raw) => null;
    public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct) => _execute(ct);
}

file sealed class LeaseBlockingTool : ITool
{
    private readonly TaskCompletionSource<bool> _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Entered => _entered.Task;
    internal void Release() => _release.TrySetResult(true);
    public string Name => "gate";
    public string Description => string.Empty;
    public JsonObject Parameters { get; } = new JsonObject();
    public SideEffectKind SideEffect => SideEffectKind.Idempotent;
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;
    public JsonNode? PrepareArguments(JsonObject raw) => null;
    public async Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
    {
        _entered.TrySetResult(true);
        await _release.Task.WaitAsync(ct).ConfigureAwait(false);
        return new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "gate-done" } } };
    }
}

public sealed class RegistrationLeaseTests
{
    [Fact]
    public async Task RequireIdleLease_is_exclusive_and_throws_while_a_run_holds_the_gate()
    {
        var tool = new LeaseBlockingTool();
        var (loop, port, _, _) = TestLoop.Create(tools: new ITool[] { tool });
        port.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("gate", new JsonObject(), "c1"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });

        var run = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        await tool.Entered;
        var busy = Assert.Throws<InvalidOperationException>(() => loop.RequireIdleLease());
        Assert.Equal("会话不空闲：有 run 正在运行", busy.Message);

        var waiting = loop.WaitRegistrationLeaseAsync(CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        tool.Release();
        await run;
        using (await waiting) { }
        using (loop.RequireIdleLease()) { }
    }

    [Fact]
    public async Task WaitRegistrationLeaseAsync_throws_inside_a_run_and_when_closing()
    {
        AgentLoop? loopRef = null;
        Exception? captured = null;
        var tool = new LeaseProbeTool("probe", async ct =>
        {
            try
            {
                using var lease = await loopRef!.WaitRegistrationLeaseAsync(ct);
            }
            catch (Exception ex)
            {
                captured = ex;
            }
            return new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "ok" } } };
        });
        var (loop, port, _, _) = TestLoop.Create(tools: new ITool[] { tool });
        loopRef = loop;
        port.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("probe", new JsonObject(), "c1"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });

        await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        var inside = Assert.IsType<InvalidOperationException>(captured);
        Assert.Equal("不能在 run 内注册扩展（门在 run 手里，等门会自锁）", inside.Message);

        loop.BeginClosing();
        var closing = await Assert.ThrowsAsync<InvalidOperationException>(() => loop.WaitRegistrationLeaseAsync(CancellationToken.None));
        Assert.Equal("session is closing", closing.Message);
        Assert.Equal("session is closing", Assert.Throws<InvalidOperationException>(() => loop.RequireIdleLease()).Message);
    }

    [Fact]
    public void Repeat_property_returns_guard_and_Dispose_makes_it_throw_ObjectDisposedException()
    {
        var (loop, _, _, _) = TestLoop.Create();
        Assert.NotNull(loop.Repeat);
        loop.Dispose();
        Assert.Throws<ObjectDisposedException>(() => loop.Repeat);
    }
}
