using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Ai.Utils;

/// <summary>
/// 一次预热的去向：继续预热（<see cref="Warm"/>）或停止预热直到下一次真实请求（<see cref="Stop"/>）。
/// 对应 pi <c>cache-warming.ts:7</c> 的 <c>CacheWarmingAction = "warm" | "stop"</c>。
/// </summary>
public static class CacheWarmingAction
{
    public const string Warm = "warm";
    public const string Stop = "stop";
}

/// <summary>
/// <see cref="Streaming"/>：发出请求的那个 run 还没结束；<see cref="Idle"/>：run 已经结束。
/// 对应 pi <c>cache-warming.ts:10</c> 的 <c>CacheWarmingPhase = "streaming" | "idle"</c>。
/// </summary>
public static class CacheWarmingPhase
{
    public const string Streaming = "streaming";
    public const string Idle = "idle";
}

/// <summary>
/// 一次「续不续」的完整分析。对应 pi <c>cache-warming.ts:12-28</c> 的 <c>CacheWarmingDecision</c>。
/// </summary>
public sealed record CacheWarmingDecision
{
    /// <summary>做这次判断时所处的阶段（<see cref="CacheWarmingPhase"/>）。</summary>
    public string Phase { get; init; } = CacheWarmingPhase.Streaming;

    /// <summary>这次预热的价钱：prompt 的一次 cache read 加一个输出 token。</summary>
    public double WarmCost { get; init; }

    /// <summary>缓存条目丢了之后，下一次真实请求要多付的价钱。</summary>
    public double MissCost { get; init; }

    /// <summary>预计在条目过期前会来一次真实请求的概率。</summary>
    public double ContinuationProbability { get; init; }

    /// <summary><c>ContinuationProbability * MissCost - WarmCost</c>。</summary>
    public double ExpectedSavings { get; init; }

    /// <summary>prompt 规模、模型价格未知，或该模型不可重放时为 false。</summary>
    public bool EconomicsAvailable { get; init; }

    /// <summary>期望节省不小于 <see cref="CacheWarming.MinimumExpectedSavings"/> 时为 <c>"warm"</c>。</summary>
    public string Action { get; init; } = CacheWarmingAction.Stop;
}

/// <summary>
/// 提示缓存预热策略（对应 pi <c>packages/ai/src/cache-warming.ts</c>）：到点时该不该续、请求能不能重放、
/// 续这一次划不划算。宿主自己负责排程，这个模块只负责数字——预热的本质是**花钱续命**，
/// 所以这里每一个常量都是「多少钱」的问题。
/// </summary>
public static class CacheWarming
{
    /// <summary>流式预热绝不越过「发起它的那次真实请求」之后的这个时长（<c>cache-warming.ts:31</c>）。</summary>
    public const long MaxAgeMs = 60 * 60_000;

    /// <summary>
    /// 空闲预热用更短的窗口（<c>cache-warming.ts:34</c>）：窗口越长，「期间会来请求」的估计越不可信。
    /// </summary>
    public const long MaxIdleAgeMs = 30 * 60_000;

    /// <summary>
    /// 只有当预计至少省下这么多美元时才发这次预热（<c>cache-warming.ts:37</c>）——
    /// 否则热的是「缓存」，烧的是真金。
    /// </summary>
    public const double MinimumExpectedSavings = 0.05;

    /// <summary>
    /// 智能体空闲时、真实请求在条目过期前来一次的概率（<c>cache-warming.ts:40-43</c>）。
    /// 这是从我们自己（pi）的实际用量里测出来的；按会话单独估计并不比这个常数更准——所以我们不用
    /// 更聪明的估计，而是把这个不确定性体现在「空闲窗口更短」上。
    /// </summary>
    public const double IdleContinuationProbability = 0.15;

    /// <summary>
    /// 预热的触发延迟：TTL 的 90%，但至少留 10 秒边距（<c>cache-warming.ts:44-47</c>）。
    /// TTL 太短（连 10 秒边距都留不出来）时返回 null——这种缓存不值得热。
    /// </summary>
    public static int? GetCacheWarmingDelayMs(long ttlMs)
    {
        if (ttlMs <= 10_000) return null;
        return Math.Max(1, (int)Math.Floor(Math.Min(ttlMs * 0.9, ttlMs - 10_000)));
    }

    /// <summary>
    /// 这次请求写下的缓存条目的寿命，取自模型为「本次请求实际使用的 retention」给出的 <c>promptCache</c> 档位
    /// （<c>cache-warming.ts:53-62</c>）。模型没有该档位、或显式关了缓存时返回 null。
    /// </summary>
    /// <remarks>
    /// 未显式指定 retention 时回落到 <c>PI_CACHE_RETENTION == "long" ? long : short</c>——
    /// 回落到 <c>short</c>，**不是**回落到「没有缓存」；否则默认配置下预热永不激活。
    /// </remarks>
    public static long? GetPromptCacheTtlMs(Model model, StreamOptions? options)
    {
        var retention = options?.CacheRetention;
        bool useLong;
        if (retention is { } explicitRetention)
        {
            if (explicitRetention == CacheRetention.None) return null;
            useLong = explicitRetention == CacheRetention.Long;
        }
        else
        {
            useLong = GetEnvValue("PI_CACHE_RETENTION", options?.Env) == "long";
        }

        var seconds = useLong ? model.PromptCache?.Long : model.PromptCache?.Short;
        return seconds is null ? null : (long)(seconds.Value * 1000);
    }

    /// <summary>
    /// 把请求压到「1 个输出 token」再重放，是否还能原样命中它的缓存条目（<c>cache-warming.ts:68-72</c>）。
    /// </summary>
    /// <remarks>
    /// Anthropic 的 budget-based thinking（没有 adaptive thinking 的 Claude）由 <c>max_tokens</c> 推导
    /// <c>budget_tokens</c>；重放会得到另一个 budget，而 Anthropic 的消息缓存以 budget 为键——
    /// 也就是说重放不但不命中，模型还可能照样思考几千个 token。
    /// </remarks>
    public static bool IsCacheWarmingReplayable(Model model, StreamOptions? options)
    {
        if (options is not SimpleStreamOptions { Reasoning: { } } || model.Api != "anthropic-messages")
        {
            return true;
        }

        return model.Compat?["forceAdaptiveThinking"] is JsonValue value
               && value.TryGetValue<bool>(out var flag)
               && flag;
    }

    /// <summary>
    /// 预热的请求选项：沿用原请求，但输出封顶 1 token、不重试、且不替换对话的 provider 侧续接状态
    /// （预热重放的是上一次请求，见 <c>cache-warming.ts:78-81</c>）。
    /// </summary>
    public static T GetCacheWarmingRequestOptions<T>(T options)
        where T : StreamOptions
        => options with { MaxTokens = 1, DisableContinuation = true, MaxRetries = 0 };

    /// <summary>
    /// 判断为 <paramref name="promptTokens"/> token 的请求续缓存，在 <paramref name="phase"/> 阶段是否划算
    /// （<c>cache-warming.ts:86-104</c>）。
    /// </summary>
    /// <remarks>
    /// 宿主侧只有一个入口：上游把 <see cref="IsCacheWarmingReplayable"/> 与本次经济性判定拆成两个函数、
    /// 由每个宿主自己组合，我们在这里就组合好——不可重放的模型直接判 <c>"stop"</c>，
    /// 但成本仍照常算出来（宿主需要它来解释「为什么不预热」）。
    /// </remarks>
    public static CacheWarmingDecision EvaluateCacheWarming(
        Model model,
        long promptTokens,
        string phase,
        StreamOptions? options)
    {
        var tokens = promptTokens <= 0 ? 0 : (int)Math.Min(promptTokens, int.MaxValue);
        var cacheHitCost = Price(model, cacheRead: tokens);
        var cacheMissCost = model.Cost.CacheWrite > 0
            ? Price(model, cacheWrite: tokens)
            : Price(model, input: tokens);
        var warmCost = Price(model, cacheRead: tokens, output: 1);
        var missCost = Math.Max(0, cacheMissCost - cacheHitCost);
        var continuationProbability = phase == CacheWarmingPhase.Idle ? IdleContinuationProbability : 1;
        var replayable = IsCacheWarmingReplayable(model, options);
        var economicsAvailable = replayable && promptTokens > 0 && (cacheHitCost > 0 || cacheMissCost > 0);
        var expectedSavings = continuationProbability * missCost - warmCost;
        return new CacheWarmingDecision
        {
            Phase = phase,
            WarmCost = warmCost,
            MissCost = missCost,
            ContinuationProbability = continuationProbability,
            ExpectedSavings = expectedSavings,
            EconomicsAvailable = economicsAvailable,
            Action = replayable && expectedSavings >= MinimumExpectedSavings
                ? CacheWarmingAction.Warm
                : CacheWarmingAction.Stop,
        };
    }

    /// <summary>按目录费率折算某组 token 的价格，对应 pi <c>cache-warming.ts:106-121</c> 的 <c>price</c>。</summary>
    private static double Price(Model model, int input = 0, int output = 0, int cacheRead = 0, int cacheWrite = 0)
        => ModelOperations.CalculateCost(model, new Usage
        {
            Input = input,
            Output = output,
            CacheRead = cacheRead,
            CacheWrite = cacheWrite,
            TotalTokens = input + output + cacheRead + cacheWrite,
        }).Total;

    /// <summary>pi <c>utils/provider-env.ts</c> 的 <c>getProviderEnvValue</c>：先看请求带的 env，再看进程环境。</summary>
    private static string? GetEnvValue(string name, IReadOnlyDictionary<string, string>? env)
    {
        if (env is not null && env.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value))
        {
            return value;
        }

        var processValue = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrEmpty(processValue) ? null : processValue;
    }
}
