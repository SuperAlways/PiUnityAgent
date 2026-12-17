using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host;

// 装配输入：单会话的 options（18 §二 L216-232，3 个位置参数 + 9 个 init 属性 = 12 字段；第 12 个是 P6.3 的 CommandRunner）
// + 每 mod root 一份的 PiSettings（18 §PiSettings；P5.8 起 5 字段，含 RetryPolicy——TODO #53 关）
// + 健康阈值 HealthPolicy（18 / 19 §B.6.10；P5.8 起 4 字段，"失败上限"与"重启上限"按 TODO #52 裁决拆开）
// + 会话存储的实现面 ISessionStore（P5.2 定的 6 个成员，spec §4.3）。
// 默认值口径（spec §4.2 / D-274）：禁 required；非空 string = string.Empty；"没指定"用 null——18 §二 L232：
// `null` 表达"这个 mod 没有"，空实现表达"有但是空的"；前者能被框架分辨并填默认值，后者不能。

/// <summary>单会话的装配输入（18 §二 L216-232，<b>3 个位置参数 + 9 个 init 属性 = 12 字段</b>，D-269①；第 12 个 <see cref="CommandRunner"/> 是 P6.3 spec §5 加的）。</summary>
/// <remarks>
/// <para><b>只有三个必填是位置参数</b>（18 §二）：<c>required</c> 是 C# 11，mod 的代码在 Unity 内置编译器（C# 9）里编，
/// 编不过；位置参数同样由编译器检查"<b>三个必填</b> + 顺序"，而且是 C# 9 就有。</para>
/// <para><b>九个可选是 <c>init</c> 属性，不是位置参数</b>：mod 只写自己关心的那一项——
/// <c>new AgentSessionOptions(key, prompt, tools) { DisplayName = "药老" }</c>，不必给其余八项补位。</para>
/// <para><b>可选值用 <c>null</c> 而不是空实现</b>（18 §二 L232）：<c>null</c> 表达"这个 mod 没有"，空实现表达"有但是空的"——
/// 前者能被框架分辨并填默认值，后者不能。所以 <see cref="SaveRoot"/> 是 <c>string?</c>（<c>null</c> = 默认目录），
/// <b>不是</b> <c>""</c>——空串是一个"合法的根目录参数"，不是"没指定"。</para>
/// <para><b><see cref="DisplayName"/> 是第 11 个字段</b>（D-269①）：<c>18</c> 的十字段原缺它，而 <c>24</c> §3.1 把静态显示名归 R3。
/// <b>不能从 <see cref="SessionKey"/> 派生</b>：<c>SessionKey</c> 的形态是框架定的（<c>20</c> §10.2），拿它派生显示名等于
/// 把存储约定变成 UI 契约。</para>
/// <para><b><see cref="CommandRunner"/> 是第 12 个字段</b>（P6.3 spec §5）：<see cref="ICommandRunner"/> 是第 9 个 mod 实现面，
/// 由 mod 交进会话、框架只用不实现；<c>null</c> = 没有命令系统 → 不注册内置 <c>run_command</c>。</para>
/// </remarks>
public sealed record AgentSessionOptions(
    // —— 1–3 必填：位置参数，编译器检查 ——
    string SessionKey,                                 // 1  会话标识，GetOrCreate 的键（业务键，D-256）
    string SystemPrompt,                               // 2  人设正文，不是路径
    IReadOnlyList<ITool> Tools)                        // 3  与内置 5 个合并，同名覆盖（D-045；内置 5 个 = 28 v1.4，归 P6，39 §三之三）
{
    // —— 4–12 可选：init 属性，null = 不指定（18 §二）——

    /// <summary>模型策略（默认模型 + 权威 + 生成参数 + 恢复策略）；<c>null</c> = 用全局默认模型。</summary>
    public ModelOptions? Model { get; init; }

    /// <summary>会话文件根目录；<c>null</c> = <c>persistentDataPath/PiUnityAgent</c>（<b>不是</b> <c>""</c>：空串不是"没指定"）。</summary>
    public string? SaveRoot { get; init; }

    /// <summary>会话存储实现；<c>null</c> = 由 <see cref="SaveRoot"/> 造 <c>JsonlSessionStore</c>（D-043 seam）。</summary>
    public ISessionStore? Store { get; init; }

    /// <summary>推理强度（默认 <c>Medium</c>）。</summary>
    public ThinkingLevel ThinkingLevel { get; init; } = ThinkingLevel.Medium;

    /// <summary>写保护链；<c>null</c> = 无护栏。</summary>
    public IReadOnlyList<IToolGuard>? Guards { get; init; }

    /// <summary>人设 / 世界书 / 技能从哪读；<c>null</c> = 只有人设，无世界书与技能。</summary>
    public IResourceSource? Resources { get; init; }

    /// <summary>扩展实例（注册工具 / 钩子 / 填点位）；<c>null</c> = 无扩展。</summary>
    public IReadOnlyList<IExtension>? Extensions { get; init; }

    /// <summary>给人看的名字（"药老"，不是 <c>yaolao/chat</c>）；<c>null</c> = UI 用 <see cref="SessionKey"/> 末段兜底。</summary>
    public string? DisplayName { get; init; }

    /// <summary>命令系统（P6.3 spec §5）；<c>null</c> = 没有命令系统 → 不注册内置 <c>run_command</c> 工具。</summary>
    /// <remarks>
    /// <para>与 <see cref="Resources"/> / <see cref="Guards"/> / <see cref="Extensions"/> 同类的实现面 seam：
    /// 由 mod 交进会话，框架只用不实现（<see cref="ICommandRunner"/> 是第 9 个 mod 实现面）。</para>
    /// <para><b><c>null</c> 不注册 <c>run_command</c></b>（不是注册了再报错）：没有命令系统的会话，模型不该看到这个工具。</para>
    /// </remarks>
    public ICommandRunner? CommandRunner { get; init; }

    /// <summary>`options == null` 时的最小配置（P5.1 spec §4.6）：`SessionKey = key`、空系统提示、无自定义工具。</summary>
    /// <remarks>
    /// <para><b>归一化落在本类型，不在调用方</b>：结果就是一份 <see cref="AgentSessionOptions"/>，形状由本类型定义；
    /// <c>SessionHost</c>（P5.1 Task 6）只写 <c>options ?? AgentSessionOptions.Minimal(key)</c>，不必知道"最小"长什么样。</para>
    /// <para><b>"最小" = 只给三个必填</b>（spec §4.6）：九个 <c>init</c> 属性一个不指定——<c>null</c> 表达"这个 mod 没有"，
    /// 由使用方填默认（模型用全局默认模型、<see cref="SaveRoot"/> 用默认目录）。</para>
    /// <para><b>系统提示给空串、不给 <c>null</c></b>：<see cref="SystemPrompt"/> 是非空字段（18 §二 L216-232），
    /// 空串是"没有人设"；给 <c>null</c> 会让下游多一条"人设为 null"的分支。</para>
    /// </remarks>
    public static AgentSessionOptions Minimal(string key)
        => new(key, string.Empty, Array.Empty<ITool>());
}

/// <summary>Host 级配置（18 §<c>PiSettings</c>，<b>5 个字段</b>）：每个 mod root 一份。</summary>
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

    /// <summary>健康判定阈值（心跳 / 失败上限 / 重启 / abort）。</summary>
    public HealthPolicy HealthPolicy { get; init; } = new();

    /// <summary>自动重试策略（<c>23</c> §十：进 <c>PiSettings</c>（per-root）；P5.8 补第 5 个字段，<b>TODO #53 关</b>）。</summary>
    public RetryPolicy RetryPolicy { get; init; } = new();

    /// <summary><b>仅当某 Session 要求专用线程时</b>才生效。</summary>
    public TimeSpan IdleThreadTimeout { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>健康判定的阈值（18 §<c>PiSettings</c> / 19 §B.6.10，<b>4 个字段</b>；<b>TODO #52 已裁决</b>）。</summary>
/// <remarks>
/// <para><b>TODO #52 的裁决（P5.8，spec §4.11）</b>：<c>18</c> 表格里的「失败上限」与「重启上限」是两件事，已拆成两个字段——
/// <see cref="MaxConsecutiveFailures"/> 给 <c>RepeatedFailure</c> 判定用（连续失败 N 次 → <c>Faulted</c>），
/// <see cref="MaxRestarts"/> 留给 P5.9 的线程重启（连续崩溃 N 次 → 放弃自动重启）。原先把两者并成一个 <c>MaxRestarts</c>
/// 没有决策背书（<c>14</c> L166「连续崩溃 3 次 → 放弃」只给一个数，但两种读法都成立），不许继续并着。</para>
/// <para><b>判定必须由框架做</b>（D-100）：「等了 2 秒」在 <c>Idle</c> 与 <c>WaitingMainThread</c> 下含义相反，外部拿
/// <c>LastHeartbeatTicks</c> 判不出来——所以阈值进 policy、判定结果作为 <c>Verdict</c> 出来。</para>
/// <para><b>四个默认值是 P5.1 的起步值，不是实测结论</b>：<c>14</c> L257 / <c>19</c> L2114 都写明"取值要实测最长合法步骤"。
/// <see cref="HeartbeatTimeout"/> 取 30 秒（<c>23</c> L1386 的原话），<see cref="MaxRestarts"/> 与
/// <see cref="MaxConsecutiveFailures"/> 取 3（<c>14</c> L166 "连续崩溃 3 次 → 放弃"）；
/// <see cref="AbortTimeout"/> 文档未给取值，暂定 5 秒。</para>
/// </remarks>
public sealed record HealthPolicy
{
    /// <summary>多久没心跳判定为卡死（<c>23</c> L1386：30 秒不跳就让监督者重启）。</summary>
    public TimeSpan HeartbeatTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>连续失败几次判定为 <c>RepeatedFailure</c>（<b>失败上限 ≠ 重启上限</b>，<b>TODO #52 裁决</b>）。</summary>
    /// <remarks>与 <see cref="MaxRestarts"/> 是两个计数器：这个喂 <c>Supervisor.Evaluate</c> 的 <c>RepeatedFailure</c>；那个留给 P5.9 线程重启。</remarks>
    public int MaxConsecutiveFailures { get; init; } = 3;

    /// <summary>连续崩溃几次后放弃（不再自动重启，报 <c>Faulted</c>）。</summary>
    public int MaxRestarts { get; init; } = 3;

    /// <summary>Abort 内部收口的超时：到点标记隔离并继续，<b>不无限等</b>（23 §六）。</summary>
    public TimeSpan AbortTimeout { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>会话存储的实现面（<see cref="AgentSessionOptions.Store"/> 的类型，D-043 seam；<b>6 个成员</b>，spec §4.3）。</summary>
/// <remarks>
/// <para><b>P5.0 写它时是有意空的</b>：全仓只有名字、没有候选形状（<c>24-b</c> §五 已判"转出"，<c>TODO</c> #16）。写空接口让
/// <see cref="AgentSessionOptions.Store"/> 成立，但 P5.2 之前没人能实现它——这正是"装配骨架"（P5.1）与"事实层"（P5.2）
/// 分两步的原因。</para>
/// <para><b>6 个成员是 P5.2 首次定义的</b>（spec §4.3 / <c>39</c> §三之二 的 D5 行授权），不是"补了几个"：每一条都有出处（各成员上）。
/// <b>刻意不含</b>三个：<c>ReadHeader</c>（header 就是 <see cref="ReadAllAsync"/> 的第一个元素，多一个入口多一处能不一致）、
/// <c>UpdateEntry</c>（<c>20</c> §3.1：只要出现"改一条 entry"的 API，append-only 就名存实亡）、
/// <c>ReadTailAsync</c>（本层没有消费者：尾部与分页都走内存索引，而索引本来就要一次全量扫）。</para>
/// <para><b>成员数是契约</b>（<c>HostContractTests.SessionStore_has_6_members</c>）：加成员 = 改契约，要记 DECISIONS
/// 并同步改那条断言——但不许把断言放宽成"≥6"。</para>
/// </remarks>
public interface ISessionStore
{
    /// <summary>这份会话落盘在哪（<see cref="IFileStore"/> 口径的相对路径）；<b>内存实现返回 <c>null</c></b>。</summary>
    /// <remarks>给导出默认路径与诊断包用（<c>23</c> 附六）；<c>null</c> = "这份会话没有文件"，不是"还没写"。</remarks>
    string? Location { get; }

    /// <summary>文件在不在（懒创建判定 + 恢复分支，<c>20</c> §11.1 的判定树）。</summary>
    /// <remarks>
    /// <para><b>同步属性、异步端口</b>：实现是 <see cref="IFileStore.ExistsAsync"/>，而实现类<b>只在第一次问盘</b>、之后是
    /// 内存读——所以一遍会话里最多一次同步等待。<b>前提是 <see cref="IFileStore.ExistsAsync"/> 对本地文件立即完成</b>
    /// （P5.9 的契约，见该成员）。</para>
    /// <para><b>调用方不许把它放进热路径</b>：逐帧（<c>SessionFile</c>）与逐 append（首条对话判定）都不许每次问
    /// <see cref="Exists"/>——一遍会话的常态答案由调用方自己那颗布尔记（<c>SessionFacts</c> 的"已写过 header"就是那颗）。</para>
    /// </remarks>
    bool Exists { get; }

    /// <summary>追加一条文件行（header 与 11 种 entry 都走它；一行一次 append，<b>行尾的 <c>\n</c> 才是 commit point</b>）。</summary>
    /// <remarks>出处：<c>20</c> §6.0 写入三步的 ②。写失败要让调用方回滚内存索引（该条不进索引）——否则内存里会有一条
    /// <c>parentId</c> 指向文件里不存在的节点。</remarks>
    Task AppendAsync(FileEntry entry, CancellationToken ct);

    /// <summary>读回整个文件（<b>第 0 个元素是 header</b>，其后按文件顺序是 11 种 entry）。</summary>
    /// <remarks>
    /// <para>出处：磁盘恢复 / 冷唤醒 / <b>建索引</b>（<c>20</c> §11.2、§12.3）。</para>
    /// <para><b>两种坏行待遇不同</b>（<c>20</c> §1.4）：header 无效 → 抛 <see cref="System.IO.InvalidDataException"/>
    /// （玩家的资产坏了必须知道）；中间某行坏 → 跳过 + 计数（丢一条比整段打不开好）。文件不存在 → 空列表，不抛。</para>
    /// </remarks>
    Task<IReadOnlyList<FileEntry>> ReadAllAsync(CancellationToken ct);

    /// <summary>把已写的内容刷到物理介质（关闭五步的第 ③ 步，<c>23</c> 附二）。</summary>
    /// <remarks>内存实现是 no-op；真的 <c>Flush(true)</c> 在 <see cref="IFileStore.FlushAsync"/> 的实现里。</remarks>
    Task FlushAsync(CancellationToken ct);

    /// <summary>删掉这份会话的文件（"把这个档的会话彻底删了"，<c>20</c> §3.3 的三条删除路径之一）。</summary>
    /// <remarks>文件不存在不报错（幂等）——与 <see cref="IFileStore.DeleteAsync"/> 同口径。</remarks>
    Task DeleteAsync(CancellationToken ct);
}
