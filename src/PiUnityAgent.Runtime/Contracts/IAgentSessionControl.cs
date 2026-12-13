using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Contracts;

/// <summary>控制面：驱动 run、换模型、压缩、排队（19 A.4，<b>23 个成员</b>）。</summary>
/// <remarks>
/// <para><b>面的判据</b>：Control = 改会话状态 / 驱动运行（24 §三）。投递全部同步（走控制队列，轮次边界生效），
/// 只有真需要等结果的成员是 <c>Task</c>。</para>
/// <para><b>两处面归属的裁决</b>：<c>RunToolAsync</c> 在 Control 不在 Read（D-266：它执行工具、可能写世界）；
/// <c>NavigateTreeAsync</c> 在 Control 不在 Admin（v5.25：它移动 leafId，且玩家会直接用它）。</para>
/// </remarks>
public interface IAgentSessionControl
{
    // —— 运行（投递全部同步，主线程可直接调）——

    /// <summary>跑一轮。等整轮结束后返回结局。</summary>
    Task<RunResult> RunAsync(IAgentTrigger trigger, CancellationToken ct);

    /// <summary>插一句：<b>每个 turn 边界</b>取。</summary>
    EnqueueDisposition EnqueueSteer(IAgentTrigger trigger);

    /// <summary>补一句：<b>仅本轮将尽时</b>取。</summary>
    EnqueueDisposition EnqueueFollowUp(IAgentTrigger trigger);

    /// <summary>清空两个队列，返回被清掉的项（<c>GetQueued</c> 的有损版）。</summary>
    IReadOnlyList<QueuedTrigger> ClearQueue();

    /// <summary>中止当前 run（等它真停），并给出停在哪儿 / 有没有留下未决写的报告。</summary>
    Task<AbortResult> AbortAsync(AbortReason reason = AbortReason.Caller);

    /// <summary>等到空闲（run / 压缩 / 重试都没有在跑）。</summary>
    Task WaitForIdleAsync(CancellationToken ct);

    // —— 工具集（同步生效：下一次请求前写一条 SystemMessage.ToolsAdded/Removed）——

    /// <summary>改这一轮给模型看哪些工具，返回实际生效的集合（未注册的名字被忽略并产一条 diagnostic）。</summary>
    IReadOnlyList<string> SetActiveTools(IReadOnlyList<string> names);

    /// <summary>直接执行一个工具，<b>不过模型</b>（D-266）。补 pi 的 hidden 语义：不发给模型但能被程序调用。</summary>
    /// <remarks>
    /// 两条硬约束：① 必须走 Guard（不能绕过写保护）；② 不进对话历史（只产生 <c>tool_execution_*</c> 事件）。
    /// 真实场景：UI 点"一键送礼" / 过月先跑一个固定工具 / 调试手动触发。
    /// </remarks>
    Task<AgentToolResult> RunToolAsync(string name, JsonNode args, CancellationToken ct);

    // —— 模型与推理（同步投递：走控制队列，轮次边界生效）——

    /// <summary>切模型（同步投递；返回"立刻生效 / 排队 / 被拒"三种结局之一）。</summary>
    ModelChangeOutcome SetModel(ModelRef model);

    /// <summary>设思考档位，返回 clamp 后的实际值。</summary>
    ThinkingLevel SetThinkingLevel(ThinkingLevel level);

    /// <summary>改生成参数（仅 mod 开放的那些，内部按 ParamsOpenToPlayer 过滤），返回实际生效值。</summary>
    GenerationParams SetGenerationParams(GenerationParams p);

    /// <summary>限制 <c>SetModel</c> 的合法输入（空 = 不限；纯内存赋值），返回生效的集合。</summary>
    IReadOnlyList<ModelRef> SetModelScope(IReadOnlyList<ModelRef> scope);

    /// <summary>队列消费策略（pi 的 steeringMode + followUpMode 合成一个 record；默认照 pi：OneAtATime），返回生效值。</summary>
    QueuePolicy SetQueuePolicy(QueuePolicy policy);

    // —— 压缩与分支（默认 AfterRun，不打断正在生成的回复）——

    /// <summary>压缩（默认排队到本轮结束；<c>Interrupt</c> 是先 abort 再压）。</summary>
    Task<CompactionResult> CompactAsync(
        CompactionMode mode = CompactionMode.AfterRun,
        CompactionParameters? p = null,
        CancellationToken ct = default);

    /// <summary>局部取消压缩，<b>等它真停</b>（可能要断一次模型调用）。</summary>
    Task AbortCompactionAsync();

    /// <summary>取消分支摘要，语义同 <c>AbortCompactionAsync</c>，与压缩独立。</summary>
    Task AbortBranchSummaryAsync();

    /// <summary>开关自动压缩（配置变更，走控制队列），返回生效值。</summary>
    bool SetAutoCompactionEnabled(bool enabled);

    /// <summary>导航 = 移动 leafId（改会话状态，玩家会直接用它）。</summary>
    Task NavigateTreeAsync(string targetId, NavigateOptions opts, CancellationToken ct);

    // —— 重试与命名 ——

    /// <summary>开关自动重试（配置变更 → 控制队列），返回生效值。</summary>
    bool SetAutoRetryEnabled(bool enabled);

    /// <summary>放弃重试：run 以 Failed 结束；不影响压缩 / 分支总结。</summary>
    Task AbortRetryAsync();

    /// <summary>改会话名：追加一条 <c>session_info</c> entry（不进上下文）。</summary>
    void SetSessionName(string name);

    // —— 缓存预热（照搬 pi：off / streaming / idle；默认 streaming）——

    /// <summary>设缓存预热模式，返回生效值。</summary>
    CacheWarmingMode SetCacheWarmingMode(CacheWarmingMode mode);

    // —— 消息注入（替 pi 的 recordBashResult：执行归 mod，记录归框架）——

    /// <summary>注入一条消息。扩展在工具 / 命令 / 钩子里用 ctx 上的同名方法，语义完全一致（18 §三之二·补二）。</summary>
    Task InjectMessageAsync(InjectedMessage msg, CancellationToken ct);
}
