using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Runtime.Host;
using UnityLlmTransport;

namespace PiUnityAgent.Hosts
{
    /// <summary>
    /// 宿主纯核：把四样环境能力（文件 / 传输 / 主线程 / 快照）组合起来，并实现宿主可选接缝
    /// <see cref="IFramePumpHost"/>（帧泵注册）、<see cref="IWorldGenerationSource"/>（存档世代）与
    /// <see cref="IWorkspaceRootSource"/>（存档根 / 内置文件工具的 /work 物理根）。
    /// </summary>
    /// <remarks>
    /// <para><b>组合</b>：<see cref="Files"/> = <see cref="RootedFileStore"/>（真磁盘）；
    /// <see cref="Transport"/> = <see cref="FetchLlmTransport"/> 包 <see cref="TransportFetch"/> 适配注入的
    /// <c>IStreamingHttpTransport</c>；<see cref="MainThread"/> = 注入的主线程或 <see cref="QueueMainThread"/>；
    /// <see cref="Snapshot"/> = <see cref="DelegateSnapshotSource"/> 透传注入的拍快照委托（缺省返回 <c>null</c>）。</para>
    /// <para><b>帧泵</b>：<see cref="Pump"/> 由宿主每帧调用（Unity 的 <c>Update</c> / Net8 主循环）：
    /// ① 若 <see cref="MainThread"/> 是 <see cref="QueueMainThread"/> 先 <see cref="QueueMainThread.Drain"/>（主线程上的工具回调先跑）；
    /// ② 锁内取泵数组快照，按注册序逐个 <c>OnFrame(Stopwatch.GetTimestamp())</c>，单个泵的异常被吞掉、继续其余泵；
    /// 不建定时器、不建线程。</para>
    /// <para><b>WorldGeneration</b>：后备 <c>long</c> 字段以 <see cref="Volatile"/> 读写（线程安全）；默认 0，不强制单调（调用方负责）。</para>
    /// </remarks>
    public class HostCore : IPiUnityHost, IFramePumpHost, IWorldGenerationSource, IWorkspaceRootSource
    {
        private readonly object _pumpLock = new object();
        private readonly string _workspaceRoot;
        private IFramePump[] _pumps = Array.Empty<IFramePump>();
        private long _worldGeneration;

        /// <summary>以存档根目录与流式 HTTP 传输构造宿主纯核。</summary>
        /// <param name="rootDirectory">存档根目录（非空；作为 <see cref="RootedFileStore"/> 的根）。</param>
        /// <param name="transport">底层流式 HTTP 传输（非 null；包成 <see cref="FetchLlmTransport"/>）。</param>
        /// <param name="mainThread">主线程编组实现；<c>null</c> → <see cref="QueueMainThread"/>（捕获构造线程）。</param>
        /// <param name="capture">拍快照委托；<c>null</c> → 委托返回 <c>null</c> 结果。</param>
        /// <exception cref="ArgumentException"><paramref name="rootDirectory"/> 为 <c>null</c> 或空串。</exception>
        /// <exception cref="ArgumentNullException"><paramref name="transport"/> 为 <c>null</c>。</exception>
        public HostCore(
            string rootDirectory,
            IStreamingHttpTransport transport,
            IMainThread? mainThread = null,
            Func<CancellationToken, Task<object?>>? capture = null)
        {
            if (string.IsNullOrEmpty(rootDirectory)) throw new ArgumentException("存档根目录不能为空", nameof(rootDirectory));
            if (transport is null) throw new ArgumentNullException(nameof(transport));

            if (capture is null)
            {
                capture = new Func<CancellationToken, Task<object?>>(ct => Task.FromResult<object?>(null));
            }

            Files = new RootedFileStore(rootDirectory);
            _workspaceRoot = Path.GetFullPath(rootDirectory);
            Transport = new FetchLlmTransport(new TransportFetch(transport).Fetch);
            MainThread = mainThread ?? new QueueMainThread();
            Snapshot = new DelegateSnapshotSource(capture);
        }

        /// <summary>会话文件 / 配置 / 资源（真磁盘 <see cref="RootedFileStore"/>，路径相对存档根）。</summary>
        public IFileStore Files { get; }

        /// <summary>存档根的绝对路径（构造时算一次；与 <see cref="RootedFileStore.RootDirectory"/> 同值）。</summary>
        public string? WorkspaceRoot => _workspaceRoot;

        /// <summary>发请求 / 读流（<see cref="FetchLlmTransport"/> 包 <see cref="TransportFetch"/>）。</summary>
        public ILlmTransport Transport { get; }

        /// <summary>主线程编组（注入的实现或 <see cref="QueueMainThread"/>）。</summary>
        public IMainThread MainThread { get; }

        /// <summary>开跑前拍世界快照（<see cref="DelegateSnapshotSource"/> 透传注入委托）。</summary>
        public ISnapshotSource Snapshot { get; }

        /// <summary>当前存档世代（默认 0；线程安全读写；不强制单调，由宿主更新）。</summary>
        public long WorldGeneration
        {
            get => Volatile.Read(ref _worldGeneration);
            set => Volatile.Write(ref _worldGeneration, value);
        }

        /// <summary>注册一个每帧被推的泵（同引用重复注册去重；线程安全）。</summary>
        /// <exception cref="ArgumentNullException"><paramref name="pump"/> 为 <c>null</c>。</exception>
        public void RegisterFramePump(IFramePump pump)
        {
            if (pump is null) throw new ArgumentNullException(nameof(pump));

            lock (_pumpLock)
            {
                for (var i = 0; i < _pumps.Length; i++)
                {
                    if (ReferenceEquals(_pumps[i], pump)) return;
                }

                var next = new IFramePump[_pumps.Length + 1];
                Array.Copy(_pumps, next, _pumps.Length);
                next[_pumps.Length] = pump;
                _pumps = next;
            }
        }

        /// <summary>注销一个泵（不存在 no-op；线程安全）。</summary>
        /// <exception cref="ArgumentNullException"><paramref name="pump"/> 为 <c>null</c>。</exception>
        public void UnregisterFramePump(IFramePump pump)
        {
            if (pump is null) throw new ArgumentNullException(nameof(pump));

            lock (_pumpLock)
            {
                var index = -1;
                for (var i = 0; i < _pumps.Length; i++)
                {
                    if (ReferenceEquals(_pumps[i], pump))
                    {
                        index = i;
                        break;
                    }
                }
                if (index < 0) return;

                if (_pumps.Length == 1)
                {
                    _pumps = Array.Empty<IFramePump>();
                    return;
                }

                var next = new IFramePump[_pumps.Length - 1];
                Array.Copy(_pumps, 0, next, 0, index);
                Array.Copy(_pumps, index + 1, next, index, _pumps.Length - index - 1);
                _pumps = next;
            }
        }

        /// <summary>
        /// 宿主每帧调一次：① 先抽空 <see cref="MainThread"/>（若为 <see cref="QueueMainThread"/>）的队列；
        /// ② 再按注册序对当前泵快照逐个调 <see cref="IFramePump.OnFrame"/>（单个泵异常被吞掉、继续其余）。
        /// </summary>
        public void Pump()
        {
            if (MainThread is QueueMainThread queueMainThread)
            {
                queueMainThread.Drain();
            }

            IFramePump[] pumps;
            lock (_pumpLock)
            {
                pumps = _pumps;
            }

            for (var i = 0; i < pumps.Length; i++)
            {
                try
                {
                    pumps[i].OnFrame(Stopwatch.GetTimestamp());
                }
                catch
                {
                    // 单个泵的异常不拖死宿主帧循环：吞掉并继续其余泵。
                }
            }
        }
    }
}
