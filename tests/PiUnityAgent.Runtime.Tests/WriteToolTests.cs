using PiUnityAgent.Runtime.Host.Assembly.BuiltinTools;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>P6 内置 <c>write</c> 工具的测试文件：本 task 先放 <c>FileMutationQueue</c> / <c>WorkspaceQuota</c> 的机制直测（T14–T18 的 tool 级断言在 Task 10 追加）。</summary>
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
