using System;
using System.Collections.Generic;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

// 六步里的第 ⑤ 步（18 §二）：AgentLoop(session, context, tools, guards, options.Model, _host) 的落点。
// 类名与 PiUnityAgent.Core.Agent.AgentLoop（static partial class）撞，靠两点消歧：本类在 Host.Assembly 命名空间、
// 且是 internal——不写 using PiUnityAgent.Core.Agent; 就不会有歧义。内部件，不进公共 API。

/// <summary>智能体循环（<c>18</c> §二 第 ⑤ 步：<c>new AgentLoop(session, context, tools, guards, model, host, dispatcher)</c>）。</summary>
/// <remarks>
/// <para><b>P5.1 的空壳</b>：只有构造函数与 Dispose；行为归 P5.x。</para>
/// <para><b>名字与 <c>PiUnityAgent.Core.Agent.AgentLoop</c> 撞是已知的</b>（那是 <c>static partial class</c>）：本类靠
/// <c>PiUnityAgent.Runtime.Host.Assembly</c> 命名空间 + <c>internal</c> 消歧。<b>本文件不引
/// <c>using PiUnityAgent.Core.Agent;</c></b>——引了迟早有人把两个 <c>AgentLoop</c> 当成同一个。</para>
/// <para><b>七个依赖全部只存引用</b>：<paramref name="model"/> 可为 <c>null</c>（= 全局默认模型）；
/// 其余六个也是"给什么存什么"，本阶段一个都不解引用。第 ⑦ 个 <paramref name="dispatcher"/> 是 P5.3 的
/// 事件生产端（<c>21</c> §7.4–7.6）：P5.4 起 loop 用它 <c>Publish</c>；同一份分发器也传给 <see cref="ExtensionHost"/>
/// 与 <see cref="Host.AgentSession"/>——三处拿的是<b>同一个实例</b>，不是三份。</para>
/// </remarks>
internal sealed class AgentLoop : IDisposable
{
    private SessionFacts? _facts;
    private ContextAssembler? _context;
    private ToolRegistry? _tools;
    private IReadOnlyList<IToolGuard>? _guards;
    private ModelOptions? _model;
    private IPiUnityHost? _host;
    private EventDispatcher? _dispatcher;
    private bool _disposed;

    /// <summary>只存引用、不解引用（<paramref name="model"/> 可为 <c>null</c>）。</summary>
    internal AgentLoop(
        SessionFacts facts,
        ContextAssembler context,
        ToolRegistry tools,
        IReadOnlyList<IToolGuard> guards,
        ModelOptions? model,
        IPiUnityHost host,
        EventDispatcher dispatcher)
    {
        _facts = facts;
        _context = context;
        _tools = tools;
        _guards = guards;
        _model = model;
        _host = host;
        _dispatcher = dispatcher;
    }

    /// <summary>幂等（重复调用不抛）：把七个字段置 <c>null</c> 并置 <c>_disposed</c>。</summary>
    /// <remarks><b>不 <c>Dispose</c> 分发器</b>：它的生命周期归 <see cref="Host.AgentSession.DisposeAsync"/>
    /// （第 ③ 步），loop 只是三个持有者之一。</remarks>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _facts = null;
        _context = null;
        _tools = null;
        _guards = null;
        _model = null;
        _host = null;
        _dispatcher = null;
    }
}
