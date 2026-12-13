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
        await fs.WriteAllTextAsync("W/sub/b.jsonl", "x", default);

        var files = await fs.ListFilesAsync("W", "*", default);
        Assert.Equal(new[] { "W/a.jsonl" }, files);      // 相对存档根（IPiUnityHost.cs 的接口注释）；子目录里的 b.jsonl 不出现（不递归）

        var nested = await fs.ListFilesAsync("W/sub", "*", default);
        Assert.Equal(new[] { "W/sub/b.jsonl" }, nested); // 逐层列：子目录本身列得出来，说明不是"把子目录名当文件"

        // 返回值可直接组合回其它成员——这正是"相对路径"而非"纯文件名"要保证的（P5.2 的 JsonlSessionStore 靠它）。
        Assert.Equal("x", await fs.ReadAllTextAsync(files[0], default));
    }

    // 28 §四 的路径穿越防线：拒绝必须是"抛"，不能归一后照写——照写就等于把文件写到存档根外面。
    [Fact]
    public async Task FileStore_rejects_path_traversal()
    {
        var fs = new MemoryFileStore();
        await Assert.ThrowsAsync<ArgumentException>(() => fs.AppendLineAsync("W/../escape.jsonl", "x", default));
        await Assert.ThrowsAsync<ArgumentException>(() => fs.WriteAllTextAsync("..\\escape.txt", "x", default));
        await Assert.ThrowsAsync<ArgumentException>(() => fs.ReadAllTextAsync("/abs.txt", default));
        await Assert.ThrowsAsync<ArgumentException>(() => fs.ExistsAsync("C:/abs.txt", default));
        Assert.Empty(fs.Snapshot());   // 被拒的写一个字节都没落下
    }

    // 一条路径只有一种写法：整文件写过再按行追加是混用（28 §四）；反方向是"整份替换"，不是混用。
    [Fact]
    public async Task FileStore_rejects_mixing_line_and_whole_file_modes()
    {
        var fs = new MemoryFileStore();
        await fs.WriteAllTextAsync("W/cfg.txt", "whole", default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fs.AppendLineAsync("W/cfg.txt", "line", default));

        await fs.AppendLineAsync("W/log.jsonl", "old", default);
        await fs.WriteAllTextAsync("W/log.jsonl", "new", default);
        var lines = new List<string>();
        await foreach (var l in fs.ReadLinesAsync("W/log.jsonl", default)) lines.Add(l);
        Assert.Equal(new[] { "new" }, lines);                              // 整份替换清掉了行缓冲
        Assert.Equal("new", await fs.ReadAllTextAsync("W/log.jsonl", default));
    }

    // Exists / Delete / Snapshot 三个成员此前零调用点：删除不幂等、快照是活视图而不是副本，都只有这里抓得到。
    [Fact]
    public async Task FileStore_exists_delete_and_snapshot_agree()
    {
        var fs = new MemoryFileStore();
        Assert.False(await fs.ExistsAsync("W/a.jsonl", default));

        await fs.AppendLineAsync("W/a.jsonl", "one", default);
        await fs.AppendLineAsync("W/a.jsonl", "two", default);
        await fs.WriteAllTextAsync("W/b.txt", "v", default);
        Assert.True(await fs.ExistsAsync("W/a.jsonl", default));
        Assert.True(await fs.ExistsAsync("W/b.txt", default));

        var snapshot = fs.Snapshot();
        Assert.Equal("one\ntwo", snapshot["W/a.jsonl"].TrimEnd('\n'));      // 尾随 \n 是 P5.2 的事，这里不钉死
        Assert.Equal("v", snapshot["W/b.txt"]);

        await fs.DeleteAsync("W/a.jsonl", default);
        await fs.DeleteAsync("W/a.jsonl", default);                        // 幂等：不存在不抛
        Assert.False(await fs.ExistsAsync("W/a.jsonl", default));
        Assert.Null(await fs.ReadAllTextAsync("W/a.jsonl", default));
        Assert.Contains("W/a.jsonl", snapshot);                            // 快照是副本，不随后续删除消失
    }

    [Fact]
    public async Task FakeTransport_returns_enqueued_responses_in_order_and_throws_when_empty()
    {
        var t = new FakeLlmTransport();
        var r1 = new FakeResponse(200, "a");
        var r2 = new FakeResponse(201, "b");
        t.Enqueue(r1);
        t.Enqueue(r2);
        Assert.Same(r1, await t.SendAsync(MakeRequest(), null, default));
        Assert.Same(r2, await t.SendAsync(MakeRequest(), null, default));
        using (var reader = new StreamReader(r2.Body))
            Assert.Equal("b", reader.ReadToEnd());     // 响应体真的是构造时给的文本，不是空流
        await Assert.ThrowsAsync<InvalidOperationException>(() => t.SendAsync(MakeRequest(), null, default));
    }

    [Fact]
    public async Task MainThread_is_immediate_and_reports_true()
    {
        var mt = new ImmediateMainThread();
        Assert.True(mt.IsMainThread);
        Assert.Equal(7, await mt.InvokeAsync(() => Task.FromResult(7), default));

        var ran = false;
        await mt.InvokeAsync(() => { ran = true; return Task.CompletedTask; }, default);   // 非泛型重载
        Assert.True(ran);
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
