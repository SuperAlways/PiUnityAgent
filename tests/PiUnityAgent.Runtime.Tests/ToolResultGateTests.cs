using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Agent;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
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
