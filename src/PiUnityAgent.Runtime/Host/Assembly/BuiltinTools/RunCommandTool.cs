using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly.BuiltinTools;

/// <summary>内置命令工具 <c>run_command</c>（P6 spec §4.10）：把模型写的一条命令文本原样转发给 mod 的 <see cref="ICommandRunner"/>。</summary>
/// <remarks>
/// <para><b>只有配了 runner 才注册</b>：<see cref="BuiltinTools.Create"/> 在 <c>commandRunner != null</c> 时于末尾追加本工具；
/// <see cref="AgentSessionOptions.CommandRunner"/> 为 <c>null</c> 的会话，模型在工具目录里根本看不到 <c>run_command</c>（不是注册了再报错）。</para>
/// <para><b>只做转发</b>：<c>command</c> 参数原样（缺键 / 类型不符 → 空串）交给 <see cref="ICommandRunner.RunAsync"/>，
/// 上下文只带会话业务键 <see cref="CommandContext.SessionKey"/>（取自 <see cref="IToolContext.SessionKey"/>）；
/// runner 的 <see cref="CommandRunResult.Output"/> / <see cref="CommandRunResult.IsError"/> 原样映射成 toolResult——
/// 框架不解析命令、不加壳，语义由各 mod 的命令系统自己定。</para>
/// <para><b>runner 抛异常不吞</b>：照常上抛，归 <c>R2</c> 适配器归一 <c>tool_execution_failed</c>。</para>
/// <para><b><see cref="SideEffectKind.Accumulative"/> / 串行</b>：命令可能改动世界（如 <c>give</c>），按累加改计；
/// 不覆写 <c>ReconcileAsync</c>（走 <see cref="ITool"/> 的 DIM → <c>Unknown</c>）。</para>
/// </remarks>
internal sealed class RunCommandTool : ITool
{
    private readonly ICommandRunner _runner;

    internal RunCommandTool(ICommandRunner runner)
    {
        _runner = runner;
    }

    public string Name => "run_command";

    public string Description =>
        "Run a command through the mod's command system by forwarding the command text verbatim. " +
        "Returns the command output and whether it reported failure.";

    public JsonObject Parameters { get; } = BuildParameters();

    public SideEffectKind SideEffect => SideEffectKind.Accumulative;

    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

    public JsonNode? PrepareArguments(JsonObject raw) => null;

    public async Task<AgentToolResult> ExecuteAsync(
        ToolInvocation invocation,
        IToolContext ctx,
        CancellationToken ct)
    {
        var command = BuiltinArgs.String(invocation.Arguments, "command") ?? string.Empty;
        var r = await _runner.RunAsync(command, new CommandContext(ctx.SessionKey), ct).ConfigureAwait(false);
        return new AgentToolResult
        {
            Content = new ContentBlock[] { new TextContent { Text = r.Output } },
            IsError = r.IsError,
        };
    }

    private static JsonObject BuildParameters() => new JsonObject
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["command"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Command text handed to the mod's command system",
            },
        },
        ["required"] = new JsonArray("command"),
    };
}
