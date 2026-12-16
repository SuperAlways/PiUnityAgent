using System;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Hosts;
using UnityEngine;
using UnityLlmTransport;

namespace PiUnityAgent.Hosts.Unity
{
    /// <summary>
    /// Unity 侧宿主胶水：把纯 C# 的 <see cref="UnityHost"/> 接到 <c>UnityCoroutineHost</c> /
    /// <c>UnityWebRequestTransport</c> 与 Unity 帧循环（<c>Update</c> 每帧 <c>Host.Pump()</c>）。
    /// </summary>
    /// <remarks>
    /// <para><b>编译环境</b>：本文件随 Unity 工程编译（Unity 2022.3 内置 Roslyn，C# 9），不进
    /// <c>PiUnityAgent.slnx</c>、不参与 <c>dotnet build</c>；依赖 netstandard2.1 的
    /// <c>PiUnityAgent.Hosts.dll</c>（<see cref="UnityHost"/> / <see cref="QueueMainThread"/>）与
    /// <c>UnityLlmTransport</c> 的 Unity 源码。</para>
    /// <para><b>生命周期</b>：<c>Awake</c> 里 <c>DontDestroyOnLoad</c> 并构造宿主；<c>Update</c> 每帧驱动
    /// <c>Host.Pump()</c>（先抽空主线程队列，再按注册序调各帧泵：事件每帧最多 64 条、看门狗 tick）；
    /// <c>OnDestroy</c> / <c>OnApplicationQuit</c> 只停泵（不阻塞、不 Join、不等待后台任务）。</para>
    /// <para><b>形状</b>：胶水不持有静态状态；每个场景对象至多挂一个（<c>DisallowMultipleComponentAttribute</c>）。</para>
    /// </remarks>
    [DisallowMultipleComponent]
    public sealed class PiUnityHostBehaviour : MonoBehaviour
    {
        [SerializeField] private string _rootFolder = "PiUnityAgent";

        private bool _alive = true;

        /// <summary>构造好的 Unity 宿主（<c>Awake</c> 之后可用）；交给 <c>SessionHost</c> 使用。</summary>
        public UnityHost Host { get; private set; }

        /// <summary>
        /// 拍世界快照的委托（可空；未设置时宿主快照返回 <c>null</c>）。
        /// 在 <c>Awake</c> 之前或之后赋值都生效：<c>Awake</c> 传入宿主的闭包每次调用读取当前属性值。
        /// </summary>
        public Func<CancellationToken, Task<object?>>? SnapshotCapture { get; set; }

        private void Awake()
        {
            DontDestroyOnLoad(gameObject);

            var coroutineHost = GetComponent<UnityCoroutineHost>();
            if (coroutineHost == null) coroutineHost = gameObject.AddComponent<UnityCoroutineHost>();

            var transport = new UnityWebRequestTransport(coroutineHost);
            var root = System.IO.Path.Combine(
                Application.persistentDataPath,
                string.IsNullOrEmpty(_rootFolder) ? "PiUnityAgent" : _rootFolder);

            Host = new UnityHost(
                root,
                transport,
                new QueueMainThread(),
                ct =>
                {
                    var capture = SnapshotCapture;
                    return capture != null ? capture(ct) : Task.FromResult<object?>(null);
                });
        }

        private void Update()
        {
            if (!_alive) return;
            Host?.Pump();
        }

        private void OnDestroy()
        {
            _alive = false;
        }

        private void OnApplicationQuit()
        {
            _alive = false;
        }
    }
}
