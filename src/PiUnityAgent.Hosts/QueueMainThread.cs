using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Runtime.Host;

namespace PiUnityAgent.Hosts
{
    /// <summary><see cref="IMainThread"/> 的纯 C# 队列实现：主线程上内联执行，其它线程入 FIFO 队，由宿主每帧调 <see cref="Drain"/> 启动。</summary>
    /// <remarks>
    /// <para><b>内联路径</b>：<see cref="IsMainThread"/> 为真时不入队，立即调 <c>action</c>；<c>action</c> 同步抛出的异常被捕获并落到返回的 Task 上（绝不向调用方同步抛）；
    /// <c>action</c> 返回 <c>null</c> Task 视为已完成（泛型结果 <c>default</c>）。</para>
    /// <para><b>队列路径</b>：其它线程调用只入队（FIFO，<see cref="PendingCount"/> 可观测），<see cref="Drain"/> 才在当前线程启动动作；
    /// <see cref="Drain"/> 不等动作完成（异步委托），只把动作返回 Task 的结果 / 异常 / 取消转到 <see cref="InvokeAsync(Func{Task}, CancellationToken)"/> 的调用方 Task 上。</para>
    /// <para><b>取消</b>：进队前 <c>ct</c> 已取消 → 直接返回已取消 Task 且不执行；进队后、出队前取消 → <see cref="Drain"/> 跳过该条（不计入返回的启动条数）并把调用方 Task 置为已取消。</para>
    /// <para><b>异常隔离</b>：动作抛出的异常（同步或异步）只落在它自己的调用方 Task 上，不从 <see cref="Drain"/> 抛出。</para>
    /// </remarks>
    public sealed class QueueMainThread : IMainThread
    {
        private readonly int _mainThreadId;
        private readonly object _gate = new object();
        private readonly Queue<Work> _queue = new Queue<Work>();

        /// <summary>以构造线程（<see cref="Environment.CurrentManagedThreadId"/>）为主线程。</summary>
        public QueueMainThread()
            : this(Environment.CurrentManagedThreadId)
        {
        }

        /// <summary>显式指定主线程 id（已有的主循环线程 / 测试）。</summary>
        public QueueMainThread(int mainThreadId)
        {
            _mainThreadId = mainThreadId;
        }

        /// <summary>当前线程是主线程吗。</summary>
        public bool IsMainThread => Environment.CurrentManagedThreadId == _mainThreadId;

        /// <summary>队列中待启动的条目数（锁内读）。</summary>
        public int PendingCount
        {
            get
            {
                lock (_gate)
                {
                    return _queue.Count;
                }
            }
        }

        /// <summary>在主线程上跑 <paramref name="action"/> 并等它结束。</summary>
        public Task InvokeAsync(Func<Task> action, CancellationToken ct)
        {
            if (action is null) throw new ArgumentNullException(nameof(action));
            return InvokeCoreAsync(() => InvokeNonGenericAsync(action), ct);
        }

        /// <summary>在主线程上跑 <paramref name="action"/> 并拿它的结果。</summary>
        public Task<T> InvokeAsync<T>(Func<Task<T>> action, CancellationToken ct)
        {
            if (action is null) throw new ArgumentNullException(nameof(action));
            return InvokeCoreAsync(action, ct);
        }

        /// <summary>按 FIFO 出队至多 <paramref name="max"/> 条并启动动作（不阻塞等完成）；返回本轮启动的条数。</summary>
        /// <remarks>已取消（出队前取消）的条目被跳过、不计入条数；动作的异常只进自己的调用方 Task，不从本方法抛出。</remarks>
        public int Drain(int max = int.MaxValue)
        {
            if (max <= 0) return 0;

            List<Work> batch;
            lock (_gate)
            {
                if (_queue.Count == 0) return 0;
                var count = Math.Min(max, _queue.Count);
                batch = new List<Work>(count);
                for (var i = 0; i < count; i++) batch.Add(_queue.Dequeue());
            }

            var started = 0;
            for (var i = 0; i < batch.Count; i++)
            {
                var work = batch[i];
                if (work.Ct.IsCancellationRequested)
                {
                    work.Cancel();
                    continue;
                }
                work.Start();
                started++;
            }
            return started;
        }

        private Task<T> InvokeCoreAsync<T>(Func<Task<T>> action, CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return Task.FromCanceled<T>(ct);
            if (IsMainThread) return InvokeInlineAsync(action);

            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                _queue.Enqueue(new Work<T>(action, ct, tcs));
            }
            return tcs.Task;
        }

        private static async Task<T> InvokeInlineAsync<T>(Func<Task<T>> action)
        {
            var task = action();
            if (task is null) return default!;
            return await task.ConfigureAwait(false);
        }

        private static async Task<bool> InvokeNonGenericAsync(Func<Task> action)
        {
            var task = action();
            if (task is not null) await task.ConfigureAwait(false);
            return true;
        }

        private abstract class Work
        {
            protected Work(CancellationToken ct)
            {
                Ct = ct;
            }

            public CancellationToken Ct { get; }

            public abstract void Start();

            public abstract void Cancel();
        }

        private sealed class Work<T> : Work
        {
            private readonly Func<Task<T>> _action;
            private readonly TaskCompletionSource<T> _tcs;

            public Work(Func<Task<T>> action, CancellationToken ct, TaskCompletionSource<T> tcs)
                : base(ct)
            {
                _action = action;
                _tcs = tcs;
            }

            public override void Start()
            {
                Task<T> task;
                try
                {
                    task = _action();
                }
                catch (Exception ex)
                {
                    _tcs.TrySetException(ex);
                    return;
                }

                if (task is null)
                {
                    _tcs.TrySetResult(default!);
                    return;
                }

                _ = ObserveAsync(task, _tcs);
            }

            public override void Cancel() => _tcs.TrySetCanceled(Ct);

            private static async Task ObserveAsync(Task<T> task, TaskCompletionSource<T> tcs)
            {
                try
                {
                    var result = await task.ConfigureAwait(false);
                    tcs.TrySetResult(result);
                }
                catch (OperationCanceledException oce)
                {
                    tcs.TrySetCanceled(oce.CancellationToken);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }
        }
    }
}
