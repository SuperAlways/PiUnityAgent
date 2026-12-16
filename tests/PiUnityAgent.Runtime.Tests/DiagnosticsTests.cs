using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>T56–T58 + T50 诊断段 + T60（P5.8 Task 12）：诊断包、脱敏三条、会话统计、<c>SessionClosing</c>（spec §4.8.3 / §4.9 / §9.1）。</summary>
public sealed class DiagnosticsTests
{
    private const string Key = "k";

    private static AgentSessionOptions Options(
        string key = Key,
        ITool[]? tools = null,
        ISessionStore? store = null,
        IResourceSource? resources = null)
        => new(key, "sys", tools ?? Array.Empty<ITool>())
        {
            Model = new ModelOptions { Default = new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId) },
            Store = store,
            Resources = resources,
        };

    private static async Task<AgentSession> NewSessionAsync(
        FauxProvider? faux = null,
        MemoryFileStore? files = null,
        ITool[]? tools = null,
        ISessionStore? store = null,
        IResourceSource? resources = null)
    {
        var runtime = TestModelRuntime.ForFaux(faux ?? new FauxProvider());
        var host = new TestHost(files ?? new MemoryFileStore());
        return (AgentSession)await AgentSessionFactory.BuildAsync(
            Key, Options(tools: tools, store: store, resources: resources), "w1", host, trace: null, CancellationToken.None, runtime);
    }

    private static async Task DisposeAsync(AgentSession session)
        => await ((IAsyncDisposable)session).DisposeAsync();

    // ═══════════════════════════════════════════════════════════════════
    // T56：BuildDiagnosticsAsync（8 字段 / 环境 / 配置摘要脱敏 / 诊断拼接 / 计数 / 快照 / 空 LogTail）
    // ═══════════════════════════════════════════════════════════════════

    [Fact]
    public async Task T56_build_diagnostics_has_eight_fields()
    {
        using var res = new TestResources();
        var files = new MemoryFileStore();
        var faux = new FauxProvider();
        faux.SetResponses(new[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("echo", new JsonObject { ["x"] = 1 }, "call-1"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });
        var host = new TestHost(files);
        var runtime = TestModelRuntime.ForFaux(faux, host);
        await using var sessionHost = new SessionHost(host, new PiSettings(), "w1", null, runtime);
        var session = (AgentSession)await sessionHost.GetOrCreateSessionAsync(
            Key,
            Options(tools: new ITool[] { new EchoTool("echo") }, resources: res.Source("other")),
            CancellationToken.None);
        try
        {
            // 凭据存在但绝不能进 ConfigSummary。
            await session.Credentials.SetApiKeyAsync(Faux.DefaultProvider, "sk-live-super-secret-123", CancellationToken.None);

            var run = await session.RunAsync(new UserTrigger("hi"), CancellationToken.None);
            Assert.Equal(RunStatus.Completed, run.Status);

            // 未决写 + 未裁决隔离各一条（计数断言用）。
            await session.Facts.AppendAsync(new CustomEntry
            {
                CustomType = Quarantine.ToolPendingType,
                Data = new JsonObject
                {
                    ["toolCallId"] = "p1",
                    ["inputId"] = "p1",
                    ["tool"] = "echo",
                    ["args"] = null,
                },
            }, CancellationToken.None);
            await session.Facts.AppendAsync(new CustomEntry
            {
                CustomType = Quarantine.ToolQuarantineType,
                Data = new JsonObject
                {
                    ["inputId"] = "q1",
                    ["toolCallId"] = "q1",
                    ["tool"] = "echo",
                    ["args"] = null,
                    ["reason"] = "test",
                    ["quarantinedAtUtcTicks"] = 1L,
                },
            }, CancellationToken.None);

            Assert.NotNull(await new CrashLog(files).RecordAsync(CrashKind.UncaughtException, "boom-diag", "stack", Key, CancellationToken.None));
            session.Facts.ReportDiagnostic("d1");

            // 7 条上下文快照：诊断包里只取最近 5 条、旧→新（T50）。
            for (var i = 1; i <= 7; i++)
            {
                await session.Facts.AppendAsync(new CustomEntry
                {
                    CustomType = ContextSnapshotRecorder.CustomType,
                    Data = new JsonObject
                    {
                        ["contextHash"] = "ch" + i,
                        ["messageCount"] = i,
                        ["toolsHash"] = "th" + i,
                        ["modelName"] = "m" + i,
                        ["paramsHash"] = "ph" + i,
                    },
                }, CancellationToken.None);
            }

            var catalogDiags = (await session.GetResourceCatalogAsync(CancellationToken.None)).Diagnostics;
            var factsDiags = session.Facts.Diagnostics;
            Assert.NotEmpty(catalogDiags);   // "other" 未知前缀 → catalog 一条 Info 诊断
            Assert.Contains(factsDiags, x => x.Message == "d1");

            var d = await session.BuildDiagnosticsAsync(CancellationToken.None);

            // Environment：framework / os / runtime 三段齐全。
            Assert.False(string.IsNullOrEmpty(d.Environment));
            Assert.Contains("framework=PiUnityAgent.Runtime ", d.Environment);
            Assert.Contains("; os=", d.Environment);
            Assert.Contains("; runtime=", d.Environment);

            // ConfigSummary：格式字段齐全、sessionFile 真值、绝无凭据 / key 字面量。
            Assert.Contains("model=", d.ConfigSummary);
            Assert.Contains("sessionKey=" + Key + ";", d.ConfigSummary);
            Assert.Contains("sessionFile=", d.ConfigSummary);
            Assert.NotNull(session.SessionFile);
            Assert.Contains("sessionFile=" + session.SessionFile + ";", d.ConfigSummary);
            Assert.Contains("thinking=", d.ConfigSummary);
            Assert.Contains("autoCompaction=", d.ConfigSummary);
            Assert.Contains("autoRetry=", d.ConfigSummary);
            Assert.DoesNotContain("sk-live-super-secret-123", d.ConfigSummary);
            Assert.DoesNotContain("apiKey", d.ConfigSummary);
            Assert.DoesNotContain("api_key", d.ConfigSummary);

            // Crashes：含刚写记录。
            Assert.Contains(d.Crashes, c => c.Message == "boom-diag" && c.SessionKey == Key);

            // ResourceDiagnostics = catalog 诊断 + facts 诊断（拼接顺序同 spec）。
            Assert.Equal(catalogDiags.Count + factsDiags.Count, d.ResourceDiagnostics.Count);
            Assert.Equal(
                catalogDiags.Select(x => x.SourcePath + "|" + x.Message).ToArray(),
                d.ResourceDiagnostics.Take(catalogDiags.Count).Select(x => x.SourcePath + "|" + x.Message).ToArray());
            Assert.Equal(
                factsDiags.Select(x => x.SourcePath + "|" + x.Message).ToArray(),
                d.ResourceDiagnostics.Skip(catalogDiags.Count).Select(x => x.SourcePath + "|" + x.Message).ToArray());
            Assert.Contains(d.ResourceDiagnostics, x => x.Message == "d1");

            // 两个计数与 Quarantine.Count(facts) 一致。
            var counts = Quarantine.Count(session.Facts);
            Assert.Equal(counts.PendingWrites, d.PendingWriteCount);
            Assert.Equal(counts.UnresolvedQuarantine, d.UnresolvedQuarantineCount);
            Assert.Equal(1, d.PendingWriteCount);
            Assert.Equal(1, d.UnresolvedQuarantineCount);

            // RecentContextSnapshots：≤5、旧→新、只有五字段（取最近 5 条 m3..m7）。
            Assert.Equal(5, d.RecentContextSnapshots.Count);
            Assert.Equal(new[] { "m3", "m4", "m5", "m6", "m7" }, d.RecentContextSnapshots.Select(x => x.ModelName).ToArray());
            Assert.Equal(new[] { 3, 4, 5, 6, 7 }, d.RecentContextSnapshots.Select(x => x.MessageCount).ToArray());

            // LogTail 本期恒空数组。
            Assert.NotNull(d.LogTail);
            Assert.Empty(d.LogTail);
        }
        finally
        {
            await DisposeAsync(session);
        }
    }

    // ═══════════════════════════════════════════════════════════════════
    // T57：脱敏三条（IsSensitiveKey / RedactUrl / RedactJsonValue）
    // ═══════════════════════════════════════════════════════════════════

    [Fact]
    public void T57_redaction_helpers()
    {
        // IsSensitiveKey：敏感键真、普通键假（camelCase 先拆 snake，再按边界匹配）。
        Assert.True(DiagnosticsBuilder.IsSensitiveKey("api_key"));
        Assert.True(DiagnosticsBuilder.IsSensitiveKey("apiKey"));
        Assert.True(DiagnosticsBuilder.IsSensitiveKey("x-api-key"));
        Assert.True(DiagnosticsBuilder.IsSensitiveKey("authorization"));
        Assert.True(DiagnosticsBuilder.IsSensitiveKey("token"));
        Assert.True(DiagnosticsBuilder.IsSensitiveKey("password"));
        Assert.True(DiagnosticsBuilder.IsSensitiveKey("credential"));
        Assert.True(DiagnosticsBuilder.IsSensitiveKey("cookie"));
        Assert.False(DiagnosticsBuilder.IsSensitiveKey("model"));
        Assert.False(DiagnosticsBuilder.IsSensitiveKey("maxTokens"));
        Assert.False(DiagnosticsBuilder.IsSensitiveKey("temperature"));
        Assert.False(DiagnosticsBuilder.IsSensitiveKey("baseUrl"));

        // RedactUrl：去 user:pass、敏感 query 换 <redacted>、保留非敏感参数。
        var credited = DiagnosticsBuilder.RedactUrl("https://u:p@example.com/a?api_key=secret&x=1");
        Assert.DoesNotContain("u:p@", credited);
        Assert.DoesNotContain("secret", credited);
        Assert.Contains("example.com/a", credited);
        Assert.Contains("api_key=<redacted>", credited);
        Assert.Contains("x=1", credited);

        var tokenUrl = DiagnosticsBuilder.RedactUrl("https://example.com/a?token=abc");
        Assert.DoesNotContain("abc", tokenUrl);
        Assert.Contains("token=<redacted>", tokenUrl);

        // 非 URL / 不敏感 URL 原样返回。
        Assert.Equal("not a url", DiagnosticsBuilder.RedactUrl("not a url"));
        Assert.Equal("plain-value", DiagnosticsBuilder.RedactUrl("plain-value"));
        Assert.Equal("https://example.com/a?x=1", DiagnosticsBuilder.RedactUrl("https://example.com/a?x=1"));

        // 嵌套 scheme：query 值里还有一层 URL（percent-encoded），递归去 user:pass 与敏感 query。
        var nested = DiagnosticsBuilder.RedactUrl(
            "https://example.com/go?target=" + Uri.EscapeDataString("https://u:p@h/x?token=abc&a=1"));
        Assert.DoesNotContain("abc", nested);
        Assert.DoesNotContain("u:p@", nested);
        Assert.DoesNotContain("u%3Ap", nested, StringComparison.OrdinalIgnoreCase);
        var decodedNested = Uri.UnescapeDataString(nested);
        Assert.Contains("https://h/x", decodedNested);
        Assert.Contains("a=1", decodedNested);

        // RedactJsonValue：递归克隆，敏感键 → "<redacted>"，字符串值过 RedactUrl，普通值原样。
        var node = JsonNode.Parse(
            "{\"apiKey\":\"s\",\"nested\":{\"token\":\"t\",\"url\":\"https://u:p@h/?key=1\",\"list\":[\"https://u:p@x/\",\"plain\"],\"n\":5}}");
        var redacted = DiagnosticsBuilder.RedactJsonValue(node);
        var obj = Assert.IsType<JsonObject>(redacted);
        Assert.Equal("<redacted>", obj["apiKey"]!.GetValue<string>());
        var nestedObj = Assert.IsType<JsonObject>(obj["nested"]);
        Assert.Equal("<redacted>", nestedObj["token"]!.GetValue<string>());
        var url = nestedObj["url"]!.GetValue<string>();
        Assert.DoesNotContain("u:p@", url);
        Assert.Contains("h/", url);
        var list = Assert.IsType<JsonArray>(nestedObj["list"]);
        Assert.DoesNotContain("u:p@", list[0]!.GetValue<string>());
        Assert.Equal("plain", list[1]!.GetValue<string>());
        Assert.Equal(5, nestedObj["n"]!.GetValue<int>());
        Assert.Null(DiagnosticsBuilder.RedactJsonValue(null));
    }

    // ═══════════════════════════════════════════════════════════════════
    // T58：GetSessionStatsAsync（只算当前分支 / usage + UsageEntry / LastActiveAt / 空 / ODE / OCE）
    // ═══════════════════════════════════════════════════════════════════

    [Fact]
    public async Task T58_session_stats_current_branch_only()
    {
        var session = await NewSessionAsync();
        try
        {
            var facts = session.Facts;
            var ct = CancellationToken.None;

            var usage = new Usage
            {
                Input = 10,
                Output = 5,
                CacheRead = 2,
                CacheWrite = 1,
                TotalTokens = 18,
                Cost = new UsageCost { Total = 0.03 },
            };
            var assistant = Faux.AssistantMessage(
                new ContentBlock[]
                {
                    Faux.ToolCall("t1", new JsonObject(), "call-1"),
                    Faux.ToolCall("t2", new JsonObject(), "call-2"),
                },
                StopReason.ToolUse) with { Usage = usage };

            var u1 = (MessageEntry)await facts.AppendAsync(new MessageEntry
            {
                Message = new UserMessage { Content = MessageContent.From("u1"), Timestamp = 1 },
            }, ct);
            var a1 = (MessageEntry)await facts.AppendAsync(new MessageEntry { Message = assistant }, ct);
            await facts.AppendAsync(new MessageEntry
            {
                Message = new ToolResultMessage
                {
                    ToolCallId = "call-1",
                    ToolName = "t1",
                    Content = new ContentBlock[] { new TextContent { Text = "r1" } },
                    IsError = false,
                    Timestamp = 1,
                },
            }, ct);
            await facts.AppendAsync(new MessageEntry
            {
                Message = new ToolResultMessage
                {
                    ToolCallId = "call-2",
                    ToolName = "t2",
                    Content = new ContentBlock[] { new TextContent { Text = "r2" } },
                    IsError = false,
                    Timestamp = 1,
                },
            }, ct);
            await facts.AppendAsync(new MessageEntry
            {
                Message = new UserMessage { Content = MessageContent.From("u2"), Timestamp = 1 },
            }, ct);
            var usageEntry = await facts.AppendAsync(new UsageEntry
            {
                Kind = "cache_warm",
                Provider = Faux.DefaultProvider,
                Model = Faux.DefaultModelId,
                Usage = new Usage
                {
                    Input = 1,
                    Output = 0,
                    CacheRead = 3,
                    CacheWrite = 0,
                    TotalTokens = 4,
                    Cost = new UsageCost { Total = 0.001 },
                },
            }, ct);
            var mainLeafId = usageEntry.Id;
            var mainMax = facts.Index.Path.Max(e => e.TimestampUtcTicks);

            // 放弃分支：从 u1 分叉出去，带 1 user + 一条大头 usage 的 assistant；随后把 leaf 移回主分支。
            await Task.Delay(30);
            facts.Index.SetLeaf(u1.Id);
            await facts.AppendAsync(new MessageEntry
            {
                Message = new UserMessage { Content = MessageContent.From("abandoned"), Timestamp = 1 },
            }, ct);
            var abandonedAssistant = Faux.AssistantMessage("abandoned answer") with
            {
                Usage = new Usage
                {
                    Input = 1000,
                    Output = 500,
                    CacheRead = 100,
                    CacheWrite = 50,
                    TotalTokens = 1650,
                    Cost = new UsageCost { Total = 5.5 },
                },
            };
            var abandoned = (MessageEntry)await facts.AppendAsync(new MessageEntry { Message = abandonedAssistant }, ct);
            Assert.True(abandoned.TimestampUtcTicks > mainMax);
            facts.Index.SetLeaf(mainLeafId);

            // 当前分支 = u1 → a1 → 两个 toolResult → u2 → UsageEntry；放弃分支不在 Path 上。
            Assert.Equal(6, facts.Index.Path.Count);
            Assert.Contains(facts.Index.Path, e => e.Id == a1.Id);
            Assert.DoesNotContain(facts.Index.Path, e => e.Id == abandoned.Id);

            var stats = await session.GetSessionStatsAsync(ct);
            Assert.Equal(facts.SessionId, stats.SessionId);
            Assert.Equal(2, stats.UserMessages);
            Assert.Equal(1, stats.AssistantMessages);
            Assert.Equal(2, stats.ToolCalls);
            Assert.Equal(2, stats.ToolResults);
            Assert.Equal(5, stats.TotalMessages);
            Assert.Equal(new TokenUsage(11, 5, 5, 1, 22), stats.Tokens);
            Assert.Equal(22, stats.Tokens.Total);
            Assert.InRange(stats.Cost, 0.0309m, 0.0311m);
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(mainMax), stats.LastActiveAt);
            Assert.NotEqual(DateTimeOffset.FromUnixTimeMilliseconds(abandoned.TimestampUtcTicks), stats.LastActiveAt);

            // 预取消 ct → OCE。
            using (var cts = new CancellationTokenSource())
            {
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.GetSessionStatsAsync(cts.Token));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.BuildDiagnosticsAsync(cts.Token));
            }
        }
        finally
        {
            await DisposeAsync(session);
        }

        // 空会话：全 0、LastActiveAt == null。
        var empty = await NewSessionAsync();
        try
        {
            var zero = await empty.GetSessionStatsAsync(CancellationToken.None);
            Assert.Equal(empty.Facts.SessionId, zero.SessionId);
            Assert.Equal(0, zero.UserMessages);
            Assert.Equal(0, zero.AssistantMessages);
            Assert.Equal(0, zero.ToolCalls);
            Assert.Equal(0, zero.ToolResults);
            Assert.Equal(0, zero.TotalMessages);
            Assert.Equal(new TokenUsage(0, 0, 0, 0, 0), zero.Tokens);
            Assert.Equal(0m, zero.Cost);
            Assert.Null(zero.LastActiveAt);
        }
        finally
        {
            await DisposeAsync(empty);
        }

        // disposed → ODE（GetSessionStatsAsync / BuildDiagnosticsAsync）。
        var disposed = await NewSessionAsync();
        await DisposeAsync(disposed);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => disposed.GetSessionStatsAsync(CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => disposed.BuildDiagnosticsAsync(CancellationToken.None));
    }

    // ═══════════════════════════════════════════════════════════════════
    // T60：SessionClosing —— 默认 ModRequested、一次、首个原因优先、容器路径原因
    // ═══════════════════════════════════════════════════════════════════

    [Fact]
    public async Task T60_begin_closing_default_is_mod_requested_and_emits_once()
    {
        var session = await NewSessionAsync();
        try
        {
            var seen = new List<AgentSessionEvent>();
            using var sub = session.Subscribe(seen.Add, new[] { AgentSessionEventKind.SessionClosing });
            while (session.Dispatcher.Drain(64) > 0) { }

            session.BeginClosing();   // 无参 = ModRequested
            while (session.Dispatcher.Drain(64) > 0) { }

            var payload = Assert.IsType<SessionClosingPayload>(Assert.Single(seen).Payload);
            Assert.Equal(SessionCloseReason.ModRequested, payload.Reason);

            // 第二次（换原因）不重复发、不覆盖首次原因。
            session.BeginClosing(SessionCloseReason.WorldChanged);
            Assert.Equal(0, session.Dispatcher.Drain(64));
            Assert.Single(seen);
            Assert.Equal(SessionCloseReason.ModRequested, Assert.IsType<SessionClosingPayload>(seen[0].Payload).Reason);
        }
        finally
        {
            await DisposeAsync(session);
        }

        // 首个原因优先。
        var second = await NewSessionAsync();
        try
        {
            var seen = new List<AgentSessionEvent>();
            using var sub = second.Subscribe(seen.Add, new[] { AgentSessionEventKind.SessionClosing });
            while (second.Dispatcher.Drain(64) > 0) { }

            second.BeginClosing(SessionCloseReason.Shutdown);
            second.BeginClosing(SessionCloseReason.ModRequested);
            while (second.Dispatcher.Drain(64) > 0) { }

            Assert.Equal(SessionCloseReason.Shutdown, Assert.IsType<SessionClosingPayload>(Assert.Single(seen).Payload).Reason);
        }
        finally
        {
            await DisposeAsync(second);
        }
    }

    /// <summary>
    /// <c>DisposeAsync</c> 第 ① 步发 <c>SessionClosing{ModRequested}</c>，第 ④ 步才作废订阅。
    /// 外面没有"第 ① 步与第 ④ 步之间"的观察窗口（<see cref="EventDispatcher.Drain"/> 在作废后恒 0），
    /// 所以用 <see cref="FlushCallbackStore"/> 在第 ③ 步 <c>store.FlushAsync</c> 里排空分发器——那正是
    /// <see cref="EventDispatcher.Dispose"/> 之前的最后一刻，事件必须还在队列里且订阅仍然活着。
    /// </summary>
    [Fact]
    public async Task T60_dispose_async_emits_mod_requested_before_subscriptions_are_disposed()
    {
        var seen = new List<AgentSessionEvent>();
        EventDispatcher? dispatcher = null;
        var files = new MemoryFileStore();
        var store = new FlushCallbackStore(new JsonlSessionStore(files, "World_w1/sessions/k.jsonl"), () =>
        {
            var d = dispatcher;
            if (d is not null)
            {
                while (d.Drain(64) > 0) { }
            }
        });
        var runtime = TestModelRuntime.ForFaux(new FauxProvider());
        var host = new TestHost(files);
        var session = (AgentSession)await AgentSessionFactory.BuildAsync(
            Key, Options(store: store), "w1", host, trace: null, CancellationToken.None, runtime);
        dispatcher = session.Dispatcher;

        // 写出 header：DisposeAsync 第 ③ 步才会真的走到 store.FlushAsync（回调在那里排空）。
        await session.Facts.AppendAsync(new MessageEntry
        {
            Message = new UserMessage { Content = MessageContent.From("hi"), Timestamp = 1 },
        }, CancellationToken.None);
        _ = session.Subscribe(seen.Add, new[] { AgentSessionEventKind.SessionClosing });

        await session.DisposeAsync();

        var payload = Assert.IsType<SessionClosingPayload>(Assert.Single(seen).Payload);
        Assert.Equal(SessionCloseReason.ModRequested, payload.Reason);

        // 第 ④ 步已作废分发器：之后 Subscribe 抛 ODE、Drain 恒 0。
        Assert.Throws<ObjectDisposedException>(() => session.Subscribe(_ => { }, null));
        Assert.Equal(0, session.Dispatcher.Drain(64));

        // 再调 BeginClosing（换原因）幂等、不重复发。
        session.BeginClosing(SessionCloseReason.Shutdown);
        session.BeginClosing(SessionCloseReason.ModRequested);
        Assert.Single(seen);
        Assert.Equal(0, session.Dispatcher.Count);
    }

    [Fact]
    public async Task T60_session_host_paths_emit_expected_close_reasons()
    {
        // 每个场景一份新 host / 新 files / 新 key：都在第 ③ 步 flush 回调里排空分发器观察 SessionClosing。
        static async Task<(SessionHost Host, AgentSession Session, List<AgentSessionEvent> Seen)> OpenAsync(MemoryFileStore files, string key)
        {
            var seen = new List<AgentSessionEvent>();
            EventDispatcher? dispatcher = null;
            var store = new FlushCallbackStore(
                new JsonlSessionStore(files, "World_w1/sessions/" + key + ".jsonl"),
                () =>
                {
                    var d = dispatcher;
                    if (d is not null)
                    {
                        while (d.Drain(64) > 0) { }
                    }
                });

            var host = new TestHost(files);
            var sessionHost = new SessionHost(host, new PiSettings(), "w1", null, TestModelRuntime.ForFaux(new FauxProvider(), host));
            var session = (AgentSession)await sessionHost.GetOrCreateSessionAsync(key, Options(key: key, store: store), CancellationToken.None);
            dispatcher = session.Dispatcher;

            await session.Facts.AppendAsync(new MessageEntry
            {
                Message = new UserMessage { Content = MessageContent.From("hi"), Timestamp = 1 },
            }, CancellationToken.None);
            _ = session.Subscribe(seen.Add, new[] { AgentSessionEventKind.SessionClosing });
            return (sessionHost, session, seen);
        }

        // SetWorldAsync → WorldChanged；DisposeAsync 第 ① 步的 ModRequested 不重复发、不覆盖容器原因。
        {
            var (host, _, seen) = await OpenAsync(new MemoryFileStore(), "world");
            await host.SetWorldAsync("w2", CancellationToken.None);
            var payload = Assert.IsType<SessionClosingPayload>(Assert.Single(seen).Payload);
            Assert.Equal(SessionCloseReason.WorldChanged, payload.Reason);
            await host.DisposeAsync();
        }

        // CloseAllAsync → Shutdown。
        {
            var (host, _, seen) = await OpenAsync(new MemoryFileStore(), "closeall");
            await host.CloseAllAsync(CancellationToken.None);
            Assert.Equal(SessionCloseReason.Shutdown, Assert.IsType<SessionClosingPayload>(Assert.Single(seen).Payload).Reason);
            await host.DisposeAsync();
        }

        // host DisposeAsync → Shutdown。
        {
            var (host, _, seen) = await OpenAsync(new MemoryFileStore(), "hostdispose");
            await host.DisposeAsync();
            Assert.Equal(SessionCloseReason.Shutdown, Assert.IsType<SessionClosingPayload>(Assert.Single(seen).Payload).Reason);
        }

        // DeleteAsync → ModRequested（走 DisposeAsync 内部默认，不单独给原因）。
        {
            var (host, _, seen) = await OpenAsync(new MemoryFileStore(), "delete");
            Assert.True(await host.DeleteAsync("delete", CancellationToken.None));
            Assert.Equal(SessionCloseReason.ModRequested, Assert.IsType<SessionClosingPayload>(Assert.Single(seen).Payload).Reason);
            await host.DisposeAsync();
        }
    }

    /// <summary>Finding 4 回归：空闲会话的 <c>DisposeAsync</c> 全程同步完成——订阅者必须在
    /// <c>DisposeAsync</c> 返回前收到 <c>SessionClosing{ModRequested}</c>（不能等宿主下一次 Drain，
    /// 第 ④ 步的 <c>Dispose</c> 会把它作废掉）。</summary>
    [Fact]
    public async Task DisposeAsync_synchronously_delivers_SessionClosing_to_subscribers_on_an_idle_session()
    {
        var session = await NewSessionAsync();   // 无 store / 无在飞 run：DisposeAsync 同步完成

        var seen = new List<AgentSessionEvent>();
        var callerThread = Thread.CurrentThread.ManagedThreadId;
        var callbackThread = -1;
        using var sub = session.Subscribe(events =>
        {
            callbackThread = Thread.CurrentThread.ManagedThreadId;
            seen.Add(events);
        }, new[] { AgentSessionEventKind.SessionClosing });

        var disposing = ((IAsyncDisposable)session).DisposeAsync();
        Assert.True(disposing.IsCompletedSuccessfully);   // 空闲会话：同步完成（正是旧实现漏送的场景）
        await disposing;

        var payload = Assert.IsType<SessionClosingPayload>(Assert.Single(seen).Payload);
        Assert.Equal(SessionCloseReason.ModRequested, payload.Reason);
        Assert.Equal(callerThread, callbackThread);       // 在调用方线程的 DrainAll 上送达

        // Dispose 仍是终态：之后 Subscribe 抛 ODE、Drain 恒 0。
        Assert.Throws<ObjectDisposedException>(() => session.Subscribe(_ => { }, null));
        Assert.Equal(0, session.Dispatcher.Drain(64));
    }

    /// <summary>Finding 4 回归：容器关闭路径（<c>SetWorldAsync</c> / <c>CloseAllAsync</c> / <c>DisposeAsync</c> / <c>DeleteAsync</c>）
    /// 不依赖宿主手动 Drain 也能把带正确原因的 <c>SessionClosing</c> 送到活着的订阅者。</summary>
    [Fact]
    public async Task SessionHost_close_paths_deliver_SessionClosing_without_manual_drain()
    {
        static async Task<(SessionHost Host, AgentSession Session, List<AgentSessionEvent> Seen)> OpenAsync(MemoryFileStore files, string key)
        {
            var host = new TestHost(files);
            var sessionHost = new SessionHost(host, new PiSettings(), "w1", null, TestModelRuntime.ForFaux(new FauxProvider(), host));
            var store = new JsonlSessionStore(files, "World_w1/sessions/" + key + ".jsonl");
            var session = (AgentSession)await sessionHost.GetOrCreateSessionAsync(key, Options(key: key, store: store), CancellationToken.None);
            var seen = new List<AgentSessionEvent>();
            _ = session.Subscribe(seen.Add, new[] { AgentSessionEventKind.SessionClosing });
            return (sessionHost, session, seen);
        }

        // SetWorldAsync → WorldChanged（旧会话关闭时同步送达，无需宿主 Drain）。
        {
            var (host, session, seen) = await OpenAsync(new MemoryFileStore(), "world");
            await host.SetWorldAsync("w2", CancellationToken.None);
            Assert.Equal(SessionCloseReason.WorldChanged, Assert.IsType<SessionClosingPayload>(Assert.Single(seen).Payload).Reason);
            Assert.Equal(0, session.Dispatcher.Drain(64));
            await host.DisposeAsync();
        }

        // CloseAllAsync → Shutdown。
        {
            var (host, session, seen) = await OpenAsync(new MemoryFileStore(), "closeall");
            await host.CloseAllAsync(CancellationToken.None);
            Assert.Equal(SessionCloseReason.Shutdown, Assert.IsType<SessionClosingPayload>(Assert.Single(seen).Payload).Reason);
            Assert.Equal(0, session.Dispatcher.Drain(64));
            await host.DisposeAsync();
        }

        // host DisposeAsync → Shutdown。
        {
            var (host, _, seen) = await OpenAsync(new MemoryFileStore(), "hostdispose");
            await host.DisposeAsync();
            Assert.Equal(SessionCloseReason.Shutdown, Assert.IsType<SessionClosingPayload>(Assert.Single(seen).Payload).Reason);
        }

        // DeleteAsync → ModRequested（走 DisposeAsync 内部默认）。
        {
            var (host, _, seen) = await OpenAsync(new MemoryFileStore(), "delete");
            Assert.True(await host.DeleteAsync("delete", CancellationToken.None));
            Assert.Equal(SessionCloseReason.ModRequested, Assert.IsType<SessionClosingPayload>(Assert.Single(seen).Payload).Reason);
            await host.DisposeAsync();
        }
    }
}

/// <summary>诊断测试用最小工具：执行成功返回 <c>"ok"</c>。</summary>
file sealed class EchoTool : ITool
{
    internal EchoTool(string name) => Name = name;

    public string Name { get; }
    public string Description => string.Empty;
    public JsonObject Parameters { get; } = new JsonObject { ["type"] = "object" };
    public SideEffectKind SideEffect => SideEffectKind.Idempotent;
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

    public JsonNode? PrepareArguments(JsonObject raw) => null;

    public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
        => Task.FromResult(new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "ok" } } });
}

/// <summary>包一层真实 store：在 <see cref="FlushAsync"/> 里回调（用于在 <c>DisposeAsync</c> 第 ③ 步排空事件分发器）。</summary>
file sealed class FlushCallbackStore : ISessionStore
{
    private readonly ISessionStore _inner;
    private readonly Action _onFlush;

    internal FlushCallbackStore(ISessionStore inner, Action onFlush)
    {
        _inner = inner;
        _onFlush = onFlush;
    }

    public string? Location => _inner.Location;
    public bool Exists => _inner.Exists;

    public Task AppendAsync(FileEntry entry, CancellationToken ct) => _inner.AppendAsync(entry, ct);

    public Task<IReadOnlyList<FileEntry>> ReadAllAsync(CancellationToken ct) => _inner.ReadAllAsync(ct);

    public Task FlushAsync(CancellationToken ct)
    {
        _onFlush();
        return _inner.FlushAsync(ct);
    }

    public Task DeleteAsync(CancellationToken ct) => _inner.DeleteAsync(ct);
}
