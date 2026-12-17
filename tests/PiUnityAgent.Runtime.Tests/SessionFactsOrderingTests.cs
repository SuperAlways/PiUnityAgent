using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;
using Xunit;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>Task 14：<see cref="SessionFacts"/> 的一条有序写链（盖章序 = 链序 = 磁盘序）与 <see cref="EntryIndex.RemoveIfLeaf"/> 的失败回滚。</summary>
public class SessionFactsOrderingTests
{
    private const string SessionPath = "World_w1/sessions/k.jsonl";

    private static MessageEntry User(string text)
        => new MessageEntry { Message = new UserMessage { Content = MessageContent.From(text), Timestamp = 1 } };

    /// <summary>T31：并发 <see cref="SessionFacts.SetSessionName"/> × <see cref="SessionFacts.AppendAsync"/>——
    /// 重载之后每一条消息都还在当前分支上，顺序就是追加序；改名条目一条不丢。</summary>
    /// <remarks>写链上「盖章序 = 链序 = 磁盘序」的端到端回归：旧实现下并发改写与追加交错（或漏写 / 覆盖），
    /// 重载后会有消息掉出父链（D-282 的并发版）。</remarks>
    [Fact]
    public async Task concurrent_SetSessionName_and_AppendAsync_reload_keeps_every_message_on_the_path()
    {
        const int rounds = 50;

        for (var round = 0; round < rounds; round++)
        {
            var files = new MemoryFileStore();
            var store = new JsonlSessionStore(files, SessionPath);
            var wrapped = new YieldingStore(store);
            var facts = SessionFacts.Create(wrapped, "w1", "k", files);

            var u0 = await facts.AppendAsync(User("u0"), CancellationToken.None);

            var appendTask = Task.Run(async () =>
            {
                var ids = new List<string>(30);
                for (var i = 1; i <= 30; i++)
                {
                    var entry = await facts.AppendAsync(User("u" + i), CancellationToken.None);
                    ids.Add(entry.Id);
                }
                return ids;
            });

            for (var j = 0; j < 30; j++) facts.SetSessionName("n" + j);

            var appended = await appendTask;
            await facts.FlushAsync(CancellationToken.None);

            // 用底层 store 读回（不经过 YieldingStore），再装一份新的 SessionFacts 当"重载"。
            var reloaded = SessionFacts.Create(new JsonlSessionStore(files, SessionPath), "w1", "k", files);
            reloaded.LoadFrom(await store.ReadAllAsync(CancellationToken.None));

            var path = reloaded.Index.Path;
            Assert.Equal(31, path.OfType<MessageEntry>().Count());   // u0 + u1..u30

            var expected = new[] { u0.Id }.Concat(appended).ToArray();
            Assert.Equal(expected, path.OfType<MessageEntry>().Select(e => e.Id).ToArray());

            // Path 按 D-282 跳过 session_info，但不丢语义：改名条目照样都在文件/索引的 Tail 里。
            Assert.Equal(30, reloaded.Index.Tail(1000, new[] { EntryKind.SessionInfo }).Count);
        }
    }

    /// <summary>单条 <see cref="SessionFacts.AppendAsync"/> 落盘失败：刚盖的条目从索引里摘掉（<see cref="EntryIndex.RemoveIfLeaf"/>），
    /// leaf 退回它的父——直接钉回滚语义面。</summary>
    [Fact]
    public async Task single_failed_AppendAsync_rolls_back_leaf_and_removes_entry()
    {
        var files = new MemoryFileStore();
        var store = new FailingOnceStore(new JsonlSessionStore(files, SessionPath));
        var facts = SessionFacts.Create(store, "w1", "k", files);

        var first = await facts.AppendAsync(User("第一条"), CancellationToken.None);

        store.FailNextAppend = true;
        await Assert.ThrowsAsync<IOException>(
            () => facts.AppendAsync(User("被拒的提问"), CancellationToken.None));

        Assert.Equal(first.Id, facts.Index.LeafId);
        Assert.Single(facts.Tail(10, new[] { EntryKind.Message }));
    }

    /// <summary>包一层真实 store：每次 <see cref="AppendAsync"/> 先让出（<c>Task.Yield</c>），让写链的在飞窗口稳定出现；
    /// 其余成员原样转发。</summary>
    private sealed class YieldingStore : ISessionStore
    {
        private readonly ISessionStore _inner;

        internal YieldingStore(ISessionStore inner) => _inner = inner;

        public string? Location => _inner.Location;

        public bool Exists => _inner.Exists;

        public async Task AppendAsync(FileEntry entry, CancellationToken ct)
        {
            await Task.Yield();
            await _inner.AppendAsync(entry, ct).ConfigureAwait(false);
        }

        public Task<IReadOnlyList<FileEntry>> ReadAllAsync(CancellationToken ct) => _inner.ReadAllAsync(ct);

        public Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);

        public Task DeleteAsync(CancellationToken ct) => _inner.DeleteAsync(ct);
    }

    /// <summary>包一层真实 store：<see cref="FailNextAppend"/> 为真时下一次 <see cref="AppendAsync"/> 抛 <see cref="IOException"/>
    /// （只抛一次，随后自动复位）；每次写都先 <c>Task.Yield</c> 让在飞窗口出现。</summary>
    private sealed class FailingOnceStore : ISessionStore
    {
        private readonly ISessionStore _inner;

        internal FailingOnceStore(ISessionStore inner) => _inner = inner;

        internal volatile bool FailNextAppend;

        public string? Location => _inner.Location;

        public bool Exists => _inner.Exists;

        public async Task AppendAsync(FileEntry entry, CancellationToken ct)
        {
            await Task.Yield();
            if (FailNextAppend)
            {
                FailNextAppend = false;
                throw new IOException("测试注入的写失败");
            }

            await _inner.AppendAsync(entry, ct).ConfigureAwait(false);
        }

        public Task<IReadOnlyList<FileEntry>> ReadAllAsync(CancellationToken ct) => _inner.ReadAllAsync(ct);

        public Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);

        public Task DeleteAsync(CancellationToken ct) => _inner.DeleteAsync(ct);
    }
}
