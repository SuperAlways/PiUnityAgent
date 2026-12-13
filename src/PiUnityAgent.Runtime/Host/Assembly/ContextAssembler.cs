using System;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

// 六步里的第 ③ 步（18 §二）：ContextAssembler(session, options.Resources) 的落点。
// 内部件，不进公共 API；四段投影与压缩都归 P5.6。

/// <summary>上下文装配件（<c>18</c> §二 第 ③ 步：<c>new ContextAssembler(session, options.Resources)</c>）。</summary>
/// <remarks>
/// <para><b>P5.1 的空壳</b>：只有构造函数与 Dispose；行为归 P5.x。</para>
/// <para><b>依赖方向</b>：它依赖 <see cref="SessionFacts"/>（先有事实，才谈投影），
/// 与 <c>18</c> §二 的依赖链 <c>Session ──→ Context</c> 一致。</para>
/// <para><b>resources 可为 null</b>：<c>null</c> = 只有人设、无世界书与技能（<see cref="AgentSessionOptions.Resources"/> 的口径）。</para>
/// </remarks>
internal sealed class ContextAssembler : IDisposable
{
    private SessionFacts? _facts;
    private IResourceSource? _resources;
    private bool _disposed;

    /// <summary>只存引用、不解引用（<paramref name="resources"/> 可为 <c>null</c>）。</summary>
    internal ContextAssembler(SessionFacts facts, IResourceSource? resources)
    {
        _facts = facts;
        _resources = resources;
    }

    /// <summary>幂等（重复调用不抛）：把字段置 <c>null</c> 并置 <c>_disposed</c>。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _facts = null;
        _resources = null;
    }
}
