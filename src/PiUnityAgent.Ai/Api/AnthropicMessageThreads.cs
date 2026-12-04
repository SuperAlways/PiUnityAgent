using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Ai.Api;

/// <summary>
/// Anthropic 消息线程（上游 1.5.1 #11545）：服务端保存会话，后续请求可从上一条回复续接、只发新增消息。
/// 端口仍构建完整请求；<see cref="PrepareThreadRequest"/> 与本会话上一次请求的前缀比较，未变化时改成
/// <c>thread:continue</c> 并裁掉前缀；被拒/前缀变化时退回 <c>thread:create</c> 或不带 thread 的正常请求。
/// 对应 TS <c>anthropic-messages.ts</c> 的 setThreadState / hashThreadPrefix / createThreadRequest /
/// prepareThreadRequest / getThreadErrorCode / sendThreadRequest / recordThreadReply。
/// </summary>
internal static class AnthropicMessageThreads
{
    public const string Beta = "message-threads-2026-08-12";

    /// <summary>状态表容量上限（按 sessionId 淘汰最旧项，防止长期运行无界增长）。</summary>
    private const int MaxStateEntries = 10_000;

    /// <summary>回复后下一次请求可续接的位置。</summary>
    private sealed record ThreadEntry(int PrefixCount, string PrefixHash, string ReplyId);

    /// <summary>一次线程请求：会话 id 与要发出的请求体。</summary>
    public sealed record PreparedThreadRequest(string SessionId, JsonObject Body);

    private static readonly string[] NewThreadErrors =
    {
        "thread_not_found",
        "thread_already_continued",
        "thread_continue_in_flight",
        "thread_fingerprint_mismatch",
    };

    private static readonly object Gate = new();

    // value == null 表示该会话已被端点拒绝线程（"off"）。
    private static readonly Dictionary<string, ThreadEntry?> States = new(StringComparer.Ordinal);
    private static readonly LinkedList<string> Order = new();
    private static readonly Dictionary<string, LinkedListNode<string>> Nodes = new(StringComparer.Ordinal);

    /// <summary>
    /// 原子地取出并消费一个会话状态：取值与删除在同一个锁内完成，同 session 的并发请求只有一路能拿到续接资格
    /// （「每条回复只能续接一次」——JS 单线程里的删除是隐式原子的，这里必须显式合成一步）。
    /// 返回 false 表示该会话没有记录，调用方应从头 create；返回 true 且 <paramref name="state"/> 为 null 表示
    /// 会话已被端点标记 "off"，调用方必须走不带 thread 的普通请求（哨兵保留，后续调用依旧关闭）。
    /// </summary>
    private static bool TryConsume(string sessionId, out ThreadEntry? state)
    {
        lock (Gate)
        {
            if (!States.TryGetValue(sessionId, out state)) return false;
            if (state is null) return true; // "off"：不消费哨兵，保持关闭
            if (Nodes.Remove(sessionId, out var node)) Order.Remove(node);
            States.Remove(sessionId);
            return true;
        }
    }

    private static void Set(string sessionId, ThreadEntry? value)
    {
        lock (Gate)
        {
            // 重新插入以维持「最旧在前」的插入序，便于容量淘汰。
            if (Nodes.Remove(sessionId, out var old)) Order.Remove(old);
            var node = Order.AddLast(sessionId);
            Nodes[sessionId] = node;
            States[sessionId] = value;
            while (Order.Count > MaxStateEntries)
            {
                var oldest = Order.First!;
                Order.RemoveFirst();
                Nodes.Remove(oldest.Value);
                States.Remove(oldest.Value);
            }
        }
    }

    /// <summary>
    /// 是否默认对直连 Anthropic 端点启用消息线程（可由 compat.supportsMessageThreads 覆盖）。
    /// 只按端点判断，不看 provider id：网关复用 <c>api.anthropic.com</c> 且能转发
    /// <c>thread</c> 字段时同样安全，而带 anthropic id 的自建网关并不保证转发（#11987）。
    /// </summary>
    public static bool IsEnabledByDefault(Model model)
        => model.BaseUrl.Contains("api.anthropic.com", StringComparison.Ordinal);

    /// <summary>
    /// 线程续接所依赖内容的短哈希：必须在一个线程内保持不变的设置，加上服务端已持有的消息。
    /// 归一化会去掉 cache_control 标记、把字符串 content 折成 [{type:text,text}]，使「同一含义」的消息哈希一致。
    /// 对应 TS <c>hashThreadPrefix</c>。
    /// </summary>
    public static string HashThreadPrefix(Model model, JsonObject parameters, JsonArray messages)
    {
        var settings = new JsonArray();
        foreach (var key in new[]
                 {
                     "model", "system", "tools", "thinking", "output_config", "tool_choice", "betas", "fallbacks",
                 })
        {
            settings.Add(parameters[key]?.DeepClone());
        }

        var settingsPart = new JsonArray
        {
            model.Provider,
            model.BaseUrl,
            settings,
            NormalizeForHash(messages),
        };
        return ShortHash(settingsPart.ToJsonString());
    }

    /// <summary>JSON.stringify 的 replacer：去 cache_control；字符串 content → [{type:"text",text}]。</summary>
    private static JsonNode? NormalizeForHash(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                return NormalizeObject(obj);
            case JsonArray arr:
            {
                var normalized = new JsonArray();
                foreach (var item in arr) normalized.Add(NormalizeForHash(item));
                return normalized;
            }
            default:
                return node?.DeepClone();
        }
    }

    private static JsonObject NormalizeObject(JsonObject obj)
    {
        var result = new JsonObject();
        foreach (var entry in obj)
        {
            if (entry.Key == "cache_control") continue;
            if (entry.Key == "content"
                && entry.Value is JsonValue textValue
                && textValue.TryGetValue<string>(out var text))
            {
                result[entry.Key] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text });
            }
            else
            {
                result[entry.Key] = NormalizeForHash(entry.Value);
            }
        }

        return result;
    }

    /// <summary>从头创建线程。</summary>
    public static PreparedThreadRequest CreateThreadRequest(string sessionId, JsonObject parameters)
    {
        var body = (JsonObject)parameters.DeepClone();
        body["thread"] = new JsonObject { ["type"] = "create" };
        return new PreparedThreadRequest(sessionId, body);
    }

    /// <summary>
    /// 准备线程请求：会话被端点拒绝过（"off"）返回 null；前缀未变且消息变多时改成 continue 并裁掉前缀，
    /// 否则从头 create。每条回复只能续接一次：状态在 <see cref="TryConsume"/> 里「取值 + 删除」一次加锁完成，
    /// 同 session 的并发请求只可能有一路发出 continue，另一路退回 create。对应 TS <c>prepareThreadRequest</c>。
    /// </summary>
    public static PreparedThreadRequest? PrepareThreadRequest(Model model, string sessionId, JsonObject parameters)
    {
        if (TryConsume(sessionId, out var state))
        {
            if (state is null) return null; // "off"：哨兵保留，该会话永远不再走 thread
            var messages = parameters["messages"] as JsonArray;
            if (messages is not null && messages.Count > state.PrefixCount)
            {
                var prefix = new JsonArray(messages.Take(state.PrefixCount).Select(m => m?.DeepClone()).ToArray());
                if (HashThreadPrefix(model, parameters, prefix) == state.PrefixHash)
                {
                    var body = (JsonObject)parameters.DeepClone();
                    body.Remove("system");
                    body.Remove("tools");
                    body["messages"] = new JsonArray(
                        messages.Skip(state.PrefixCount).Select(m => m?.DeepClone()).ToArray());
                    body["thread"] = new JsonObject
                    {
                        ["type"] = "continue",
                        ["previous_message_id"] = state.ReplyId,
                    };
                    return new PreparedThreadRequest(sessionId, body);
                }
            }
        }

        return CreateThreadRequest(sessionId, parameters);
    }

    /// <summary>线程拒绝响应体里的 error.details.error_code。对应 TS <c>getThreadErrorCode</c>。</summary>
    public static string? GetThreadErrorCode(FetchException error)
    {
        try
        {
            return error.ErrorBody is { Length: > 0 } body
                ? JsonNode.Parse(body)?["error"]?["details"]?["error_code"]?.GetValue<string>()
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>可用「新线程」修复的拒绝码。</summary>
    public static bool ShouldStartNewThread(string? code)
        => code is not null && NewThreadErrors.Contains(code, StringComparer.Ordinal);

    /// <summary>端点不支持 thread 字段：显式 unsupported，或 400 且文案提到 thread 但没有 error_code。</summary>
    public static bool ThreadsUnsupported(FetchException error, string? code)
        => code == "thread_unsupported_request"
           || (code is null && error.StatusCode == 400
               && error.Message.Contains("thread", StringComparison.OrdinalIgnoreCase));

    /// <summary>把会话标记为 "off"（端点不支持线程），后续请求不再尝试续接。</summary>
    public static void SetOff(string sessionId) => Set(sessionId, null);

    /// <summary>
    /// 发送线程请求：仅线程相关拒绝会被吞掉并以「新线程」或「不带 thread 的正常请求」重发一次；
    /// 其它错误（提示过长、strict 工具超限等）原样抛出，交给外层的 strict 工具降级逻辑。对应 TS <c>sendThreadRequest</c>。
    /// </summary>
    public static async Task<(IFetchResponse Response, PreparedThreadRequest? Thread)> SendThreadRequestAsync(
        PreparedThreadRequest thread,
        JsonObject parameters,
        Func<JsonObject, Task<IFetchResponse>> send,
        Action<AssistantMessageDiagnostic> addDiagnostic,
        CancellationToken signal)
    {
        try
        {
            return (await send(thread.Body).ConfigureAwait(false), thread);
        }
        catch (FetchException error) when (!signal.IsCancellationRequested)
        {
            var errorCode = GetThreadErrorCode(error);
            var startNewThread = ShouldStartNewThread(errorCode);
            var threadsUnsupported = ThreadsUnsupported(error, errorCode);
            if (!startNewThread && !threadsUnsupported) throw;

            addDiagnostic(new AssistantMessageDiagnostic
            {
                Type = "anthropic_thread_fallback",
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Error = new DiagnosticErrorInfo { Message = error.Message },
                Details = new JsonObject
                {
                    ["reason"] = errorCode ?? (error.StatusCode ?? 0).ToString(CultureInfo.InvariantCulture),
                },
            });

            if (startNewThread)
            {
                var created = CreateThreadRequest(thread.SessionId, parameters);
                return (await send(created.Body).ConfigureAwait(false), created);
            }

            // 带 threads beta 但不带 thread 字段的请求就是普通请求；端点不支持，关闭该会话的线程。
            var response = await send(parameters).ConfigureAwait(false);
            SetOff(thread.SessionId);
            return (response, null);
        }
    }

    /// <summary>
    /// 成功后记录下一次可续接的位置：把回复转换成下一次请求会用的形状，取 assistant 消息，
    /// 拼到本次请求消息末尾作为前缀。fallback 模型回答的回复服务端不保存，不记录。对应 TS <c>recordThreadReply</c>。
    /// </summary>
    public static void RecordThreadReply(
        Model model,
        PreparedThreadRequest thread,
        JsonObject parameters,
        AssistantMessage output,
        bool isOAuth,
        bool allowEmptySignature,
        string? managedProvider)
    {
        if (output.ResponseId is null || output.ResponseModel is not null) return;
        var reply = AnthropicMessages.ConvertReplyForThread(
            output, model, isOAuth, allowEmptySignature, managedProvider);
        if (parameters["messages"] is not JsonArray original) return;
        var prefix = new JsonArray(original.Select(m => m?.DeepClone()).ToArray());
        foreach (var message in reply) prefix.Add(message?.DeepClone());
        Set(thread.SessionId, new ThreadEntry(
            prefix.Count,
            HashThreadPrefix(model, parameters, prefix),
            output.ResponseId));
    }

    /// <summary>
    /// 确定性短哈希。对应 TS <c>shortHash</c>（utils/hash.ts）——JS Math.imul 32 位语义。
    /// 本仓库没有 <c>Utils/Hash.cs</c>，只把这一个函数内联在这里。
    /// </summary>
    private static string ShortHash(string str)
    {
        static uint Imul(uint a, uint b) => a * b; // uint 运算天然按 32 位截断

        uint h1 = 0xdeadbeef;
        uint h2 = 0x41c6ce57;
        foreach (var ch in str)
        {
            var c = (uint)ch;
            h1 = Imul(h1 ^ c, 2654435761);
            h2 = Imul(h2 ^ c, 1597334677);
        }

        h1 = Imul(h1 ^ (h1 >> 16), 2246822507) ^ Imul(h2 ^ (h2 >> 13), 3266489909);
        h2 = Imul(h2 ^ (h2 >> 16), 2246822507) ^ Imul(h1 ^ (h1 >> 13), 3266489909);
        return ToBase36(h2) + ToBase36(h1);
    }

    /// <summary>无符号 32 位整数的 36 进制小写表示（对应 JS Number.prototype.toString(36)）。</summary>
    private static string ToBase36(uint value)
    {
        const string digits = "0123456789abcdefghijklmnopqrstuvwxyz";
        if (value == 0) return "0";
        var chars = new List<char>();
        while (value > 0)
        {
            chars.Add(digits[(int)(value % 36)]);
            value /= 36;
        }

        chars.Reverse();
        return new string(chars.ToArray());
    }
}
