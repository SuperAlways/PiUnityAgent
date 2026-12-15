using System.Collections.Generic;
using System.Linq;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;
using Xunit;

namespace PiUnityAgent.Runtime.Tests;

public sealed class ModelMappingTests
{
    private static Model SampleModel(bool reasoning = true, IReadOnlyDictionary<ModelThinkingLevel, string?>? map = null)
        => new()
        {
            Id = "m", Name = "Model M", Api = "openai-completions", Provider = "acme",
            BaseUrl = "https://acme.test/v1", ContextWindow = 200_000, MaxTokens = 8192,
            Reasoning = reasoning, ThinkingLevelMap = map,
            Cost = new ModelCost(Input: 3, Output: 15, CacheRead: 0.3, CacheWrite: 3.75),
        };

    [Fact]
    public void ToModelInfo_maps_the_nine_fields()
    {
        var m = SampleModel(map: new Dictionary<ModelThinkingLevel, string?>
        {
            [ModelThinkingLevel.Low] = "low",
            [ModelThinkingLevel.High] = "high",
        });
        var info = ModelMapping.ToModelInfo(m);
        Assert.Equal(new ModelRef("acme", "m"), info.Ref);
        Assert.Equal("Model M", info.DisplayName);
        Assert.Equal(200_000, info.ContextWindow);
        Assert.Equal(8192, info.MaxOutputTokens);
        Assert.True(info.SupportsThinking);
        Assert.Equal(new[] { ThinkingLevel.Minimal, ThinkingLevel.Low, ThinkingLevel.Medium, ThinkingLevel.High }, info.ThinkingLevels);
        Assert.True(info.SupportsTools);
        Assert.False(info.IsVirtual);
        Assert.Equal(new ModelPricing(3, 15, 0.3, 3.75), info.Pricing);
    }

    [Fact]
    public void LevelsOf_is_empty_when_model_does_not_support_thinking()
        => Assert.Empty(ModelMapping.LevelsOf(SampleModel(reasoning: false)));

    [Fact]
    public void Clamp_downgrades_to_nearest_supported_and_leaves_non_thinking_models_alone()
    {
        var limited = SampleModel(map: new Dictionary<ModelThinkingLevel, string?>
        {
            [ModelThinkingLevel.Minimal] = null,
            [ModelThinkingLevel.Low] = "low",
            [ModelThinkingLevel.Medium] = null,
            [ModelThinkingLevel.High] = "high",
        });
        Assert.Equal(new[] { ThinkingLevel.Low, ThinkingLevel.High }, ModelMapping.LevelsOf(limited));
        Assert.Equal(ThinkingLevel.High, ModelMapping.Clamp(ThinkingLevel.Max, limited));
        Assert.Equal(ThinkingLevel.Low, ModelMapping.Clamp(ThinkingLevel.Minimal, limited));
        Assert.Equal(ThinkingLevel.Max, ModelMapping.Clamp(ThinkingLevel.Max, null));
        Assert.Equal(ThinkingLevel.Max, ModelMapping.Clamp(ThinkingLevel.Max, SampleModel(reasoning: false)));
    }

    [Fact]
    public void ToAiModel_builds_a_chat_model_from_modelinfo()
    {
        var info = new ModelInfo(new ModelRef("acme", "custom"), "Custom", 1000, 100, true,
            new[] { ThinkingLevel.Low, ThinkingLevel.High }, true, false, null);

        var model = ModelMapping.ToAiModel(info, "acme", "https://acme.test/v1");

        Assert.Equal("custom", model.Id);
        Assert.Equal("Custom", model.Name);
        Assert.Equal("openai-completions", model.Api);
        Assert.Equal("acme", model.Provider);
        Assert.Equal("https://acme.test/v1", model.BaseUrl);
        Assert.Equal(1000, model.ContextWindow);
        Assert.Equal(100, model.MaxTokens);
        Assert.True(model.Reasoning);
        Assert.Equal("low", model.ThinkingLevelMap![ModelThinkingLevel.Low]);
        Assert.Equal("high", model.ThinkingLevelMap![ModelThinkingLevel.High]);
        Assert.Null(model.ThinkingLevelMap![ModelThinkingLevel.Max]);   // 有键但值为 null = 不支持
    }
}
