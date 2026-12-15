using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Agent;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;
using Xunit;

namespace PiUnityAgent.Runtime.Tests;

public sealed class ArtifactStoreTests
{
    private static ContentBlock[] Text(string text) => new ContentBlock[] { new TextContent { Text = text } };

    [Fact]
    public async Task Store_is_content_addressed_and_read_streams_with_offset_limit()
    {
        var files = new MemoryFileStore();
        var store = new ArtifactStore(files, "World_w1/sessions/yaolao/chat.jsonl");

        var id1 = store.Store(Text("l0\nl1\nl2\nl3"), "grep");
        var id2 = store.Store(Text("l0\nl1\nl2\nl3"), "other-tool");

        Assert.Equal(id1, id2);
        Assert.Matches("^[0-9a-f]{16}$", id1);
        var meta = store.TryGetMeta(id1)!;
        Assert.Equal(id1, meta.ArtifactId);
        Assert.Equal("grep", meta.ToolName);                          // 第一次为准
        Assert.Equal(Encoding.UTF8.GetByteCount("l0\nl1\nl2\nl3"), meta.Bytes);
        Assert.True(meta.CreatedAtUtcTicks > 0);
        Assert.Equal(0, meta.LastReadAtUtcTicks);

        var lines = new List<string>();
        await foreach (var line in store.ReadAsync(id1, 1, 2, CancellationToken.None)) lines.Add(line);
        Assert.Equal(new[] { "l1", "l2" }, lines);
        Assert.True(store.TryGetMeta(id1)!.LastReadAtUtcTicks > 0);

        Assert.Contains(files.Snapshot().Keys, k => k == "World_w1/sessions/yaolao/chat.artifacts/" + id1 + ".txt");
    }

    [Fact]
    public async Task Oversized_text_is_truncated_at_the_utf8_boundary_and_stays_within_one_megabyte()
    {
        var store = new ArtifactStore(new MemoryFileStore(), "w/sessions/k.jsonl");
        var huge = new string('x', ArtifactStore.MaxBytesPerArtifact + 500);

        var id = store.Store(Text(huge), "grep");

        var meta = store.TryGetMeta(id)!;
        Assert.True(meta.Bytes <= ArtifactStore.MaxBytesPerArtifact);
        var lines = new List<string>();
        await foreach (var line in store.ReadAsync(id, 0, 0, CancellationToken.None)) lines.Add(line);
        // 按行读会吃掉行分隔符（'\n' 是分隔符、不在行内容里）：用 "\n" 拼回去再检查后缀（它本身以 '\n' 开头）。
        Assert.EndsWith(ArtifactStore.TruncatedSuffix, string.Join("\n", lines));
    }

    [Fact]
    public async Task Adding_beyond_the_cap_evicts_the_oldest_unread_artifacts()
    {
        var store = new ArtifactStore(new MemoryFileStore(), null);
        var ids = new List<string>();
        for (var i = 0; i < 200; i++) ids.Add(store.Store(Text("artifact-" + i), "t"));

        var last = store.Store(Text("artifact-200"), "t");

        Assert.Null(store.TryGetMeta(ids[0]));       // 最旧（从没读过）先删
        Assert.NotNull(store.TryGetMeta(ids[199]));
        Assert.NotNull(store.TryGetMeta(last));
        var alive = ids.Count(id => store.TryGetMeta(id) is not null);
        Assert.True(alive <= 160);                   // 80% 水位以下再删（含新加的共 160）
        var unknown = new List<string>();
        await foreach (var line in store.ReadAsync("0000000000000000", 0, 10, CancellationToken.None)) unknown.Add(line);
        Assert.Empty(unknown);
    }

    [Fact]
    public async Task In_memory_store_without_location_works_without_files()
    {
        var store = new ArtifactStore(new MemoryFileStore(), null);
        var id = store.Store(Text("a\nb"), "t");
        var lines = new List<string>();
        await foreach (var line in store.ReadAsync(id, 0, 0, CancellationToken.None)) lines.Add(line);
        Assert.Equal(new[] { "a", "b" }, lines);
        Assert.Equal("t", store.TryGetMeta(id)!.ToolName);
        Assert.Null(store.TryGetMeta("nope"));
    }
}

public sealed class ToolResultGateTests
{
    private static AfterToolCallContext Ctx(ContentBlock[] content, JsonNode? details = null, string toolName = "grep")
        => new(
            new AssistantMessage
            {
                Content = new ContentBlock[] { new TextContent { Text = "" } }, Api = "a", Provider = "p", Model = "m",
                Usage = new Usage(), StopReason = StopReason.ToolUse, Timestamp = 1,
            },
            new ToolCall { Id = "call-1", Name = toolName, Arguments = new JsonObject() },
            null,
            new AgentToolResult { Content = content, Details = details, IsError = false },
            false,
            new AgentContext { Messages = new List<Message>() });        // Messages 是 List<Message>（不是 Message[]）

    [Fact]
    public void Exactly_16384_bytes_and_anything_smaller_passes_through()
    {
        var gate = new ToolResultGate(new ArtifactStore(new MemoryFileStore(), null));
        var exact = Ctx(new ContentBlock[] { new TextContent { Text = new string('a', 16384) } });
        Assert.Null(gate.Apply(exact));

        var small = Ctx(new ContentBlock[] { new TextContent { Text = new string('a', 5 * 1024) } },
            new JsonObject { ["rows"] = 2 });
        Assert.Null(gate.Apply(small));
    }

    [Fact]
    public void Multiple_blocks_are_kept_at_block_boundaries_and_details_are_deep_copied()
    {
        var store = new ArtifactStore(new MemoryFileStore(), null);
        var gate = new ToolResultGate(store);
        var details = new JsonObject { ["rows"] = 3 };
        var ctx = Ctx(new ContentBlock[]
        {
            new TextContent { Text = new string('a', 10 * 1024) },
            new TextContent { Text = new string('b', 10 * 1024) },
        }, details);

        var result = gate.Apply(ctx)!;

        Assert.Equal(2, result.Content!.Count);                      // 第一块整块 + 指路块
        Assert.Equal(new string('a', 10 * 1024), Assert.IsType<TextContent>(result.Content![0]).Text);
        var pointer = Assert.IsType<TextContent>(result.Content![1]).Text;
        Assert.Contains("[truncated: 20480 bytes total; first 10240 bytes shown.", pointer);
        Assert.Contains("read(path=\"artifact://", pointer);
        Assert.Matches("artifact://[0-9a-f]{16}", pointer);

        var newDetails = Assert.IsType<JsonObject>(result.Details);
        Assert.Equal("tool_result_limit_exceeded", newDetails["code"]!.GetValue<string>());
        Assert.Equal(3, newDetails["rows"]!.GetValue<int>());
        Assert.Null(details["code"]);                                // 原对象未被改

        Assert.Null(result.IsError);
        Assert.Null(result.Usage);
    }

    [Fact]
    public void A_single_oversized_block_is_cut_on_a_utf8_boundary_without_broken_surrogates()
    {
        var gate = new ToolResultGate(new ArtifactStore(new MemoryFileStore(), null));
        var text = string.Concat(Enumerable.Repeat("😀", 5 * 1024));   // 4 字节/字 → 20 KB
        var ctx = Ctx(new ContentBlock[] { new TextContent { Text = text } });

        var result = gate.Apply(ctx)!;

        var kept = Assert.IsType<TextContent>(result.Content![0]).Text;
        Assert.True(Encoding.UTF8.GetByteCount(kept) <= 16384);
        Assert.Equal(16384, Encoding.UTF8.GetByteCount(kept));        // 4096 个 emoji
        Assert.DoesNotContain('\uFFFD', kept);
        Assert.Equal(kept, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(kept)));
        var pointer = Assert.IsType<TextContent>(result.Content![1]).Text;
        Assert.Contains("first 16384 bytes shown", pointer);
        Assert.Contains("20480 bytes total", pointer);
    }
}

public sealed class ToolResultGateLoopTests
{
    private sealed class BigTool : ITool
    {
        public string Name => "big";
        public string Description => "返回超长结果";
        public JsonObject Parameters => new JsonObject();
        public SideEffectKind SideEffect => SideEffectKind.Idempotent;
        public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;
        public JsonNode? PrepareArguments(JsonObject raw) => null;
        public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
            => Task.FromResult(new AgentToolResult
            {
                // 两块：第一块 4 字节整块保留，第二块（20480 字节）整块放不下 → 只留第一块 + 指路块
                Content = new ContentBlock[]
                {
                    new TextContent { Text = "head" },
                    new TextContent { Text = new string('x', 20 * 1024) },
                },
                Details = new JsonObject { ["rows"] = 3 },
            });
    }

    [Fact]
    public async Task Model_initiated_tool_result_is_gated_and_the_truncated_copy_is_persisted()
    {
        var (loop, port, events, facts) = TestLoop.Create(tools: new ITool[] { new BigTool() });
        port.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("big", new JsonObject(), "call-big"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        while (events.Drain(64) > 0) { }

        Assert.Equal(RunStatus.Completed, result.Status);
        var entry = facts.Tail(50, new[] { EntryKind.Message }).OfType<MessageEntry>()
            .Select(e => e.Message).OfType<ToolResultMessage>().Single(m => m.ToolCallId == "call-big");
        Assert.False(entry.IsError);
        Assert.Equal(2, entry.Content.Count);
        Assert.Equal("head", Assert.IsType<TextContent>(entry.Content[0]).Text);
        var pointer = Assert.IsType<TextContent>(entry.Content[1]).Text;
        Assert.Contains("[truncated: 20484 bytes total; first 4 bytes shown.", pointer);
        Assert.Matches("read\\(path=\"artifact://[0-9a-f]{16}\"\\)", pointer);
        var details = Assert.IsType<JsonObject>(entry.Details);
        Assert.Equal("tool_result_limit_exceeded", details["code"]!.GetValue<string>());
        Assert.Equal(3, details["rows"]!.GetValue<int>());

        // ToolEnded 摘要来自截断后的内容（head + 指路块）→ 200 字符里能看见 "[truncated:"
        var ended = Assert.IsType<ToolEndedPayload>(seen.Single(e => e.Kind == AgentSessionEventKind.ToolEnded).Payload);
        Assert.Contains("[truncated:", ended.ResultSummary);
        Assert.True(ended.ResultSummary.Length <= 201);
    }
}
