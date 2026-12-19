using System;
using System.Collections.Generic;

namespace PiUnityAgent.Runtime.Types;

// 四个窄接口（Contracts/INarrowPorts.cs）的值依赖：ProviderInfo / CustomProvider / LlmGatewayOptions；
// 以及 IModelCatalogAdmin.RefreshModelsAsync 的结果 DTO：ModelRefreshStatus / ModelRefreshResult / ModelRefreshOutcome。
// 出处：37 §三（ProviderInfo）/ §四（LlmGatewayOptions）/ §六（CustomProvider）；AuthScheme 是枚举，在 Enums.cs。
// 默认值口径（spec §4.2 / D-274）：禁 required；输入类型零 null!（三个类型全由调用方给值，没有"空值无效"的成员）。

/// <summary>自定义 provider 支持的消息格式 / 协议取值（<see cref="CustomProvider.Api"/>）。</summary>
public static class CustomProviderApis
{
    /// <summary>OpenAI Chat Completions 兼容（默认）。</summary>
    public const string OpenAiCompletions = "openai-completions";

    /// <summary>Anthropic Messages。</summary>
    public const string AnthropicMessages = "anthropic-messages";

    /// <summary>Google Generative AI（Gemini）。</summary>
    public const string GoogleGenerativeAi = "google-generative-ai";

    /// <summary><paramref name="api"/> 是否三种受支持协议之一。</summary>
    public static bool IsSupported(string? api)
        => api is OpenAiCompletions or AnthropicMessages or GoogleGenerativeAi;
}

/// <summary>目录里的一个厂商条目（37 §三，4 字段 + 能力位）。</summary>
/// <remarks>凭据状态不在这里——"该厂商配没配 key"要去 <c>ICredentialStore</c> 查（37 §十二 待定 5，判"不含"）。</remarks>
public sealed record ProviderInfo(
    string Name,
    string DisplayName,
    string? DefaultBaseUrl,
    bool IsCustom)
{
    /// <summary>该厂商是否支持联网拉取模型列表（实现 <c>IRefreshableProvider</c>）。</summary>
    public bool SupportsModelListing { get; init; }
}

/// <summary>mod 注册一个 OpenAI 兼容服务时要给的配置（37 §六，5 字段 + <see cref="Api"/>）。</summary>
/// <remarks>
/// <para><b>只收配置，不收 <c>IProvider</c></b>：完全自己实现 provider 要 mod 实现 <c>IAssistantMessageEventStream</c>，
/// 那是 <c>Ai</c> 的内部形状，不该穿过 Runtime（37 §六；纪律"只削不加"）。</para>
/// <para><c>ApiKeyHeaderName</c> 只在 <c>Scheme == AuthScheme.ApiKeyHeader</c> 时有意义（<c>x-api-key</c> 等）。</para>
/// </remarks>
public sealed record CustomProvider(
    string Name,
    string DisplayName,
    string BaseUrl,
    AuthScheme Scheme,
    string? ApiKeyHeaderName)
{
    /// <summary>消息格式 / 协议；默认 openai-completions。取值见 <see cref="CustomProviderApis"/>。</summary>
    public string Api { get; init; } = CustomProviderApis.OpenAiCompletions;
}

/// <summary><c>ILlmGateway.SendRawAsync</c> 的可选项（37 §四，2 字段）。</summary>
/// <remarks>
/// 只留"mod 真需要调的"：<c>07</c> 的 <c>FetchOptions</c> 有 7 个，其中 <c>Env</c> 会泄漏环境变量、
/// <c>Kind</c> 是传输层选择（宿主的事）、三个超时分开是因为流式有首字节 / 空闲两种语义——本接口不流式，一个 <c>Timeout</c> 够。
/// </remarks>
public sealed record LlmGatewayOptions
{
    /// <summary>整次请求的超时；<c>null</c> = 框架默认。</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>响应体字节上限；<c>null</c> = 框架默认。</summary>
    public int? MaxResponseBytes { get; init; }
}

/// <summary>单个厂商的模型列表刷新状态（IModelCatalogAdmin.RefreshModelsAsync 的 outcome）。</summary>
public enum ModelRefreshStatus
{
    Ok,
    NoCredential,   // 未配置凭据且不支持匿名刷新
    Unsupported,    // provider 不存在，或不支持模型列表
    Failed,         // 网络 / HTTP 非 2xx / 解析 / 鉴权等失败
}

/// <summary><c>IModelCatalogAdmin.RefreshModelsAsync</c> 的结果：每个目标厂商一条 <see cref="ModelRefreshOutcome"/>。</summary>
public sealed record ModelRefreshResult(IReadOnlyList<ModelRefreshOutcome> Providers);

/// <summary>单个厂商的模型列表刷新结果：状态、本次拉取的模型清单与失败消息。</summary>
public sealed record ModelRefreshOutcome(
    string ProviderId,
    ModelRefreshStatus Status,
    IReadOnlyList<ModelInfo> Models,
    string? Error);
