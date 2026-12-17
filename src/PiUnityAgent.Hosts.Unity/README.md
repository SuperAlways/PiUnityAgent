# PiUnityAgent.Hosts.Unity — Unity 胶水源码

本目录只放 **Unity 侧胶水源码**，**不进** `PiUnityAgent.slnx`、不参与 `dotnet build`，也不被任何 `.csproj` 引用。
本仓库没有 `UnityEngine`，因此这里的源码**不能在仓库内编译或运行**；Mono / IL2CPP 真机行为按
`docs/superpowers/specs/2026-12-16-P5.9-Hosts与端到端-design.md` §9.3 的清单验收（本仓库只自动验证
纯 C# 的 `UnityHost` 纯核与胶水源文件形态）。

> **2026-12-17 验收结果**：胶水 + `Hosts.dll` 等已装进 Unity 工程（`tests/unity-verify/`，不进本仓库构建）实跑——
> ① **本地 Mock SSE**：团结引擎 Tuanjie 1.11.3（`2022.3.62t20`）Win64 Player Mono / IL2CPP 各 **9/9 PASS**（spec §11.4）；
> ② **真实模型 API**（`deepseek-v4.1-flash`）× 5 个编辑器 × Mono/IL2CPP = 10 个 Player 跑 T1–T10（T10：模型调内置 `write`→`read` 真磁盘闭环）：
> **9 格 10/10**（2022.3.62f3c1 原版 / 2022.3.62t20 团结 / 6000.3.28f1 / 6000.6.8f1 双后端 + 2021.3.45f1c2 Mono）；
> **2021.3.45f1c2 IL2CPP 6/10**（T4/T5/T7/T10 失败系 Unity 2021.3 IL2CPP AOT 引擎限制：`JsonPropertyInfo<Nullable<ModelThinkingLevel>>` 无 AOT 代码；同 DLL 在 2021.3 Mono 与 2022.3+/6000.x IL2CPP 全过）。详 spec §11.5 与 `tests/unity-verify/README.md`。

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
   注意这些源码**不是自包含的**，还依赖（清单与取法见第 4 步）：
   - `UnityLlmTransport.Abstractions` 的契约类型（`IStreamingHttpTransport`、`ITransportSession`、`TransportRequest`、
     `TransportOptions`、`TransportHeaders`、`TransportException`、`TransportCapabilities` 等）；
   - `UnityLlmTransport.UnityWebRequest.Core` 的 `UwrRequestPlanner` / `UwrRequestPlan` / `ChunkQueue` /
     `ChunkQueueReadStream` / `UwrResponseSnapshot` / `UwrCompletion` / `UwrResponseClassifier` /
     `IStreamingDownloadHandler` 等（`UnityWebRequestTransport` 与 `UnityCoroutineHost` 直接调用它们）；
   - `IsExternalInit` 垫片（见第 3 步：`UnityWebRequestTransportOptions` 与 `UnityWebRequestTransport` 内的
     `BuiltRequest` 用了 `record` / `init`）。
2. **复制胶水**：把本目录的 `PiUnityHostBehaviour.cs` 复制到 `Assets/PiUnityAgent/`（与上一步的源码一起由
   Unity 内置编译器按 C# 9 编译）。
3. **补 `IsExternalInit` 垫片**（`record` / `init` 需要）：Unity 2022.3 的 netstandard2.1 参考程序集不含
   `System.Runtime.CompilerServices.IsExternalInit`，而 `UnityLlmTransport.UnityWebRequest.Core.dll` 里的同名类型是
   `internal`、不对外导出，因此第 1 步源码在 Unity 侧编译会报 `CS0518: Predefined type 'System.Runtime.CompilerServices.IsExternalInit' is not defined`。
   在与第 1 步源码同一编译程序集里加一个 stub（每个含 `record` / `init` 的 asmdef 一份）：

   ```csharp
   // Assets/PiUnityAgent/IsExternalInit.cs
   namespace System.Runtime.CompilerServices
   {
       internal static class IsExternalInit { }
   }
   ```

   若第 4 步走方案 B（把 Core 源码连同其 `Internal/IsExternalInit.cs` 放进同一 Unity 程序集），
   Core 源码已提供 `internal static class IsExternalInit`，此时**不要**再重复添加（重复定义会报 CS0101）。
4. **放入 dotnet 构建产出的程序集/源码**：在仓库根执行 `dotnet build`（Debug 或 Release 均可；下文 `<配置>` 即
   `Debug` / `Release`），设置 Project Settings → Player → Api Compatibility Level 为 **.NET Standard 2.1**，
   把下列 DLL 复制到 `Assets/Plugins/PiUnityAgent/`（或在 Inspector 里让对应 asmdef 引用它们）：

   **(a) PiUnityAgent 四个程序集（`netstandard2.1`，不引用 `UnityEngine`；`PiUnityAgent.Hosts.dll` 提供纯 C# 宿主件）**

   - `src/PiUnityAgent.Ai/bin/<配置>/netstandard2.1/PiUnityAgent.Ai.dll`
   - `src/PiUnityAgent.Core/bin/<配置>/netstandard2.1/PiUnityAgent.Core.dll`
   - `src/PiUnityAgent.Runtime/bin/<配置>/netstandard2.1/PiUnityAgent.Runtime.dll`
   - `src/PiUnityAgent.Hosts/bin/<配置>/netstandard2.1/PiUnityAgent.Hosts.dll`
     （内含 `UnityHost` / `HostCore` / `RootedFileStore` / `QueueMainThread` / `DelegateSnapshotSource` /
     `FetchLlmTransport` / `TransportFetch`）

   引用闭包：`Hosts` → `Ai` / `Core` / `Runtime` / `UnityLlmTransport.Abstractions`；`Runtime` → `Ai` / `Core`；
   `Core` → `Ai`。因此四个 `PiUnityAgent.*.dll` 必须一起放，且还需下面的 UWR 依赖与 NuGet 依赖。

   **(b) UWR 传输依赖（二选一，供第 1 步源码 + `PiUnityAgent.Hosts.dll` 共用）**

   - 方案 A（推荐，直接引用 DLL）：
     - `third_party/UnityLlmTransport/src/UnityLlmTransport.Abstractions/bin/<配置>/netstandard2.1/UnityLlmTransport.Abstractions.dll`
     - `third_party/UnityLlmTransport/src/UnityLlmTransport.UnityWebRequest.Core/bin/<配置>/netstandard2.1/UnityLlmTransport.UnityWebRequest.Core.dll`
       （提供第 1 步源码所需的 `UwrRequestPlanner` / `ChunkQueue` / `UwrResponseSnapshot` / `IStreamingDownloadHandler` 等；
       `PiUnityHostBehaviour.cs` 编译时也经 `IStreamingHttpTransport` 用到 Abstractions）
   - 方案 B（Core 用源码）：把 `third_party/UnityLlmTransport/src/UnityLlmTransport.UnityWebRequest.Core/` 下的 `*.cs`
     （含 `Internal/IsExternalInit.cs`）复制进 Unity 工程、与第 1 步 UWR 源码放在**同一程序集**编译；
     `UnityLlmTransport.Abstractions.dll` 仍按方案 A 引用（或把 Abstractions 源码一并放入同一程序集）。
     走方案 B 时第 3 步的 `IsExternalInit` stub 由 Core 源码提供，不用重复加。

   无论 A/B，`UnityLlmTransport.Abstractions` 与 `UnityLlmTransport.UnityWebRequest.Core` 的版本必须与
   `third_party/UnityLlmTransport` 同一次 `dotnet build` 产出，不能混用其它版本的 DLL。

   **(c) `PiUnityAgent.Ai.dll` 的 NuGet 传递依赖**

   - `System.Text.Json`（8.0.5）与 `System.Threading.Channels`（8.0.0），以及它们按 `lib/netstandard2.0` 带出的
     传递程序集（如 `System.Text.Encodings.Web`、`Microsoft.Bcl.AsyncInterfaces` 等；Unity 已自带的程序集不必重复放，
     冲突时以能通过编译/运行加载的兼容版本为准）。

   **依赖清单一览**

   | 依赖 | 取法 | 谁需要 |
   |---|---|---|
   | `PiUnityAgent.Ai.dll` / `PiUnityAgent.Core.dll` / `PiUnityAgent.Runtime.dll` / `PiUnityAgent.Hosts.dll` | `dotnet build` 后 `src/<项目>/bin/<配置>/netstandard2.1/` | 胶水 `PiUnityHostBehaviour` 与 `SessionHost` |
   | `UnityLlmTransport.Abstractions.dll` | `third_party/UnityLlmTransport/src/UnityLlmTransport.Abstractions/bin/<配置>/netstandard2.1/` | `PiUnityAgent.Hosts.dll` 与第 1 步 UWR 源码 |
   | `UnityLlmTransport.UnityWebRequest.Core.dll`（或 Core 源码） | `third_party/UnityLlmTransport/src/UnityLlmTransport.UnityWebRequest.Core/bin/<配置>/netstandard2.1/`（或该目录 `*.cs`） | 第 1 步 UWR 源码（`UnityCoroutineHost` / `UnityWebRequestTransport`） |
   | `IsExternalInit` stub | 第 3 步自建，或随 Core 源码的 `Internal/IsExternalInit.cs` | 第 1 步源码里的 `record` / `init` |
   | `System.Text.Json` / `System.Threading.Channels` 及传递依赖 | NuGet 包 `lib/netstandard2.0` | `PiUnityAgent.Ai.dll` |

5. **挂组件**：在启动场景的常驻对象上挂 `PiUnityHostBehaviour`（`AddComponent<PiUnityHostBehaviour>()` 或
   直接把 `PiUnityHostBehaviour.cs` 拖到场景对象；`[DisallowMultipleComponent]` 每对象至多一个）。
   `Awake` 会 `DontDestroyOnLoad` 并构造好 `Host`；`_rootFolder` 可在 Inspector 修改，存档根为
   `Application.persistentDataPath/<_rootFolder>`（默认 `Application.persistentDataPath/PiUnityAgent`），
   会话文件落在其下 `World_<worldId>/sessions/<key>.jsonl`。
6. **建会话并驱动**：在组件 `Awake` 之后创建 `SessionHost`，帧泵随构造注册到 `behaviour.Host`，`Update()` 每帧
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
- **Mono 与 IL2CPP**：本仓库不运行 Unity；2026-12-17 已在团结引擎 2022.3.62t20 的 Win64 Player 上把两条后端各跑 Mock 9/9 PASS，并在真实 API 下跨 5 个编辑器 × Mono/IL2CPP 跑 T1–T10（9 格 10/10；2021.3.45f1 IL2CPP 6/10 为引擎 AOT 限制；原版 Unity 2022.3.62f3c1 已验 10/10；见 spec §11.4 / §11.5）。
- **IL2CPP 的 DIM**：`ITool.ReconcileAsync` 的默认接口实现（DIM）**2026-12-17 实测可用**（团结引擎 IL2CPP Player：`DimProbeTool` 不覆写、经接口调用返回 `Unknown`）→ spec 的 `D-277` 修法（拆独立可选接口）**不需要**。
- **帧循环语义**：`Update()` 每帧 `Host.Pump()` 依次做「主线程队列（`QueueMainThread.Drain`）→ 各会话帧泵
  （事件 `Drain(64)` + 看门狗 tick）」；`OnDestroy()` / `OnApplicationQuit()` 只停泵，不阻塞主线程、不 `Join`。
- **边界**：`Runtime` / `Hosts` / `Hosts.Net8` 不得引用 `UnityEngine`（D-012）；`UnityCoroutineHost` /
  `UnityWebRequestTransport` 等 UWR 源码只放在 Unity 工程里。
- **真机验收清单**：见 `docs/superpowers/specs/2026-12-16-P5.9-Hosts与端到端-design.md` §9.3
  （Mono / IL2CPP 编译、DIM、落盘目录、UWR 真流式、主线程工具不卡帧、事件 ≤1 帧、`SetWorldAsync`、
  `OnDestroy` 停泵且不阻塞），共 8 条；已由 `tests/unity-verify/` 在团结引擎 Win64 Player（Mono + IL2CPP）上自动跑通 9/9，并在真实 API 下跨 5 个编辑器 × Mono/IL2CPP 跑 T1–T10（2026-12-17，9 格 10/10；2021.3.45f1 IL2CPP 6/10 为引擎 AOT 限制；原版 Unity 2022.3.62f3c1 已验 10/10）。

## Unity 侧 `ISecretProtector` 示例（AES-GCM，不进构建）

`SessionHost` 的默认 `ModelRuntime` 在宿主**同时**实现 `IWorkspaceRootSource` 与 `ISecretProtector` 时，把凭据经
`EncryptedCredentialStore` 落到 `<存档根>/auth.json`（每条凭据 JSON 先经 `Protect` 加密，文件里没有明文 key）；
只实现前者、或 `Protect` 返回 `null` → 凭据只留内存、不写盘（spec §4.11）。`Net8Host` 用 Windows DPAPI（非 Windows → `null`）；
Unity 侧没有 DPAPI，下面是一个用 **AES-GCM + 机器派生 key**（`SHA256(SystemInfo.deviceUniqueIdentifier + 固定盐)`）的写法示例。
**示例，不进仓库构建**（与 `PiUnityHostBehaviour.cs` 一样随 Unity 工程编译，C# 9，块作用域命名空间）。

```csharp
// Assets/PiUnityAgent/AesGcmSecretProtector.cs（示例，不进仓库构建）
using System;
using System.Security.Cryptography;
using System.Text;
using PiUnityAgent.Runtime.Host;
using UnityEngine;

namespace PiUnityAgent.Hosts.Unity
{
    public sealed class AesGcmSecretProtector : ISecretProtector
    {
        private const string Salt = "PiUnityAgent.auth.v1"; // 固定盐：改盐 = 旧 auth.json 全部解不开
        private const int NonceSize = 12;                   // AES-GCM 标准 nonce 长度（字节）
        private const int TagSize = 16;                     // AES-GCM 标准 tag 长度（字节）

        private readonly byte[] _key;

        public AesGcmSecretProtector()
        {
            // 机器派生 key：同设备同应用一致；换设备（deviceUniqueIdentifier 变）→ 旧密文解不开 → 当缺失。
            using (var sha = SHA256.Create())
            {
                _key = sha.ComputeHash(Encoding.UTF8.GetBytes(SystemInfo.deviceUniqueIdentifier + Salt));
            }
        }

        public string? Protect(string plaintext)
        {
            if (plaintext is null) return null;
            try
            {
                var nonce = new byte[NonceSize];
                using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(nonce);

                var plain = Encoding.UTF8.GetBytes(plaintext);
                var cipher = new byte[plain.Length];
                var tag = new byte[TagSize];
                using (var aes = new AesGcm(_key))
                {
                    aes.Encrypt(nonce, plain, cipher, tag);
                }

                // 落盘形状：base64(nonce | tag | cipher)。nonce 每次随机 → 同一明文两次加密的密文不同。
                var blob = new byte[NonceSize + TagSize + cipher.Length];
                Buffer.BlockCopy(nonce, 0, blob, 0, NonceSize);
                Buffer.BlockCopy(tag, 0, blob, NonceSize, TagSize);
                Buffer.BlockCopy(cipher, 0, blob, NonceSize + TagSize, cipher.Length);
                return Convert.ToBase64String(blob);
            }
            catch
            {
                return null; // 约定：失败 = null → 调用方只看内存、不写盘（不落明文、不抛）
            }
        }

        public string? Unprotect(string protectedText)
        {
            if (protectedText is null) return null;
            try
            {
                var blob = Convert.FromBase64String(protectedText);
                if (blob.Length < NonceSize + TagSize) return null;

                var nonce = new byte[NonceSize];
                var tag = new byte[TagSize];
                var cipher = new byte[blob.Length - NonceSize - TagSize];
                Buffer.BlockCopy(blob, 0, nonce, 0, NonceSize);
                Buffer.BlockCopy(blob, NonceSize, tag, 0, TagSize);
                Buffer.BlockCopy(blob, NonceSize + TagSize, cipher, 0, cipher.Length);

                var plain = new byte[cipher.Length];
                using (var aes = new AesGcm(_key))
                {
                    aes.Decrypt(nonce, cipher, tag, plain);
                }
                return Encoding.UTF8.GetString(plain);
            }
            catch
            {
                return null; // 非 base64 / 换设备 / 密文被改 → 解不开 → 当该条凭据缺失
            }
        }
    }
}
```

- **接法**：让 `PiUnityHostBehaviour` 额外实现 `ISecretProtector`（常驻一个 `AesGcmSecretProtector`，
  `Protect` / `Unprotect` 两行委托给它），之后照第 6 步 `new SessionHost(behaviour.Host, ...)`——
  `SessionHost` 据 `host as ISecretProtector` 自动把凭据落到 `<存档根>/auth.json` 密文，无需改 `SessionHost` 调用点。
- **`AesGcm` 可用性**：`System.Security.Cryptography.AesGcm` 在 Unity 2022.3 的 Mono / IL2CPP 上未必可用
  （部分平台运行时抛 `PlatformNotSupportedException`）；若目标后端没有它，换 BouncyCastle 等纯 C# AES-GCM 实现
  （或 AES-CBC + HMAC-SHA256），只要守住 `ISecretProtector` 的「成功返回可落盘文本、失败返回 `null`、绝不抛」约定即可。
- **安全边界**：`deviceUniqueIdentifier` 派生的是**机器绑定的 key**，不是密码学秘密——只能防「`auth.json` 被单独拷走读明文」，
  防不了能在同一设备同一应用里执行代码的攻击者（Unity 侧没有 DPAPI / Keychain 的等价物）；换设备 / 清应用数据后旧密文解不开，
  表现为该条凭据缺失（重新填 key 即可）。
- 示例**不进本仓库构建**，也不被任何 `.csproj` 引用；按 README 既有约定在 Unity 工程里人工验证（示例形态不参与自动检查）。
