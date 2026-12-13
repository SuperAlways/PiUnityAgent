using PiUnityAgent.Runtime.Host;

namespace PiUnityAgent.Runtime.Tests;

public sealed class TestHostTests
{
    [Fact]
    public async Task FileStore_appends_lines_without_losing_the_tail()
    {
        var fs = new MemoryFileStore();
        await fs.AppendLineAsync("W/a.jsonl", "{\"n\":1}", default);
        await fs.AppendLineAsync("W/a.jsonl", "{\"n\":2}", default);
        Assert.Equal(2, await CountLines(fs, "W/a.jsonl"));
    }

    [Fact]
    public async Task FileStore_reads_lines_back_in_order()
    {
        var fs = new MemoryFileStore();
        await fs.AppendLineAsync("W/a.jsonl", "one", default);
        await fs.AppendLineAsync("W/a.jsonl", "two", default);
        var lines = new List<string>();
        await foreach (var l in fs.ReadLinesAsync("W/a.jsonl", default)) lines.Add(l);
        Assert.Equal(new[] { "one", "two" }, lines);
    }

    [Fact]
    public async Task FileStore_write_is_atomic_and_overwrites()
    {
        var fs = new MemoryFileStore();
        await fs.WriteAllTextAsync("W/b.txt", "v1", default);
        await fs.WriteAllTextAsync("W/b.txt", "v2", default);
        Assert.Equal("v2", await fs.ReadAllTextAsync("W/b.txt", default));
    }

    [Fact]
    public async Task FileStore_lists_only_the_given_directory()
    {
        var fs = new MemoryFileStore();
        await fs.WriteAllTextAsync("W/a.jsonl", "x", default);
        await fs.WriteAllTextAsync("W2/a.jsonl", "x", default);
        var files = await fs.ListFilesAsync("W", "*", default);
        Assert.Equal(new[] { "a.jsonl" }, files);
    }

    [Fact]
    public async Task FakeTransport_returns_enqueued_responses_in_order_and_throws_when_empty()
    {
        var t = new FakeLlmTransport();
        var r1 = new FakeResponse(200, "a");
        t.Enqueue(r1);
        Assert.Same(r1, await t.SendAsync(MakeRequest(), null, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => t.SendAsync(MakeRequest(), null, default));
    }

    [Fact]
    public async Task MainThread_is_immediate_and_reports_true()
    {
        var mt = new ImmediateMainThread();
        Assert.True(mt.IsMainThread);
        Assert.Equal(7, await mt.InvokeAsync(() => Task.FromResult(7), default));
    }

    [Fact]
    public async Task SnapshotSource_returns_what_it_was_given()
    {
        var world = new object();
        Assert.Same(world, await new FixedSnapshotSource(world).CaptureAsync(default));
        Assert.Null(await new FixedSnapshotSource(null).CaptureAsync(default));
    }

    private static PiUnityAgent.Ai.Types.FetchRequest MakeRequest()
        => new("POST", "https://example.invalid", new(), ReadOnlyMemory<byte>.Empty);

    private static async Task<int> CountLines(IFileStore fs, string path)
    {
        var n = 0;
        await foreach (var _ in fs.ReadLinesAsync(path, default)) n++;
        return n;
    }
}
