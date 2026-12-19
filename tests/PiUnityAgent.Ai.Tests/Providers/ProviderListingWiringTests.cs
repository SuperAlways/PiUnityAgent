using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Providers.Auth;
using PiUnityAgent.Ai.Tests.Fakes;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Ai.Tests.Providers;

public class ProviderListingWiringTests
{
    private const string OpenAiJson = "{\"data\":[{\"id\":\"m\"}]}";
    private const string AnthropicJson = "{\"data\":[{\"id\":\"m\",\"display_name\":\"M\"}],\"has_more\":false}";
    private const string GoogleJson =
        "{\"models\":[{\"name\":\"models/m\",\"supportedGenerationMethods\":[\"generateContent\"]}]}";
    private const string OpenRouterJson =
        "{\"data\":[{\"id\":\"m\",\"architecture\":{\"output_modalities\":[\"text\"]}}]}";
    private const string VercelJson = "{\"data\":[{\"id\":\"m\",\"type\":\"language\"}]}";

    public static IEnumerable<object[]> Rows()
    {
        // providerId, anonymous, sample json, expected url, auth kind ("bearer" / "anthropic" / "google" / "none")
        yield return new object[] { "openai", false, OpenAiJson, "https://api.openai.com/v1/models", "bearer" };
        yield return new object[] { "anthropic", false, AnthropicJson, "https://api.anthropic.com/v1/models?limit=1000", "anthropic" };
        yield return new object[] { "deepseek", false, OpenAiJson, "https://api.deepseek.com/models", "bearer" };
        yield return new object[] { "google", false, GoogleJson, "https://generativelanguage.googleapis.com/v1beta/models?pageSize=1000", "google" };
        yield return new object[] { "groq", false, OpenAiJson, "https://api.groq.com/openai/v1/models", "bearer" };
        yield return new object[] { "fireworks", false, OpenAiJson, "https://api.fireworks.ai/inference/v1/models", "bearer" };
        yield return new object[] { "minimax", false, AnthropicJson, "https://api.minimax.io/anthropic/v1/models?limit=1000", "anthropic" };
        yield return new object[] { "moonshotai", false, OpenAiJson, "https://api.moonshot.ai/v1/models", "bearer" };
        yield return new object[] { "openrouter", true, OpenRouterJson, "https://openrouter.ai/api/v1/models", "none" };
        yield return new object[] { "qwen-token-plan", false, OpenAiJson, "https://token-plan.ap-southeast-1.maas.aliyuncs.com/compatible-mode/v1/models", "bearer" };
        yield return new object[] { "vercel-ai-gateway", true, VercelJson, "https://ai-gateway.vercel.sh/v1/models", "none" };
        yield return new object[] { "xai", false, OpenAiJson, "https://api.x.ai/v1/models", "bearer" };
        yield return new object[] { "xiaomi", false, OpenAiJson, "https://api.xiaomimimo.com/v1/models", "bearer" };
        yield return new object[] { "zai", false, OpenAiJson, "https://api.z.ai/api/coding/paas/v4/models", "bearer" };
    }

    private static IProvider CreateProvider(string id) => id switch
    {
        "openai" => OpenAiProvider.Create(),
        "anthropic" => AnthropicProvider.Create(),
        "deepseek" => DeepseekProvider.Create(),
        "google" => GoogleProvider.Create(),
        "groq" => GroqProvider.Create(),
        "fireworks" => FireworksProvider.Create(),
        "minimax" => MinimaxProvider.Create(),
        "moonshotai" => MoonshotProvider.Create(),
        "openrouter" => OpenRouterProvider.Create(),
        "qwen-token-plan" => QwenTokenPlanProvider.Create(),
        "vercel-ai-gateway" => VercelAiGatewayProvider.Create(),
        "xai" => XaiProvider.Create(),
        "xiaomi" => XiaomiProvider.Create(),
        "zai" => ZaiProvider.Create(),
        _ => throw new ArgumentOutOfRangeException(nameof(id), id, "unknown provider"),
    };

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task Built_in_provider_fetches_expected_url_and_auth(
        string id, bool anonymous, string json, string expectedUrl, string authKind)
    {
        var provider = CreateProvider(id);
        var refreshable = Assert.IsAssignableFrom<IRefreshableProvider>(provider);
        Assert.Equal(anonymous, refreshable.AllowsAnonymousRefresh);

        var fetch = new MockFetch();
        fetch.EnqueueText(json);
        var context = new RefreshModelsContext
        {
            Credential = anonymous ? null : new ApiKeyCredential("sk-test"),
            BaseUrl = provider.BaseUrl,
            Fetch = fetch.Fetch,
            AllowNetwork = true,
            CancellationToken = default,
            Publish = _ => Task.FromResult(true),
        };

        await refreshable.RefreshModelsAsync(context);

        Assert.Equal(expectedUrl, fetch.Requests[0].Url);
        switch (authKind)
        {
            case "bearer":
                Assert.Equal("Bearer sk-test", fetch.Requests[0].Headers["authorization"]);
                break;
            case "anthropic":
                Assert.Equal("sk-test", fetch.Requests[0].Headers["x-api-key"]);
                Assert.Equal("2023-06-01", fetch.Requests[0].Headers["anthropic-version"]);
                break;
            case "google":
                Assert.Equal("sk-test", fetch.Requests[0].Headers["x-goog-api-key"]);
                break;
            default:
                Assert.False(fetch.Requests[0].Headers.ContainsKey("authorization"));
                break;
        }
    }

    [Fact]
    public async Task Anthropic_oauth_credential_reports_that_listing_requires_an_api_key()
    {
        var credentials = new InMemoryCredentialStore();
        await credentials.ModifyAsync(
            "anthropic",
            _ => Task.FromResult<Credential?>(new OAuthCredential
            {
                RefreshToken = "refresh-token",
                AccessToken = "access-token",
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(),
            }));
        var fetch = new MockFetch();
        var models = new Models(new CreateModelsOptions { Credentials = credentials });
        models.SetProvider(AnthropicProvider.Create(oauthFetch: fetch.Fetch));

        var result = await models.RefreshAsync(new ModelsRefreshOptions
        {
            AllowNetwork = true,
            Providers = new[] { "anthropic" },
            Fetch = fetch.Fetch,
        });

        Assert.False(result.Aborted);
        Assert.DoesNotContain("anthropic", result.Skipped);
        var error = Assert.IsType<ModelsError>(Assert.Single(result.Errors).Value);
        Assert.Equal(ModelsErrorCode.Auth, error.Code);
        Assert.Contains("requires an API key", error.Message);
        Assert.Contains("OAuth credentials are not supported", error.Message);
        Assert.DoesNotContain("missing API key", error.Message);
        Assert.Equal(0, fetch.CallCount);
    }
}
