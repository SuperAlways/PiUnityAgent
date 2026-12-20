using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace PiUnityAgent.Samples.D1_ToolDebugBridge
{
    /// <summary>
    /// D1 示例（参考扩展）：实机工具调试桥的「出站 WebSocket 传输 + 宿主线程泵」。
    /// 后台循环负责连接（默认 <see cref="ClientWebSocket"/>，可注入 <c>connect</c> 以便测试 / 复用已有连接）、发 hello、
    /// 持续收帧并按断线退避重连；收到的 <c>{ "type": "req", ... }</c> 帧进内存队列，由宿主在主线程调用
    /// <see cref="PumpAsync"/> 取出后交给 <see cref="ToolDebugDispatcher.HandleAsync"/> 之类的 handler 处理，再把响应帧写回对端。
    /// </summary>
    /// <remarks>
    /// <para>复制 <c>samples/D1_ToolDebugBridge/</c> 整个目录进你的工程。线程约定：连接 / 收帧 / 重连在后台任务里跑
    /// （<see cref="StartAsync"/> 立即返回）；<see cref="PumpAsync"/> 只做「出队 → 调 handler → 发响应」，应压在宿主主线程上调用
    /// （handler 里的工具可能碰 UnityEngine）；<see cref="DisposeAsync"/> 只取消 + 中止连接，不等待后台循环（避免自等死锁）。</para>
    /// <para>收帧容错：非 JSON、非对象、<c>type</c> 不是 <c>req</c> 的帧一律忽略，不中断接收循环；多帧消息（未置
    /// <c>EndOfMessage</c>）用 4KB 缓冲区逐片收字节，先累计到整条消息结束再一次性按 UTF-8 解码（多字节字符即使跨 4KB
    /// 分块边界也不会被拆坏）。断线 / 连接失败时清空未处理的队列，
    /// 按 1s → 2s → 5s 退避重连（取消令牌触发即退出）。</para>
    /// <para>连接建立后的第一帧固定为 hello：
    /// <c>{"type":"hello","role":"mod","client":"piunityagent-tool-probe","version":1}</c>；默认连接方式把 <c>token</c>
    /// 放进 <c>Authorization: Bearer ...</c> 请求头（注入 <c>connect</c> 时不使用 <c>token</c>）。</para>
    /// <para>零静态状态：一个实例对应一条连接 + 一个有界请求队列（默认 64，满了丢最旧；<c>&lt;= 0</c> 按 1）。</para>
    /// </remarks>
    public sealed class ToolDebugClient : IAsyncDisposable
    {
        private readonly Uri _uri;
        private readonly string _token;
        private readonly Func<WebSocket>? _connect;
        private readonly int _maxQueued;
        private readonly ConcurrentQueue<JsonObject> _queue;
        private readonly SemaphoreSlim _sendLock;
        private WebSocket? _socket;
        private int _connected;
        private CancellationTokenSource? _cts;
        private Task? _loop;

        /// <summary>以目标地址、鉴权 token 与可选连接工厂构造；此时尚未连接（需调用 <see cref="StartAsync"/>）。</summary>
        /// <param name="uri">调试 hub 的 WebSocket 地址（如 <c>ws://127.0.0.1:8787/ws</c>）；注入 <paramref name="connect"/> 时仅作标识。</param>
        /// <param name="token">默认连接方式写入 <c>Authorization: Bearer ...</c> 的 token；<c>null</c> 按空串处理。</param>
        /// <param name="connect">可选的连接工厂：非 <c>null</c> 时每次（重）连都调用它取一个 <see cref="WebSocket"/>（测试注入内存双工对）；
        /// <c>null</c> 用 <see cref="ClientWebSocket"/> 连 <paramref name="uri"/>。</param>
        /// <param name="maxQueued">待处理 <c>req</c> 队列上限（满则丢最旧）；<c>&lt;= 0</c> 按 1。默认 64。</param>
        /// <exception cref="ArgumentNullException"><paramref name="uri"/> 为 <c>null</c>。</exception>
        public ToolDebugClient(Uri uri, string token, Func<WebSocket>? connect = null, int maxQueued = 64)
        {
            _uri = uri ?? throw new ArgumentNullException(nameof(uri));
            _token = token ?? string.Empty;
            _connect = connect;
            _maxQueued = maxQueued <= 0 ? 1 : maxQueued;
            _queue = new ConcurrentQueue<JsonObject>();
            _sendLock = new SemaphoreSlim(1, 1);
        }

        /// <summary>当前是否已连接（hello 已发出且接收循环未退出）。</summary>
        public bool IsConnected => Volatile.Read(ref _connected) == 1;

        /// <summary>启动后台连接 / 收帧 / 重连循环并立即返回；循环的生命周期由 <paramref name="ct"/> 与 <see cref="DisposeAsync"/> 控制。</summary>
        /// <param name="ct">取消令牌：取消后后台循环尽快退出（也会中止正在等待的接收）。</param>
        /// <returns>已完成的 <see cref="Task"/>（不等待连接建立，也不等待循环结束）。</returns>
        public Task StartAsync(CancellationToken ct)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _cts = cts;
            var token = cts.Token;
            _loop = Task.Run(() => LoopAsync(token));
            return Task.CompletedTask;
        }

        /// <summary>在宿主线程上泵出至多 4 条排队请求：逐条调用 <paramref name="handler"/>，把响应标成 <c>type = "res"</c> 后写回对端。</summary>
        /// <param name="handler">请求处理器（如 <see cref="ToolDebugDispatcher.HandleAsync"/>）；抛出的普通异常或返回 <c>null</c>
        /// 都包成 <c>{ type:"res", id, ok:false, error:{ code:"bridge_failed", message } }</c> 发回，<see cref="OperationCanceledException"/> 原样上抛。</param>
        /// <param name="ct">取消令牌（传给 handler 与发送）。</param>
        /// <returns>本次实际处理的请求条数（0..4）；未连接时直接返回 0（队列留给重连成功之后的调用）。</returns>
        /// <exception cref="ArgumentNullException"><paramref name="handler"/> 为 <c>null</c>。</exception>
        public async Task<int> PumpAsync(Func<JsonObject, CancellationToken, Task<JsonObject>> handler, CancellationToken ct)
        {
            if (handler is null)
            {
                throw new ArgumentNullException(nameof(handler));
            }

            if (!IsConnected)
            {
                return 0;
            }

            var processed = 0;
            while (processed < 4 && _queue.TryDequeue(out var req))
            {
                JsonObject? resp;
                try
                {
                    // 刻意不 ConfigureAwait(false)：同一次泵的第 2–4 条请求 handler 必须回到调用方（宿主主线程）的上下文执行。
                    resp = await handler(req, ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception e)
                {
                    resp = BuildBridgeFailed(req, e.Message);
                }

                if (resp is null)
                {
                    resp = BuildBridgeFailed(req, "handler 返回了 null。");
                }

                resp["type"] = "res";
                await SendTextAsync(resp.ToJsonString(), ct);
                processed++;
            }

            return processed;
        }

        /// <summary>停止后台循环并中止当前连接；不等待循环任务结束（可在主线程安全调用，不会自等死锁）。</summary>
        /// <returns>已完成的 <see cref="ValueTask"/>。</returns>
        public ValueTask DisposeAsync()
        {
            try
            {
                _cts?.Cancel();
            }
            catch (Exception)
            {
            }

            try
            {
                _socket?.Abort();
            }
            catch (Exception)
            {
            }

            try
            {
                _cts?.Dispose();
            }
            catch (Exception)
            {
            }

            var loop = _loop;
            if (loop is not null && loop.IsFaulted)
            {
                _ = loop.Exception;
            }

            return default;
        }

        // ───────────────────────── 后台连接 / 收帧 / 重连 ─────────────────────────

        private async Task LoopAsync(CancellationToken ct)
        {
            var attempt = 0;
            while (!ct.IsCancellationRequested)
            {
                WebSocket? ws = null;
                try
                {
                    if (_connect is not null)
                    {
                        ws = _connect();
                    }
                    else
                    {
                        var client = new ClientWebSocket();
                        client.Options.SetRequestHeader("Authorization", "Bearer " + _token);
                        await client.ConnectAsync(_uri, ct).ConfigureAwait(false);
                        ws = client;
                    }

                    if (ws is null)
                    {
                        throw new InvalidOperationException("connect 返回了 null。");
                    }

                    _socket = ws;
                    await SendTextAsync(ws, "{\"type\":\"hello\",\"role\":\"mod\",\"client\":\"piunityagent-tool-probe\",\"version\":1}", ct).ConfigureAwait(false);
                    Interlocked.Exchange(ref _connected, 1);
                    await ReceiveLoopAsync(ws, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception)
                {
                    // 连接 / 发送 / 接收失败：落到 finally 清理后按退避重连。
                }
                finally
                {
                    Interlocked.Exchange(ref _connected, 0);
                    if (ReferenceEquals(_socket, ws))
                    {
                        _socket = null;
                        ClearQueue();
                    }

                    try
                    {
                        ws?.Dispose();
                    }
                    catch (Exception)
                    {
                    }
                }

                if (ct.IsCancellationRequested)
                {
                    break;
                }

                var delayMs = attempt == 0 ? 1000 : attempt == 1 ? 2000 : 5000;
                if (attempt < 2)
                {
                    attempt++;
                }

                try
                {
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private async Task ReceiveLoopAsync(WebSocket ws, CancellationToken ct)
        {
            var buffer = new byte[4096];
            using var pending = new MemoryStream();
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                if (result.MessageType != WebSocketMessageType.Text)
                {
                    pending.SetLength(0);
                    continue;
                }

                if (result.Count > 0)
                {
                    pending.Write(buffer, 0, result.Count);
                }

                if (!result.EndOfMessage)
                {
                    continue;
                }

                // 整条消息的原始字节收齐后只解码一次：多字节 UTF-8 字符即使跨 4KB 分块边界也不会被拆成两半。
                var text = Encoding.UTF8.GetString(pending.GetBuffer(), 0, (int)pending.Length);
                pending.SetLength(0);
                DispatchFrame(text);
            }
        }

        /// <summary>整帧文本 → 仅 <c>type</c> 为 <c>"req"</c> 的 JSON 对象入队；非 JSON / 非对象 / 其他 type 一律忽略。</summary>
        private void DispatchFrame(string text)
        {
            JsonObject? request;
            try
            {
                request = JsonNode.Parse(text) as JsonObject;
            }
            catch (Exception)
            {
                return;
            }

            if (request is null)
            {
                return;
            }

            if (!string.Equals(ReadString(request, "type"), "req", StringComparison.Ordinal))
            {
                return;
            }

            Enqueue(request);
        }

        /// <summary>有界入队：超过 <see cref="_maxQueued"/> 时先丢最旧的再用新请求入队。</summary>
        private void Enqueue(JsonObject request)
        {
            while (_queue.Count >= _maxQueued && _queue.TryDequeue(out _))
            {
            }

            _queue.Enqueue(request);
        }

        private void ClearQueue()
        {
            while (_queue.TryDequeue(out _))
            {
            }
        }

        // ───────────────────────── 发送 ─────────────────────────

        /// <summary>向当前连接发一条文本帧；未连接 / 非 Open 状态直接返回（不抛），发送期断线异常
        /// （<see cref="WebSocketException"/> / <see cref="ObjectDisposedException"/>）同样吞掉不抛。</summary>
        private async Task SendTextAsync(string text, CancellationToken ct)
        {
            var ws = _socket;
            if (ws is null || ws.State != WebSocketState.Open)
            {
                return;
            }

            try
            {
                await SendTextAsync(ws, text, ct).ConfigureAwait(false);
            }
            catch (WebSocketException)
            {
                // 检查与发送之间连接断了：宿主循环不应被这种发送期竞争异常打断。
            }
            catch (ObjectDisposedException)
            {
            }
        }

        /// <summary>向指定连接发一条文本帧（串行化于 <see cref="_sendLock"/>；hello 用）。</summary>
        private async Task SendTextAsync(WebSocket ws, string text, CancellationToken ct)
        {
            if (ws.State != WebSocketState.Open)
            {
                return;
            }

            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(text)), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        /// <summary>合成一条 <c>bridge_failed</c> 响应（handler 抛普通异常 / 返回 null 时共用同一形状）。</summary>
        private static JsonObject BuildBridgeFailed(JsonObject request, string message)
        {
            return new JsonObject
            {
                ["type"] = "res",
                ["id"] = ReadString(request, "id"),
                ["ok"] = false,
                ["error"] = new JsonObject
                {
                    ["code"] = "bridge_failed",
                    ["message"] = message,
                },
            };
        }

        private static string ReadString(JsonObject request, string key)
        {
            return request[key] is JsonValue value && value.TryGetValue<string>(out var text) && text is not null
                ? text.Trim()
                : string.Empty;
        }
    }
}
