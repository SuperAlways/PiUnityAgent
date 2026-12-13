# PORTING · 上游 pi → PiUnityAgent 映射

> **用途**：逐文件追踪移植状态；每次同步参考源后更新版本卡与状态。
> **行为真相源**：最新原版 pi（TypeScript）。
> **C# 语言映射参考**：Pi.NET（`pi-study/pi.net`），只参考语言写法，不参考业务语义。
> **⚠️ 适用范围**：这套纪律是给**迁移**用的（把 pi 的某个文件翻成 C#）。**`Runtime` 不是迁移**——它的需求来自 `17`–`29`，见 [`32-构建期判据链`](docs/32-构建期判据链.md)。
> **状态图例**：⬜ 待做 / 🟡 子集或改编 / ✅ 已移植并验证 / ⛔ 不移植。

> **⚠️ 状态列以代码为准。** 判定前先 `ls` / `wc -l` 对应文件，不要信这一列——它曾在 2026-12-05 被查出把本仓最大的实现（`OpenAiCompletions.cs` 3520 行）标成「待做」。

---

## 0. 版本卡（每个模块/批次开工前更新）

| 参考 | 本地版本 | commit | 日期 | 备注 |
|---|---|---|---|---|
| 原版 pi | `v1.5.0` | `f9a263655` | 2026-11-02 | 已同步；v1.3.0 → v1.5.0 共 389 commits |
| Pi.NET | `main`（无新 tag，最新 tag `v1.4.5`） | `2d6757b` | 2026-11-05 | `v1.4.5` 之后 40 commits；其 docs 对齐上游 v1.5.0 |
| UnityLlmTransport | Phase 0–6 完成（`VERSION 0.6.0`） | `4c0cc4b` | 2026-11-08 | 通讯底座；B 方案下由 Host 适配器消费；UWR/HttpClient/WebSocket/Auth/SSE/Abstractions；Phase 2 四版本 × Mono/IL2CPP 8 组 15/15（含 2022.3.62f3c1）；正式打包另行评估 |

**上游增量（v1.3.0 → v1.5.0，M1 相关）**：

- `packages/agent/src`：4 个文件变更（`agent-loop.ts`、`agent.ts`、`proxy.ts`、`types.ts`），+50/−16 行。
- `packages/ai`：`types.ts`、`utils/transcript.ts`、`utils/retry.ts`、`providers/faux.ts`、`api/anthropic-messages.ts`、`api/openai-completions.ts` 均有变更。
- **M1 开工前按 v1.5.0 重读上述文件**，不要沿用 v1.3.0 的印象。

同步命令见 `sop/02-参考源同步-2026-11-05.md`。

---

## 1. M1 · PiUnityAgent.Ai（pi-ai 子集）

> **S1/S2/S3 状态（2026-11-08）**：S1 消息/内容、S2 事件流、S3 Provider/Faux 初版已合 `main`；S3 对齐返工 v2（IProvider/Fetch 端口/Auth 类型/LazyStream）已合 `main`；S3 v3 偏离补齐（Auth 全套形状/API Key 路径/ModelsError/ProviderFactory/ClientIdentity/Observer/Options 严格化）已在 `feature/s3-v3-deviation` 完成，独立审查 PASS 后合 `main`。详见 `docs/learning/S1-*`、`S2-*`、`S3-*` 与 v2 补充篇（含 v3 段）。

| 上游文件 | 我们的文件 | 状态 | 偏离说明 |
|---|---|---|---|
| `packages/ai/src/types.ts` | `src/PiUnityAgent.Ai/Types/*.cs` | ✅ | S1 消息/内容类型、S2 事件、S3 Model/选项均已落地；S3 返工 v2 补 `FetchFunction` 端口与形状对齐；v3 补 `StreamOptions.TransformHeaders/OnPayload`、`ClientIdentity`（UserAgentMode/Attribution/Version）、`ImagesOptions`/`ClassifierOptions`，删 `StreamOptions.BaseUrl/StopSequences` |
| `packages/ai/src/utils/event-stream.ts` | `src/PiUnityAgent.Ai/Events/*` | ✅ | S2 完成：12 事件 + EventStream + AssistantMessageEventStream；单消费者 |
| `packages/ai/src/utils/transcript.ts` | `src/PiUnityAgent.Ai/Types/TranscriptNormalization.cs` | ✅ | `normalizeContext` 折叠 system prompt/tools；重放辅助 D11 后置 |
| `packages/ai/src/utils/retry.ts` | `src/PiUnityAgent.Ai/Utils/Retry.cs` | ✅ | S8/D17：助手轮次重试（错误分类/指数退避/回调/取消）；pi 的 agent-core 不消费，调用方 2A；C# 侧另加 1s 正则超时（.NET 无内置回溯保护） |
| `packages/ai/src/utils/estimate.ts` | `src/PiUnityAgent.Ai/Tokens/Estimate.cs` | ⬜ | **未建**：`Tokens/Estimate.cs` 不存在，`grep -rn "EstimateTokens\|class Estimate" src` 零命中；粗略 token 估算仍待做 |
| `packages/ai/src/utils/abort.ts` | `src/PiUnityAgent.Ai/Reliability/Abort.cs` | ⬜ | **未建**：`Reliability/Abort.cs` 不存在，全仓无 Abort 类型（仅 `OAuthHttp.cs:19` 注释提及 `AbortSignal.timeout`）；以 `CancellationToken` 替代 |
| `packages/ai/src/types.ts`（`fetch?`） | `src/PiUnityAgent.Ai/Types/Fetch.cs` | ✅ | S3 返工 v2：自有 `FetchFunction` 端口（B 方案）；Host 适配器在 S13/S4 |
| `packages/ai/src/api/openai-completions.ts` | `src/PiUnityAgent.Ai/Api/OpenAiCompletions.cs` | ✅ | `OpenAiCompletions.cs` 3520 行（上游 v1.5.0 1728 行）：`Stream`/`StreamSimple`/`Streams`，reasoning 三字段 + 流式工具调用；repair 落在 `Api/ToolCallArguments.cs`；v1.8 收口见 `51d304d` |
| `packages/ai/src/api/anthropic-messages.ts` | `src/PiUnityAgent.Ai/Api/AnthropicMessages.cs` | ✅ | `AnthropicMessages.cs` 3265 行 + `AnthropicMessageThreads.cs` 336 行（上游 1686 行）：`cache_control` 8 处、thinking/redacted_thinking、adaptive thinking beta 均落地 |
| `packages/ai/src/providers/faux.ts` | `src/PiUnityAgent.Ai/Providers/Faux/*` | ✅ | S3 Faux：脚本队列/确定性分块；Deferred 行为 S8/D3 已完成（见 3C） |
| `packages/ai/src/models.ts` | `src/PiUnityAgent.Ai/Providers/Models.cs` | ✅ | S3 v3：门面形状补齐（ModelsError/FilterAllModels/transformHeaders/observer 挂点/CreateModelsOptions）+ API Key 认证/可用性路径；刷新 D2（S4）与 Deferred D3（S8）已完成；图片 D4、分类 D5 后置（C） |
| `packages/ai/src/index.ts` | — | ⛔ | C# 不建 barrel |
| `packages/ai/src/auth/**`、`oauth*.ts` | `src/PiUnityAgent.Ai/Providers/Auth/` | ✅ | S3 v3 形状：ModelAuth/AuthResult（ModelAuth+Env+Source）/AuthCheck（Type 必填）/CredentialStore（Read/List/Modify/Delete；modify null=不变）/IAuthContext/ApiKeyAuth/OAuthAuth（ToAuth，无 Logout）；OAuth 行为 C 后置 D1/D7 |
| `packages/ai/src/images*`、`classify*` | `src/PiUnityAgent.Ai/Types/ImagesTypes.cs`、`ClassifierTypes.cs`、`Providers/ProviderCapabilities.cs`、`Providers/ProviderStreams.cs` | 🟡 | 类型 + 能力接口（`IImagesProvider`/`IClassifierProvider`）+ `ProviderImages`/`ProviderClassifier` + `ImagesOptions`/`ClassifierOptions`；`Models` stub；真实实现 D4/D5 后置（C） |
| `packages/ai/src/api/vertex-ai.ts`、`bedrock*`、`mistral*`、`google*` | — | ⛔ | 非目标 provider |

---

## 2. M1 · PiUnityAgent.Core（pi-agent-core）

| 上游文件 | 我们的文件 | 状态 | 偏离说明 |
|---|---|---|---|
| `packages/agent/src/agent-loop.ts` | `src/PiUnityAgent.Core/Agent/AgentLoop*.cs`、`ToolExecution.cs` | ✅ | S7（§3B）：`AgentLoop.cs` 132 + `.Run.cs` 193 + `.Stream.cs` 183 + `.Identity.cs` 10 + `ToolExecution.cs` 501 = 1019 行（上游 959 行）；原登记的 `Core/AgentLoop.cs` 从未存在，已改指 `Agent/` |
| `packages/agent/src/agent.ts` | `src/PiUnityAgent.Core/Agent/Agent.cs`（+ `Agent.Run.cs`、`Agent.Queues.cs`） | ✅ | S8（§3C）：325 + 161 + 114 = 600 行（上游 623 行），状态/双队列/订阅分别在 `Agent.cs`/`Agent.Queues.cs`；原登记的 `Core/Agent.cs` 不存在 |
| `packages/agent/src/stream-fn.ts` | `src/PiUnityAgent.Core/Agent/DefaultStreamFn.cs` | ✅ | S7（§3B）：26 行（上游 20 行），`Set`/`Get`/`IsConfigured`，未配置时的报错文案逐字同 stream-fn.ts；原登记的 `Core/StreamFn.cs` 不存在 |
| `packages/agent/src/proxy.ts` | `src/PiUnityAgent.Core/Proxy.cs` | ⬜ | **未建**：`Core/Proxy.cs` 不存在；`DefaultStreamFn.cs:3` 留有 `TODO(后续扩展, D22)`，§3B 同记「后续扩展」；可后置，先保留接口 |
| `packages/agent/src/types.ts` | `src/PiUnityAgent.Core/Agent/*.cs`、`src/PiUnityAgent.Core/Tools/*.cs` | ✅ | 上游 types.ts 28 个导出中 24 个有 C# 对应（`AgentContext`/`AgentEvent`/`AgentState`/`AgentOptions`/`AgentLoopConfig`/`QueueMode`/`ToolExecutionMode`/`PrepareRequest*`/`AgentTurnContext`/`FinishTurn`；`Tools/` 下 `AgentTool`/`AgentToolResult`/`AgentToolUpdateCallback`；另有 `Ai/Types/StreamFn.cs`、`ThinkingLevel.cs`）；TS 专有别名 `AgentMessage`/`AgentToolCall`/`AgentToolParams`/`CustomAgentMessages` 无同名类型，由 `Message` 联合与泛型 `AgentTool` 覆盖；原登记的 `Core/Types/` 目录不存在 |
| `packages/agent/src/index.ts` | — | ⛔ | C# 不建 barrel |

---

## 3. 2A · PiUnityAgent.Runtime（coding-agent 机制）

| 上游文件 | 我们的文件 | 状态 | 偏离说明 |
|---|---|---|---|
| `packages/coding-agent/src/core/session-manager.ts` | `src/PiUnityAgent.Runtime/Session/SessionManager.cs` | ⬜ | **未建**：`PiUnityAgent.Runtime` 工程 0 个 `.cs`（仅 csproj/bin/obj），`Session/SessionManager.cs` 不存在，全仓无 `SessionManager` 类；JSONL 树/branch/fork 全缺 |
| `packages/coding-agent/src/core/agent-session.ts` | `src/PiUnityAgent.Runtime/AgentSession.cs` | 🟡 | 只取会话编排，不取 CLI |
| `packages/coding-agent/src/core/system-prompt.ts` | `src/PiUnityAgent.Runtime/Context/SystemPrompt.cs` | ⬜ | **未建**：`Context/SystemPrompt.cs` 不存在，全仓无 `SystemPrompt` 类；分段 prompt 全缺 |
| `packages/coding-agent/src/core/compaction/compaction.ts` | `src/PiUnityAgent.Runtime/Compaction/Compaction.cs` | ⬜ | **未建**：`Compaction/Compaction.cs` 不存在，全仓无 `Compaction` 类；阈值/摘要/保留全缺 |
| `packages/coding-agent/src/core/compaction/branch-summarization.ts` | `src/PiUnityAgent.Runtime/Compaction/BranchSummarization.cs` | ⬜ | **未建**：`Compaction/BranchSummarization.cs` 不存在，全仓无 `BranchSummarization` 类；分支摘要全缺 |
| `packages/coding-agent/src/core/skills.ts` | `src/PiUnityAgent.Runtime/Skills/Skills.cs` | ⬜ | **未建**：`Skills/Skills.cs` 不存在，全仓无 `Skills` 类；SKILL.md 发现/按需加载全缺 |
| `packages/coding-agent/src/core/prompt-templates.ts` | `src/PiUnityAgent.Runtime/Prompts/PromptTemplates.cs` | ⬜ | **未建**：`Prompts/PromptTemplates.cs` 不存在，全仓无 `PromptTemplates` 类；文件式模板全缺 |
| `packages/coding-agent/src/core/extensions/types.ts` | `src/PiUnityAgent.Runtime/Extensions/ExtensionTypes.cs` | ⬜ | **未建**：`Extensions/ExtensionTypes.cs` 不存在，全仓无 `ExtensionTypes` 类；事件/工具/命令契约全缺 |
| `packages/coding-agent/src/core/extensions/runner.ts` | `src/PiUnityAgent.Runtime/Extensions/ExtensionRunner.cs` | ⬜ | **未建**：`Extensions/ExtensionRunner.cs` 不存在，全仓无 `ExtensionRunner` 类；生命周期/派发全缺 |
| `packages/coding-agent/src/core/extensions/loader.ts` | `src/PiUnityAgent.Runtime/Extensions/ExtensionLoader.cs` | 🟡 | Unity 编译期注册；后端 ALC |
| `packages/coding-agent/src/core/resource-loader.ts` | `src/PiUnityAgent.Runtime/Resources/ResourceLoader.cs` | ⬜ | **未建**：`Resources/ResourceLoader.cs` 不存在，全仓无 `ResourceLoader` 类；资源发现/诊断全缺 |
| `packages/coding-agent/src/core/package-manager.ts` | `src/PiUnityAgent.Runtime/Resources/PackageManager.cs` | 🟡 | 简化为文件夹/DLL 包 |
| `packages/coding-agent/src/core/tools/**` | — | ⛔ | bash/read/write/edit/grep/find 不搬 |
| `packages/coding-agent/src/cli*`、`modes/**`、`tui/**` | — | ⛔ | 不做 CLI/TUI |

---

## 3A. S6 工具契约补充映射（2026-11-09）

| pi 源 | 我们的落点 | 状态 |
|---|---|---|
| `packages/agent/src/types.ts`（工具段 `AgentTool/AgentToolResult/AgentToolUpdateCallback`） | `src/PiUnityAgent.Core/Tools/*` | ✅ S6 |
| `packages/ai/src/utils/validation.ts` | `src/PiUnityAgent.Ai/Utils/ToolValidation.cs` | ✅ S6 |
| `packages/schema/src/*`（compiler/coerce/checks/explain/formats/resolver） | `src/PiUnityAgent.Ai/Utils/Schema/*`（internal 子集） | 🟡 S6（D21 缺三项） |

---

## 3B. S7 Agent Loop 补充映射（2026-11-09）

| pi 源 | 我们的落点 | 状态 |
|---|---|---|
| `packages/agent/src/agent-loop.ts` | `src/PiUnityAgent.Core/Agent/*` | ✅ S7 |
| `packages/agent/src/stream-fn.ts` | `src/PiUnityAgent.Core/Agent/DefaultStreamFn.cs` | ✅ S7 |
| `packages/agent/src/proxy.ts` | —（D22） | 🟡 后续扩展 |
| `packages/ai/src/utils/streaming-json.ts`、`json-parse.ts` | `src/PiUnityAgent.Ai/Utils/{StreamingJson,JsonParse}.cs` | ✅ S7/D16 |

---

## 3C. S8 Agent 门面补充映射（2026-11-09）

| pi 源 | 我们的落点 | 状态 |
|---|---|---|
| `packages/agent/src/agent.ts` | `src/PiUnityAgent.Core/Agent/Agent.cs` + `Agent.Run.cs` + `Agent.Queues.cs` | ✅ S8 |
| `packages/ai/src/utils/retry.ts` | `src/PiUnityAgent.Ai/Utils/Retry.cs` | ✅ S8/D17 |
| `packages/ai/src/models.ts`（deferred 段） | `src/PiUnityAgent.Ai/Providers/Models.Capabilities.cs` | ✅ S8/D3 |
| `packages/ai/src/providers/faux.ts`（deferred 段） | `src/PiUnityAgent.Ai/Providers/Faux/FauxProvider.cs` | ✅ S8/D3 |

---

## 4. 偏离登记规则

1. 任何**改名、拆分、裁剪**都写进本表"偏离说明"，不静默处理。
2. 语义偏离必须同时写进 `docs/decisions/` 决策日志。
3. 上游新增文件：先判断是否在范围内；不在范围标 ⛔，在范围标 ⬜。
4. 每个模块完成时，把相关行从 ⬜/🟡 更新为 ✅，并附验证方式（单测/对照）。
