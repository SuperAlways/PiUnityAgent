using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Samples.D1_ToolDebugBridge
{
    /// <summary>
    /// D1 示例（参考扩展）：实机工具调试桥的「请求 → 响应」抽象 core（零传输、零静态字段）。
    /// 把外部宿主（参考 hub / 任意 JSON 通道）发来的 <c>{ op, ... }</c> 请求翻译成对 <see cref="IAgentSession"/> 公开面的调用：
    /// <c>tools</c> 列工具目录 + 白名单标记；<c>call</c> 按白名单直调 <see cref="IAgentSession.RunToolAsync"/>（不经过模型、不产生模型请求）；
    /// <c>context</c> 给出模型此刻可见的上下文预览（systemPrompt / sections / tools / 末尾 limit 条消息摘要）；
    /// <c>trace</c> 给出会话消息尾部摘要（完整事实以 <c>sessionFile</c> 为准）。
    /// </summary>
    /// <remarks>
    /// <para>复制 <c>samples/D1_ToolDebugBridge/</c> 整个目录进你的工程；传输与生命周期由宿主负责——宿主应在主线程调用
    /// <see cref="HandleAsync"/>（工具可能碰 UnityEngine）。</para>
    /// <para><b>白名单是 <c>call</c> 的唯一边界</b>：<c>RunToolAsync</c> 解析全注册表、不受 <c>SetActiveTools</c> 约束；
    /// 默认空 = 拒绝一切 <c>call</c>。校验顺序固定：白名单 → 目录存在 → 执行。<c>tools</c> / <c>context</c> / <c>trace</c> 是只读，不受白名单限制。</para>
    /// <para><c>context</c> / <c>trace</c> 的 <c>limit</c> 只影响返回的末尾消息摘要条数：缺省或非数字 → 默认（8 / 30），
    /// 负数 → 0 条，超大 → 钳在 200。每条摘要的 <c>text</c> 最多 600 字符（超限附「已截断」尾巴）。</para>
    /// <para>统一响应 envelope：<c>id / op / ok / at / elapsedMs / session</c>，成功带 <c>result</c>、失败带 <c>error{code,message}</c>；
    /// 错误码：<c>bad_request</c> / <c>tool_not_allowed</c> / <c>unknown_tool</c> / <c>tool_failed</c> / <c>bridge_failed</c>。
    /// 除 <see cref="OperationCanceledException"/> 外 <see cref="HandleAsync"/> 不抛。</para>
    /// </remarks>
    public sealed class ToolDebugDispatcher
    {
        private readonly IAgentSession _session;
        private readonly HashSet<string> _allowed;
        private readonly int _maxTextChars;

        /// <summary>以会话与可选配置构造（白名单复制为实例自己的 Ordinal 集合，之后不受调用方改动影响）。</summary>
        /// <param name="session">要调试的会话（绑定到具体实例；换档 / 重建会话后由宿主换一个新的 dispatcher）。</param>
        /// <param name="options">白名单与文本上限；<c>null</c> = 默认（空白名单、<c>MaxTextChars = 16000</c>）。</param>
        /// <exception cref="ArgumentNullException"><paramref name="session"/> 为 <c>null</c>。</exception>
        public ToolDebugDispatcher(IAgentSession session, ToolDebugOptions? options = null)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            options ??= new ToolDebugOptions();
            _allowed = new HashSet<string>(options.AllowedTools ?? Array.Empty<string>(), StringComparer.Ordinal);
            _maxTextChars = options.MaxTextChars;
        }

        /// <summary>处理一条调试请求并返回统一 envelope；除 <see cref="OperationCanceledException"/> 外不抛。</summary>
        /// <param name="request">请求对象：<c>id</c>（可选 string，原样回显）、<c>op</c>（必填：<c>tools</c> / <c>call</c> / <c>context</c> / <c>trace</c>）及其余按 op 的字段；
        /// <c>context</c> / <c>trace</c> 可带整数 <c>limit</c>（默认 8 / 30，钳在 0..200）。</param>
        /// <param name="ct">取消令牌；已释放的会话不会把异常抛给调用方（落 <c>bridge_failed</c>，<c>session</c> 退化为 <c>{}</c>）。</param>
        /// <returns>响应对象：<c>id, op, ok, at, elapsedMs, session</c> + <c>result</c>（成功）或 <c>error{code, message}</c>（失败）。</returns>
        public async Task<JsonObject> HandleAsync(JsonObject request, CancellationToken ct)
        {
            var started = Stopwatch.GetTimestamp();
            var id = ReadString(request, "id");
            var op = ReadString(request, "op");
            try
            {
                switch (op)
                {
                    case "tools":
                    {
                        var result = await ToolsResultAsync(ct);
                        return Success(id, op, started, result);
                    }
                    case "call":
                        return await CallAsync(request, id, op, started, ct);
                    case "context":
                    {
                        var result = await ContextResultAsync(request, ct);
                        return Success(id, op, started, result);
                    }
                    case "trace":
                    {
                        var result = TraceResult(request, ct);
                        return Success(id, op, started, result);
                    }
                    default:
                        return Error(id, op, "bad_request", "未知或缺少 op：「" + op + "」；支持 tools / call / context / trace。", ElapsedMs(started));
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                return Error(id, op, "bridge_failed", e.Message, ElapsedMs(started));
            }
        }

        // ───────────────────────── op: tools ─────────────────────────

        private async Task<JsonObject> ToolsResultAsync(CancellationToken ct)
        {
            var catalog = await _session.GetToolCatalogAsync(ct);
            var tools = new JsonArray();
            foreach (var info in catalog)
            {
                tools.Add(ToolNode(info));
            }

            var allowedTools = new List<string>(_allowed);
            allowedTools.Sort(StringComparer.Ordinal);
            return new JsonObject
            {
                ["tools"] = tools,
                ["allowedTools"] = ToJsonArray(allowedTools),
            };
        }

        private JsonObject ToolNode(ToolInfo info)
        {
            JsonNode? guidelines = null;
            if (info.PromptGuidelines is not null)
            {
                guidelines = ToJsonArray(info.PromptGuidelines);
            }

            return new JsonObject
            {
                ["name"] = info.Name,
                ["label"] = info.Label,
                ["description"] = info.Description,
                ["isActive"] = info.IsActive,
                ["allowed"] = _allowed.Contains(info.Name),
                ["runsOnMainThread"] = info.RunsOnMainThread,
                ["executionMode"] = info.ExecutionMode.ToString(),
                ["source"] = info.Source.ToString(),
                ["sourceName"] = info.SourceName,
                ["parameterSchema"] = CloneNode(info.ParameterSchema),
                ["promptSnippet"] = info.PromptSnippet,
                ["promptGuidelines"] = guidelines,
            };
        }

        // ───────────────────────── op: call ─────────────────────────

        private async Task<JsonObject> CallAsync(JsonObject request, string id, string op, long started, CancellationToken ct)
        {
            var tool = ReadString(request, "tool");
            if (tool.Length == 0)
            {
                return Error(id, op, "bad_request", "call 缺少 tool（必须是非空字符串）。", ElapsedMs(started));
            }

            // 白名单先于存在性检查：不在白名单的工具连「是否注册」都不透露。
            if (!_allowed.Contains(tool))
            {
                return Error(id, op, "tool_not_allowed", "工具「" + tool + "」不在 AllowedTools 白名单内。", ElapsedMs(started));
            }

            var catalog = await _session.GetToolCatalogAsync(ct);
            var exists = false;
            foreach (var info in catalog)
            {
                if (string.Equals(info.Name, tool, StringComparison.Ordinal))
                {
                    exists = true;
                    break;
                }
            }

            if (!exists)
            {
                return Error(id, op, "unknown_tool", "会话未注册工具「" + tool + "」。", ElapsedMs(started));
            }

            JsonObject args;
            var argsNode = request["args"];
            if (argsNode is null)
            {
                args = new JsonObject();
            }
            else if (argsNode is JsonObject argsObject)
            {
                args = argsObject;
            }
            else
            {
                return Error(id, op, "bad_request", "args 必须是 JSON 对象。", ElapsedMs(started));
            }

            AgentToolResult result;
            try
            {
                result = await _session.RunToolAsync(tool, args, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                return Error(id, op, "tool_failed", e.Message, ElapsedMs(started));
            }

            return Success(id, op, started, new JsonObject
            {
                ["isError"] = result.IsError,
                ["text"] = Truncate(ContentText(result.Content), _maxTextChars),
                ["details"] = CloneNode(result.Details),
                ["terminate"] = result.Terminate,
            });
        }

        // ───────────────────────── op: context / trace ─────────────────────────

        private async Task<JsonObject> ContextResultAsync(JsonObject request, CancellationToken ct)
        {
            var preview = await _session.BuildContextPreviewAsync(ct);
            var limit = ReadLimit(request, 8);

            var sections = new JsonArray();
            foreach (var section in preview.Sections)
            {
                sections.Add(new JsonObject
                {
                    ["name"] = section.Name,
                    ["tokens"] = section.Tokens,
                    ["isEstimated"] = section.IsEstimated,
                });
            }

            var tools = new List<string>();
            foreach (var tool in preview.Tools)
            {
                tools.Add(tool.Name);
            }

            return new JsonObject
            {
                ["systemPrompt"] = preview.SystemPrompt,
                ["sections"] = sections,
                ["tools"] = ToJsonArray(tools),
                ["messageCount"] = preview.Messages.Count,
                ["messages"] = SummarizeTail(preview.Messages, limit),
            };
        }

        private JsonObject TraceResult(JsonObject request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var all = _session.Messages;
            var limit = ReadLimit(request, 30);

            return new JsonObject
            {
                ["sessionFile"] = _session.SessionFile,
                ["messageCount"] = all.Count,
                ["messages"] = SummarizeTail(all, limit),
            };
        }

        /// <summary>读 <c>limit</c>：整数钳在 0..200；缺失 / 非数字 → <paramref name="fallback"/>（不抛）。</summary>
        private static int ReadLimit(JsonObject request, int fallback)
        {
            if (request["limit"] is not JsonValue value)
            {
                return fallback;
            }

            long raw;
            if (value.TryGetValue<int>(out var asInt))
            {
                raw = asInt;
            }
            else if (value.TryGetValue<long>(out var asLong))
            {
                raw = asLong;
            }
            else
            {
                return fallback;
            }

            if (raw < 0)
            {
                return 0;
            }

            return raw > 200 ? 200 : (int)raw;
        }

        /// <summary>取末尾 <paramref name="limit"/> 条消息摘要；<paramref name="limit"/> <c>&lt;= 0</c> 返回空数组。</summary>
        private static JsonArray SummarizeTail(IReadOnlyList<Message> messages, int limit)
        {
            var array = new JsonArray();
            if (limit <= 0)
            {
                return array;
            }

            var start = Math.Max(0, messages.Count - limit);
            for (var i = start; i < messages.Count; i++)
            {
                array.Add(SummarizeMessage(messages[i], i));
            }

            return array;
        }

        /// <summary>单条消息摘要：<c>index</c> 为在原列表中的下标，<c>text</c> 按 600 字符规则截断。</summary>
        private static JsonObject SummarizeMessage(Message message, int index)
        {
            switch (message)
            {
                case SystemMessage system:
                    return TextSummary(index, "system", Truncate(ContentText(system.Content.ToBlocks()), 600));
                case UserMessage user:
                    return TextSummary(index, "user", Truncate(ContentText(user.Content.ToBlocks()), 600));
                case AssistantMessage assistant:
                {
                    var textParts = new List<string>();
                    var toolCalls = new List<string>();
                    foreach (var block in assistant.Content)
                    {
                        if (block is TextContent text)
                        {
                            textParts.Add(text.Text);
                        }
                        else if (block is ToolCall call)
                        {
                            toolCalls.Add(call.Name);
                        }
                    }

                    var node = TextSummary(index, "assistant", Truncate(string.Join("\n", textParts), 600));
                    if (toolCalls.Count > 0)
                    {
                        node["toolCalls"] = ToJsonArray(toolCalls);
                    }

                    return node;
                }
                case ToolResultMessage result:
                    return new JsonObject
                    {
                        ["index"] = index,
                        ["role"] = "toolResult",
                        ["toolName"] = result.ToolName,
                        ["isError"] = result.IsError,
                        ["durationMs"] = result.DurationMs,
                        ["text"] = Truncate(ContentText(result.Content), 600),
                    };
                default:
                    // Message 目前只有四种派生；未知派生不抛，role 用消息自身 Role 兜底。
                    return TextSummary(index, message.Role, string.Empty);
            }
        }

        private static JsonObject TextSummary(int index, string role, string text)
        {
            return new JsonObject
            {
                ["index"] = index,
                ["role"] = role,
                ["text"] = text,
            };
        }

        // ───────────────────────── 响应 envelope 与会话快照 ─────────────────────────

        private JsonObject Success(string id, string op, long started, JsonObject result)
        {
            return new JsonObject
            {
                ["id"] = id,
                ["op"] = op,
                ["ok"] = true,
                ["at"] = DateTimeOffset.UtcNow.ToString("o"),
                ["elapsedMs"] = ElapsedMs(started),
                ["session"] = SessionNode(),
                ["result"] = result,
            };
        }

        private JsonObject Error(string id, string op, string code, string message, long elapsedMs)
        {
            return new JsonObject
            {
                ["id"] = id,
                ["op"] = op,
                ["ok"] = false,
                ["at"] = DateTimeOffset.UtcNow.ToString("o"),
                ["elapsedMs"] = elapsedMs,
                ["session"] = SessionNode(),
                ["error"] = new JsonObject
                {
                    ["code"] = code,
                    ["message"] = message,
                },
            };
        }

        /// <summary>会话快照块；整体 try/catch——读不到（如会话已释放）时退化为空对象，不让错误响应再失败。</summary>
        private JsonObject SessionNode()
        {
            try
            {
                var status = _session.Status;
                return new JsonObject
                {
                    ["sessionId"] = _session.SessionId,
                    ["sessionFile"] = _session.SessionFile,
                    ["sessionKey"] = status.SessionKey,
                    ["phase"] = status.Phase.ToString(),
                    ["activeTools"] = ToJsonArray(status.ActiveToolNames),
                };
            }
            catch
            {
                return new JsonObject();
            }
        }

        // ───────────────────────── 纯函数工具 ─────────────────────────

        private static string ReadString(JsonObject? request, string key)
        {
            if (request is null)
            {
                return string.Empty;
            }

            return request[key] is JsonValue value && value.TryGetValue<string>(out var text) && text is not null
                ? text.Trim()
                : string.Empty;
        }

        private static long ElapsedMs(long started)
        {
            if (started == 0)
            {
                return 0;
            }

            return (Stopwatch.GetTimestamp() - started) * 1000 / Stopwatch.Frequency;
        }

        /// <summary>只拼 <see cref="TextContent"/> 的文本，多块以 <c>\n</c> 连接。</summary>
        private static string ContentText(IReadOnlyList<ContentBlock>? content)
        {
            if (content is null)
            {
                return string.Empty;
            }

            var parts = new List<string>();
            foreach (var block in content)
            {
                if (block is TextContent text)
                {
                    parts.Add(text.Text);
                }
            }

            return string.Join("\n", parts);
        }

        /// <summary>文本截断：<paramref name="max"/> 为 <c>&lt;= 0</c> 或不超限时原样；否则截到上限并附「已截断」尾巴。</summary>
        private static string Truncate(string text, int max)
        {
            if (max <= 0 || text.Length <= max)
            {
                return text;
            }

            return text.Substring(0, max) + "\n…（已截断：共 " + text.Length + " 字符）";
        }

        /// <summary>深拷贝一个 JSON 节点（<c>null</c> 仍为 <c>null</c>）：避免把目录 schema / 工具 details 的活引用挂进响应。</summary>
        private static JsonNode? CloneNode(JsonNode? node)
        {
            return node is null ? null : JsonNode.Parse(node.ToJsonString());
        }

        private static JsonArray ToJsonArray(IEnumerable<string> values)
        {
            var array = new JsonArray();
            foreach (var value in values)
            {
                array.Add(value);
            }

            return array;
        }
    }
}
