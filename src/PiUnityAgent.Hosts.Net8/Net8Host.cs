using System;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Runtime.Host;
using UnityLlmTransport;

namespace PiUnityAgent.Hosts.Net8;

/// <summary>net8 默认宿主：<see cref="HostCore"/> 的子类，未注入传输时用 <see cref="HttpClientTransport"/>（默认选项）。</summary>
/// <remarks>
/// <para><c>Files</c> / <c>Transport</c> / <c>MainThread</c> / <c>Snapshot</c>、<c>Pump()</c>（先主线程队列后帧泵）、
/// 帧泵注册与 <c>WorldGeneration</c> 全部继承自 <see cref="HostCore"/>。</para>
/// <para>默认传输不触网：只有真正经 <c>Transport.SendAsync</c> 发请求时才会建连接；测试 / 生产可注入
/// <see cref="IStreamingHttpTransport"/>（如进程内 <c>MockTransport</c>）。</para>
/// </remarks>
public sealed class Net8Host : HostCore
{
    /// <summary>以存档根目录构造 net8 宿主（默认 <see cref="HttpClientTransport"/>），或注入传输 / 主线程 / 快照委托。</summary>
    /// <param name="rootDirectory">存档根目录（非空）。</param>
    /// <param name="transport">底层流式 HTTP 传输；<c>null</c> → <c>new HttpClientTransport(new HttpClientTransportOptions())</c>。</param>
    /// <param name="mainThread">主线程编组实现；<c>null</c> → <see cref="QueueMainThread"/>。</param>
    /// <param name="capture">拍快照委托；<c>null</c> → 委托返回 <c>null</c> 结果。</param>
    /// <exception cref="ArgumentException"><paramref name="rootDirectory"/> 为 <c>null</c> 或空串。</exception>
    public Net8Host(
        string rootDirectory,
        IStreamingHttpTransport? transport = null,
        IMainThread? mainThread = null,
        Func<CancellationToken, Task<object?>>? capture = null)
        : base(rootDirectory, transport ?? new HttpClientTransport(new HttpClientTransportOptions()), mainThread, capture)
    {
    }
}
