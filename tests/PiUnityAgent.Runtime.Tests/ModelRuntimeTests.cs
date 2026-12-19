using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Api;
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

        var model = ModelMapping.ToAiModel(info, "acme", "https://acme.test/v1", CustomProviderApis.OpenAiCompletions);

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

    [Fact]
    public void AllThinkingLevels_is_a_read_only_view_that_cannot_be_mutated_through_a_cast()
    {
        var levels = ModelMapping.AllThinkingLevels;

        Assert.IsNotType<ThinkingLevel[]>(levels);
        Assert.Throws<InvalidCastException>(() => { _ = (ThinkingLevel[])levels; });
        Assert.Throws<NotSupportedException>(() => ((IList<ThinkingLevel>)levels)[0] = ThinkingLevel.Max);
        Assert.Equal(
            new[]
            {
                ThinkingLevel.Minimal,
                ThinkingLevel.Low,
                ThinkingLevel.Medium,
                ThinkingLevel.High,
                ThinkingLevel.XHigh,
                ThinkingLevel.Max,
            },
            levels);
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
    public void Built_in_providers_report_model_listing_support()
    {
        var rt = TestModelRuntime.Create(registerBuiltIns: true);
        var expected = new HashSet<string>
        {
            "openai", "anthropic", "deepseek", "google", "groq", "fireworks", "minimax", "moonshotai",
            "openrouter", "qwen-token-plan", "vercel-ai-gateway", "xai", "xiaomi", "zai",
        };
        var listing = rt.Providers.Where(p => !p.IsCustom && p.SupportsModelListing)
            .Select(p => p.Name).ToHashSet();
        Assert.Empty(expected.Except(listing));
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

    [Fact]
    public void Custom_provider_and_model_round_trip_and_remove()
    {
        var rt = TestModelRuntime.Create();
        rt.UpsertCustomProvider(new CustomProvider("acme", "Acme", "https://acme.test/v1", AuthScheme.Bearer, null));
        var info = new ModelInfo(new ModelRef("acme", "m1"), "M1", 1000, 100, false,
            Array.Empty<ThinkingLevel>(), true, false, new ModelPricing(1, 2, 0, 0));
        rt.UpsertCustomModel("acme", info);

        Assert.Contains(rt.Providers, p => p.Name == "acme" && p.IsCustom);
        Assert.Equal(info, rt.Resolve(new ModelRef("acme", "m1")));
        Assert.NotNull(rt.Models.GetModel("acme", "m1"));

        Assert.True(rt.RemoveCustom("acme", "m1"));
        Assert.Null(rt.Resolve(new ModelRef("acme", "m1")));

        rt.UpsertCustomModel("acme", info);
        Assert.True(rt.RemoveCustom("acme", null));
        Assert.DoesNotContain(rt.Providers, p => p.Name == "acme");
        Assert.Throws<ArgumentNullException>(() => rt.UpsertCustomProvider(null!));
    }

    [Fact]
    public void Custom_provider_protocol_maps_to_model_api_and_google_thinking_levels()
    {
        var rt = TestModelRuntime.Create();
        var levels = new[]
        {
            ThinkingLevel.Low, ThinkingLevel.Medium, ThinkingLevel.High, ThinkingLevel.XHigh, ThinkingLevel.Max,
        };
        rt.UpsertCustomProvider(new CustomProvider("acme-g", "Acme G", "https://acme.test", AuthScheme.Bearer, null)
        {
            Api = CustomProviderApis.GoogleGenerativeAi,
        });
        var googleInfo = new ModelInfo(new ModelRef("acme-g", "gemini-x"), "Gemini X", 100000, 8192, true,
            levels, true, false, null);
        rt.UpsertCustomModel("acme-g", googleInfo);

        var google = rt.Models.GetModel("acme-g", "gemini-x");
        Assert.NotNull(google);
        Assert.Equal(CustomProviderApis.GoogleGenerativeAi, google!.Api);
        Assert.Equal("xhigh", google.ThinkingLevelMap![ModelThinkingLevel.XHigh]);
        Assert.Equal("xhigh", google.ThinkingLevelMap[ModelThinkingLevel.Max]);
        Assert.Equal(ModelThinkingLevel.Max, ModelOperations.ClampThinkingLevel(google, ModelThinkingLevel.Max));
        Assert.Contains(ThinkingLevel.Max, ModelMapping.LevelsOf(google));
        Assert.Equal(googleInfo, rt.Resolve(new ModelRef("acme-g", "gemini-x")));

        rt.UpsertCustomProvider(new CustomProvider("acme-o", "Acme O", "https://acme.test/v1", AuthScheme.Bearer, null));
        var openAiInfo = googleInfo with { Ref = new ModelRef("acme-o", "gemini-x") };
        rt.UpsertCustomModel("acme-o", openAiInfo);
        var openAi = rt.Models.GetModel("acme-o", "gemini-x");
        Assert.Equal("openai-completions", openAi!.Api);
        Assert.Equal("max", openAi.ThinkingLevelMap![ModelThinkingLevel.Max]);
        Assert.Equal("xhigh", openAi.ThinkingLevelMap[ModelThinkingLevel.XHigh]);
    }

    [Fact]
    public async Task Custom_provider_anthropic_protocol_maps_api_and_streams_to_messages_endpoint()
    {
        var sse = """
        event: message_start
        data: {"type":"message_start","message":{"id":"msg_1","type":"message","role":"assistant","model":"claude-x","usage":{"input_tokens":4,"output_tokens":1}}}

        event: content_block_start
        data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"pong"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":0}

        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"end_turn"}}

        event: message_stop
        data: {"type":"message_stop"}

        """;
        var transport = new FakeLlmTransport();
        var response = new FakeResponse(200, sse);
        response.Headers["content-type"] = "text/event-stream";
        transport.Enqueue(response);

        var rt = TestModelRuntime.Create(host: new TestHost(transport: transport));
        rt.UpsertCustomProvider(new CustomProvider(
            "acme-a", "Acme A", "https://acme.test", AuthScheme.ApiKeyHeader, "x-api-key")
        {
            Api = CustomProviderApis.AnthropicMessages,
        });
        var info = new ModelInfo(new ModelRef("acme-a", "claude-x"), "Claude X", 100000, 8192, true,
            new[] { ThinkingLevel.Low, ThinkingLevel.Medium, ThinkingLevel.High, ThinkingLevel.XHigh, ThinkingLevel.Max },
            true, false, null);
        rt.UpsertCustomModel("acme-a", info);
        await rt.SetApiKeyAsync("acme-a", "sk-ant", CancellationToken.None);

        var model = rt.Models.GetModel("acme-a", "claude-x");
        Assert.NotNull(model);
        Assert.Equal(CustomProviderApis.AnthropicMessages, model!.Api);
        Assert.Equal("max", model.ThinkingLevelMap![ModelThinkingLevel.Max]);
        Assert.Equal("xhigh", model.ThinkingLevelMap[ModelThinkingLevel.XHigh]);

        var final = await rt.Stream(model, Ping, new SimpleStreamOptions()).WaitForDoneAsync();

        Assert.Equal("pong", string.Concat(final.Content.OfType<TextContent>().Select(t => t.Text)));
        Assert.Equal("POST", transport.LastRequest!.Method);
        Assert.Equal("https://acme.test/v1/messages", transport.LastRequest.Url);
        Assert.Equal("sk-ant", transport.LastRequest.Headers["x-api-key"]);
        Assert.Equal("2023-06-01", transport.LastRequest.Headers["anthropic-version"]);
    }

    [Fact]
    public void Custom_provider_rejects_unknown_api_and_google_non_bearer_scheme()
    {
        var rt = TestModelRuntime.Create();
        Assert.Throws<ArgumentException>(() => rt.UpsertCustomProvider(
            new CustomProvider("acme", "Acme", "https://acme.test/v1", AuthScheme.Bearer, null) { Api = "grpc" }));
        Assert.Throws<ArgumentException>(() => rt.UpsertCustomProvider(
            new CustomProvider("acme-g", "Acme G", "https://acme.test", AuthScheme.ApiKeyHeader, "x-api-key")
            {
                Api = CustomProviderApis.GoogleGenerativeAi,
            }));
        Assert.Throws<ArgumentException>(() => rt.UpsertCustomProvider(
            new CustomProvider("acme-g2", "Acme G2", "https://acme.test", AuthScheme.None, null)
            {
                Api = CustomProviderApis.GoogleGenerativeAi,
            }));
    }

    [Fact]
    public void Providers_report_model_listing_support()
    {
        var rt = TestModelRuntime.Create();
        rt.Models.SetProvider(ProviderFactory.Create(new CreateProviderOptions
        {
            Id = "refreshable",
            Auth = new ProviderAuth
            {
                ApiKey = new ApiKeyAuth { Name = "k", Resolve = (_, _) => Task.FromResult<AuthResult?>(null) },
            },
            Models = new ProviderModel[]
            {
                new Model
                {
                    Id = "m", Name = "m", Api = "openai-completions",
                    Provider = "refreshable", BaseUrl = "https://r.test/v1",
                },
            },
            FetchModels = _ => Task.FromResult<IReadOnlyList<ProviderModel>>(Array.Empty<ProviderModel>()),
            Api = OpenAiCompletions.Streams(),
        }));
        rt.UpsertCustomProvider(new CustomProvider("acme", "Acme", "https://acme.test/v1", AuthScheme.Bearer, null));

        Assert.True(rt.Providers.Single(p => p.Name == "refreshable").SupportsModelListing);
        Assert.False(rt.Providers.Single(p => p.Name == "acme").SupportsModelListing);
    }

    private static ProviderAuth RefreshKeyAuth() => new()
    {
        ApiKey = new ApiKeyAuth
        {
            Name = "test-key",
            Resolve = (_, _) => Task.FromResult<AuthResult?>(
                new AuthResult(new ModelAuth { ApiKey = "sk-test" }, null, "test-key")),
        },
    };

    private static ProviderAuth RefreshNoCredentialAuth() => new()
    {
        ApiKey = new ApiKeyAuth
        {
            Name = "none",
            Resolve = (_, _) => Task.FromResult<AuthResult?>(null),
        },
    };

    private static IProvider ListingProvider(
        string id,
        Func<RefreshModelsContext, Task<IReadOnlyList<ProviderModel>>> fetchModels,
        ProviderAuth? auth = null)
        => ProviderFactory.Create(new CreateProviderOptions
        {
            Id = id,
            BaseUrl = "https://" + id + ".test/v1",
            Auth = auth ?? RefreshKeyAuth(),
            Models = new ProviderModel[]
            {
                new Model
                {
                    Id = "static", Name = "static", Api = "openai-completions",
                    Provider = id, BaseUrl = "https://" + id + ".test/v1",
                },
            },
            FetchModels = fetchModels,
            Api = OpenAiCompletions.Streams(),
        });

    [Fact]
    public async Task RefreshModelsAsync_unknown_provider_returns_unsupported_outcome()
    {
        var rt = TestModelRuntime.Create();
        var result = await rt.RefreshModelsAsync("nope", CancellationToken.None);
        var outcome = Assert.Single(result.Providers);
        Assert.Equal("nope", outcome.ProviderId);
        Assert.Equal(ModelRefreshStatus.Unsupported, outcome.Status);
        Assert.Contains("Unknown provider", outcome.Error);
        Assert.Empty(outcome.Models);
    }

    [Fact]
    public async Task RefreshModelsAsync_non_refreshable_provider_returns_unsupported_outcome()
    {
        var rt = TestModelRuntime.Create();
        rt.UpsertCustomProvider(new CustomProvider("acme", "Acme", "https://acme.test/v1", AuthScheme.Bearer, null));
        var result = await rt.RefreshModelsAsync("acme", CancellationToken.None);
        var outcome = Assert.Single(result.Providers);
        Assert.Equal(ModelRefreshStatus.Unsupported, outcome.Status);
        Assert.Contains("does not support model listing", outcome.Error);
    }

    [Fact]
    public async Task RefreshModelsAsync_returns_only_fetched_models_with_ok_status()
    {
        var transport = new FakeLlmTransport();
        transport.Enqueue(new FakeResponse(200, "{\"data\":[{\"id\":\"fresh\"}]}"));
        var rt = TestModelRuntime.Create(host: new TestHost(transport: transport));
        rt.Models.SetProvider(ListingProvider("acme", async context =>
        {
            await using var response = await context.Fetch!(
                new FetchRequest("GET", "https://acme.test/v1/models", new FetchHeaders(), default),
                null, context.CancellationToken);
            Assert.Equal(200, response.StatusCode);
            return new ProviderModel[]
            {
                new Model
                {
                    Id = "fresh", Name = "fresh", Api = "openai-completions",
                    Provider = "acme", BaseUrl = "https://acme.test/v1",
                },
            };
        }));

        var result = await rt.RefreshModelsAsync("acme", CancellationToken.None);

        var outcome = Assert.Single(result.Providers);
        Assert.Equal(ModelRefreshStatus.Ok, outcome.Status);
        Assert.Null(outcome.Error);
        var model = Assert.Single(outcome.Models);
        Assert.Equal("fresh", model.Ref.ModelId);
        Assert.DoesNotContain(outcome.Models, m => m.Ref.ModelId == "static");
        Assert.NotNull(rt.Resolve(new ModelRef("acme", "fresh")));
        Assert.NotNull(transport.LastRequest);
    }

    [Fact]
    public async Task RefreshModelsAsync_reports_no_credential_for_keyed_provider_without_key()
    {
        var transport = new FakeLlmTransport();
        var rt = TestModelRuntime.Create(host: new TestHost(transport: transport));
        var fetchCalls = 0;
        rt.Models.SetProvider(ListingProvider("acme", _ =>
        {
            fetchCalls++;
            return Task.FromResult<IReadOnlyList<ProviderModel>>(Array.Empty<ProviderModel>());
        }, auth: RefreshNoCredentialAuth()));

        var result = await rt.RefreshModelsAsync("acme", CancellationToken.None);

        var outcome = Assert.Single(result.Providers);
        Assert.Equal(ModelRefreshStatus.NoCredential, outcome.Status);
        Assert.Contains("No credential", outcome.Error);
        Assert.Empty(outcome.Models);
        Assert.Equal(0, fetchCalls);
        Assert.Null(transport.LastRequest);
    }

    [Fact]
    public async Task RefreshModelsAsync_reports_failed_with_error_message()
    {
        var rt = TestModelRuntime.Create();
        rt.Models.SetProvider(ListingProvider("acme", _ =>
            throw new ModelsError(ModelsErrorCode.Provider, "list endpoint failed")));

        var result = await rt.RefreshModelsAsync("acme", CancellationToken.None);

        var outcome = Assert.Single(result.Providers);
        Assert.Equal(ModelRefreshStatus.Failed, outcome.Status);
        Assert.Contains("list endpoint failed", outcome.Error);
        Assert.Empty(outcome.Models);
    }

    [Fact]
    public async Task RefreshModelsAsync_all_lists_every_refreshable_provider()
    {
        var rt = TestModelRuntime.Create();
        rt.Models.SetProvider(ListingProvider("p1", _ =>
            Task.FromResult<IReadOnlyList<ProviderModel>>(Array.Empty<ProviderModel>())));
        rt.Models.SetProvider(ListingProvider("p2", _ =>
            Task.FromResult<IReadOnlyList<ProviderModel>>(Array.Empty<ProviderModel>()),
            auth: RefreshNoCredentialAuth()));

        var result = await rt.RefreshModelsAsync(null, CancellationToken.None);

        Assert.Equal(2, result.Providers.Count);
        Assert.Equal(new[] { "p1", "p2" }, result.Providers.Select(o => o.ProviderId));
        Assert.Contains(result.Providers, o => o.ProviderId == "p1" && o.Status == ModelRefreshStatus.Ok);
        Assert.Contains(result.Providers, o => o.ProviderId == "p2" && o.Status == ModelRefreshStatus.NoCredential);
    }

    [Fact]
    public async Task RefreshModelsAsync_throws_operation_cancelled_when_ct_cancelled()
    {
        var rt = TestModelRuntime.Create();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => rt.RefreshModelsAsync("acme", cts.Token));
    }

    [Fact]
    public async Task RefreshModelsAsync_throws_when_cancelled_during_fetch()
    {
        using var cts = new CancellationTokenSource();
        var rt = TestModelRuntime.Create();
        rt.Models.SetProvider(ListingProvider("acme", _ =>
        {
            cts.Cancel();
            return Task.FromResult<IReadOnlyList<ProviderModel>>(Array.Empty<ProviderModel>());
        }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => rt.RefreshModelsAsync("acme", cts.Token));
    }

    private static ModelRuntime GatewayRuntime(FakeLlmTransport transport, out FakeLlmTransport captured)
    {
        captured = transport;
        var rt = TestModelRuntime.Create(host: new TestHost(transport: transport));
        rt.UpsertCustomProvider(new CustomProvider("acme", "Acme", "https://acme.test/v1", AuthScheme.Bearer, null));
        rt.UpsertCustomModel("acme", new ModelInfo(new ModelRef("acme", "m1"), "M1", 1000, 100, false,
            Array.Empty<ThinkingLevel>(), true, false, null));
        rt.SetApiKeyAsync("acme", "sk-xyz", CancellationToken.None).GetAwaiter().GetResult();
        return rt;
    }

    [Fact]
    public async Task SendRawAsync_posts_to_the_api_endpoint_with_bearer_auth()
    {
        var transport = new FakeLlmTransport();
        transport.Enqueue(new FakeResponse(200, "{\"ok\":true}"));
        var rt = GatewayRuntime(transport, out var captured);

        var reply = await rt.SendRawAsync(new ModelRef("acme", "m1"),
            new JsonObject { ["model"] = "m1" }, null, CancellationToken.None);

        Assert.True(reply["ok"]!.GetValue<bool>());
        Assert.Equal("https://acme.test/v1/chat/completions", captured.LastRequest!.Url);
        Assert.Equal("POST", captured.LastRequest.Method);
        Assert.Equal("Bearer sk-xyz", captured.LastRequest.Headers["authorization"]);
        Assert.Equal("application/json", captured.LastRequest.Headers["content-type"]);
        Assert.Contains("\"model\":\"m1\"", Encoding.UTF8.GetString(captured.LastRequest.Body.Span));
    }

    [Fact]
    public async Task SendRawAsync_throws_FetchException_with_status_on_4xx()
    {
        var transport = new FakeLlmTransport();
        transport.Enqueue(new FakeResponse(429, "{\"error\":\"slow down\"}"));
        var rt = GatewayRuntime(transport, out _);

        var ex = await Assert.ThrowsAsync<FetchException>(() =>
            rt.SendRawAsync(new ModelRef("acme", "m1"), new JsonObject(), null, CancellationToken.None));
        Assert.Equal(429, ex.StatusCode);
    }

    [Fact]
    public async Task SendRawAsync_rejects_unsupported_api_types()
    {
        var rt = TestModelRuntime.Create(registerBuiltIns: true);
        var google = rt.Models.GetModels("google").First();
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            rt.SendRawAsync(new ModelRef("google", google.Id), new JsonObject(), null, CancellationToken.None));
    }

    [Fact]
    public async Task SendRawAsync_posts_to_the_anthropic_messages_endpoint_with_version_header_and_bearer_auth()
    {
        var transport = new FakeLlmTransport();
        transport.Enqueue(new FakeResponse(200, "{\"ok\":true}"));
        var rt = TestModelRuntime.Create(host: new TestHost(transport: transport), registerBuiltIns: true);
        var model = rt.Models.GetModels("anthropic").First();
        await rt.SetApiKeyAsync("anthropic", "sk-ant", CancellationToken.None);

        // 内置 anthropic 的 stored-key 认证产出 ModelAuth { ApiKey = sk-ant }（无额外 Headers）：
        // SendRawAsync 把它写成 authorization: Bearer sk-ant，并按 api 补 anthropic-version。
        var reply = await rt.SendRawAsync(
            new ModelRef("anthropic", model.Id), new JsonObject(), null, CancellationToken.None);

        Assert.True(reply["ok"]!.GetValue<bool>());
        Assert.Equal("POST", transport.LastRequest!.Method);
        Assert.EndsWith("/v1/messages", transport.LastRequest.Url);
        Assert.Equal("application/json", transport.LastRequest.Headers["content-type"]);
        Assert.Equal("2023-06-01", transport.LastRequest.Headers["anthropic-version"]);
        Assert.Equal("Bearer sk-ant", transport.LastRequest.Headers["authorization"]);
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

public sealed class VirtualModelCatalogTests
{
    private static VirtualModelDefinition Def(
        string provider = "faux", string id = "auto", string name = "自动",
        int? contextWindow = 1000, int? maxOutput = 200,
        IReadOnlyList<ThinkingLevel>? levels = null)
        => new()
        {
            Provider = provider,
            Id = id,
            Name = name,
            ContextWindow = contextWindow,
            MaxOutputTokens = maxOutput,
            ThinkingLevels = levels ?? new[] { ThinkingLevel.Low, ThinkingLevel.High },
            Route = (_, _) => Task.FromResult(new ModelRoute(new ModelRef(provider, id + "-physical"), ThinkingLevel.Low)),
        };

    [Fact]
    public async Task Virtual_model_is_visible_in_catalog_available_and_resolve_but_not_to_the_physical_port()
    {
        var rt = TestModelRuntime.Create();
        var def = Def();

        Assert.True(rt.AddVirtualModel(def));

        var models = await rt.GetModelsAsync("faux", CancellationToken.None);
        var info = Assert.Single(models, m => m.Ref == new ModelRef("faux", "auto"));
        Assert.Equal("自动", info.DisplayName);
        Assert.Equal(1000, info.ContextWindow);
        Assert.Equal(200, info.MaxOutputTokens);
        Assert.True(info.SupportsThinking);
        Assert.Equal(new[] { ThinkingLevel.Low, ThinkingLevel.High }, info.ThinkingLevels);
        Assert.True(info.SupportsTools);
        Assert.True(info.IsVirtual);
        Assert.Null(info.Pricing);

        var available = await rt.GetAvailableAsync(CancellationToken.None);
        Assert.Contains(available, m => m.Ref == new ModelRef("faux", "auto") && m.IsVirtual);

        // ModelRef 是 readonly record struct（值类型无身份）：brief 原文的 Assert.Same 会触发 xUnit2005 且恒失败，改 Assert.Equal。
        Assert.Equal(info.Ref, rt.Resolve(new ModelRef("faux", "auto"))!.Ref);
        Assert.Null(rt.Resolve((ModelRef?)new ModelRef("faux", "auto")));     // IModelPort：虚拟没有物理 Model
        Assert.Null(rt.Resolve(new ModelRef("faux", "nope")));
    }

    [Fact]
    public async Task Same_key_replaces_in_place_and_physical_collision_is_refused()
    {
        var faux = new FauxProvider();
        var rt = TestModelRuntime.ForFaux(faux);
        var first = Def(id: "auto", name: "旧");
        var second = Def(id: "auto", name: "新");
        Assert.True(rt.AddVirtualModel(first));
        Assert.True(rt.AddVirtualModel(second));
        var infos = (await rt.GetModelsAsync("faux", CancellationToken.None)).Where(m => m.IsVirtual).ToArray();
        Assert.Single(infos);
        Assert.Equal("新", infos[0].DisplayName);

        var collision = Def(id: Faux.DefaultModelId, name: "撞名");
        Assert.False(rt.AddVirtualModel(collision));
        var physical = (await rt.GetModelsAsync("faux", CancellationToken.None))
            .Single(m => m.Ref == new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId));
        Assert.False(physical.IsVirtual);
        Assert.DoesNotContain(await rt.GetModelsAsync("faux", CancellationToken.None), m => m.DisplayName == "撞名");
    }

    [Fact]
    public async Task RemoveVirtualModel_matches_by_reference_and_validation_throws()
    {
        var rt = TestModelRuntime.Create();
        var def = Def();
        var clone = Def();
        Assert.True(rt.AddVirtualModel(def));
        Assert.False(rt.RemoveVirtualModel(clone));
        Assert.True(rt.RemoveVirtualModel(def));
        Assert.False(rt.RemoveVirtualModel(def));
        Assert.Empty(await rt.GetModelsAsync("faux", CancellationToken.None));
        Assert.Empty(await rt.GetAvailableAsync(CancellationToken.None));

        Assert.Throws<ArgumentNullException>(() => rt.AddVirtualModel(null!));
        Assert.Throws<ArgumentException>(() => rt.AddVirtualModel(Def(provider: "")));
        Assert.Throws<ArgumentException>(() => rt.AddVirtualModel(Def(id: "")));
        Assert.Throws<ArgumentException>(() => rt.AddVirtualModel(new VirtualModelDefinition
        {
            Provider = "faux", Id = "x", Name = "x", Route = null!,
        }));
        Assert.Throws<ArgumentNullException>(() => rt.RemoveVirtualModel(null!));
    }
}
