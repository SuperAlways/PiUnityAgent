using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;
using Xunit;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>串行合集：<see cref="SessionRotation"/> 的阈值是进程级 <c>internal static</c> 字段（测试会临时改小，finally 还原）。</summary>
[CollectionDefinition("SessionRotationSerial", DisableParallelization = true)]
public sealed class SessionRotationSerialCollection
{
}

/// <summary>P6 Task 16：会话轮转（T28 / T28b / T29 / T30）——真磁盘 <see cref="DiskFileStore"/> + 真 <see cref="JsonlSessionStore"/>。</summary>
[Collection("SessionRotationSerial")]
public sealed class SessionRotationTests
{
    private const string SessionRel = "World_w1/sessions/k.jsonl";
    private const string SessionsDir = "World_w1/sessions";

    // 与 SessionFactsOrderingTests 同口径：只填正文，Id / ParentId / 时间由 AppendAsync 盖章。
    private static MessageEntry User(string text)
        => new MessageEntry { Message = new UserMessage { Content = MessageContent.From(text), Timestamp = 1 } };

    private static string MainPath(TempWorkspace ws)
        => Path.Combine(ws.Root, "World_w1", "sessions", "k.jsonl");

    private static string ArchivePath(TempWorkspace ws, int n)
        => Path.Combine(ws.Root, "World_w1", "sessions", "k." + n + ".archive.jsonl");

    // 按 \n 切行、去掉末尾空行（落盘行尾只有 \n）。
    private static string[] Lines(string text)
        => text.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>T28：连续轮转——先归档并校验，再删主档，重置为新段；之后追加会写出新 header 的新主档。</summary>
    [Fact]
    public async Task rotation_archives_verifies_and_switches_to_a_fresh_segment()
    {
        var ct = CancellationToken.None;
        using var ws = new TempWorkspace();
        var files = new DiskFileStore(ws.Root);
        var store = new JsonlSessionStore(files, SessionRel);
        var facts = SessionFacts.Create(store, "w1", "k", files);

        var body = new string('x', 2000);
        await facts.AppendAsync(User("u1:" + body), ct);
        await facts.AppendAsync(User("u2:" + body), ct);
        await facts.AppendAsync(User("u3:" + body), ct);
        await facts.FlushAsync(ct);

        var mainPath = MainPath(ws);
        Assert.True(File.Exists(mainPath));
        var originalLines = Lines(File.ReadAllText(mainPath));
        Assert.True(new FileInfo(mainPath).Length > 4096);
        var oldSessionId = facts.SessionId;

        var rotated = await SessionRotation.RotateIfNeededAsync(ws.Root, files, facts, 4096, ct);

        Assert.True(rotated);
        var archivePath = ArchivePath(ws, 1);
        Assert.True(File.Exists(archivePath));
        var archiveLines = Lines(File.ReadAllText(archivePath));
        Assert.Equal(originalLines.Length, archiveLines.Length);
        Assert.Contains("\"type\":\"session\"", archiveLines[0]);
        var archivedHeader = Assert.IsType<SessionHeader>(EntrySerializer.TryDeserialize(archiveLines[0], out _));
        Assert.Equal(oldSessionId, archivedHeader.Id);

        Assert.False(File.Exists(mainPath));            // 主档已删（还没新写）
        Assert.False(store.Exists);                     // store 的「在不在」语义也回到 false
        Assert.NotEqual(oldSessionId, facts.SessionId);
        Assert.Empty(facts.Index.Path);
        Assert.Null(facts.Index.LeafId);

        var fresh = await facts.AppendAsync(User("新消息1"), ct);
        await facts.FlushAsync(ct);

        Assert.True(File.Exists(mainPath));
        var newLines = Lines(File.ReadAllText(mainPath));
        Assert.Equal(2, newLines.Length);               // 新 header + 这一条
        var newHeader = Assert.IsType<SessionHeader>(EntrySerializer.TryDeserialize(newLines[0], out _));
        Assert.NotEqual(oldSessionId, newHeader.Id);
        Assert.Equal(facts.SessionId, newHeader.Id);
        Assert.Equal(new[] { fresh.Id }, facts.Index.Path.Select(e => e.Id).ToArray());
    }

    /// <summary>T28（校验失败路径）：写归档后读回不一致 → 返回 false、删残留归档、主文件一个字节不变。</summary>
    [Fact]
    public async Task rotation_keeps_main_file_intact_and_removes_archive_when_verification_fails()
    {
        var ct = CancellationToken.None;
        using var ws = new TempWorkspace();
        var files = new DiskFileStore(ws.Root);
        var corrupt = new CorruptingFileStore(ws.Root);
        var store = new JsonlSessionStore(files, SessionRel);
        var facts = SessionFacts.Create(store, "w1", "k", files);

        await facts.AppendAsync(User("u1"), ct);
        await facts.AppendAsync(User("u2"), ct);
        await facts.FlushAsync(ct);

        var mainPath = MainPath(ws);
        var before = File.ReadAllText(mainPath);
        var sessionBefore = facts.SessionId;

        var rotated = await SessionRotation.RotateIfNeededAsync(ws.Root, corrupt, facts, 1, ct);

        Assert.False(rotated);
        Assert.True(File.Exists(mainPath));
        Assert.Equal(before, File.ReadAllText(mainPath));            // 主文件内容原样
        Assert.Equal(sessionBefore, facts.SessionId);                // 没有换段
        Assert.Empty(await files.ListFilesAsync(SessionsDir, "k.*.archive.jsonl", ct));   // 无残留归档

        // 轮转失败记诊断（spec §4.12）：文案带失败原因，且不含会话正文。
        var failure = Assert.Single(facts.Diagnostics, d => d.Message.Contains("会话轮转失败"));
        Assert.Contains("校验失败", failure.Message);
        Assert.DoesNotContain("u1", failure.Message);
        Assert.DoesNotContain("u2", failure.Message);
    }

    /// <summary>T28（阈值不触发）：<c>&lt;= threshold</c> 不轮转、不产生归档。</summary>
    [Fact]
    public async Task rotation_does_not_trigger_when_file_is_at_or_below_threshold()
    {
        var ct = CancellationToken.None;
        using var ws = new TempWorkspace();
        var files = new DiskFileStore(ws.Root);
        var store = new JsonlSessionStore(files, SessionRel);
        var facts = SessionFacts.Create(store, "w1", "k", files);

        await facts.AppendAsync(User("small"), ct);
        await facts.FlushAsync(ct);

        var mainPath = MainPath(ws);
        var length = new FileInfo(mainPath).Length;
        Assert.True(length < 4096);

        Assert.False(await SessionRotation.RotateIfNeededAsync(ws.Root, files, facts, 4096, ct));
        Assert.False(await SessionRotation.RotateIfNeededAsync(ws.Root, files, facts, length, ct));   // 恰好等于：<= 不轮转
        Assert.True(File.Exists(mainPath));
        Assert.Empty(await files.ListFilesAsync(SessionsDir, "k.*.archive.jsonl", ct));

        Assert.True(await SessionRotation.RotateIfNeededAsync(ws.Root, files, facts, length - 1, ct));
        Assert.True(File.Exists(ArchivePath(ws, 1)));
    }

    /// <summary>T28b：<see cref="SessionHost"/> 打开已有会话时触发轮转（不改静态阈值——真 32 MB 文件）。</summary>
    [Fact]
    public async Task session_host_rotates_existing_session_on_open()
    {
        var ct = CancellationToken.None;
        using var ws = new TempWorkspace();
        var files = new DiskFileStore(ws.Root);
        const string oldHeaderId = "0123abcd";

        var header = new SessionHeader
        {
            Version = 1,
            Id = oldHeaderId,
            WorldId = "w1",
            Key = "k",
            CreatedAtUtcTicks = 1764000000000L,
        };
        var big = new CustomEntry
        {
            Id = "aaaaaaaa",
            ParentId = oldHeaderId,
            CustomType = "p6.big",
            Data = new string('x', 33 * 1024 * 1024),
        };
        await files.AppendLineAsync(SessionRel, EntrySerializer.Serialize(header), ct);
        await files.AppendLineAsync(SessionRel, EntrySerializer.Serialize(big), ct);

        var host = new TestHost(files: files, workspaceRoot: ws.Root);
        await using var sh = new SessionHost(host, new PiSettings(), "w1");
        var session = await sh.GetOrCreateSessionAsync(
            "k", new AgentSessionOptions("k", "", Array.Empty<ITool>()), ct);

        var archivePath = ArchivePath(ws, 1);
        Assert.True(File.Exists(archivePath));

        var concrete = Assert.IsType<AgentSession>(session);
        Assert.NotEqual(oldHeaderId, concrete.Facts.SessionId);
        Assert.Empty(concrete.Facts.Index.Path);       // 新一段
        Assert.False(File.Exists(MainPath(ws)));       // 主档已删、尚未写新段

        var archiveLines = Lines(File.ReadAllText(archivePath));
        var archivedHeader = Assert.IsType<SessionHeader>(EntrySerializer.TryDeserialize(archiveLines[0], out _));
        Assert.Equal(oldHeaderId, archivedHeader.Id);
    }

    /// <summary>T28c：已 live 的会话再次 <see cref="SessionHost.GetOrCreateSessionAsync"/> 直接返回同一对象，不再轮转。</summary>
    [Fact]
    public async Task already_live_session_is_returned_without_rotating_again()
    {
        var ct = CancellationToken.None;
        using var ws = new TempWorkspace();
        var files = new DiskFileStore(ws.Root);
        const string oldHeaderId = "0123abcd";

        var header = new SessionHeader
        {
            Version = 1,
            Id = oldHeaderId,
            WorldId = "w1",
            Key = "k",
            CreatedAtUtcTicks = 1764000000000L,
        };
        var big = new CustomEntry
        {
            Id = "aaaaaaaa",
            ParentId = oldHeaderId,
            CustomType = "p6.big",
            Data = new string('x', 33 * 1024 * 1024),
        };
        await files.AppendLineAsync(SessionRel, EntrySerializer.Serialize(header), ct);
        await files.AppendLineAsync(SessionRel, EntrySerializer.Serialize(big), ct);

        var host = new TestHost(files: files, workspaceRoot: ws.Root);
        await using var sh = new SessionHost(host, new PiSettings(), "w1");
        var options = new AgentSessionOptions("k", "", Array.Empty<ITool>());
        var session = await sh.GetOrCreateSessionAsync("k", options, ct);
        Assert.True(File.Exists(ArchivePath(ws, 1)));

        var concrete = Assert.IsType<AgentSession>(session);
        var sessionId = concrete.Facts.SessionId;

        // 再写一条超过阈值的大消息并落盘：主档再次 >32 MB（修复前第二次 GetOrCreate 会把它又轮转掉）。
        await concrete.Facts.AppendAsync(User(new string('y', 33 * 1024 * 1024)), ct);
        await concrete.Facts.FlushAsync(ct);
        Assert.True(File.Exists(MainPath(ws)));
        Assert.True(new FileInfo(MainPath(ws)).Length > SessionRotation.RotationThresholdBytes);

        var again = await sh.GetOrCreateSessionAsync("k", options, ct);

        Assert.Same(session, again);
        Assert.Equal(sessionId, concrete.Facts.SessionId);
        Assert.True(File.Exists(MainPath(ws)));
        Assert.False(File.Exists(ArchivePath(ws, 2)));
    }

    /// <summary>T29：历史分页先主档后归档（旧→新 = k.1 → … → k.n → 主档；Backward 反向翻）。</summary>
    [Fact]
    public async Task history_pages_main_branch_first_then_archives_newest_to_oldest()
    {
        var ct = CancellationToken.None;
        using var ws = new TempWorkspace();
        var files = new DiskFileStore(ws.Root);
        var store = new JsonlSessionStore(files, SessionRel);
        var facts = SessionFacts.Create(store, "w1", "k", files);

        var u1 = await facts.AppendAsync(User("u1"), ct);
        var u2 = await facts.AppendAsync(User("u2"), ct);
        var u3 = await facts.AppendAsync(User("u3"), ct);
        var u4 = await facts.AppendAsync(User("u4"), ct);
        await facts.FlushAsync(ct);

        Assert.True(await SessionRotation.RotateIfNeededAsync(ws.Root, files, facts, 1, ct));

        // 空主档（刚轮转、还没写新消息）：Backward 首页直接读最新归档（k.1：u1..u4）
        var onEmptyMain = await facts.HistoryAsync(new HistoryQuery(Limit: 2), ct);
        Assert.Equal(new[] { u3.Id, u4.Id }, onEmptyMain.Items.Select(e => e.Id).ToArray());
        Assert.True(onEmptyMain.HasMore);
        Assert.Equal(u3.Id, onEmptyMain.NextCursor);

        var u5 = await facts.AppendAsync(User("u5"), ct);
        var u6 = await facts.AppendAsync(User("u6"), ct);
        await facts.FlushAsync(ct);

        // 第 1 页：主档末尾 [u5, u6]
        var page1 = await facts.HistoryAsync(new HistoryQuery(Limit: 2), ct);
        Assert.Equal(new[] { u5.Id, u6.Id }, page1.Items.Select(e => e.Id).ToArray());
        Assert.True(page1.HasMore);
        Assert.Equal(u5.Id, page1.NextCursor);

        // 第 2 页（游标 = u5）：跨到归档 1 的尾部 [u3, u4]
        var page2 = await facts.HistoryAsync(new HistoryQuery(Cursor: u5.Id, Limit: 2), ct);
        Assert.Equal(new[] { u3.Id, u4.Id }, page2.Items.Select(e => e.Id).ToArray());
        Assert.True(page2.HasMore);
        Assert.Equal(u3.Id, page2.NextCursor);

        // 第 3 页（游标 = u3，游标在归档中）：[u1, u2]，到底
        var page3 = await facts.HistoryAsync(new HistoryQuery(Cursor: u3.Id, Limit: 2), ct);
        Assert.Equal(new[] { u1.Id, u2.Id }, page3.Items.Select(e => e.Id).ToArray());
        Assert.False(page3.HasMore);
        Assert.Null(page3.NextCursor);

        var merged = page3.Items.Concat(page2.Items).Concat(page1.Items).Select(e => e.Id).ToArray();
        Assert.Equal(new[] { u1.Id, u2.Id, u3.Id, u4.Id, u5.Id, u6.Id }, merged);

        // Forward 从最旧归档根端开始跨段翻：归档 1 → 主档
        var forward1 = await facts.HistoryAsync(
            new HistoryQuery(Limit: 2, Direction: HistoryDirection.Forward), ct);
        Assert.Equal(new[] { u1.Id, u2.Id }, forward1.Items.Select(e => e.Id).ToArray());
        Assert.True(forward1.HasMore);
        Assert.Equal(u2.Id, forward1.NextCursor);

        var forward2 = await facts.HistoryAsync(
            new HistoryQuery(Cursor: u2.Id, Limit: 2, Direction: HistoryDirection.Forward), ct);
        Assert.Equal(new[] { u3.Id, u4.Id }, forward2.Items.Select(e => e.Id).ToArray());
        Assert.True(forward2.HasMore);
        Assert.Equal(u4.Id, forward2.NextCursor);

        var forward3 = await facts.HistoryAsync(
            new HistoryQuery(Cursor: u4.Id, Limit: 2, Direction: HistoryDirection.Forward), ct);
        Assert.Equal(new[] { u5.Id, u6.Id }, forward3.Items.Select(e => e.Id).ToArray());
        Assert.False(forward3.HasMore);
        Assert.Null(forward3.NextCursor);

        // 游标既不在主档也不在归档：明确抛 ArgumentException
        await Assert.ThrowsAsync<ArgumentException>(
            () => facts.HistoryAsync(new HistoryQuery(Cursor: "deadbeef", Limit: 2), ct));

        // 多次归档：再轮转一次（u5,u6 归档到 k.2）→ Backward 从 2 号归档翻到 1 号归档
        Assert.True(await SessionRotation.RotateIfNeededAsync(ws.Root, files, facts, 1, ct));
        Assert.True(File.Exists(ArchivePath(ws, 2)));

        var second1 = await facts.HistoryAsync(new HistoryQuery(Limit: 2), ct);
        Assert.Equal(new[] { u5.Id, u6.Id }, second1.Items.Select(e => e.Id).ToArray());
        Assert.True(second1.HasMore);
        Assert.Equal(u5.Id, second1.NextCursor);

        var second2 = await facts.HistoryAsync(new HistoryQuery(Cursor: u5.Id, Limit: 2), ct);
        Assert.Equal(new[] { u3.Id, u4.Id }, second2.Items.Select(e => e.Id).ToArray());
        Assert.True(second2.HasMore);
        Assert.Equal(u3.Id, second2.NextCursor);

        var second3 = await facts.HistoryAsync(new HistoryQuery(Cursor: u3.Id, Limit: 2), ct);
        Assert.Equal(new[] { u1.Id, u2.Id }, second3.Items.Select(e => e.Id).ToArray());
        Assert.False(second3.HasMore);
        Assert.Null(second3.NextCursor);
    }

    /// <summary>T30：&gt; WarnThresholdBytes 时健康 Detail 与诊断各带一条 Warning 片段，Verdict / Issue 不变。</summary>
    [Fact]
    public async Task over_64mb_session_file_warns_in_health_and_diagnostics_without_changing_verdict()
    {
        var ct = CancellationToken.None;
        SessionRotation.WarnThresholdBytes = 64;   // 字节（小阈值注入）
        try
        {
            using var ws = new TempWorkspace();
            var files = new DiskFileStore(ws.Root);
            var store = new JsonlSessionStore(files, SessionRel);
            var setupFacts = SessionFacts.Create(store, "w1", "k", files);
            await setupFacts.AppendAsync(User(new string('x', 200)), ct);
            await setupFacts.FlushAsync(ct);
            Assert.True(new FileInfo(MainPath(ws)).Length > 64);

            var host = new TestHost(files: files, workspaceRoot: ws.Root);
            await using var sh = new SessionHost(host, new PiSettings(), "w1");
            var session = await sh.GetOrCreateSessionAsync(
                "k", new AgentSessionOptions("k", "sys", Array.Empty<ITool>()), ct);

            var report = await session.GetHealthAsync(ct);
            Assert.Equal(HealthVerdict.Healthy, report.Verdict);
            Assert.Equal(HealthIssue.None, report.Issue);
            Assert.NotNull(report.Detail);
            Assert.Contains("session file is ", report.Detail);
            Assert.Contains("(exceeds 64 MB; rotation pending)", report.Detail);

            var diagnostics = await session.BuildDiagnosticsAsync(ct);
            Assert.Contains(diagnostics.ResourceDiagnostics, x =>
                x.Severity == DiagnosticSeverity.Warning
                && x.Message.Contains("(exceeds 64 MB; rotation pending)"));
        }
        finally
        {
            SessionRotation.WarnThresholdBytes = 64L * 1024 * 1024;
        }
    }

    /// <summary>包装 <see cref="DiskFileStore"/>：写 <c>.archive.jsonl</c> 时少写最后一行（模拟归档落盘不完整）。</summary>
    private sealed class CorruptingFileStore : DiskFileStore
    {
        public CorruptingFileStore(string root)
            : base(root)
        {
        }

        public override Task WriteAllTextAsync(string relativePath, string content, CancellationToken ct)
        {
            if (relativePath.EndsWith(".archive.jsonl", StringComparison.Ordinal))
            {
                var trimmed = content.TrimEnd('\n');
                var lastNewline = trimmed.LastIndexOf('\n');
                content = lastNewline < 0 ? string.Empty : trimmed.Substring(0, lastNewline + 1);
            }

            return base.WriteAllTextAsync(relativePath, content, ct);
        }
    }
}
