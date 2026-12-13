using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Contracts;

/// <summary>管理面：注册扩展、重载资源、导出、诊断、销毁（19 A.5，<b>9 个成员</b>）。</summary>
/// <remarks>
/// <para><b>面的判据</b>：Admin = 改的是"框架自己的装配"而不是会话内容（24 §三）。</para>
/// <para><b>key 的读写只在这个面</b>（<c>Credentials</c>）：Read 拿不到凭据，物理上不给你递刀（19 A.5b 边界 1）。</para>
/// </remarks>
public interface IAgentSessionAdmin
{
    /// <summary>运行期追加一个扩展（串行生效）。<c>IExtension</c> 属 R2，不是 R3 的装配契约。</summary>
    Task RegisterExtensionAsync(IExtension ext, CancellationToken ct);

    /// <summary>只重读磁盘，<b>不动扩展</b>（枚举里没有 <c>Extensions</c> 是刻意的，19 A.5c）。</summary>
    Task ReloadAsync(ReloadScope scope, CancellationToken ct);

    /// <summary>有没有扩展给这个事件类型挂了钩子——先问再构造（省构造成本）。</summary>
    bool HasExtensionHandlers(AgentSessionEventKind kind);

    /// <summary>导出当前分支为 JSONL，返回写出的路径。要求空闲。</summary>
    Task<string> ExportJsonlAsync(string? outputPath, CancellationToken ct);

    /// <summary>本地排障包（含脱敏，<b>不上传</b>）。</summary>
    Task<Diagnostics> BuildDiagnosticsAsync(CancellationToken ct);

    /// <summary>隔离区的<b>人工</b>裁决（23 §七）：补一条 tool_result + 解除"暂停后续 Accumulative 写"。</summary>
    /// <remarks><c>Retry</c> 只能由人点——"再写一次"是框架唯一不敢自动做的事。建议要求空闲。</remarks>
    Task ResolveQuarantineAsync(string inputId, QuarantineVerdict verdict, string? note, CancellationToken ct);

    /// <summary>凭据管理面（写 key、查状态、测连通）。<b>读不到明文</b>。</summary>
    ICredentialStore Credentials { get; }

    /// <summary>模型目录管理面（自定义 provider / 模型 / 刷新）。</summary>
    IModelCatalogAdmin ModelCatalogAdmin { get; }

    /// <summary>销毁会话（五步，见 23 附二）。</summary>
    /// <remarks>
    /// 与 <see cref="System.IAsyncDisposable.DisposeAsync"/> 的签名重合，C# 会把两个要求合并成一个实现要求——
    /// <b>这是有意的</b>，本声明保留在 Admin 上（Admin 的 9 个成员含它）。
    /// </remarks>
    ValueTask DisposeAsync();
}
