using System;
using System.Threading;
using System.Threading.Tasks;
using UnityLlmTransport;

namespace PiUnityAgent.Verify
{
    /// <summary>
    /// 验收用 URL 重写包装：把内置 provider 的 base 前缀改写到本地 mock SSE 服务器
    /// （<c>{_toPrefix}/sse/{Scenario}/...</c>）；内层仍是真实的 <see cref="UnityWebRequestTransport"/>（UWR 流式路径不变）。
    /// </summary>
    public sealed class RewriteTransport : IStreamingHttpTransport
    {
        private readonly IStreamingHttpTransport _inner;
        private readonly string _fromPrefix;
        private readonly string _toPrefix;

        public RewriteTransport(IStreamingHttpTransport inner, string fromPrefix, string toPrefix)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _fromPrefix = fromPrefix ?? throw new ArgumentNullException(nameof(fromPrefix));
            _toPrefix = toPrefix ?? throw new ArgumentNullException(nameof(toPrefix));
        }

        /// <summary>当前场景名（拼在 <c>{_toPrefix}/sse/</c> 之后）。</summary>
        public string Scenario { get; set; } = "text";

        public TransportCapabilities Capabilities => _inner.Capabilities;

        public Task<ITransportSession> OpenAsync(
            TransportRequest request,
            TransportOptions options,
            CancellationToken cancellationToken)
        {
            if (request is null) throw new ArgumentNullException(nameof(request));

            var url = request.Url;
            if (url != null && url.StartsWith(_fromPrefix, StringComparison.Ordinal))
            {
                url = _toPrefix + "/sse/" + Scenario + url.Substring(_fromPrefix.Length);
            }

            var rewritten = new TransportRequest(request.Method, url, request.Headers, request.Body)
            {
                BodyFactory = request.BodyFactory,
            };
            return _inner.OpenAsync(rewritten, options, cancellationToken);
        }
    }
}
