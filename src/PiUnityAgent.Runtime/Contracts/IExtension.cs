using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Agent;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Contracts;

// 这一对接口的唯一形状：35 §七 / 24 §8.3.4（两处一致，2 + 19 成员）。
// IExtension 由 Task 6 提前建（IAgentSessionAdmin.RegisterExtensionAsync 的参数类型），Task 7 补 IExtensionHost 的 19 个成员。

/// <summary>mod 实现这个：一个扩展（35 §七，2 个成员）。</summary>
/// <remarks>
/// <b>短命契约</b>（35 §7.2）：<c>InitializeAsync</c> 返回后 8 个 <c>Register*</c> 抛 <c>ObjectDisposedException</c>；
/// <c>On</c> + 6 个 <c>OnXxx</c> + 3 个原语 + <c>Status</c> 不抛。
/// </remarks>
public interface IExtension
{
    /// <summary>拿注册面 / 订阅 / 拦截 / 原语，然后注册自己的一切。</summary>
    Task InitializeAsync(IExtensionHost host, CancellationToken ct);

    /// <summary>卸载扩展（与 <c>IAgentSessionAdmin.DisposeAsync</c> 的会话销毁是两件事）。</summary>
    ValueTask DisposeAsync();
}

/// <summary>框架提供给扩展的窄视图：8 注册 + 1 订阅 + 6 拦截 + 3 原语 + 1 只读（35 §七）。</summary>
/// <remarks>
/// <para><b>成员账：8 + 1 + 6 + 3 + 1 = 19</b>（<c>24</c> §8.3.4 与 <c>35</c> §七 一致）。</para>
/// <para><b><c>IExtension</c> 不是注册目标，<c>IExtensionHost</c> 才是</b>——前者是 mod 实现的，后者是框架提供的（D-199）。</para>
/// <para><b>6 个拦截点全在后台线程</b>（35 §六）：不许碰 Unity API；要数据从参数 / <see cref="Status"/> 拿；
/// 可以 <c>await</c>，但不许切主线程。</para>
/// <para><b>合并语义</b>（35 §五）：订阅全部调用、异常不传染；阻断型拦截（<c>OnBeforeToolCall</c> / <c>OnBeforeCompact</c> /
/// <c>OnBeforeNavigate</c> / <c>OnCacheWarmingDecision</c>）按注册顺序串行、任一拦即短路；改写型（<c>OnAfterToolCall</c> /
/// <c>OnThinkingLevelSelect</c>）按注册顺序接力。不用优先级——"注册顺序 + 短路"是无需协商的确定性。</para>
/// <para><b>短命契约的两半</b>（35 §7.2）：<c>InitializeAsync</c> 返回后，8 个 <c>Register*</c> 抛
/// <c>ObjectDisposedException</c>（运行中加工具会改 tools 数组 → 缓存失效）；<c>On</c> + 6 个 <c>OnXxx</c> +
/// 3 个原语 + <see cref="Status"/> 不抛（订阅不改任何表；原语不是注册）。</para>
/// </remarks>
public interface IExtensionHost
{
    // —— 注册面 · 8 个 ——

    /// <summary>注册一个工具。<paramref name="defaultActive"/> = 一开始就在这一轮的工具集里。</summary>
    void RegisterTool(ITool tool, bool defaultActive = true);

    /// <summary>注册一个工具护栏（24 §8.3.1，D-196：只做授权；拒绝理由回给模型）。</summary>
    /// <remarks>多个护栏并存时的合并语义文档未定（<c>35</c> §五 只写了拦截点）——本层只冻结签名，不发明规则。</remarks>
    void RegisterToolGuard(IToolGuard guard);

    /// <summary>注册一个提示词模板（展开型文本 → 一条 user message）。</summary>
    void RegisterPromptTemplate(IPromptTemplate template);

    /// <summary>注册一个处理型斜杠命令。</summary>
    void RegisterCommand(CommandDefinition command);

    /// <summary>注册一个上下文分段（只加不改，D-193）。</summary>
    void RegisterContextSection(IContextSection section);

    /// <summary>注册一个压缩策略（<c>24</c> §8.2.3：<c>Plan</c> 纯函数 + <c>SummarizeAsync</c>）。</summary>
    /// <remarks>多个策略并存时谁生效，文档未定（<c>35</c> §七 只给 <c>RegisterExactToolRepeatPolicy</c> 写了"至多一个"）——
    /// 本层只冻结签名，不发明规则。</remarks>
    void RegisterCompactionStrategy(ICompactionStrategy strategy);

    /// <summary>注册一个虚拟模型路由（<c>VirtualModelDefinition</c> 的 7 字段版，D-268）。</summary>
    void RegisterModelRouter(VirtualModelDefinition definition);

    /// <summary>注册精确重复调用策略（<c>36</c> §3.3，R16；<b>至多一个</b>，注册两个抛 <c>InvalidOperationException</c>）。</summary>
    void RegisterExactToolRepeatPolicy(IExactToolRepeatPolicy policy);

    // —— 订阅 · 1 个 ——

    /// <summary>订阅一类事件（全部回调；<b>回调异常不传染</b>，连失败 5 次退订，<c>21</c> §7.4）。</summary>
    /// <returns>与 session 同寿命的退订句柄。</returns>
    IDisposable On(AgentSessionEventKind kind, Action<AgentSessionEvent> handler);

    // —— 拦截 · 6 个（全部返回 IDisposable；handler 有返回值；全部跑在后台线程，不许碰 Unity API）——

    /// <summary>工具执行<b>前</b>拦（阻断型，串行、任一拦即短路）。</summary>
    /// <remarks><b>不能改参数</b>：<c>Core</c> 的 <c>BeforeToolCallResult</c> 只有 <c>{ Block, Reason, Terminate }</c>，
    /// 且它在参数校验<b>之后</b>才调。改参数用 <see cref="ITool.PrepareArguments"/>，改结果用 <see cref="OnAfterToolCall"/>。</remarks>
    IDisposable OnBeforeToolCall(Func<BeforeToolCallContext, CancellationToken, ValueTask<BeforeToolCallResult?>> handler);

    /// <summary>工具执行<b>后</b>改写结果（改写型，按注册顺序接力——后一个看到前一个改过的结果）。</summary>
    IDisposable OnAfterToolCall(Func<AfterToolCallContext, CancellationToken, ValueTask<AfterToolCallResult?>> handler);

    /// <summary>每次请求建立前选思考档位（改写型，接力）；返回 <c>null</c> = 不表态。</summary>
    IDisposable OnThinkingLevelSelect(Func<PrepareRequestContext, CancellationToken, ValueTask<ModelThinkingLevel?>> handler);

    /// <summary>压缩切点算完、真压之前（阻断型）：<b>只否决这一次</b>，换算法走 <see cref="RegisterCompactionStrategy"/>。</summary>
    IDisposable OnBeforeCompact(Func<CompactProposal, CancellationToken, ValueTask<CompactDecision>> handler);

    /// <summary>叶子移动前（阻断型）：决定世界漂移说明怎么写（<c>23</c> 附四 §七）。</summary>
    IDisposable OnBeforeNavigate(Func<NavigateProposal, CancellationToken, ValueTask<NavigateDecision>> handler);

    /// <summary>预热定时器到点、真发续命请求之前（阻断型，<b>不是每轮请求前</b>）；<b>同步</b> handler。</summary>
    /// <remarks>语义照搬 pi 四条（<c>23</c> §6.2.4）：扩展抛异常 → 回退框架决定；<c>Stop</c> 结束预热到下一次真实请求；
    /// 允许双向覆盖（框架说 <c>Stop</c>，扩展可说 <c>Warm</c>）；<c>ExtensionOverride</c> 要暴露给 UI。</remarks>
    IDisposable OnCacheWarmingDecision(Func<CacheWarmingDecisionEvent, CacheWarmingDecisionEventResult> handler);

    // —— 原语 · 3 个 ——

    /// <summary>存一条扩展私有状态，立刻落盘，不进模型上下文。<b>返回 void</b>（扩展写状态后不需要回读）。</summary>
    /// <remarks><b>同名不同形，见 D-269③</b>：<c>IToolContext.AppendEntry</c> 收 <c>object?</c>、返 <c>string</c>
    /// （工具要拿 <c>entryId</c> 回读，与 <c>GetCustomEntries</c> 配对）。<c>JsonNode</c> 是"已结构化"，
    /// <c>object?</c> 是"工具作者的便利"——两处故意不同，不要"统一"。</remarks>
    void AppendEntry(string customType, JsonNode data);

    /// <summary>读回自己的抽屉：当前分支 + 只返回 <c>custom</c> 类型 + 必须指定 <c>customType</c>。</summary>
    IReadOnlyList<CustomEntrySnapshot> GetCustomEntries(string customType, int max = 50);

    /// <summary>说一句话：落成 <c>custom_message</c> entry，按开关决定进不进上下文 / 摘要 / 叫不叫醒模型。</summary>
    Task InjectMessageAsync(InjectedMessage msg, CancellationToken ct = default);

    // —— 只读 · 1 个 ——

    /// <summary>会话状态快照（扩展在 <c>InitializeAsync</c> 里要判断"现在什么状态"：空闲 / 重试中）。</summary>
    AgentStatus Status { get; }
}
