using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

// 装配链之外的一个口子：模型从哪来。18 §二 的伪代码把"模型"当参数传，而"哪一个模型"要等 P5.5 的
// ModelCatalog 才能回答（目录 / 凭据 / 虚拟模型路由都在那里）。P5.4 先用一个接口把这个口子留出来，
// 于是 AgentLoop 不必认识目录，P5.5 填实现时也不必改调用点（spec §4.10）。

/// <summary>模型端口：把 <see cref="ModelRef"/> 解析成可跑的 <see cref="Model"/>，并给出它的流函数（spec §4.10）。</summary>
/// <remarks>
/// <para><b>为什么是接口不是具体的模型</b>：<c>AgentLoop</c> 拿到的若是 <see cref="Model"/>，那么"每次 run 前重新解析"
/// 就落在装配期一次——玩家在 UI 里换了模型之后，loop 还在用旧的。端口让"解析"发生在 ④，与 run 同频。</para>
/// <para><b>两个成员各管一件事</b>：<see cref="Resolve"/> 回答"用哪个"（可为空），<see cref="Stream"/> 回答"怎么发"。
/// 它们必须来自同一个端口——从 A 解析出模型、用 B 的流去发，是那种只在真机上才炸的错。</para>
/// <para><b>P5.4 没有生产实现</b>：<c>SessionHost</c> 传 <c>null</c>，<c>RunAsync</c> 在 ④ 抛（spec §7.5 的 fail-closed）。
/// 测试给 <c>FauxModelPort</c>；P5.5 的 <c>ModelCatalog</c> 填 <see cref="Resolve"/>/<see cref="Stream"/>，
/// <b>调用点不变</b>。</para>
/// </remarks>
internal interface IModelPort
{
    /// <summary>解析要用的模型；<paramref name="preferred"/> 为 <c>null</c> = 用默认。</summary>
    /// <returns>解析不出返回 <c>null</c>，<b>不抛</b>——"没有模型"是一次 run 的前置条件不成立，由调用方决定怎么说。</returns>
    Model? Resolve(ModelRef? preferred);

    /// <summary>发请求、读流（与 <c>Ai</c> 的 provider 同一形状：失败编码成流内终态，不抛）。</summary>
    /// <remarks>不能换成全局静态的 <c>DefaultStreamFn.Get()</c>：那是 <c>Core.Agent</c> 门面的口径，
    /// 本层的流必须来自同一个端口（spec §4.2 的末行）。</remarks>
    StreamFn Stream { get; }
}

/// <summary>虚拟模型端口：回答"这个 <see cref="ModelRef"/> 是不是已注册的虚拟模型、是哪份定义"（P5.9 spec §4.7）。</summary>
/// <remarks>
/// <para><b>与 <see cref="IModelPort"/> 分开</b>：<see cref="IModelPort.Resolve(ModelRef?)"/> 保持<b>物理 only</b>
/// （既有断言不动）；虚拟模型的解析与路由归 P5.9 的 <see cref="VirtualModelRouter"/>。</para>
/// <para><b>可选能力</b>：不是每个端口都认虚拟模型——<see cref="ModelRuntime"/> 实现本接口；
/// 测试端口（如 <c>FauxModelPort</c>）不实现 → 调用方按 <c>as IVirtualModelPort</c> 判空，一律视为非虚拟。</para>
/// </remarks>
internal interface IVirtualModelPort
{
    /// <summary>按 <c>(Provider, ModelId)</c> Ordinal 精确查已注册的虚拟模型定义；没有 → <c>null</c>（不抛）。</summary>
    VirtualModelDefinition? FindVirtualModel(ModelRef model);
}
