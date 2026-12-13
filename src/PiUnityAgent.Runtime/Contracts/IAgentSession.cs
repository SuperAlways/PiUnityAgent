using System;

namespace PiUnityAgent.Runtime.Contracts;

/// <summary>会话的完整使用面：三面合并 + <see cref="IAsyncDisposable"/>（19 A.9b，55 个对外成员）。</summary>
/// <remarks>
/// <para><b>声明顺序固定</b>：<c>IAgentSessionRead, IAgentSessionControl, IAgentSessionAdmin, IAsyncDisposable</c>
/// （读 → 控制 → 管理 → 销毁，由弱到强）。</para>
/// <para><b>为什么三面合并还不够</b>：<c>IAgentSession</c> 是薄外观，成员全部转发；
/// 按角色切出的三面才是 mod 真正该注入的类型（误用在编译期就过不去，19 A.1）。</para>
/// <para><c>DisposeAsync</c> 由 <see cref="IAgentSessionAdmin"/> 声明、这里再继承 <see cref="IAsyncDisposable"/>——
/// 两者签名相同（<c>ValueTask DisposeAsync()</c>），C# 合并成一个实现要求，不是重复。</para>
/// </remarks>
public interface IAgentSession : IAgentSessionRead, IAgentSessionControl, IAgentSessionAdmin, IAsyncDisposable
{
}
