using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Providers.Auth;
using PiUnityAgent.Ai.Tests.Fakes;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Ai.Tests.Providers;

public class ProviderModelListingTests
{
    private static RefreshModelsContext Context(
        FetchFunction? fetch, string providerId, string? baseUrl, Credential? credential = null)
        => new()
        {
            Credential = credential,
            BaseUrl = baseUrl,
            Fetch = fetch,
            AllowNetwork = true,
            CancellationToken = default,
            Publish = _ => Task.FromResult(true),
        };

    [Fact]
    public async Task GetJson_throws_ModelsError_when_fetch_missing()
    {
        var context = Context(null, "demo", "https://demo.test/v1");
        var ex = await Assert.ThrowsAsync<ModelsError>(() =>
            ProviderModelListing.GetJsonAsync(context, "demo", "https://demo.test/v1/models",
                ProviderModelListing.OptionalBearerHeaders(null)));
        Assert.Equal(ModelsErrorCode.Provider, ex.Code);
        Assert.Contains("Fetch", ex.Message);
    }

    [Fact]
    public async Task GetJson_reports_http_status_and_invalid_json()
    {
        var fetch = new MockFetch();
        fetch.EnqueueText("denied", status: 401);
        var context = Context(fetch.Fetch, "demo", "https://demo.test/v1");
        var httpError = await Assert.ThrowsAsync<ModelsError>(() =>
            ProviderModelListing.GetJsonAsync(context, "demo", "https://demo.test/v1/models",
                ProviderModelListing.BearerHeaders("sk-demo", "demo")));
        Assert.Equal(ModelsErrorCode.Provider, httpError.Code);
        Assert.Contains("401", httpError.Message);

        var badJsonFetch = new MockFetch();
        badJsonFetch.EnqueueText("{not json");
        var badJson = await Assert.ThrowsAsync<ModelsError>(() =>
            ProviderModelListing.GetJsonAsync(Context(badJsonFetch.Fetch, "demo", "https://demo.test/v1"),
                "demo", "https://demo.test/v1/models",
                ProviderModelListing.BearerHeaders("sk-demo", "demo")));
        Assert.Equal(ModelsErrorCode.Provider, badJson.Code);
    }

    [Fact]
    public void Missing_api_key_throws_Auth_ModelsError()
    {
        var ex = Assert.Throws<ModelsError>(() => ProviderModelListing.BearerHeaders(null, "demo"));
        Assert.Equal(ModelsErrorCode.Auth, ex.Code);
    }

    [Fact]
    public async Task FetchOpenAiCompatible_parses_filters_and_uses_defaults()
    {
        var fetch = new MockFetch();
        fetch.EnqueueText("""
        {"data":[
          {"id":"gpt-4o","context_length":128000,"max_completion_tokens":16384},
          {"id":"text-embedding-3-small"},
          {"id":"tts-1"},
          {"id":"whisper-1"},
          {"id":"dall-e-3"}
        ]}
        """);
        var context = Context(fetch.Fetch, "demo", "https://demo.test/v1", new ApiKeyCredential("sk-demo"));
        var headers = ProviderModelListing.BearerHeaders(ProviderModelListing.ApiKeyOf(context), "demo");

        var models = await ProviderModelListing.FetchOpenAiCompatibleAsync(
            context, "demo", "/models", headers, defaultApi: "openai-completions");

        var model = Assert.IsType<Model>(Assert.Single(models));
        Assert.Equal("gpt-4o", model.Id);
        Assert.Equal("openai-completions", model.Api);
        Assert.Equal("demo", model.Provider);
        Assert.Equal("https://demo.test/v1", model.BaseUrl);
        Assert.Equal(128000, model.ContextWindow);
        Assert.Equal(16384, model.MaxTokens);
        Assert.Equal("Bearer sk-demo", fetch.Requests[0].Headers["authorization"]);
        Assert.Equal("application/json", fetch.Requests[0].Headers["accept"]);
    }

    [Fact]
    public async Task FetchOpenAiCompatible_reuses_static_catalog_model()
    {
        var staticModel = ModelCatalog.GetChatModels("openai")[0];
        var fetch = new MockFetch();
        fetch.EnqueueText(
            $"{{\"data\":[{{\"id\":\"{staticModel.Id}\",\"name\":\"renamed\"}},{{\"id\":\"brand-new\"}}]}}");
        var context = Context(fetch.Fetch, "openai", "https://api.openai.com/v1");

        var models = await ProviderModelListing.FetchOpenAiCompatibleAsync(
            context, "openai", "/models",
            ProviderModelListing.OptionalBearerHeaders(null), "openai-responses");

        Assert.Equal(2, models.Count);
        var reused = Assert.IsType<Model>(models[0]);
        Assert.Equal(staticModel.Name, reused.Name);
        Assert.Equal(staticModel.Api, reused.Api);
        Assert.Equal(staticModel.ContextWindow, reused.ContextWindow);
        var fresh = Assert.IsType<Model>(models[1]);
        Assert.Equal("brand-new", fresh.Id);
        Assert.Equal("openai-responses", fresh.Api);
        Assert.Equal(128000, fresh.ContextWindow);
        Assert.Equal(16384, fresh.MaxTokens);
        Assert.False(fresh.Reasoning);
        Assert.Equal("https://api.openai.com/v1", fresh.BaseUrl);
    }

    [Fact]
    public async Task FetchOpenAiCompatible_missing_data_array_is_error()
    {
        var fetch = new MockFetch();
        fetch.EnqueueText("{}");
        var context = Context(fetch.Fetch, "demo", "https://demo.test/v1");
        var ex = await Assert.ThrowsAsync<ModelsError>(() =>
            ProviderModelListing.FetchOpenAiCompatibleAsync(
                context, "demo", "/models",
                ProviderModelListing.OptionalBearerHeaders(null), "openai-completions"));
        Assert.Equal(ModelsErrorCode.Provider, ex.Code);
        Assert.Contains("data", ex.Message);
    }

    [Fact]
    public async Task FetchOpenAiCompatible_empty_data_returns_empty()
    {
        var fetch = new MockFetch();
        fetch.EnqueueText("{\"data\":[]}");
        var context = Context(fetch.Fetch, "demo", "https://demo.test/v1");

        var models = await ProviderModelListing.FetchOpenAiCompatibleAsync(
            context, "demo", "/models",
            ProviderModelListing.OptionalBearerHeaders(null), "openai-completions");

        Assert.Empty(models);
    }
}
