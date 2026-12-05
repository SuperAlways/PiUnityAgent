# 2026-11-13 · S1–S8 与 pi 对齐度审计（结构级）

> **审法**：结构级 / 语义级比对——按"类型、函数、分支、字段"逐个对照，不做逐字节回归，也不重复 S3–S8 已做过行为级审计（那几份的结论见 [`README.md`](README.md)）。
> **两侧基线**：`pi-study/pi`（`packages/ai`、`packages/agent`）↔ `PiUnityAgent/src`（`PiUnityAgent.Ai`、`PiUnityAgent.Core`）。
> **问题**：我们是不是"基本复刻"了 pi？

## 一、判定标准

| 级 | 含义 | 处置 |
|---|---|---|
| **A 同构** | 类型/函数/分支可按名一一对应，语义一致 | 无 |
| **B 等价变形** | 语言或框架导致的形式差异，语义等价 | 记录，不改 |
| **C 缺口** | pi 有、我们没有，且未登记 | 补或登记为 Dn |
| **D 未到阶段** | 已登记为后续阶段，或我们独有的需求 | 按阶段推进 |

## 二、逐项对照

| # | 概念 | pi 落点 | C# 落点 | 判定 |
|---|---|---|---|---|
| 1 | **StopReason 7 值** | `types.ts:489` | `Types/StopReason.cs:9`（Pending/Stop/Length/ToolUse/Error/Aborted/Deferred） | **A** |
| 2 | **Usage / UsageCost** | `types.ts` Usage | `Types/Usage.cs:4,26`（含 CacheWrite1h、Reasoning、TotalFromProvider） | **A** |
| 3 | **Fetch 端口** | `types.ts` Fetch* | `Types/Fetch.cs:12,17,36,47,59,73`（含 BodyFactory、10 种 ErrorKind、IsRetryable） | **A** |
| 4 | **Faux 假 provider** | `providers/faux.ts` | `Providers/Faux/Faux.cs:6-136`、`FauxProvider.cs:9` | **A** |
| 5 | **Deferred** | `DeferredHandle`、`DeferredRequest` | `Types/DeferredHandle.cs:6`、`StreamOptionTypes.cs:32,55,60` | **A** |
| 6 | **Retry 判定与退避** | `utils/retry.ts` | `Utils/Retry.cs:27,105,121,133`（两套正则清单、cap 钳 0 注释都在） | **A** |
| 7 | **Tool + JSON Schema 校验** | `types.ts` Tool、`utils/validation.ts` | `Types/Tool.cs:6`、`Utils/ToolValidation.cs:15`、`Utils/Schema/ToolSchemaValidator.cs:24` | **A** |
| 8 | **10 个 loop 函数位** | `agent/types.ts:193-342` | `Core/Agent/Agent.cs:55-64`、`AgentLoopConfig.cs:11`（含 GetApiKey） | **A** |
| 9 | **双队列** | `getSteeringMessages` / `getFollowUpMessages` 回调 | `Agent.cs:48-49` 两个 `PendingMessageQueue` 对象 | **B** 回调→队列对象，语义等价 |
| 10 | **system 增量与重放** | `utils/transcript.ts:47-102` | `Core/Agent/AgentTranscript.cs:13`（internal 子集，三个函数齐全） | **A**（公开面仍归 D11/S9） |
| 11 | **工具表三档** | `resolveTranscriptTools` | `OpenAiCompletions.cs:2519`（None/Additions/Changes 全有） | **A** |
| 12 | **provider 折叠** | `resolveTranscript` / `collapseSystemMessages` | `AnthropicMessages.cs:2613`、`OpenAiCompletions.cs:2533`、`GoogleGenerativeAi.cs:1679` | **A** |
| 13 | **compat 能力位** | `providers/compat-schema.ts:192-360`（28 字段） | `OpenAiCompletions.cs:23-69`（25 字段） | **C（Minor）** 缺 2 个路由字段 |
| 14 | **缓存策略与计费** | `resolveCacheRetention`、`models.ts:1237` | `AnthropicMessages.cs:978,1205`、`ModelOperations.cs:32-61` | **A** |
| 15 | **S9 预算裁剪 / contextDigest** | pi 无此需求 | 无 | **D** 我们独有的增量 |

**统计**：A = 13，B = 1，C = 1（Minor），D = 1。

## 三、三处差异

### 3.1 C 类：compat 缺 2 个路由字段（Minor）

字段集合做差（归一化大小写后）：

- pi 28 个 ↔ C# 25 个，**C# 是 pi 的严格子集，没有自造开关**；
- 缺的只有 `openRouterRouting`、`vercelGatewayRouting`——用于把请求路由到 OpenRouter / Vercel AI Gateway 的 provider 偏好。

影响：直连官方端点无影响；接聚合网关时无法表达路由偏好。建议登记为 **D24**，随"接第三方网关"一起做。

### 3.2 B 类：双队列的形式差异

pi 给两个**回调**（`getSteeringMessages` / `getFollowUpMessages`），每次主动拉取；C# 给两个**队列对象**（`PendingMessageQueue`），由宿主往里推、loop 里取。

语义等价（都是"loop 到点取一次"），但可观测性不同：pi 的拉取次数在 trace 里天然可见，C# 需要额外埋点。**这不是缺陷，但写 trace 时要注意补。**

### 3.3 台账与实际不符：D11 状态

`docs/05` 与 S3 审计把 D11（transcript 重放辅助）登记为"未开工，S9 承接"。实际 `AgentTranscript.cs` 已在 S8 期间 internal 实现了 `CreateInitialSystemMessage` / `GetCurrentSystemMessage` / `GetCurrentSystemPrompt` 三个函数，只差公开化与 `CollapseSystemMessages` 的公共版本。

建议把 D11 改为"**部分实现（internal），公开面待 S9**"，否则 S9 开工时会重复实现。

## 四、总体判定

**不是"基本复刻"，是"逐函数级移植"。**

理由：15 项里 13 项达到 A（可按名对应），且多处连实现注释都保留了原版出处（`pi retry.ts:7-35`、`pi contentText`、`spec §6.7`）。这种密度只有"按文件对照表推进"才能做到，`_mapping.md` 里也能看到这套工作方式。

但"复刻"和"同步"是两件事，见下。

## 五、结构性风险（比单点缺失更重要）

**我们是快照式移植，pi 还在演进。**

- pi 的 compat 从早期的十几个字段涨到 28 个（新增 `chatTemplateKwargs`、`zaiToolStream`、`thinkingFormat` 多变体），我们停在了某个快照点；
- pi 的 `transcript.ts` 还有 `hasToolRedefinitions`（已标 deprecated）、`TranscriptToolSupport` 三档语义演进；
- 每次 pi 新增端点或改线上形状，我们不会自动知道。

单个字段缺失可以补；**没有回同步机制，差距会单调扩大**。

## 六、建议

| 优先级 | 动作 |
|---|---|
| 高 | 建立"上游巡检"：按月扫 pi 的 `packages/ai`、`packages/agent` 提交，只比对公共类型与 `compat-schema`，产出差异清单 |
| 中 | compat 缺的 2 个路由字段登记 D24（或直接补，成本很小） |
| 中 | 订正 D11 台账状态，避免 S9 重复实现 |
| 低 | 双队列的拉取时点加 trace 埋点（等 S9 的 trace 契约落地时一起做） |

## 七、一句话

> **S1–S8 在结构上已经"长得像 pi 了"，13/15 项可按名对应；真正的差距不在已复刻的部分，而在"pi 继续往前走时我们不知道"。**
