using System;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>测试用的模型端口：包一个 <see cref="FauxProvider"/>（spec §4.10 的接缝；生产实现归 P5.5）。</summary>
/// <remarks>
/// <para><b>为什么需要它</b>：<c>AgentLoop</c> 只认 <see cref="IModelPort"/>，P5.4 没有任何生产实现
/// （<c>SessionHost</c> 传 <c>null</c>，<c>RunAsync</c> 在 ④ 抛）。测试要跑通主通路，就得自己给一个——
/// 与 <c>TestHost</c> 之于 <c>IPiUnityHost</c> 同一个道理。</para>
/// <para><b>解析不出返回 <c>null</c>、不抛</b>：这是 <see cref="IModelPort"/> 的契约（spec §4.10）。
/// 直接转发 <c>FauxProvider.GetModel</c> 会在未知 id 上抛 <see cref="System.Collections.Generic.KeyNotFoundException"/>，
/// 于是 P5.5 的生产实现"解析不出 → null"这条路在测试里永远走不到，上层 fail-closed 的那条分支也测不出来。</para>
/// </remarks>
internal sealed class FauxModelPort : IModelPort
{
    /// <summary>包一个 faux（<c>null</c> = 新建一个，默认模型 <c>faux-1</c>）。</summary>
    internal FauxModelPort(FauxProvider? faux = null) => Faux = faux ?? new FauxProvider();

    /// <summary>被包住的 faux：测试用它 <c>SetResponses</c> 排响应、读 <c>State.CallCount</c>。</summary>
    internal FauxProvider Faux { get; }

    /// <summary>置 <c>true</c> = 永远解析不出（模拟"没配模型"的端口，spec §7.5 的 fail-closed）。</summary>
    internal bool ResolveReturnsNull { get; set; }

    /// <inheritdoc />
    public Model? Resolve(ModelRef? preferred)
    {
        if (ResolveReturnsNull) return null;
        if (preferred is null) return Faux.Models.Count == 0 ? null : Faux.Models[0];

        var wanted = preferred.Value.ModelId;
        foreach (var model in Faux.Models)
        {
            if (string.Equals(model.Id, wanted, StringComparison.Ordinal)) return model;
        }

        return null;
    }

    /// <inheritdoc />
    public StreamFn Stream => Faux.Provider.Stream;
}
