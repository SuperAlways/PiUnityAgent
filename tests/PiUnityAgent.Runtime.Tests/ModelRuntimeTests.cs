using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Events;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Providers.Auth;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Host;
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

public sealed class ModelRuntimeTests
{
    private static readonly TranscriptContext Ping = new()
    {
        Messages = new[] { new UserMessage { Content = MessageContent.From("ping"), Timestamp = 1 } },
    };

    [Fact]
    public void Resolve_returns_model_for_known_usable_model_and_null_otherwise()
    {
        var rt = TestModelRuntime.ForFaux(new FauxProvider());
        // 两个 Resolve 重载（IModelPort.Resolve(ModelRef?) / IModelCatalog.Resolve(ModelRef)）共存：
        // 传非空 ModelRef 会优先绑到目录重载（ModelInfo?），走端口必须经 IModelPort。
        var found = ((IModelPort)rt).Resolve(new ModelRef("faux", "faux-1"));
        Assert.NotNull(found);
        Assert.Equal("faux", found!.Provider);
        Assert.Equal("faux-1", found.Id);
        Assert.Null(rt.Resolve(new ModelRef("faux", "nope")));
        Assert.Null(rt.Resolve(null));
    }

    [Fact]
    public void Resolve_returns_null_when_provider_has_no_credentials()
    {
        var rt = TestModelRuntime.Create(registerBuiltIns: true);      // NoEnvAuthContext
        var model = rt.Models.GetModels("openai").First();
        Assert.Null(((IModelPort)rt).Resolve(new ModelRef("openai", model.Id)));
    }

    [Fact]
    public async Task Stream_injects_host_transport_as_fetch_and_passes_options_through()
    {
        var host = new TestHost();
        var faux = new FauxProvider();
        var recording = new RecordingProvider(faux.Provider);
        var rt = TestModelRuntime.Create(host: host);
        rt.Models.SetProvider(recording);

        var cts = new CancellationTokenSource();
        var stream = rt.Stream(faux.Models[0], Ping,
            new SimpleStreamOptions { SessionId = "s1", Reasoning = ThinkingLevel.Low, CancellationToken = cts.Token });
        await stream.WaitForDoneAsync();                               // 触发 LazyStream 的 lambda

        var options = recording.LastOptions!;
        Assert.NotNull(options.Fetch);
        Assert.Same(host.Transport, options.Fetch!.Target);
        Assert.Equal(nameof(ILlmTransport.SendAsync), options.Fetch.Method.Name);
        Assert.Equal("s1", options.SessionId);
        Assert.Equal(ThinkingLevel.Low, options.Reasoning);
        Assert.Equal(cts.Token, options.CancellationToken);
    }

    [Fact]
    public async Task Stream_runs_a_faux_reply_through_Models_StreamSimple()
    {
        var faux = new FauxProvider();
        faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("pong")) });
        var rt = TestModelRuntime.ForFaux(faux);

        var final = await rt.Stream(faux.Models[0], Ping, new SimpleStreamOptions()).WaitForDoneAsync();

        Assert.Equal("pong", string.Concat(final.Content.OfType<TextContent>().Select(t => t.Text)));
        Assert.Equal(1, faux.State.CallCount);
    }

    [Fact]
    public void Providers_lists_the_fourteen_builtin_providers()
    {
        var rt = TestModelRuntime.Create(registerBuiltIns: true);
        Assert.Equal(14, rt.Providers.Count);
        Assert.All(rt.Providers, p => Assert.False(p.IsCustom));
        Assert.Contains(rt.Providers, p => p.Name == "openai");
    }

    [Fact]
    public async Task GetModels_does_not_filter_credentials_but_GetAvailable_does()
    {
        var rt = TestModelRuntime.Create(registerBuiltIns: true);
        Assert.NotEmpty(await rt.GetModelsAsync("openai", CancellationToken.None));
        Assert.Empty(await rt.GetAvailableAsync(CancellationToken.None));

        await rt.SetApiKeyAsync("openai", "sk-test", CancellationToken.None);
        Assert.Contains(await rt.GetAvailableAsync(CancellationToken.None), m => m.Ref.Provider == "openai");

        await rt.ClearApiKeyAsync("openai", CancellationToken.None);
        Assert.Empty(await rt.GetAvailableAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Credential_status_reflects_set_and_clear()
    {
        var rt = TestModelRuntime.Create(registerBuiltIns: true);
        var before = await rt.GetStatusAsync("openai", CancellationToken.None);
        Assert.False(before.Configured);
        Assert.Equal(AuthKind.None, before.Kind);

        await rt.SetApiKeyAsync("openai", "sk-test", CancellationToken.None);
        var configured = await rt.GetStatusAsync("openai", CancellationToken.None);
        Assert.True(configured.Configured);
        Assert.Equal(AuthKind.ApiKey, configured.Kind);

        await rt.ClearApiKeyAsync("openai", CancellationToken.None);
        var cleared = await rt.GetStatusAsync("openai", CancellationToken.None);
        Assert.False(cleared.Configured);
        Assert.Equal(AuthKind.None, cleared.Kind);
    }

    [Fact]
    public async Task TestAsync_probes_with_a_real_minimal_request_and_reports_failure()
    {
        var faux = new FauxProvider();
        faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("pong")) });
        var ok = await TestModelRuntime.ForFaux(faux).TestAsync("faux", null, CancellationToken.None);
        Assert.True(ok.Ok);

        var badFaux = new FauxProvider();
        badFaux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("", StopReason.Error, "boom")) });
        var bad = await TestModelRuntime.ForFaux(badFaux).TestAsync("faux", null, CancellationToken.None);
        Assert.False(bad.Ok);
        Assert.Equal("boom", bad.Message);

        var unknown = await TestModelRuntime.Create().TestAsync("nope", null, CancellationToken.None);
        Assert.False(unknown.Ok);
        Assert.False(string.IsNullOrEmpty(unknown.Message));
    }
}

/// <summary>转发给内层 provider，只记下最后一次 <c>StreamSimple</c> 收到的选项。</summary>
internal sealed class RecordingProvider : IProvider
{
    private readonly IProvider _inner;

    internal RecordingProvider(IProvider inner) => _inner = inner;

    internal SimpleStreamOptions? LastOptions { get; private set; }

    public string Id => _inner.Id;
    public string Name => _inner.Name;
    public string? BaseUrl => _inner.BaseUrl;
    public IReadOnlyDictionary<string, string?>? Headers => _inner.Headers;
    public ProviderAuth Auth => _inner.Auth;

    public IReadOnlyList<Model> GetModels() => _inner.GetModels();
    public IReadOnlyList<ProviderModel> GetAllModels() => _inner.GetAllModels();

    public IAssistantMessageEventStream Stream(Model model, TranscriptContext context, StreamOptions? options)
        => _inner.Stream(model, context, options);

    public IAssistantMessageEventStream StreamSimple(Model model, TranscriptContext context, SimpleStreamOptions? options)
    {
        LastOptions = options;
        return _inner.StreamSimple(model, context, options);
    }
}
