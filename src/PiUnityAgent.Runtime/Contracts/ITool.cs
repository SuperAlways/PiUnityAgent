using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Agent;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Contracts;

// 工具面：mod 实现的 ITool（8 成员）+ 工具执行时拿到的窄视图 IToolContext（8 成员）。
// 出处：ITool = 24 §8.2.1（D-270：8 个成员；24-b v1.2 起 §4.4 已改为 8，旧稿的"10"是笔误）；IToolContext = 23 L357（逐字）。
// 成员数：ITool 8 / IToolContext 8——反射断言钉住（ContractShapeTests）。
// 默认值口径（spec §4.2 / D-274）：禁 required；非空 string = string.Empty；列表 = Array.Empty<T>()。

/// <summary>mod 实现这个：一个工具（24 §8.2.1，<b>8 个成员</b>，D-270）。</summary>
/// <remarks>
/// <para><b>判据</b>（24 §8.2）：mod 只实现这一个接口，能不能做成一件事——能，工具是唯一"单独就能做事"的实现面。</para>
/// <para><b>没有 <c>Label</c> / <c>PromptSnippet</c> / <c>PromptGuidelines</c></b>：那三项是 <c>ToolInfo</c>（目录项）上的，
/// 由 <c>RegisterTool</c> 时从 <see cref="ToolInfo"/> 补齐，不是工具作者要实现的。</para>
/// <para><b><c>ReconcileAsync</c> 带默认实现</b>（<c>24</c> §8.2.1 的函数体）：默认返回 <c>Unknown</c>，所以工具作者
/// <b>不必</b>实现它。这是契约的一部分——"可选"降级为"必选"是 ① 层的设计变更，不是写法（详见该成员的 remarks）。</para>
/// </remarks>
public interface ITool
{
    /// <summary>工具名（模型看到的名字；同一会话内唯一）。</summary>
    string Name { get; }

    /// <summary>给模型看的说明（"什么时候该用它"）。</summary>
    string Description { get; }

    /// <summary>参数 JSON Schema（给 provider）。<b><c>JsonObject</c> 不是 <c>JsonNode</c></b>（D-260）：参数必然是对象。</summary>
    JsonObject Parameters { get; }

    /// <summary>副作用面（<see cref="SideEffectKind"/>，D-183）：默认 <c>Idempotent</c>。</summary>
    SideEffectKind SideEffect { get; }

    /// <summary>执行模式（<see cref="ToolExecutionMode"/>，D-118）：默认 <c>Sequential</c>——与 pi 相反。</summary>
    ToolExecutionMode ExecutionMode { get; }

    /// <summary>schema 校验前的一道加工（剥未声明字段等）；返回 <c>null</c> = 不加工（默认）。</summary>
    /// <remarks><b>入参是 <c>JsonObject</c></b>（D-261）：它与 <see cref="Parameters"/> 同源，加工对象就是按 schema 长的那份参数；
    /// 返回仍是 <c>JsonNode?</c>——"待校验值"要到校验时才要求是对象。</remarks>
    JsonNode? PrepareArguments(JsonObject raw);

    /// <summary>执行一次工具调用。抛异常照常抛——R2 的适配器负责归一成 <c>tool_execution_failed</c>（36 §5）。</summary>
    Task<AgentToolResult> ExecuteAsync(
        ToolInvocation invocation,
        IToolContext ctx,
        CancellationToken ct);

    /// <summary>恢复时"查回执"（23 §5.1，可选）：这个调用到底落没落地。</summary>
    /// <remarks>
    /// <para><b>默认体是契约，不是便利</b>（<c>24</c> §8.2.1）：实现 <see cref="ITool"/> 的 mod <b>不必</b>实现
    /// <c>ReconcileAsync</c>。默认返回 <see cref="ReconcileVerdict.Unknown"/>，含义是
    /// <b>"框架不替你查世界，直接隔离"</b>——不确定的写进隔离区让人裁决，而不是猜。</para>
    /// <para><b>没有默认体就变成必选</b>：每个 mod 都得写一个只会返回 <c>Unknown</c> 的方法，<c>Accumulative</c> 的作者还会
    /// 以为"框架会替我查"。那是另一个契约——"可选 → 必选"是 ① 层的决定，P5.0 无权改。</para>
    /// <para><c>Accumulative</c> 的工具<b>建议</b>覆盖它，否则崩溃后要人裁决（23 §5.2）。</para>
    /// <para><b>IL2CPP 对默认接口实现的支持要在 P5.9（Unity 真机阶段）实测</b>：Unity 2021.2+ 官方支持 DIM，但本库未实测。
    /// 若届时确实不可用，修法是<b>把 <c>ReconcileAsync</c> 拆成独立的可选接口</b>（如 <c>IReconcilableTool</c>），
    /// <b>不是</b>把它改成必选——"可选"是设计意图，换写法不能换语义。</para>
    /// </remarks>
    ValueTask<ToolReconcile> ReconcileAsync(
        ToolInvocation invocation,
        IToolContext ctx,
        CancellationToken ct)
        // 写法挤压（同 D-276 的先例）：`24` §8.2.1 原写 `ValueTask.FromResult(...)`，但 `ValueTask.FromResult`
        // 是 .NET 5 才有的静态方法，netstandard2.1 没有（D-278）——`24` L614 已改为等价的构造函数写法，这里与它一致。
        => new ValueTask<ToolReconcile>(new ToolReconcile(ReconcileVerdict.Unknown, null));
}

/// <summary>域 B 标记接口（P5.9，mod 实现面的第 8 个）：碰 <c>UnityEngine</c> 的工具与 <see cref="ITool"/> 一起实现。</summary>
/// <remarks>
/// <para><b>空标记，无成员</b>：mod 写 <c>class X : ITool, IMainThreadTool</c>；<see cref="ITool"/> 的 8 个成员一个不动，
/// <c>ToolInfo</c> 的 11 个字段也不动（<c>RunsOnMainThread</c> 已冻结，P5.9 起由 <c>tool is IMainThreadTool</c> 如实填写）。</para>
/// <para><b>为什么是标记接口而不是给 <see cref="ITool"/> 加 <c>RunsOnMainThread</c> 成员</b>：加成员会破 8 成员冻结、
/// 让既有 mod 源码编译不过；可选能力用独立接口表达（<c>24-b</c> §4.4 的 mod 实现面 7 → 8）。</para>
/// <para>运行时语义：<c>ToolRegistry</c> 对实现本接口的工具经注入的 <c>IMainThread</c> 把
/// <c>ExecuteAsync</c> / <c>ReconcileAsync</c> 编组到主线程；写保护预写仍在 loop 线程、派发之前。</para>
/// </remarks>
public interface IMainThreadTool
{
}

/// <summary>工具执行时拿到的窄视图（23 L357，<b>8 个成员</b>）。</summary>
/// <remarks>
/// <para><b>能力不是靠自觉，是靠不给句柄</b>（23 §5.0）：不给 <c>SessionFile</c> 路径、不给打开 entries 的入口、不给 <c>RunAsync</c>。</para>
/// <para><b>与 <c>ICommandContext</c> 的关系</b>：命令面 = 本接口 + <c>SetActiveTools</c> + <c>SetModel</c>（<c>24</c> §8.3.2 / D-197），
/// 所以 <c>ICommandContext : IToolContext</c>。</para>
/// </remarks>
public interface IToolContext
{
    /// <summary>业务键（<c>string</c>，D-256；形态如 <c>"yaolao/chat"</c>，不是 <c>StorageKey</c>）。</summary>
    string SessionKey { get; }

    /// <summary>会话状态快照（不是活引用）。</summary>
    AgentStatus Status { get; }

    /// <summary>loop 切好的只读副本（<c>AgentMessage</c> 是文档别名，代码里是 <see cref="Message"/>）。</summary>
    IReadOnlyList<Message> RecentMessages { get; }

    /// <summary>共享文档存储（<b>形状待 <c>TODO</c> 后补</b>，见 <see cref="ISharedDocumentStore"/>）。</summary>
    ISharedDocumentStore Documents { get; }

    /// <summary>存一条扩展私有状态，立刻落盘，不进模型上下文。<b>返回 entry id</b>（与 <see cref="GetCustomEntries"/> 配对）。</summary>
    /// <remarks><b>同名不同形，见 D-269③</b>：<c>IExtensionHost.AppendEntry</c> 收 <c>JsonNode</c>、返 <c>void</c>——
    /// 工具要拿 <c>entryId</c> 回读，扩展写状态后不需要回读。两处故意不同，不要"统一"。</remarks>
    string AppendEntry(string customType, object? data = null);

    /// <summary>说一句话：落成 <c>custom_message</c> entry，按开关决定进不进上下文 / 摘要 / 叫不叫醒模型。</summary>
    Task InjectMessageAsync(InjectedMessage msg, CancellationToken ct = default);

    /// <summary>读回自己的抽屉：当前分支 + 只返回 <c>custom</c> 类型 + 必须指定 <c>customType</c>。</summary>
    IReadOnlyList<CustomEntrySnapshot> GetCustomEntries(string customType, int max = 50);

    /// <summary>工具内部调另一个工具（D-170）：走完整管线（过 Guard、发事件、记 usage）。失败不抛，看 <c>IsError</c>。</summary>
    /// <remarks>配额：单次调用 ≤ 256 次、每调用参数 ≤ 8KB、总参数 ≤ 32KB、错误文本 ≤ 500 字符（23 §5.0 的四条规矩）。</remarks>
    ValueTask<AgentToolCallOutcome> ExecuteToolAsync(
        string name,
        JsonNode? args,
        CancellationToken ct = default);
}

/// <summary>共享文档存储（<see cref="IToolContext.Documents"/> 的类型）。</summary>
/// <remarks>
/// <b>有意为空</b>：<c>23</c> L357 的 <c>IToolContext</c> 引用了它，但全仓零形状（形状待 <c>TODO</c> 后补）。
/// 先占住类型名，让 <c>IToolContext</c> 的 8 个成员成立；成员等文档给出语义后再补，补成员不改成员数账（本接口不计入任何计数断言）。
/// </remarks>
public interface ISharedDocumentStore
{
}
