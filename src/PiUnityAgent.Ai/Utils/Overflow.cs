using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Ai.Utils;

/// <summary>
/// 上下文溢出识别。对应 pi <c>utils/overflow.ts</c>：按各 provider 的错误文案识别输入超窗，
/// 并覆盖「静默溢出」与「length 截断溢出」两种非报错形态。
/// 判定为溢出意味着重试必然失败，调用方应转为压缩会话而不是重试。
/// </summary>
public static class Overflow
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 各 provider 的超窗错误文案。对应 TS <c>OVERFLOW_PATTERNS</c>（28 条）。
    /// </summary>
    private static readonly Regex[] OverflowPatterns =
    [
        new(@"prompt (?:is )?too long", RegexOptions.IgnoreCase, MatchTimeout), // Anthropic / z.ai
        new(@"prompt exceeds max length", RegexOptions.IgnoreCase, MatchTimeout), // z.ai CN
        // Anthropic 413 的字节超限错误码。词边界防止误匹配更长的标识符
        // （如 my_request_too_large_helper）；普通 /request_too_large/i 会命中它们。
        new(@"(?<![a-z0-9_])request_too_large(?![a-z0-9_])", RegexOptions.IgnoreCase, MatchTimeout),
        new(@"decoded body exceeds \d+ bytes", RegexOptions.IgnoreCase, MatchTimeout), // OpenCode Go 字节超限
        new(@"input is too long for requested model", RegexOptions.IgnoreCase, MatchTimeout), // Bedrock
        new(@"exceeds the context window", RegexOptions.IgnoreCase, MatchTimeout), // OpenAI
        new(@"exceeds (?:the )?(?:model'?s )?maximum context length(?: of [\d,]+ tokens?|\s*\([\d,]+\))",
            RegexOptions.IgnoreCase, MatchTimeout), // OpenAI 兼容代理（LiteLLM）
        new(@"context window exceeded", RegexOptions.IgnoreCase, MatchTimeout), // LiteLLM 预检
        new(@"input token count.*exceeds the maximum", RegexOptions.IgnoreCase, MatchTimeout), // Google
        new(@"maximum prompt length is \d+", RegexOptions.IgnoreCase, MatchTimeout), // xAI
        new(@"reduce the length of the messages", RegexOptions.IgnoreCase, MatchTimeout), // Groq
        new(@"maximum context length is \d+ tokens", RegexOptions.IgnoreCase, MatchTimeout), // OpenRouter
        new(@"exceeds (?:the )?maximum allowed input length of [\d,]+ tokens?", RegexOptions.IgnoreCase, MatchTimeout), // OpenRouter/Poolside
        new(@"input \(\d+ tokens\) is longer than the model'?s context length \(\d+ tokens\)",
            RegexOptions.IgnoreCase, MatchTimeout), // Together AI
        new(@"exceeds the limit of \d+", RegexOptions.IgnoreCase, MatchTimeout), // GitHub Copilot
        new(@"exceeds the available context size", RegexOptions.IgnoreCase, MatchTimeout), // llama.cpp
        new(@"greater than the context length", RegexOptions.IgnoreCase, MatchTimeout), // LM Studio
        new(@"context window exceeds limit", RegexOptions.IgnoreCase, MatchTimeout), // MiniMax
        new(@"exceeded model token limit", RegexOptions.IgnoreCase, MatchTimeout), // Kimi For Coding
        new(@"too large for model with \d+ maximum context length", RegexOptions.IgnoreCase, MatchTimeout), // Mistral
        new(@"prompt has [\d,]+ tokens?, but the configured context size is [\d,]+ tokens?",
            RegexOptions.IgnoreCase, MatchTimeout), // DS4
        new(@"model_context_window_exceeded", RegexOptions.IgnoreCase, MatchTimeout), // z.ai finish_reason
        new(@"prompt too long; exceeded (?:max )?context length", RegexOptions.IgnoreCase, MatchTimeout), // Ollama
        new(@"range of input length should be", RegexOptions.IgnoreCase, MatchTimeout), // DashScope/Qwen
        new(@"context[_ ]length[_ ]exceeded", RegexOptions.IgnoreCase, MatchTimeout), // 通用兜底
        new(@"too many tokens", RegexOptions.IgnoreCase, MatchTimeout), // 通用兜底
        new(@"token limit exceeded", RegexOptions.IgnoreCase, MatchTimeout), // 通用兜底
        // HTTP 413 表示请求体超过 provider 的字节上限，与 provider 和响应正文无关。
        // 只匹配原始 SDK 错误与 provider 错误前缀，不匹配正文里提到的状态码。
        new(@"^(?:[A-Za-z0-9_ -]+ API error \(413\):|413(?:\s|:|$))", RegexOptions.IgnoreCase, MatchTimeout),
    ];

    /// <summary>Cerebras 无 body 的 400/413 超窗。对应 TS <c>CEREBRAS_BODYLESS_OVERFLOW_PATTERN</c>。</summary>
    private static readonly Regex CerebrasBodylessOverflowPattern =
        new(@"^4(?:00|13)\s*(?:status code)?\s*\(no body\)", RegexOptions.IgnoreCase, MatchTimeout);

    /// <summary>
    /// 非溢出错误（限流/服务不可用）。命中的消息即便同时匹配溢出文案也排除：
    /// Bedrock 的 ThrottlingException 文案「Too many tokens, please wait」会命中 /too many tokens/i。
    /// 对应 TS <c>NON_OVERFLOW_PATTERNS</c>。
    /// </summary>
    private static readonly Regex[] NonOverflowPatterns =
    [
        new(@"^(Throttling error|Service unavailable):", RegexOptions.IgnoreCase, MatchTimeout), // Bedrock
        new(@"rate limit", RegexOptions.IgnoreCase, MatchTimeout),
        new(@"too many requests", RegexOptions.IgnoreCase, MatchTimeout),
    ];

    /// <summary>
    /// 仅按错误文案判断是否上下文溢出（无 provider、无 usage 信息）。
    /// 与 <see cref="IsContextOverflow(AssistantMessage, long?)"/> 的形态 1 共用同一实现。
    /// </summary>
    public static bool IsContextOverflow(string errorMessage)
        => IsOverflowError(errorMessage, includeCerebrasBodyless: true);

    /// <summary>
    /// 消息是否代表上下文溢出。对应 TS <c>isContextOverflow</c>：三种形态——
    /// ①错误文案命中；②静默溢出（stop 但 input + cacheRead 超窗）；
    /// ③length 截断溢出（Xiaomi MiMo 风格：length + output=0 且输入填满窗口）。
    /// </summary>
    public static bool IsContextOverflow(AssistantMessage message, long? contextWindow = null)
    {
        // 形态 1：错误文案。Cerebras 的无 body 形态只在该 provider 下成立。
        if (message is not null
            && message.StopReason == StopReason.Error
            && !string.IsNullOrEmpty(message.ErrorMessage))
        {
            var isCerebras = string.Equals(message.Provider, "cerebras", StringComparison.OrdinalIgnoreCase);
            if (IsOverflowError(message.ErrorMessage!, includeCerebrasBodyless: isCerebras))
            {
                return true;
            }
        }

        if (message is null) return false;

        var inputTokens = (long)(message.Usage?.Input ?? 0) + (message.Usage?.CacheRead ?? 0);

        // 形态 2：静默溢出（成功但输入超窗）。
        if (contextWindow is > 0 && message.StopReason == StopReason.Stop && inputTokens > contextWindow.Value)
        {
            return true;
        }

        // 形态 3：length 截断溢出（输入填满窗口、无输出余量）。
        if (contextWindow is > 0
            && message.StopReason == StopReason.Length
            && (message.Usage?.Output ?? 0) == 0
            && inputTokens >= contextWindow.Value * 0.99)
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// length 停止是否低于调用方或模型期望的输出上限（可能由上下文压力或 provider 截断导致，
    /// 调用方可做一次有界的压缩重试）。<paramref name="desiredMaxOutput"/> 必须是
    /// 任何上下文收敛之前的原始上限。对应 TS <c>isRecoverableLength</c>。
    /// </summary>
    public static bool IsRecoverableLength(AssistantMessage message, long desiredMaxOutput)
        => message is not null
            && message.StopReason == StopReason.Length
            && desiredMaxOutput > 0
            && (message.Usage?.Output ?? 0) < desiredMaxOutput;

    /// <summary>供测试使用的溢出模式表。对应 TS <c>getOverflowPatterns</c>。</summary>
    public static IReadOnlyList<Regex> GetOverflowPatterns() => OverflowPatterns;

    /// <summary>形态 1 的唯一实现：先排除非溢出文案，再匹配溢出表（可选 Cerebras 无 body）。</summary>
    private static bool IsOverflowError(string? errorMessage, bool includeCerebrasBodyless)
    {
        if (string.IsNullOrEmpty(errorMessage)) return false;

        foreach (var pattern in NonOverflowPatterns)
        {
            if (pattern.IsMatch(errorMessage!)) return false;
        }

        foreach (var pattern in OverflowPatterns)
        {
            if (pattern.IsMatch(errorMessage!)) return true;
        }

        return includeCerebrasBodyless && CerebrasBodylessOverflowPattern.IsMatch(errorMessage!);
    }
}
