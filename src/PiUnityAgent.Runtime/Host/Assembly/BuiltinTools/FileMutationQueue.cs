using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace PiUnityAgent.Runtime.Host.Assembly.BuiltinTools;

/// <summary>进程级 per-absolute-path FIFO 写队列（P6 spec §4.8）：同一文件的写操作串行，不同文件互不等待。</summary>
/// <remarks>
/// <para>key 为 <see cref="Path.GetFullPath(string)"/> 归一后的绝对路径；静态表只存每个 key 当前的链尾任务，由静态锁保护。</para>
/// <para>新任务挂在链尾：先等前一条完成（前一条失败被吞掉，不阻断后一条），再执行本次 <c>action</c>。</para>
/// <para>任务结束时在锁内判断「链尾仍是自己」（<see cref="object.ReferenceEquals(object, object)"/>）才从表里摘掉，避免表随路径无限增长；
/// 若期间已有后继排队，则保留后继不动。</para>
/// </remarks>
internal static class FileMutationQueue
{
    private static readonly object Gate = new object();
    private static readonly Dictionary<string, Task> Tails = new Dictionary<string, Task>(StringComparer.Ordinal);

    /// <summary>把 <paramref name="action"/> 排到 <paramref name="path"/> 的队列链尾，返回其完成 Task（同 key FIFO，不同 key 并行）。</summary>
    internal static Task<T> RunAsync<T>(string path, Func<Task<T>> action)
    {
        var key = Path.GetFullPath(path);

        Task<T> tail;
        TaskCompletionSource<T> completion;
        Task? previous;

        lock (Gate)
        {
            Tails.TryGetValue(key, out previous);
            completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            tail = completion.Task;
            Tails[key] = tail;
        }

        // 锁外启动：action 的同步段不占全局锁；若 action 同步跑完，Detach 仍能看到已登记的链尾。
        _ = RunCoreAsync(key, tail, previous, action, completion);
        return tail;
    }

    private static async Task RunCoreAsync<T>(
        string key,
        Task tail,
        Task? previous,
        Func<Task<T>> action,
        TaskCompletionSource<T> completion)
    {
        try
        {
            if (previous != null)
            {
                try
                {
                    await previous.ConfigureAwait(false);
                }
                catch
                {
                    // 前一条失败不阻断后一条。
                }
            }

            var result = await action().ConfigureAwait(false);
            Detach(key, tail);
            completion.TrySetResult(result);
        }
        catch (Exception ex)
        {
            Detach(key, tail);
            completion.TrySetException(ex);
        }
    }

    private static void Detach(string key, Task tail)
    {
        lock (Gate)
        {
            if (Tails.TryGetValue(key, out var current) && ReferenceEquals(current, tail))
            {
                Tails.Remove(key);
            }
        }
    }
}
