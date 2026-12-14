using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Host;
using Xunit;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>Facts 的接线面：导出（spec §4.8）。Task 5 起 <c>SessionFacts</c> 的懒创建 / 两个队列也加在这个文件里。</summary>
/// <remarks>
/// <para><b>为什么从"线"开始</b>：序列化 / 存储 / 索引三层各有专门的测试文件（<c>FactSerializationTests</c> / <c>FactIndexTests</c>），
/// 本文件只测"接起来之后行为对不对"——导出是第一条这样的线（Task 5 是第二条）。</para>
/// <para><b>一律用真实实现</b>（<see cref="MemoryFileStore"/> + <see cref="JsonlSessionStore"/> + <see cref="EntryIndex"/>）：
/// 导出测的是"写出去的那份文件长什么样"，mock 掉任何一层，断言就退化成"我把参数传下去了"。</para>
/// </remarks>
public class FactWiringTests
{
    private const string SessionPath = "World_w1/sessions/yaolao_chat.jsonl";

    // header 自己 new（Task 4 早于 Task 5）：它是 public record + init 属性，不经过任何工厂。
    private static SessionHeader Header() => new SessionHeader
    {
        Version = 1,
        Id = "8f3a7c21",
        WorldId = "w1",
        Key = "yaolao/chat",
        CreatedAtUtcTicks = 1764000000000L,
    };

    // —— 三个小工厂：只填断言关心的字段（Id / ParentId / 正文 / 时间），与 FactIndexTests 同口径 ——

    private static MessageEntry User(string id, string? parentId, string text, long timestamp)
        => new MessageEntry
        {
            Id = id,
            ParentId = parentId,
            TimestampUtcTicks = timestamp,
            Message = new UserMessage { Content = MessageContent.From(text), Timestamp = timestamp },
        };

    private static MessageEntry Assistant(string id, string? parentId, long timestamp)
        => new MessageEntry
        {
            Id = id,
            ParentId = parentId,
            TimestampUtcTicks = timestamp,
            Message = new AssistantMessage
            {
                Content = new ContentBlock[] { new TextContent { Text = "嗯" } },
                Api = "test",
                Provider = "test",
                Model = "test",
                Usage = new Usage(),
                StopReason = StopReason.Stop,
                Timestamp = timestamp,
            },
        };

    /// <summary>导出 = header + 当前分支。<b>被放弃的两条（u2 / a2）一条都不许进文件。</b></summary>
    [Fact]
    public async Task Export_writes_header_plus_the_current_branch_only()
    {
        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, SessionPath);

        // 文件顺序（= append 顺序）：u1 → a1 → u2 → a2 → u3。
        // u2 与 a2 是 u1 之后分叉、又被放弃的一条线，不在当前分支上；leaf 是最后一条 u3。
        var entries = new List<SessionEntry>
        {
            User("u1", null, "药老，在吗？", 1),
            Assistant("a1", "u1", 2),
            User("u2", "u1", "被放弃的提问", 3),
            Assistant("a2", "u2", 4),
            User("u3", "a1", "那丹药呢？", 5),
        };
        var index = new EntryIndex(entries);

        const string target = "World_w1/sessions/yaolao_chat-export.jsonl";
        var path = await JsonlExporter.ExportAsync(files, store, index, Header(), target, CancellationToken.None);

        Assert.Equal(target, path);
        var text = await files.ReadAllTextAsync(path, CancellationToken.None);
        Assert.NotNull(text);

        // 每行都以 \n 结尾（含末行），且没有空行——"行数"才是干净的 1 + Path.Count
        Assert.EndsWith("\n", text);
        Assert.DoesNotContain("\n\n", text);
        var lines = text.TrimEnd('\n').Split('\n');

        // 5 条 entry 里只有 3 条在当前分支上，再加 header 那行
        Assert.Equal(1 + index.Path.Count, lines.Length);
        Assert.Equal(4, lines.Length);

        // 第 1 行是文件头，其余是这一条分支上的 message
        Assert.Contains("\"type\":\"session\"", lines[0]);
        for (var i = 1; i < lines.Length; i++) Assert.Contains("\"type\":\"message\"", lines[i]);

        // 顺序是 Path 的 root→leaf（u1 → a1 → u3），不是文件顺序（u1 a1 u2 a2 u3），也不是反过来。
        // 反过来写的话第一行就不是 header 了，读回来整份判坏——所以这条顺序断言是"再 Reverse 一次"的守卫。
        var branchIds = new[] { "u1", "a1", "u3" };
        for (var i = 0; i < branchIds.Length; i++)
            Assert.Contains("\"id\":\"" + branchIds[i] + "\"", lines[i + 1]);

        // 被放弃的两条：id 与正文都不在里面（正文是最硬的证据——id 短，可能被别处的字面量偶然包含）
        foreach (var abandoned in new[] { "u2", "a2", "被放弃的提问" })
            Assert.DoesNotContain(abandoned, text);
    }

    /// <summary>默认路径是<b>相对路径</b>，且目录来自 <c>Location</c>、文件名里的 key 被 sanitize。</summary>
    [Fact]
    public async Task Export_returns_a_relative_path_not_an_absolute_one()
    {
        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, SessionPath);
        var index = new EntryIndex(new SessionEntry[] { User("u1", null, "药老，在吗？", 1) });

        var path = await JsonlExporter.ExportAsync(files, store, index, Header(), null, CancellationToken.None);

        // "相对"的三条判据：没有盘符冒号、不以 '/' 开头、分隔符只用 '/'（IFileStore 的口径，也是 Location 的口径）
        Assert.DoesNotContain(":", path);
        Assert.False(path.StartsWith("/", StringComparison.Ordinal));
        Assert.DoesNotContain("\\", path);

        // 目录来自 Location（World_w1/sessions）+ <sanitized-key>-export-<unixms>.jsonl。
        // key 是 "yaolao/chat"：'/' 不替成 '_' 的话会落到 sessions/yaolao/chat-export-….jsonl 这个多出来的子目录里。
        Assert.StartsWith("World_w1/sessions/yaolao_chat-export-", path);
        Assert.EndsWith(".jsonl", path);

        // 真的写出去了（不是只算了个名字）
        Assert.True(await files.ExistsAsync(path, CancellationToken.None));

        // 没有物理位置的 store（内存实现）**必须抛**，不许 fallback 到某个玩家想不到的路径。
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            JsonlExporter.ExportAsync(files, new PhysicalPathlessStore(), index, Header(), null, CancellationToken.None));
        Assert.Contains("outputPath", ex.Message);
    }

    /// <summary>没有物理位置的 <see cref="ISessionStore"/>（内存实现的样子）：导出只读它的 <see cref="Location"/>。</summary>
    private sealed class PhysicalPathlessStore : ISessionStore
    {
        public string? Location => null;

        public bool Exists => false;

        // 导出不该碰这些成员：碰了说明它在读会话内容而不是走 index.Path，这里直接炸掉暴露出来。
        public Task AppendAsync(FileEntry entry, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<FileEntry>> ReadAllAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task FlushAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task DeleteAsync(CancellationToken ct) => throw new NotSupportedException();
    }
}
