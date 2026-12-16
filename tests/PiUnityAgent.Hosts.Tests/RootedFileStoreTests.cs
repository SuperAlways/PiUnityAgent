using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Facts;
using Xunit;

namespace PiUnityAgent.Hosts.Tests;

/// <summary><see cref="RootedFileStore"/> 的 T1–T4：读写 / 路径防线 / 同路径写串行 / 真磁盘 flush 与 JsonlSessionStore。</summary>
public class RootedFileStoreTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task T1_read_write_append_and_exists_semantics()
    {
        using var temp = new TempRoot();
        var store = new RootedFileStore(temp.Root);

        Assert.Equal(Path.GetFullPath(temp.Root), store.RootDirectory);

        // 不存在 → null（不抛）
        Assert.Null(await store.ReadAllTextAsync("missing.txt", Ct));

        // ExistsAsync 必须立即完成（JsonlSessionStore.Exists 同步等它）
        var missingTask = store.ExistsAsync("missing.txt", Ct);
        Assert.True(missingTask.IsCompletedSuccessfully);
        Assert.False(await missingTask);

        await store.AppendLineAsync("a/b.jsonl", "{\"n\":1}", Ct);
        await store.AppendLineAsync("a/b.jsonl", "{\"n\":2}", Ct);

        var lines = new List<string>();
        await foreach (var line in store.ReadLinesAsync("a/b.jsonl", Ct)) lines.Add(line);
        Assert.Equal(new[] { "{\"n\":1}", "{\"n\":2}" }, lines);

        var existsTask = store.ExistsAsync("a/b.jsonl", Ct);
        Assert.True(existsTask.IsCompletedSuccessfully);
        Assert.True(await existsTask);

        Assert.Equal("{\"n\":1}\n{\"n\":2}\n", await store.ReadAllTextAsync("a/b.jsonl", Ct));

        // 覆盖写：整份替换（按模式分开文件：整文件写与行追加不混用）
        await store.WriteAllTextAsync("cfg.json", "old", Ct);
        Assert.Equal("old", await store.ReadAllTextAsync("cfg.json", Ct));
        await store.WriteAllTextAsync("cfg.json", "new", Ct);
        Assert.Equal("new", await store.ReadAllTextAsync("cfg.json", Ct));

        // 追加写在另一个 JSONL 文件：读回两行（UTF-8 无 BOM）
        await store.AppendLineAsync("lines.jsonl", "first", Ct);
        await store.AppendLineAsync("lines.jsonl", "second", Ct);
        Assert.Equal("first\nsecond\n", await store.ReadAllTextAsync("lines.jsonl", Ct));

        var raw = File.ReadAllBytes(Path.Combine(temp.Root, "lines.jsonl"));
        Assert.False(raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF);
    }

    [Fact]
    public async Task T2_path_guards_reject_absolute_traversal_and_empty()
    {
        using var temp = new TempRoot();
        var store = new RootedFileStore(temp.Root);

        // 构造期防线
        Assert.Throws<ArgumentNullException>(() => new RootedFileStore(null!));
        Assert.Throws<ArgumentException>(() => new RootedFileStore(""));

        // null 入参：8 个成员一律 ArgumentNullException
        await AssertRejectsAllAsync<ArgumentNullException>(store, null!);

        // 绝对路径 / 盘符 / 穿越：8 个成员一律 ArgumentException
        await AssertRejectsAllAsync<ArgumentException>(store, "/abs/x");
        await AssertRejectsAllAsync<ArgumentException>(store, "\\abs\\x");
        await AssertRejectsAllAsync<ArgumentException>(store, "C:\\x");
        await AssertRejectsAllAsync<ArgumentException>(store, "C:rel");
        await AssertRejectsAllAsync<ArgumentException>(store, "../x");
        await AssertRejectsAllAsync<ArgumentException>(store, "a/../b");
        await AssertRejectsAllAsync<ArgumentException>(store, "a\\..\\b");

        // 空串：仅 ListFilesAsync 的 relativeDir 合法，其余 7 个成员拒绝
        await Assert.ThrowsAsync<ArgumentException>(() => store.ExistsAsync("", Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ReadAllTextAsync("", Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.AppendLineAsync("", "x", Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.FlushAsync("", Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.WriteAllTextAsync("", "x", Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.DeleteAsync("", Ct));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            await foreach (var _ in store.ReadLinesAsync("", Ct)) { }
        });

        // line / content 为 null → ArgumentNullException
        await Assert.ThrowsAsync<ArgumentNullException>(() => store.AppendLineAsync("v.txt", null!, Ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => store.WriteAllTextAsync("v.txt", null!, Ct));

        // 被拒的写没有留下任何文件 / 目录
        Assert.Empty(Directory.GetFileSystemEntries(temp.Root));

        // ListFilesAsync("", "*") 合法：只列直接子项、相对根、Ordinal 排序
        await store.AppendLineAsync("b.txt", "b", Ct);
        await store.AppendLineAsync("sub/c.txt", "c", Ct);
        await store.AppendLineAsync("a.txt", "a", Ct);

        Assert.Equal(new[] { "a.txt", "b.txt" }, await store.ListFilesAsync("", "*", Ct));
        Assert.Equal(new[] { "a.txt", "b.txt" }, await store.ListFilesAsync("", null!, Ct));
        Assert.Equal(new[] { "sub/c.txt" }, await store.ListFilesAsync("sub", "*.txt", Ct));

        // 不存在的目录 → 空列表（不抛、不创建目录）
        Assert.Empty(await store.ListFilesAsync("nope", "*", Ct));
        Assert.False(Directory.Exists(Path.Combine(temp.Root, "nope")));
    }

    [Fact]
    public async Task T3_same_path_writes_are_serialized_and_delete_is_idempotent()
    {
        using var temp = new TempRoot();
        var store = new RootedFileStore(temp.Root);

        const int N = 50;
        var appends = new Task[N];
        for (var i = 0; i < N; i++)
        {
            var index = i;
            appends[i] = Task.Run(() => store.AppendLineAsync("log.jsonl", "{\"i\":" + index + "}", Ct));
        }
        await Task.WhenAll(appends);

        var lines = new List<string>();
        await foreach (var line in store.ReadLinesAsync("log.jsonl", Ct)) lines.Add(line);
        Assert.Equal(N, lines.Count);

        var seen = new HashSet<int>();
        foreach (var line in lines)
        {
            var node = JsonNode.Parse(line);
            Assert.NotNull(node);
            seen.Add(node!["i"]!.GetValue<int>());
        }
        Assert.Equal(N, seen.Count);

        // 清掉 log.jsonl 后再看并发大文件写的终态（列表里只剩 big.json，无 .tmp- 残留）
        await store.DeleteAsync("log.jsonl", Ct);
        Assert.Empty(await store.ListFilesAsync("", "*", Ct));

        const int M = 10;
        var payloads = new string[M];
        for (var i = 0; i < M; i++)
            payloads[i] = "P" + i + ":" + new string((char)('a' + i), 9000) + ":END" + i;

        var writes = new Task[M];
        for (var i = 0; i < M; i++)
        {
            var payload = payloads[i];
            writes[i] = Task.Run(() => store.WriteAllTextAsync("big.json", payload, Ct));
        }
        await Task.WhenAll(writes);

        var final = await store.ReadAllTextAsync("big.json", Ct);
        Assert.NotNull(final);
        Assert.Contains(final!, payloads);
        Assert.Equal(new[] { "big.json" }, await store.ListFilesAsync("", "*", Ct));

        // DeleteAsync 幂等：不存在不抛；存在删后 Exists == false
        await store.DeleteAsync("missing.jsonl", Ct);
        await store.DeleteAsync("missing.jsonl", Ct);

        Assert.True(await store.ExistsAsync("big.json", Ct));
        await store.DeleteAsync("big.json", Ct);
        Assert.False(await store.ExistsAsync("big.json", Ct));
        await store.DeleteAsync("big.json", Ct);
        Assert.Null(await store.ReadAllTextAsync("big.json", Ct));
    }

    [Fact]
    public async Task T4_real_disk_flush_and_jsonl_store_critical_entries()
    {
        using var temp = new TempRoot();
        var store = new RootedFileStore(temp.Root);

        await store.AppendLineAsync("s.jsonl", "{\"ok\":true}", Ct);
        await store.FlushAsync("s.jsonl", Ct);

        // 独立句柄读到已落盘的行
        var onDisk = File.ReadAllText(Path.Combine(temp.Root, "s.jsonl"));
        Assert.Contains("{\"ok\":true}", onDisk);

        // 不存在 → no-op
        await store.FlushAsync("missing.jsonl", Ct);

        // JsonlSessionStore 经 RootedFileStore：关键条目追加后自己 FlushAsync（测试不手动调）
        var jsonl = new JsonlSessionStore(store, "sessions/k.jsonl");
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

        var contents = File.ReadAllText(Path.Combine(temp.Root, "sessions/k.jsonl"));
        Assert.Contains("\"tool_pending\"", contents);

        // 读回也一致（header + 关键条目）
        var roundTrip = await jsonl.ReadAllAsync(Ct);
        Assert.Equal(2, roundTrip.Count);
        Assert.IsType<SessionHeader>(roundTrip[0]);
        Assert.Equal("tool_pending", Assert.IsType<CustomEntry>(roundTrip[1]).CustomType);
    }

    private static async Task AssertRejectsAllAsync<TException>(RootedFileStore store, string bad)
        where TException : Exception
    {
        await Assert.ThrowsAsync<TException>(() => store.ExistsAsync(bad, Ct));
        await Assert.ThrowsAsync<TException>(() => store.ReadAllTextAsync(bad, Ct));
        await Assert.ThrowsAsync<TException>(() => store.AppendLineAsync(bad, "x", Ct));
        await Assert.ThrowsAsync<TException>(() => store.FlushAsync(bad, Ct));
        await Assert.ThrowsAsync<TException>(() => store.WriteAllTextAsync(bad, "x", Ct));
        await Assert.ThrowsAsync<TException>(() => store.ListFilesAsync(bad, "*", Ct));
        await Assert.ThrowsAsync<TException>(() => store.DeleteAsync(bad, Ct));
        await Assert.ThrowsAsync<TException>(async () =>
        {
            await foreach (var _ in store.ReadLinesAsync(bad, Ct)) { }
        });
    }

    private sealed class TempRoot : IDisposable
    {
        public TempRoot()
        {
            Root = Path.Combine(Path.GetTempPath(), "pua-hosts-", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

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
}
