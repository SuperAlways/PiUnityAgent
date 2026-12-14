using System;

namespace PiUnityAgent.Runtime.Host.Assembly;

// 六步里的第 ⑥ 步（18 §二）：扩展注册期的落点——聚合件，不是 IExtensionHost。
// IExtensionHost 是框架「给扩展」的窄视图（D-199：IExtension 是 mod 实现的，IExtensionHost 是框架提供的），
// 19 个成员按 39 L297 归 P5.7；本类只是第 ⑥ 步的聚合入口，本阶段只有 Seal() 的幂等置位。

/// <summary>扩展的注册期宿主（<c>18</c> §二 第 ⑥ 步：<c>new ExtensionHost(...)</c> + <c>host.Seal()</c>）。</summary>
/// <remarks>
/// <para><b>P5.1 的空壳</b>：只有构造函数与 Dispose；行为归 P5.x。</para>
/// <para><b>本类不是 <c>IExtensionHost</c></b>：后者是框架<b>给扩展</b>的窄视图（D-199 / D-157，19 个成员按
/// <c>39</c> L297 归 P5.7）。本类是"扩展初始化期间能挂到哪些聚合上"的入口，<b>本阶段不实现那个接口</b>——
/// 由谁实现（<c>AgentSession</c> 本体还是适配器）留给 P5.7 按 <c>35</c> §7.2 的短命契约裁决。</para>
/// <para><b><see cref="Seal"/> 的语义只做到"幂等置位"这一步</b>（<c>35</c> §7.2 的短命契约）：封口之后 8 个
/// <c>Register*</c> 抛 <c>ObjectDisposedException</c>，<c>On</c> / 6 个 <c>OnXxx</c> / 3 个原语 / <c>Status</c> 不抛——
/// 那两半的<b>抛与不抛</b>归 P5.7，本阶段只有"<see cref="IsSealed"/> 变 true 且重复调不抛"。</para>
/// </remarks>
internal sealed class ExtensionHost : IDisposable
{
    private SessionFacts? _facts;
    private ContextAssembler? _context;
    private ToolRegistry? _tools;
    private EventDispatcher? _dispatcher;
    private bool _disposed;

    /// <summary>只存引用、不解引用（前三个依赖是"扩展能挂到哪些聚合上"的入口）。</summary>
    /// <remarks>第 ④ 个 <paramref name="dispatcher"/>（P5.3）：与传给 <c>AgentLoop</c> / <c>AgentSession</c> 的是
    /// <b>同一个实例</b>——扩展注册事件走这条路，不另造分发器。<b>不判 null</b>、本阶段不解引用。</remarks>
    internal ExtensionHost(SessionFacts facts, ContextAssembler context, ToolRegistry tools, EventDispatcher dispatcher)
    {
        _facts = facts;
        _context = context;
        _tools = tools;
        _dispatcher = dispatcher;
    }

    /// <summary>封口过了吗（<c>35</c> §7.2）；一旦为 <c>true</c> 不再回落。</summary>
    internal bool IsSealed { get; private set; }

    /// <summary>封口：幂等置位（重复调用不抛）。19 个成员的行为归 P5.7，本阶段这里不抛也不注册。</summary>
    internal void Seal()
    {
        if (IsSealed) return;
        IsSealed = true;
    }

    /// <summary>幂等（重复调用不抛）：把字段置 <c>null</c> 并置 <c>_disposed</c>。<b>不改 <see cref="IsSealed"/></b>（Dispose ≠ Seal）。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _facts = null;
        _context = null;
        _tools = null;
        _dispatcher = null;
    }
}
