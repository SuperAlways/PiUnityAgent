# PiUnityAgent.Hosts.Unity — Unity 胶水源码

本目录只放 **Unity 侧胶水源码**，**不进** `PiUnityAgent.slnx`、不参与 `dotnet build`，也不被任何 `.csproj` 引用。
本仓库没有 `UnityEngine`，因此这里的源码**不能在仓库内编译或运行**；Mono / IL2CPP 真机行为按
`docs/superpowers/specs/2026-12-16-P5.9-Hosts与端到端-design.md` §9.3 的人工清单验收（本仓库只自动验证
纯 C# 的 `UnityHost` 纯核与胶水源文件形态，**不代表 Unity 真机已通过**）。

## 文件

- `PiUnityHostBehaviour.cs`：`[DisallowMultipleComponent] public sealed class PiUnityHostBehaviour : MonoBehaviour`
  （C# 9，块作用域命名空间，显式 using，无 `#if`）。
  - `Awake()`：`DontDestroyOnLoad(gameObject)`；取或 `AddComponent<UnityCoroutineHost>()`；
    `new UnityWebRequestTransport(coroutineHost)`；以 `Application.persistentDataPath` 拼 `_rootFolder`
    得到存档根（`_rootFolder` 默认 `"PiUnityAgent"`，留空回退 `"PiUnityAgent"`）；构造
    `new UnityHost(root, transport, new QueueMainThread(), 快照闭包)` 赋给 `Host`。
  - `Update()`：每帧调 `Host?.Pump()`——**先抽空主线程队列**（`QueueMainThread.Drain`），**再按注册序调各帧泵**
    `OnFrame(Stopwatch.GetTimestamp())`：对每个已完成装配的 live 会话 `EventDispatcher.Drain(64)`
    （事件随帧送达、延迟 ≤1 帧）并跑看门狗 `WatchdogTick`。不建定时器、不建线程。
  - `OnDestroy()` / `OnApplicationQuit()`：只置 `_alive = false` **停泵**；不阻塞主线程、不 `Join`、不等待后台任务。
  - `SnapshotCapture`：`Func<CancellationToken, Task<object?>>?`；在 `Awake` 之前或之后设置都生效
    （闭包每次调用读取当前属性；未设置时宿主快照返回 `null`）。

## 放进 Unity 工程的步骤

目标：**Unity 2022.3（内置 Roslyn，C# 9）**；Mono 与 IL2CPP 两条后端都要各走一遍人工验收。

1. **复制 UWR 传输源码**：把仓库 `third_party/UnityLlmTransport/unity/` 下的 `Runtime/*.cs` 原样复制进 Unity 工程
   （都在 `namespace UnityLlmTransport`，依赖 `UnityEngine` / `UnityEngine.Networking`）：
   - `UnityLlmTransport.Hosts.Unity/Runtime/`：`UnityCoroutineHost`（`MonoBehaviour` + `IUnityWebRequestRunner`，
     自己的 `Awake` 会 `DontDestroyOnLoad`）、`UnityMainThreadDispatcher`、`UnityLifecycleToken`、`IUnityWebRequestRunner`；
   - `UnityLlmTransport.UnityWebRequest/Runtime/`：`UnityWebRequestTransport`（`IStreamingHttpTransport`）、
     `UnityWebRequestSession`、`StreamingDownloadHandler`、`AcceptAllCertificateHandler`、`UnityWebRequestTransportOptions`。

   建议放 `Assets/PiUnityAgent/UnityLlmTransport/Runtime/`（两个目录的 `.cs` 放同一程序集或同一 `Assets/` 都可）。
2. **复制胶水**：把本目录的 `PiUnityHostBehaviour.cs` 复制到 `Assets/PiUnityAgent/`（与上一步的源码一起由
   Unity 内置编译器按 C# 9 编译）。
3. **引用 dotnet 构建产出的程序集**：在仓库根执行 `dotnet build`（Debug 或 Release 均可），把下面四个 DLL
   复制到 `Assets/Plugins/PiUnityAgent/`（或在 Inspector 里让对应 asmdef 引用它们）；
   Project Settings → Player → Api Compatibility Level 选 **.NET Standard 2.1**：
   - `src/PiUnityAgent.Ai/bin/<配置>/netstandard2.1/PiUnityAgent.Ai.dll`
   - `src/PiUnityAgent.Core/bin/<配置>/netstandard2.1/PiUnityAgent.Core.dll`
   - `src/PiUnityAgent.Runtime/bin/<配置>/netstandard2.1/PiUnityAgent.Runtime.dll`
   - `src/PiUnityAgent.Hosts/bin/<配置>/netstandard2.1/PiUnityAgent.Hosts.dll`

   其中 `PiUnityAgent.Hosts.dll` 提供纯 C# 宿主件：`UnityHost` / `HostCore` / `RootedFileStore` / `QueueMainThread` /
   `DelegateSnapshotSource` / `FetchLlmTransport` / `TransportFetch`（四个 `PiUnityAgent.*.dll` 都是
   `netstandard2.1`、不引用 `UnityEngine`）。同时要带上传递依赖，否则编译或运行会报找不到程序集：
   - `UnityLlmTransport.Abstractions.dll`（`third_party/UnityLlmTransport/src/UnityLlmTransport.Abstractions/bin/<配置>/netstandard2.1/`；
     `Hosts.dll` 与第 1 步的 UWR 源码共用这一份契约类型 `IStreamingHttpTransport` 等）；
   - `PiUnityAgent.Ai.dll` 的 NuGet 依赖 `System.Text.Json`（8.0.5）与 `System.Threading.Channels`（8.0.0）
     及其传递程序集（取各自包内 `lib/netstandard2.0` 下的 DLL，与 Unity 自带程序集冲突时以兼容版本为准）。
4. **挂组件**：在启动场景的常驻对象上挂 `PiUnityHostBehaviour`（`AddComponent<PiUnityHostBehaviour>()` 或
   直接把 `PiUnityHostBehaviour.cs` 拖到场景对象；`[DisallowMultipleComponent]` 每对象至多一个）。
   `Awake` 会 `DontDestroyOnLoad` 并构造好 `Host`；`_rootFolder` 可在 Inspector 修改，存档根为
   `Application.persistentDataPath/<_rootFolder>`（默认 `Application.persistentDataPath/PiUnityAgent`），
   会话文件落在其下 `World_<worldId>/sessions/<key>.jsonl`。
5. **建会话并驱动**：在组件 `Awake` 之后创建 `SessionHost`，帧泵随构造注册到 `behaviour.Host`，`Update()` 每帧
   `Host.Pump()` 自动驱动：

   ```csharp
   var sessionHost = new SessionHost(behaviour.Host, new PiSettings(), worldId);
   var session = await sessionHost.GetOrCreateSessionAsync(key, options, ct);
   ```

   需要世界快照时设置 `behaviour.SnapshotCapture = ct => ...;`（`Awake` 前或后都可以）。
   程序退出前 `await sessionHost.DisposeAsync()` 收口（会注销帧泵）；即使不调，`OnDestroy` 也会让
   `Update` 不再 `Pump()`。

## 约束与人工验收

- **C# 9 约束**：Unity 2022.3 内置编译器只到 C# 9；胶水源码使用块作用域命名空间、显式 using，不用 `required`、
  文件作用域命名空间等 C# 10+ 语法，也不把胶水放进任何 `.csproj` / `PiUnityAgent.slnx`。`PiUnityAgent.*.dll`
  由 `dotnet build` 用最新编译器产出，Unity 只消费 DLL，不受 C# 9 限制；mod 自己写进 Unity 的代码同样按 C# 9 写。
- **Mono 与 IL2CPP 都需人工验证**：本仓库不运行 Unity，两种后端下胶水能否编译 / 运行均**未验证**。
- **IL2CPP 的 DIM 风险**：`ITool.ReconcileAsync` 的默认接口实现（DIM）在 IL2CPP 下是否可用必须实测；
  若不可用 → 按 spec 的 `D-277` 修法把 `ReconcileAsync` 拆独立可选接口（另开任务），不改 `ITool` 必选成员。
  该项在 §9.3 清单第 2 条，属人工验收项。
- **帧循环语义**：`Update()` 每帧 `Host.Pump()` 依次做「主线程队列（`QueueMainThread.Drain`）→ 各会话帧泵
  （事件 `Drain(64)` + 看门狗 tick）」；`OnDestroy()` / `OnApplicationQuit()` 只停泵，不阻塞主线程、不 `Join`。
- **边界**：`Runtime` / `Hosts` / `Hosts.Net8` 不得引用 `UnityEngine`（D-012）；`UnityCoroutineHost` /
  `UnityWebRequestTransport` 等 UWR 源码只放在 Unity 工程里。
- **真机人工验收清单**：见 `docs/superpowers/specs/2026-12-16-P5.9-Hosts与端到端-design.md` §9.3
  （Mono / IL2CPP 编译、DIM、落盘目录、UWR 真流式、主线程工具不卡帧、事件 ≤1 帧、`SetWorldAsync`、
  `OnDestroy` 停泵且不阻塞），共 8 条，全部需要人工在 Unity 真机/Editor 上执行。
