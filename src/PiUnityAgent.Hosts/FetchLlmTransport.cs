using System;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Host;

namespace PiUnityAgent.Hosts
{
    /// <summary><see cref="ILlmTransport"/> 的委托包装：直接调宿主注入的 <see cref="FetchFunction"/>（原样透传，不包装异常）。</summary>
    public sealed class FetchLlmTransport : ILlmTransport
    {
        private readonly FetchFunction _fetch;

        /// <summary>以 <paramref name="fetch"/> 为底层 fetch 委托构造。</summary>
        /// <exception cref="ArgumentNullException"><paramref name="fetch"/> 为 <c>null</c>。</exception>
        public FetchLlmTransport(FetchFunction fetch)
        {
            _fetch = fetch ?? throw new ArgumentNullException(nameof(fetch));
        }

        /// <summary>发一次请求：原样调 <paramref name="fetch"/>，返回的 Task 就是它返回的 Task。</summary>
        public Task<IFetchResponse> SendAsync(FetchRequest request, FetchOptions? options, CancellationToken ct)
            => _fetch(request, options, ct);
    }
}
