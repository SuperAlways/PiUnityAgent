using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Agent;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly.BuiltinTools;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

// P6 Task 13：内置 run_command 工具与 ICommandRunner 接线（spec §4.10 / T24）。
// 配 runner → catalog 6 件（末尾 run_command、Builtin、激活、非主线程）；未配 → 5 件、无 run_command。
// 转发：runner 收到原样 command 与会话业务键 SessionKey；runner 的 Output / IsError 原样成 toolResult；
// runner 抛异常不被 RunCommandTool 吞（工具层照常抛）→ 经 R2 适配器归一为 tool_execution_failed。

/// <summary>记录型 <see cref="ICommandRunner"/>：记录收到的 command 与 SessionKey，返回 <c>"ran:" + command</c>。</summary>
file sealed class FakeRunner : ICommandRunner
{
    /// <summary>下一次返回的 <see cref="CommandRunResult.IsError"/>。</summary>
    public bool IsError { get; set; }

    /// <summary><see langword="true"/> 时 <see cref="RunAsync"/> 抛 <see cref="InvalidOperationException"/>（"mod boom"）。</summary>
    public bool Throw { get; set; }

    public int Calls { get; private set; }

    public string? LastCommand { get; private set; }

    public string? LastSessionKey { get; private set; }

    public Task<CommandRunResult> RunAsync(string command, CommandContext ctx, CancellationToken ct)
    {
        Calls++;
        LastCommand = command;
        LastSessionKey = ctx.SessionKey;
        if (Throw)
        {
            throw new InvalidOperationException("mod boom");
        }

        return Task.FromResult(new CommandRunResult("ran:" + command, IsError));
    }
}

/// <summary>只提供 <see cref="SessionKey"/> 的 <see cref="IToolContext"/> 假件（其余成员不参与本工具）。</summary>
file sealed class FakeSessionKeyContext : IToolContext
{
    public FakeSessionKeyContext(string sessionKey) => SessionKey = sessionKey;

    public string SessionKey { get; }

    public AgentStatus Status => throw new NotSupportedException();

    public IReadOnlyList<Message> RecentMessages => throw new NotSupportedException();

    public ISharedDocumentStore Documents => throw new NotSupportedException();

    public string AppendEntry(string customType, object? data = null) => throw new NotSupportedException();

    public Task InjectMessageAsync(InjectedMessage msg, CancellationToken ct = default) => throw new NotSupportedException();

    public IReadOnlyList<CustomEntrySnapshot> GetCustomEntries(string customType, int max = 50)
        => throw new NotSupportedException();

    public ValueTask<AgentToolCallOutcome> ExecuteToolAsync(string name, JsonNode? args, CancellationToken ct = default)
        => throw new NotSupportedException();
}

public sealed class CommandRunnerTests
{
    // T24：配 runner → catalog 6 件含 run_command；转发 command + 会话 key；IsError 透传；未配 → 5 件无 run_command。
    [Fact]
    public async Task run_command_is_registered_only_with_runner_and_forwards_command_and_key()
    {
        var ct = CancellationToken.None;

        using var ws = new TempWorkspace();
        var runner = new FakeRunner();
        var host = new TestHost(workspaceRoot: ws.Root);

        var options = new AgentSessionOptions("k", "sys", Array.Empty<ITool>()) { CommandRunner = runner };
        var session = await AgentSessionFactory.BuildAsync("k", options, "w1", host, null, ct);
        try
        {
            // 配 runner：builtin 共 6 件，run_command 在末尾，Builtin / 激活 / 不在主线程。
            var catalog = await session.GetToolCatalogAsync(ct);
            Assert.Equal(6, catalog.Count);
            Assert.Equal(
                new[] { "read", "ls", "grep", "find", "write", "run_command" },
                catalog.Select(t => t.Name).ToArray());
            Assert.All(catalog, t => Assert.Equal(ToolSource.Builtin, t.Source));

            var info = Assert.Single(catalog, t => t.Name == "run_command");
            Assert.Equal(ToolSource.Builtin, info.Source);
            Assert.True(info.IsActive);
            Assert.False(info.RunsOnMainThread);

            // 正常结果：runner 收到原样 command 与会话业务键 "k"，输出成为 toolResult 文本。
            var result = await session.RunToolAsync(
                "run_command", new JsonObject { ["command"] = "give 灵草 3" }, ct);
            Assert.False(result.IsError);
            Assert.Equal("ran:give 灵草 3", Assert.IsType<TextContent>(Assert.Single(result.Content)).Text);
            Assert.Equal(1, runner.Calls);
            Assert.Equal("give 灵草 3", runner.LastCommand);
            Assert.Equal("k", runner.LastSessionKey);

            // runner 返回 IsError = true：结果 IsError = true，文本仍是 runner 的输出。
            runner.IsError = true;
            var errorResult = await session.RunToolAsync(
                "run_command", new JsonObject { ["command"] = "bad cmd" }, ct);
            Assert.True(errorResult.IsError);
            Assert.Equal("ran:bad cmd", Assert.IsType<TextContent>(Assert.Single(errorResult.Content)).Text);
            Assert.Equal(2, runner.Calls);
            Assert.Equal("k", runner.LastSessionKey);
            runner.IsError = false;

            // runner 抛异常：工具不吞、照常抛；经 R2 适配器归一为 tool_execution_failed（消息原样给模型）。
            runner.Throw = true;
            var thrown = await session.RunToolAsync(
                "run_command", new JsonObject { ["command"] = "boom" }, ct);
            Assert.True(thrown.IsError);
            Assert.Equal("mod boom", Assert.IsType<TextContent>(Assert.Single(thrown.Content)).Text);
            var details = Assert.IsType<JsonObject>(thrown.Details);
            Assert.Equal("tool_execution_failed", details["code"]!.GetValue<string>());
        }
        finally
        {
            await ((IAsyncDisposable)session).DisposeAsync();
        }

        // 未配 CommandRunner：catalog 无 run_command，仍 5 件 builtin。
        var plain = await AgentSessionFactory.BuildAsync(
            "k", new AgentSessionOptions("k", "sys", Array.Empty<ITool>()), "w1", host, null, ct);
        try
        {
            var catalog = await plain.GetToolCatalogAsync(ct);
            Assert.Equal(5, catalog.Count);
            Assert.DoesNotContain(catalog, t => t.Name == "run_command");
            Assert.Equal(
                new[] { "read", "ls", "grep", "find", "write" },
                catalog.Select(t => t.Name).ToArray());
        }
        finally
        {
            await ((IAsyncDisposable)plain).DisposeAsync();
        }
    }

    // 工具层直调：runner 抛出的异常不被 RunCommandTool 吞掉（原样上抛）；缺 command → 传空串。
    [Fact]
    public async Task RunCommandTool_propagates_runner_exception_and_defaults_missing_command_to_empty()
    {
        var tool = new RunCommandTool(new FakeRunner { Throw = true });
        var invocation = new ToolInvocation("call-1", "call-1", "run_command", new JsonObject { ["command"] = "boom" });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => tool.ExecuteAsync(invocation, new FakeSessionKeyContext("k"), CancellationToken.None));
        Assert.Equal("mod boom", ex.Message);

        var runner = new FakeRunner();
        var okTool = new RunCommandTool(runner);
        var ok = await okTool.ExecuteAsync(
            new ToolInvocation("call-2", "call-2", "run_command", new JsonObject()),
            new FakeSessionKeyContext("yaolao/chat"),
            CancellationToken.None);

        Assert.False(ok.IsError);
        Assert.Equal("ran:", Assert.IsType<TextContent>(Assert.Single(ok.Content)).Text);
        Assert.Equal(string.Empty, runner.LastCommand);
        Assert.Equal("yaolao/chat", runner.LastSessionKey);
    }

    // 形状锁：Name / Description / Parameters / SideEffect / ExecutionMode / PrepareArguments / ReconcileAsync 不覆写。
    [Fact]
    public async Task RunCommandTool_shape_is_frozen()
    {
        var tool = new RunCommandTool(new FakeRunner());

        Assert.Equal("run_command", tool.Name);
        Assert.False(string.IsNullOrWhiteSpace(tool.Description));
        Assert.All(tool.Description, c => Assert.True(c >= 0x20 && c <= 0x7E, "Description must be English ASCII"));

        Assert.Equal(SideEffectKind.Accumulative, tool.SideEffect);
        Assert.Equal(ToolExecutionMode.Sequential, tool.ExecutionMode);
        Assert.Null(tool.PrepareArguments(null!));
        Assert.Null(tool.PrepareArguments(new JsonObject()));

        const string expectedSchema = @"{
          ""type"": ""object"",
          ""properties"": {
            ""command"": {
              ""type"": ""string"",
              ""description"": ""Command text handed to the mod's command system""
            }
          },
          ""required"": [""command""]
        }";
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expectedSchema), tool.Parameters));

        var required = Assert.IsType<JsonArray>(tool.Parameters["required"]);
        var names = required.Select(n => n!.GetValue<string>()).ToArray();
        Assert.Equal(new[] { "command" }, names);

        // 不覆写 ReconcileAsync：类上没有声明（走 ITool 的 DIM → Unknown）。
        Assert.Null(typeof(RunCommandTool).GetMethod(
            "ReconcileAsync",
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly));
        ITool asInterface = tool;
        var verdict = await asInterface.ReconcileAsync(
            new ToolInvocation("call-1", "input-1", "run_command", null),
            null!,
            CancellationToken.None);
        Assert.Equal(ReconcileVerdict.Unknown, verdict.Verdict);
        Assert.Null(verdict.Evidence);
    }
}
