using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using Xunit;

namespace PiUnityAgent.Hosts.Tests;

/// <summary>T5–T7：<see cref="QueueMainThread"/>、<see cref="DelegateSnapshotSource"/>、<see cref="FetchLlmTransport"/>。</summary>
public class QueueMainThreadTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task T5_inline_on_main_thread_and_sync_throw_is_a_faulted_task()
    {
        var mt = new QueueMainThread();
        Assert.True(mt.IsMainThread);
        Assert.Equal(0, mt.PendingCount);

        // 主线程上内联执行（调用点即已跑完），不入队、Drain 无待办
        var inlineRan = false;
        var inlineTask = mt.InvokeAsync(() =>
        {
            inlineRan = true;
            return Task.CompletedTask;
        }, Ct);
        Assert.True(inlineRan);
        Assert.Equal(0, mt.PendingCount);
        Assert.Equal(0, mt.Drain());
        Assert.True(inlineTask.IsCompletedSuccessfully);

        var valueTask = mt.InvokeAsync<int>(() => Task.FromResult(42), Ct);
        Assert.True(valueTask.IsCompletedSuccessfully);
        Assert.Equal(42, await valueTask);

        // 同步抛：调用点不抛，返回 faulted Task（已完成的 await 不会换线程，下面的内联断言仍成立）
        var faulted = mt.InvokeAsync(() => throw new InvalidOperationException("sync"), Ct);
        Assert.True(faulted.IsFaulted);
        var syncEx = await Assert.ThrowsAsync<InvalidOperationException>(() => faulted);
        Assert.Equal("sync", syncEx.Message);
        var faultedGeneric = mt.InvokeAsync<int>(() => throw new InvalidOperationException("sync-generic"), Ct);
        Assert.True(faultedGeneric.IsFaulted);
        var syncGenericEx = await Assert.ThrowsAsync<InvalidOperationException>(() => faultedGeneric);
        Assert.Equal("sync-generic", syncGenericEx.Message);

        // 委托返回 null Task 视为已完成（结果 default / null）
        var nullTask = mt.InvokeAsync((Func<Task>)(() => null!), Ct);
        Assert.True(nullTask.IsCompletedSuccessfully);
        var nullGeneric = mt.InvokeAsync<int>(() => null!, Ct);
        Assert.True(nullGeneric.IsCompletedSuccessfully);
        Assert.Equal(0, await nullGeneric);

        // null action → ArgumentNullException
        Assert.Throws<ArgumentNullException>(() => { _ = mt.InvokeAsync((Func<Task>)null!, Ct); });
        Assert.Throws<ArgumentNullException>(() => { _ = mt.InvokeAsync<int>((Func<Task<int>>)null!, Ct); });

        // 预取消 ct：返回已取消 Task，动作不执行
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var canceledRan = false;
        var canceled = mt.InvokeAsync(() =>
        {
            canceledRan = true;
            return Task.CompletedTask;
        }, cts.Token);
        Assert.True(canceled.IsCanceled);
        Assert.False(canceledRan);
        var canceledGeneric = mt.InvokeAsync<int>(() =>
        {
            canceledRan = true;
            return Task.FromResult(1);
        }, cts.Token);
        Assert.True(canceledGeneric.IsCanceled);
        Assert.False(canceledRan);
        var oce = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        Assert.Equal(cts.Token, oce.CancellationToken);

        // 主线程上异步动作内联：构造后不换线程直接调，await 拿到结果
        var mtAsync = new QueueMainThread();
        var value = await mtAsync.InvokeAsync<int>(async () =>
        {
            await Task.Yield();
            return 42;
        }, Ct);
        Assert.Equal(42, value);

        // 另一线程上 IsMainThread == false（专用新线程，避免线程池复用构造线程）
        var workerIsMain = true;
        var workerDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() => workerDone.TrySetResult(mt.IsMainThread)) { IsBackground = true };
        worker.Start();
        workerIsMain = await workerDone.Task;
        Assert.False(workerIsMain);
    }

    [Fact]
    public async Task T6_off_main_thread_queues_until_drain_in_fifo_with_exceptions_isolated()
    {
        var mt = new QueueMainThread(-1);
        Assert.False(mt.IsMainThread);

        var order = new List<int>();
        var t1 = mt.InvokeAsync<int>(() =>
        {
            order.Add(1);
            return Task.FromResult(10);
        }, Ct);
        var t2 = mt.InvokeAsync(async () =>
        {
            order.Add(2);
            await Task.Yield();
        }, Ct);
        var t3 = mt.InvokeAsync(() =>
        {
            order.Add(3);
            throw new InvalidOperationException("boom");
        }, Ct);

        // 非主线程：调用只入队，未执行、未完成
        Assert.Equal(3, mt.PendingCount);
        Assert.Empty(order);
        Assert.False(t1.IsCompleted);
        Assert.False(t2.IsCompleted);
        Assert.False(t3.IsCompleted);

        Assert.Equal(2, mt.Drain(2));
        Assert.Equal(new[] { 1, 2 }, order);
        Assert.Equal(1, mt.PendingCount);
        Assert.Equal(10, await t1);
        await t2;
        Assert.False(t3.IsCompleted);

        // 第三条第 3 个启动，同步异常只落在自己的 Task，Drain 不抛
        Assert.Equal(1, mt.Drain());
        Assert.Equal(new[] { 1, 2, 3 }, order);
        var boom = await Assert.ThrowsAsync<InvalidOperationException>(() => t3);
        Assert.Equal("boom", boom.Message);
        Assert.Equal(0, mt.PendingCount);

        Assert.Equal(0, mt.Drain(0));
        Assert.Equal(0, mt.Drain(-5));
        Assert.Equal(0, mt.Drain());
        Assert.Equal(0, mt.PendingCount);
    }

    [Fact]
    public async Task T7_cancellation_and_three_small_wrappers()
    {
        // QueueMainThread：预取消 → 已取消 Task，动作不执行
        var mt = new QueueMainThread(-1);
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            var ran = false;
            var t = mt.InvokeAsync(() =>
            {
                ran = true;
                return Task.CompletedTask;
            }, cts.Token);
            Assert.True(t.IsCanceled);
            Assert.False(ran);
            Assert.Equal(0, mt.PendingCount);
            var oce = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t);
            Assert.Equal(cts.Token, oce.CancellationToken);
        }

        // QueueMainThread：入队后、Drain 前取消 → Drain 返回 0（跳过不计），动作不执行，Task 取消
        using (var cts = new CancellationTokenSource())
        {
            var ran = false;
            var t = mt.InvokeAsync<int>(() =>
            {
                ran = true;
                return Task.FromResult(1);
            }, cts.Token);
            Assert.Equal(1, mt.PendingCount);
            cts.Cancel();
            Assert.Equal(0, mt.Drain());
            Assert.False(ran);
            Assert.True(t.IsCanceled);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t);
            Assert.Equal(0, mt.PendingCount);
        }

        // DelegateSnapshotSource
        Assert.Throws<ArgumentNullException>(() => new DelegateSnapshotSource(null!));
        var source = new DelegateSnapshotSource(ct => Task.FromResult<object?>("snap"));
        Assert.Equal("snap", await source.CaptureAsync(Ct));
        var nullTaskSource = new DelegateSnapshotSource(ct => null!);
        Assert.Null(await nullTaskSource.CaptureAsync(Ct));
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.CaptureAsync(cts.Token));
        }

        // FetchLlmTransport
        Assert.Throws<ArgumentNullException>(() => new FetchLlmTransport(null!));
        var response = new StubFetchResponse(200);
        var options = new FetchOptions { SessionId = "s1" };
        var request = new FetchRequest(
            "POST",
            "https://example.test/v1/chat/completions",
            new FetchHeaders(),
            ReadOnlyMemory<byte>.Empty);
        FetchRequest? seenRequest = null;
        FetchOptions? seenOptions = null;
        var transport = new FetchLlmTransport((req, opt, ct) =>
        {
            seenRequest = req;
            seenOptions = opt;
            return Task.FromResult<IFetchResponse>(response);
        });

        var actual = await transport.SendAsync(request, options, Ct);
        Assert.Same(response, actual);
        Assert.Same(request, seenRequest);
        Assert.Same(options, seenOptions);

        // 委托异常原样传播（不包装）
        var boom = new InvalidOperationException("transport boom");
        var throwingSync = new FetchLlmTransport((req, opt, ct) => throw boom);
        var syncCaught = await Assert.ThrowsAsync<InvalidOperationException>(() => throwingSync.SendAsync(request, null, Ct));
        Assert.Same(boom, syncCaught);
        var throwingAsync = new FetchLlmTransport((req, opt, ct) => Task.FromException<IFetchResponse>(boom));
        var asyncCaught = await Assert.ThrowsAsync<InvalidOperationException>(() => throwingAsync.SendAsync(request, null, Ct));
        Assert.Same(boom, asyncCaught);
    }

    private sealed class StubFetchResponse : IFetchResponse
    {
        public StubFetchResponse(int statusCode)
        {
            StatusCode = statusCode;
        }

        public int StatusCode { get; }
        public FetchHeaders Headers { get; } = new FetchHeaders();
        public Stream Body { get; } = new MemoryStream();
        public void Abort() { }
        public ValueTask DisposeAsync() => default;
    }
}
