using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Hosts.Net8;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Types;
using UnityLlmTransport;

namespace PiUnityAgent.Hosts.Tests.Testing;

/// <summary>
/// 端到端测试工具箱（T56 / T58 与 Task 14 的 E2E 验收共用）：临时存档根、内置 OpenAI 兼容 provider 的
/// SSE 响应脚本（openai-completions wire：<c>data: {...}\n\n</c> + 结尾 <c>data: [DONE]\n\n</c>）、
/// 可排队响应的 <see cref="MockTransport"/> 脚本器、<see cref="Net8Host"/> + <see cref="SessionHost"/> 装配与会话创建。
/// </summary>
internal static class E2ETestKit
{
    /// <summary>默认选用的内置 provider：<c>deepseek</c>（<c>openai-completions</c> wire，不触网）。</summary>
    internal const string DefaultProviderId = "deepseek";

    /// <summary>默认选用的内置模型：<c>deepseek-flash</c>（见 <c>src/PiUnityAgent.Ai/Providers/ModelData/deepseek.json</c>）。</summary>
    internal const string DefaultModelId = "deepseek-flash";

    private const string UsageJson = "{\"prompt_tokens\":10,\"completion_tokens\":5}";

    /// <summary>造一个尚未创建的临时存档根路径（<c>pua-e2e-&lt;guid&gt;</c>）。</summary>
    internal static string CreateTempRoot()
        => Path.Combine(Path.GetTempPath(), "pua-e2e-" + Guid.NewGuid().ToString("N"));

    /// <summary>造一个已创建、<see cref="TempRoot.Dispose"/> 时尽力递归删除的临时存档根。</summary>
    internal static TempRoot NewTempRoot() => new TempRoot();

    /// <summary>临时存档根（<see cref="IDisposable"/>）：退出时递归删目录，删不掉也不让断言失败。</summary>
    internal sealed class TempRoot : IDisposable
    {
        internal TempRoot()
        {
            Root = CreateTempRoot();
            Directory.CreateDirectory(Root);
        }

        internal string Root { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, true);
            }
            catch
            {
                // 尽力清理：临时目录残留不影响断言
            }
        }
    }

    // ───────────────────────── openai-completions SSE 脚本 ─────────────────────────

    /// <summary>把若干 JSON 数据帧拼成一个 200 <c>text/event-stream</c> 响应（每帧一个 chunk，结尾补 <c>data: [DONE]\n\n</c>）。</summary>
    internal static MockResponse OpenAiSse(params string[] dataPayloads)
        => OpenAiSse(TimeSpan.Zero, dataPayloads);

    /// <summary>同上，每个 chunk 读出前延迟 <paramref name="chunkDelay"/>（给流式窗口留时间）。</summary>
    internal static MockResponse OpenAiSse(TimeSpan chunkDelay, params string[] dataPayloads)
    {
        var chunks = new List<ReadOnlyMemory<byte>>();
        if (dataPayloads is not null)
        {
            foreach (var payload in dataPayloads)
            {
                chunks.Add(Encoding.UTF8.GetBytes("data: " + payload + "\n\n"));
            }
        }
        chunks.Add(Encoding.UTF8.GetBytes("data: [DONE]\n\n"));

        return new MockResponse
        {
            StatusCode = 200,
            Headers = new TransportHeaders { ["content-type"] = "text/event-stream" },
            Chunks = chunks,
            ChunkDelay = chunkDelay,
        };
    }

    /// <summary>一条文本 delta 的 chunk：<c>{"choices":[{"index":0,"delta":{"content":"..."}}]}</c>。</summary>
    internal static string ContentDeltaChunk(string text)
        => new JsonObject
        {
            ["choices"] = new JsonArray
            {
                new JsonObject
                {
                    ["index"] = 0,
                    ["delta"] = new JsonObject { ["content"] = text },
                },
            },
        }.ToJsonString();

    /// <summary>收尾 chunk：<c>{"choices":[{"index":0,"delta":{},"finish_reason":"..."}], "usage": {...}?}</c>。</summary>
    internal static string FinishChunk(string finishReason = "stop", string? usageJson = UsageJson)
    {
        var choice = new JsonObject
        {
            ["index"] = 0,
            ["delta"] = new JsonObject(),
            ["finish_reason"] = finishReason,
        };
        var chunk = new JsonObject { ["choices"] = new JsonArray { choice } };
        if (usageJson is not null) chunk["usage"] = JsonNode.Parse(usageJson);
        return chunk.ToJsonString();
    }

    /// <summary>工具调用的首个 chunk：带 <c>id</c> / <c>type</c> / <c>function.name</c> / 空 <c>arguments</c>。</summary>
    internal static string ToolCallStartChunk(string callId, string toolName)
        => new JsonObject
        {
            ["choices"] = new JsonArray
            {
                new JsonObject
                {
                    ["index"] = 0,
                    ["delta"] = new JsonObject
                    {
                        ["tool_calls"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["index"] = 0,
                                ["id"] = callId,
                                ["type"] = "function",
                                ["function"] = new JsonObject
                                {
                                    ["name"] = toolName,
                                    ["arguments"] = string.Empty,
                                },
                            },
                        },
                    },
                },
            },
        }.ToJsonString();

    /// <summary>工具调用的参数续片：<c>{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"..."}}]}}]}</c>。</summary>
    internal static string ToolCallArgumentsChunk(string partialArguments)
        => new JsonObject
        {
            ["choices"] = new JsonArray
            {
                new JsonObject
                {
                    ["index"] = 0,
                    ["delta"] = new JsonObject
                    {
                        ["tool_calls"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["index"] = 0,
                                ["function"] = new JsonObject { ["arguments"] = partialArguments },
                            },
                        },
                    },
                },
            },
        }.ToJsonString();

    /// <summary>文本回复脚本：若干文本 delta → <c>finish_reason=stop</c> → <c>[DONE]</c>。</summary>
    internal static MockResponse TextScript(params string[] deltas)
        => TextScript(TimeSpan.Zero, deltas);

    /// <summary>同上，每个 chunk 之间延迟 <paramref name="chunkDelay"/>。</summary>
    internal static MockResponse TextScript(TimeSpan chunkDelay, params string[] deltas)
    {
        var payloads = new List<string>();
        if (deltas is not null)
        {
            foreach (var delta in deltas) payloads.Add(ContentDeltaChunk(delta));
        }
        payloads.Add(FinishChunk("stop"));
        return OpenAiSse(chunkDelay, payloads.ToArray());
    }

    /// <summary>工具调用回复脚本：<c>tool_calls</c>（名字 + 参数 JSON 串）→ <c>finish_reason=tool_calls</c> → <c>[DONE]</c>。</summary>
    internal static MockResponse ToolCallScript(
        string toolName,
        string argumentsJson = "{}",
        string callId = "call_1",
        TimeSpan chunkDelay = default)
    {
        var payloads = new List<string> { ToolCallStartChunk(callId, toolName) };
        if (!string.IsNullOrEmpty(argumentsJson)) payloads.Add(ToolCallArgumentsChunk(argumentsJson));
        payloads.Add(FinishChunk("tool_calls", usageJson: null));
        return OpenAiSse(chunkDelay, payloads.ToArray());
    }

    // ───────────────────────── 宿主与会话 ─────────────────────────

    /// <summary>用 <see cref="Net8Host"/> 当生产宿主，再以公共 3 参构造装配 <see cref="SessionHost"/>（worldId 默认 <c>w1</c>）。</summary>
    internal static (SessionHost Host, Net8Host Net8) NewHost(
        string root,
        IStreamingHttpTransport transport,
        string worldId = "w1")
    {
        var net8 = new Net8Host(root, transport);
        var host = new SessionHost(net8, new PiSettings(), worldId);
        return (host, net8);
    }

    /// <summary>
    /// 建（或取）会话并按 <c>AgentSessionOptions</c> 装配：<paramref name="tools"/> / <paramref name="extensions"/> /
    /// 模型 <see cref="ModelOptions.Default"/> = <c>(providerId, modelId)</c>；随后给该 provider 设测试 key（请求前凭据才被查）。
    /// </summary>
    internal static async Task<IAgentSession> NewSessionAsync(
        SessionHost host,
        string key,
        string providerId,
        string modelId,
        ITool[]? tools = null,
        IExtension[]? extensions = null,
        ModelOptions? modelOptionsExtra = null,
        string systemPrompt = "sys",
        CancellationToken ct = default)
    {
        if (host is null) throw new ArgumentNullException(nameof(host));

        var options = new AgentSessionOptions(key, systemPrompt, tools ?? Array.Empty<ITool>())
        {
            Model = (modelOptionsExtra ?? new ModelOptions()) with { Default = new ModelRef(providerId, modelId) },
            Extensions = extensions,
        };
        var session = await host.GetOrCreateSessionAsync(key, options, ct).ConfigureAwait(false);
        await session.Credentials.SetApiKeyAsync(providerId, "test-key", ct).ConfigureAwait(false);
        return session;
    }

    // ───────────────────────── 泵帧 / 轮询 ─────────────────────────

    /// <summary>
    /// 调 <see cref="HostCore.Pump"/>（宿主帧泵：先主线程队列、再会话的 <c>OnFrame</c> 送事件）直到 <paramref name="condition"/> 成立；
    /// 超时抛 <see cref="TimeoutException"/>。用于扩展的帧分发回调（如 <c>On(ToolEnded)</c>）落盘之后才能断言的场景。
    /// </summary>
    internal static async Task PumpUntilAsync(
        Net8Host host,
        Func<bool> condition,
        int timeoutMs = 5000,
        string what = "condition")
    {
        if (host is null) throw new ArgumentNullException(nameof(host));
        if (condition is null) throw new ArgumentNullException(nameof(condition));

        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            host.Pump();
            if (condition()) return;
            if (ElapsedMs(started) > timeoutMs)
            {
                throw new TimeoutException("PumpUntilAsync 等待超时：" + what);
            }
            await Task.Delay(5).ConfigureAwait(false);
        }
    }

    /// <summary>轮询（不调 Pump）直到 <paramref name="condition"/> 成立；超时抛 <see cref="TimeoutException"/>。用于流式 partial 窗口。</summary>
    internal static async Task WaitUntilAsync(
        Func<bool> condition,
        string what,
        int timeoutMs = 5000)
    {
        if (condition is null) throw new ArgumentNullException(nameof(condition));

        var started = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (ElapsedMs(started) > timeoutMs)
            {
                throw new TimeoutException("WaitUntilAsync 等待超时：" + what);
            }
            await Task.Delay(2).ConfigureAwait(false);
        }
    }

    private static long ElapsedMs(long startedTicks)
        => (Stopwatch.GetTimestamp() - startedTicks) * 1000 / Stopwatch.Frequency;
}

/// <summary>脚本化传输：<see cref="MockTransport"/> 的包装，排队响应、每次请求消耗一个；请求记录走 <see cref="Requests"/>。</summary>
/// <remarks>队列加锁：<see cref="Enqueue"/> 可在 run 进行中从测试线程补脚本。</remarks>
internal sealed class ScriptedTransport
{
    private readonly object _gate = new object();
    private readonly Queue<MockResponse> _responses = new Queue<MockResponse>();
    private readonly MockTransport _transport;

    internal ScriptedTransport(params MockResponse[] responses)
    {
        _transport = new MockTransport(Next);
        if (responses is not null)
        {
            foreach (var response in responses) Enqueue(response);
        }
    }

    /// <summary>交给 <see cref="E2ETestKit.NewHost"/> 的底层传输。</summary>
    internal MockTransport Transport => _transport;

    /// <summary>已收到的传输层请求（顺序）。</summary>
    internal IReadOnlyList<TransportRequest> Requests => _transport.Requests;

    /// <summary>还没被消耗的脚本条数。</summary>
    internal int PendingCount
    {
        get { lock (_gate) return _responses.Count; }
    }

    /// <summary>再排一个响应（可在 run 进行中调用）。</summary>
    internal void Enqueue(MockResponse response)
    {
        if (response is null) throw new ArgumentNullException(nameof(response));
        lock (_gate) _responses.Enqueue(response);
    }

    private MockResponse Next(TransportRequest request)
    {
        lock (_gate)
        {
            if (_responses.Count == 0)
            {
                throw new InvalidOperationException(
                    "ScriptedTransport：脚本队列已空（请求 #" + _transport.Requests.Count + " " + request.Method + " " + request.Url + "）");
            }
            return _responses.Dequeue();
        }
    }
}
