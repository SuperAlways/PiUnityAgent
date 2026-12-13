using System;

namespace PiUnityAgent.Runtime.Host.Assembly;

// 六步里的第 ② 步（18 §二 L86-119）：Session.Open(store) 的落点。
// 内部件，不进公共 API；mod 看不到它，也实现不了它。

/// <summary>会话的事实底座（<c>18</c> §二 第 ② 步的 <c>Session.Open(store)</c>）。</summary>
/// <remarks>
/// <para><b>P5.1 的空壳</b>：只有构造函数与 Dispose；行为归 P5.x。</para>
/// <para><b>为什么叫 <c>SessionFacts</c> 而不是 <c>Session</c></b>：<c>PiUnityAgent.Core</c> 已有 <c>Agent</c> 一整套，
/// mod 同时 <c>using</c> 两个命名空间时通用名最容易撞（<c>27</c> §8.2 的 <c>AgentEvent</c> 就是这个病）；
/// 且它只是事实底座，不承担会话的控制面（spec §4.2 的括注）。</para>
/// <para><b>store 可为 null</b>：P5.1 的第 ① 步只解析 <c>options.Store</c>，<c>JsonlSessionStore</c> 是 P5.2 的产物，
/// 所以"没有 store"在本阶段是合法状态（spec §4.2 第 ① 步 / D-043 seam）。</para>
/// </remarks>
internal sealed class SessionFacts : IDisposable
{
    private ISessionStore? _store;
    private bool _disposed;

    private SessionFacts(ISessionStore? store) => _store = store;

    /// <summary>第 ② 步的唯一入口：<b>只存引用、不解引用</b>（<paramref name="store"/> 可为 <c>null</c>）。</summary>
    internal static SessionFacts Open(ISessionStore? store) => new SessionFacts(store);

    /// <summary>构造时给的那份 store（可为 <c>null</c>）；<see cref="Dispose"/> 之后恒为 <c>null</c>。</summary>
    internal ISessionStore? Store => _store;

    /// <summary>幂等（重复调用不抛）：把字段置 <c>null</c> 并置 <c>_disposed</c>。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _store = null;
    }
}
