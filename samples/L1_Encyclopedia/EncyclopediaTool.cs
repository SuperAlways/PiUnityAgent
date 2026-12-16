using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Samples.L1_Encyclopedia
{
    /// <summary>
    /// L1 示例：只实现 <see cref="ITool"/> 的一个只读查询工具（查人物小传）。
    /// 复制 <c>samples/L1_Encyclopedia/</c> 整个目录进你的工程，放进 <c>AgentSessionOptions.Tools</c> 即可；
    /// 不覆写 <see cref="ITool.ReconcileAsync"/>（只读工具默认 <c>Unknown</c> 即可，无需回执查询）。
    /// </summary>
    public sealed class EncyclopediaTool : ITool
    {
        private readonly Dictionary<string, string> _entries;

        /// <summary>以一份人物小传数据构造（构造时复制为实例自己的 Ordinal 字典，之后不受调用方改动影响）。</summary>
        /// <exception cref="ArgumentNullException"><paramref name="entries"/> 为 <c>null</c>。</exception>
        public EncyclopediaTool(IReadOnlyDictionary<string, string> entries)
        {
            if (entries is null) throw new ArgumentNullException(nameof(entries));
            _entries = new Dictionary<string, string>(entries, StringComparer.Ordinal);
        }

        /// <inheritdoc />
        public string Name => "query_encyclopedia";

        /// <inheritdoc />
        public string Description => "查询人物百科：传入 name 返回人物小传。";

        /// <inheritdoc />
        /// <remarks>每次返回新 <see cref="JsonObject"/>：schema 是给框架校验/发给 provider 的，不允许被改脏。</remarks>
        public JsonObject Parameters => new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["name"] = new JsonObject { ["type"] = "string" },
            },
            ["required"] = new JsonArray { "name" },
        };

        /// <inheritdoc />
        public SideEffectKind SideEffect => SideEffectKind.None;

        /// <inheritdoc />
        public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

        /// <inheritdoc />
        public JsonNode? PrepareArguments(JsonObject raw) => null;

        /// <inheritdoc />
        public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
        {
            if (invocation.Arguments is JsonObject obj
                && obj["name"] is JsonValue value
                && value.TryGetValue<string>(out var name)
                && !string.IsNullOrEmpty(name))
            {
                if (_entries.TryGetValue(name, out var text))
                {
                    var result = new AgentToolResult
                    {
                        Content = new ContentBlock[] { new TextContent { Text = text } },
                    };
                    return Task.FromResult(result);
                }

                return Task.FromResult(AgentToolResult.FromError("查无此人：" + name));
            }

            return Task.FromResult(AgentToolResult.FromError("缺少参数：name"));
        }
    }
}
