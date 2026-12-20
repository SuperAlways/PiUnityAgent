using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Agent;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Hosts.Tests.Testing;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Types;
using PiUnityAgent.Samples.D1_ToolDebugBridge;
using PiUnityAgent.Samples.L1_Encyclopedia;
using PiUnityAgent.Samples.L2_ToolPolicy;
using PiUnityAgent.Samples.L3_UiProjector;
using Xunit;

namespace PiUnityAgent.Hosts.Tests;

/// <summary>
/// T56a / T56b / T56c / T56d / T58b：<c>samples/</c> 的工程约束（netstandard2.1 + C# 9、只引 Runtime、零静态字段、
/// 依赖方向单向）与 L2 / L3 样例在 Net8Host + MockTransport 上的真实行为（拦截 + 审计、消息投影 + 流式 partial 合并）。
/// </summary>
public class SamplesTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    // ═════════════════════════════ 工程形态（T56a / T58b / T56b） ═════════════════════════════

    [Fact]
    public void T56a_Samples_csproj_is_netstandard21_csharp9_and_references_only_runtime()
    {
        var repoRoot = RepoRoot.Find();
        var path = Path.Combine(repoRoot, "samples", "PiUnityAgent.Samples.csproj");
        Assert.True(File.Exists(path), "缺少 " + path);

        var doc = XDocument.Load(path);
        var root = doc.Root ?? throw new InvalidOperationException("Samples.csproj 没有根元素");
        var ns = root.Name.Namespace;
        string? Prop(string name) => root.Elements(ns + "PropertyGroup")
            .Elements(ns + name).FirstOrDefault()?.Value.Trim();

        Assert.Equal("netstandard2.1", Prop("TargetFramework"));
        Assert.Equal("9.0", Prop("LangVersion"));
        Assert.Equal("enable", Prop("Nullable"));
        Assert.Equal("disable", Prop("ImplicitUsings"));
        Assert.Equal("false", Prop("IsPackable"));

        var references = root.Elements(ns + "ItemGroup")
            .Elements(ns + "ProjectReference")
            .Select(e => ((string?)e.Attribute("Include") ?? string.Empty).Replace('\\', '/'))
            .ToList();
        var only = Assert.Single(references);
        Assert.EndsWith("src/PiUnityAgent.Runtime/PiUnityAgent.Runtime.csproj", only, StringComparison.Ordinal);
        Assert.DoesNotContain("Hosts", only, StringComparison.Ordinal);
        Assert.DoesNotContain("PiUnityAgent.Ai", only, StringComparison.Ordinal);
        Assert.DoesNotContain("PiUnityAgent.Core", only, StringComparison.Ordinal);

        // 样例目录（L1–L3 + D1）与 README 都在（T56：样例目录存在）
        foreach (var dir in new[] { "L1_Encyclopedia", "L2_ToolPolicy", "L3_UiProjector", "D1_ToolDebugBridge" })
        {
            var full = Path.Combine(repoRoot, "samples", dir);
            Assert.True(Directory.Exists(full), "缺少样例目录：" + full);
            Assert.NotEmpty(Directory.GetFiles(full, "*.cs"));
        }
        Assert.True(File.Exists(Path.Combine(repoRoot, "samples", "README.md")), "缺少 samples/README.md");
        // L3 目录自包含：位置 record ChatItem 在 netstandard2.1 下要的 IsExternalInit 垫片必须在目录内
        // （作者只复制 samples/L3_UiProjector/ 就够；L1 / L2 不需要）
        Assert.True(
            File.Exists(Path.Combine(repoRoot, "samples", "L3_UiProjector", "IsExternalInit.cs")),
            "samples/L3_UiProjector/IsExternalInit.cs 缺失（L3 目录应自包含垫片）");
        Assert.False(Directory.Exists(Path.Combine(repoRoot, "samples", "Polyfills")), "垫片应随 L3 目录，不应留在 samples/Polyfills/");
    }

    [Fact]
    public void T58b_dependency_directions_are_one_way()
    {
        var repoRoot = RepoRoot.Find();

        // Runtime → ⊆ {Ai, Core}（不引 Hosts / Samples）
        var runtimeRefs = new HashSet<string>(
            ReadProjectReferenceFileNames(Path.Combine(repoRoot, "src", "PiUnityAgent.Runtime", "PiUnityAgent.Runtime.csproj")),
            StringComparer.Ordinal);
        var runtimeAllowed = new HashSet<string>(new[] { "PiUnityAgent.Ai.csproj", "PiUnityAgent.Core.csproj" }, StringComparer.Ordinal);
        Assert.NotEmpty(runtimeRefs);
        Assert.True(
            runtimeRefs.IsSubsetOf(runtimeAllowed),
            "Runtime 引用了 `{Ai, Core}` 之外的项目：" + string.Join(", ", runtimeRefs.Where(r => !runtimeAllowed.Contains(r))));
        Assert.DoesNotContain(runtimeRefs, r => r.Contains("Hosts", StringComparison.Ordinal) || r.Contains("Samples", StringComparison.Ordinal));

        // Hosts → ⊆ {Ai, Runtime, UnityLlmTransport.Abstractions}（不引 Hosts.Net8 / Hosts.Unity / Samples）
        var hostsRefs = new HashSet<string>(
            ReadProjectReferenceFileNames(Path.Combine(repoRoot, "src", "PiUnityAgent.Hosts", "PiUnityAgent.Hosts.csproj")),
            StringComparer.Ordinal);
        var hostsAllowed = new HashSet<string>(
            new[] { "PiUnityAgent.Ai.csproj", "PiUnityAgent.Runtime.csproj", "UnityLlmTransport.Abstractions.csproj" },
            StringComparer.Ordinal);
        Assert.NotEmpty(hostsRefs);
        Assert.True(
            hostsRefs.IsSubsetOf(hostsAllowed),
            "Hosts 引用了允许集合之外的项目：" + string.Join(", ", hostsRefs.Where(r => !hostsAllowed.Contains(r))));
        Assert.Contains("PiUnityAgent.Runtime.csproj", hostsRefs);
        Assert.DoesNotContain(hostsRefs, r => r.Contains("Hosts", StringComparison.Ordinal) || r.Contains("Samples", StringComparison.Ordinal));

        // Samples → 只引 Runtime（恰一条，equals）
        var samplesRefs = ReadProjectReferenceFileNames(
            Path.Combine(repoRoot, "samples", "PiUnityAgent.Samples.csproj"));
        Assert.Equal(new[] { "PiUnityAgent.Runtime.csproj" }, samplesRefs);
        Assert.DoesNotContain(samplesRefs, r => r.Contains("Hosts", StringComparison.Ordinal));
        Assert.DoesNotContain(samplesRefs, r => r.Contains("Ai", StringComparison.Ordinal));
    }

    [Fact]
    public void T56b_Samples_have_no_static_fields()
    {
        var assembly = typeof(EncyclopediaTool).Assembly;
        var sampleTypes = assembly.GetTypes()
            .Where(t => t.Namespace is not null
                && t.Namespace.StartsWith("PiUnityAgent.Samples", StringComparison.Ordinal))
            .Where(t => !t.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
            .ToList();

        // 样例类型都在（L1–L3 + D1），且扫描不是空集
        Assert.Contains(typeof(EncyclopediaTool), sampleTypes);
        Assert.Contains(typeof(ToolPolicyExtension), sampleTypes);
        Assert.Contains(typeof(UiProjector), sampleTypes);
        Assert.Contains(typeof(ChatItem), sampleTypes);
        Assert.Contains(typeof(ToolDebugDispatcher), sampleTypes);
        Assert.Contains(typeof(ToolDebugClient), sampleTypes);

        foreach (var type in sampleTypes)
        {
            var staticFields = type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            Assert.True(
                staticFields.Length == 0,
                "samples 类型不得有静态字段：" + type.FullName + " → " + string.Join(", ", staticFields.Select(f => f.Name)));
        }
    }

    private static List<string> ReadProjectReferenceFileNames(string csprojPath)
    {
        Assert.True(File.Exists(csprojPath), "缺少 " + csprojPath);
        var doc = XDocument.Load(csprojPath);
        var root = doc.Root ?? throw new InvalidOperationException(csprojPath + " 没有根元素");
        var ns = root.Name.Namespace;
        return root.Elements(ns + "ItemGroup")
            .Elements(ns + "ProjectReference")
            .Select(e => ((string?)e.Attribute("Include") ?? string.Empty).Replace('\\', '/'))
            .Select(v =>
            {
                var slash = v.LastIndexOf('/');
                return slash < 0 ? v : v.Substring(slash + 1);
            })
            .ToList();
    }

    // ═════════════════════════════ L1 / L2 行为（T56c） ═════════════════════════════

    [Fact]
    public async Task T56c_L1_encyclopedia_tool_returns_entry_and_errors_when_missing()
    {
        var tool = new EncyclopediaTool(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["药老"] = "药老，本名药尘。",
        });

        Assert.Equal("query_encyclopedia", tool.Name);
        Assert.False(string.IsNullOrWhiteSpace(tool.Description));
        Assert.Equal(SideEffectKind.None, tool.SideEffect);
        Assert.Equal(ToolExecutionMode.Sequential, tool.ExecutionMode);
        Assert.Null(tool.PrepareArguments(new JsonObject { ["name"] = "药老" }));

        // Parameters 每次返回新实例（不被框架/调用方改脏）
        var schema = tool.Parameters;
        var schemaAgain = tool.Parameters;
        Assert.NotSame(schema, schemaAgain);
        Assert.Equal("object", schema["type"]!.GetValue<string>());
        Assert.Equal("string", schema["properties"]!["name"]!["type"]!.GetValue<string>());
        Assert.Equal("name", schema["required"]!.AsArray()[0]!.GetValue<string>());

        var hit = await tool.ExecuteAsync(
            new ToolInvocation("call_1", "input_1", tool.Name, new JsonObject { ["name"] = "药老" }),
            ctx: null!,
            Ct);
        Assert.False(hit.IsError);
        var hitText = Assert.IsType<TextContent>(Assert.Single(hit.Content));
        Assert.Equal("药老，本名药尘。", hitText.Text);

        var miss = await tool.ExecuteAsync(
            new ToolInvocation("call_2", "input_2", tool.Name, new JsonObject { ["name"] = "萧炎" }),
            ctx: null!,
            Ct);
        Assert.True(miss.IsError);
        Assert.Equal("查无此人：萧炎", Assert.IsType<TextContent>(Assert.Single(miss.Content)).Text);

        var missing = await tool.ExecuteAsync(
            new ToolInvocation("call_3", "input_3", tool.Name, new JsonObject()),
            ctx: null!,
            Ct);
        Assert.True(missing.IsError);
        Assert.Equal("缺少参数：name", Assert.IsType<TextContent>(Assert.Single(missing.Content)).Text);

        Assert.Throws<ArgumentNullException>(() => new EncyclopediaTool(null!));
    }

    [Fact]
    public async Task T56c_L2_blocks_tool_and_writes_audit_entry()
    {
        using var temp = E2ETestKit.NewTempRoot();
        var transport = new ScriptedTransport(
            E2ETestKit.ToolCallScript("danger", "{}"),
            E2ETestKit.TextScript("已拦截"));
        var (host, net8) = E2ETestKit.NewHost(temp.Root, transport.Transport);
        var stub = new StubTool("danger");
        try
        {
            var session = await E2ETestKit.NewSessionAsync(
                host,
                "yaolao/chat",
                E2ETestKit.DefaultProviderId,
                E2ETestKit.DefaultModelId,
                tools: new ITool[] { stub },
                extensions: new IExtension[] { new ToolPolicyExtension(new[] { "danger" }) });

            // 选中的内置 OpenAI 兼容 provider 的模型在凭据设好之后可列出（不是虚拟条目）
            var available = await session.ListAvailableModelsAsync(Ct);
            Assert.Contains(available, m => !m.IsVirtual
                && m.Ref.Provider == E2ETestKit.DefaultProviderId
                && m.Ref.ModelId == E2ETestKit.DefaultModelId);

            var result = await session.RunAsync(new UserTrigger("go"), Ct);

            Assert.True(
                result.Status == RunStatus.Completed,
                "run 未 Completed：" + result.Status + "；LastError=" + session.Status.LastError
                    + "；请求数=" + transport.Requests.Count + "；消息=" + string.Join(" | ", session.Messages.Select(m => m.Role + ":" + m.GetType().Name)));
            Assert.Equal("已拦截", result.FinalText);
            Assert.Equal(0, stub.CallCount);
            Assert.Equal(2, transport.Requests.Count);

            // 被拦的 tool_call 得到 IsError 的 toolResult，文案即扩展给的 Reason
            var toolResult = Assert.Single(session.Messages.OfType<ToolResultMessage>());
            Assert.True(toolResult.IsError);
            Assert.Equal("danger", toolResult.ToolName);
            Assert.Contains("工具 danger 被 ToolPolicy 扩展拦截", TextOf(toolResult.Content));

            // 模型确实收到了这条拒因：第二轮请求体里的 tool 消息内容即 Reason
            var secondBody = Assert.IsType<JsonObject>(
                JsonNode.Parse(Encoding.UTF8.GetString(transport.Requests[1].Body.Span)));
            var toolMessage = Assert.Single(
                secondBody["messages"]!.AsArray().OfType<JsonObject>(),
                m => m["role"]?.GetValue<string>() == "tool");
            Assert.Contains("工具 danger 被 ToolPolicy 扩展拦截", toolMessage["content"]!.GetValue<string>());

            // On(ToolEnded) 的回调由帧分发驱动（host.Pump）→ 审计 entry 落成 custom entry
            await E2ETestKit.PumpUntilAsync(
                net8,
                () => session.GetRecentEntries(50, new[] { EntryKind.Custom })
                    .OfType<CustomEntry>()
                    .Any(e => e.CustomType == "sample.tool_policy_audit"),
                what: "sample.tool_policy_audit entry");

            var auditEntries = session.GetRecentEntries(50, new[] { EntryKind.Custom })
                .OfType<CustomEntry>()
                .Where(e => e.CustomType == "sample.tool_policy_audit")
                .ToList();
            var audit = Assert.Single(auditEntries);
            var data = Assert.IsType<JsonObject>(audit.Data);
            Assert.Equal("danger", data["tool"]!.GetValue<string>());
            Assert.True(data["isError"]!.GetValue<bool>());
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    // ═════════════════════════════ L3 行为（T56d） ═════════════════════════════

    [Fact]
    public async Task T56d_L3_ui_projector_projects_messages_and_merges_streaming_partial()
    {
        // ── ① 完成的一轮：Messages 投影成 user / assistant 两条，IsStreaming=false，Id 非空互异 ──
        using (var temp = E2ETestKit.NewTempRoot())
        {
            var transport = new ScriptedTransport(E2ETestKit.TextScript("你好，", "道友"));
            var (host, net8) = E2ETestKit.NewHost(temp.Root, transport.Transport);
            try
            {
                var session = await E2ETestKit.NewSessionAsync(
                    host, "yaolao/chat", E2ETestKit.DefaultProviderId, E2ETestKit.DefaultModelId);
                var result = await session.RunAsync(new UserTrigger("hi"), Ct);
                Assert.Equal(RunStatus.Completed, result.Status);
                Assert.Equal("你好，道友", result.FinalText);

                var items = await new UiProjector(session).ProjectAsync(Ct);
                Assert.Equal(2, items.Count);

                var user = items[0];
                Assert.Equal("user", user.Role);
                Assert.Equal("hi", user.Text);
                Assert.False(user.IsStreaming);

                var assistant = items[1];
                Assert.Equal("assistant", assistant.Role);
                Assert.Equal("你好，道友", assistant.Text);
                Assert.False(assistant.IsStreaming);

                Assert.False(string.IsNullOrEmpty(user.Id));
                Assert.False(string.IsNullOrEmpty(assistant.Id));
                Assert.NotEqual(user.Id, assistant.Id);
                Assert.DoesNotContain(items, item => item.IsStreaming || item.Id == "streaming");
                Assert.DoesNotContain(items, item => item.Role == "system");

                // 取消令牌已取消 → 直接抛（不造投影）
                using var cts = new CancellationTokenSource();
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => new UiProjector(session).ProjectAsync(cts.Token));
            }
            finally
            {
                await host.DisposeAsync();
            }
        }

        // ── ② 带工具结果的完成历史：ToolResultMessage 投影为 Role="tool" 的一条，IsStreaming=false ──
        using (var temp = E2ETestKit.NewTempRoot())
        {
            var transport = new ScriptedTransport(
                E2ETestKit.ToolCallScript("query_encyclopedia", "{\"name\":\"药老\"}"),
                E2ETestKit.TextScript("查到了"));
            var (host, net8) = E2ETestKit.NewHost(temp.Root, transport.Transport);
            try
            {
                var session = await E2ETestKit.NewSessionAsync(
                    host,
                    "yaolao/chat",
                    E2ETestKit.DefaultProviderId,
                    E2ETestKit.DefaultModelId,
                    tools: new ITool[]
                    {
                        new EncyclopediaTool(new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["药老"] = "药老，本名药尘，八品炼药师。",
                        }),
                    });
                var result = await session.RunAsync(new UserTrigger("hi"), Ct);
                Assert.Equal(RunStatus.Completed, result.Status);
                Assert.Equal("查到了", result.FinalText);
                Assert.Equal(2, transport.Requests.Count);
                Assert.Single(session.Messages.OfType<ToolResultMessage>(), m => !m.IsError);

                var items = await new UiProjector(session).ProjectAsync(Ct);
                Assert.Equal(new[] { "user", "assistant", "tool", "assistant" }, items.Select(item => item.Role).ToArray());
                Assert.Equal(4, items.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count());

                var toolItem = Assert.Single(items, item => item.Role == "tool");
                Assert.Equal("药老，本名药尘，八品炼药师。", toolItem.Text);
                Assert.False(toolItem.IsStreaming);
                Assert.False(string.IsNullOrEmpty(toolItem.Id));
                Assert.Equal(0, toolItem.Id.IndexOf("msg-", StringComparison.Ordinal));
                // 同一条历史里其余项也在位：user 只有一条，末条是模型最终回复
                Assert.Single(items, item => item.Role == "user" && item.Text == "hi");
                Assert.Equal("查到了", items[^1].Text);
                Assert.Equal("assistant", items[^1].Role);
                Assert.DoesNotContain(items, item => item.IsStreaming);
            }
            finally
            {
                await host.DisposeAsync();
            }
        }

        // ── ③ 流式窗口：Phase == Streaming 且 partial 非 null 时，末尾合并一条 Id="streaming" 的 ChatItem ──
        using (var temp = E2ETestKit.NewTempRoot())
        {
            var transport = new ScriptedTransport(
                E2ETestKit.TextScript(TimeSpan.FromMilliseconds(250), "第一段", "第二段"));
            var (host, net8) = E2ETestKit.NewHost(temp.Root, transport.Transport);
            try
            {
                var session = await E2ETestKit.NewSessionAsync(
                    host, "yaolao/chat", E2ETestKit.DefaultProviderId, E2ETestKit.DefaultModelId);

                var runTask = session.RunAsync(new UserTrigger("hi"), Ct);
                var started = Stopwatch.GetTimestamp();
                while (true)
                {
                    if (session.Status.Phase == AgentPhase.Streaming)
                    {
                        var partial = await session.GetCurrentPartialAsync(Ct);
                        if (partial is not null) break;
                    }
                    if (runTask.IsCompleted)
                    {
                        throw new Xunit.Sdk.XunitException("run 在捕获流式窗口之前就结束了（ChunkDelay 不够大）");
                    }
                    if ((Stopwatch.GetTimestamp() - started) * 1000 / Stopwatch.Frequency > 5000)
                    {
                        throw new TimeoutException("等待 Streaming partial 超时");
                    }
                    await Task.Delay(2);
                }

                var duringStream = await new UiProjector(session).ProjectAsync(Ct);
                var streaming = Assert.Single(duringStream, item => item.Id == "streaming");
                Assert.True(streaming.IsStreaming);
                Assert.Equal("streaming", streaming.Role);
                Assert.False(string.IsNullOrEmpty(streaming.Text));
                Assert.Contains(streaming.Text, "第一段第二段");
                Assert.Contains(duringStream, item => item.Role == "user" && item.Text == "hi");

                var result = await runTask;
                Assert.Equal(RunStatus.Completed, result.Status);
                Assert.Equal("第一段第二段", result.FinalText);

                var finalItems = await new UiProjector(session).ProjectAsync(Ct);
                Assert.DoesNotContain(finalItems, item => item.IsStreaming || item.Id == "streaming");
                Assert.Equal(new[] { "user", "assistant" }, finalItems.Select(item => item.Role).ToArray());
                Assert.Equal("hi", finalItems[0].Text);
                Assert.Equal("第一段第二段", finalItems[1].Text);
            }
            finally
            {
                await host.DisposeAsync();
            }
        }

        Assert.Throws<ArgumentNullException>(() => new UiProjector(null!));
    }

    // ═════════════════════════════ D1 调试桥（dispatcher） ═════════════════════════════

    [Fact]
    public async Task D1_dispatcher_lists_tools_and_calls_with_allowlist_before_model()
    {
        using var temp = E2ETestKit.NewTempRoot();
        var transport = new ScriptedTransport();
        var (host, _) = E2ETestKit.NewHost(temp.Root, transport.Transport);
        try
        {
            var stub = new StubTool("second_tool");
            var session = await E2ETestKit.NewSessionAsync(host, "yaolao/chat", E2ETestKit.DefaultProviderId, E2ETestKit.DefaultModelId,
                tools: new ITool[]
                {
                    new EncyclopediaTool(new Dictionary<string, string>(StringComparer.Ordinal) { ["药老"] = "药老，本名药尘，八品炼药师。" }),
                    stub,
                },
                systemPrompt: "调试桥测试人设");
            var dispatcher = new ToolDebugDispatcher(session, new ToolDebugOptions { AllowedTools = new[] { "query_encyclopedia" } });

            var tools = await dispatcher.HandleAsync(new JsonObject { ["id"] = "t-1", ["op"] = "tools" }, Ct);
            Assert.True(tools["ok"]!.GetValue<bool>());
            Assert.Equal("t-1", tools["id"]!.GetValue<string>());
            Assert.Equal("tools", tools["op"]!.GetValue<string>());
            var list = tools["result"]!["tools"]!.AsArray();
            var enc = Assert.Single(list.OfType<JsonObject>(), t => t["name"]!.GetValue<string>() == "query_encyclopedia");
            Assert.True(enc["allowed"]!.GetValue<bool>());
            Assert.NotNull(enc["parameterSchema"]);
            var other = Assert.Single(list.OfType<JsonObject>(), t => t["name"]!.GetValue<string>() == "second_tool");
            Assert.False(other["allowed"]!.GetValue<bool>());

            var call = await dispatcher.HandleAsync(new JsonObject
            {
                ["id"] = "t-2", ["op"] = "call", ["tool"] = "query_encyclopedia",
                ["args"] = new JsonObject { ["name"] = "药老" },
            }, Ct);
            Assert.True(call["ok"]!.GetValue<bool>());
            Assert.False(call["result"]!["isError"]!.GetValue<bool>());
            Assert.Contains("八品炼药师", call["result"]!["text"]!.GetValue<string>());
            Assert.True(call["elapsedMs"]!.GetValue<long>() >= 0);
            Assert.False(string.IsNullOrEmpty(call["session"]!["phase"]!.GetValue<string>()));
            Assert.Empty(transport.Requests);

            var denied = await dispatcher.HandleAsync(new JsonObject { ["op"] = "call", ["tool"] = "second_tool" }, Ct);
            Assert.False(denied["ok"]!.GetValue<bool>());
            Assert.Equal("tool_not_allowed", denied["error"]!["code"]!.GetValue<string>());
            Assert.Equal(0, stub.CallCount);

            var d2 = new ToolDebugDispatcher(session, new ToolDebugOptions { AllowedTools = new[] { "no_such_tool" } });
            var unknown = await d2.HandleAsync(new JsonObject { ["op"] = "call", ["tool"] = "no_such_tool" }, Ct);
            Assert.Equal("unknown_tool", unknown["error"]!["code"]!.GetValue<string>());

            foreach (var bad in new[]
            {
                new JsonObject { ["op"] = "call", ["args"] = new JsonObject() },
                new JsonObject { ["op"] = "call", ["tool"] = "query_encyclopedia", ["args"] = new JsonArray() },
                new JsonObject { ["op"] = "call", ["tool"] = 123 },
                new JsonObject { ["op"] = "nope" },
                new JsonObject(),
            })
            {
                var r = await dispatcher.HandleAsync(bad, Ct);
                Assert.False(r["ok"]!.GetValue<bool>(), "应 bad_request: " + bad.ToJsonString());
                Assert.Equal("bad_request", r["error"]!["code"]!.GetValue<string>());
            }
            Assert.Equal(0, stub.CallCount);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task D1_dispatcher_truncates_text_and_bridges_disposed_session()
    {
        using var temp = E2ETestKit.NewTempRoot();
        var transport = new ScriptedTransport();
        var (host, _) = E2ETestKit.NewHost(temp.Root, transport.Transport);
        var session = await E2ETestKit.NewSessionAsync(host, "yaolao/chat", E2ETestKit.DefaultProviderId, E2ETestKit.DefaultModelId,
            tools: new ITool[]
            {
                new EncyclopediaTool(new Dictionary<string, string>(StringComparer.Ordinal) { ["长"] = new string('甲', 30) }),
            });
        var dispatcher = new ToolDebugDispatcher(session, new ToolDebugOptions
        {
            AllowedTools = new[] { "query_encyclopedia" },
            MaxTextChars = 5,
        });

        var call = await dispatcher.HandleAsync(new JsonObject
        {
            ["op"] = "call", ["tool"] = "query_encyclopedia", ["args"] = new JsonObject { ["name"] = "长" },
        }, Ct);
        var text = call["result"]!["text"]!.GetValue<string>();
        Assert.StartsWith("甲甲甲甲甲", text);
        Assert.Contains("已截断", text);

        await host.DisposeAsync();
        var after = await dispatcher.HandleAsync(new JsonObject { ["op"] = "tools" }, Ct);
        Assert.False(after["ok"]!.GetValue<bool>());
        Assert.Equal("bridge_failed", after["error"]!["code"]!.GetValue<string>());
        Assert.IsType<JsonObject>(after["session"]);
    }

    [Fact]
    public async Task D1_dispatcher_context_and_trace()
    {
        using var temp = E2ETestKit.NewTempRoot();
        var transport = new ScriptedTransport(
            E2ETestKit.ToolCallScript("query_encyclopedia", "{\"name\":\"药老\"}"),
            E2ETestKit.TextScript("查到了"));
        var (host, _) = E2ETestKit.NewHost(temp.Root, transport.Transport);
        try
        {
            var session = await E2ETestKit.NewSessionAsync(host, "yaolao/chat", E2ETestKit.DefaultProviderId, E2ETestKit.DefaultModelId,
                tools: new ITool[]
                {
                    new EncyclopediaTool(new Dictionary<string, string>(StringComparer.Ordinal) { ["药老"] = "药老，本名药尘，八品炼药师。" }),
                },
                systemPrompt: "调试桥测试人设");
            var dispatcher = new ToolDebugDispatcher(session);
            var run = await session.RunAsync(new UserTrigger("hi"), Ct);
            Assert.Equal(RunStatus.Completed, run.Status);

            var ctx = await dispatcher.HandleAsync(new JsonObject { ["op"] = "context", ["limit"] = 3 }, Ct);
            Assert.True(ctx["ok"]!.GetValue<bool>());
            Assert.Contains("调试桥测试人设", ctx["result"]!["systemPrompt"]!.GetValue<string>());
            var ctxTools = ctx["result"]!["tools"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
            Assert.Contains("query_encyclopedia", ctxTools);
            Assert.True(ctx["result"]!["messageCount"]!.GetValue<int>() >= 3);
            Assert.True(ctx["result"]!["messages"]!.AsArray().Count <= 3);

            var trace = await dispatcher.HandleAsync(new JsonObject { ["op"] = "trace", ["limit"] = 10 }, Ct);
            Assert.True(trace["ok"]!.GetValue<bool>());
            var messages = trace["result"]!["messages"]!.AsArray().OfType<JsonObject>().ToList();
            var toolResult = Assert.Single(messages, m => m["role"]!.GetValue<string>() == "toolResult");
            Assert.Equal("query_encyclopedia", toolResult["toolName"]!.GetValue<string>());
            Assert.False(toolResult["isError"]!.GetValue<bool>());
            Assert.Contains("八品炼药师", toolResult["text"]!.GetValue<string>());
            var assistantWithCall = Assert.Single(
                messages, m => m["toolCalls"] is JsonArray arr && arr.Any(n => n!.GetValue<string>() == "query_encyclopedia"));
            Assert.Equal("assistant", assistantWithCall["role"]!.GetValue<string>());
            if (session.SessionFile is not null)
                Assert.Equal(session.SessionFile, trace["result"]!["sessionFile"]!.GetValue<string>());
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task D1_dispatcher_clamps_limits()
    {
        using var temp = E2ETestKit.NewTempRoot();
        var transport = new ScriptedTransport();
        var (host, _) = E2ETestKit.NewHost(temp.Root, transport.Transport);
        try
        {
            var session = await E2ETestKit.NewSessionAsync(host, "yaolao/chat", E2ETestKit.DefaultProviderId, E2ETestKit.DefaultModelId);
            var dispatcher = new ToolDebugDispatcher(session);
            var neg = await dispatcher.HandleAsync(new JsonObject { ["op"] = "trace", ["limit"] = -1 }, Ct);
            Assert.True(neg["ok"]!.GetValue<bool>());
            Assert.Empty(neg["result"]!["messages"]!.AsArray());
            var str = await dispatcher.HandleAsync(new JsonObject { ["op"] = "trace", ["limit"] = "x" }, Ct);
            Assert.True(str["ok"]!.GetValue<bool>());               // 非数字 → 默认 30，不抛
            var huge = await dispatcher.HandleAsync(new JsonObject { ["op"] = "context", ["limit"] = 9999 }, Ct);
            Assert.True(huge["ok"]!.GetValue<bool>());              // 超大 → clamp 200，不抛
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    // ═════════════════════════════ D1 调试桥（ws client） ═════════════════════════════

    [Fact]
    public async Task D1_ws_client_roundtrip_ignores_garbage_and_unknown_frames()
    {
        var pair = new FakeWebSocketPair();
        var client = new ToolDebugClient(new Uri("ws://127.0.0.1:1/ws"), "t", connect: () => pair.Client);
        using var cts = new CancellationTokenSource();
        await client.StartAsync(cts.Token);

        // 客户端连上后先发 hello
        var hello = await pair.Server.ReceiveTextAsync(TimeSpan.FromSeconds(2));
        Assert.Contains("\"hello\"", hello);
        Assert.Contains("\"role\":\"mod\"", hello);

        // 垃圾帧 / 未知 type 帧都不得中断连接
        await pair.Server.SendTextAsync("not json");
        await pair.Server.SendTextAsync("{\"type\":\"hello_ack\"}");
        await pair.Server.SendTextAsync("{\"type\":\"req\",\"id\":\"r-1\",\"op\":\"tools\"}");

        var handled = 0;
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (handled == 0 && DateTime.UtcNow < deadline)
        {
            handled += await client.PumpAsync((req, _) => Task.FromResult(new JsonObject
            {
                ["id"] = req["id"]!.GetValue<string>(),
                ["op"] = req["op"]!.GetValue<string>(),
                ["ok"] = true,
                ["result"] = new JsonObject { ["tools"] = new JsonArray() },
            }), CancellationToken.None);
            if (handled == 0) await Task.Delay(20);
        }
        Assert.Equal(1, handled);

        var res = JsonNode.Parse(await pair.Server.ReceiveTextAsync(TimeSpan.FromSeconds(2)))!.AsObject();
        Assert.Equal("res", res["type"]!.GetValue<string>());
        Assert.Equal("r-1", res["id"]!.GetValue<string>());
        Assert.True(res["ok"]!.GetValue<bool>());
        Assert.NotNull(res["result"]!["tools"]);

        await client.DisposeAsync(); // 不得挂
    }

    [Fact]
    public async Task D1_ws_client_decodes_utf8_char_straddling_4kb_frame_boundary()
    {
        var pair = new FakeWebSocketPair();
        var client = new ToolDebugClient(new Uri("ws://127.0.0.1:1/ws"), "t", connect: () => pair.Client);
        using var cts = new CancellationTokenSource();
        await client.StartAsync(cts.Token);
        try
        {
            var hello = await pair.Server.ReceiveTextAsync(TimeSpan.FromSeconds(2));
            Assert.Contains("\"hello\"", hello);

            // 构造 >4KB 的 req：前缀 + ASCII 填充恰好 4095 字节，让 3 字节的「中」横跨第 1 片（4096 字节）与第 2 片的边界
            var prefix = "{\"type\":\"req\",\"id\":\"r-big\",\"op\":\"tools\",\"pad\":\"";
            var expectedPad = new string('a', 4095 - Encoding.UTF8.GetByteCount(prefix)) + "中文";
            var payload = prefix + expectedPad + "\"}";
            Assert.True(Encoding.UTF8.GetByteCount(payload) > 4096, "载荷应超过 4KB 才能跨接收缓冲区边界");

            await pair.Server.SendFragmentedTextAsync(payload, chunkSize: 4096);

            string? seenPad = null;
            var handled = 0;
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (handled == 0 && DateTime.UtcNow < deadline)
            {
                handled += await client.PumpAsync((req, _) =>
                {
                    seenPad = req["pad"]?.GetValue<string>();
                    return Task.FromResult(new JsonObject
                    {
                        ["id"] = req["id"]!.GetValue<string>(),
                        ["ok"] = true,
                    });
                }, CancellationToken.None);
                if (handled == 0) await Task.Delay(20);
            }

            Assert.Equal(1, handled);
            Assert.Equal(expectedPad, seenPad); // 跨帧多字节字符不得被拆坏成 U+FFFD
            Assert.False(seenPad!.Contains('\uFFFD'));

            var res = JsonNode.Parse(await pair.Server.ReceiveTextAsync(TimeSpan.FromSeconds(2)))!.AsObject();
            Assert.Equal("res", res["type"]!.GetValue<string>());
            Assert.Equal("r-big", res["id"]!.GetValue<string>());
            Assert.True(res["ok"]!.GetValue<bool>());
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task D1_ws_client_pump_reports_bridge_failed_when_handler_returns_null()
    {
        var pair = new FakeWebSocketPair();
        var client = new ToolDebugClient(new Uri("ws://127.0.0.1:1/ws"), "t", connect: () => pair.Client);
        using var cts = new CancellationTokenSource();
        await client.StartAsync(cts.Token);
        try
        {
            var hello = await pair.Server.ReceiveTextAsync(TimeSpan.FromSeconds(2));
            Assert.Contains("\"hello\"", hello);

            await pair.Server.SendTextAsync("{\"type\":\"req\",\"id\":\"r-null\",\"op\":\"tools\"}");

            var handled = 0;
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (handled == 0 && DateTime.UtcNow < deadline)
            {
                handled += await client.PumpAsync((_, _) => Task.FromResult<JsonObject>(null!), CancellationToken.None);
                if (handled == 0) await Task.Delay(20);
            }

            Assert.Equal(1, handled);

            var res = JsonNode.Parse(await pair.Server.ReceiveTextAsync(TimeSpan.FromSeconds(2)))!.AsObject();
            Assert.Equal("res", res["type"]!.GetValue<string>());
            Assert.Equal("r-null", res["id"]!.GetValue<string>());
            Assert.False(res["ok"]!.GetValue<bool>());
            Assert.Equal("bridge_failed", res["error"]!["code"]!.GetValue<string>());
            Assert.False(string.IsNullOrEmpty(res["error"]!["message"]!.GetValue<string>()));
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    // ═════════════════════════════ 夹具 ═════════════════════════════

    private static string TextOf(IReadOnlyList<ContentBlock> blocks)
        => string.Concat(blocks.OfType<TextContent>().Select(block => block.Text));

    /// <summary>测试用内存双工 WebSocket 端：<c>SendAsync</c> 把 UTF-8 文本帧写入对端收件队列并释放信号量，不走网络。</summary>
    private sealed class FakeWebSocket : WebSocket
    {
        private readonly ConcurrentQueue<(byte[] Bytes, bool EndOfMessage)> _incoming = new ConcurrentQueue<(byte[] Bytes, bool EndOfMessage)>();
        private readonly SemaphoreSlim _signal = new SemaphoreSlim(0);
        private int _closed;
        private int _state = (int)WebSocketState.Open;

        public FakeWebSocket? Peer { get; set; }

        public override WebSocketCloseStatus? CloseStatus => null;

        public override string? CloseStatusDescription => null;

        public override WebSocketState State => (WebSocketState)Volatile.Read(ref _state);

        public override string? SubProtocol => null;

        public override void Abort()
        {
            _closed = 1;
            Volatile.Write(ref _state, (int)WebSocketState.Aborted);
            _signal.Release();
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _closed = 1;
            Volatile.Write(ref _state, (int)WebSocketState.Closed);
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _closed = 1;
            Volatile.Write(ref _state, (int)WebSocketState.Closed);
            return Task.CompletedTask;
        }

        public override void Dispose()
        {
            _closed = 1;
            Volatile.Write(ref _state, (int)WebSocketState.Closed);
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            await _signal.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (_closed != 0)
            {
                throw new WebSocketException("FakeWebSocket 已关闭");
            }

            if (!_incoming.TryDequeue(out var frame))
            {
                throw new InvalidOperationException("FakeWebSocket 收件队列为空");
            }

            if (frame.Bytes.Length > buffer.Count)
            {
                throw new InvalidOperationException("FakeWebSocket 测试帧超过接收缓冲区");
            }

            Buffer.BlockCopy(frame.Bytes, 0, buffer.Array!, buffer.Offset, frame.Bytes.Length);
            return new WebSocketReceiveResult(frame.Bytes.Length, WebSocketMessageType.Text, endOfMessage: frame.EndOfMessage);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            if (_closed != 0 || State != WebSocketState.Open)
            {
                throw new WebSocketException("FakeWebSocket 已关闭");
            }

            if (messageType != WebSocketMessageType.Text || !endOfMessage)
            {
                throw new NotSupportedException("FakeWebSocket 只支持整帧文本");
            }

            var peer = Peer ?? throw new InvalidOperationException("FakeWebSocket 未连接对端");
            var bytes = new byte[buffer.Count];
            Buffer.BlockCopy(buffer.Array!, buffer.Offset, bytes, 0, buffer.Count);
            peer._incoming.Enqueue((bytes, true));
            peer._signal.Release();
            return Task.CompletedTask;
        }

        /// <summary>对端视角的测试辅助：直接发一条文本帧给我（等价于对端调用 <c>SendAsync</c>）。</summary>
        public Task SendTextAsync(string text)
            => SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(text)), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);

        /// <summary>测试辅助：按 UTF-8 字节把一条文本切成若干分片帧发给对端（仅最后一片 <c>endOfMessage</c> 为 true）。</summary>
        public Task SendFragmentedTextAsync(string text, int chunkSize)
        {
            if (_closed != 0 || State != WebSocketState.Open)
            {
                throw new WebSocketException("FakeWebSocket 已关闭");
            }

            if (chunkSize <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(chunkSize));
            }

            var peer = Peer ?? throw new InvalidOperationException("FakeWebSocket 未连接对端");
            var bytes = Encoding.UTF8.GetBytes(text);
            for (var offset = 0; offset < bytes.Length; offset += chunkSize)
            {
                var count = Math.Min(chunkSize, bytes.Length - offset);
                var chunk = new byte[count];
                Buffer.BlockCopy(bytes, offset, chunk, 0, count);
                peer._incoming.Enqueue((chunk, offset + count == bytes.Length));
                peer._signal.Release();
            }

            return Task.CompletedTask;
        }

        /// <summary>测试辅助：等我发出的下一条文本帧；超时抛 <see cref="OperationCanceledException"/>。</summary>
        public async Task<string> ReceiveTextAsync(TimeSpan timeout)
        {
            using var timeoutCts = new CancellationTokenSource(timeout);
            var buffer = new byte[64 * 1024];
            var result = await ReceiveAsync(new ArraySegment<byte>(buffer), timeoutCts.Token);
            return Encoding.UTF8.GetString(buffer, 0, result.Count);
        }
    }

    private sealed class FakeWebSocketPair
    {
        public FakeWebSocketPair()
        {
            Client = new FakeWebSocket();
            Server = new FakeWebSocket { Peer = Client };
            Client.Peer = Server;
        }

        public FakeWebSocket Client { get; }

        public FakeWebSocket Server { get; }
    }

    /// <summary>测试用桩工具：记录被执行次数；被扩展拦截时 <see cref="CallCount"/> 必须为 0。</summary>
    private sealed class StubTool : ITool
    {
        private int _callCount;

        public StubTool(string name) => Name = name;

        public string Name { get; }

        public string Description => "测试用桩工具";

        public JsonObject Parameters => new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject(),
        };

        public SideEffectKind SideEffect => SideEffectKind.None;

        public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

        public JsonNode? PrepareArguments(JsonObject raw) => null;

        public int CallCount => Volatile.Read(ref _callCount);

        public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
        {
            Interlocked.Increment(ref _callCount);
            return Task.FromResult(new AgentToolResult
            {
                Content = new ContentBlock[] { new TextContent { Text = "executed" } },
            });
        }
    }
}
