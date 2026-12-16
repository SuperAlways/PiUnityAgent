using System;
using System.Collections.Generic;
using System.IO;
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

/// <summary>R17 · 上下文溯源（spec §4.7 / §7.2-12–13）：T46–T49。</summary>
/// <remarks>
/// <para><b>观测面</b>：snapshot 是 <c>custom</c> entry（<c>customType = "model_context_snapshot"</c>）——
/// 走 <see cref="SessionFacts.Index"/> 的分支看落盘形状，走 <c>Recording.Transcripts</c> 对 <c>messageCount</c>，
/// 走 <see cref="EventDispatcher"/> 订事件看"不发 EntryAppended"。</para>
/// <para><b>哈希不写死常量</b>：只钉形状（64 位小写 hex）、相等 / 不等关系与规范化的显式 null 规则；
/// 手抄一份 SHA-256 常量会把测试变成"抄实现"，而不是钉行为。</para>
/// </remarks>
public sealed class ContextSnapshotTests
{
    // —— T46：首轮请求写一条 snapshot，不发 EntryAppended ——

    [Fact]
    public async Task T46_first_request_writes_one_snapshot_entry_without_event()
    {
        var faux = new FauxProvider();
        var recording = new RecordingModelPort(new FauxModelPort(faux));
        var (loop, _, events, facts) = TestLoop.Create(models: recording);
        faux.SetResponses(Reply("ok"));
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        events.Drain();

        Assert.Equal(RunStatus.Completed, result.Status);
        var entry = Assert.Single(SnapshotEntries(facts));
        Assert.Equal(ContextSnapshotRecorder.CustomType, entry.CustomType);

        var data = DataOf(entry);
        Assert.Equal(
            new[] { "contextHash", "messageCount", "modelName", "paramsHash", "toolsHash" },
            data.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());
        Assert.Matches("^[0-9a-f]{64}$", data["contextHash"]!.GetValue<string>());
        Assert.Matches("^[0-9a-f]{64}$", data["toolsHash"]!.GetValue<string>());
        Assert.Matches("^[0-9a-f]{64}$", data["paramsHash"]!.GetValue<string>());
        Assert.Equal(Faux.DefaultModelId, data["modelName"]!.GetValue<string>());
        Assert.Equal(recording.Transcripts[0].Count, data["messageCount"]!.GetValue<int>());
        Assert.Equal(2, data["messageCount"]!.GetValue<int>());   // system + user

        // custom 不发 EntryAppended（21 §九）：快照的 id 不在任何 EntryAppended 里
        Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.EntryAppended
            && e.Payload is EntrySummary s && s.EntryId == entry.Id);

        // 写成功不落诊断
        Assert.DoesNotContain(facts.Diagnostics, d => d.Message.Contains("R17"));
    }

    // —— T47：只有四字段之一变化才再写（MessageCount 不参与比较） ——

    [Fact]
    public async Task T47_writes_again_only_when_one_of_four_fields_changes()
    {
        var faux = new FauxProvider(new FauxProviderOptions
        {
            Models = new[]
            {
                new FauxModelDefinition { Id = "m1", ContextWindow = 1000 },
                new FauxModelDefinition { Id = "m2", ContextWindow = 2000 },
            },
        });
        var models = new FauxModelPort(faux);
        var modelOptions = new ModelOptions
        {
            Params = new GenerationParams(Temperature: 0.5f),
            OpenToPlayer = ParamMask.Temperature,
        };
        var (loop, port, _, facts) = TestLoop.Create(models: models, model: modelOptions);
        port.Faux.SetResponses(new[] { Reply("1")[0], Reply("2")[0], Reply("3")[0], Reply("4")[0] });

        // run 1：基线没有 → 写第 1 条
        await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        Assert.Single(SnapshotEntries(facts));

        // run 2：只多了对话消息（messageCount 2 → 4），四字段全同 → 跳过
        await loop.RunAsync(new UserTrigger("again"), CancellationToken.None);
        Assert.Single(SnapshotEntries(facts));

        // run 3：换模型 → ModelName 变 → 第 2 条
        var switched = loop.SetModel(new ModelRef(Faux.DefaultProvider, "m2"));
        Assert.Equal(ModelChangeStatus.AppliedNow, switched.Status);
        await loop.RunAsync(new UserTrigger("third"), CancellationToken.None);
        var afterModel = SnapshotEntries(facts);
        Assert.Equal(2, afterModel.Length);
        Assert.Equal("m2", DataOf(afterModel[1])["modelName"]!.GetValue<string>());
        Assert.Equal(
            DataOf(afterModel[0])["paramsHash"]!.GetValue<string>(),
            DataOf(afterModel[1])["paramsHash"]!.GetValue<string>());

        // run 4：改 GenerationParams（mask 放行 Temperature）→ ParamsHash 变 → 第 3 条
        var effective = loop.SetGenerationParams(new GenerationParams(Temperature: 0.3f));
        Assert.Equal(0.3f, effective.Temperature);
        await loop.RunAsync(new UserTrigger("fourth"), CancellationToken.None);
        var afterParams = SnapshotEntries(facts);
        Assert.Equal(3, afterParams.Length);
        Assert.Equal(
            DataOf(afterParams[1])["contextHash"]!.GetValue<string>(),
            DataOf(afterParams[2])["contextHash"]!.GetValue<string>());
        Assert.Equal(
            DataOf(afterParams[1])["toolsHash"]!.GetValue<string>(),
            DataOf(afterParams[2])["toolsHash"]!.GetValue<string>());
        Assert.Equal(
            DataOf(afterParams[1])["modelName"]!.GetValue<string>(),
            DataOf(afterParams[2])["modelName"]!.GetValue<string>());
        Assert.NotEqual(
            DataOf(afterParams[1])["paramsHash"]!.GetValue<string>(),
            DataOf(afterParams[2])["paramsHash"]!.GetValue<string>());

        // 改 system 文本 → ContextHash 变（tools / model / params 不变）
        var p = new GenerationParams();
        var sysMessages = new Message[] { Sys("sys-a") };
        var baseSnap = ContextSnapshotRecorder.SnapshotOf(sysMessages, null, "m", p);
        var changedSystem = ContextSnapshotRecorder.SnapshotOf(new Message[] { Sys("sys-b") }, null, "m", p);
        Assert.NotEqual(baseSnap.ContextHash, changedSystem.ContextHash);
        Assert.Equal(baseSnap.ToolsHash, changedSystem.ToolsHash);
        Assert.Equal(baseSnap.ParamsHash, changedSystem.ParamsHash);

        // 改工具集 → ToolsHash 变（context / model / params 不变）
        var toolA = Tool("alpha", new JsonObject { ["type"] = "object" });
        var toolB = Tool("beta", new JsonObject { ["type"] = "object" });
        var withA = ContextSnapshotRecorder.SnapshotOf(sysMessages, new[] { toolA }, "m", p);
        var withB = ContextSnapshotRecorder.SnapshotOf(sysMessages, new[] { toolB }, "m", p);
        Assert.NotEqual(withA.ToolsHash, withB.ToolsHash);
        Assert.Equal(withA.ContextHash, withB.ContextHash);
        Assert.Equal(withA.ParamsHash, withB.ParamsHash);
    }

    // —— T48：哈希确定性、键序无关、数组有序、Params 显式 null ——

    [Fact]
    public void T48_hashes_are_deterministic_and_ignore_object_key_order()
    {
        var p = new GenerationParams();
        var messages = new Message[] { Sys("你是药老"), Sys("规则二") };
        var first = ContextSnapshotRecorder.SnapshotOf(messages, null, "m", p);
        var second = ContextSnapshotRecorder.SnapshotOf(
            new Message[] { Sys("你是药老"), Sys("规则二") },
            Array.Empty<AgentTool>(),
            "m",
            new GenerationParams(null, null, null, null));

        // 两次调用字段全同（含显式 null 与省略参数的同一口径）
        Assert.Equal(first.ContextHash, second.ContextHash);
        Assert.Equal(first.ToolsHash, second.ToolsHash);
        Assert.Equal(first.ParamsHash, second.ParamsHash);
        Assert.Equal(first.MessageCount, second.MessageCount);
        Assert.Equal(first.ModelName, second.ModelName);
        Assert.Matches("^[0-9a-f]{64}$", first.ContextHash);
        Assert.Matches("^[0-9a-f]{64}$", first.ToolsHash);
        Assert.Matches("^[0-9a-f]{64}$", first.ParamsHash);

        // system 数组按消息顺序：顺序反了 → 不同
        var reversed = ContextSnapshotRecorder.SnapshotOf(
            new Message[] { Sys("规则二"), Sys("你是药老") }, null, "m", p);
        Assert.NotEqual(first.ContextHash, reversed.ContextHash);

        // 只取 TextContent 拼接：非文本块忽略，多块文本按序拼接
        var blocks = new SystemMessage
        {
            Content = MessageContent.From(new ContentBlock[]
            {
                new TextContent { Text = "你是" },
                new ThinkingContent { Thinking = "不算" },
                new TextContent { Text = "药老" },
            }),
            Timestamp = 1,
        };
        var concatenated = ContextSnapshotRecorder.SnapshotOf(new Message[] { blocks }, null, "m", p);
        var plain = ContextSnapshotRecorder.SnapshotOf(new Message[] { Sys("你是药老") }, null, "m", p);
        Assert.Equal(plain.ContextHash, concatenated.ContextHash);

        // 非 system 消息不影响 ContextHash
        var withUser = ContextSnapshotRecorder.SnapshotOf(
            new Message[] { Sys("你是药老"), new UserMessage { Content = MessageContent.From("喂"), Timestamp = 2 } },
            null, "m", p);
        Assert.Equal(ContextSnapshotRecorder.SnapshotOf(new Message[] { Sys("你是药老") }, null, "m", p).ContextHash,
            withUser.ContextHash);

        // 工具 schema 对象键序无关（CanonicalJson 按键 Ordinal 排序）
        var schemaBA = (JsonObject)JsonNode.Parse("{\"b\":1,\"a\":2}")!;
        var schemaAB = (JsonObject)JsonNode.Parse("{\"a\":2,\"b\":1}")!;
        var toolFirst = ContextSnapshotRecorder.SnapshotOf(messages, new[] { Tool("alpha", schemaBA) }, "m", p);
        var toolReordered = ContextSnapshotRecorder.SnapshotOf(messages, new[] { Tool("alpha", schemaAB) }, "m", p);
        Assert.Equal(toolFirst.ToolsHash, toolReordered.ToolsHash);

        // 工具按 Tools 顺序：顺序反了 → 不同
        var toolOrder1 = ContextSnapshotRecorder.SnapshotOf(
            messages,
            new[] { Tool("alpha", schemaBA), Tool("beta", new JsonObject()) },
            "m", p);
        var toolOrder2 = ContextSnapshotRecorder.SnapshotOf(
            messages,
            new[] { Tool("beta", new JsonObject()), Tool("alpha", schemaBA) },
            "m", p);
        Assert.NotEqual(toolOrder1.ToolsHash, toolOrder2.ToolsHash);

        // Params：四个键恒显式出现（未设 = 显式 null）
        var explicitNulls = ContextSnapshotRecorder.Hash(new JsonObject
        {
            ["maxOutputTokens"] = null,
            ["temperature"] = null,
            ["topP"] = null,
            ["stop"] = null,
        });
        Assert.Equal(explicitNulls, ContextSnapshotRecorder.SnapshotOf(messages, null, "m", new GenerationParams()).ParamsHash);
        Assert.NotEqual(explicitNulls, ContextSnapshotRecorder.Hash(new JsonObject()));

        // 有值时按同一口径（int 原样、float 用 R、stop 是字符串数组）
        var expectedParams = ContextSnapshotRecorder.Hash(new JsonObject
        {
            ["maxOutputTokens"] = 100,
            ["temperature"] = 0.5f,
            ["topP"] = 0.9f,
            ["stop"] = new JsonArray("END", "STOP"),
        });
        var actualParams = ContextSnapshotRecorder.SnapshotOf(
            messages, null, "m", new GenerationParams(100, 0.5f, 0.9f, new[] { "END", "STOP" })).ParamsHash;
        Assert.Equal(expectedParams, actualParams);
    }

    // —— T49：读路径（旧→新、跳过坏数据、limit）；GetRecentEntries 也能看见 ——

    [Fact]
    public async Task T49_read_path_skips_bad_data_and_respects_max()
    {
        await using var session = NewSession(out var facts);

        // 第 1 条就是坏形状（Data 不是对象）
        var badShape = await facts.AppendAsync(new CustomEntry
        {
            CustomType = ContextSnapshotRecorder.CustomType,
            Data = JsonValue.Create("not-an-object"),
        }, CancellationToken.None);
        Assert.False(string.IsNullOrEmpty(badShape.Id));

        var validIds = new List<string>();
        for (var i = 1; i <= 5; i++)
        {
            var entry = await facts.AppendAsync(new CustomEntry
            {
                CustomType = ContextSnapshotRecorder.CustomType,
                Data = SnapshotData(i),
            }, CancellationToken.None);
            validIds.Add(entry.Id);
        }

        // 同分支上的其他 customType 不得混进结果
        await facts.AppendAsync(new CustomEntry
        {
            CustomType = "other.type",
            Data = SnapshotData(99),
        }, CancellationToken.None);

        // 最近 5 条（旧→新），五字段逐一对上
        var recent = ContextSnapshotRecorder.ReadRecent(facts, 5);
        Assert.Equal(5, recent.Count);
        for (var i = 0; i < 5; i++)
        {
            var expected = i + 1;
            Assert.Equal(Hex64(expected), recent[i].ContextHash);
            Assert.Equal(expected, recent[i].MessageCount);
            Assert.Equal(Hex64(expected + 100), recent[i].ToolsHash);
            Assert.Equal("m" + expected, recent[i].ModelName);
            Assert.Equal(Hex64(expected + 200), recent[i].ParamsHash);
        }

        // 窗口拉大 → 坏形状被跳过（不抛），仍只有 5 条
        Assert.Equal(5, ContextSnapshotRecorder.ReadRecent(facts, 10).Count);
        Assert.Equal(new[] { 1, 2, 3, 4, 5 },
            ContextSnapshotRecorder.ReadRecent(facts, 6).Select(s => s.MessageCount).ToArray());

        // 末尾再来一条缺键的坏数据 → 最近 2 条里只剩 1 条好的（读路径跳过，不抛）
        await facts.AppendAsync(new CustomEntry
        {
            CustomType = ContextSnapshotRecorder.CustomType,
            Data = new JsonObject { ["contextHash"] = Hex64(5) },
        }, CancellationToken.None);
        var trimmed = ContextSnapshotRecorder.ReadRecent(facts, 2);
        Assert.Equal(new[] { 5 }, trimmed.Select(s => s.MessageCount).ToArray());

        // max <= 0 → 空
        Assert.Empty(ContextSnapshotRecorder.ReadRecent(facts, 0));

        // GetRecentEntries 显式要 Custom 时看得见（custom 默认不进 Tail）
        var customs = session.GetRecentEntries(50, new[] { EntryKind.Custom })
            .OfType<CustomEntry>()
            .Where(c => c.CustomType == ContextSnapshotRecorder.CustomType)
            .Select(c => c.Id)
            .ToArray();
        Assert.Equal(7, customs.Length);   // 1 坏形状 + 5 好 + 1 缺键坏数据（读路径才跳过）
        foreach (var id in validIds) Assert.Contains(id, customs);
    }

    // —— 补充：Reseed / 写失败不阻断请求 ——

    [Fact]
    public async Task Reseed_takes_the_last_snapshot_as_baseline_and_treats_bad_data_as_none()
    {
        var (_, _, _, facts) = TestLoop.Create();
        var messages = new Message[] { Sys("sys") };
        var parameters = new GenerationParams();

        var recorder = new ContextSnapshotRecorder(facts);
        recorder.Reseed();   // 空分支 → 基线 null
        await recorder.RecordIfChangedAsync(messages, null, "m1", parameters);
        Assert.Single(SnapshotEntries(facts));

        // 新实例从当前分支最后一条取基线：同四字段 → 不写
        var reseeded = new ContextSnapshotRecorder(facts);
        reseeded.Reseed();
        await reseeded.RecordIfChangedAsync(messages, null, "m1", parameters);
        Assert.Single(SnapshotEntries(facts));

        // 不同模型 → 写
        await reseeded.RecordIfChangedAsync(messages, null, "m2", parameters);
        Assert.Equal(2, SnapshotEntries(facts).Length);

        // 最后一条是坏数据（缺键）→ Reseed 当作没有基线 → 同内容也写
        await facts.AppendAsync(new CustomEntry
        {
            CustomType = ContextSnapshotRecorder.CustomType,
            Data = new JsonObject { ["contextHash"] = Hex64(1) },
        }, CancellationToken.None);
        var afterBad = new ContextSnapshotRecorder(facts);
        afterBad.Reseed();
        await afterBad.RecordIfChangedAsync(messages, null, "m2", parameters);
        Assert.Equal(4, SnapshotEntries(facts).Length);
    }

    [Fact]
    public async Task Record_failure_reports_diagnostic_and_does_not_update_the_baseline()
    {
        var store = new FailOnNthAppendStore(failOnCall: 3);
        var (_, _, _, facts) = TestLoop.Create(store: store);
        // call 1 = header、call 2 = 首条对话 entry（都成功；首条对话让文件已建）
        await facts.AppendAsync(new MessageEntry
        {
            Message = new UserMessage { Content = MessageContent.From("hi"), Timestamp = 1 },
        }, CancellationToken.None);

        var recorder = new ContextSnapshotRecorder(facts);
        var messages = new Message[] { Sys("sys") };
        var parameters = new GenerationParams();

        // call 3 抛 IOException → 吞掉、记诊断、不写进索引
        await recorder.RecordIfChangedAsync(messages, null, "m1", parameters);
        Assert.Empty(SnapshotEntries(facts));
        Assert.Contains(facts.Diagnostics, d => d.Message == "R17 上下文快照写入失败：" + nameof(IOException));

        // 基线没更新：下一次（store 不再失败）同四字段仍会写
        await recorder.RecordIfChangedAsync(messages, null, "m1", parameters);
        Assert.Single(SnapshotEntries(facts));
    }

    // —— 夹具 ——

    private const string SessionPath = "World_w1/sessions/yaolao_chat.jsonl";

    private static CustomEntry[] SnapshotEntries(SessionFacts facts)
        => facts.Index.Path
            .OfType<CustomEntry>()
            .Where(c => c.CustomType == ContextSnapshotRecorder.CustomType)
            .ToArray();

    private static JsonObject DataOf(CustomEntry entry) => Assert.IsType<JsonObject>(entry.Data);

    private static string Hex64(int value)
    {
        var b = value.ToString("x2");
        return string.Concat(Enumerable.Repeat(b, 32));
    }

    private static JsonObject SnapshotData(int i) => new JsonObject
    {
        ["contextHash"] = Hex64(i),
        ["messageCount"] = i,
        ["toolsHash"] = Hex64(i + 100),
        ["modelName"] = "m" + i,
        ["paramsHash"] = Hex64(i + 200),
    };

    private static SystemMessage Sys(string text) => new()
    {
        Content = MessageContent.From(text),
        Timestamp = 1,
    };

    private static AgentTool Tool(string name, JsonObject parameters) => new()
    {
        Name = name,
        Description = name + " 描述",
        Parameters = parameters,
        Label = name,
        Execute = (_, _, _, _) => Task.FromResult(new AgentToolResult()),
    };

    private static FauxResponseStep[] Reply(string text)
        => new[] { new FauxResponseStep.Response(Faux.AssistantMessage(text)) };

    /// <summary>造一个接了真实 store 的会话（<see cref="AgentSession"/> 的 <c>internal</c> 构造函数）。</summary>
    private static AgentSession NewSession(out SessionFacts facts)
    {
        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, SessionPath);
        facts = SessionFacts.Create(store, "w1", "yaolao/chat", files);
        var context = new ContextAssembler(facts, null);
        var events = new EventDispatcher("yaolao/chat");
        var state = new SessionState("yaolao/chat", events);
        var tools = new ToolRegistry(
            Array.Empty<ITool>(), Array.Empty<ITool>(), facts, state, events,
            Array.Empty<IToolGuard>(), "yaolao/chat");
        var loop = new AgentLoop(
            facts, context, tools, Array.Empty<IToolGuard>(), AgentSessionOptions.Minimal("k"),
            new TestHost(), events, models: null, state);
        var extensions = new ExtensionRegistry(facts, state, context, tools, events, loop);
        var options = new AgentSessionOptions("yaolao/chat", string.Empty, Array.Empty<ITool>());
        return new AgentSession("yaolao/chat", facts, context, tools, loop, extensions, events, options, TestModelRuntime.Create());
    }

    /// <summary>第 <paramref name="failOnCall"/> 次 <c>AppendAsync</c> 抛 <see cref="IOException"/> 的 store。</summary>
    private sealed class FailOnNthAppendStore : ISessionStore
    {
        private readonly int _failOnCall;
        private int _calls;

        internal FailOnNthAppendStore(int failOnCall) => _failOnCall = failOnCall;

        public string? Location => "fail-on-nth.jsonl";

        public bool Exists => false;

        public Task AppendAsync(FileEntry entry, CancellationToken ct)
        {
            _calls++;
            return _calls == _failOnCall
                ? throw new IOException("disk full on call " + _calls)
                : Task.CompletedTask;
        }

        public Task<IReadOnlyList<FileEntry>> ReadAllAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<FileEntry>>(Array.Empty<FileEntry>());

        public Task FlushAsync(CancellationToken ct) => Task.CompletedTask;

        public Task DeleteAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
