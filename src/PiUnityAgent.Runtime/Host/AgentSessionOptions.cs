using System;
using System.Collections.Generic;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host;

// 装配输入：单会话的 options（18 §二，11 个位置参数） + 每 mod root 一份的 PiSettings（18 §PiSettings）
// + 健康阈值 HealthPolicy（18 / 19 §B.6.10，D-268⑦） + 会话存储的实现面 ISessionStore（有意为空，TODO #16）。
// 默认值口径（spec §4.2 / D-274）：禁 required；非空 string = string.Empty；"没指定"用 null（null 表达"这个 mod 没有"，
// 空实现表达"有但是空的"——框架要能分辨并填默认值，所以四个可选集合 / 接口用 null，不编空实现）。

/// <summary>单会话的装配输入（18 §二，<b>11 个位置参数</b>，D-269①）。</summary>
/// <remarks>
/// <para><b>为什么是位置参数而不是 <c>required</c></b>（18 §二）：<c>required</c> 是 C# 11，而 mod 的代码在 Unity 内置编译器
/// （C# 9）里编。位置参数同样由编译器检查"三个必填 + 顺序"，而且 C# 9 就有。</para>
/// <para><b>为什么可选的四项是 <c>null</c> 而不是空实现</b>（18 §二）：<c>null</c> 表达"这个 mod 没有"，空实现表达
/// "有但是空的"——前者能被框架分辨并填默认值，后者不能。</para>
/// <para><b><see cref="DisplayName"/> 是第 11 个</b>（D-269①）：<c>18</c> 的十字段漏了它，而 <c>24</c> §3.1 把静态显示名归 R3。
/// <b>不能从 <see cref="SessionKey"/> 派生</b>：<c>SessionKey</c> 的形态是框架定的（<c>20</c> §10.2），拿它派生显示名等于
/// 把存储约定变成 UI 契约。</para>
/// </remarks>
public sealed record AgentSessionOptions(
    // —— 1–3 必填：位置参数，编译器检查 ——
    string SessionKey,                                 // 1  会话标识，GetOrCreate 的键（业务键，D-256）
    string SystemPrompt,                               // 2  人设正文，不是路径
    IReadOnlyList<ITool> Tools,                        // 3  与内置 6 个合并，同名覆盖（D-045）

    // —— 4–11 可选：位置参数带默认值（D-274 禁 required） ——
    ModelOptions? Model = null,                        // 4  null = 用全局默认模型
    string SaveRoot = "",                              // 5  空串 = persistentDataPath/PiUnityAgent（本层不用 null 表达"不指定"，D-274）
    ISessionStore? Store = null,                       // 6  null = 由 SaveRoot 造 JsonlSessionStore（D-043 seam）
    ThinkingLevel ThinkingLevel = ThinkingLevel.Medium, // 7  推理强度
    IReadOnlyList<IToolGuard>? Guards = null,          // 8  null = 无护栏
    IResourceSource? Resources = null,                 // 9  null = 只有人设，无世界书 / 技能
    IReadOnlyList<IExtension>? Extensions = null,      // 10 null = 无扩展
    string? DisplayName = null);                       // 11 null = UI 用 SessionKey 末段兜底

/// <summary>Host 级配置（18 §<c>PiSettings</c>，<b>4 个字段</b>）：每个 mod root 一份。</summary>
/// <remarks>
/// <para><b>不是进程级全局</b>：三个 mod 用同一份 PiUnityAgent，各自有各自的 <c>PiSettings</c>（<c>17</c> §二之二 4）。</para>
/// <para>与 <see cref="AgentSessionOptions"/> 的分工：前者是<b>每 mod root 一份</b>，后者是<b>单会话装配</b>。</para>
/// <para><b>不可变 + 显式展开</b>（D-042）：去掉了 pi <c>settingsManager</c> 的运行时可变与隐式回退；<c>ToOptions()</c> 的展开规则
/// 是 P5.1 的实现，不是本层的契约（<c>18</c> 待办 12）。</para>
/// </remarks>
public sealed record PiSettings
{
    /// <summary>空闲多久把会话冷存（卸 entries，保留 key）。</summary>
    /// <remarks>冷存的前提是"空闲超时<b>且</b>无订阅者"（17 §二之三 3）——有 UI 在看就不冷。</remarks>
    public TimeSpan ColdAfter { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>同时运行的 Session 上限（防线程池饥饿；17 L231）。</summary>
    public int MaxConcurrentRuns { get; init; } = 4;

    /// <summary>健康判定阈值（心跳 / 重启 / abort）。</summary>
    public HealthPolicy HealthPolicy { get; init; } = new();

    /// <summary><b>仅当某 Session 要求专用线程时</b>才生效。</summary>
    public TimeSpan IdleThreadTimeout { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>健康判定的阈值（18 §<c>PiSettings</c> / 19 §B.6.10，<b>3 个字段</b>，D-268⑦）。</summary>
/// <remarks>
/// <para><b>为什么是三个而不是 <c>18</c> 表格里的四个</b>：表里"心跳超时 / 失败上限 / 重启上限 / Abort 超时"的"失败上限"与
/// "重启上限"是同一件事的两种说法（连续失败 → 重启），D-268⑦ 收为 <c>MaxRestarts</c> 一个字段。</para>
/// <para><b>判定必须由框架做</b>（D-100）：「等了 2 秒」在 <c>Idle</c> 与 <c>WaitingMainThread</c> 下含义相反，外部拿
/// <c>LastHeartbeatTicks</c> 判不出来——所以阈值进 policy、判定结果作为 <c>Verdict</c> 出来。</para>
/// <para><b>三个默认值是 P5.1 的起步值，不是实测结论</b>：<c>14</c> L257 / <c>19</c> L2114 都写明"取值要实测最长合法步骤"。
/// <see cref="HeartbeatTimeout"/> 取 30 秒（<c>23</c> L1386 的原话），<see cref="MaxRestarts"/> 取 3（<c>14</c> L166
/// "连续崩溃 3 次 → 放弃"）；<see cref="AbortTimeout"/> 文档未给取值，暂定 5 秒。</para>
/// </remarks>
public sealed record HealthPolicy
{
    /// <summary>多久没心跳判定为卡死（<c>23</c> L1386：30 秒不跳就让监督者重启）。</summary>
    public TimeSpan HeartbeatTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>连续崩溃几次后放弃（不再自动重启，报 <c>Faulted</c>）。</summary>
    public int MaxRestarts { get; init; } = 3;

    /// <summary>Abort 内部收口的超时：到点标记隔离并继续，<b>不无限等</b>（23 §六）。</summary>
    public TimeSpan AbortTimeout { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>会话存储的实现面（<see cref="AgentSessionOptions.Store"/> 的类型，D-043 seam）。</summary>
/// <remarks>
/// <b>有意为空</b>：全仓只有名字、没有候选形状（<c>24-b</c> §五 已判"转出"，<c>TODO</c> #16）。写空接口让
/// <see cref="AgentSessionOptions.Store"/> 成立，但 P5.2 之前没人能实现它——这正是"装配骨架"（P5.1）与"事实层"（P5.2）
/// 分两步的原因。成员在 P5.2 写 <c>JsonlSessionStore</c> 时定；<b>本层不猜</b>。
/// </remarks>
public interface ISessionStore
{
}
