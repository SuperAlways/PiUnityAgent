using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Contracts;

// 四个窄接口（37，A7 收口）：把 Ai 的全量门面削成"不给 mod 递刀"的最小面。
// 判据：D-085 密钥不出 Runtime / 19 A.5b 的三条边界 / 28 §4.0 的提示词注入场景；纪律：只削不加。
// 成员数：IModelCatalog 4 / ICredentialStore 4 / IModelCatalogAdmin 4 / ILlmGateway 1 = 13（37 §十）。
// 它们不在"9 个实现面接口"里——是能力成员的类型，不是 mod 实现的 seam（37 §十一）。

/// <summary>模型目录的只读面（37 §三，4 成员）。</summary>
public interface IModelCatalog
{
    /// <summary>目录里的厂商条目。凭据状态不在这里（要去 <see cref="ICredentialStore"/> 查）。</summary>
    IReadOnlyList<ProviderInfo> Providers { get; }

    /// <summary>某厂商的全部模型（内置 + 自定义 + 虚拟）。不过滤凭据。</summary>
    Task<IReadOnlyList<ModelInfo>> GetModelsAsync(string providerId, CancellationToken ct);

    /// <summary>全部厂商、凭据过滤后的可用模型。← <c>ListAvailableModelsAsync</c> 的委托目标（D-248）。</summary>
    Task<IReadOnlyList<ModelInfo>> GetAvailableAsync(CancellationToken ct);

    /// <summary>键 → 元数据。虚拟模型要先过 route（D-044 我们不做自动路由，<c>IsVirtual</c> 仅作标记）。</summary>
    ModelInfo? Resolve(ModelRef model);
}

/// <summary>凭据的管理面（37 §五，4 成员）：能查状态、能写 key、能测连通，<b>读不到明文</b>。</summary>
/// <remarks>
/// 三条边界（19 A.5b）：① key 的读写只在 <c>Admin</c>，<c>Read</c> 拿不到凭据；
/// ② <c>TestAsync</c> 真的发一次最小请求，<b>会花钱、不能轮询</b>；③ <c>RefreshModelsAsync</c> 失败不抛。
/// </remarks>
public interface ICredentialStore
{
    /// <summary>某厂商配没配、配的是哪一档（<c>None</c> 是值不是 <c>null</c>，D-244）。</summary>
    Task<CredentialStatus> GetStatusAsync(string providerId, CancellationToken ct);

    /// <summary>写一把 API key（<c>Ai</c> 的 <c>ModifyAsync</c> 削掉后留下的唯一写入口）。</summary>
    Task SetApiKeyAsync(string providerId, string apiKey, CancellationToken ct);

    /// <summary>清掉该厂商的 key。名字取 A.5b 的 <c>Clear</c>（<c>Remove</c> 听起来像"移除厂商"）。</summary>
    Task ClearApiKeyAsync(string providerId, CancellationToken ct);

    /// <summary>测连通：<b>真发一次小请求，会花钱</b>；<paramref name="modelId"/> 可空（不同模型的 endpoint 不同）。</summary>
    Task<ProbeResult> TestAsync(string providerId, string? modelId, CancellationToken ct);
}

/// <summary>模型目录的管理面（37 §六，4 成员）：自定义 provider / 模型 / 刷新。</summary>
/// <remarks>同步 / 异步的分界：<c>Upsert*</c> 同步（内存注册表）、<c>RefreshModelsAsync</c> 异步（联网）——与 <c>Ai</c> 的形状一致。</remarks>
public interface IModelCatalogAdmin
{
    /// <summary>注册（或覆盖）一个自定义 provider：baseUrl + 认证方式。</summary>
    void UpsertCustomProvider(CustomProvider provider);

    /// <summary>补一个自定义模型的能力元数据（context / thinking / 价格）。</summary>
    void UpsertCustomModel(string providerId, ModelInfo model);

    /// <summary><paramref name="modelId"/> = <c>null</c> → 删整个 provider。</summary>
    bool RemoveCustom(string providerId, string? modelId);

    /// <summary>联网拉 <c>{baseUrl}/models</c> 并返回每厂商 outcome；<c>null</c> = 全部厂商。</summary>
    /// <remarks>
    /// <para><c>Models</c> 只含本次拉取到的模型（不含静态目录）；非 <c>Ok</c> 时为空。</para>
    /// <para><b>失败不抛</b>：网络 / HTTP / 解析 / 鉴权等失败映射进 <see cref="ModelRefreshOutcome"/>（<c>Status = Failed</c>）；
    /// 未知 provider 或不支持模型列表 → <c>Unsupported</c>；无凭据且不支持匿名刷新 → <c>NoCredential</c>。
    /// <b>取消抛 <see cref="System.OperationCanceledException"/></b>。</para>
    /// </remarks>
    Task<ModelRefreshResult> RefreshModelsAsync(string? providerId, CancellationToken ct);
}

/// <summary>mod 在扩展里自己发一次 LLM 请求的旁路入口（37 §四，1 成员）。</summary>
/// <remarks>
/// <para><b>它不是"模型调用的替换点"</b>（D-246）：框架的 run 走 <c>Core.StreamFn</c>（不给 mod），
/// "接自研 provider"走 <see cref="IModelCatalogAdmin.UpsertCustomProvider"/>。
/// 真实消费点是 <c>ICompactionStrategy</c> 的"一次额外 LLM 调用"。</para>
/// <para><b>密钥不出 Runtime</b>（D-085）：mod 提供"请求体长什么样"，框架提供"发到哪、带什么凭据"。
/// 不流式——<c>SendRaw</c> 就是一次性的。</para>
/// </remarks>
public interface ILlmGateway
{
    /// <summary>发一次原始请求。payload 是请求体；URL 与认证由框架按 <paramref name="model"/> 补齐。</summary>
    Task<JsonNode> SendRawAsync(
        ModelRef model,
        JsonNode payload,
        LlmGatewayOptions? options,
        CancellationToken ct);
}
