using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Host.Assembly.BuiltinTools;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>P6 内置 <c>write</c> 工具的测试文件：<c>FileMutationQueue</c> / <c>WorkspaceQuota</c> 的机制直测 + <c>WriteTool</c> 的 T14–T18 与形状锁。</summary>
/// <remarks>真磁盘用 <see cref="TempWorkspace"/>：每个场景一份独立临时根，互不共享配额状态。</remarks>
public sealed class WriteToolTests
{
    // 门内等待上限：断言失败时也不让队列体永久挂住。
    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(5);

    // T17 机制：同 key FIFO 串行、不同 key 并行（门证明）、前一条失败不阻断后一条。
    [Fact]
    public async Task FileMutationQueue_serializes_same_path_and_runs_different_paths_in_parallel()
    {
        using var ws = new TempWorkspace();

        // —— 不同路径并行：两条各自在门内等放行；若队列用全局串行锁，第二条永不到达（超时后断言红）。
        var pathA = Path.Combine(ws.Root, "parallel-a.txt");
        var pathB = Path.Combine(ws.Root, "parallel-b.txt");
        var reachedA = NewSignal();
        var reachedB = NewSignal();
        var gateA = NewSignal();
        var gateB = NewSignal();

        var a = FileMutationQueue.RunAsync(pathA, async () =>
        {
            reachedA.TrySetResult(true);
            await Task.WhenAny(gateA.Task, Task.Delay(GateTimeout));
            return 1;
        });
        var b = FileMutationQueue.RunAsync(pathB, async () =>
        {
            reachedB.TrySetResult(true);
            await Task.WhenAny(gateB.Task, Task.Delay(GateTimeout));
            return 2;
        });

        await Task.WhenAll(
            Task.WhenAny(reachedA.Task, Task.Delay(2000)),
            Task.WhenAny(reachedB.Task, Task.Delay(2000)));
        var bothEntered = reachedA.Task.IsCompleted && reachedB.Task.IsCompleted;

        // 先放行再断言：断言失败时门内任务也不会空等到超时。
        gateA.TrySetResult(true);
        gateB.TrySetResult(true);
        Assert.Equal(1, await a);
        Assert.Equal(2, await b);
        Assert.True(bothEntered, "不同路径应并行进入队列体（不能共用一把全局串行锁）");

        // —— 同路径串行：队列体绝不同时活跃（峰值 == 1），完成顺序即入队顺序 1,2,3。
        var same = Path.Combine(ws.Root, "serial.txt");
        var active = 0;
        var maxActive = 0;
        var order = new List<int>();

        Task<int> Enqueue(int n) => FileMutationQueue.RunAsync(same, async () =>
        {
            var now = Interlocked.Increment(ref active);
            UpdateMax(ref maxActive, now);
            Assert.Equal(1, now); // 上一条未退完就进来 → 直接红
            await Task.Delay(10);
            order.Add(n);
            Interlocked.Decrement(ref active);
            return n;
        });

        var t1 = Enqueue(1);
        var t2 = Enqueue(2);
        var t3 = Enqueue(3);

        Assert.Equal(new[] { 1, 2, 3 }, await Task.WhenAll(t1, t2, t3));
        Assert.Equal(1, maxActive);
        Assert.Equal(new[] { 1, 2, 3 }, order);

        // —— 前一条失败不阻断后一条：第一次抛 InvalidOperationException，第二次仍执行并返回 42。
        var failing = Path.Combine(ws.Root, "fail.txt");
        var first = FileMutationQueue.RunAsync<int>(failing, async () =>
        {
            await Task.Yield();
            throw new InvalidOperationException("boom");
        });
        var boom = await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        Assert.Equal("boom", boom.Message);

        var ranSecond = false;
        var second = FileMutationQueue.RunAsync(failing, () =>
        {
            ranSecond = true;
            return Task.FromResult(42);
        });
        Assert.Equal(42, await second);
        Assert.True(ranSecond);
    }

    // T15 机制：单文件上限文案；覆盖不增条数；8 MB 预占共账 + 回滚；500 条上限；.tmp 不计。
    [Fact]
    public void WorkspaceQuota_lease_accounts_overwrite_and_rejects_over_limits()
    {
        // —— 单文件：64 KB 整通过；多 1 字节即拒（current = ceil(65537 / 1024) = 65）。
        Assert.Null(WorkspaceQuota.CheckSingleFile(64L * 1024));
        Assert.Equal(
            "quota exceeded: 64 KB per file (current 65 KB)",
            WorkspaceQuota.CheckSingleFile(64L * 1024 + 1));

        // —— 覆盖不增条数：a.md 已有 100 字节，覆盖写 200 字节 → 总量 200、条数仍 1。
        using (var ws = new TempWorkspace())
        {
            var root = Path.GetFullPath(ws.Root);
            var quota = WorkspaceQuota.For(root);
            Assert.Same(quota, WorkspaceQuota.For(root)); // 进程级缓存：同根同实例

            var a = Path.Combine(root, "a.md");
            File.WriteAllBytes(a, new byte[100]);

            var lease = quota.TryLease(a, 200, out var error);
            Assert.Null(error);
            Assert.NotNull(lease);
            Assert.Equal(200, lease!.TotalBytesAfter);
            Assert.Equal(1, lease.FileCountAfter);

            File.WriteAllBytes(a, new byte[200]); // 模拟落盘后 Commit：占用由磁盘扫描接棒
            lease.Commit();
            lease.Dispose(); // Commit 之后再 Dispose 是 no-op（不回滚后续预占）
        }

        // —— 预占共账：b 预占满 8 MB 未 Commit 时 c 的 1 字节被拒并报当前用量；回滚 b 后 c 可租。
        using (var ws = new TempWorkspace())
        {
            var root = Path.GetFullPath(ws.Root);
            var quota = WorkspaceQuota.For(root);
            var b = Path.Combine(root, "b.bin");
            var c = Path.Combine(root, "c.bin");

            const long eightMb = 8L * 1024 * 1024;
            var leaseB = quota.TryLease(b, eightMb, out var errorB);
            Assert.Null(errorB);
            Assert.NotNull(leaseB);
            Assert.Equal(eightMb, leaseB!.TotalBytesAfter);
            Assert.Equal(1, leaseB.FileCountAfter);

            var leaseC = quota.TryLease(c, 1, out var errorC);
            Assert.Null(leaseC);
            Assert.NotNull(errorC);
            Assert.StartsWith("quota exceeded: 8 MB total (current ", errorC);
            Assert.EndsWith(" MB, delete some under /work)", errorC);
            Assert.Equal("quota exceeded: 8 MB total (current 8.0 MB, delete some under /work)", errorC);

            leaseB.Dispose(); // 未 Commit → 回滚预占

            var leaseC2 = quota.TryLease(c, 1, out var errorC2);
            Assert.Null(errorC2);
            Assert.NotNull(leaseC2);
            Assert.Equal(1, leaseC2!.TotalBytesAfter);
            Assert.Equal(1, leaseC2.FileCountAfter);
            leaseC2.Dispose();
        }

        // —— 500 条：预建 499 个文件 → 第 500 个可租；第 500 个落盘 Commit 后第 501 个被拒。
        using (var ws = new TempWorkspace())
        {
            var root = Path.GetFullPath(ws.Root);
            var quota = WorkspaceQuota.For(root);
            for (var i = 0; i < 499; i++)
            {
                File.WriteAllText(Path.Combine(root, "f" + i.ToString("D3") + ".txt"), "x");
            }

            var file500 = Path.Combine(root, "file-500.txt");
            var lease = quota.TryLease(file500, 1, out var error);
            Assert.Null(error);
            Assert.NotNull(lease);
            Assert.Equal(500, lease!.TotalBytesAfter);
            Assert.Equal(500, lease.FileCountAfter);

            File.WriteAllText(file500, "x"); // 模拟 WriteTool：先落盘再 Commit
            lease.Commit();

            var file501 = Path.Combine(root, "file-501.txt");
            var rejected = quota.TryLease(file501, 1, out var error501);
            Assert.Null(rejected);
            Assert.Equal("quota exceeded: 500 files per session (current 500)", error501);
        }

        // —— .tmp 不计：放一个超过 8 MB 总量上限的 x.tmp，租约仍成功且读数不含它。
        using (var ws = new TempWorkspace())
        {
            var root = Path.GetFullPath(ws.Root);
            var quota = WorkspaceQuota.For(root);
            File.WriteAllBytes(Path.Combine(root, "x.tmp"), new byte[9 * 1024 * 1024]);

            var target = Path.Combine(root, "ok.md");
            var lease = quota.TryLease(target, 1, out var error);
            Assert.Null(error);
            Assert.NotNull(lease);
            Assert.Equal(1, lease!.TotalBytesAfter);
            Assert.Equal(1, lease.FileCountAfter);
            lease.Dispose();
        }
    }

    // T14：/work 下自动建目录写入并回报字节；/skills 拒写、/work 根与越界、缺 path / content。
    [Fact]
    public async Task write_creates_directories_under_work_and_reports_bytes()
    {
        using var ws = new TempWorkspace();
        var tool = CreateTool(ws);
        var work = WorkRoot(ws);

        var ok = await WriteAsync(tool, "/work/a/b.md", "hello");
        Assert.False(ok.IsError);
        Assert.Equal(
            "Wrote 5 bytes to /work/a/b.md (file: 1 KB / 64 KB, session: 1 KB / 8 MB, files: 1 / 500)",
            TextOf(ok));
        var full = Path.Combine(work, "a", "b.md");
        Assert.True(File.Exists(full));
        var written = File.ReadAllBytes(full);
        Assert.Equal(Encoding.UTF8.GetBytes("hello"), written);
        Assert.Equal((byte)'h', written[0]); // 无 BOM

        // 只允许 /work：/skills 与 /lore 拒写；/work 根（指不到具体文件）与越界写法给越界错。
        var skills = await WriteAsync(tool, "/skills/x.md", "x");
        Assert.True(skills.IsError);
        Assert.Equal("write is only allowed under /work", TextOf(skills));

        var lore = await WriteAsync(tool, "/lore/x.md", "x");
        Assert.True(lore.IsError);
        Assert.Equal("write is only allowed under /work", TextOf(lore));

        var workRoot = await WriteAsync(tool, "/work", "x");
        Assert.True(workRoot.IsError);
        Assert.Equal(WorkspacePathResolver.OutOfRootMessage, TextOf(workRoot));

        var escape = await WriteAsync(tool, "../../x", "x");
        Assert.True(escape.IsError);
        Assert.Equal(WorkspacePathResolver.OutOfRootMessage, TextOf(escape));

        var dotdot = await WriteAsync(tool, "work/x/../y", "x");
        Assert.True(dotdot.IsError);
        Assert.Equal(WorkspacePathResolver.OutOfRootMessage, TextOf(dotdot));

        // 缺参数：path / content 各自报必填。
        var noPath = await tool.ExecuteAsync(Invocation(null, "x"), null!, CancellationToken.None);
        Assert.True(noPath.IsError);
        Assert.Equal("path is required", TextOf(noPath));

        var noContent = await tool.ExecuteAsync(Invocation("/work/x.md", null), null!, CancellationToken.None);
        Assert.True(noContent.IsError);
        Assert.Equal("content is required", TextOf(noContent));
        Assert.False(File.Exists(Path.Combine(work, "x.md")));
    }

    // T15：三档配额中的单文件（64 KB）与条数（500）档走 tool 路径原样作为 Error 返回；8 MB 档由上面的直测覆盖。
    [Fact]
    public async Task write_enforces_three_quota_tiers_with_current_usage()
    {
        using var ws = new TempWorkspace();
        var tool = CreateTool(ws);
        var work = WorkRoot(ws);

        // 64 KB 档：70000 字节 → ceil(70000 / 1024) = 69 KB；未建文件。
        var tooBig = await WriteAsync(tool, "/work/big.md", new string('a', 70000));
        Assert.True(tooBig.IsError);
        Assert.Equal("quota exceeded: 64 KB per file (current 69 KB)", TextOf(tooBig));
        Assert.False(File.Exists(Path.Combine(work, "big.md")));

        // 500 条档：连续写 500 个文件到深层目录，第 501 个报当前 500。
        for (var i = 0; i < 500; i++)
        {
            var ok = await WriteAsync(tool, "/work/deep/a/b/f" + i.ToString("D3") + ".txt", "x");
            Assert.False(ok.IsError, "write #" + i + ": " + TextOf(ok));
        }

        var over = await WriteAsync(tool, "/work/deep/a/b/f500.txt", "x");
        Assert.True(over.IsError);
        Assert.Equal("quota exceeded: 500 files per session (current 500)", TextOf(over));
        Assert.False(File.Exists(Path.Combine(work, "deep", "a", "b", "f500.txt")));
    }

    // T16：覆盖写走原子替换、无 .tmp 残留；目标被独占锁定时 IOException 上抛（不吞），旧文件仍在、tmp 清理。
    [Fact]
    public async Task write_atomic_replace_and_failure_keeps_old_file_and_cleans_tmp()
    {
        using var ws = new TempWorkspace();
        var tool = CreateTool(ws);
        var work = WorkRoot(ws);

        // 覆盖已有文件：内容从 old 换成 new，目录无 .tmp 残留。
        var first = await WriteAsync(tool, "/work/a.md", "old");
        Assert.False(first.IsError, TextOf(first));
        var replaced = await WriteAsync(tool, "/work/a.md", "new");
        Assert.False(replaced.IsError, TextOf(replaced));
        Assert.Equal("new", File.ReadAllText(Path.Combine(work, "a.md"), Encoding.UTF8));
        Assert.Empty(Directory.GetFiles(work, "*.tmp"));

        // 失败：独占锁住目标文件 → File.Replace IOException 进降级 → File.Delete 也 IOException 上抛。
        var keep = await WriteAsync(tool, "/work/locked.md", "keep");
        Assert.False(keep.IsError, TextOf(keep));
        var locked = Path.Combine(work, "locked.md");
        using (var hold = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Assert.ThrowsAnyAsync<IOException>(
                () => tool.ExecuteAsync(Invocation("/work/locked.md", "changed"), null!, CancellationToken.None));
        }

        // 释放句柄后：旧内容仍在、目录无 .tmp 残留。
        Assert.Equal("keep", File.ReadAllText(locked, Encoding.UTF8));
        Assert.Empty(Directory.GetFiles(work, "*.tmp"));
    }

    // T17：同路径并发写被单文件队列串行化：每次读完都完整 1 KB，最终内容为某一方的完整载荷。
    [Fact]
    public async Task write_serializes_same_file_and_parallelism_is_pinned_in_queue_tests()
    {
        using var ws = new TempWorkspace();
        var tool = CreateTool(ws);
        var full = Path.Combine(WorkRoot(ws), "race.md");

        var a = new string('A', 1024);
        var b = new string('B', 1024);

        async Task RunWriter(string content)
        {
            for (var i = 0; i < 30; i++)
            {
                var result = await WriteAsync(tool, "/work/race.md", content);
                Assert.False(result.IsError, TextOf(result));
                // 读也排进同一条单文件队列：另一写者可能正在 File.Replace 同一目标，队外裸读在 Windows 上会偶发共享冲突。
                var read = await FileMutationQueue.RunAsync(full, () => Task.FromResult(File.ReadAllText(full, Encoding.UTF8)));
                Assert.Equal(1024, read.Length);
            }
        }

        await Task.WhenAll(Task.Run(() => RunWriter(a)), Task.Run(() => RunWriter(b)));

        var final = File.ReadAllText(full, Encoding.UTF8);
        Assert.True(final == a || final == b, "最终内容必须是某一次写入的完整 1 KB 载荷（不能是半文件）");
        Assert.Empty(Directory.GetFiles(WorkRoot(ws), "*.tmp"));
    }

    // T18：写入 /work 不触碰 sessions 下的事实文件（字节 / 时间戳 / 目录条目都不变）。
    [Fact]
    public async Task write_does_not_touch_session_files()
    {
        using var ws = new TempWorkspace();
        var sessions = Path.Combine(ws.Root, "World_w1", "sessions");
        Directory.CreateDirectory(sessions);
        var sessionFile = Path.Combine(sessions, "k.jsonl");
        var header = "{\"type\":\"session\",\"version\":1,\"id\":\"k\"}\n";
        File.WriteAllText(sessionFile, header, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        var beforeBytes = File.ReadAllBytes(sessionFile);
        var beforeStamp = File.GetLastWriteTimeUtc(sessionFile);
        var beforeEntries = Directory.GetFileSystemEntries(sessions);

        var tool = CreateTool(ws);
        var result = await WriteAsync(tool, "/work/a.md", "one");
        Assert.False(result.IsError, TextOf(result));
        Assert.Equal("one", File.ReadAllText(Path.Combine(WorkRoot(ws), "a.md"), Encoding.UTF8));

        Assert.Equal(beforeBytes, File.ReadAllBytes(sessionFile));
        Assert.Equal(beforeStamp, File.GetLastWriteTimeUtc(sessionFile));
        Assert.Equal(beforeEntries, Directory.GetFileSystemEntries(sessions));
        Assert.Equal(header, File.ReadAllText(sessionFile, Encoding.UTF8));
    }

    // 形状锁：Name / Description / Parameters / SideEffect / ExecutionMode / PrepareArguments / ReconcileAsync 不覆写。
    [Fact]
    public async Task WriteTool_shape_is_frozen()
    {
        using var ws = new TempWorkspace();
        var tool = CreateTool(ws);

        Assert.Equal("write", tool.Name);
        Assert.False(string.IsNullOrWhiteSpace(tool.Description));
        Assert.All(tool.Description, c => Assert.True(c >= 0x20 && c <= 0x7E, "Description must be English ASCII"));

        Assert.Equal(SideEffectKind.Idempotent, tool.SideEffect);
        Assert.Equal(ToolExecutionMode.Sequential, tool.ExecutionMode);
        Assert.Null(tool.PrepareArguments(null!));
        Assert.Null(tool.PrepareArguments(new JsonObject()));

        const string expectedSchema = @"{
          ""type"": ""object"",
          ""properties"": {
            ""path"": { ""type"": ""string"" },
            ""content"": { ""type"": ""string"" }
          },
          ""required"": [""path"", ""content""]
        }";
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expectedSchema), tool.Parameters));

        var required = Assert.IsType<JsonArray>(tool.Parameters["required"]);
        var names = required.Select(n => n!.GetValue<string>()).ToArray();
        Assert.Contains("path", names);
        Assert.Contains("content", names);
        Assert.Equal(new[] { "path", "content" }, names);

        // 不覆写 ReconcileAsync：类上没有声明（走 ITool 的 DIM → Unknown）。
        Assert.Null(typeof(WriteTool).GetMethod(
            "ReconcileAsync",
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly));
        ITool asInterface = tool;
        var verdict = await asInterface.ReconcileAsync(
            new ToolInvocation("call-1", "input-1", "write", null),
            null!,
            CancellationToken.None);
        Assert.Equal(ReconcileVerdict.Unknown, verdict.Verdict);
        Assert.Null(verdict.Evidence);
    }

    private static WriteTool CreateTool(TempWorkspace ws)
        => new WriteTool(new WorkspacePathResolver(ws.Root, "w1", null));

    private static string WorkRoot(TempWorkspace ws)
        => Path.Combine(ws.Root, "World_w1", "work");

    private static ToolInvocation Invocation(string? path, string? content)
    {
        var args = new JsonObject();
        if (path is not null)
        {
            args["path"] = path;
        }

        if (content is not null)
        {
            args["content"] = content;
        }

        return new ToolInvocation("call-1", "input-1", "write", args);
    }

    private static Task<AgentToolResult> WriteAsync(WriteTool tool, string path, string content)
        => tool.ExecuteAsync(Invocation(path, content), null!, CancellationToken.None);

    private static string TextOf(AgentToolResult result)
        => Assert.IsType<TextContent>(Assert.Single(result.Content)).Text;

    private static TaskCompletionSource<bool> NewSignal()
        => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void UpdateMax(ref int max, int candidate)
    {
        int current;
        while ((current = Volatile.Read(ref max)) < candidate
               && Interlocked.CompareExchange(ref max, candidate, current) != current)
        {
        }
    }
}
