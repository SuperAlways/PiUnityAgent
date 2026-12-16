using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Core.Agent;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Samples.L2_ToolPolicy
{
    /// <summary>
    /// L2 示例：一个拦截工具调用的扩展。① <c>OnBeforeToolCall</c> 拦下黑名单里的工具（返回 <c>Block + Reason</c>）；
    /// ② <c>On(ToolEnded)</c> 把每次工具结束记一条 <c>sample.tool_policy_audit</c> 的 custom entry（不进模型上下文）。
    /// 复制 <c>samples/L2_ToolPolicy/</c> 整个目录进你的工程，在 <c>AgentSessionOptions.Extensions</c> 里加一行。
    /// </summary>
    /// <remarks>无静态状态：要拦哪些工具与审计记录都挂在实例 / 会话数据上（<c>25</c> §三 规则 3）。</remarks>
    public sealed class ToolPolicyExtension : IExtension
    {
        private readonly HashSet<string> _blocked;

        /// <summary>以要拦截的工具名集合构造（复制为实例自己的 Ordinal 集合）。</summary>
        /// <exception cref="ArgumentNullException"><paramref name="blockedToolNames"/> 为 <c>null</c>。</exception>
        public ToolPolicyExtension(IEnumerable<string> blockedToolNames)
        {
            if (blockedToolNames is null) throw new ArgumentNullException(nameof(blockedToolNames));
            _blocked = new HashSet<string>(blockedToolNames, StringComparer.Ordinal);
        }

        /// <inheritdoc />
        /// <remarks>两个钩子都跑在后台线程：不碰任何 Unity API。</remarks>
        public Task InitializeAsync(IExtensionHost host, CancellationToken ct)
        {
            if (host is null) throw new ArgumentNullException(nameof(host));

            host.OnBeforeToolCall((context, signal) =>
            {
                if (_blocked.Contains(context.ToolCall.Name))
                {
                    return new ValueTask<BeforeToolCallResult?>(new BeforeToolCallResult(
                        Block: true,
                        Reason: "工具 " + context.ToolCall.Name + " 被 ToolPolicy 扩展拦截"));
                }

                return new ValueTask<BeforeToolCallResult?>((BeforeToolCallResult?)null);
            });

            host.On(AgentSessionEventKind.ToolEnded, e =>
            {
                var payload = e.Payload as ToolEndedPayload;
                host.AppendEntry("sample.tool_policy_audit", new JsonObject
                {
                    ["tool"] = payload?.ToolName ?? string.Empty,
                    ["isError"] = payload?.IsError ?? false,
                });
            });

            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public ValueTask DisposeAsync() => default;
    }
}
