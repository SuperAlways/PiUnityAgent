using System.Text.Json.Nodes;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Ai.Utils;
using CacheRetentionValue = PiUnityAgent.Ai.Types.CacheRetention;

namespace PiUnityAgent.Ai.Tests.Utils;

/// <summary>
/// 预热决策（对齐上游 <c>packages/ai/src/cache-warming.ts</c>）与预热 replay 的选项。
/// </summary>
public class CacheWarmingTests
{
    /// <summary>
    /// Anthropic 费率：input 3 / output 15 / cacheRead 0.3 / cacheWrite 3（每百万 token）。
    /// cacheWrite &gt; 0，故「丢失缓存」的价格走 cacheWrite 而不是 input。
    /// </summary>
    private static Model ChatModel(
        ModelCost? cost = null,
        bool reasoning = false,
        JsonObject? compat = null,
        ModelPromptCache? promptCache = null,
        string api = "anthropic-messages")
        => new()
        {
            Id = "test-model",
            Name = "Test Model",
            Api = api,
            Provider = "test-provider",
            BaseUrl = "https://example.invalid",
            Cost = cost ?? new ModelCost(3, 15, 0.3, 3),
            Reasoning = reasoning,
            Compat = compat,
            PromptCache = promptCache,
        };

    [Fact]
    public void Warm_Replay_Sets_DisableContinuation()
    {
        var options = new SimpleStreamOptions
        {
            ApiKey = "key",
            MaxTokens = 4096,
            MaxRetries = 3,
            SessionId = "session-1",
            Reasoning = ThinkingLevel.High,
        };

        var replay = CacheWarming.GetCacheWarmingRequestOptions(options);

        // 预热是「重放上一次请求」：必须掐断服务端续接，否则真实对话的 thread 状态被它改掉。
        Assert.True(replay.DisableContinuation == true);
        Assert.Equal(1, replay.MaxTokens);
        Assert.Equal(0, replay.MaxRetries);

        // 仍是同一派生记录类型：宿主后续读 Reasoning 等 SimpleStreamOptions 字段不能丢。
        var simple = Assert.IsType<SimpleStreamOptions>(replay);
        Assert.Equal(ThinkingLevel.High, simple.Reasoning);
        Assert.Equal("session-1", simple.SessionId);
        Assert.Equal("key", simple.ApiKey);

        // 原始请求不受影响（record with 是拷贝）。
        Assert.Equal(4096, options.MaxTokens);
        Assert.Equal(3, options.MaxRetries);
        Assert.Null(options.DisableContinuation);
    }

    [Fact]
    public void Expected_Savings_Below_Five_Percent_Stops()
    {
        var model = ChatModel();

        // 20k token：hit 0.006 / 写价 0.06，miss（差额）0.054 / warm 0.006015 → 期望节省 0.047985（正但 < 0.05）
        var below = CacheWarming.EvaluateCacheWarming(
            model, 20_000, CacheWarmingPhase.Streaming, null);
        Assert.True(below.EconomicsAvailable);
        Assert.Equal(0.006015, below.WarmCost, 6); // cacheRead 0.006 + 1 个输出 token 0.000015
        Assert.Equal(0.054, below.MissCost, 6);    // 0.06（cacheWrite）- 0.006（cacheRead）
        Assert.Equal(0.047985, below.ExpectedSavings, 6);
        Assert.Equal(CacheWarmingAction.Stop, below.Action);

        // 25k token：hit 0.0075 / 写价 0.075，miss 0.0675 / warm 0.007515 → 期望节省 0.059985（>= 0.05）
        var above = CacheWarming.EvaluateCacheWarming(
            model, 25_000, CacheWarmingPhase.Streaming, null);
        Assert.True(above.EconomicsAvailable);
        Assert.Equal(0.0675, above.MissCost, 6);
        Assert.Equal(0.007515, above.WarmCost, 6);
        Assert.Equal(0.059985, above.ExpectedSavings, 6);
        Assert.Equal(CacheWarmingAction.Warm, above.Action);

        // 阈值本身：0.05 的常量被改小，上面 0.047985 那条会翻成 warm —— 这条测试就是守卫。
        Assert.Equal(0.05, CacheWarming.MinimumExpectedSavings);
    }

    [Fact]
    public void Idle_Phase_Uses_Lower_Continuation_Probability()
    {
        var model = ChatModel();

        var streaming = CacheWarming.EvaluateCacheWarming(
            model, 25_000, CacheWarmingPhase.Streaming, null);
        var idle = CacheWarming.EvaluateCacheWarming(
            model, 25_000, CacheWarmingPhase.Idle, null);

        Assert.Equal(1.0, streaming.ContinuationProbability);
        Assert.Equal(0.15, CacheWarming.IdleContinuationProbability);
        Assert.Equal(0.15, idle.ContinuationProbability);

        // 同一 miss 成本（0.0675）、同一 warm 成本（0.007515），只因延续概率不同而动作不同。
        Assert.Equal(0.0675, idle.MissCost, 6);
        Assert.Equal(streaming.MissCost, idle.MissCost);
        Assert.Equal(streaming.WarmCost, idle.WarmCost);

        Assert.Equal(0.059985, streaming.ExpectedSavings, 6);
        Assert.Equal(0.00261, idle.ExpectedSavings, 6); // 0.15 * 0.0675 - 0.007515

        Assert.Equal(CacheWarmingAction.Warm, streaming.Action);
        Assert.Equal(CacheWarmingAction.Stop, idle.Action);
    }

    [Fact]
    public void Not_Replayable_Model_Returns_Stop()
    {
        var budgetThinking = ChatModel(
            reasoning: true,
            compat: new JsonObject { ["forceAdaptiveThinking"] = false });
        var adaptiveThinking = ChatModel(
            reasoning: true,
            compat: new JsonObject { ["forceAdaptiveThinking"] = true });
        var options = new SimpleStreamOptions { Reasoning = ThinkingLevel.High };

        // budget-based thinking：budget_tokens 由 max_tokens 推导，压到 1 token 的 replay 会换成另一个
        // budget，而 Anthropic 的 message cache 以 budget 为键 —— 重放不再命中，且模型仍可能思考几千 token。
        Assert.False(CacheWarming.IsCacheWarmingReplayable(budgetThinking, options));
        Assert.True(CacheWarming.IsCacheWarmingReplayable(adaptiveThinking, options));

        // 不开推理、或不是 anthropic-messages，一律可重放。
        Assert.True(CacheWarming.IsCacheWarmingReplayable(budgetThinking, null));
        Assert.True(CacheWarming.IsCacheWarmingReplayable(budgetThinking, new SimpleStreamOptions()));
        Assert.True(CacheWarming.IsCacheWarmingReplayable(
            ChatModel(reasoning: true, api: "openai-responses"), options));

        var stopped = CacheWarming.EvaluateCacheWarming(
            budgetThinking, 25_000, CacheWarmingPhase.Streaming, options);
        Assert.Equal(CacheWarmingAction.Stop, stopped.Action);
        Assert.False(stopped.EconomicsAvailable);
        // 成本照常算：不可重放时它们仍是有信息量的（宿主用来解释「为什么不预热」）。
        Assert.Equal(0.0675, stopped.MissCost, 6);
        Assert.Equal(0.007515, stopped.WarmCost, 6);

        var warmed = CacheWarming.EvaluateCacheWarming(
            adaptiveThinking, 25_000, CacheWarmingPhase.Streaming, options);
        Assert.Equal(CacheWarmingAction.Warm, warmed.Action);
        Assert.True(warmed.EconomicsAvailable);
    }

    [Fact]
    public void Delay_Respects_Ttl()
    {
        // 90% TTL 与「至少留 10 秒边距」取更早的那个。
        Assert.Equal(270_000, CacheWarming.GetCacheWarmingDelayMs(300_000));   // 5m：90% 更早
        Assert.Equal(3_240_000, CacheWarming.GetCacheWarmingDelayMs(3_600_000)); // 1h：90% 更早
        Assert.Equal(50_000, CacheWarming.GetCacheWarmingDelayMs(60_000));     // 1m：10s 边距更早
        Assert.Equal(1, CacheWarming.GetCacheWarmingDelayMs(10_001));          // 边距压到 1ms，不得为 0 或负

        // 太短的 TTL 预热没有意义：连 10 秒边距都留不出来。
        Assert.Null(CacheWarming.GetCacheWarmingDelayMs(10_000));
        Assert.Null(CacheWarming.GetCacheWarmingDelayMs(9_999));
        Assert.Null(CacheWarming.GetCacheWarmingDelayMs(0));
    }

    [Fact]
    public void Ttl_Comes_From_Retention_Then_Env()
    {
        var model = ChatModel(promptCache: new ModelPromptCache { Short = 300, Long = 3600 });
        var shortOnly = ChatModel(promptCache: new ModelPromptCache { Short = 300 });
        var noCache = ChatModel();

        // 未指定 retention：PI_CACHE_RETENTION 非 long 时回落到 short（不是「无缓存」）。
        Assert.Equal(300_000L, CacheWarming.GetPromptCacheTtlMs(
            model, new SimpleStreamOptions { Env = new Dictionary<string, string> { ["PI_CACHE_RETENTION"] = "short" } }));

        // 环境变量 long → long 档。
        Assert.Equal(3_600_000L, CacheWarming.GetPromptCacheTtlMs(
            model, new SimpleStreamOptions { Env = new Dictionary<string, string> { ["PI_CACHE_RETENTION"] = "long" } }));

        // 显式 retention 压过环境变量。
        Assert.Equal(300_000L, CacheWarming.GetPromptCacheTtlMs(
            model,
            new SimpleStreamOptions
            {
                CacheRetention = CacheRetentionValue.Short,
                Env = new Dictionary<string, string> { ["PI_CACHE_RETENTION"] = "long" },
            }));

        // none → 没有缓存条目，也就没有 TTL。
        Assert.Null(CacheWarming.GetPromptCacheTtlMs(
            model, new SimpleStreamOptions { CacheRetention = CacheRetentionValue.None }));

        // 模型缺该档 → null（不回落到另一档）。
        Assert.Null(CacheWarming.GetPromptCacheTtlMs(
            shortOnly, new SimpleStreamOptions { CacheRetention = CacheRetentionValue.Long }));
        Assert.Null(CacheWarming.GetPromptCacheTtlMs(
            noCache, new SimpleStreamOptions { CacheRetention = CacheRetentionValue.Short }));
    }
}
