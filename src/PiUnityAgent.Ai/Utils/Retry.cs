using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Ai.Utils;

/// <summary>pi retry.ts: 有界重试策略；maxRetries 不含首次调用。</summary>
public sealed record RetryPolicy
{
    public bool Enabled { get; init; }
    public int MaxRetries { get; init; }
    public int BaseDelayMs { get; init; }
    public int? MaxAgentDelayMs { get; init; }
}

/// <summary>pi retry.ts RetryCallbacks；回调允许 async（Task）。</summary>
public sealed record RetryCallbacks
{
    public Func<int, int, int, string, Task>? OnRetryScheduled { get; init; }
    public Func<Task>? OnRetryAttemptStart { get; init; }
    public Func<bool, int, string?, Task>? OnRetryFinished { get; init; }
}

public static class Retry
{
    public const int DefaultMaxAgentRetryDelayMs = 60_000;

    // 与 Utils/Overflow.cs 一致：灾难性回溯的报文不能把判定卡死，超时按「不重试」处理。
    internal static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    // pi retry.ts:7-35：配额/计费/订阅限制——重试也不会成功，必须快速失败。
    internal static readonly string[] NonRetryablePatterns =
    {
        "GoUsageLimitError",
        "FreeUsageLimitError",
        "Monthly usage limit reached",
        "available balance",
        "insufficient_quota",
        "out of budget",
        "quota exceeded",
        "billing",
        "subscription_sharing_usage_limit_exceeded",
        "subscription_sharing_workplace_individual_usage_limit_exceeded",
        "\"code\"\\s*:\\s*\"?1308(?![0-9])",
        // 上下文溢出（见 Utils/Overflow.cs）是永久错误。OpenCode Go 的超窗报文里带
        // "Upstream request failed"，会命中重试表；此处按具体溢出短语先行排除。
        "decoded body exceeds \\d+ bytes",
    };

    // pi retry.ts:37-125：瞬态 provider/传输错误。
    internal static readonly string[] RetryablePatterns =
    {
        "overloaded",
        "server_busy",
        "servers are currently busy",
        "currently experiencing high demand",
        "model is at capacity",
        // sference 队列超时："waited 73.4s in queue, reaching this model's admission ceiling of 60s"。
        "admission ceiling",
        "rate.?limit",
        "too many requests",
        // formatBedrockError 给 ThrottlingException 用的前缀。
        "^throttling error:",
        // OpenAI 429 slow_down（Codex）与阿里 Qwen 的限流措辞。
        "rate increased too quickly",
        // 520/524/525 是 Cloudflare 的：未知错误、超时、以及边缘到源站 TLS 握手失败
        // （通常发生在源站重启期间，重试可成功）。状态码不得是更长单词/数字的一部分。
        "(?<![a-z0-9])(?:429|500|502|503|504|520|524|525)(?![a-z0-9])",
        "service.?(?:is.?)?(?:temporarily.?)?unavailable",
        // 网关措辞："The provider is temporarily unavailable. Retry shortly."；
        // "temporarily" 是必需的——光秃秃的 "provider unavailable" 往往是长期路由错误。
        "provider.?(?:is.?)?temporarily.?unavailable",
        "server.?error",
        "internal.?error",
        "provider.?returned.?(?:an.?)?error",
        // Anthropic 内部错误：流前以 500、流中以无状态事件发出，形如
        // {"type":"error","error":{"type":"api_error",...}}；复制该格式的网关也用它报上游失败。
        "\"type\"\\s*:\\s*\"api_error\"",
        "exceeded request buffer limit while retrying upstream",
        "unable to forward upstream",
        "upstream.?request.?failed",
        // pi retry.ts:83-84：upstream_error: upstream SSE stream failed（与上一条不同报文）。
        "upstream.?sse.?stream.?failed",
        "upstream_stream_read_error",
        "stream was interrupted",
        "http/?2 stream failed",
        "network.?error",
        "connection.?error",
        "connection.?refused",
        "connection.?lost",
        // 网关的流中断："Connection closed."。
        "connection.?closed",
        "other side closed",
        "fetch failed",
        "request to \\S+ failed, reason:",
        "getaddrinfo",
        // 裸 Node socket 错误码："read ECONNRESET"、"write EPIPE"、"connect ETIMEDOUT 1.2.3.4:443"。
        // 错误码不得是更长标识符的一部分。
        "(?<![a-z0-9_])(?:ECONNRESET|ECONNABORTED|ECONNREFUSED|ETIMEDOUT|EPIPE)(?![a-z0-9_])",
        "connection reset by peer",
        "ENOTFOUND",
        "EAI_AGAIN",
        "upstream.?connect",
        "reset before headers",
        "socket hang up",
        "socket connection was closed",
        "timed? out",
        "timeout",
        "terminated",
        "websocket.?closed",
        "websocket.?error",
        // Codex 60 分钟 WebSocket 寿命上限：code websocket_connection_limit_reached 或
        // "Responses websocket connection limit reached"；重试会开新连接。
        "websocket.?connection.?limit.?reached",
        "ended without",
        "stream ended before message_stop",
        "stream ended before a terminal response event",
        "http2 request did not get a response",
        // OpenAI 兼容流以 finish_reason "error" 结束（OpenRouter 在上游失败时如此）。
        "provider finish_reason: error",
        // Mistral 对瞬时服务器故障发的 finish_reason "error"。
        "provider stopped with: error",
        // pi retry.ts:138：Gemini 原生适配器把瞬时的 MALFORMED_RESPONSE stop 格式化成这条文案。
        "provider stopped with: malformed_response",
        // OpenRouter："Provider returned an empty response"，以及上游放弃时的包装措辞
        // "Upstream error from Relace: The model stopped before completing the response."。
        "returned an empty response",
        "stopped before completing the response",
        "stream disconnected before completion",
        // Magpie 网关转发的 Anthropic 流中断："… stream from Anthropic was cut short after the reply had begun"。
        "cut short after the reply had begun",
        // 网关以无状态 SSE event: error 帧转发的流中失败。
        "ended the response before it was complete",
        "connection to the provider was reset",
        "reported a failure while generating the response",
        "pending stream has been canceled",
        "retry delay",
        "you can retry your request",
        "try your request again",
        "please retry your request",
        // recursive："Unable to process request. Repeat the request later."
        "repeat the request later",
        "ResourceExhausted",
        "subscription_sharing_usage_unavailable",
        "subscription_sharing_user_unavailable",
    };

    private static readonly Regex NonRetryablePattern = Build(NonRetryablePatterns);
    private static readonly Regex RetryablePattern = Build(RetryablePatterns);

    public static int RetryDelayMs(int baseDelayMs, int? maxAgentDelayMs, int attempt)
    {
        var exponent = Math.Max(0, attempt - 1);
        var computed = Math.Max(0, baseDelayMs) * Math.Pow(2, exponent);
        var safe = double.IsInfinity(computed) || computed > int.MaxValue
            ? int.MaxValue
            : (int)Math.Round(computed);
        // JS setTimeout 对负延迟自动钳 0；.NET Task.Delay(< -1) 抛异常、-1 是无限等待，
        // 所以负 cap 必须钳成 0，不能透传。
        var cap = Math.Max(0, maxAgentDelayMs ?? DefaultMaxAgentRetryDelayMs);
        return Math.Min(safe, cap);
    }

    public static int RetryDelayMs(RetryPolicy policy, int attempt)
        => RetryDelayMs(policy.BaseDelayMs, policy.MaxAgentDelayMs, attempt);

    public static bool IsRetryableAssistantError(AssistantMessage message)
        => IsRetryableAssistantError(message, NonRetryablePattern, RetryablePattern);

    internal static bool IsRetryableAssistantError(
        AssistantMessage message, Regex nonRetryable, Regex retryable)
    {
        if (message.StopReason != StopReason.Error
            || string.IsNullOrEmpty(message.ErrorMessage))
        {
            return false;
        }

        try
        {
            if (nonRetryable.IsMatch(message.ErrorMessage)) return false;
            return retryable.IsMatch(message.ErrorMessage);
        }
        catch (RegexMatchTimeoutException)
        {
            // 判不出来 → 不重试（安全的一侧）。
            return false;
        }
    }

    public static async Task<AssistantMessage> RetryAssistantCall(
        Func<Task<AssistantMessage>> produce,
        RetryPolicy? policy,
        CancellationToken signal,
        RetryCallbacks? callbacks = null)
    {
        var maxAttempts = policy?.Enabled == true ? policy.MaxRetries : 0;
        var attempt = 0;
        var lastRetryAttempt = 0;
        var lastRetryError = string.Empty;
        var retried = false;

        while (true)
        {
            var response = await produce().ConfigureAwait(false);

            if (response.StopReason == StopReason.Aborted)
            {
                if (retried && callbacks?.OnRetryFinished is not null)
                {
                    await callbacks.OnRetryFinished(false, lastRetryAttempt, null)
                        .ConfigureAwait(false);
                }
                return response;
            }

            if (response.StopReason != StopReason.Error)
            {
                if (retried && callbacks?.OnRetryFinished is not null)
                {
                    await callbacks.OnRetryFinished(true, lastRetryAttempt, null)
                        .ConfigureAwait(false);
                }
                return response;
            }

            if (attempt >= maxAttempts || !IsRetryableAssistantError(response))
            {
                if (retried && callbacks?.OnRetryFinished is not null)
                {
                    await callbacks.OnRetryFinished(
                        false,
                        lastRetryAttempt,
                        response.ErrorMessage).ConfigureAwait(false);
                }
                return response;
            }

            attempt++;
            retried = true;
            lastRetryAttempt = attempt;
            lastRetryError = string.IsNullOrEmpty(response.ErrorMessage)
                ? "Unknown error"
                : response.ErrorMessage;
            var delayMs = RetryDelayMs(policy!, attempt);

            if (callbacks?.OnRetryScheduled is not null)
            {
                await callbacks.OnRetryScheduled(
                    attempt,
                    maxAttempts,
                    delayMs,
                    lastRetryError).ConfigureAwait(false);
            }

            try
            {
                await Task.Delay(delayMs, signal).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (callbacks?.OnRetryFinished is not null)
                {
                    await callbacks.OnRetryFinished(false, attempt, lastRetryError)
                        .ConfigureAwait(false);
                }
                return response with
                {
                    StopReason = StopReason.Aborted,
                    ErrorMessage = null,
                };
            }

            if (callbacks?.OnRetryAttemptStart is not null)
            {
                await callbacks.OnRetryAttemptStart().ConfigureAwait(false);
            }
        }
    }

    internal static Regex Build(IReadOnlyList<string> patterns, TimeSpan? timeout = null)
        => new Regex(
            string.Join("|", patterns),
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            timeout ?? MatchTimeout);
}
