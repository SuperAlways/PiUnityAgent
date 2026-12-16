using System;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Runtime.Host;
using UnityLlmTransport;

namespace PiUnityAgent.Hosts.Unity
{
    /// <summary>
    /// Unity 宿主的纯核：<see cref="HostCore"/> 的子类，只把构造参数名固定为 <c>persistentDataRoot</c>
    /// （<c>Application.persistentDataPath</c> + 子目录，由胶水 <c>PiUnityHostBehaviour</c> 拼好传入）。
    /// </summary>
    /// <remarks>
    /// <para><b>不引用 UnityEngine</b>（D-012）：本类只用 netstandard2.1 / C# 9 编译与测试；
    /// Unity 侧 <c>UnityWebRequestTransport</c> / <c>Update</c> 帧泵等在胶水源码里注入。</para>
    /// <para><see cref="HostCore.Pump"/> / <see cref="IFramePumpHost"/> / <see cref="IWorldGenerationSource"/> 全部继承。</para>
    /// </remarks>
    public class UnityHost : HostCore
    {
        /// <summary>以持久化数据根与流式 HTTP 传输构造 Unity 宿主纯核。</summary>
        /// <param name="persistentDataRoot">存档根目录（<c>Application.persistentDataPath</c> 下的子目录，非空）。</param>
        /// <param name="transport">底层流式 HTTP 传输（Unity 侧为 UWR 适配器）。</param>
        /// <param name="mainThread">主线程编组实现；<c>null</c> → <see cref="QueueMainThread"/>。</param>
        /// <param name="capture">拍快照委托；<c>null</c> → 委托返回 <c>null</c> 结果。</param>
        /// <exception cref="ArgumentException"><paramref name="persistentDataRoot"/> 为 <c>null</c> 或空串。</exception>
        /// <exception cref="ArgumentNullException"><paramref name="transport"/> 为 <c>null</c>。</exception>
        public UnityHost(
            string persistentDataRoot,
            IStreamingHttpTransport transport,
            IMainThread? mainThread = null,
            Func<CancellationToken, Task<object?>>? capture = null)
            : base(persistentDataRoot, transport, mainThread, capture)
        {
        }
    }
}
