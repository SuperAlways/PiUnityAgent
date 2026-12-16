using System;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Runtime.Host;

namespace PiUnityAgent.Hosts
{
    /// <summary><see cref="ISnapshotSource"/> 的委托包装：把宿主注入的拍快照委托原样透传。</summary>
    public sealed class DelegateSnapshotSource : ISnapshotSource
    {
        private readonly Func<CancellationToken, Task<object?>> _capture;

        /// <summary>以 <paramref name="capture"/> 为拍快照委托构造。</summary>
        /// <exception cref="ArgumentNullException"><paramref name="capture"/> 为 <c>null</c>。</exception>
        public DelegateSnapshotSource(Func<CancellationToken, Task<object?>> capture)
        {
            _capture = capture ?? throw new ArgumentNullException(nameof(capture));
        }

        /// <summary>拍一次快照：<paramref name="ct"/> 已取消时抛 <see cref="OperationCanceledException"/>；委托返回 <c>null</c> Task 视为 <c>null</c> 结果。</summary>
        public Task<object?> CaptureAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var task = _capture(ct);
            return task ?? Task.FromResult<object?>(null);
        }
    }
}
