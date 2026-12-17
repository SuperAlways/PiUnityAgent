using System;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using UnityLlmTransport;

namespace PiUnityAgent.Verify
{
    /// <summary>
    /// 真实网关传输包装：把内置 DeepSeek provider 的 base 前缀（<c>https://api.deepseek.com</c>）改写到本机
    /// opencode2api 网关（默认 <c>http://127.0.0.1:8080/v1</c>），并把请求体里的 catalog 模型 id
    /// （<c>deepseek-flash</c>）改写为网关模型 id（默认 <c>deepseek-v4.1-flash</c>）。
    /// 内层仍是真实 <see cref="UnityWebRequestTransport"/>（UWR 流式路径不变）。
    /// </summary>
    public sealed class RealGatewayTransport : IStreamingHttpTransport
    {
        private readonly IStreamingHttpTransport _inner;
        private readonly string _fromPrefix;
        private readonly string _toPrefix;
        private readonly string _fromModel;
        private readonly string _toModel;

        public RealGatewayTransport(
            IStreamingHttpTransport inner,
            string fromPrefix,
            string toPrefix,
            string fromModel,
            string toModel)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _fromPrefix = fromPrefix ?? throw new ArgumentNullException(nameof(fromPrefix));
            _toPrefix = toPrefix ?? throw new ArgumentNullException(nameof(toPrefix));
            _fromModel = fromModel ?? throw new ArgumentNullException(nameof(fromModel));
            _toModel = toModel ?? throw new ArgumentNullException(nameof(toModel));
        }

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
                url = _toPrefix.TrimEnd('/') + url.Substring(_fromPrefix.Length);
            }

            var body = request.Body;
            var bodyChanged = false;
            if (body.Length > 0)
            {
                var text = Encoding.UTF8.GetString(body.ToArray());
                if (text.IndexOf("\"model\"", StringComparison.Ordinal) >= 0)
                {
                    try
                    {
                        if (JsonNode.Parse(text) is JsonObject obj
                            && obj["model"] is JsonValue mv
                            && mv.TryGetValue<string>(out var modelId)
                            && string.Equals(modelId, _fromModel, StringComparison.Ordinal))
                        {
                            obj["model"] = _toModel;
                            body = new ReadOnlyMemory<byte>(Encoding.UTF8.GetBytes(obj.ToJsonString()));
                            bodyChanged = true;
                        }
                    }
                    catch (Exception)
                    {
                        // 解析失败就按原样发送（不吞语义：参数问题交给上游报错）
                    }
                }
            }

            var rewritten = new TransportRequest(request.Method, url, request.Headers, body)
            {
                BodyFactory = bodyChanged ? null : request.BodyFactory,
            };
            return _inner.OpenAsync(rewritten, options, cancellationToken);
        }
    }
}
