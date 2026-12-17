# tests/unity-verify — Unity 真机验收工程（2026-12-17 留档）

> **不是 dotnet 测试工程**：不进 `PiUnityAgent.slnx`、不参与 `dotnet build` / `dotnet test`。
> 这里是 Unity 真机验收所用的最小工程资产、运行器与结果留档（仓库本身没有 `UnityEngine`，只能单独放进 Unity 工程）。
> 对应 `docs/superpowers/specs/2026-12-16-P5.9-Hosts与端到端-design.md` §9.3 八条清单，以及 §11.4 / §11.5 的两次运行。

## 结果总览（2026-12-17）

### 1) 本地 Mock SSE（`sse_server.py`，T1–T9）

| 运行器 | 环境 | 结果 |
|---|---|---|
| Mono（`BuildMono`） | 团结引擎 Tuanjie 1.11.3（`2022.3.62t20`），Win64 独立 Player | **9/9 PASS** —— `results/mono-verify-results.txt` |
| IL2CPP（`BuildIl2cpp`） | 同上 | **9/9 PASS** —— `results/il2cpp-verify-results.txt` |

### 2) 真实模型 API × 5 个编辑器（T1–T10）

真实模型 API（本机 OpenAI 兼容网关，模型 `deepseek-v4.1-flash`）下，逐编辑器各构建 Win64 Player 的 Mono / IL2CPP 两条后端并运行 `VerifyRunner`：

| 编辑器 | 版本 | 后端 | 通过 | 备注（T4 首 partial / 总耗时） |
|---|---|---|---|---|
| Unity 2021.3 | `2021.3.45f1c2` | Mono | **10/10** | 671ms / 3703ms |
| Unity 2021.3 | `2021.3.45f1c2` | IL2CPP | **6/10** | T4 / T5 / T7 / T10 失败 —— Unity 2021.3 IL2CPP AOT 限制（见下） |
| Unity 2022.3（原版） | `2022.3.62f3c1` | Mono | **10/10** | 821ms / 4870ms |
| Unity 2022.3（原版） | `2022.3.62f3c1` | IL2CPP | **10/10** | 657ms / 6640ms |
| 团结引擎 1.11.3 | `2022.3.62t20` | Mono | **10/10** | 1083ms / 2899ms |
| 团结引擎 1.11.3 | `2022.3.62t20` | IL2CPP | **10/10** | 674ms / 3173ms |
| Unity 6 | `6000.3.28f1` | Mono | **10/10** | 822ms / 6336ms |
| Unity 6 | `6000.3.28f1` | IL2CPP | **10/10** | 678ms / 3245ms |
| Unity 6 | `6000.6.8f1` | Mono | **10/10** | 666ms / 10531ms |
| Unity 6 | `6000.6.8f1` | IL2CPP | **10/10** | 559ms / 3159ms |

- 每个 Player 的结果文件在 `results/real-api/<version>-<backend>.txt`（首行 `env|...|realApi=1|gateway=...|model=deepseek-v4.1-flash`）。
- **2021.3.45f1 IL2CPP 的 4 项失败同一根因（判为引擎限制，非 PiUnityAgent 缺陷）**：
  `Attempting to call method 'System.Text.Json.Serialization.Metadata.JsonPropertyInfo`1[[System.Nullable`1[[...ModelThinkingLevel...]]]::.ctor' for which no ahead of time (AOT) code was generated.`
  —— Unity 2021.3 的 IL2CPP 不为「反射创建的、泛型参数为可空值类型的闭合泛型」生成 AOT 代码（`System.Text.Json` 反射元数据需要 `JsonPropertyInfo<ModelThinkingLevel?>`）。同一套 DLL 在 2021.3 Mono 全过、在 2022.3 / 6000.x 的 IL2CPP 全过。
  尝试过 `EditorUserBuildSettings.il2CppCodeGeneration = OptimizeSpeed` 与 `link.xml`（`preserve="all"`），均无效；记录为 **Unity 2021.3 IL2CPP 已知限制**，不在 Runtime 侧绕。
- **真实模式的行为级断言**：T4 用多行中文 prompt 保证多块 delta 且首 partial 明显早于结束（`PartialTextOf` 把 `ThinkingContent` 也算 partial）；T5 提示模型调用 `main_probe`（最多 3 次新会话重试——只在模型没调工具时重试，调了但断言错不重试、如实记）；T6 用长文 prompt 保证 `Streaming` 窗口；T7 新档 run 用短 prompt（`只回复 ok`）；T4/T5/T7/T10 的超时放宽到 60–90s。
- **T10（只在真实 API 模式跑）**：让模型调 `write` 把 `/work/real_note.md` 写成 `hello from real api`，再调 `read` 读回 —— 断言磁盘文件 `persistentDataPath/PiUnityAgent/verify-host/World_w2/work/real_note.md` 存在且内容正确、`read` 的 `ToolResultMessage` 文本一致、工具目录含 5 个 builtin（`Source == Builtin`）。**P6 内置文件工具在 Unity 真机 + 真模型下的端到端闭环。**

## T1–T9 断言（对照 §9.3 的 8 条）

- **T1** `ITool.ReconcileAsync` 默认接口实现（IL2CPP DIM，D-277）：不覆写 `ReconcileAsync` 的 `DimProbeTool` 经接口调用返回 `Unknown`。
- **T2** `PiUnityHostBehaviour` 挂载（`AddComponent` → `Awake` 构造 `Host`）+ `SessionHost(behaviour.Host, new PiSettings(), "w1")` 落盘到
  `Application.persistentDataPath/PiUnityAgent/World_w1/sessions/verify_chat.jsonl`（header `session/w1/verify/chat`，含 `thinking_level_change` + user message）
  + 事件随 `behaviour.Update → Host.Pump() → Drain(64)` 在 ≤1 帧内送达且回调线程 = 主线程（`SetThinkingLevel` 后同帧未收到、下一帧收到）。
- **T3** 域 B：`GetToolCatalogAsync` 的 `RunsOnMainThread=true`；`RunToolAsync("main_probe")` 经 `behaviour.Update` 泵在 Update 线程（thread 1）执行。
- **T4** UWR 真流式：`UnityWebRequestTransport → TransportFetch → FetchLlmTransport` 经本地 SSE 脚本（4 段 delta、间隔 300ms）；
  Mock 首 partial 51ms（Mono）/ 54ms（IL2CPP），总耗时 1267ms / 1274ms → **非整块缓冲**；`FinalText` 拼接正确；终态 partial `null`。
  真实 API 下首 partial 0.56–1.08s vs 总 2.9–10.5s（见上表）。
- **T5** 运行期主线程工具（工具调用 SSE → `main_probe`）：`ExecuteAsync` 在 Update 线程、执行时 `Phase=WaitingMainThread`、
  run 期间观察到 `session.Status.Phase == WaitingMainThread`（真实 API 帧推进 137–237 帧）。
- **T6** 慢流中 `AbortAsync`：`RunResult.Status=Aborted`、`StoppedRun=true`（16–17ms）。
- **T7** `SetWorldAsync("w2")`：`WorldId=w2`、收到 `SessionClosing{WorldChanged}`、旧会话再 `RunAsync` 抛异常、新会话落盘 `World_w2/sessions/world_chat.jsonl`、旧档文件保留。
- **T8** 生命周期：`Destroy` 后计数帧泵冻结（2→2，`behaviour.Update` 停泵）、`Destroy` 同步耗时 0ms、`SessionHost.DisposeAsync` 4–7ms。
- **T9** D-012：`Ai` / `Core` / `Runtime` / `Hosts` 四个程序集 `GetReferencedAssemblies()` 无 `UnityEngine*` / `Unity.*`
  （另用 DLL 字节串复核：0 命中）。

## 目录

- `Assets/PiUnityAgent/IsExternalInit.cs` — 垫片（UWR unity 源码的 `record` / `init` 需要；Core 走 DLL 方案，其 internal 同名类型不可见）。
- `Assets/Verify/VerifyRunner.cs` — 验收运行器（`Start` 协程；结果写 `verify-results-<backend>.txt`；`Update` 驱动自建 `UnityHost`；环境变量开关 Mock / 真实 API 两模式）。
- `Assets/Verify/VerifyTools.cs` — `MainThreadProbeTool`（`ITool, IMainThreadTool`）/ `DimProbeTool`（不覆写 `ReconcileAsync`）。
- `Assets/Verify/RewriteTransport.cs` — Mock 模式 URL 重写（`https://api.deepseek.com` → `http://127.0.0.1:18765/sse/{scenario}`；内层仍是真实 `UnityWebRequestTransport`）。
- `Assets/Verify/RealGatewayTransport.cs` — 真实 API 模式 URL + 模型名重写（`https://api.deepseek.com` → 网关 `/v1`；请求体 `model` 由 `deepseek-flash` 改为网关模型；内层仍是真实 `UnityWebRequestTransport`）。
- `Assets/Editor/VerifyBuild.cs` — `BuildMono` / `BuildIl2cpp`（`-executeMethod` 入口；生成场景 `Assets/Scenes/Verify.unity` + 挂 `VerifyRunner`；2021.3 兼容守卫）。
- `sse_server.py` — 本地 mock SSE 服务器（`text` / `toolcall` / `slow` 三个场景；`GET /health`）。
- `Packages/manifest.json` — 精简到内置模块（离线可导入）。
- `results/` — Mock 两份结果与玩家日志（`*-verify-results.txt` / `*-player.log`）+ `results/real-api/` 十份真实 API 结果（5 编辑器 × 2 后端）。

## 复跑步骤

1. 仓库根 `dotnet build -c Release`；建一个新的 Unity 工程（对应编辑器版本），装配：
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
   - `ProjectSettings/ProjectVersion.txt` 写对应编辑器版本（别拿 Tuanjie 生成的工程直接开原版 Unity，见坑 6）。
2. 首次导入编译：`<Unity.exe | Tuanjie.exe> -batchmode -quit -projectPath <proj> -logFile import.log`（`error CS` 应为 0）。
3. 运行模式二选一：
   - **Mock**：起 `python sse_server.py 0.30`（端口 `18765`；`curl http://127.0.0.1:18765/health` 得 `ok`），直接跑 Player（不设环境变量）。
   - **真实 API**：配好网关后设环境变量再跑 Player——
     `PIUA_REAL=1`（开真实模式；不设 = Mock）、`PIUA_API_KEY=<网关 key>`、`PIUA_GATEWAY=http://127.0.0.1:8080/v1`（默认值同）、`PIUA_MODEL=deepseek-v4.1-flash`（默认值同）。key 只经环境变量传入，不写进工程。
4. 构建 Mono：`... -batchmode -quit -projectPath <proj> -executeMethod PiUnityAgent.Verify.EditorTools.VerifyBuild.BuildMono -logFile build-mono.log`；
   再构建 IL2CPP：`-executeMethod PiUnityAgent.Verify.EditorTools.VerifyBuild.BuildIl2cpp`（输出 `Builds/<backend>/Verify.exe`）。
5. 运行：`Builds/<backend>/Verify.exe -logFile player.log`（退出码 0 = 全过）；结果落
   `%USERPROFILE%\AppData\LocalLow\DefaultCompany\<工程名>\verify-results-<backend>.txt`。
   **Mock 模式每个 backend 跑之前都重启 `sse_server.py`**：`toolcall` 场景按该场景的请求序号出脚本（第 1 次 tool_calls、第 2 次文本），
   不重启计数器对不上；清 `%USERPROFILE%\AppData\LocalLow\DefaultCompany\<工程名>` 可得到干净状态（真实模式同样建议清）。

## 踩过的坑（验收工程侧，不是生产缺陷）

1. **SSE 服务器必须 `Transfer-Encoding: chunked`**：HTTP/1.1 + `Connection: close` + 无 `Content-Length` 时，
   `UnityWebRequest` 在流结束后不触发完成（`isDone` 不置位 / `CompleteContent` 不回调）→ run 永远停在 `Streaming`。
   改成 chunked 并写 `0\r\n\r\n` 收尾后两种 backend 都通过（真实服务商走 chunked）。
2. **会话文件懒创建**：非对话 entry（`SetThinkingLevel` / `InjectMessageAsync` / `SetSessionName`）只进 `_pendingSetup` 不建文件，
   首条 user / assistant message 才建。验收里 T2 / T7 都用一条 `RunAsync` 触发落盘（T2 文件出现即 `AbortAsync` 止损，不依赖网络成败）。
3. **协程 CS1626**：带 `catch` 的 `try` 里不能 `yield`。`VerifyRunner.Step` 用 `Drive` 栈手动展开嵌套迭代器统一捕获每步异常
   （否则 `WaitUntil` 抛出的 `TimeoutException` 直接逃到 Unity 协程调度器，整条 `Start` 协程停住、player 不退出）。
4. **两套宿主**：`behaviour.Host` 的 transport 不可替换（胶水固定 `new UnityWebRequestTransport`），所以 T2 / T3 不触网
   （只做本地落盘 / `RunToolAsync`）；UWR 场景用 `RewriteTransport`（Mock）或 `RealGatewayTransport`（真实）包真实 `UnityWebRequestTransport` 挂到自建 `UnityHost`
   （`VerifyRunner.Update` 里 `Pump()`，与胶水 `Update` 的 `Host.Pump()` 等价）。
5. **`UnityCoroutineHost`** 已由 `PiUnityHostBehaviour.Awake` 自动 `AddComponent`（与胶水一致），UWR 场景复用同一个实例。
6. **Tuanjie 生成的 `.meta` 是 base64 形态 GUID**：原版 Unity 2022.3 / 2021.3 / 6000.x 读不了 → 插件被忽略、脚本编译报缺失引用。
   解决：在 Tuanjie 工程模板之外建副本时，删掉 `Assets/**.meta` 与 `Library/` 让目标编辑器重新生成。
7. **6000.6.8f1 缺部分内置模块**（如 `com.unity.modules.vr`）：`Packages/manifest.json` 里只保留该编辑器 `BuiltInPackages` 实际存在的模块，否则报 invalid dependencies。
8. **2021.3 无 `PlayerSettings.SetIl2CppCodeGeneration`**：`VerifyBuild.cs` 用 `#if UNITY_2022_1_OR_NEWER` 守卫，2021.3 走 `EditorUserBuildSettings.il2CppCodeGeneration = OptimizeSpeed`。
9. **真实模式短回答只有一个流块**：T4 的「首 partial 早于结束」用 `请用中文写五句话，每句一行，描写秋天的山林` 保证多块 delta。
