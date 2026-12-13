using System;
using System.Collections.Generic;
using PiUnityAgent.Runtime.Contracts;

namespace PiUnityAgent.Runtime.Host.Assembly;

// 六步里的第 ④ 步（18 §二）：ToolRegistry(DefaultTools, options.Tools) 的落点。
// 本阶段 builtin 传 Array.Empty<ITool>()（内置 6 个文件工具是 P5.5 的产物）；内部件，不进公共 API。

/// <summary>工具册（<c>18</c> §二 第 ④ 步：<c>new ToolRegistry(DefaultTools, options.Tools)</c>）。</summary>
/// <remarks>
/// <para><b>P5.1 的空壳</b>：只有构造函数与 Dispose；行为归 P5.x。</para>
/// <para><b>两个列表原样存，不合并、不去重</b>：合并规则是 P5.5 的 <c>D-045</c>（同名覆盖），
/// 在这里先合一次等于把"哪来的"这条信息丢掉——排查"我的工具被谁盖了"时就没法回答。</para>
/// <para><b>两个列表都只存引用</b>：P5.1 不读、不复制、不校验；<c>null</c> 元素的合法性归 P5.5。</para>
/// </remarks>
internal sealed class ToolRegistry : IDisposable
{
    private IReadOnlyList<ITool>? _builtin;
    private IReadOnlyList<ITool>? _user;
    private bool _disposed;

    /// <summary>只存引用、不解引用（两个列表都原样保存）。</summary>
    internal ToolRegistry(IReadOnlyList<ITool> builtin, IReadOnlyList<ITool> user)
    {
        _builtin = builtin;
        _user = user;
    }

    /// <summary>幂等（重复调用不抛）：把字段置 <c>null</c> 并置 <c>_disposed</c>。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _builtin = null;
        _user = null;
    }
}
