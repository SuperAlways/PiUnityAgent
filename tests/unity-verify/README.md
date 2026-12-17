# tests/unity-verify — Unity 真机验收工程（2026-12-17 补跑留档）

> **不是 dotnet 测试工程**：不进 `PiUnityAgent.slnx`、不参与 `dotnet build` / `dotnet test`。
> 这里是补跑 `docs/superpowers/specs/2026-12-16-P5.9-Hosts与端到端-design.md` §9.3 八条人工清单所用的
> 最小 Unity 工程资产与结果留档（仓库本身没有 `UnityEngine`，所以只能单独放进 Unity 工程）。

## 结论（2026-12-17）

| 运行器 | 环境 | 结果 |
|---|---|---|
| Mono（`BuildMono`） | 团结引擎 Tuanjie 1.11.3（`2022.3.62t20`），Win64 独立 Player | **9/9 PASS** —— `results/mono-verify-results.txt` |
| IL2CPP（`BuildIl2cpp`） | 同上 | **9/9 PASS** —— `results/il2cpp-verify-results.txt` |

- 用的是**团结引擎编辑器**（Tuanjie 1.11.3，`2022.3.62t20`，Unity 2022.3 的中国版分支）。
  本机原版 Unity 2022.3.62f3c1 因 `UnityEntitlementLicense.xml` 离线有效期 2026-12-10 到期、Hub 未登录而无法启动
  （`No valid Unity Editor license found`）——**不是原版 Unity 2022.3 的实测**；原版待许可恢复后可照本目录复跑一次。
- 9 项断言（`Assets/Verify/VerifyRunner.cs` 的 T1–T9，对照 §9.3 的 8 条）：
  - **T1** `ITool.ReconcileAsync` 默认接口实现（IL2CPP DIM，D-277）：不覆写 `ReconcileAsync` 的 `DimProbeTool` 经接口调用返回 `Unknown`。
  - **T2** `PiUnityHostBehaviour` 挂载（`AddComponent` → `Awake` 构造 `Host`）+ `SessionHost(behaviour.Host, new PiSettings(), "w1")` 落盘到
    `Application.persistentDataPath/PiUnityAgent/World_w1/sessions/verify_chat.jsonl`（header `session/w1/verify/chat`，含 `thinking_level_change` + user message）
    + 事件随 `behaviour.Update → Host.Pump() → Drain(64)` 在 ≤1 帧内送达且回调线程 = 主线程（`SetThinkingLevel` 后同帧未收到、下一帧收到）。
  - **T3** 域 B：`GetToolCatalogAsync` 的 `RunsOnMainThread=true`；`RunToolAsync("main_probe")` 经 `behaviour.Update` 泵在 Update 线程（thread 1）执行。
  - **T4** UWR 真流式：`UnityWebRequestTransport → TransportFetch → FetchLlmTransport` 经本地 SSE 脚本（4 段 delta、间隔 300ms）；
    首 partial 51ms（Mono）/ 54ms（IL2CPP），总耗时 1267ms / 1274ms → **非整块缓冲**；`FinalText` 拼接正确；终态 partial `null`。
  - **T5** 运行期主线程工具（工具调用 SSE → `main_probe`）：`ExecuteAsync` 在 Update 线程、执行时 `Phase=WaitingMainThread`、
    run 期间观察到 `session.Status.Phase == WaitingMainThread`（窗口 300ms，帧在推进 47+ 帧）。
  - **T6** 慢流中 `AbortAsync`：`RunResult.Status=Aborted`、`StoppedRun=true`（16ms）。
  - **T7** `SetWorldAsync("w2")`：`WorldId=w2`、收到 `SessionClosing{WorldChanged}`、旧会话再 `RunAsync` 抛异常、新会话落盘 `World_w2/sessions/world_chat.jsonl`、旧档文件保留。
  - **T8** 生命周期：`Destroy` 后计数帧泵冻结（2→2，`behaviour.Update` 停泵）、`Destroy` 同步耗时 0ms、`SessionHost.DisposeAsync` 4–7ms。
  - **T9** D-012：`Ai` / `Core` / `Runtime` / `Hosts` 四个程序集 `GetReferencedAssemblies()` 无 `UnityEngine*` / `Unity.*`
    （另用 DLL 字节串复核：0 命中）。

## 目录

- `Assets/PiUnityAgent/IsExternalInit.cs` — 垫片（UWR unity 源码的 `record` / `init` 需要；Core 走 DLL 方案，其 internal 同名类型不可见）。
- `Assets/Verify/VerifyRunner.cs` — 9 项验收运行器（`Start` 协程；结果写 `verify-results-<backend>.txt`；`Update` 驱动自建 `UnityHost`）。
- `Assets/Verify/VerifyTools.cs` — `MainThreadProbeTool`（`ITool, IMainThreadTool`）/ `DimProbeTool`（不覆写 `ReconcileAsync`）。
- `Assets/Verify/RewriteTransport.cs` — 验收用 URL 重写（`https://api.deepseek.com` → `http://127.0.0.1:18765/sse/{scenario}`；内层仍是真实 `UnityWebRequestTransport`）。
- `Assets/Editor/VerifyBuild.cs` — `BuildMono` / `BuildIl2cpp`（`-executeMethod` 入口；生成场景 `Assets/Scenes/Verify.unity` + 挂 `VerifyRunner`）。
- `sse_server.py` — 本地 mock SSE 服务器（`text` / `toolcall` / `slow` 三个场景；`GET /health`）。
- `Packages/manifest.json` — 精简到内置模块（离线可导入）。
- `results/` — 两份结果文件（`*-verify-results.txt`）与两次 Player 日志（`*-player.log`）。

## 复跑步骤

1. 仓库根 `dotnet build -c Release`；建一个新的 Unity 工程（Unity 2022.3 或团结 2022.3.62t20），装配：
   - `Assets/Plugins/PiUnityAgent/` ← `src/PiUnityAgent.{Ai,Core,Runtime,Hosts}/bin/Release/netstandard2.1/*.dll`
     + `third_party/UnityLlmTransport/src/UnityLlmTransport.{Abstractions,UnityWebRequest.Core}/bin/Release/netstandard2.1/*.dll`
     + NuGet（`lib/netstandard2.0|2.1`）：`System.Text.Json` 8.0.5、`System.Text.Encodings.Web` 8.0.0、
       `System.Runtime.CompilerServices.Unsafe` 6.0.0、`System.Threading.Channels` 8.0.0、`Microsoft.Bcl.AsyncInterfaces` 8.0.0
       （`System.Memory` / `System.Buffers` / `System.Numerics.Vectors` / `System.Threading.Tasks.Extensions` 用引擎自带 shim，不放）。
   - `Assets/PiUnityAgent/` ← `src/PiUnityAgent.Hosts.Unity/PiUnityHostBehaviour.cs`
     + `third_party/UnityLlmTransport/unity/UnityLlmTransport.Hosts.Unity/Runtime/*.cs`
     + `third_party/UnityLlmTransport/unity/UnityLlmTransport.UnityWebRequest/Runtime/*.cs`
     + 本目录 `Assets/PiUnityAgent/IsExternalInit.cs`。
   - `Assets/Verify/` + `Assets/Editor/` + `Packages/manifest.json` ← 本目录同名文件。
2. 首次导入编译：`<Tuanjie.exe | Unity.exe> -batchmode -quit -projectPath <proj> -logFile import.log`（`error CS` 应为 0）。
3. 起 SSE 服务器：`python sse_server.py 0.30`（端口 `18765`；`curl http://127.0.0.1:18765/health` 得 `ok`）。
4. 构建 Mono：`... -batchmode -quit -projectPath <proj> -executeMethod PiUnityAgent.Verify.EditorTools.VerifyBuild.BuildMono -logFile build-mono.log`；
   再构建 IL2CPP：`-executeMethod PiUnityAgent.Verify.EditorTools.VerifyBuild.BuildIl2cpp`（输出 `Builds/<backend>/Verify.exe`）。
5. 运行：`Builds/<backend>/Verify.exe -logFile player.log`（退出码 0 = 全过）；结果落
   `%USERPROFILE%\AppData\LocalLow\DefaultCompany\<工程名>\verify-results-<backend>.txt`。
   **每个 backend 跑之前都重启 `sse_server.py`**：`toolcall` 场景按该场景的请求序号出脚本（第 1 次 tool_calls、第 2 次文本），
   不重启计数器对不上；清 `%USERPROFILE%\AppData\LocalLow\DefaultCompany\<工程名>` 可得到干净状态。

## 踩过的坑（验收工程侧，不是生产缺陷）

1. **SSE 服务器必须 `Transfer-Encoding: chunked`**：HTTP/1.1 + `Connection: close` + 无 `Content-Length` 时，
   `UnityWebRequest` 在流结束后不触发完成（`isDone` 不置位 / `CompleteContent` 不回调）→ run 永远停在 `Streaming`。
   改成 chunked 并写 `0\r\n\r\n` 收尾后两种 backend 都通过（真实服务商走 chunked）。
2. **会话文件懒创建**：非对话 entry（`SetThinkingLevel` / `InjectMessageAsync` / `SetSessionName`）只进 `_pendingSetup` 不建文件，
   首条 user / assistant message 才建。验收里 T2 / T7 都用一条 `RunAsync` 触发落盘（T2 文件出现即 `AbortAsync` 止损，不依赖网络成败）。
3. **协程 CS1626**：带 `catch` 的 `try` 里不能 `yield`。`VerifyRunner.Step` 用 `Drive` 栈手动展开嵌套迭代器统一捕获每步异常
   （否则 `WaitUntil` 抛出的 `TimeoutException` 直接逃到 Unity 协程调度器，整条 `Start` 协程停住、player 不退出）。
4. **两套宿主**：`behaviour.Host` 的 transport 不可替换（胶水固定 `new UnityWebRequestTransport`），所以 T2 / T3 不触网
   （只做本地落盘 / `RunToolAsync`）；UWR 场景用 `RewriteTransport` 包真实 `UnityWebRequestTransport` 挂到自建 `UnityHost`
   （`VerifyRunner.Update` 里 `Pump()`，与胶水 `Update` 的 `Host.Pump()` 等价）。
5. **`UnityCoroutineHost`** 已由 `PiUnityHostBehaviour.Awake` 自动 `AddComponent`（与胶水一致），UWR 场景复用同一个实例。
