# samples/ — 可复制的示例（L1–L3）与开发期工具（D1）

这里的每个子目录都是一件**成品**，不是库：**只复制子目录**进你自己的工程（或直接在你的 Unity 工程里编译），不引用
`samples/PiUnityAgent.Samples.csproj`，也不要在示例之间 `using` 对方的类型。示例只依赖 `PiUnityAgent.Runtime`（以及它传递的
`Ai` / `Core` 契约），与 mod 作者拿到的视角一致。

> 每个样例目录**自包含**：只复制那个目录就够。`L3_UiProjector/` 里带一份 `IsExternalInit.cs` 垫片（netstandard2.1 编译
> C# 9 位置 record 用；`L1_Encyclopedia/` 与 `L2_ToolPolicy/` 不需要垫片）。如果你的工程已有同名垫片，删掉复制进来的
> `L3_UiProjector/IsExternalInit.cs` 即可（同一程序集里重复定义会 CS0101）。

> 目录落点：本目录在**仓库根** `samples/`（`39` P5.9 产出 / `26` 的 `samples/<Name>`），不是 `25` §三 早期稿写的 `src/PiUnityAgent.Samples/`；
> `25` / `26` 的文档回改在收口时进行（`docs/25` 现阶段仍写旧路径）。

## 索引

| 样例 | 复制哪个目录 | 加哪一行 |
|---|---|---|
| **L1** `EncyclopediaTool` — 只实现 `ITool` 的只读查询工具 | `samples/L1_Encyclopedia/` | `new AgentSessionOptions(key, systemPrompt, new ITool[] { new EncyclopediaTool(entries) })`（第 3 个位置参数 `Tools`） |
| **L2** `ToolPolicyExtension` — `IExtension`：`OnBeforeToolCall` 拦截 + `On(ToolEnded)` 审计 | `samples/L2_ToolPolicy/` | `Extensions = new IExtension[] { new ToolPolicyExtension(new[] { "danger" }) }`（`AgentSessionOptions.Extensions`） |
| **L3** `UiProjector` — 读 `Messages` + Streaming 时合并 `GetCurrentPartialAsync` 的 UI 投影 starter | `samples/L3_UiProjector/` | 无需注册；在 UI 每帧的投影处调 `await new UiProjector(session).ProjectAsync(ct)`（`session` 是 `IAgentSessionRead`） |
| **D1** `ToolDebugDispatcher` + `ToolDebugClient` — 开发期「工具调试桥」：外部脚本经本地 hub 经出站 WS 直调会话工具（不经过模型）、看上下文预览与 trace | `samples/D1_ToolDebugBridge/` | `var dispatcher = new ToolDebugDispatcher(session, new ToolDebugOptions { AllowedTools = new[] { "get_scene" } }); var client = new ToolDebugClient(new Uri("ws://127.0.0.1:17873/ws"), token); await client.StartAsync(ct);` + 宿主每帧 `await client.PumpAsync(dispatcher.HandleAsync, ct)`；外部 hub 见 [`tools/dev-hub/`](../tools/dev-hub/README.md) |

- **L1** 只实现 `ITool` 的 8 个成员，不覆写 `ReconcileAsync`（默认 `Unknown`；只读工具无需回执查询）；`Parameters` 每次返回新的 `JsonObject`。
- **L2** 两个钩子都在后台线程跑，不碰 Unity API；命中黑名单时返回 `BeforeToolCallResult(Block: true, Reason: "工具 <name> 被 ToolPolicy 扩展拦截")`，每次 `ToolEnded` 写一条 `customType = "sample.tool_policy_audit"` 的 custom entry（`{ tool, isError }`，不进模型上下文）。
- **L3** 目录（`UiProjector.cs` + `IsExternalInit.cs` 垫片）整目录复制即自包含；它是 UI 流式的**示范**，不是框架出口：框架不提供 `UiDelta`（D-289）。`ProjectAsync` 每次调用最多取一次 partial；`Status.Phase == Streaming` 且 partial 非空时在末尾合并一条 `Id = "streaming"`、`IsStreaming = true` 的 `ChatItem`，定稿后自然消失。
- **D1** **不是阶梯节点**（D = 开发期工具，不参与 L0–L4 的“往上走”，也不是可交付的 mod 能力）：`ToolDebugDispatcher` 把外部发来的 `{ op, ... }` 请求翻译成对 `IAgentSession` 公开面的调用，四个 op = `tools`（工具目录 + 白名单标记）/ `call`（按白名单直调会话工具，不经过模型）/ `context`（模型此刻可见的上下文预览）/ `trace`（会话消息尾部摘要）；错误码 `bad_request` / `tool_not_allowed` / `unknown_tool` / `tool_failed` / `bridge_failed`。`ToolDebugClient` 是出站 WebSocket 传输：连上先发 hello、断线按 1s → 2s → 5s 退避重连、有界请求队列（默认 64，满则丢最旧）、宿主每帧在主线程调 `PumpAsync` 泵出请求并把响应写回；`connect` 工厂可注入（测试注入内存双工对，默认 `ClientWebSocket` + `Authorization: Bearer`）。外部参考 hub、`probe.py` 与自检脚本见 [`tools/dev-hub/`](../tools/dev-hub/README.md)（`smoke.py` 一键走完整链路）。**白名单是唯一 `call` 边界**：`ToolDebugOptions.AllowedTools` 默认空 = 拒绝一切 `call`；`RunToolAsync` 解析**全注册表**、不受 `SetActiveTools` 约束，所以**只放只读工具**，开发完按下方「删除四步」连同客户端注册一并删掉（D1 不进 `src/`、不进 DLL）。

## L4：改 `src/`（最后手段，不提供示例代码）

只有一种情况该动 `src/`：**框架的机制判断错了**（例如投影规则漏了一种 entry、压缩切点算法有 bug、现有队列策略表达不了你的场景）。

- 动了之后，你就和上游断开了：下次框架修 bug / 加能力，你得**手动合并**——从“插件作者”变成“这份 fork 的维护者”。
- 只想加个字段图方便、换个默认值（那是 L0 配置）、让日志更好看（改你的 UI）——都不该动 `src/`。
- 因此 **L4 没有示例代码**；本目录只到 L3。

## 规则三条（`25` §三；不守就删不干净）

1. **接口跟着示例走**：示例要暴露的接口（如 `IWorldObserver`）定义在示例目录里，不要提前提到 Core。删示例时一起删，mod 业务里 `using` 它的地方立刻编译不过——让编译器当清理检查器。
2. **示例之间只认数据**：两个示例只能通过 `customType` 字符串（session 里的 custom entry）交流，不能 `using` 对方的类型；否则删除粒度从“目录”退化成“整包”。
3. **零静态状态**：示例里不许有 `static` 字段、单例、静态构造函数、`[RuntimeInitializeOnLoad]`。状态一律存在 session 里（`AppendEntry` / `toolResult.Details`），由 `session_start` 重建。

### `customType` 带 `.` 的约定

**带 `.` 的是你的**（`<modid>.<用途>`，如本目录 L2 的 `sample.tool_policy_audit`）；**不带 `.` 的是框架保留的**
（`tool_pending` / `tool_dispatched` / `tool_quarantine` / `model_context_snapshot` / `tool_repeat_advisory` 等）。自己的 `customType` 必须带点，否则会和框架撞名。

## `samples/PiUnityAgent.Samples.csproj` 是干什么的

它只是**本仓库内的集成编译 + 测试**工程（`netstandard2.1` / C# 9，唯一引用 `PiUnityAgent.Runtime`，`IsPackable false`）：

- 跟 `dotnet build` 一起编译，证明“只靠 Runtime 的公开面就能写出样例”；
- 被 `tests/PiUnityAgent.Hosts.Tests` 引用，跑 L1/L2/L3 的工程形态与行为测试。

**mod 作者不引用这个工程**，只复制需要的子目录（SDK 风格工程默认通配编译，复制进去即参与编译，无需改 csproj）。
`src/` 里没有任何一行引用 `Samples`（反向引用是红线）。

## 删除四步（`25` §六）

**作者删自己工程里复制进去的样例**：

1. 删目录：`rm -rf MyMod/Extensions/L2_ToolPolicy/`（或你放的那一层）；
2. 删注册：删 `AgentSessionOptions` / `Extensions` / `Tools` 里对应的那一行（集中注册是四步成立的前提）；
3. 编译：编译器指出所有还引用着示例类型 / 接口的地方；
4. 冒烟：开局 → 对话 → 过月 → 读档。

**本仓库删掉 `samples/`**（四步同理）：

1. 删目录：`samples/L1_Encyclopedia/`、`samples/L2_ToolPolicy/`、`samples/L3_UiProjector/`、`samples/D1_ToolDebugBridge/`（连带 `samples/README.md`）；
2. 删注册：`tests/PiUnityAgent.Hosts.Tests/PiUnityAgent.Hosts.Tests.csproj` 里的 `<ProjectReference Include="..\..\samples\PiUnityAgent.Samples.csproj" />` 一行，以及 `tests/PiUnityAgent.Hosts.Tests/SamplesTests.cs`（引用 `PiUnityAgent.Samples` 的测试，含其中的 D1 调试桥测试）；`Testing/E2ETestKit.cs` 不引用样例，可保留给其它端到端测试；
3. 删工程：`samples/PiUnityAgent.Samples.csproj` 与 `PiUnityAgent.slnx` 里 `/samples/` 的 `<Project Path="samples/PiUnityAgent.Samples.csproj" />` 行；
4. 编译：`dotnet build` 应通过——编译器会指出还有哪个文件在引用 `PiUnityAgent.Samples`，框架 `src/` 一行都不认识它。
