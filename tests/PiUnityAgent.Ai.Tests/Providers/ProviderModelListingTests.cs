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

    [Fact]
    public async Task FetchAnthropic_paginates_and_maps_models()
    {
        var fetch = new MockFetch();
        fetch.EnqueueText("""
        {"data":[{"id":"claude-a","display_name":"Claude A"}],"has_more":true,"last_id":"claude-a"}
        """);
        fetch.EnqueueText("""
        {"data":[{"id":"claude-b","display_name":"Claude B"}],"has_more":false}
        """);
        var context = Context(fetch.Fetch, "anthropic", "https://api.anthropic.com", new ApiKeyCredential("sk-ant"));
        var headers = ProviderModelListing.AnthropicHeaders(ProviderModelListing.ApiKeyOf(context), "anthropic");

        var models = await ProviderModelListing.FetchAnthropicAsync(context, "anthropic", headers);

        Assert.Equal(2, models.Count);
        var first = Assert.IsType<Model>(models[0]);
        Assert.Equal("claude-a", first.Id);
        Assert.Equal("Claude A", first.Name);
        Assert.Equal("anthropic-messages", first.Api);
        Assert.Equal(128000, first.ContextWindow);
        Assert.Equal(16384, first.MaxTokens);
        Assert.Equal("https://api.anthropic.com/v1/models?limit=1000", fetch.Requests[0].Url);
        Assert.Equal("https://api.anthropic.com/v1/models?limit=1000&after_id=claude-a", fetch.Requests[1].Url);
        Assert.Equal("sk-ant", fetch.Requests[0].Headers["x-api-key"]);
        Assert.Equal("2023-06-01", fetch.Requests[0].Headers["anthropic-version"]);
    }

    [Fact]
    public async Task FetchGoogle_paginates_and_filters_generate_content()
    {
        var fetch = new MockFetch();
        fetch.EnqueueText("""
        {"models":[
          {"name":"models/gemini-3-pro","displayName":"Gemini 3 Pro","inputTokenLimit":1000000,
           "outputTokenLimit":65536,"supportedGenerationMethods":["generateContent","countTokens"]},
          {"name":"models/text-embedding-004","supportedGenerationMethods":["embedContent"]}
        ],"nextPageToken":"p2"}
        """);
        fetch.EnqueueText("""
        {"models":[
          {"name":"models/gemini-2.5-flash","displayName":"Gemini 2.5 Flash","inputTokenLimit":1048576,
           "outputTokenLimit":65536,"supportedGenerationMethods":["generateContent"]}
        ]}
        """);
        var context = Context(fetch.Fetch, "google", "https://generativelanguage.googleapis.com/v1beta",
            new ApiKeyCredential("sk-goog"));
        var headers = ProviderModelListing.GoogleHeaders(ProviderModelListing.ApiKeyOf(context), "google");

        var models = await ProviderModelListing.FetchGoogleAsync(context, "google", headers);

        Assert.Equal(2, models.Count);
        var first = Assert.IsType<Model>(models[0]);
        Assert.Equal("gemini-3-pro", first.Id);
        Assert.Equal("Gemini 3 Pro", first.Name);
        Assert.Equal("google-generative-ai", first.Api);
        Assert.Equal(1000000, first.ContextWindow);
        Assert.Equal(65536, first.MaxTokens);
        var second = Assert.IsType<Model>(models[1]);
        Assert.Equal("gemini-2.5-flash", second.Id);
        Assert.Equal(
            "https://generativelanguage.googleapis.com/v1beta/models?pageSize=1000",
            fetch.Requests[0].Url);
        Assert.Equal(
            "https://generativelanguage.googleapis.com/v1beta/models?pageSize=1000&pageToken=p2",
            fetch.Requests[1].Url);
        Assert.Equal("sk-goog", fetch.Requests[0].Headers["x-goog-api-key"]);
    }

    [Fact]
    public async Task FetchAnthropic_and_Google_missing_arrays_are_errors()
    {
        var antFetch = new MockFetch();
        antFetch.EnqueueText("{}");
        var antContext = Context(antFetch.Fetch, "anthropic", "https://api.anthropic.com");
        var antEx = await Assert.ThrowsAsync<ModelsError>(() =>
            ProviderModelListing.FetchAnthropicAsync(antContext, "anthropic",
                ProviderModelListing.AnthropicHeaders("sk-ant", "anthropic")));
        Assert.Equal(ModelsErrorCode.Provider, antEx.Code);

        var googFetch = new MockFetch();
        googFetch.EnqueueText("{}");
        var googContext = Context(googFetch.Fetch, "google", "https://generativelanguage.googleapis.com/v1beta");
        var googEx = await Assert.ThrowsAsync<ModelsError>(() =>
            ProviderModelListing.FetchGoogleAsync(googContext, "google",
                ProviderModelListing.GoogleHeaders("sk-goog", "google")));
        Assert.Equal(ModelsErrorCode.Provider, googEx.Code);
    }
}
