# PROGRESS · 进展与路线

> **状态**：**v1.0（2026-12-04 建立）**。这份文档回答四个问题：**我们现在在哪一段、已经定死了什么、下一步做什么、有哪些已知风险。**
> **与其它导航的分工**：`README` = 有什么文档（索引）；`TODO` = 还没落定的具体条目；**本文 = 阶段与顺序**（现在走到哪、为什么是这个顺序）。三者不重复。
> **维护规则**：每完成一个阶段回来改一次；**新结论先进 `DECISIONS`，本文只引用编号**。

---

## 一、一句话现状

> **`Ai` 与 `Core` 已完成 v1.8 对齐（2026-12-05 收尾）；`Runtime` 的设计文档 `17`–`23` 全部定稿、`24-a` 骨架表已出；当前转入「Runtime 的需求界定」。**

| 层 | 代码 | 文档 | 状态 |
|---|---|---|---|
| `Ai`（对标 `pi-ai`） | ✅ 22.9k 行 | `PRINCIPLES` §6 的偏离清单 | **已对齐 v1.8**（19 个提交，`51d304d`–`8e4e27d`） |
| `Core`（对标 `pi-agent-core`） | ✅ 2.5k 行 · 1329 单测 | `upstream/` 巡检基线 | **已对齐 v1.8**（#9986 修完） |
| **`Runtime`**（对标 `coding-agent` 的 core） | ⬜ **0 个 `.cs`** | `17`–`24` | **下一阶段：需求界定** |

**注意**：`Runtime` 是"暂定名"，语义已钉死为 `coding-agent` 的 core 部分（D-160）。

---

## 二、当前阶段：设计期的哪一段

按 `27` 的五级能力，**我们在给 R1 / R2 / R3 定形状**，还没进实现。

| 阶段 | 内容 | 状态 |
|---|---|---|
| **P0 判据** | `PRINCIPLES` / `DECISIONS` / `ANTI-PATTERNS` | ✅ 持续维护（179 条决策 / 13 条反例） |
| **P1 前提** | `12` 范围 · `14` 线程 · `15` 方法 · `17` 总体架构 | ✅ 冻结 |
| **P2 契约** | `18` 装配 · `19` 53 成员 · `20` 会话与状态 · `21` 事件 · `23` 运行期 | ✅ **全部定稿** |
| **P3 收口** | `24-a` 骨架表 | ✅ v0.3 |
| **P4 DTO** | `24-b` 约 46 个类型 | ⬜ **下一步** |
| **P5 实现** | 写 `Runtime` | ⬜ 未开始 |

**P2 → P3 的转折点**是 2026-12-04：`24-a` 用一张 53 行 × 六列的表，把"每个成员归哪层、怎么拿数据、转发给谁"一次算清，同时暴露了 `R2×Control=19` 扎堆和三处面层错位。

---

## 三、已经定死的东西（防止重复讨论）

**这一节是本文最重要的部分。** 下面每条都是讨论过、有决策编号的结论，**不要再重新讨论**；要推翻请先看 `DECISIONS` 里的理由。

### 3.1 分层（`27` / D-160~D-164 / D-174~D-175）

| 结论 | 编号 |
|---|---|
| 五级纵向能力：`Ai → Core → R1 事实 → R2 契约 → R3 装配`，依赖单向 | D-160 |
| **三个层各回答一个问题：有没有（R3）/ 对不对（R2）/ 留得住吗（R1）** | D-175 |
| 判据是**改错的代价**（坏存档 / 坏编译 / 改配置），不是抽象高低 | D-162 |
| **"层"判"判断逻辑归谁"，不是"数据最终落到哪"**——后者会让 53 个成员全塌进 R1 | D-175 |
| `Hosts` 是**横向出口**，不是第 0 层 | D-160 |
| 作者区与 `samples/` **不是层**：只依赖注册面、不被框架依赖、可整目录删 | D-161 |
| 样例升进 R2 的条件：两个以上 mod 各自实现**且需要互通** | D-164 |
| `Admin` 面**不拆接口**，加"子类"列（装配 3 / 生命周期 1 / 运维 4） | D-174 |

### 3.2 身份与迁移（`27` §1）

| 结论 | 编号 |
|---|---|
| **一个不变三个变**：机制照搬；使用者 / 运行时 / 交付三变，**只有"运行时"要逐条举证** | D-180 |
| **两个身份**：低层"你调框架"（封装），R3"框架调你"（扩展）——分界是 IoC | D-181 |
| **三个差异**：产品 / 结构 / 使用，且三者是因果链不是并列 | D-182 |
| `ITool` 是**必需的第三层**（`Core.AgentTool.Execute` 没有 `ctx`），不是重复造概念 | D-168 |

### 3.3 会话与状态（`20`）

| 结论 | 编号 |
|---|---|
| 布局 `sessions/World_<worldId>/<key>.jsonl`；三层标识落在目录/文件名/header，**不是三层嵌套目录** | — |
| **11 种 entry 全搬，0 新增字段**（`Anchor` 外置为 `samples/Checkpoints`） | — |
| 投影输入是 **`窗口 + 基线`** 不是全量（唯一实质偏离） | D-135 |
| 投影四函数 + DTO **全部可挪 Pi.NET**，唯一改造点是输入形状 | — |
| **索引要全量（轻量元数据），窗口只决定"加载谁的完整内容"** | — |
| 六种内存结构；判据：**能从磁盘重算的不当状态，重算不出来的必须存** | — |
| **零个元数据文件**（`manifest` / `names.json` / `anchors.json` 全砍） | — |

### 3.4 事件（`21`）

| 结论 | 编号 |
|---|---|
| **24 种事件** = 7 转译 + 3 摘掉 + 17 新增 | — |
| 三条通道：`UiDelta`（字，高频可丢）/ `Messages`（态，COW）/ `Subscribe`（事，低频） | — |
| **离散发事件，连续读快照**；**名字有 event 不算数，看签名有没有返回值** | A-11 |
| `EntryAppended` **只带摘要**（队列有界 1024，带正文内存不可控；UI 从 `Messages` 取） | D-169 |
| 嵌套工具**照搬**（`NestedToolCalls` 已在 `Ai.Types`） | D-170 |
| 重试是**三个时刻**（排定 / 开始 / 结束），不是两个 | D-171 |
| `queue_update` 不发，理由是**没有消费者**（插话发起方总知道自己插了） | D-172 |
| **事件是指针不是载荷**——带"消费者下一步不会再问"的最小集合 | — |
| `custom` 不发 `EntryAppended`；不补 `SessionClosed` | D-165 / D-166 |

### 3.5 运行期（`23`）

| 结论 | 编号 |
|---|---|
| **每一个 `tool_call` 必须有对应的 `tool_result`**（上游 #9986） | D-177 |
| `AbortAsync` 一把抓、等一次 `TryCommit` 收口、**不接 `ct`** | — |
| `ToolResult` 的 `SideEffect` / `Replay` / `ReconcileAsync` 是 Unity 特有的**真偏离**（已举证） | D-168 |
| 关闭五步顺序不能换；必须是 `IAsyncDisposable` | — |
| `ReloadAsync` 之后**不发事件**（pi 也没有 `resources_reloaded`） | D-178 |

### 3.6 语言与工程

| 结论 | 编号 |
|---|---|
| **语言版本按"谁编译"分**：`Ai`/`Core`/`Runtime` 走 `dotnet build`；`Hosts.Unity` 与 **mod 代码**走 Unity（**C# 9**） | D-173 |
| `AgentSessionOptions` 用**位置参数**不用 `required` | D-173 |
| **源码交付 ≠ 在 Unity 里编译**（作者 build 三个 DLL，只把 `Hosts.Unity` 的 `.cs` 放进 Unity） | D-173 |

---

## 四、下一步：顺序与理由

**v1.8 对齐已收尾（2026-12-05）**：19 个提交，`Ai` 与 `Core` 都对齐到 `v1.8.0`/`153cf33`；1329 个单测全绿。**遗留两条进 `TODO` #18 / #19**（`Retry` 无超时、`ErrorMessage` 无上界），都不阻塞当前，但 **#18 阻塞 Runtime 接线**。

| # | 事项 | 为什么排这 | 量 |
|---|---|---|---|
| **1** | **`Runtime` 的需求界定** | 当前主任务：从「pi 有什么」差分出「我们需要什么」，再用第一性需求（`docs/upstream/README.md` §零）筛 | 一轮讨论 + 落档 |
| **2** | **`24-b` 第 1 张表**：「已在 Pi.NET、可直接挪」那一批 | 需求界定后就知道哪些真需要；最大且最省事 | 1 次通读 |
| **3** | `24-b` 剩下三张表（差异 / 自造举证 / 事件 payload 汇总） | 依赖第 2 步 | — |
| **4** | `24-b` 核准 4 个可疑成员（`ListAvailableModelsAsync` / `SetGenerationParams` / `Credentials` / `ModelCatalogAdmin` 是否其实是别的对象的转发） | 可能是层归属错误，越早越好 | 查 Pi.NET |
| **5** | 写 `Runtime` | 前面全清才开始 | 8k+ 行 |

**不做的事**：不写投影验证代码（投影四函数可原样挪 Pi.NET，0 行改动，没有设计可验证）。

---

## 五、上游对齐状态（2026-12-04）

> **判定前提在 [`docs/upstream/README.md` §零](upstream/README.md)**——三条真需求（**A 不损坏 / B 真有用 / C 低成本可知**）+ 一条伪需求（"跟最新"，那是 Pi.NET 的产品定位）+ 三问三答的场景约束。
> **两条从这次学到的筛选规则**：
> ① **不能只按 CHANGELOG 筛**——它写 bug 与字段，不写重构，而我们的移植是逐文件快照，**重构会让文件对应关系失效**（我们的 `OpenAiCompletions.cs` 3471 行 vs 上游 1687 行 + 4 个新文件）。
> ② **「C 缺口」不等于「要修」**——要再加一列「我们的场景会不会咬人」。

| 仓库 | 本地 | 远端 |
|---|---|---|
| `pi`（TS） | 工作区 `v1.5.0`，分支 `upstream/v1.8.0` → `origin/main` | `153cf33`（= **v1.8.0**） |
| `pi.net`（C#） | `main` 已快进到 `955aa84`（**对齐 v1.8.0**），旧版存 `baseline/before-v1.8` | 同左 |

### 5.1 `Core`（`packages/agent`）：v1.5.0 → v1.8.0 只有 3 条

| # | 版本 | 内容 | 我们的处置 |
|---|---|---|---|
| 1 | v1.6.0 | **#9986 abort 后未启动调用没 result** | 🔴 **P0 必修**（`TODO` #11） |
| 2 | v1.6.1 | `streamProxy()` 每 chunk 重扫不完整行 → 大事件二次时间（#12224） | 🟡 先确认我们用不用 `streamProxy` |
| 3 | v1.5.1 | `streamProxy()` 转发 `disableContinuation`（#11545） | 🟡 同上 |

**该包的 CHANGELOG 把 1.5.0 之后全部变更加起来只有这 3 条**（其余版本无变更）。所以 `Core` 的对齐成本极低。

### 5.2 `Ai`（`packages/ai`）：210 文件 +10123/-2228，但多数与我们无关

**我们保留的 api**：`AnthropicMessages` / `GoogleGenerativeAi` / `OpenAiCompletions` / `OpenAiResponses`
**我们保留的 provider**：Anthropic / DeepSeek / Fireworks / Google / Groq / Minimax / Moonshot

**只看与这些相关的**：

| # | 优先级 | 内容 |
|---|---|---|
| 1 | 🔴 **P0** | **Groq 发 strict tool schema 导致 400 `missing properties`** → Groq 模型不再给 strict schema（v1.8.0） |
| 2 | 🔴 **P0** | **`openai-completions` 丢掉 signature-only 的 `reasoning.text` delta**（如 Claude 经 OpenRouter 的最后一个 thinking 签名块）；且连续 `reasoning_details` 不同 `index` 被错误合并（v1.8.0） |
| 3 | 🟠 P1 | `disableContinuation` 字段（v1.5.1）——**缓存预热必须设**，否则会污染真实对话的服务端续接状态（如 Anthropic message threads） |
| 4 | 🟠 P1 | `onResponse` 对**错误响应**和**每次重试**也触发（v1.6.1）——能读到失败请求的 `retry-after` |
| 5 | 🟠 P1 | `upstream_error: upstream SSE stream failed` 要自动重试（v1.8.0） |
| 6 | 🟠 P1 | Google `MALFORMED_RESPONSE` 要自动重试（v1.8.0） |
| 7 | 🟠 P1 | Google thought signature 的 URL-safe base64 在 replay 时被丢 → Gemini 3+ 每次工具调用后续答 400（v1.8.0） |
| 8 | 🟡 P2 | DeepSeek prompt 更新形式按模型区分（`deepseek-flash` 原地、`deepseek-v4-pro` 合并前置）（v1.8.0） |
| 9 | 🟡 P2 | Google `xhigh` thinking 映射失败（v1.6.1） |
| 10 | 🟡 P2 | `overflow` 新增识别 `decoded body exceeds N bytes`（v1.8.0） |
| 11 | 🟡 P2 | `retry` 新增 8 种可重试文案 / 状态码（含 Cloudflare 525、`api_error`、`admission ceiling`）（v1.8.0） |
| 12 | 🟡 P2 | SSE 解析抽成公共 `SseDecoder`（v1.8.0 新增文件）——增量解码，修大事件跨 chunk 的二次时间 |

**不相关的**：Bedrock / Copilot / OpenRouter 图像 / Qwen Token Plan / Ant Ling / Together / Baseten / Radius / `pi-decision` / `pi-image` / `Usage.imageOutput` / `aspectRatio` / `size`。

---

## 六、已知风险（按严重度）

| # | 风险 | 现在的影响 | 触发条件 |
|---|---|---|---|
| **1** | **`Core` 的 #9986**：abort 时未启动的调用漏 `tool_result` | 会话里出现"有请求没回应"，**provider 400，且已持久化** | 工具批次执行中按停止，且该批 ≥2 个调用 |
| **2** | **说书人场景的需求是推演出来的**（无代码实证） | 可能设计出一批用不上的接口，或漏掉真需求 | 上线后 |
| **3** | 4 个成员可能是"别的对象的转发"（`Credentials` 等） | 层归属错误，编译依赖反向 | `24-b` 核准时 |
| **4** | `27` §4.4 的失效条件未验：R3 是否值得独立成层 | 可能白分一层 | `Runtime` 写完回看 |
| **5** | `Ai` 的 P0 三条未修 | Groq 调用失败 / thinking 签名丢失 / 上下文溢出检测不到 | 用到对应 provider |
| **6** | `Runtime` 一行代码都没有，而契约已有 179 条决策 | 契约可能过度设计 | 实现时 |

---

## 七、这一阶段的方法论（三次被验证）

| 教训 | 来自 |
|---|---|
| **移植是快照不是订阅**——定期对上游做"只看我们依赖的部分"的 diff | A-13：3581 个提交里只有 31 行相关，不做才贵 |
| **判断"要不要做"之前，先查数据结构在不在** | `NestedToolCalls` 已在 `Ai.Types`；Pi.NET 的投影四函数 0 行改动 |
| **"以为等价、其实是两件事"的混淆，只有被追问才会暴露** | TFM vs LangVersion（D-173）；"层"vs"数据去向"（D-175） |
| **文档里每出现一个方法名，都要能在接口定义里找到** | A-4 / A-12：`AppendEntry` 只写不读、`IAgentTrigger` 零定义 |
