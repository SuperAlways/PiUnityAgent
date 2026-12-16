using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Contracts;

/// <summary>读面：看快照 / 消息 / 查询 / 订阅（19 A.3，<b>23 个成员</b>）。</summary>
/// <remarks>
/// <para><b>面的判据</b>：Read = 不改任何状态（24 §三）。唯一有副作用的成员是 <c>Subscribe</c>（注册监听）。
/// 写世界的 <c>RunToolAsync</c> 不在这里，在 <c>IAgentSessionControl</c>（D-266）。</para>
/// <para><b>为什么这些必须 async</b>：触及 entries / 投影 / 磁盘的方法都是 <c>Task</c>，本地队列查询不是（19 §三）。</para>
/// <para><b>成员数账</b>：21 个方法 / 属性 + 2 个窄接口能力（<c>ModelCatalog</c> / <c>LlmGateway</c>）= 23。</para>
/// </remarks>
public interface IAgentSessionRead
{
    // —— 快照 · 每帧一个引用 ——

    /// <summary>会话状态的只读快照（32 存值 + 3 派生，D-236）。</summary>
    AgentStatus Status { get; }

    /// <summary>消息列表（COW 只读；元素是 <c>Ai</c> 的抽象 <c>Message</c> —— 文档里的 <c>AgentMessage</c> 是它的别名）。</summary>
    IReadOnlyList<Message> Messages { get; }

    // —— 只读值 ——

    /// <summary>会话 id（第 3 层，与业务键无关）。</summary>
    string SessionId { get; }

    /// <summary>JSONL 文件路径；<c>null</c> = 还没落盘（内存会话）。</summary>
    string? SessionFile { get; }

    /// <summary>运行时改的名（<c>session_info</c> entry 的最新一条）。</summary>
    string? SessionName { get; }

    /// <summary>mod 在 options 里给的默认名。</summary>
    string? DisplayName { get; }

    // —— 同步查询（本地队列，不触盘、不跨线程）——

    /// <summary><c>ClearQueue</c> 的无损版：看一眼排着什么，但不清。</summary>
    IReadOnlyList<QueuedTrigger> GetQueued();

    // —— 查询 · async（触及 entries / 投影）——

    /// <summary>合并 + 凭据过滤后的可用模型（委托目标 <c>IModelCatalog.GetAvailableAsync</c>，D-248）。</summary>
    Task<IReadOnlyList<ModelInfo>> ListAvailableModelsAsync(CancellationToken ct);

    /// <summary>历史翻页（返回 entry 原料，不是投好的 UI 项）。</summary>
    /// <remarks>
    /// <para><b>只当前分支</b>：走 <c>EntryIndex.Path</c>（root→leaf），被放弃分支的 entry 不出现——
    /// 与 <c>ExportJsonlAsync</c> 同一口径（<c>23</c> 附六 §三）。</para>
    /// <para><b>不含 <see cref="SessionInfoEntry"/></b>：<c>Path</c> 按 D-282 跳过它。直接后果：
    /// <c>Kinds = { SessionInfo }</c> <b>恒空</b>——不是漏写，是"改名不是一条对话"。读名字走 <see cref="SessionName"/>。</para>
    /// <para><b><see cref="HistoryQuery.Kinds"/> <c>== null</c> = 除 <see cref="EntryKind.Custom"/> 外全部</b>，
    /// 不是"不过滤"（与 <see cref="GetRecentEntries"/> 同一语义，<c>19</c> v5.32 收口 / <c>20</c> §4.6.7）。</para>
    /// <para><b>分支外的 <see cref="HistoryQuery.Cursor"/> 抛 <see cref="ArgumentException"/></b>：游标域 = <b>当前分支上的 entryId</b>。
    /// 注意它与 <see cref="GetRecentEntries"/> 的 id <b>不互通</b>——后者按文件顺序、含被放弃分支，拿它返回的 id 当游标会抛。</para>
    /// </remarks>
    /// <exception cref="ArgumentException"><see cref="HistoryQuery.Cursor"/> 指向的条目不在当前分支上
    /// （被放弃的分支、被丢掉的孤立条目、别的会话的 id）。</exception>
    Task<HistoryPage> GetHistoryAsync(HistoryQuery q, CancellationToken ct);

    /// <summary>最近的若干条 entry，可按 kind 过滤。</summary>
    /// <remarks>
    /// <paramref name="kinds"/> 是 <c>IReadOnlyCollection</c> 不是 <c>IReadOnlySet</c>——
    /// 后者在 netstandard2.1 不存在（D-276）。
    /// <para><b><c>null</c> = 除 <c>Custom</c> 以外的全部，不是"不过滤"</b>（<c>19</c> v5.32 收口 / <c>20</c> §4.6.7，
    /// 与 <see cref="HistoryQuery.Kinds"/> 同一语义）：<c>custom</c> 是扩展的抽屉，默认暴露给所有人既吵又越界；
    /// 要读它必须显式把 <see cref="EntryKind.Custom"/> 放进 <paramref name="kinds"/>（R17 的排障路径靠这一条）。</para>
    /// <para>注意 <c>Subscribe</c> 的 <c>kinds = null</c> 是<b>全部</b>——事件不是抽屉，没有隐私问题。</para>
    /// </remarks>
    IReadOnlyList<SessionEntry> GetRecentEntries(int max = 50, IReadOnlyCollection<EntryKind>? kinds = null);

    /// <summary>资源目录（含 Prompts / Commands / Skills…）。</summary>
    Task<ResourceCatalog> GetResourceCatalogAsync(CancellationToken ct);

    /// <summary>工具目录快照（给 UI 列表 / 开关用，不含 <c>ITool</c> 实例）。</summary>
    Task<IReadOnlyList<ToolInfo>> GetToolCatalogAsync(CancellationToken ct);

    /// <summary>可回退的分叉点。</summary>
    Task<IReadOnlyList<ForkPoint>> GetForkPointsAsync(CancellationToken ct);

    /// <summary>会话统计（token / 成本 / 轮次）。</summary>
    Task<SessionStats> GetSessionStatsAsync(CancellationToken ct);

    /// <summary>上下文用量。</summary>
    Task<ContextUsage> GetContextUsageAsync(CancellationToken ct);

    /// <summary>上下文装配预览（发给模型之前长什么样）。</summary>
    Task<ContextPreview> BuildContextPreviewAsync(CancellationToken ct);

    /// <summary>流式中途的部分消息（只读副本，不是活引用；每帧最多构造一次，见 19 A.3 的实现约束）。</summary>
    Task<Message?> GetCurrentPartialAsync(CancellationToken ct);

    // —— 查询 · async（I 面自造，pi 无对应）——

    /// <summary>健康报告（本地判据，不上传）。</summary>
    Task<HealthReport> GetHealthAsync(CancellationToken ct);

    /// <summary>崩溃记录（限额 + 过期策略在实现侧）。</summary>
    Task<IReadOnlyList<CrashRecord>> GetCrashesAsync(CancellationToken ct);

    // —— 查询 · 同步（只依赖模型静态配置）——

    /// <summary>全部思考档位（不因模型而变；模型支持哪些看 <c>ModelInfo.ThinkingLevels</c>，D-243）。</summary>
    IReadOnlyList<ThinkingLevel> GetAvailableThinkingLevels();

    // —— 听 · 唯一有副作用的成员 ——

    /// <summary>订阅低频结构化事件。</summary>
    /// <remarks>
    /// 三条语义（19 A.3b）：① 回调<b>在主线程</b>触发；② <b>随帧分发</b>，延迟 ≤1 帧（不是即时推送）；
    /// ③ <b>只收低频结构化事件</b>，高频 delta 不走这里（P5.9 裁定不提供 <c>UiDelta</c>，D-289 维持）；
    /// 流式 UI 走 <c>GetCurrentPartialAsync</c>（每帧最多一次）+ <c>samples/L3_UiProjector</c> 的本地合并示范。
    /// <paramref name="kinds"/> = <c>null</c> 表示订阅全部；给了只推这几类。返回的 <see cref="IDisposable"/> 用于退订
    /// （<b>不是</b> <c>IAsyncDisposable</c>——退订是内存操作）。
    /// </remarks>
    IDisposable Subscribe(
        Action<AgentSessionEvent> listener,
        IReadOnlyCollection<AgentSessionEventKind>? kinds = null);

    // —— 窄接口 · 能力不是零件 ——

    /// <summary>模型目录（读面：列模型 / 解析元数据，写 key 不在这里）。</summary>
    IModelCatalog ModelCatalog { get; }

    /// <summary>mod 自己发一次 LLM 请求的旁路入口（密钥不出 Runtime，D-085）。</summary>
    ILlmGateway LlmGateway { get; }
}
