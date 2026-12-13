using System.Threading;
using System.Threading.Tasks;

namespace PiUnityAgent.Runtime.Contracts;

// 这一对接口的唯一形状：35 §七 / 24 §8.3.4（两处一致，2 + 19 成员）。
// 本文件在 Task 6 提前建：IAgentSessionAdmin.RegisterExtensionAsync 的参数类型 IExtension 必须先存在，
// 而 IExtension.InitializeAsync 又要 IExtensionHost 这个类型名。Task 7 在同文件补 IExtensionHost 的 19 个成员。

/// <summary>mod 实现这个：一个扩展（35 §七，2 个成员）。</summary>
/// <remarks>
/// <b>短命契约</b>（35 §7.2）：<c>InitializeAsync</c> 返回后 8 个 <c>Register*</c> 抛 <c>ObjectDisposedException</c>；
/// <c>On</c> + 6 个 <c>OnXxx</c> + 3 个原语 + <c>Status</c> 不抛。
/// </remarks>
public interface IExtension
{
    /// <summary>拿注册面 / 订阅 / 拦截 / 原语，然后注册自己的一切。</summary>
    Task InitializeAsync(IExtensionHost host, CancellationToken ct);

    /// <summary>卸载扩展（与 <c>IAgentSessionAdmin.DisposeAsync</c> 的会话销毁是两件事）。</summary>
    ValueTask DisposeAsync();
}

/// <summary>框架提供给扩展的窄视图：8 注册 + 1 订阅 + 6 拦截 + 3 原语 + 1 只读（35 §七）。</summary>
/// <remarks>
/// <b>本处只做前向声明</b>：Task 6 的 <c>IAgentSessionAdmin</c> 需要 <c>IExtension</c>，而 <c>IExtension</c>
/// 的 <c>InitializeAsync</c> 需要这个类型名存在。<b>成员由 Task 7 补</b>（<c>IExtensionHost</c> 断言 19 成员）。
/// </remarks>
public interface IExtensionHost
{
}
