using System;

namespace PiUnityAgent.Runtime.Types;

// 四个窄接口（Contracts/INarrowPorts.cs）的值依赖：ProviderInfo / CustomProvider / LlmGatewayOptions。
// 出处：37 §三（ProviderInfo）/ §四（LlmGatewayOptions）/ §六（CustomProvider）；AuthScheme 是枚举，在 Enums.cs。
// 默认值口径（spec §4.2 / D-274）：禁 required；本文件零 null!（三个类型全由调用方给值，没有"空值无效"的成员）。

/// <summary>目录里的一个厂商条目（37 §三，4 字段）。</summary>
/// <remarks>凭据状态不在这里——"该厂商配没配 key"要去 <c>ICredentialStore</c> 查（37 §十二 待定 5，判"不含"）。</remarks>
public sealed record ProviderInfo(
    string Name,
    string DisplayName,
    string? DefaultBaseUrl,
    bool IsCustom);

/// <summary>mod 注册一个 OpenAI 兼容服务时要给的配置（37 §六，5 字段）。</summary>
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
    string? ApiKeyHeaderName);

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
