using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Hosts.Net8;
using PiUnityAgent.Hosts.Tests.Testing;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Types;
using PiUnityAgent.Samples.L1_Encyclopedia;
using Xunit;

namespace PiUnityAgent.Hosts.Tests;

/// <summary>
/// P5.9 端到端验收（spec §4.8 / T51–T55、T57）：<see cref="Net8Host"/> 作为生产路径宿主（真 <c>RootedFileStore</c> 临时根 +
/// 进程内 <c>MockTransport</c>，不触网）+ 公共 <c>SessionHost</c> ctor，走「宿主 → 会话 → 模型/工具 → 落盘 → 帧泵事件」全链。
/// </summary>
/// <remarks>
/// 只经公共 Runtime 接口（本程序集看不到 Runtime <c>internal</c>）：<see cref="IAgentSession"/> / <c>SessionHost</c> /
/// <see cref="AgentSessionOptions"/> 与 Hosts 公共件。会话文件是<b>懒创建</b>（<c>FactWiringTests</c> 的既有行为：
/// 首条对话前 <c>SessionFile == null</c>、不建文件），所以断言「落盘在 <c>World_w1/sessions/</c>」的用例会先跑一轮文本对话
/// 让文件真正出现（与 spec §4.8 ① 的「header + 首条 entry」一致）。
/// </remarks>
public class HostEndToEndTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    // ═════════════════════════════ T51：建会话落盘 + SessionStarted 经帧泵送达 ═════════════════════════════

    /// <summary>
    /// T51 / 验收①：公共 3 参 <c>SessionHost</c> + <c>Net8Host</c> 建会话 → <c>World_w1/sessions/yaolao_chat.jsonl</c> 落盘
    /// （首行 header 可解析、其后有 message entry）；<c>SessionStarted</c> 订阅 + <c>host.Pump()</c> 后送达，
    /// 回调线程 == 构造宿主并调 Pump 的主线程（<c>QueueMainThread</c> 捕获的线程）。
    /// </summary>
    [Fact]
    public void T51_acceptance_1_create_session_persists_under_world_w1_and_emits_SessionStarted_via_pump()
    {
        using var temp = E2ETestKit.NewTempRoot();
        var transport = new ScriptedTransport(E2ETestKit.TextScript("你好"));

        // 全程同步（无 await 切换线程）：Net8Host 的默认 QueueMainThread 捕获当前线程为主线程，
        // 随后同一个线程调 Pump —— 回调线程与主线程 id 可直接比对。
        var hostThreadId = Environment.CurrentManagedThreadId;
        var net8 = new Net8Host(temp.Root, transport.Transport);
        var mainThread = Assert.IsType<QueueMainThread>(net8.MainThread);
        var sessionHost = new SessionHost(net8, new PiSettings(), "w1");
        try
        {
            var options = new AgentSessionOptions("yaolao/chat", "sys", Array.Empty<ITool>())
            {
                Model = new ModelOptions
                {
                    Default = new ModelRef(E2ETestKit.DefaultProviderId, E2ETestKit.DefaultModelId),
                },
            };
            var session = Wait(sessionHost.GetOrCreateSessionAsync("yaolao/chat", options, Ct));

            // 懒创建：建会话本身不写文件（首条对话之前 SessionFile 为 null）
            Assert.Null(session.SessionFile);
            Assert.False(Directory.Exists(Path.Combine(temp.Root, "World_w1", "sessions")));

            // SessionStarted 在工厂里入队（返回之前）；此时订阅，尚未 Pump → 还没收到
            var started = new List<(SessionStartedPayload Payload, int ThreadId)>();
            using (var sub = session.Subscribe(evt =>
            {
                if (evt.Kind == AgentSessionEventKind.SessionStarted)
                {
                    lock (started) started.Add(((SessionStartedPayload)evt.Payload!, Environment.CurrentManagedThreadId));
                }
            }))
            {
                Assert.Empty(started);

                Assert.True(mainThread.IsMainThread);
                Assert.Equal(hostThreadId, Environment.CurrentManagedThreadId);
                net8.Pump();

                var received = Assert.Single(started);
                Assert.Equal("yaolao/chat", received.Payload.SessionKey);
                Assert.Equal(SessionOrigin.New, received.Payload.Origin);
                Assert.Equal(0, received.Payload.EntryCount);
                Assert.False(string.IsNullOrEmpty(received.Payload.SessionId));
                Assert.Equal(hostThreadId, received.ThreadId);

                // 跑一轮文本对话让会话真正落盘（header + 首条 entry），再断文件路径与 header
                Wait(session.Credentials.SetApiKeyAsync(E2ETestKit.DefaultProviderId, "test-key", Ct));
                var result = Wait(session.RunAsync(new UserTrigger("hi"), Ct));
                Assert.Equal(RunStatus.Completed, result.Status);
                Assert.Equal("你好", result.FinalText);

                Assert.Equal("World_w1/sessions/yaolao_chat.jsonl", session.SessionFile);
                var path = Path.Combine(temp.Root, "World_w1", "sessions", "yaolao_chat.jsonl");
                Assert.True(File.Exists(path), "会话文件未落盘：" + path);
                Assert.True(File.Exists(Path.Combine(temp.Root, session.SessionFile!.Replace('/', Path.DirectorySeparatorChar))));
                Assert.Contains("World_w1", session.SessionFile);
                Assert.Contains("sessions", session.SessionFile);
                Assert.EndsWith("yaolao_chat.jsonl", session.SessionFile);

                var lines = File.ReadAllLines(path);
                Assert.True(lines.Length >= 3, "应含 header 与至少 user/assistant 两条 message entry，实际行数=" + lines.Length);
                var header = Assert.IsType<JsonObject>(JsonNode.Parse(lines[0]));
                Assert.Equal("session", header["type"]!.GetValue<string>());
                Assert.Equal(1, header["version"]!.GetValue<int>());
                Assert.Equal("w1", header["worldId"]!.GetValue<string>());
                Assert.Equal("yaolao/chat", header["key"]!.GetValue<string>());
                Assert.False(string.IsNullOrEmpty(header["id"]!.GetValue<string>()));
                Assert.Contains(lines, line => line.Contains("\"type\":\"message\"", StringComparison.Ordinal));
            }
        }
        finally
        {
            Wait(sessionHost.DisposeAsync().AsTask());
        }
    }

    // ═════════════════════════════ T52：内置 provider 真实 SSE 流端到端 ═════════════════════════════

    /// <summary>
    /// T52 / 验收②：内置 OpenAI 兼容 provider（<c>deepseek/deepseek-flash</c>）真实 <c>StreamSimple</c> + SSE 解析链；
    /// <c>MockTransport</c> 给 ≥2 文本 delta + stop（带 usage）+ <c>[DONE]</c>。断言 Completed / FinalText / Usage 落账 /
    /// 消息与 entry 落盘 / 流式中 partial 非 null 且为终态前缀 / 终态 null / 订阅者经 Pump 收到 MessageEnded + EntryAppended /
    /// 请求恰一次且为 provider 的 <c>POST .../chat/completions</c>（不触网）。
    /// </summary>
    [Fact]
    public async Task T52_acceptance_2_real_provider_sse_stream_end_to_end()
    {
        using var temp = E2ETestKit.NewTempRoot();
        var transport = new ScriptedTransport(
            E2ETestKit.TextScript(TimeSpan.FromMilliseconds(250), "你好，", "道友"));

        var (host, net8) = E2ETestKit.NewHost(temp.Root, transport.Transport);
        var events = new List<AgentSessionEvent>();
        var eventsGate = new object();
        List<AgentSessionEvent> Snapshot()
        {
            lock (eventsGate) return events.ToList();
        }

        try
        {
            var session = await E2ETestKit.NewSessionAsync(
                host, "yaolao/chat", E2ETestKit.DefaultProviderId, E2ETestKit.DefaultModelId);
            using var sub = session.Subscribe(evt => { lock (eventsGate) events.Add(evt); });

            var runTask = session.RunAsync(new UserTrigger("hi"), Ct);

            // 流式窗口：Phase == Streaming 且 partial 非 null（有文本）时抓到一条前缀
            Message? partial = null;
            var started = Stopwatch.GetTimestamp();
            while (ElapsedMs(started) < 5000)
            {
                if (!runTask.IsCompleted && session.Status.Phase == AgentPhase.Streaming)
                {
                    var current = await session.GetCurrentPartialAsync(Ct);
                    if (current is not null && TextOf(current).Length > 0)
                    {
                        partial = current;
                        break;
                    }
                }
                if (runTask.IsCompleted) break;
                await Task.Delay(2);
            }

            Assert.NotNull(partial);
            var partialText = TextOf(partial!);
            Assert.NotEmpty(partialText);
            Assert.StartsWith(partialText, "你好，道友");

            var result = await runTask;
            Assert.True(result.Status == RunStatus.Completed, "run 未 Completed：" + result.Status);

            // FinalText 等于拼接文本
            Assert.Equal("你好，道友", result.FinalText);

            // Usage 写入（脚本 finish chunk：prompt_tokens=10 / completion_tokens=5）
            Assert.Equal(10, result.Usage.Input);
            Assert.Equal(5, result.Usage.Output);
            Assert.Equal(15, result.Usage.TotalTokens);

            // 消息：user("hi") + assistant("你好，道友")
            var user = Assert.Single(session.Messages.OfType<UserMessage>());
            Assert.Equal("hi", TextOf(user));
            var assistant = Assert.Single(session.Messages.OfType<AssistantMessage>());
            Assert.Equal("你好，道友", TextOf(assistant));

            // entry 落盘（GetRecentEntries 的 Message 类）：P6 起 Net8Host 实现 IWorkspaceRootSource → 会话注册内置五工具，
            // Core 的 DeclareToolChanges 在首轮前先落一条工具声明 SystemMessage（Content 空、ToolsAdded = 五件），其后 user + assistant。
            var messageEntries = session.GetRecentEntries(50, new[] { EntryKind.Message }).OfType<MessageEntry>().ToList();
            Assert.Equal(3, messageEntries.Count);
            var toolDeclaration = Assert.IsType<SystemMessage>(messageEntries[0].Message);
            Assert.Equal(
                new[] { "read", "ls", "grep", "find", "write" },
                toolDeclaration.ToolsAdded!.Select(t => t.Name).ToArray());
            var firstUser = Assert.IsType<UserMessage>(messageEntries[1].Message);
            Assert.Equal("hi", TextOf(firstUser));
            var secondAssistant = Assert.IsType<AssistantMessage>(messageEntries[2].Message);
            Assert.Equal("你好，道友", TextOf(secondAssistant));

            // 终态 partial 为 null
            Assert.Null(await session.GetCurrentPartialAsync(Ct));

            // 状态回到 Idle
            Assert.Equal(AgentPhase.Idle, session.Status.Phase);
            Assert.True(session.Status.IsIdle);

            // 订阅者经 host.Pump() 收到 MessageEnded（assistant）与 EntryAppended
            await E2ETestKit.PumpUntilAsync(
                net8,
                () => Snapshot().Any(e => e.Kind == AgentSessionEventKind.MessageEnded)
                   && Snapshot().Any(e => e.Kind == AgentSessionEventKind.EntryAppended),
                what: "MessageEnded + EntryAppended");
            var delivered = Snapshot();
            var messageEnded = delivered
                .Where(e => e.Kind == AgentSessionEventKind.MessageEnded)
                .Select(e => Assert.IsType<MessageEndedPayload>(e.Payload))
                .ToList();
            Assert.Contains(messageEnded, p => p.Role == MessageRole.Assistant);
            Assert.Contains(messageEnded, p => p.Role == MessageRole.User);
            Assert.Contains(delivered, e => e.Kind == AgentSessionEventKind.EntryAppended
                && ((EntrySummary)e.Payload!).Kind == EntryKind.Message);

            // 传输：恰一次请求，POST 到所选内置 provider 的 chat/completions 端点（MockTransport 保证不触网）
            var request = Assert.Single(transport.Requests);
            Assert.Equal("POST", request.Method);
            Assert.Equal("https://api.deepseek.com/chat/completions", request.Url);
            var requestBody = Encoding.UTF8.GetString(request.Body.Span);
            Assert.Contains("deepseek-flash", requestBody);
            Assert.Contains("hi", requestBody);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    // ═════════════════════════════ T53：IMainThreadTool 在专用泵线程执行 ═════════════════════════════

    /// <summary>
    /// T53 / 验收③：专用「主线程」线程循环调 <c>host.Pump()</c>；<c>Net8Host</c> 以 <see cref="QueueMainThread"/>（显式泵线程 id）
    /// 注入。工具实现 <see cref="ITool"/> + <see cref="IMainThreadTool"/>，记录执行线程与 <c>ctx.Status.Phase</c>：
    /// 断言执行线程 == 泵线程、Phase == <c>WaitingMainThread</c>、<c>ToolInfo.RunsOnMainThread == true</c>、
    /// run 后 <c>IsIdle</c>、消息顺序 assistant(toolCall) 紧邻 toolResult。
    /// </summary>
    [Fact]
    public async Task T53_acceptance_3_IMainThreadTool_runs_on_dedicated_pump_thread()
    {
        using var temp = E2ETestKit.NewTempRoot();
        var transport = new ScriptedTransport(
            E2ETestKit.ToolCallScript("probe", "{}", callId: "call_probe"),
            E2ETestKit.TextScript("done"));

        var hostSlot = new Net8Host?[1];
        var stop = 0;
        var pumpThreadId = 0;
        using var ready = new ManualResetEventSlim(false);
        var pumpThread = new Thread(() =>
        {
            pumpThreadId = Environment.CurrentManagedThreadId;
            ready.Set();
            while (Volatile.Read(ref stop) == 0)
            {
                var h = Volatile.Read(ref hostSlot[0]);
                if (h is not null) h.Pump();
                Thread.Sleep(2);
            }
        })
        {
            IsBackground = true,
            Name = "HostEndToEndTests.T53.Pump",
        };
        pumpThread.Start();
        ready.Wait();

        var mainThread = new QueueMainThread(pumpThreadId);
        var net8 = new Net8Host(temp.Root, transport.Transport, mainThread: mainThread);
        Volatile.Write(ref hostSlot[0], net8);
        var sessionHost = new SessionHost(net8, new PiSettings(), "w1");
        var probe = new ProbeTool();
        try
        {
            var session = await E2ETestKit.NewSessionAsync(
                sessionHost,
                "yaolao/chat",
                E2ETestKit.DefaultProviderId,
                E2ETestKit.DefaultModelId,
                tools: new ITool[] { probe });

            var result = await session.RunAsync(new UserTrigger("go"), Ct);
            Assert.True(result.Status == RunStatus.Completed, "run 未 Completed：" + result.Status);
            Assert.Equal("done", result.FinalText);

            // 工具恰执行一次：在泵线程上、此刻 Phase == WaitingMainThread
            Assert.Equal(1, probe.CallCount);
            Assert.Equal(pumpThreadId, probe.ExecutedThreadId);
            Assert.NotEqual(Environment.CurrentManagedThreadId, probe.ExecutedThreadId);
            Assert.Equal(AgentPhase.WaitingMainThread, probe.PhaseAtExecution);

            // 工具目录如实暴露 RunsOnMainThread
            var catalog = await session.GetToolCatalogAsync(Ct);
            var probeInfo = Assert.Single(catalog, t => t.Name == "probe");
            Assert.True(probeInfo.RunsOnMainThread);

            // run 结束回到 Idle
            Assert.True(session.Status.IsIdle);
            Assert.Equal(AgentPhase.Idle, session.Status.Phase);

            // entry / 消息顺序：assistant(toolCalls) 紧邻 toolResult（索引差 1）
            var messages = session.Messages.ToList();
            var callIndex = messages.FindIndex(m => m is AssistantMessage a && a.Content.Any(c => c is ToolCall));
            Assert.True(callIndex >= 0, "未找到带 toolCall 的 assistant 消息");
            Assert.True(callIndex + 1 < messages.Count, "assistant(toolCalls) 之后没有消息");
            var toolResult = Assert.IsType<ToolResultMessage>(messages[callIndex + 1]);
            Assert.Equal("call_probe", toolResult.ToolCallId);
            Assert.Equal("probe", toolResult.ToolName);
            Assert.False(toolResult.IsError);
            Assert.Equal("probe-ok", TextOf(toolResult));
        }
        finally
        {
            Volatile.Write(ref stop, 1);
            if (pumpThread.IsAlive) pumpThread.Join(5000);
            await sessionHost.DisposeAsync();
        }
    }

    // ═════════════════════════════ T54：SetWorldAsync 换目录并关闭旧会话 ═════════════════════════════

    /// <summary>
    /// T54 / 验收④：w1 会话跑一轮落盘在 <c>World_w1/sessions/</c>；<c>SetWorldAsync("w2")</c> 关闭旧会话并送达
    /// <c>SessionClosing{Reason=WorldChanged}</c>；旧会话再 <c>RunAsync</c> 抛异常；<c>WorldId == "w2"</c>；
    /// 同容器取新会话是另一对象、落盘在 <c>World_w2/sessions/</c>；旧文件仍留在 <c>World_w1/</c>。
    /// </summary>
    [Fact]
    public async Task T54_acceptance_4_set_world_switches_directory_and_closes_old_sessions()
    {
        using var temp = E2ETestKit.NewTempRoot();
        var transport = new ScriptedTransport(
            E2ETestKit.TextScript("ok"),
            E2ETestKit.TextScript("ok2"));
        var (sessionHost, net8) = E2ETestKit.NewHost(temp.Root, transport.Transport);

        var closings = new List<SessionClosingPayload>();
        var closingsGate = new object();
        try
        {
            var oldSession = await E2ETestKit.NewSessionAsync(
                sessionHost, "yaolao/chat", E2ETestKit.DefaultProviderId, E2ETestKit.DefaultModelId);
            var first = await oldSession.RunAsync(new UserTrigger("hi"), Ct);
            Assert.Equal(RunStatus.Completed, first.Status);
            Assert.Equal("ok", first.FinalText);

            var oldFile = Path.Combine(temp.Root, "World_w1", "sessions", "yaolao_chat.jsonl");
            Assert.Equal("World_w1/sessions/yaolao_chat.jsonl", oldSession.SessionFile);
            Assert.True(File.Exists(oldFile), "w1 会话文件不存在：" + oldFile);

            // 清掉上一轮残留事件（无人订阅），再订阅 SessionClosing
            net8.Pump();
            using var sub = oldSession.Subscribe(evt =>
            {
                if (evt.Kind == AgentSessionEventKind.SessionClosing)
                {
                    lock (closingsGate) closings.Add((SessionClosingPayload)evt.Payload!);
                }
            });

            await sessionHost.SetWorldAsync("w2", Ct);
            net8.Pump();

            Assert.Equal("w2", sessionHost.WorldId);
            var closing = Assert.Single(closings);
            Assert.Equal(SessionCloseReason.WorldChanged, closing.Reason);

            // 旧会话不可用：再 RunAsync 抛异常，Phase 仍是 Idle
            await Assert.ThrowsAnyAsync<Exception>(
                () => oldSession.RunAsync(new UserTrigger("again"), Ct));
            Assert.Equal(AgentPhase.Idle, oldSession.Status.Phase);

            // 旧档文件不删
            Assert.True(File.Exists(oldFile), "换档后旧会话文件被删了：" + oldFile);

            // 新会话：新对象、落盘在 World_w2/sessions/
            var options = new AgentSessionOptions("k", "sys", Array.Empty<ITool>())
            {
                Model = new ModelOptions
                {
                    Default = new ModelRef(E2ETestKit.DefaultProviderId, E2ETestKit.DefaultModelId),
                },
            };
            var s2 = await sessionHost.GetOrCreateSessionAsync("k", options, Ct);
            Assert.NotSame(oldSession, s2);
            await s2.Credentials.SetApiKeyAsync(E2ETestKit.DefaultProviderId, "test-key", Ct);
            var second = await s2.RunAsync(new UserTrigger("hey"), Ct);
            Assert.Equal(RunStatus.Completed, second.Status);
            Assert.Equal("ok2", second.FinalText);

            Assert.Equal("World_w2/sessions/k.jsonl", s2.SessionFile);
            Assert.True(File.Exists(Path.Combine(temp.Root, "World_w2", "sessions", "k.jsonl")));
            Assert.Equal("w2", sessionHost.WorldId);
        }
        finally
        {
            await sessionHost.DisposeAsync();
        }
    }

    // ═════════════════════════════ T55：samples L1 EncyclopediaTool 能跑 ═════════════════════════════

    /// <summary>
    /// T55 / 验收⑤：<c>options.Tools = [new EncyclopediaTool(...)]</c>（只实现 <c>ITool</c>，未覆写 <c>ReconcileAsync</c>）；
    /// 首轮 SSE <c>tool_calls</c> <c>query_encyclopedia {"name":"张三"}</c> → 工具结果进 <c>toolResult</c> 且第二轮请求体带上 →
    /// 次轮最终文本 → <c>Completed</c> / <c>FinalText == "已查询。"</c>。
    /// </summary>
    [Fact]
    public async Task T55_acceptance_5_samples_L1_encyclopedia_tool_runs()
    {
        using var temp = E2ETestKit.NewTempRoot();
        var transport = new ScriptedTransport(
            E2ETestKit.ToolCallScript("query_encyclopedia", "{\"name\":\"张三\"}", callId: "call_1"),
            E2ETestKit.TextScript("已查询。"));
        var (host, net8) = E2ETestKit.NewHost(temp.Root, transport.Transport);
        try
        {
            var tool = new EncyclopediaTool(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["张三"] = "张三，江湖第一医师。",
            });
            var session = await E2ETestKit.NewSessionAsync(
                host,
                "yaolao/chat",
                E2ETestKit.DefaultProviderId,
                E2ETestKit.DefaultModelId,
                tools: new ITool[] { tool });

            var result = await session.RunAsync(new UserTrigger("查张三"), Ct);
            Assert.True(result.Status == RunStatus.Completed, "run 未 Completed：" + result.Status + "；LastError=" + session.Status.LastError);
            Assert.Equal("已查询。", result.FinalText);
            Assert.Equal(2, transport.Requests.Count);

            // 工具结果消息：文本含小传、非错误
            var toolResult = Assert.Single(session.Messages.OfType<ToolResultMessage>());
            Assert.False(toolResult.IsError);
            Assert.Equal("query_encyclopedia", toolResult.ToolName);
            Assert.Equal("call_1", toolResult.ToolCallId);
            Assert.Contains("张三，江湖第一医师。", TextOf(toolResult));

            // 第二轮请求体（UTF-8 解码后按 JSON 解析；STJ 默认编码器把中文转成 \uXXXX 转义，内容语义不变）
            // 含上一步 toolResult 文本（role=tool 的消息）
            var secondRequest = Encoding.UTF8.GetString(transport.Requests[1].Body.Span);
            Assert.Contains("\"role\":\"tool\"", secondRequest);
            var secondBody = Assert.IsType<JsonObject>(JsonNode.Parse(secondRequest));
            var toolMessage = Assert.Single(
                secondBody["messages"]!.AsArray().OfType<JsonObject>(),
                m => m["role"]?.GetValue<string>() == "tool");
            Assert.Contains("张三，江湖第一医师。", toolMessage["content"]!.GetValue<string>());
            Assert.Equal("call_1", toolMessage["tool_call_id"]!.GetValue<string>());

            // 首轮请求体带上了工具 schema
            var firstRequest = Encoding.UTF8.GetString(transport.Requests[0].Body.Span);
            Assert.Contains("query_encyclopedia", firstRequest);

            // 未覆写 ReconcileAsync：类上没有声明该方法（走 ITool 的默认实现）；即便反射能取到，声明类型也是接口
            var reconcile = typeof(EncyclopediaTool).GetMethod("ReconcileAsync");
            if (reconcile is not null)
            {
                Assert.Equal(typeof(ITool), reconcile.DeclaringType);
            }
            Assert.Null(typeof(EncyclopediaTool).GetMethod(
                "ReconcileAsync",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly));
            Assert.Equal(typeof(ITool), typeof(ITool).GetMethod("ReconcileAsync")!.DeclaringType);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    // ═════════════════════════════ T57：真磁盘 fsync 与 JsonlSessionStore 刷盘 ═════════════════════════════

    /// <summary>
    /// T57：<c>RootedFileStore</c> 真磁盘 fsync（<c>AppendLineAsync</c> + <c>FlushAsync</c> 独立句柄可读）；
    /// <c>JsonlSessionStore</c> 走它追加 <c>tool_pending</c> 关键条目自动 flush（独立 <c>File.ReadAllText</c> 已含该行，未显式 flush）；
    /// <c>WriteAllTextAsync</c> 覆盖后读回新值且无 <c>.tmp-</c> 残留；<c>DeleteAsync</c> 后读回 null。
    /// </summary>
    [Fact]
    public async Task T57_real_disk_fsync_and_jsonl_store_flush_with_rooted_store()
    {
        using var temp = E2ETestKit.NewTempRoot();
        var files = new RootedFileStore(temp.Root);

        // ① AppendLineAsync → FlushAsync → 独立 File.ReadAllText 读到该行
        await files.AppendLineAsync("s.jsonl", "{\"ok\":true}", Ct);
        await files.FlushAsync("s.jsonl", Ct);
        var onDisk = File.ReadAllText(Path.Combine(temp.Root, "s.jsonl"));
        Assert.Contains("{\"ok\":true}", onDisk);

        // ② JsonlSessionStore 追加 tool_pending 关键条目：自动 flush，不手动调 store flush
        var jsonl = new JsonlSessionStore(files, "sessions/k.jsonl");
        await jsonl.AppendAsync(new SessionHeader
        {
            Version = 1,
            Id = "8f3a7c21",
            WorldId = "w1",
            Key = "k",
            CreatedAtUtcTicks = 1764000000000L,
        }, Ct);
        await jsonl.AppendAsync(new CustomEntry
        {
            Id = "e001",
            ParentId = "8f3a7c21",
            TimestampUtcTicks = 1764000000001L,
            CustomType = "tool_pending",
            Data = new JsonObject { ["toolCallId"] = "call_1" },
        }, Ct);

        var sessionFile = Path.Combine(temp.Root, "sessions", "k.jsonl");
        Assert.Contains("\"tool_pending\"", File.ReadAllText(sessionFile));
        Assert.Contains("call_1", File.ReadAllText(sessionFile));

        // ③ WriteAllTextAsync 覆盖写：读回新值，无 .tmp- 残留
        await files.WriteAllTextAsync("w.txt", "v1", Ct);
        await files.WriteAllTextAsync("w.txt", "v2", Ct);
        Assert.Equal("v2", await files.ReadAllTextAsync("w.txt", Ct));
        Assert.Equal("v2", File.ReadAllText(Path.Combine(temp.Root, "w.txt")));
        Assert.Empty(Directory.GetFiles(temp.Root, "*.tmp-*", SearchOption.AllDirectories));
        Assert.DoesNotContain(await files.ListFilesAsync("", "*", Ct), f => f.Contains(".tmp-", StringComparison.Ordinal));

        // ④ DeleteAsync 后读回 null
        await files.DeleteAsync("w.txt", Ct);
        Assert.Null(await files.ReadAllTextAsync("w.txt", Ct));
        Assert.False(File.Exists(Path.Combine(temp.Root, "w.txt")));
    }

    // ═════════════════════════════ T23：内置 write → read 的模型 tool_call 端到端（P6） ═════════════════════════════

    /// <summary>
    /// T23（P6 spec §4.8 / §4.9）：真磁盘上模型两轮 tool_call：<c>write /work/note.md "hello p6"</c> →
    /// <c>read /work/note.md</c> → 终答文本「收到」。断言文件落盘内容、会话消息条目（按类型过滤：user 一条、
    /// 两条带 toolCall 的 assistant + 一条终答、两条 toolResult：write 字节回报全文 / read 读回原文）、
    /// 传输恰三次，以及工具目录含五个 <see cref="ToolSource.Builtin"/> 工具。
    /// </summary>
    [Fact]
    public async Task T23_builtin_write_then_read_roundtrip_over_real_disk()
    {
        using var temp = E2ETestKit.NewTempRoot();
        var transport = new ScriptedTransport(
            E2ETestKit.ToolCallScript("write", "{\"path\":\"/work/note.md\",\"content\":\"hello p6\"}", "call_w"),
            E2ETestKit.ToolCallScript("read", "{\"path\":\"/work/note.md\"}", "call_r"),
            E2ETestKit.TextScript("收到"));

        var (host, _) = E2ETestKit.NewHost(temp.Root, transport.Transport);
        try
        {
            var session = await E2ETestKit.NewSessionAsync(
                host, "p6/chat", E2ETestKit.DefaultProviderId, E2ETestKit.DefaultModelId);

            var result = await session.RunAsync(new UserTrigger("写一句再读回来"), Ct);
            Assert.True(result.Status == RunStatus.Completed, "run 未 Completed：" + result.Status);
            Assert.Equal("收到", result.FinalText);

            // 真磁盘：/work/note.md 落在 World_w1/work 下，内容为 write 写入的原文
            var notePath = Path.Combine(temp.Root, "World_w1", "work", "note.md");
            Assert.True(File.Exists(notePath), "未落盘：" + notePath);
            Assert.Equal("hello p6", File.ReadAllText(notePath));

            // 消息条目按类型过滤（首轮前有一条带工具声明的 SystemMessage，不写死消息条目总数）
            var messages = session.GetRecentEntries(50, new[] { EntryKind.Message })
                .OfType<MessageEntry>()
                .Select(entry => entry.Message)
                .ToList();

            var user = Assert.Single(messages.OfType<UserMessage>());
            Assert.Equal("写一句再读回来", TextOf(user));

            // 两轮工具调用各一条 assistant(toolCall)，随后一条终答文本
            var assistantMessages = messages.OfType<AssistantMessage>().ToList();
            Assert.Equal(3, assistantMessages.Count);
            var toolCalls = assistantMessages.SelectMany(a => a.Content.OfType<ToolCall>()).ToList();
            Assert.Equal(2, toolCalls.Count);
            Assert.Equal("write", toolCalls[0].Name);
            Assert.Equal("call_w", toolCalls[0].Id);
            Assert.Equal("read", toolCalls[1].Name);
            Assert.Equal("call_r", toolCalls[1].Id);
            var finalAssistant = Assert.Single(assistantMessages, a => TextOf(a) == "收到");
            Assert.Empty(finalAssistant.Content.OfType<ToolCall>());

            var toolResults = messages.OfType<ToolResultMessage>().ToList();
            Assert.Equal(2, toolResults.Count);
            var writeResult = toolResults[0];
            Assert.Equal("call_w", writeResult.ToolCallId);
            Assert.Equal("write", writeResult.ToolName);
            Assert.False(writeResult.IsError);
            Assert.Equal(
                "Wrote 8 bytes to /work/note.md (file: 1 KB / 64 KB, session: 1 KB / 8 MB, files: 1 / 500)",
                TextOf(writeResult));
            var readResult = toolResults[1];
            Assert.Equal("call_r", readResult.ToolCallId);
            Assert.Equal("read", readResult.ToolName);
            Assert.False(readResult.IsError);
            Assert.Equal("hello p6", TextOf(readResult));

            // 传输：write 轮、read 轮、终答轮各一次请求
            Assert.Equal(3, transport.Requests.Count);

            // 目录：内置五工具都在且 Source == Builtin
            var catalog = await session.GetToolCatalogAsync(Ct);
            foreach (var name in new[] { "read", "ls", "grep", "find", "write" })
            {
                var info = Assert.Single(catalog, t => t.Name == name);
                Assert.Equal(ToolSource.Builtin, info.Source);
            }
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    // ═════════════════════════════ 夹具 ═════════════════════════════

    private static string TextOf(Message message) => message switch
    {
        UserMessage user => TextOf(user.Content),
        AssistantMessage assistant => TextOf(assistant.Content),
        ToolResultMessage toolResult => TextOf(toolResult.Content),
        _ => string.Empty,
    };

    private static string TextOf(MessageContent content)
        => string.Concat(content.ToBlocks().OfType<TextContent>().Select(block => block.Text));

    private static string TextOf(IReadOnlyList<ContentBlock> blocks)
        => string.Concat(blocks.OfType<TextContent>().Select(block => block.Text));

    private static long ElapsedMs(long startedTicks)
        => (Stopwatch.GetTimestamp() - startedTicks) * 1000 / Stopwatch.Frequency;

    // T51 需要「构造宿主 → 订阅 → Pump」全在同一线程上（QueueMainThread 捕获该线程为主线程），
    // 因此用同步等待把整条链压在一个线程里；库内全部 ConfigureAwait(false)，测试无线程上下文死锁面。
    private static T Wait<T>(Task<T> task) => task.GetAwaiter().GetResult();

    private static void Wait(Task task) => task.GetAwaiter().GetResult();

    /// <summary>测试用主线程工具：记录执行线程 id 与此刻 <c>ctx.Status.Phase</c>。</summary>
    private sealed class ProbeTool : ITool, IMainThreadTool
    {
        private int _callCount;
        private int _executedThreadId = -1;
        private int _phase = (int)AgentPhase.Idle;

        public string Name => "probe";

        public string Description => "主线程探针工具";

        public JsonObject Parameters => new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject(),
        };

        public SideEffectKind SideEffect => SideEffectKind.None;

        public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

        public JsonNode? PrepareArguments(JsonObject raw) => null;

        public int CallCount => Volatile.Read(ref _callCount);

        public int ExecutedThreadId => Volatile.Read(ref _executedThreadId);

        public AgentPhase PhaseAtExecution => (AgentPhase)Volatile.Read(ref _phase);

        public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
        {
            Volatile.Write(ref _executedThreadId, Environment.CurrentManagedThreadId);
            Volatile.Write(ref _phase, (int)ctx.Status.Phase);
            Interlocked.Increment(ref _callCount);
            return Task.FromResult(new AgentToolResult
            {
                Content = new ContentBlock[] { new TextContent { Text = "probe-ok" } },
            });
        }
    }
}
