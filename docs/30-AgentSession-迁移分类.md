# 30 · `AgentSession` 迁移分类：哪些能照搬、哪些要重设计

> **用途**（**v1.1，2026-12-13 B11**）：P4.2 的直接输入——**55 个成员逐个判「能不能迁移」**，避免"照着 Pi.NET 抄"导致把我们的独特设计抄没了。**B11 改动**：53 → 54；③自造 **6 → 7**（A1 补 `ResolveQuarantineAsync`）；Admin **8 → 9**。
> **方法**：以 `24` §5.3 的初核为底，补齐三分法并验证总数。
> **验证**：30 + 14 + 11 = **55**；Read 23 / Control 23 + Admin 9 也各自对得上。

---

## 一、四分法总表（2026-12-13 核实后修正）

| 类别 | 数量 | 能迁移吗 | 依据 |
|---|---|---|---|
| **① 同名直通** | **30** | ✅ **直接照搬**（命名 + 语义 + 形态都一样） | pi 有同名成员 |
| **② 改名 / 合并** | **14** | 🟡 **语义可迁移，形态要重设计** | 有上游依据，但**入口合并了、或形态变了** |
| **③ 自造** | **8** | ❌ **不能迁移，要新设计** | 在 `agent-session.ts` 里 **0 命中** |
| **④ 转发** | **3** | ✅ **能迁移，但迁的不是接口，是背后对象** | pi 里存在，但在**别的对象上** |

**验证**：30 + 14 + **8** + 3 = **55**。

**为什么必须分这四类**：

| 类别 | 照抄的后果 |
|---|---|
| ① | 没问题——**这就是 P4.2 要用的那一批** |
| ② | **会把"合并后的入口"拆回 pi 的多个入口**，破坏 `PRINCIPLES` §7 |
| ③ | **根本抄不到**——pi 没有，只能自己设计 |
| ④ | 会**把 `Ai` 层的逻辑误放在 R3**，层归属错 |

---

## 二、① 30 个同名直通（**P4.2 的主要工作对象**）

### Read（11）

```
SessionId · SessionFile · SessionName
GetAvailableThinkingLevels · GetHistoryAsync · GetContextUsageAsync
GetSessionStatsAsync · GetCurrentPartialAsync
ModelCatalog · LlmGateway · Subscribe
```

### Control（16）

```
EnqueueSteer · EnqueueFollowUp · ClearQueue · AbortAsync · WaitForIdleAsync
SetModel · SetThinkingLevel
CompactAsync · AbortCompactionAsync · AbortBranchSummaryAsync · SetAutoCompactionEnabled
NavigateTreeAsync
SetAutoRetryEnabled · AbortRetryAsync · SetSessionName · SetCacheWarmingMode
```

### Admin（3）

```
ReloadAsync · HasExtensionHandlers · ExportJsonlAsync
```

**这 30 个的处理方式**：命名照 pi，字段照 pi，**语法结构看 Pi.NET**。

**注意**：`SetCacheWarmingMode` / `SetAutoRetryEnabled` 等虽然"直通"，但**默认值不照搬**（`D-152`：缓存预热默认 `Off`）——**签名直通，不等于默认值直通**。

---

## 三、② 14 个改名 / 合并（**语义可迁移，形态要重设计**）

| 我们的 | 上游 | 合并了什么 / 为什么 |
|---|---|---|
| `RunAsync` | `prompt` | **加 `IAgentTrigger` 入参**——pi 只收文本；游戏输入有"系统触发 / 玩家输入 / 过月"三种 |
| `Status` | `state` + 13 个 getter | **13 个 getter 合成一个不可变 record**——锚点二（跨线程）：UI 每帧读取必须零拷贝 |
| `Messages` | `messages` | 语义不变，**形态改 COW**——同上 |
| `GetQueued` | `getSteeringMessages` + `getFollowUpMessages` | 两个列表合成 `IReadOnlyList<QueuedTrigger>`，用 `Kind` 区分 |
| `SetQueuePolicy` | `setSteeringMode` + `setFollowUpMode` | 两个模式合成一个 `QueuePolicy` record |
| `GetToolCatalogAsync` | `getAllTools` + `getCallableToolNames` + `getActiveToolNames` | 三个查询合一，`ToolInfo` 带 `IsActive` |
| `SetActiveTools` | `setActiveToolsByName` | 改名 |
| `SetModelScope` | `setScopedModels` | 改名（语义不变） |
| `GetResourceCatalogAsync` | `resourceLoader` + `promptTemplates` | 合并 |
| `GetForkPointsAsync` | `getUserMessagesForForking` | 改名（返回 `ForkPoint` 而非消息） |
| `BuildDiagnosticsAsync` | `summarizeForBugReport` | 改名（**不上传，只本地排障**——游戏里不该上传玩家数据） |
| `InjectMessageAsync` | `sendCustomMessage` | 改名 + **扩展 4 字段**（`CustomType` / `Display` / `Summarizable` / `TriggerTurn`）——游戏需要"状态快照"这类不进摘要的消息 |
| `RegisterExtensionAsync` | `bindExtensions` | 改名（**单条追加** vs 全量绑定） |
| `DisposeAsync` | `dispose` | 语义扩展成**五步**（`23` 附二） |

### 这一组的关键判断：**不能按 pi 的入口形状重建**

**如果照 pi 拆回去**：

```
Status  → 13 个 getter  ← 每帧读 13 次跨线程快照，性能崩
GetQueued → 2 个方法    ← mod 要判两次 Kind
SetQueuePolicy → 2 个方法 ← 设置时要调两次，中间状态不一致
```

**这正是 `PRINCIPLES` §7.1 反对的**：

> **一个方法一件事**。禁止出现江湖有灵那种 `ProcessTurn(..., 12 个参数, bool npcInitiated)`。

**但"合并"和"禁止多参数"不矛盾**：合并的是**同类查询**（`getAllTools` + `getActiveToolNames` → 一个 `ToolInfo` 带 `IsActive`），不是把无关的东西塞一起。

**合并的判据**：**它们回答的是同一个问题吗？**

| 合并的 | 回答同一个问题吗 |
|---|---|
| `getAllTools` + `getCallableToolNames` + `getActiveToolNames` | ✅ "有哪些工具、哪些能用" |
| `getSteeringMessages` + `getFollowUpMessages` | ✅ "队列里有什么" |
| `setSteeringMode` + `setFollowUpMode` | ✅ "队列策略是什么" |

**所以这 14 个的迁移方式是**：**语义照 pi，但入口按我们的合并形状重新设计**。

---

## 四、③ 6 个自造 + ④ 3 个转发（2026-12-13 核实）

### 4.1 ③ 自造（6 个，`agent-session.ts` 里 0 命中）

| 我们的 | 哪个需求导致的 |
|---|---|
| `GetHealthAsync` | **锚点二 + 游戏场景**：pi 的监督者是 CLI 进程级的事，SDK 没有"这个会话健康吗" |
| `GetCrashesAsync` | 同上：pi 的崩溃是进程死掉，**没有"会话内崩溃历史"** |
| `GetRecentEntries` | **锚点二（跨线程）**：pi 的 TUI 直接读全量 entries，我们只能取尾部 N 条 |
| `BuildContextPreviewAsync` | **锚点一 + `D-202`**：pi 只在发请求那一刻算，**没有"预览这条投影"** |
| `DisplayName` | **锚点一**：pi 只有运行时的 `sessionName`，没有"启动时给的默认名" |
| **`SetGenerationParams`**（**新确认**） | **游戏场景**：pi 里 **`temperature` / `topP` / `setGenerationParams` 全部 0 命中**——它把生成参数当成模型自带属性，不开放给使用者 |

**`SetGenerationParams` 的核实细节**：

```bash
# agent-session.ts 里
grep -n "temperature|topP|setGenerationParams|generationParams|ModelOptions"  → 0 命中
grep -n "maxTokens" → 只有 1 处，且是读 model 的属性（:3090），不是设置入口
```

**所以 pi 完全没有"设置生成参数"这个能力**——它认为"模型就该怎么生成"。

**我们为什么需要**：game mod 的作者要按场景调（**对话要低温、叙事要高**），而玩家付 API 钱，**温度直接影响成本和质量**。

### 4.2 ④ 转发（3 个，点头在 `Ai` 层的对象上）

**这 3 个不是自造，也不是直通——它们在 pi 里存在，但不在 `AgentSession` 上。**

| 我们的 | pi 的真实出处 | 证据 | **层归属修正** |
|---|---|---|---|
| `ListAvailableModelsAsync` | `ModelRuntime.getAvailableSnapshot()` | `agent-session.ts:2659` 用 `this._modelRuntime.getAvailableSnapshot()` | **R3 → `Ai`**（`IModelCatalog`） |
| `Credentials` | `ModelRuntime.getAuth(model, {signal})` | `:556` / `:611` | **R3 → `Ai`**（`ICredentialStore`） |
| `ModelCatalogAdmin` | `ModelRegistry`（**`AgentSession` 内部 `new` 出来的**） | `:3723` `new ModelRegistry(this._modelRuntime)` | **R3 → `Ai`**（`IModelCatalogAdmin`） |

**关键判断**：

> **它们的「判断逻辑」在 `Ai` 层（`ModelRuntime` / `ModelRegistry`），不在 R3。**
> **按 `24` §2.1「层 = 判断逻辑归谁」，层应写 `Ai`，R2/R3 只做转发。**

**为什么还留在 55 成员里**：**因为 mod 只能拿到 `IAgentSession`**——它是唯一入口。
**但"留在接口上" ≠ "逻辑属于这一层"**。

**`ListAvailableModelsAsync` 为什么是 `Async`**：pi 的 `getAvailableSnapshot()` 是**同步读缓存**（`return this.snapshot.available`），我们的 `Async` 是因为 `IModelCatalog` 要读凭据文件（磁盘）——**这是我们的形态差异，不是 pi 的**。

---

## 五、`AgentSession` 这一块的整体判断

### 5.1 大部分能迁移，但**不是大部分能照抄**

| | 数量 | 占比 |
|---|---|---|
| 命名 + 语义 + 形态**全一样** | **30** | 57% |
| 语义一样但**形态要重设计** | **14** | 26% |
| **pi 完全没有** | **6** | 11% |
| **在别的对象上**（转发） | **3** | 6% |

**所以"照着 Pi.NET 抄 `AgentSession`"只能解决 57% + 6%（转发的也能照抄，只是抄的是背后对象）= 63%**，剩下 37% 必须按我们的需求设计。

### 5.2 那 43% 的设计依据

**每一个都能追到锚点**：

| 锚点 | 导致的成员 |
|---|---|
| **锚点一（框架不是最小产品）** | `BuildContextPreviewAsync` / `DisplayName` / 4 个注册面接口 |
| **锚点二（netstandard2.1 / 跨线程）** | `Status` 合并 / `Messages` COW / `GetRecentEntries` / `GetHealthAsync` / `GetCrashesAsync` |
| **锚点三（游戏暂停）** | `RunAsync` 的 `IAgentTrigger`（系统触发 / 玩家 / 过月） |
| **`D-202`（上下文不可重建）** | `GetHealthAsync` / `GetCrashesAsync` / `BuildContextPreviewAsync` |

**这不是"我们加戏"，是"换了使用者和运行时之后的必然"。**

### 5.3 但有一处要警惕

**`Status` 合并 13 个 getter 是 26% 里最大的一处改动。**

**它的风险**：pi 的 13 个 getter 是"按需读"，我们合成一个 record 是"全量算"。

**如果某个 getter 很贵**（比如 `cacheWarmingStatus` 要算），**合成后每帧都算** → 性能问题。

**`19` 已经处理了**：

> **发布频率**：只在**离散事件**上换引用（阶段切换 / 轮次 / 工具 / 重试 / 预算），**不在 delta 上更新**。

**所以 `Status` 是"事件驱动的快照"，不是"每帧重算"**——这个前提必须在实现时守住。

---

## 六、对 P4.2 的具体操作

**P4.2 要处理的是 ①（30 个直通）+ 2 个可疑成员的核实**，因为：
- ① 是"可以直接定"的
- ② 的 14 个**已经在 `24` 里定好了形态**（合并后的签名），P4.2 不需要重做
- ③ 的 9 个**要么自造（已定）**，要么**等核实后归类**

**所以 P4.2 的清单是**：

| 动作 | 对象 | 产出 |
|---|---|---|
| **1** | ~~核 4 个可疑成员~~ | ✅ **已完成**：3 个转发（层改 `Ai`）+ 1 个自造（`SetGenerationParams`） |
| **2** | 30 个直通成员的**入参 / 返回类型**（`HistoryQuery` / `HistoryPage` / `SessionStats` / `ContextUsage` / `ForkPoint` / `HealthReport` / `CrashRecord` / `ModelInfo` / `ToolInfo` / `ResourceCatalog` …） | `24-b` 第二部分 |
| **3** | 每个类型走四方对照（`PROGRESS` §4.6） | 对照表 |

**注意**：**② 的 14 个不需要 P4.2**——它们的签名已经在 `24` 定稿了，**只需要定返回类型**（也在动作 2 的范围里）。

---

## 七、一句话总结

> **`AgentSession` 有 57% 能照搬、26% 要按我们的合并形状重建、17% 是 pi 根本没有的。**
>
> **那 43% 不是"加戏"，是「换了一批使用者（mod 作者→玩家）+ 换了一个运行时（Unity 跨线程、游戏暂停）」的必然结果。**
>
> **P4.2 只处理那 57% + 核实 4 个可疑成员——剩下 43% 已经在 `19`/`24` 里设计完了。**
