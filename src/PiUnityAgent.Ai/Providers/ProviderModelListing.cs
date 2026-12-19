using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Providers.Auth;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Ai.Providers;

/// <summary>
/// 动态模型目录统一拉取器（spec §4.3）：14 家内置 provider 的 <c>FetchModels</c> 共用。
/// 网络只走宿主注入的 <see cref="RefreshModelsContext.Fetch"/>（Ai 不引用 HttpClient）；
/// 覆盖 OpenAI 兼容 / Anthropic / Google / OpenRouter / Vercel 五种响应形态，
/// 静态目录 <see cref="ModelCatalog"/> 命中优先复用，否则按默认值构造新 <see cref="Model"/>。
/// </summary>
internal static class ProviderModelListing
{
    private const int MaxResponseBytes = 8 * 1024 * 1024;
    private const int ErrorSnippetLength = 200;
    private const int DefaultContextWindow = 128000;
    private const int DefaultMaxTokens = 16384;
    private const int MaxPages = 10;

    /// <summary>默认排除的非对话模型 id 关键词（不区分大小写）。</summary>
    private static readonly string[] NonChatKeywords =
    {
        "embedding",
        "tts",
        "whisper",
        "dall-e",
        "gpt-image",
        "sora",
        "realtime",
        "audio",
        "moderation",
        "transcribe",
        "asr",
        "rerank",
        "grok-imagine",
        "imagen",
    };

    /// <summary>
    /// 静态目录 id→Model 缓存（每 provider 只构建一次）：避免列表逐条 <see cref="BuildModel"/>
    /// 时重复解析嵌入资源（openrouter / vercel-ai-gateway 等目录数百条）。
    /// </summary>
    private static readonly ConcurrentDictionary<string, Lazy<IReadOnlyDictionary<string, Model>>> StaticCatalogCache =
        new(StringComparer.Ordinal);

    /// <summary>从刷新上下文取 API key；非 <see cref="ApiKeyCredential"/> 或无 key 返回 null（OAuth 凭据不算 key）。</summary>
    public static string? ApiKeyOf(RefreshModelsContext context)
        => (context.Credential as ApiKeyCredential)?.Key;

    /// <summary>accept + 有 key 才加 Bearer authorization；匿名厂商无 key 不抛。</summary>
    public static FetchHeaders OptionalBearerHeaders(string? apiKey)
    {
        var headers = JsonHeaders();
        if (!string.IsNullOrEmpty(apiKey)) headers["authorization"] = $"Bearer {apiKey}";
        return headers;
    }

    /// <summary>accept + Bearer authorization；缺 key 抛 <see cref="ModelsErrorCode.Auth"/>。</summary>
    public static FetchHeaders BearerHeaders(string? apiKey, string providerId)
        => BearerHeaders(apiKey, providerId, credential: null);

    /// <summary>按刷新上下文构建 Bearer 头；OAuth 凭据抛"仅支持 API key"的 Auth 错。</summary>
    public static FetchHeaders BearerHeaders(RefreshModelsContext context, string providerId)
        => BearerHeaders(ApiKeyOf(context), providerId, context.Credential);

    /// <summary>accept + <c>x-api-key</c> + <c>anthropic-version</c>；缺 key 抛 Auth。</summary>
    public static FetchHeaders AnthropicHeaders(string? apiKey, string providerId)
        => AnthropicHeaders(apiKey, providerId, credential: null);

    /// <summary>按刷新上下文构建 Anthropic 头；OAuth 凭据抛"仅支持 API key"的 Auth 错。</summary>
    public static FetchHeaders AnthropicHeaders(RefreshModelsContext context, string providerId)
        => AnthropicHeaders(ApiKeyOf(context), providerId, context.Credential);

    /// <summary>accept + <c>x-goog-api-key</c>；缺 key 抛 Auth。</summary>
    public static FetchHeaders GoogleHeaders(string? apiKey, string providerId)
        => GoogleHeaders(apiKey, providerId, credential: null);

    /// <summary>按刷新上下文构建 Google 头；OAuth 凭据抛"仅支持 API key"的 Auth 错。</summary>
    public static FetchHeaders GoogleHeaders(RefreshModelsContext context, string providerId)
        => GoogleHeaders(ApiKeyOf(context), providerId, context.Credential);

    private static FetchHeaders BearerHeaders(string? apiKey, string providerId, Credential? credential)
    {
        var key = RequireApiKey(apiKey, providerId, credential);
        var headers = JsonHeaders();
        headers["authorization"] = $"Bearer {key}";
        return headers;
    }

    private static FetchHeaders AnthropicHeaders(string? apiKey, string providerId, Credential? credential)
    {
        var key = RequireApiKey(apiKey, providerId, credential);
        var headers = JsonHeaders();
        headers["x-api-key"] = key;
        headers["anthropic-version"] = "2023-06-01";
        return headers;
    }

    private static FetchHeaders GoogleHeaders(string? apiKey, string providerId, Credential? credential)
    {
        var key = RequireApiKey(apiKey, providerId, credential);
        var headers = JsonHeaders();
        headers["x-goog-api-key"] = key;
        return headers;
    }

    /// <summary>
    /// GET 并解析 JSON：非 2xx 以 HTTP 状态 + 响应体前 200 字符抛 <see cref="ModelsErrorCode.Provider"/>；
    /// 非法 JSON 同码抛；<c>Fetch</c> 未注入同码抛。
    /// </summary>
    public static async Task<JsonNode> GetJsonAsync(
        RefreshModelsContext context,
        string providerId,
        string url,
        FetchHeaders headers)
    {
        var fetch = context.Fetch
            ?? throw new ModelsError(
                ModelsErrorCode.Provider,
                $"{providerId} models list requires host Fetch transport.");
        var request = new FetchRequest("GET", url, headers, ReadOnlyMemory<byte>.Empty);
        var options = new FetchOptions { MaxResponseBytes = MaxResponseBytes };

        await using var response = await fetch(request, options, context.CancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode < 200 || response.StatusCode >= 300)
        {
            var snippet = await ReadErrorSnippetAsync(response.Body).ConfigureAwait(false);
            var detail = snippet.Length == 0
                ? $"{providerId} models list: HTTP {response.StatusCode}"
                : $"{providerId} models list: HTTP {response.StatusCode} {snippet}";
            throw new ModelsError(ModelsErrorCode.Provider, detail);
        }

        string body;
        using (var reader = new StreamReader(response.Body, Encoding.UTF8))
        {
            body = await reader.ReadToEndAsync().ConfigureAwait(false);
        }

        try
        {
            return JsonNode.Parse(body)
                ?? throw new ModelsError(
                    ModelsErrorCode.Provider, $"{providerId} models list: invalid JSON");
        }
        catch (JsonException ex)
        {
            throw new ModelsError(
                ModelsErrorCode.Provider, $"{providerId} models list: invalid JSON", ex);
        }
    }

    /// <summary>拼接 provider BaseUrl 与以 <c>/</c> 开头的路径；BaseUrl 缺失抛 Provider。</summary>
    public static string CombineUrl(RefreshModelsContext context, string providerId, string path)
    {
        var baseUrl = (context.BaseUrl ?? string.Empty).TrimEnd('/');
        if (baseUrl.Length == 0)
        {
            throw new ModelsError(ModelsErrorCode.Provider, $"{providerId}: missing base URL");
        }
        return baseUrl + path;
    }

    /// <summary>id 小写后含任一非对话关键词即 true（embedding / tts / whisper / dall-e 等）。</summary>
    public static bool IsLikelyNonChat(string id)
    {
        var lower = id.ToLowerInvariant();
        foreach (var keyword in NonChatKeywords)
        {
            if (lower.Contains(keyword)) return true;
        }
        return false;
    }

    /// <summary>
    /// 构造列表条目：静态目录 <see cref="ModelCatalog.GetChatModels"/>（按 provider 缓存的
    /// id→Model 字典）命中则原样复用（保留完整元数据）；未命中按默认值
    /// （128000 / 16384 / 默认 api / 文本输入）新建。
    /// </summary>
    public static Model BuildModel(
        RefreshModelsContext context,
        string providerId,
        string id,
        string? displayName,
        string defaultApi,
        int contextWindow,
        int maxTokens,
        bool reasoning,
        ModelCost? cost = null,
        IReadOnlyList<ModelInputModality>? input = null)
    {
        if (StaticCatalogOf(providerId).TryGetValue(id, out var staticModel)) return staticModel;

        return new Model
        {
            Id = id,
            Name = string.IsNullOrEmpty(displayName) ? id : displayName,
            Api = defaultApi,
            Provider = providerId,
            BaseUrl = context.BaseUrl ?? string.Empty,
            ContextWindow = contextWindow > 0 ? contextWindow : DefaultContextWindow,
            MaxTokens = maxTokens > 0 ? maxTokens : DefaultMaxTokens,
            Reasoning = reasoning,
            Cost = cost ?? new ModelCost(),
            Input = input ?? new[] { ModelInputModality.Text },
        };
    }

    /// <summary>
    /// OpenAI 兼容 <c>{"data":[...]}</c> 列表解析：过滤空 id、<paramref name="keep"/> 与
    /// <see cref="IsLikelyNonChat"/>；保持响应顺序；缺 <c>data</c> 数组抛 Provider。
    /// </summary>
    public static async Task<IReadOnlyList<ProviderModel>> FetchOpenAiCompatibleAsync(
        RefreshModelsContext context,
        string providerId,
        string path,
        FetchHeaders headers,
        string defaultApi,
        Func<string, bool>? keep = null)
    {
        var url = CombineUrl(context, providerId, path);
        var root = await GetJsonAsync(context, providerId, url, headers).ConfigureAwait(false);
        if (root is not JsonObject rootObject || rootObject["data"] is not JsonArray data)
        {
            throw new ModelsError(
                ModelsErrorCode.Provider, $"{providerId} models list: missing \"data\" array");
        }

        var models = new List<ProviderModel>();
        foreach (var node in data)
        {
            if (node is not JsonObject entry) continue;
            var id = GetString(entry, "id");
            if (string.IsNullOrEmpty(id)) continue;
            if (!(keep?.Invoke(id!) ?? true)) continue;
            if (IsLikelyNonChat(id!)) continue;

            var name = GetString(entry, "name") ?? id;
            var contextWindow = GetInt(entry, "context_length") ?? GetInt(entry, "context_window") ?? 0;
            var maxTokens = GetInt(entry, "max_completion_tokens")
                ?? GetInt(entry, "max_output_tokens") ?? 0;
            var reasoning = GetBool(entry, "reasoning") ?? false;
            models.Add(BuildModel(
                context, providerId, id!, name, defaultApi, contextWindow, maxTokens, reasoning));
        }
        return models;
    }

    /// <summary>
    /// Anthropic <c>/v1/models?limit=1000</c> 列表解析：<c>data[].id</c> + <c>display_name</c>；
    /// <c>has_more == true</c> 且 <c>last_id</c> 非空时以 <c>&amp;after_id=</c> 续页（最多 10 页）；
    /// 跳过空 id 与 <see cref="IsLikelyNonChat"/>；保持响应顺序。
    /// </summary>
    public static async Task<IReadOnlyList<ProviderModel>> FetchAnthropicAsync(
        RefreshModelsContext context,
        string providerId,
        FetchHeaders headers)
    {
        var firstUrl = CombineUrl(context, providerId, "/v1/models?limit=1000");
        var url = firstUrl;
        var models = new List<ProviderModel>();
        string? previousLastId = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var root = await GetJsonAsync(context, providerId, url, headers).ConfigureAwait(false);
            if (root is not JsonObject rootObject || rootObject["data"] is not JsonArray data)
            {
                throw new ModelsError(
                    ModelsErrorCode.Provider, $"{providerId} models list: missing \"data\" array");
            }

            foreach (var node in data)
            {
                if (node is not JsonObject entry) continue;
                var id = GetString(entry, "id");
                if (string.IsNullOrEmpty(id) || IsLikelyNonChat(id!)) continue;

                var displayName = GetString(entry, "display_name");
                models.Add(BuildModel(
                    context, providerId, id!, displayName, "anthropic-messages", 0, 0, reasoning: false));
            }

            var hasMore = GetBool(rootObject, "has_more") == true;
            var lastId = GetString(rootObject, "last_id");
            if (!hasMore || string.IsNullOrEmpty(lastId)) break;
            if (string.Equals(lastId, previousLastId, StringComparison.Ordinal)) break;
            previousLastId = lastId;
            url = firstUrl + "&after_id=" + Uri.EscapeDataString(lastId!);
        }
        return models;
    }

    /// <summary>
    /// Google <c>/models?pageSize=1000</c> 列表解析：<c>models[].name</c> 去 <c>models/</c> 前缀作 id
    /// （空则跳过）；仅保留 <c>supportedGenerationMethods</c> 含 <c>generateContent</c> 的条目
    /// （字段缺失 = 不含）；<c>nextPageToken</c> 非空时以 <c>&amp;pageToken=</c> 续页（最多 10 页）；
    /// 保持响应顺序。
    /// </summary>
    public static async Task<IReadOnlyList<ProviderModel>> FetchGoogleAsync(
        RefreshModelsContext context,
        string providerId,
        FetchHeaders headers)
    {
        var firstUrl = CombineUrl(context, providerId, "/models?pageSize=1000");
        var url = firstUrl;
        var models = new List<ProviderModel>();
        string? previousPageToken = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var root = await GetJsonAsync(context, providerId, url, headers).ConfigureAwait(false);
            if (root is not JsonObject rootObject || rootObject["models"] is not JsonArray rows)
            {
                throw new ModelsError(
                    ModelsErrorCode.Provider, $"{providerId} models list: missing \"models\" array");
            }

            foreach (var node in rows)
            {
                if (node is not JsonObject entry) continue;
                var id = StripGoogleModelPrefix(GetString(entry, "name"));
                if (string.IsNullOrEmpty(id) || !SupportsGenerateContent(entry)) continue;

                var displayName = GetString(entry, "displayName");
                var contextWindow = GetInt(entry, "inputTokenLimit") ?? 0;
                var maxTokens = GetInt(entry, "outputTokenLimit") ?? 0;
                models.Add(BuildModel(
                    context, providerId, id!, displayName, "google-generative-ai",
                    contextWindow, maxTokens, reasoning: false));
            }

            var nextPageToken = GetString(rootObject, "nextPageToken");
            if (string.IsNullOrEmpty(nextPageToken)) break;
            if (string.Equals(nextPageToken, previousPageToken, StringComparison.Ordinal)) break;
            previousPageToken = nextPageToken;
            url = firstUrl + "&pageToken=" + Uri.EscapeDataString(nextPageToken!);
        }
        return models;
    }

    /// <summary>
    /// OpenRouter <c>/models</c> 列表解析：<c>data[].id</c> 非空且非 <see cref="IsLikelyNonChat"/>；
    /// <c>architecture.output_modalities</c> 存在但不含 <c>text</c> 跳过；
    /// <c>context_length</c> / <c>top_provider.max_completion_tokens</c> 映射上下文与输出上限；
    /// <c>pricing.prompt</c> / <c>pricing.completion</c>（每 token 美元）乘 1e6 作每百万 token 成本
    /// （负值为 OpenRouter 无固定价哨兵，溢出值一并归 0）；
    /// <c>supported_parameters</c> 含 <c>reasoning</c> / <c>include_reasoning</c> 标推理；
    /// <c>architecture.input_modalities</c> 含 <c>image</c> 时为文本+图片输入。保持响应顺序。
    /// </summary>
    public static async Task<IReadOnlyList<ProviderModel>> FetchOpenRouterAsync(
        RefreshModelsContext context,
        string providerId,
        FetchHeaders headers)
    {
        var url = CombineUrl(context, providerId, "/models");
        var root = await GetJsonAsync(context, providerId, url, headers).ConfigureAwait(false);
        if (root is not JsonObject rootObject || rootObject["data"] is not JsonArray data)
        {
            throw new ModelsError(
                ModelsErrorCode.Provider, $"{providerId} models list: missing \"data\" array");
        }

        var models = new List<ProviderModel>();
        foreach (var node in data)
        {
            if (node is not JsonObject entry) continue;
            var id = GetString(entry, "id");
            if (string.IsNullOrEmpty(id) || IsLikelyNonChat(id!)) continue;

            var architecture = entry["architecture"] as JsonObject;
            if (architecture?["output_modalities"] is JsonArray outputModalities
                && !ContainsString(outputModalities, "text"))
            {
                continue;
            }

            var name = GetString(entry, "name") ?? id;
            var contextWindow = GetInt(entry, "context_length") ?? 0;
            var maxTokens = GetInt(entry["top_provider"] as JsonObject, "max_completion_tokens") ?? 0;
            var supportedParameters = entry["supported_parameters"] as JsonArray;
            var reasoning = supportedParameters is not null
                && (ContainsString(supportedParameters, "reasoning")
                    || ContainsString(supportedParameters, "include_reasoning"));
            var pricing = entry["pricing"] as JsonObject;
            var cost = new ModelCost(
                Input: ToCostPerMillion(GetNumber(pricing, "prompt")),
                Output: ToCostPerMillion(GetNumber(pricing, "completion")),
                CacheRead: 0,
                CacheWrite: 0);
            IReadOnlyList<ModelInputModality> input =
                architecture?["input_modalities"] is JsonArray inputModalities
                && ContainsString(inputModalities, "image")
                    ? new[] { ModelInputModality.Text, ModelInputModality.Image }
                    : new[] { ModelInputModality.Text };

            models.Add(BuildModel(
                context, providerId, id!, name, "openai-completions",
                contextWindow, maxTokens, reasoning, cost, input));
        }
        return models;
    }

    /// <summary>
    /// Vercel AI Gateway <c>/v1/models</c> 列表解析：<c>data[].id</c> 非空且非
    /// <see cref="IsLikelyNonChat"/>，仅保留 <c>type == "language"</c>；
    /// <c>context_window</c> / <c>max_tokens</c> 映射上下文与输出上限；保持响应顺序。
    /// </summary>
    public static async Task<IReadOnlyList<ProviderModel>> FetchVercelAsync(
        RefreshModelsContext context,
        string providerId,
        FetchHeaders headers)
    {
        var url = CombineUrl(context, providerId, "/v1/models");
        var root = await GetJsonAsync(context, providerId, url, headers).ConfigureAwait(false);
        if (root is not JsonObject rootObject || rootObject["data"] is not JsonArray data)
        {
            throw new ModelsError(
                ModelsErrorCode.Provider, $"{providerId} models list: missing \"data\" array");
        }

        var models = new List<ProviderModel>();
        foreach (var node in data)
        {
            if (node is not JsonObject entry) continue;
            var id = GetString(entry, "id");
            if (string.IsNullOrEmpty(id) || IsLikelyNonChat(id!)) continue;
            if (!string.Equals(GetString(entry, "type"), "language", StringComparison.Ordinal)) continue;

            var name = GetString(entry, "name") ?? id;
            var contextWindow = GetInt(entry, "context_window") ?? 0;
            var maxTokens = GetInt(entry, "max_tokens") ?? 0;
            models.Add(BuildModel(
                context, providerId, id!, name, "anthropic-messages",
                contextWindow, maxTokens, reasoning: false));
        }
        return models;
    }

    private static FetchHeaders JsonHeaders() => new() { ["accept"] = "application/json" };

    /// <summary>每 provider 惰性构建一次静态 id→Model 字典（重复 id 保留首条，与顺序查找一致）。</summary>
    private static IReadOnlyDictionary<string, Model> StaticCatalogOf(string providerId)
        => StaticCatalogCache.GetOrAdd(
            providerId,
            id => new Lazy<IReadOnlyDictionary<string, Model>>(() => BuildStaticCatalog(id))).Value;

    private static IReadOnlyDictionary<string, Model> BuildStaticCatalog(string providerId)
    {
        var index = new Dictionary<string, Model>(StringComparer.Ordinal);
        foreach (var model in ModelCatalog.GetChatModels(providerId))
        {
            if (!index.ContainsKey(model.Id)) index[model.Id] = model;
        }
        return index;
    }

    private static string RequireApiKey(string? apiKey, string providerId, Credential? credential)
    {
        if (!string.IsNullOrEmpty(apiKey)) return apiKey!;
        if (credential is OAuthCredential)
        {
            throw new ModelsError(
                ModelsErrorCode.Auth,
                $"{providerId} model listing requires an API key; OAuth credentials are not supported.");
        }
        throw new ModelsError(ModelsErrorCode.Auth, $"{providerId}: missing API key");
    }

    private static async Task<string> ReadErrorSnippetAsync(Stream body)
    {
        using var reader = new StreamReader(body, Encoding.UTF8);
        var buffer = new char[ErrorSnippetLength];
        var read = await reader.ReadBlockAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
        return new string(buffer, 0, read).Trim();
    }

    /// <summary>去 Google 资源名前缀 <c>models/</c>；null / 空 / 仅为前缀返回 null。</summary>
    private static string? StripGoogleModelPrefix(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        const string prefix = "models/";
        var stripped = name!.StartsWith(prefix, StringComparison.Ordinal)
            ? name.Substring(prefix.Length)
            : name;
        return stripped.Length == 0 ? null : stripped;
    }

    /// <summary><c>supportedGenerationMethods</c> 为 JsonArray 且含 <c>generateContent</c>；缺失为 false。</summary>
    private static bool SupportsGenerateContent(JsonObject entry)
        => entry["supportedGenerationMethods"] is JsonArray methods
            && ContainsString(methods, "generateContent");

    private static string? GetString(JsonObject? owner, string key)
        => owner?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool? GetBool(JsonObject? owner, string key)
        => owner?[key] is JsonValue value && value.TryGetValue<bool>(out var parsed) ? parsed : null;

    private static int? GetInt(JsonObject? owner, string key)
    {
        if (owner?[key] is not JsonValue value) return null;
        if (value.TryGetValue<int>(out var parsed)) return parsed;
        if (value.TryGetValue<double>(out var number)
            && !double.IsNaN(number) && !double.IsInfinity(number)
            && number >= int.MinValue && number <= int.MaxValue)
        {
            return (int)number;
        }
        return null;
    }

    /// <summary>读取 JSON 数字或数字字符串（<see cref="CultureInfo.InvariantCulture"/>）；缺失/非法返回 null。</summary>
    private static double? GetNumber(JsonObject? owner, string key)
    {
        if (owner?[key] is not JsonValue value) return null;
        if (value.TryGetValue<double>(out var number))
        {
            return double.IsNaN(number) || double.IsInfinity(number) ? null : number;
        }
        if (value.TryGetValue<string>(out var text)
            && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && !double.IsNaN(parsed) && !double.IsInfinity(parsed))
        {
            return parsed;
        }
        return null;
    }

    /// <summary>
    /// 每 token 美元 → 每百万 token 成本：负值（OpenRouter <c>"-1"</c> 无固定价哨兵）归 0；
    /// 乘 1e6 后溢出为非有限值也归 0。
    /// </summary>
    private static double ToCostPerMillion(double? perToken)
    {
        if (perToken is not { } value || value <= 0 || double.IsNaN(value) || double.IsInfinity(value))
        {
            return 0;
        }
        var scaled = value * 1_000_000;
        return double.IsNaN(scaled) || double.IsInfinity(scaled) ? 0 : scaled;
    }

    /// <summary>JsonArray 是否含指定字符串（精确匹配）。</summary>
    private static bool ContainsString(JsonArray array, string expected)
    {
        foreach (var item in array)
        {
            if (item is JsonValue value && value.TryGetValue<string>(out var text)
                && string.Equals(text, expected, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }
}
