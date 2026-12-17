# 19 · AgentSession 对外面：38 项读 + 角色接口划分（2026-11-29）

> **状态**：**v5.44**。**v5.44 改动（P5.9 收口，2026-12-16）**：A.3b 补事件帧泵落地（`IFramePump` 1 成员 / `IFramePumpHost` 2 成员——新增宿主可选接口、不挂 `IPiUnityHost`、四子接口 8/1/3/1 不变；`SessionHost : ISessionHost, IFramePump` 构造注册 / `DisposeAsync` 注销一次；`AgentSession.OnFrame` = `Drain(64)` + `WatchdogTick`；驱动者 = `HostCore.Pump()` / `Net8Host.Pump()` / `UnityHost.Pump()`，先 `QueueMainThread.Drain()` 再按注册序 `OnFrame(Stopwatch.GetTimestamp())`）；§四 `WorldGeneration` 注释改「P5.9 起由 `IWorldGenerationSource` 生产（默认 0）」；B.6.4 `WaitingMainThread` 生产者记实（域 B `IMainThreadTool` 经 `IMainThread` 编组、顶层运行期跨线程等待时翻起、`finally` 还原 `ToolRunning`）；B.6.6 `RunsOnMainThread` 生产者记实（`tool is IMainThreadTool`）；A.4b 补 `SetModel(虚拟)` 口径（接受：空闲 `AppliedNow` / 运行中 `Queued`；scope / policy 仍可拒；`Status.ModelName` / `ProviderName` = 选择）；A.4e3 补 P5.9 实现记实（选择 vs 路由物理分离、四档 `Reason`、四类路由点、`virtual_model_state` state custom、路由失败 `VirtualModelRouteException` → `RunResult.Failed` 不记崩溃不重试、`Projector` 虚拟 `model_change` 折叠谓词、`Direct` 路由、`SetModel` 虚拟接受、`OnThinkingLevelSelect` 请求级档位）；`UiDelta` 注记改「P5.9 裁定不提供（D-289 维持）；流式 UI 走 `GetCurrentPartialAsync` + `samples/L3_UiProjector`」。**v5.43 改动（P5.8 收口，2026-12-16）**：§四 `AgentStatus` 第 **33** 存值 `CacheWarming`（`CacheWarmingStatus?`，可空；`null` = Off / 未启用）；§六 补三处 `*Ticks` 口径（`LastHeartbeatTicks` / `NextRetryAtTicks` / `NextWarmAtTicks` 一律 `Stopwatch.GetTimestamp()` 基线，UI 用 `Stopwatch.Frequency` 换算）；A.4d 记实重试（`RetryPolicy.RetryOn` 防御性复制 / 四类分类 / `SetAutoRetryEnabled` / `AbortRetryAsync` / 三事件 / `context_edit` 摘除 / 心跳退避）；A.4e 记实注入三入口、排队与 `ExcludeFromContext` 持久化（P5.7 的 `NotSupportedException` 边界已被取代）；A.4e2 记实预热（默认 `Off` / 定时器 / 钩子 / 状态字段 / 12 个 reason）；A.5 记实 `ResolveQuarantineAsync` / `BuildDiagnosticsAsync` / `GetSessionStatsAsync`；B.6.3 记实统计口径（`GetSessionStatsAsync`）；B.6.10 记实健康判定（`Supervisor.Evaluate` 六级优先级）与崩溃记录（`CrashLog`）。**v5.42 改动（P5.7 收口，2026-12-16）**：A.4e 补 `IExtensionHost.InjectMessageAsync` 的 P5.7 边界（普通路径写 `custom_message` + `EntryAppended` + `MessageInjected`；`TriggerTurn` / `ExcludeFromContext` → `NotSupportedException`；`AgentSession.InjectMessageAsync` 仍 P5.8）；A.5 记实 `RegisterExtensionAsync`（串行 + 等门 + 回滚 + 失败扩展 `DisposeAsync` 一次）/ `HasExtensionHandlers`（只认扩展 `On` 订阅）/ `ReloadAsync`（空闲检查 + 三档）；A.5c 记实 `Settings` / `Templates` no-op + 诊断、`All`；B.6.7 记实目录三栏填法（`Prompts` / `Commands` / `Extensions`）、`ExtensionInfo` 来源、缓存单引用 + 换引用触发点。**v5.41 改动（P5.6 收口，2026-12-15）**：A.3 与 B.6.3 补实现期记实——`ContextPreview` 4 字段定稿（D-306）；`GetContextUsageAsync.Tokens` 与 `Status.ContextTokens` 的**口径差**（spec §7.12）；`GetResourceCatalogAsync` 按 `IResourceSource.Roots` 扫描（D-308）。**v5.40 改动（P5.3 Task 1）**：**§四 `AgentStatus` 加第 32 个存值 `DroppedEventCount`**（`int`，`21` §7.3「丢事件必须可观测」一直要求，P5.0 按 `24-b` 冻结时漏了，**D-285**）；**B.6.10 的 `HealthIssue` 加第 7 个值 `EventBacklog`**（**追加在末尾**，不动已有顺序；同一决策）。
> **v5.39 改动（P5.2 开工前）**：B.6.1 的 `SessionInfoEntry` **把「`ParentId` 恒 null」改成「可空，实现写当前 leaf，`Path` 跳过」**——恒 null 会让它是末条时 `leafId` 落在它身上、`Path` 只剩自己，**改名后重开游戏历史全丢**（**D-282**）。
> **v5.38 改动**：B.6.1 的 `SessionInfoEntry` 补时代注——D-268⑦ 推翻「不带 `ParentId`」，改为继承 + 投影跳过。
> **v5.37**。读面逐条重审完成；附录 A 角色接口（5 使用面 + 6 实现面 + 76 完整映射）；**附录 B 逐面定稿 A~I 全部完成（9 面收口）**。**对外成员 `Read 23 + Control 23 + Admin 9 = 55`**。
> **v5.36 改动（2026-12-13，D-266，收口 `TODO` #43）**：**`RunToolAsync` 从 B.6.6 的 `IToolCatalogRead` 移到 A.4 的 Control 面「工具集」组**——它执行工具、可能写世界，按面的判据（Read = 不改任何状态）它不能留在 Read。**对外成员 54 → 55**（`Control 22 → 23`，自造 9 → 10）。**这是 A1 之后第一次改 54。**
> **v5.35 改动（2026-12-13，A8/A9/A10 / `38`）**：① **§四 `AgentStatus.SessionKey` 的"A9 待判"注释改为已收口**（D-256，业务键是 `string`）；② **B.6.6 `RunToolAsync` 的返回类型 `ToolResult` → `AgentToolResult`**（D-263）；③ A.4a 的 `IAgentTrigger` 定义未动（`21` / `27` 的"零定义"待定已标为过期）。
> **v5.34 改动（2026-12-13，A7 / `37`）**：**四个窄接口的三处重复定义合一** —— `IModelCatalog`（A.9 的 3 成员 vs B.6.5 的 4 成员，**取 4 成员但不是 B.6.5 那 4 个**：`GetAvailableAsync` 取代 `GetThinkingLevels`）、`ICredentialStore`（A.5b 同步 vs A.9 异步，**取异步 + `modelId` 参数 + `ProbeResult`**）、`IModelCatalogAdmin`（A.5b 4 成员 vs A.9 3 成员，**取 4 成员**，`UpsertCustomModel` 必需）。**A.9 那一份已删**（顺手修掉它"没开围栏就闭合"的格式 bug）；**B.6.5 的 `IModelCatalog` 改为指针**。`getAvailableThinkingLevels` 的对账行改回 `GetAvailableThinkingLevels()`（`TODO` #8 已判）。**本轮含一处自我推翻**：上一轮判"B.6.5 的 4 成员版是对的"——错，见 B.6.5 的 v5.34 说明。**54 / 24 事件 / 11 entry 不变。**
> **v5.33 变化（2026-12-13，A6 / `24-b`）**：**① `AgentStatus` 四处定义合一**——本文原有四处（§四 / B.6.3 / B.6.4 / B.6.5）互相冲突，**已统一到 §四**（D-236）：`ContextTokens` `int`→`int?`、`ContextBudget`→`ContextWindow`、补 `ContextPercent` / `HasPendingCommandOutput`（存值 27→29）；**附录 B 三处改为指针**（只留推导过程，不再给 `record`）。**② `CompactionResult` 拆名**（D-234）：`ICompactionStrategy.SummarizeAsync` 的返回改 **`CompactionOutput`**（原与 `CompactAsync` 的 9 字段结果报告同名不同形）。**③ 字段名统一**（D-235）：`CompactionEntryId` → `SummaryEntryId`（对齐 `21` §4.2）。**④ `HistoryQuery.Kinds` 行内注释修正**（`null = 全部` → 除 `Custom` 以外的全部，对齐 v5.32）。**成员数不变（54）。** 冻结形状见 [`24-b-DTO汇总.md`](24-b-DTO汇总.md)。
> **v5.32 变化（2026-12-13）**：**`GetRecentEntries` / `HistoryQuery.Kinds` 的语义收口**——`kinds = null` 是**除 `Custom` 以外的全部**，`custom` entry 默认不返回、显式含 `EntryKind.Custom` 才返回。此前 `20` §八（"只有它的扩展能读"）与本文的 `kinds = null`（全部）**口径不一致**；R17 的 `model_context_snapshot` 需要一条读路径（`36` §4.5）。**成员数不变（54）。**
> **v5.31 变化（2026-12-13）**：**`IExtensionApi` → `IExtensionHost` 改名同步**（4 处：使用面清单 / ctx 有效期表 / 装配图 / 自定义扩展事件的待定行）。名字与形状按 D-199 + `35` §七；成员数不变。
> **v5.30 变化（2026-12-13）**：**Admin 8 → 9，新增 `ResolveQuarantineAsync`**——`23` 的写保护块按 D-183~D-186 重写后，"不确定的写"需要一个**由人裁决**的入口，否则"暂停后续 `Accumulative` 写"就是死锁。同步：§四 `PendingWriteCount` 的语义（journal → 未决 `tool_pending`）、A.5 成员表、合计行。**总 53 → 54。**
> **v5.29 变化**：**A.9b 修正**——`Status` 原挂在 `_facts`（R1）上，错，它是运行态（`Phase`/`TurnIndex`/`RetryAttempt`）属 R2；`_events`（R2 协作者）改名 `_session`，因它职责不止事件（还有状态、队列、runner、压缩、重试、预热）。**每个成员的准确层归属见 `24` §三–§五。**
> **v5.28 变化**：① 补 **A.4a `IAgentTrigger` 定义**（此前后被引用 6 处、零定义——同 `AppendEntry` 那次的病）；② **更正 `IPiUnityHost` 与 `ISessionHost` 混用**：`GetOrCreateSessionAsync` / `DeleteAsync` / `CloseAllAsync` 属于 `ISessionHost`（`18` 定义），`IPiUnityHost` 只管四样环境能力。原表把建会话记在 `IPiUnityHost` 上是错的——混成一个接口等于让 R2 依赖 Host 实现细节。成员数不变。
> **v5.27 变化**：**事件类型正名 `AgentEvent → AgentSessionEvent`、`AgentEventKind → AgentSessionEventKind`**（`Subscribe` 签名 + `HasExtensionHandlers` + 崩溃通知两处）。**起因**：`Core` 里已有 `PiUnityAgent.Core.Agent.AgentEvent`（pi-agent-core 的 10 种，实打实有代码），Runtime 的 22 种同名会让 mod 作者 `using` 两个命名空间直接撞；pi 原名本来就是分开的（`AgentEvent` / `AgentSessionEvent`），**是我们合并错的**。详见 `27` §8.2。成员数不变（`Read 23 + Control 22 + Admin 8 = 53`）。
> **v5.26 变化**：**`ChatItem` 全面外置**——`GetHistoryAsync` 返回 `SessionEntry` 分页（原料），新增 **`GetRecentEntries(max, kinds)`**，`HistoryQuery` 加 **`Kinds`**（11 种 `EntryKind`）；`Subscribe` 加 **`kinds`** 过滤。`ChatItem` / `ChatView` 移到 `samples/UiProjector`——**框架不定义 UI 数据结构**。`Read 22 → 23`；总 `52 → 53`。
> **v5.25 变化**：① **`NavigateTreeAsync` 从 Admin 移到 Control**（它改 `leafId`，且玩家会用；`Admin 9→8`、`Control 21→22`，总数仍 52）；② **A.7 消费者画像拆成「三面 + 四 ctx」两组**——三面按“改不改状态”划分，四 ctx 按“什么时候给”划分，因为混在一张表里会漏消费者；③ 新增 **A.4f `GetCustomEntries`**（`AppendEntry` 的读侧，补 A-12 的洞）。
> **v5.24 变化**：**`InjectedMessage` 从 3 字段扩到 7 字段**（补 `CustomType` 必填、`Display` / `Summarizable` / `TriggerTurn`）——三个开关是两个维度：`ExcludeFromContext`（连模型都看不见）/ `Summarizable`（进上下文不进摘要）/ `TriggerTurn`（主动开一轮）。并明确**三个运行时 ctx 都能调**，否则 worldstate 做不了（`26` 缺口 1、2）。
> **v5.23 变化**：`CacheWarmingStatus` 补 `ExtensionOverride`；补 `CacheWarmingDecision` / `CacheWarmingAction` / `CacheWarmingPhase` 三个类型定义（此前 `Decision` 只被引用未定义）。配套 `18` 的 `CacheWarmingDecision` 决策钩子。
> **v5.22 变化**：**补虚拟模型**（`ModelInfo.IsVirtual` + `A.4e3` 类型定义）——pi 的 `virtual-models.ts` 曾被 `ModelRuntime` 连带砍掉，属误删；`route(request)` 四档 reason（User / Continuation / Retry / Direct）+ 状态存 branch 的 `custom` entry。注册入口在 `18` 的 `RegisterModelRouter`。
> **v5.21 变化**：**撤回 H 面（检查点）整面**——`GetAnchorsAsync` / `GetAnchorAsync` / `AnchorInfo` / `Status.CanAnchor` / `RunResult.CheckpointId` 全删，`LabelEntry.Kind{Bookmark,Anchor}` 一并撤回，`20` 的 entry 表恢复成 pi 原样；锚点外置为示例扩展 `samples/Checkpoints`。理由：pi 的 `LabelEntry` + `NavigateTreeAsync` + `labeled-only` 已经够，`Kind` 只为一个自造的便利查询改落盘格式（§B.6.9 / A-9）。总成员 `53 → 52`。
> **v5.20 变化**：`CacheWarmingMode` 的框架默认档 `Streaming → Off`。机制照搬 pi 不变，但**默认值不照搬**——pi 默认 streaming 是因为它只服务一个 coding 场景，我们有未知的第三方服务类型。
> **v5.19 变化（撤回 v5.18 的两处砍）**：① **`SessionName` 恢复**（三级兜底 `SessionName ?? DisplayName ?? Key 末段`）、**`SetSessionName` 恢复**（追加 `session_info` entry）；② **`cacheWarmingStatus` 恢复为 `Status.CacheWarming`**——缓存预热照搬 pi（off / streaming / idle），内核给机制、mod 选默认、可暴露给玩家（`ANTI-PATTERNS` A-8）。新增 `SetCacheWarmingMode`。总成员 `50 → 53`。
> **v5.18 变化**：砍 **`SetSessionName`**、`SessionName` → **`DisplayName`**。理由：玩家不给会话命名（“打开哪个”是玩法算的，不是玩家挑的），运行时改名场景不存在；名字由 `options.DisplayName` 装配时定死。连带砍掉 `session_info` entry 与 `names.json`（见 `20` §4.3 / §13）。总成员 `51 → 50`。
> **v5.17 变化**：Control 补 **`SetActiveTools`**（20 个）——配套 `18` v3.5 删掉 `Face` 字段；`AnchorInfo.Kind` 落到 **`LabelEntry.Kind`**（`Bookmark` / `Anchor`），明确「锚点不是新概念，是 label 的一个 Kind」；`CheckpointPolicy` 移出 options（打点时机由示例扩展决定）。
> **v5.16 变化（按 `PRINCIPLES` §6.1 三分支复审）**：砍 6 项覆盖项——`PromptTemplates`（`ResourceCatalog.Prompts` 覆盖）、`GetLastAssistantTextAsync`（`Messages` 覆盖）、`GetAnchorAsync`（`GetAnchorsAsync` 覆盖）、`SupportsThinking`（`ModelInfo.SupportsThinking` 字段覆盖）、`CycleModel` + `CycleThinkingLevel`（TUI 便利，非内核能力，见 `ANTI-PATTERNS` A-5）。**补两个缺失定义**：`ModelInfo` / `ProviderInfo`（此前 4 处引用 0 处定义）、`AnchorInfo`（此前三个文档提到、无人定义它不是 entry 而是 `label` 的用途约定）。`PendingMessageCount` 扩为三类之和 + 新增 `PendingInjectedCount`（补 `hasPendingBashMessages` 砍掉的洞）。
> **v5.15 变化**：补 **`A.3b Subscribe 三条语义**（主线程回调 / 随帧分发 ≤1 帧 / 只收低频事件）——补上 v5 留下的线程洞。
> **v5.14 变化**：**组 7 收口，七组全定**——砍 `RunCommandAsync` / `AbortCommandAsync`（执行归 mod 的 `ICommandRunner`）；`recordBashResult` → **`InjectMessageAsync`**（新增 `A.4e`）；`Status.IsCommandRunning` 改语义为“斜杠命令 handler 正在跑”；总数 `57 → 56`。
> **v5.13 变化**：**组 6 收口**——`ExportJsonl` → `ExportJsonlAsync(path, ct)`（要求空闲，当前分支）；`exportToHtml` / `summarizeForBugReport` **砍**（能组合）；`SetModelScope` 改**同步**并从 Admin 挪到 **Control**（Admin 10→9，Control 21→22，总数 57 不变）。
> **v5.12 变化**：**组 5 收口**——`ReloadResourcesAsync` → `ReloadAsync(ReloadScope, ct)`（**不含 Extensions**）；新增 `A.5c` 重载范围与三档操作；`HasExtensionHandlers` 明确为“省构造成本”。
> **v5.11 变化**：**组 4 收口**——`SetAutoRetryEnabled` / `AbortRetryAsync` / `SetSessionName` 定形；新增 `A.4d`（`RetryPolicy` + `RetryableError`）；`AgentStatus` 加 `NextRetryAtTicks`（27 存值）；顺手把 `A.4c` 挪回 A.4b 之后（之前插到了 A.5 之后）。
> **v5.10 变化**：`ToolInfo` 加 `ExecutionMode`（默认 Sequential，D-118）。
> **v5.9 变化**：`CompactAsync` 返回带 `CompactionStatus`（把 pi 的两种异常改成正常分支）；`AbortCompactionAsync` 明确“等真停”；补一句“压缩是任务，不走控制队列”。
> **v5.8 变化**：**组 3 收口**——`CompactAsync` 加 `CompactionMode{AfterRun, Interrupt}` 与 `CompactionParameters`；`SetAutoCompactionEnabled` 同步化；`NavigateTreeAsync` 换 `NavigateOptions`；`Dispose` → `DisposeAsync`；新增 `A.4c`（压缩/分支类型 + `ICompactionStrategy` 的 `Plan`/`Summarize` 两步）。
> **v5.7 变化**：**组 2 收口**——模型四接口改**同步投递**（`ModelChangeOutcome`）、新增 `SetGenerationParams`；`SetQueuePolicyAsync` → `SetQueuePolicy`（同步）；补 `ListAvailableModelsAsync`（合并 + auth 过滤）与 `A.4b`/`A.5b` 两组类型；成员 55 → **57**。
> **v5.6 变化**：**§三 重写为唯一权威表**（旧表与附录 A/B 有 9 处矛盾，根因是 v4/v5 只回填附录）；**砍 13 → 砍 5**（另 5 项改形态、2 项合并进 `GetQueued`、1 项 `state` 拆三处）；新增 `Status.IsCommandRunning`；**§四 `AgentStatus` 重数为 26 存值 + 3 派生**（“17”是 v3 的旧数）。
> **v5.5 变化**：① `EnqueueAsync` **拆为 `EnqueueSteer` + `EnqueueFollowUp`**（补回被合并吞掉的 followUp 语义，D-102）；② 投递全部**同步**（永不阻塞主线程 → 无需异步）；③ 新增 **`GetQueued()`**（`ClearQueue` 的无损版，Read 24→25）；④ 成员总数 53 → **55**。
> **v5.4 关键变化**：① **I 面定稿为 `0 → 2 查询 + 2 record`**（`GetHealthAsync` / `GetCrashesAsync`），定位是 `14` §4.2 监督者机制的**对外表达层**，补“判定 / 崩溃历史 / 已放弃信号”三样原始值给不了的东西；② 崩溃通知走 `AgentSessionEventKind.CrashDetected`（框架启动时发一次、`notified` 内部维护），`GetCrashesAsync` 保持纯读；③ 成员总数 `49 → 53`（`Read 24 + Control 19 + Admin 10`）。
> **v5.3 关键变化**：① 新增 **D-097 判据**——新概念在读面只定“叫什么 / 长什么样 / 谁看得见”，实现一律挂下游并当场写归属；② **H 面定稿为 `0 → 2 个读入口 + 1 个派生`**，`AnchorInfo` 五字段、只有干净锚点、不进 `Messages`（D-098）；③ 上一轮越界的五条（存哪 / 退役 / 重跑什么 / 跨存档 / 脏锚点）已逐条移交 `18`/`20`/`23`/`24`。
> **v5 关键变化**：① `messages` 从砍改为 **COW 只读快照**（v3）；② 补 `GetCurrentPartialAsync`——`state.streamingMessage` 的唯一替代物；③ `modelRuntime` / `resourceLoader` 的“列模型、列资源”用途补成 `IModelCatalog` / `ICredentialStore` / `IModelCatalogAdmin`；④ 三个复合接口（`Read` / `Control` / `Admin`）落定；⑤ `getAuth()` 不给的理由从“防泄露”改为“契约面积 + 跨线程 + 99% 用不上”。
> **范围**：读面 + 对外接口全集。做面签名细节见 `23`，entry 与投影见 `20`。
> **上游**：`17`（五层与三次跨线程）、`18`（装配、`Face`、扩展）、`PRINCIPLES` §二（身份坐标）、`DECISIONS`（D-022 / D-079 / D-080 / D-088）。
> **下游**：`20`（会话与状态）、`23`（动作面）、`24`（定稿）。

---

## 一、判据

### 1.1 四条通道

pi 的成员建立在「单线程、进程内、可直接读字段」上。我们换了前提，问题不是“砍不砍”，而是**“走哪条通道”**：

| 通道 | 形态 | 适用 | 跨线程安全 |
|---|---|---|---|
| **不可变对象** | `AgentStatus`，一次引用读 | 小、每帧要 | ✅ |
| **只读快照** | `IReadOnlyList<T>`（COW） | 追加型大列表 | ✅ |
| **只读值** | 不变的 string / 数组副本 | 启动后不变 | ✅ |
| **查询** | `Task<T>` / 纯函数 | 昂贵或按需 | ✅ |

### 1.2 三道闸（判“砍”）

1. **技术生态不允许**——无 shell、无 TUI、不能动态加载
2. **没有任何应用场景**——不是“我们不用”，是“想不出谁会要”
3. **跨线程无法安全提供**——注意：**这条比想象中窄**，见 §五

### 1.3 一条前置判据（v3 新增）

> **先问“能不能安全地给”，再问“要不要给”。**

上一版把 `messages` 判成“跨线程不能给”，实际是“**共享可变数组**不能给”——换成不可变快照就能给。所以顺序必须是：先找安全形态，找不到才砍。

---

## 二、全景：76 → 48，加 8 项自造 → 再收 6 项 = 50（v5.16）

| 组 | pi | 我们 | 变化 |
|---|---|---|---|
| 读 · getter | 27 | 9 进快照 + 1 快照列表 + 4 只读值 + 1 查询 + 3 换能力 + 9 砍 | `messages` 改 COW；三个零件换成窄接口 |
| 读 · `get*` | 11 | 11 查询（含 `GetCurrentPartialAsync`） | v5 补 1 项 |
| 做 | 37 | **Control 21 + Admin 9** | 拆细复合动作；组 6/7 各砍 2 项（能组合 / 执行归 mod） |
| 听 | 1 | `Subscribe`（归 Read） | — |
| **新 · H 检查点** | **0** | **2 查询 + 1 派生** | pi 无此概念（`navigateTree` 是换位置，不是断段） |
| **新 · I 健康** | **0** | **2 查询 + 2 record** | pi 无此面（进程死了人就知道，不需要“还活着吗”） |
| **合计** | **76** | **Read 23 + Control 23 + Admin 9 = 55** | pi 派生 48 + 自造 10（H 2 · I 2 · `GetQueued` · `ListAvailableModels` · `SetGenerationParams` · `InjectMessageAsync` · **`ResolveQuarantineAsync`** · **`RunToolAsync`**）− 覆盖 6（v5.16）——**明细以 A.3/A.4/A.5 三张表为准** |

**读面 38 项 → 20 个 pi 派生成员**（1 快照 + 1 列表 + 4 值 + 11 查询 + 1 订阅 + 2 窄接口）；处置是 **砍 5 项 + 8 项改形态**，不是砍 13。再加 H/I 自造 4 + `GetQueued` + `ListAvailableModels` = **26**。

> **为什么从 41 变 49**：不是“又加功能”，是两条原则落地——**能力全给**（补 3 个漏项：`GetCurrentPartialAsync`、`IModelCatalog`、`ILlmGateway`）+ **单一职责**（`WaitForIdleAsync` / `CycleModel` / `CycleThinkingLevel` / `SetQueuePolicy` / `SetModelScope` 从复合动作里拆出来）。
> 精确成员清单与三接口签名见 **附录 A**；数字以 `24` 定稿为准。

---

## 三、38 读逐条（v5.6 现行结论，唯一权威表）

> **这一节在 v5.6 重写。** 旧版（v3 时期）与附录 A/B 有 9 处矛盾——`isCompacting` 被写成 `Phase == Compacting`（B 面已论证不能压进 Phase）、`scopedModels` / `steeringMode` / `pendingMessageCount` 判砍却又在 B/C 面保留——根因是 v4/v5 的修正**只回填了附录，没回填正文**。
> 现在：**正文 = 附录**，两边不一致时以本节 + 附录 A 为准。

### 3.1 二十七个 getter

| # | pi | 我们 | 通道 | 判据 |
|---|---|---|---|---|
| 1 | `modelRuntime` | `IModelCatalog`（窄接口） | 查询 | 44 个方法里外部只要 3 样 |
| 2 | `state` | **拆三处**：`Status` + `GetQueued()` + `GetToolCatalogAsync()` | — | **不给“一坨 state”**——一坨 state 就是活引用，且它的内容本来就分属三处 |
| 3 | `cacheWarmingStatus` | `Status.CacheWarming` | 快照 | **照搬**（v5.19 撤回原“砍”）：内核给机制，mod 选默认、可暴露给玩家 |
| 4 | `model` | `Status.ModelName` | 快照 | — |
| 5 | `thinkingLevel` | `Status.ThinkingLevel` | 快照 | — |
| 6 | `routedModel` | **砍** | — | 无虚拟模型；事实值由 `Status.LastUsedModel` 给 |
| 7 | `isStreaming` | `Status.Phase == Streaming` | 快照 | — |
| 8 | `isIdle` | `Status.IsIdle`（**派生**） | 快照 | 五条件，见 `23` §七；不能用 `Phase == Idle` |
| 9 | `systemPrompt` | `BuildContextPreviewAsync()` | 查询 | 每轮重建，不能给 getter |
| 10 | `retryAttempt` | `Status.RetryAttempt` | 快照 | — |
| 11 | `isCompacting` | `Status.IsCompacting`（**旁路**） | 快照 | **不能进 `Phase`**——与 `isStreaming` 可同时为真 |
| 12 | `messages` | `Messages`（COW 只读快照） | 列表 | 换成不可变快照就能给 |
| 13 | `steeringMode` | `Status.QueuePolicy.Steering` | 快照 | — |
| 14 | `followUpMode` | `Status.QueuePolicy.FollowUp` | 快照 | — |
| 15 | `sessionFile` | 只读值 | 值 | — |
| 16 | `sessionId` | 只读值 | 值 | — |
| 17 | `sessionName` | 只读值 | 值 | — |
| 18 | `scopedModels` | `Status.ModelScope` | 快照 | 说书人“便宜模型写草稿、贵模型润色” |
| 19 | `promptTemplates` | 只读值 | 值 | `ReloadAsync(Resources)` 后换引用 |
| 20 | `pendingMessageCount` | `Status.PendingMessageCount` | 快照 | **三类之和**（steer + followUp + 等待注入）；另给 `PendingInjectedCount` 单列注入那部分 |
| 21 | `resourceLoader` | `GetResourceCatalogAsync()` + `ReloadAsync(Resources)` | 查询 | 11 个方法 → 2 个入口；重载归 Admin |
| 22 | `autoCompactionEnabled` | `Status` | 快照 | — |
| 23 | `isRetrying` | `Status.IsRetrying`（**旁路**） | 快照 | 同 #11 |
| 24 | `autoRetryEnabled` | `Status` | 快照 | — |
| 25 | `isBashRunning` | `Status.IsCommandRunning` | 快照 | **改语义不砍**：不表示“bash 在跑”，表示“**斜杠命令 handler 正在跑**”（`RegisterCommand` 的 handler 可能长跑） |
| 26 | `hasPendingBashMessages` | **砍** | — | 它是 pending 队列的**实现细节**；`InjectMessageAsync` 返回的 `Task` 已经表达“什么时候进上下文” |
| 27 | `extensionRunner` | `RegisterExtensionAsync()` + `HasExtensionHandlers()` | 动作 | 33 个方法里外部只要这 2 个 |

**小计：快照 14（含 1 派生）· 快照列表 1 · 只读值 4 · 查询 3 · 动作 1 · 拆 1 · 砍 3。**

### 3.2 十一个 `get*`

| # | pi | 我们 | 通道 |
|---|---|---|---|
| 1 | `getActiveToolNames()` | `Status.ActiveToolNames` | 快照 |
| 2 | `getCallableToolNames()` | **砍** | — |
| 3 | `getAllTools()` | `GetToolCatalogAsync()` | 查询 |
| 4 | `getToolDefinition(name)` | **砍**（并入 catalog：`ToolInfo` 已含 schema） | — |
| 5 | `getSteeringMessages()` | **`GetQueued()`** | 同步查询 |
| 6 | `getFollowUpMessages()` | **`GetQueued()`** | 同步查询 |
| 7 | `getAvailableThinkingLevels()` | `GetAvailableThinkingLevels()` | 同步查询 |
| 8 | `getUserMessagesForForking()` | `GetForkPointsAsync()` | 查询 |
| 9 | `getSessionStats()` | `GetSessionStatsAsync()` | 查询 |
| 10 | `getContextUsage()` | `GetContextUsageAsync()` | 查询 |
| 11 | `getLastAssistantText()` | **砍**（`Messages` 覆盖：取最后一条 assistant 的 text） | — |

**小计：快照 1 · 同步查询 2 · 异步查询 4 · 砍 4。**

`getCallableToolNames` 是 `codemode` 专用（“模型能直接写成代码调用的工具”），我们没有代码模式，确实无场景。

### 3.3 全部砍掉的 5 项（逐条写“谁要”）

| 项 | 谁想要 | 为什么我们没有 |
|---|---|---|
| `routedModel` | 用虚拟模型（一个名字背后按规则路由）的用户 | 无虚拟模型；`Status.LastUsedModel` 给事实值 |
| `hasPendingBashMessages` | 需要知道“有消息在等”的用户 | 它是 pending 队列长度，属实现细节；`InjectMessageAsync` 的 `Task` 已表达时序 |
| `getCallableToolNames` | 用 `codemode` 的用户 | 无代码模式 |
| `getToolDefinition` | 需要单个工具 schema 的用户 | 并入 `GetToolCatalogAsync`（`ToolInfo` 含 schema），一个入口够 |

**砍 13 → 砍 5**：另外 5 项（`scopedModels` / `steeringMode` / `followUpMode` / `pendingMessageCount` / `isBashRunning`）是**改形态**，不是砍；2 项（`getSteeringMessages` / `getFollowUpMessages`）合并进 `GetQueued`；1 项（`state`）拆成三处。

### 3.4 三条曾经判错的，留作记录

| 误判 | 错在哪 | 怎么改的 |
|---|---|---|
| `messages` 判“跨线程不能给” | 把“共享可变数组不能给”当成“这个能力不能给” | 换不可变快照（COW） |
| `isCompacting` 写成 `Phase == Compacting` | 与 B 面的结论相反——压缩可与流式并存 | 改成旁路字段 |
| `state` 判“无可安全形态 → 砍” | 一个整体判死，没试过拆 | 拆成三处；`IsCommandRunning` 补进 `Status` |

**共同点：都是“判死”而不是“找形态”。** 这正是 §1.3 那条前置判据要防的。

---

## 四、`AgentStatus`：33 个存值 + 3 个派生（**唯一权威**）

> **v5.33 重数与裁决（A6 / D-236）。** 本文原有**四处** `AgentStatus` 定义（§四 / B.6.3 / B.6.4 / B.6.5），**互相冲突**。已按"谁的论证更硬"裁决，**附录 B 三处改为指针**（只留推导过程，不再给 `record`），**本节是唯一形状来源**。
>
> **相对 v5.6 的四处改动**：
> ① `ContextTokens`：`int` → **`int?`**（B.6.3 已定决策 1 + pi 的 `getContextUsage()` 压缩后返回 `null`——"不知道就说不知道"）；
> ② `ContextBudget` → **`ContextWindow`**（与 `ContextUsage` record 的字段名统一，两个名字原本指同一个东西）；
> ③ **补 `ContextPercent`**（B.6.3 的"Status 3 字段"之一，v5.6 漏抄）；
> ④ **补 `HasPendingCommandOutput`**（B.6.4 明确"替 `hasPendingBashMessages`"，v5.6 漏抄）。
>
> **两处保持 v5.6**：`ActiveToolNames`（附录 B.6.4 的 `ActiveToolCalls` 是 pi `state.pendingToolCalls` 的推导残留）、`IsIdle` 含 `!HasUnresolvedQuarantine`（`23` §七 要求有未裁决隔离时不算空闲；B.6.4 那版是 v5.6 之前的）。
>
> **存值 27 → 31**。v5.37 核准：`ContextPercent` / `HasPendingCommandOutput` 是 v5.33 补的两个确证漏抄；`ResourceErrorCount`（`int`，B.6.7 已定决策 3）是第三个。**代码块实际数 = 31**——此前标题写"29"、`24-b` 写"29 或 30"，**两处都比各自列出的少 1**（漏数是「三个计数」那组实际有 4 个字段：`PendingMessageCount` / `PendingInjectedCount` / `PendingWriteCount` / `UnresolvedQuarantineCount`）。**冻结形状见 [`24-b`](24-b-DTO汇总.md) §3.4。** **v5.40 再补第 32 个：`DroppedEventCount`（`int`，`21` §7.3）**——「丢了要能看见」否则「UI 有时候不刷新」会变成玄学 bug（**D-285**）。**v5.43（P5.8）再补第 33 个：`CacheWarming`（`CacheWarmingStatus?`，可空）**——`23` §6.2.5 / `D-156` 要求 `Status.CacheWarming` 给 UI 四样（状态 / 下次预热时刻 / 上次决策 / `ExtensionOverride`）；`null` = Off / 未启用（默认）；首次 `SetCacheWarmingMode`（任意档，含 `Off`）写非 null 状态对象（`Off` → `Inactive` / `"cache warming disabled"`；非 `Off` → `Inactive` / `"waiting for first request"`）；`Off` 且从未启用时，即使捕获到真实请求也保持 `null`（实现口径：只有状态对象已非 null 才在捕获时刷新为 `"cache warming disabled"`）；**`IsIdle` 不看 `CacheWarming`**（预热不是 run）。形状锁 `ContractShapeDebtTests.A1` / `A2`（33 字段名与类型）+ `A4_AgentStatus_CacheWarming_is_nullable`。

```csharp
public sealed record AgentStatus
{
    // —— 运行态（B 面）——
    public AgentPhase    Phase               { get; init; }
    public bool          IsCompacting        { get; init; }   // 旁路，可与任何 Phase 并存
    public bool          IsRetrying          { get; init; }   // 旁路
    public int           TurnIndex           { get; init; }
    public string?       CurrentTool         { get; init; }
    public int           RetryAttempt        { get; init; }
    public string?       LastError           { get; init; }
    public bool          IsCommandRunning    { get; init; }      // 斜杠命令 handler 正在跑（非 bash）
    public bool          HasPendingCommandOutput { get; init; }  // v5.33 补（B.6.4 漏抄；替 pi 的 hasPendingBashMessages）

    // —— 身份（A 面）——
    public required string SessionKey        { get; init; }   // ✅ A9 已收口（D-256）：业务键是 string；08 的 struct 已更名 StorageKey
    public long          WorldGeneration     { get; init; }   // P5.9：宿主可选 IWorldGenerationSource 生产（工厂建 SessionState 后读一次 + 每次 run 起点再读）；未实现 → 0（D-288 的 P5.9 侧）

    // —— 模型与配置（C 面）——
    public string        ModelName           { get; init; }
    public string        ProviderName        { get; init; }
    public ThinkingLevel ThinkingLevel       { get; init; }
    public QueuePolicy   QueuePolicy         { get; init; }
    public IReadOnlyList<ModelRef> ModelScope { get; init; }  // 引用不复制
    public string?       LastUsedModel       { get; init; }   // 事实值（替代 routedModel）
    public bool          AutoCompactionEnabled { get; init; }
    public bool          AutoRetryEnabled      { get; init; }

    // —— 上下文与成本（E 面）——
    public int?          ContextTokens       { get; init; }   // v5.33：int → int?（null = 未知：压缩后 / 首次响应前）
    public int           ContextWindow       { get; init; }   // v5.33 改名：ContextBudget → ContextWindow
    public int?          ContextPercent      { get; init; }   // v5.33 补：0–100

    // —— 工具与命令（F 面）——
    public IReadOnlyList<string> ActiveToolNames { get; init; }  // 字符串副本，不含工具对象
    public int           ResourceErrorCount  { get; init; }   // v5.37 补（B.6.7 已定决策 3 有论证，§四 漏抄）：资源加载失败的条数

    // —— 健康（I 面）——
    public long          LastHeartbeatTicks  { get; init; }
    public int           ConsecutiveFailures { get; init; }
    public int           DroppedEventCount   { get; init; }   // v5.40 补（21 §7.3）：因队列满丢的事件数，单调只增；订阅者看 Seq 空洞也能自己算
    public long?         NextRetryAtTicks    { get; init; }   // 非空 = 正在退避，UI 算倒计时
    public CacheWarmingStatus? CacheWarming  { get; init; }   // v5.43 补（P5.8，第 33 存值）：null = Off / 未启用（D-156 / 23 §6.2.5）

    // —— 三个计数（派生谓词的输入，也是 UI 直接要的数字）——
    public int           PendingMessageCount       { get; init; }   // 三类之和：steer + followUp + 等待注入
    public int           PendingInjectedCount      { get; init; }   // 其中"已注入、等下一轮进上下文"的那部分
    public int           PendingWriteCount         { get; init; }   // 未决的 Accumulative 写：有 tool_pending 无 tool_result（23 §四）
    public int           UnresolvedQuarantineCount { get; init; }   // 未裁决的隔离：有 tool_quarantine 无 tool_result（23 §七）

    // —— 派生 · 不存字段 ——
    public bool IsStreaming   => Phase == AgentPhase.Streaming;
    public bool IsIdle        => Phase == AgentPhase.Idle && !IsCompacting && !IsRetrying
                              && PendingMessageCount == 0 && !HasUnresolvedQuarantine;
    public bool HasUnresolvedQuarantine => UnresolvedQuarantineCount > 0;
}
```

**三条规则**：不可变（`record` + `init`）、不含对象引用、不含 Unity 类型。

**为什么派生而不是字段**：`IsIdle` / `HasUnresolvedQuarantine` 都是“由别的值算出来的结论”。存成字段就要在每条 return 路径上记得改——B 面 `isCompacting` 用 controller 存在性判断，是同一个道理。

**发布频率**：只在**离散事件**上换引用（阶段切换 / 轮次 / 工具 / 重试 / 预算），**不在 delta 上更新**。

> 三个计数既是 UI 直接要显示的数字，也是派生谓词的输入。`UnresolvedQuarantineCount > 0` 时不算空闲；`PendingWriteCount > 0` 时不得把当前状态当作“已确认”（`23` fail-closed 判据）。

---

## 五、`Messages`：为什么可以给，怎么给

### 5.1 上一版错在哪

上一版说“跨线程不能给 `messages`”。**准确说法是：不能给共享的可变数组。** 换成不可变快照就能给。

这不是 Unity 的限制——Unity 支持数组。**是我们选了“loop 在后台”这个架构的代价，而代价可以用 copy-on-write 绕过去。**

### 5.2 三种做法

| 做法 | 读者会被挡吗 | 要同步吗 | 结论 |
|---|---|---|---|
| 加锁 | **会**（写时阻塞读） | 要 | ❌ 主线程可能卡在锁上 |
| 双份可变副本 | 不会 | **要**（顺序、丢失、对账） | ❌ 维护两套状态 |
| **copy-on-write** | 不会 | **不要**（单写者） | ✅ |

### 5.3 实现

```csharp
// 后台（唯一写者）：定稿时复制数组、换引用
private IReadOnlyList<AgentMessage> _published = Array.Empty<AgentMessage>();

void Publish(AgentMessage m)
{
    var next = new AgentMessage[_published.Count + 1];
    _published.CopyTo(next, 0);
    next[^1] = m;
    Volatile.Write(ref _published, next);     // 旧数组一个字节都没改
}

// 主线程（任意读者）：只读
IReadOnlyList<AgentMessage> Messages => Volatile.Read(ref _published);
```

**复制的是引用数组，不是消息对象。** 消息本身不可变，两份列表指向同一批对象。

**成本**：2000 条 × 8 字节 = 16KB/次，几微秒；只在定稿时触发。一次 500 条的会话，总复制量 ≈ 8MB，摊在几分钟里，GC 吃得下。

**升级路径**：消息数稳定超过 2000～3000，改成**分块列表**（每 64 条一块，只复制外层块指针）。因为接口是 `IReadOnlyList<>`，换实现调用方不用改。

### 5.4 发布时机（不变量：版本 = 已定稿条数）

| 时机 | 发布 | 理由 |
|---|---|---|
| 收到 delta | ❌ | 那条还没定稿，走队列 |
| `message_end` | ✅ | 唯一定稿时刻 |
| 工具结果回灌 | ✅ | 它也是一条 message |
| 压缩完成 | ✅ | 整个列表被替换 |
| 恢复会话 | ✅ | 投影后发布一次 |

### 5.5 与 UI 的关系：给原料，不给 UI 类型

**曾经的方案**：框架算好 `ChatItem[]` 交给 UI。**v5.26 撤回**——它把“UI 长什么样”变成了框架的决定，而那是 mod 的产品层。

现在框架只给两样，都与 UI 形态无关：

| 给什么 | 接口 | 形态 |
|---|---|---|
| **历史原料** | `GetRecentEntries(max, kinds)` / `GetHistoryAsync(HistoryQuery)` | `SessionEntry`，分页 |
| **流式增量** | `UiDelta` 队列（**P5.9 裁定不提供（D-289 维持）**；流式 UI 走 `GetCurrentPartialAsync`（每帧最多一次）+ `samples/L3_UiProjector` 的本地合并示范） | 未完成的文本 / 思考片段 |

`ChatItem` + 投影函数外置到 `samples/UiProjector`：想用就复制，想改就改，**框架不认识它**。

| | `Messages`（模型视图） | `GetRecentEntries` 返回的 entry |
|---|---|---|
| 内容 | 投影后的消息（含压缩摘要） | **原始 entry**（含 label / custom / compaction 标记） |
| 写者 | **后台** | 后台（只读快照） |
| 关系 | 权威 | 权威（同一份真相的另一种读法） |
| 谁消费 | 模型 | mod 的 UI |

**一条消息的时序**：

| 时刻 | 后台 | 主线程 |
|---|---|---|
| t1 收 delta | 累加进 partial；发 `message_update` | 自建草稿，把 delta 追加进去（预告片） |
| t2 流结束 | partial 定稿 | 显示拼接版 |
| t3 `message_end` | `Publish(message)`；**发事件** | **用终态文本覆盖**草稿（正片） |
| t4 落盘 | append entry | — |

**t3 是唯一一致性点**：之前允许不准（流式），之后必须准（模型下一轮看的就是终态）。

**为什么终态会和拼接不同**：delta 只含文本片段（终态还有 `tool_calls` / `usage` / `stop_reason`）；有的 provider 发累积式 delta；网络可能丢包或重发；服务端可能截断。所以是**覆盖**，不是校验。

---

## 六、五类跨线程数据，五种做法

| 数据形态 | 做法 | 例子 | 成本 |
|---|---|---|---|
| 小、读得频繁 | 不可变对象 + `Volatile` 换引用 | `AgentStatus` | 一次指针写 |
| 追加型、读得频繁 | **COW 数组，定稿时发布** | `Messages` | O(n) 引用复制 |
| 一条不能少、要保序 | 队列 | `UiDelta` / `EnqueueSteer` / **控制队列** | 入队出队 |
| 大、每次 run 一份 | 开跑前一次性拷贝 | `WorldSnapshot` | 一次序列化 |
| 只在面板打开时读 | 读盘 / 后台算 | `History` / `SessionStats` | 一次 IO |

**贯穿全部的一条：单写者原则。** 每份数据只有一个线程能写：

| 数据 | 唯一写者 |
|---|---|
| `Messages` / `AgentStatus` / **entries** | 后台 loop |
| mod 自己的显示列表 / UI 状态（由 `GetRecentEntries` 派生） | 主线程 |
| `UiDelta` 队列 | 后台（主线程只出队） |
| steer / followUp / **控制队列** | 主线程入队（加锁），loop 出队 |

**只要守住单写者，就不需要锁，也不需要“两份对账”。**

> **P5.8 记实：三处 `*Ticks` 的统一口径（2026-12-16）**——`LastHeartbeatTicks`（`AgentStatus`）、`NextRetryAtTicks`（`AgentStatus`）、`NextWarmAtTicks`（`CacheWarmingStatus`）一律是 **`Stopwatch.GetTimestamp()` 基线**（单调时钟，不是 UTC，也不是 `TimestampUtcTicks` 的 Unix 毫秒）；UI 倒计时用 `(ticks - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency` 换算。`NextRetryAtTicks = now + delayMs * Stopwatch.Frequency / 1000`，只在退避期非 null（`RetryStarted` 后清 null）；`NextWarmAtTicks` 只在 `Scheduled` 排定期非 null；`LastHeartbeatTicks == 0` 表示还没开始过（`Supervisor.Evaluate` 不判过期，`SinceLastHeartbeatMs = 0`）。`LastHeartbeatTicks` 的写者：`SessionState.SetPhase`（阶段迁移）与 `SessionState.Beat()`（`RunCoreAsync` / `CompactAsync` 的心跳泵，间隔 `min(1s, HeartbeatTimeout / 3)` 钳 ≥ 50ms；重试退避每段 ≤ 1s 直接 `Beat()`）——`Status` 仍是后台 loop 单写者。

---

## 七、查询 11 个

**接口定义见 A.3**——这里只说明“为什么这些必须 async”。

| 查询 | 为什么不能同步 |
|---|---|
| `GetHistoryAsync` / `GetForkPointsAsync` | 要读 entries（在盘上，loop 是写者） |
| `GetResourceCatalogAsync` | 要扫 mod 的资源目录 |
| `GetSessionStatsAsync` / `GetContextUsageAsync` / `BuildContextPreviewAsync` | 要遍历投影，O(n) |
| `GetCurrentPartialAsync` | 要拿流式中的只读副本 |
| `ListAvailableModelsAsync` | 合并“内置 + 联网缓存 + 手填”，可能触发一次读盘 |

**同步的两项**（只依赖内存或静态元数据）：`GetQueued()` / `GetAvailableThinkingLevels()`。

> `SupportsThinking(model)` 原在此列，v5.16 改为读 `ModelInfo.SupportsThinking` 字段——**静态事实不需要接口**。

---

## 八、三个消费者

| 消费者 | 用哪几组 | 频率 |
|---|---|---|
| **UI** | `Status` + `Messages` + 事件 + `GetHistory` | 每帧 / 打开面板 |
| **监督者** | `Status.LastHeartbeatTicks` / `ConsecutiveFailures` | 每秒 |
| **mod 业务** | 动作 + `RunResult` | 每次触发 |

---

## 九、与 pi 的差异：形态差异 + 三处能力差异

| pi 的形态 | 我们的形态 | 是损失吗 |
|---|---|---|
| `state` 整对象 | 快照 + 查询覆盖 | 轻：工具对象/队列本就不该外泄 |
| `messages` 活引用 | COW 只读快照 | **不是**：等价且更安全 |
| `modelRuntime` 对象 | `IModelCatalog` + `ILlmGateway` + 快照 3 字段 | **不是**：能力全在，只是换了三个更窄的入口 |
| `resourceLoader` 对象 | `GetResourceCatalogAsync` 查询 + `ReloadAsync(Resources)` | **不是**：同上 |
| `extensionRunner` 对象 | `HasExtensionHandlers` + `RegisterExtensionAsync` | **轻**：少“发自定义事件”，需要时再开 |
| `getAuth()` | **不给** | **是（故意）**——理由见下 |

**另外三处是真的能力差异，不是形态差异**（都要认账）：

| pi 有 | 我们砍 | 为什么可以砍 |
|---|---|---|
| `exportToHtml` | 砍 | `GetHistoryAsync` + mod 自己的 UI 能组合出来；我们没有 TUI 主题系统 |
| `summarizeForBugReport` | 砍 | `RegisterCommand` + 一次 `RunAsync` 能组合；我们也没有“向官方提 issue”这个出口 |
| `executeBash` | **执行部分**砍 | 我们没有 shell，而且各 mod 的“命令”完全不同 → `ICommandRunner` 实现面 |

代价都记在 `23` 附六 / 附七：**mod 拿不到开箱即用的分享页、反馈命令和命令执行器**。

> **P6 注（2026-12-17）**：`ICommandRunner` 已落（`Contracts/ICommandRunner.cs`，1 成员；mod 实现面 8 → 9）——内置 `run_command` 仅在 `AgentSessionOptions.CommandRunner != null` 时注册，调 `runner.RunAsync(command, new CommandContext(SessionKey), ct)`，结果成 toolResult（`IsError = r.IsError`）。另：内置五个文件工具（`read` / `ls` / `grep` / `find` / `write`，`Source = Builtin`）走同一 `ITool` 契约；`read` 的 `artifact://<id>` 分支经 `IArtifactStore.ReadAsync`（只读流式、不占虚拟根、同样受 2000 行 / 50 KB 自截断）；`/skills` `/lore` `/work` 三段虚拟根由宿主可选接口 `IWorkspaceRootSource` 给 `/work` 物理根（不实现 → 这五件不注册）。

**`getAuth()` 为什么不给（修正之前的说法）**：

| 原来的理由（错） | 现在的理由（对） |
|---|---|
| 防止 mod 窃取玩家密钥 | ① **契约面积**：给对象 = 44 个方法都成公开 API；给窄接口 = 3 个<br>② **跨线程**：`getAuth` 是 async 且返回可变凭据对象<br>③ **99% 用不上**：列模型、发请求是刚需，读凭据不是 |

**框架不假设 mod 恶意**——mod 想拿密钥，可以自己读配置或让玩家填，框架不阻止也不负责。框架只负责三件事：**不偷发、不落盘、不误导**（见 `PRINCIPLES` §二.5）。

---

## 十、待办

| 事项 | 归属 |
|---|---|
| `AgentPhase` 是否单列 `WaitingMainThread` | `23` |
| `AgentStatus` 发布频率的精确时机 | `23` |
| `ContextUsage.ByKind` 分段口径 | `20` |
| `HistoryQuery` 的游标格式（entryId 还是序号） | `20` |
| 自定义扩展事件（~~`IExtensionApi.Emit`~~）要不要开 | `23` |

---

## 十一、一句话

> **38 项读 → 1 个状态对象 + 1 份消息快照 + 4 个值 + 11 个查询。**
>
> **跨线程的安全靠三条：单写者、不可变、定稿才发布。**

---

# 附录 A · 角色接口划分（5 使用面 + 6 实现面）

## A.1 为什么要按“角色”切，不按“方法”切

| | 头接口（header） | 角色接口（role） |
|---|---|---|
| 怎么切 | 一个类实现了什么，就原样暴露什么 | 按**调用方拿它干什么**切 |
| 例子 | `IAgentSession`（56 个成员全放一起） | `IAgentSessionRead` / `Control` / `Admin` |
| Java 类比 | `ArrayList` 全部方法 | `Iterable` / `Collection` / `List` |
| 调用方拿到 | 全部能力，包括它不该碰的 | 只有它需要的那组 |
| 误用 | 编译通过，运行出错 | **编译就过不去** |

**判据**：同一个消费者会一起用到的方法放一组；不会一起用到的分开。

**反例**：拆成 56 个接口——UI 要注入 17 个对象才能画一个界面。**接口爆炸比方法爆炸更难用。**

## A.2 两组接口，方向相反

| 组 | 方向 | 数量 | 谁提供 | 谁使用 |
|---|---|---|---|---|
| **使用面** | 框架 → mod | **5** | 框架实现 | mod 调用 |
| **实现面** | mod → 框架 | **6** | **mod 实现** | 框架调用 |

```
使用面（mod 调框架）
  ISessionHost            启动作业：建 / 取 / 删 / 全关会话（18 定义）
  IAgentSessionRead       看：快照 / 消息 / 查询 / 订阅
  IAgentSessionControl    驱动：跑、停、换模型、压缩、排队
  IAgentSessionAdmin      管：注册扩展、重载资源、导出、诊断、销毁
  IExtensionHost          注册 / 订阅 / 拦截 / 原语（只在 InitializeAsync 期间可见）

实现面（mod 给框架实现）
  ITool                   一个工具
  SetActiveTools          改这一轮给模型看哪些工具
  IResourceSource         人设 / 世界书从哪读
  IToolGuard              写保护
  ICompactionStrategy     压缩策略
  IExtension              上面几个的打包入口
```

**mod 作者只需要认识这 11 个接口。** `SessionStore` / `ContextAssembler` / `ToolRegistry` / `AgentLoop` / `ModelRuntime`——一个都不用知道。

## A.3 `IAgentSessionRead`（23 个成员）

> **v5.19：23 个**（v5.16 从 26 减到 22，v5.19 恢复 `SessionName` 一项）。
>
> **v5.16 从 26 减到 22**：删 `PromptTemplates`（被 `ResourceCatalog.Prompts` 覆盖）、`GetLastAssistantTextAsync`（被 `Messages` 覆盖）、`GetAnchorAsync`（被 `GetAnchorsAsync` 覆盖）、`SupportsThinking(ModelRef)`（被 `ModelInfo.SupportsThinking` 覆盖）。四条都是判据树第 3 步「被别的机制覆盖了」。

```csharp
public interface IAgentSessionRead
{
    // 快照 · 每帧一个引用
    AgentStatus Status { get; }

    // COW 只读列表
    IReadOnlyList<AgentMessage> Messages { get; }

    // 只读值
    string  SessionId { get; }
    string? SessionFile { get; }
    string? SessionName { get; }   // 运行时改的名（session_info entry 的最新一条）
    string? DisplayName { get; }   // mod 在 options 里给的默认名

    // 同步查询（本地队列，不触盘、不跨线程）
    IReadOnlyList<QueuedTrigger> GetQueued();           // ClearQueue 的无损版

    // 查询 · async（触及 entries / 投影）
    Task<IReadOnlyList<ModelInfo>> ListAvailableModelsAsync(CancellationToken ct);  // 合并+auth 过滤后的
    Task<HistoryPage>              GetHistoryAsync(HistoryQuery q, CancellationToken ct);
    IReadOnlyList<SessionEntry>    GetRecentEntries(int max = 50, IReadOnlyCollection<EntryKind>? kinds = null);
    Task<ResourceCatalog>          GetResourceCatalogAsync(CancellationToken ct);   // 含 Prompts / Commands / Skills…
    Task<IReadOnlyList<ToolInfo>>  GetToolCatalogAsync(CancellationToken ct);
    Task<IReadOnlyList<ForkPoint>> GetForkPointsAsync(CancellationToken ct);
    Task<SessionStats>             GetSessionStatsAsync(CancellationToken ct);
    Task<ContextUsage>             GetContextUsageAsync(CancellationToken ct);
    Task<ContextPreview>           BuildContextPreviewAsync(CancellationToken ct);
    Task<AgentMessage?>            GetCurrentPartialAsync(CancellationToken ct);

    // 查询 · async（I 面自造，pi 无对应）
    Task<HealthReport>               GetHealthAsync(CancellationToken ct);
    Task<IReadOnlyList<CrashRecord>> GetCrashesAsync(CancellationToken ct);

    // 查询 · 同步（只依赖模型静态配置）
    IReadOnlyList<ThinkingLevel> GetAvailableThinkingLevels();

    // 听 · 唯一有副作用的成员。回调**在主线程、随帧分发**（不在 loop 线程）
    // 只收低频结构化事件；高频 delta 不走这里（P5.9 裁定不提供 UiDelta，D-289 维持）；流式走 GetCurrentPartialAsync + samples/L3_UiProjector
    // kinds = null 表示订阅全部；给了只推这几类（回调里不用 switch）
    // 名字是 AgentSessionEvent 不是 AgentEvent —— 后者是 Core 里的 10 种（27 §8.2）
    IDisposable Subscribe(
        Action<AgentSessionEvent> listener,
        IReadOnlyCollection<AgentSessionEventKind>? kinds = null);

    // 窄接口 · 能力不是零件
    IModelCatalog ModelCatalog { get; }
    ILlmGateway   LlmGateway { get; }
}
```

> **P5.6 记实（2026-12-15）**：三条查询在 P5.6 落地，口径如下——① **`GetResourceCatalogAsync`**：按 `IResourceSource.Roots` 扫描（`ResourceScanner` 用 `System.IO` 直读 `Directory`；只认 `skills` / `lore` / `personas` 三前缀，其它前缀产 `Info` 诊断并忽略；`Prompts` / `Commands` / `Extensions` 三栏留空归 P5.7；`IResourceSource == null` → 七列表全空）；`GetCatalogAsync` 缓存，恒返回同一 `ResourceCatalog` 引用（D-308）。② **`GetContextUsageAsync`**：返回 `ContextUsage(Tokens, ContextWindow, Percent, Sections)`——`Tokens` 是「**现在投影**」的混合估算（`int?`，空上下文 → null），`Sections` 三分类（system / tools / messages）；**与 `Status.ContextTokens` 口径不同**：`Status.ContextTokens` 是「上一轮实际 usage」（`TurnEnd` 写；压缩 / 导航后置 null），所以两者**可能不一致**（高频进 Status、明细按需）。③ **`BuildContextPreviewAsync`**：`ContextPreview` 4 字段见 B.6.3（D-306）；不持 `_gate` 的快照读，并发 run 中读到某一瞬间的投影（允许）。

**`GetCurrentPartialAsync` 是 v5 新补的**：解决“打开界面时正好在流式，已生成的部分看不到”——pi 靠 `state.streamingMessage`，我们靠这条查询（只读副本，不是活引用）。

> **实现约束（2026-12-07 补，见 `jianghu/90` R15）**：**每帧最多构造一次 partial，多个调用方共享同一不可变引用**——不是每次调用都重新构造。
> **理由**：逐字显示要轮询，若每次调用都拷全文，长回复（1 万字）时约 1.2 MB/s 的分配；构造一次则「拷全文」变成「返回引用」，零成本。
> **对照**：江湖有灵推的是增量（`onDelta`），不存在这个问题；我们选了「只读副本」换线程安全，所以要在构造次数上补偿。
> **mod 侧配套**：只在 `Phase == Streaming` 时轮询。

**五条被删的，各自被谁覆盖**：

| 删掉的 | 覆盖它的 | 判据 |
|---|---|---|
| `PromptTemplates` | `GetResourceCatalogAsync().Prompts` | 同一份数据，`ReloadAsync(Resources)` 后换引用；两条通道会让 UI 拿到两个版本 |
| `GetLastAssistantTextAsync` | `Messages`（取最后一条 assistant 的 text） | pi 有它是因为 TUI 要用；我们的 UI 直接读 COW 列表，几行 LINQ |
| `GetAnchorsAsync` / `GetAnchorAsync` | **示例扩展 `Checkpoints`** | v5.21：锚点概念整个外置（§B.6.9）；`LabelEntry.Kind` 一并撤回 |
| `SupportsThinking(ModelRef)` | `ModelInfo.SupportsThinking`（字段） | 答案在数据里，不需要接口。pi 读的是 `model.reasoning` |

### A.3b `Subscribe` 的三条语义（`21` 的前置约束）

| # | 语义 | 为什么 |
|---|---|---|
| 1 | **回调在主线程触发** | loop 线程里碰 `UnityEngine` 直接崩；而且崩得随机（只在某个事件恰好触发时） |
| 2 | **随帧分发，不是即时推送** | 事件先进队列，`Hosts.Unity.Update` 每帧抽一次 → **延迟 ≤1 帧**。这样不增加跨线程次数（并入第三次），也不用为每个事件编组一次 |
| 3 | **只收低频结构化事件** | `message_end` / `tool_end` / `phase_change` / `crashed` 这类。**高频 delta 不走这里**，走 `UiDelta` 队列（那里允许合并、允许丢中间帧） |

**代价要写进 mod 作者文档**：订阅不是“实时”，是“下一帧”。UI 别指望在回调里拿到毫秒级的时间戳。

> 这三条确定在 `subscribe` 的签名之外——签名早就定了，**只是当时没定“在哪个线程、什么时候”**。

> **P5.9 实现记实（2026-12-16）——事件帧泵**：新增宿主可选接口 `IFramePump`（1 成员：`void OnFrame(long nowTicks)`，`Stopwatch.GetTimestamp()` 口径）与 `IFramePumpHost`（2 成员：`RegisterFramePump` / `UnregisterFramePump`），**不挂在 `IPiUnityHost` 上**（4 属性不动）、四子接口成员数仍 8/1/3/1。`SessionHost : ISessionHost, IFramePump`（`ISessionHost` 5 成员不动）：构造时若宿主实现 `IFramePumpHost` 即注册自己，`DisposeAsync` 注销一次（`Interlocked`，含 `CloseLiveAsync` 抛的异常路径）；`OnFrame(nowTicks)` 只碰 `IsValueCreated && Value.IsCompletedSuccessfully` 的 live 会话，单会话异常吞掉。`AgentSession.OnFrame(nowTicks)` = `EventDispatcher.Drain(64)`（`21` §7.5 每帧上限，调用线程上回调订阅者）+ `AgentLoop.WatchdogTick(nowTicks)`（不阻塞，返回后台任务）。宿主侧：`HostCore.Pump()` 先 `QueueMainThread.Drain()` 再按注册序调各泵 `OnFrame(now)`，单泵异常吞掉；`Net8Host.Pump()` / `UnityHost.Pump()` 继承；Unity 胶水 `PiUnityHostBehaviour.Update()` 每帧 `Host.Pump()`。不支持 `IFramePumpHost` 的宿主（`TestHost`）无需改，行为与 P5.8 相同。

## A.4 `IAgentSessionControl`（23 个成员）

> **v5.36：`22 → 23`**——补 **`RunToolAsync`**（D-266，收口 `TODO` #43）。它原在 B.6.6 的 `IToolCatalogRead` 里，**面归属错了**：它执行工具（可能写世界），按 `24` 的面判据（"Read = 不改任何状态"）必须在 Control。`hidden` 工具的"程序直接调用"能力**无替代**（`IToolContext.ExecuteToolAsync` 是工具内嵌套，不是会话级入口）。

> **v5.17：`19 → 20`**——补 `SetActiveTools`。`18` v3.5 删掉了 `Face` 字段（那是**策略**写进 options），工具集变更回到 pi 的方式：给一个能力，由扩展在运行时调。这一条是 A-6 的配套。
>
> **v5.16 从 21 减到 19**：删 `CycleModel` / `CycleThinkingLevel`。它们不是内核能力，是 pi 的 TUI 快捷键便利——我们没有 TUI，mod 用 `ListAvailableModelsAsync` + `SetModel` 三行代码就能实现（见 `ANTI-PATTERNS` A-5）。

```csharp
public interface IAgentSessionControl
{
    // 运行（投递全部同步，主线程可直接调）
    Task<RunResult>              RunAsync(IAgentTrigger trigger, CancellationToken ct);
    EnqueueDisposition           EnqueueSteer(IAgentTrigger trigger);      // 每个 turn 边界取
    EnqueueDisposition           EnqueueFollowUp(IAgentTrigger trigger);   // 仅本轮将尽时取
    IReadOnlyList<QueuedTrigger> ClearQueue();
    Task<AbortResult>            AbortAsync(AbortReason reason = AbortReason.Caller);
    Task                         WaitForIdleAsync(CancellationToken ct);

    // 工具集（同步生效：下一次请求前写一条 SystemMessage.ToolsAdded/Removed）
    // 传的是工具名；未注册的名字被忽略并产一条 diagnostic
    IReadOnlyList<string> SetActiveTools(IReadOnlyList<string> names);   // 返回实际生效的集合

    // 直接执行一个工具，不过模型（D-266，v5.36）。补 pi 的 hidden 语义：不发给模型但能被程序调用。
    // 两条硬约束：① 必须走 Guard（不能绕过写保护）；② 不进对话历史（只产生 tool_execution_* 事件）。
    // 真实场景：UI 点"一键送礼" / 过月先跑一个固定工具 / 调试手动触发。
    Task<AgentToolResult> RunToolAsync(string name, JsonNode args, CancellationToken ct);

    // 模型与推理（同步投递：走控制队列，轮次边界生效；见 23 §控制队列）
    ModelChangeOutcome SetModel(ModelRef model);
    ThinkingLevel      SetThinkingLevel(ThinkingLevel level);          // 返回 clamp 后的实际值

    // 生成参数（仅能改 mod 开放的那些，内部按 ParamsOpenToPlayer 过滤；返回实际生效值）
    GenerationParams   SetGenerationParams(GenerationParams p);

    // 模型范围（限制 SetModel 的合法输入；空 = 不限。纯内存赋值）
    IReadOnlyList<ModelRef> SetModelScope(IReadOnlyList<ModelRef> scope);

    // 队列消费策略（pi 的 steeringMode + followUpMode 合成一个 record；默认照 pi：OneAtATime）
    QueuePolicy        SetQueuePolicy(QueuePolicy policy);

    // 压缩与分支（组 3；默认 AfterRun，不打断正在生成的回复）
    Task<CompactionResult> CompactAsync(
        CompactionMode mode = CompactionMode.AfterRun,
        CompactionParameters? p = null,
        CancellationToken ct = default);
    Task AbortCompactionAsync();                 // 局部取消，**等它真停**（可能要断一次模型调用）
    Task AbortBranchSummaryAsync();              // 同上，与压缩独立
    bool SetAutoCompactionEnabled(bool enabled);  // 配置变更，走控制队列

    // 分支：导航 = 移动 leafId。属「改会话状态」，且玩家会直接用它（v5.25 从 Admin 移入）
    Task NavigateTreeAsync(string targetId, NavigateOptions opts, CancellationToken ct);

    // 重试与命名（组 4）
    bool SetAutoRetryEnabled(bool enabled);   // 配置变更 → 控制队列，返回生效值
    Task AbortRetryAsync();                   // 放弃重试；run 以 Failed 结束；不影响压缩/分支总结
    void SetSessionName(string name);         // 追加一条 session_info entry（不进上下文）

    // 缓存预热（照搬 pi：off / streaming / idle；默认 streaming）
    CacheWarmingMode SetCacheWarmingMode(CacheWarmingMode mode);   // 返回生效值

    // 消息注入（替 pi 的 recordBashResult：执行归 mod，记录归框架）
    // 会话级入口；扩展在工具/命令/钩子里用 ctx 上的同名方法，语义完全一致（18 §三之二·补二）
    Task InjectMessageAsync(InjectedMessage msg, CancellationToken ct);
}
```

**为什么删掉两个 Cycle，而不是改成扩展**：

| | pi 为什么有 | 我们为什么没有 |
|---|---|---|
| `CycleModel` | TUI 绑了快捷键，按一下切下一个 | 没有 TUI。mod 要按钮 → 自己算 index |
| `CycleThinkingLevel` | 同上 | 同上 |

**这不是“便利 API vs 能力”的取舍，是“便利 API 不属于内核”。** 内核给的是 `ListAvailableModelsAsync` + `SetModel` + `SetModelScope`——组合起来什么都能做；而 `CycleModel` 唯一多出来的信息是“循环方向”，那是 UI 的事。

### A.4a `IAgentTrigger`：一次 run 的「起因」（2026-12-04 补定义）

此前被 `15`/`18`/`19`/`23` 引用 6 处、**零处定义**——和当初 `AppendEntry`（A-4）同一种病：被反复引用却没人定义。

**pi 对应什么**：`agent.prompt(prompts: AgentMessage[])`——就是“给一批消息，开始跑”。

```csharp
public enum TriggerKind
{
    User,       // 玩家输入（输入框、按钮菜单选了一句）
    System,     // 框架/游戏事件（过月、世界事件、定时）
    Injected,   // 扩展注入后要求开一轮（InjectedMessage.TriggerTurn = true）
    Retry,      // 自动重试（模型请求失败后重来，不由外部发起）
}

public interface IAgentTrigger
{
    TriggerKind Kind { get; }

    // loop 只需要这一个：转成要发给模型的消息批次。
    // 为什么不直接给 string：系统触发可能一次给多条（状态 + 引导语），而且角色可能不是 user。
    IReadOnlyList<AgentMessage> ToMessages();
}

// 三个现成实现，覆盖 99% 的用法
public sealed record UserTrigger(string Text) : IAgentTrigger;                          // new UserTrigger("我该练什么")
public sealed record SystemTrigger(IReadOnlyList<AgentMessage> Messages, string Reason) : IAgentTrigger;
public sealed record InjectedTrigger(string CustomType) : IAgentTrigger;                // 由 InjectMessageAsync 内部构造，mod 一般不直接 new
```

**为什么是接口不是 record**：`TriggerKind` 决定 UI 怎么显示（玩家说的话 vs 系统提示 vs 重试），但“转成什么消息”各家可能不同（比如 `SystemTrigger` 有时要带多条、有时要带图片）。接口给了这个空间，record 会锁死。

**`Kind` 的三个消费者**：

| 消费者 | 用它干什么 |
|---|---|
| UI | `User` 显示成玩家气泡，`System` 显示成斜体提示，`Retry` 不显示 |
| `RunStartedPayload` | 带出去，让订阅者知道这轮是谁发起的（`21` §4.2） |
| 日志 / 诊断 | 区分“玩家主动”和“后台触发”的耗时 |

**为什么 `Retry` 也算一种 trigger**：自动重试会**再跑一轮 loop**，如果不给它一个 `Kind`，`RunStarted` 就没法解释“这次 run 为什么开始”（玩家没按任何东西）。

### A.4b 模型与参数：类型定义

```csharp
public enum CycleDirection { Forward, Backward }

public enum ModelChangeStatus
{
    AppliedNow,   // loop 空闲 → 立刻生效
    Queued,       // run 中 → 下一个请求前生效
    Rejected      // 校验没过（不在 catalog / 没 key / 标记不可用），没排队
}

public sealed record ModelChangeOutcome(
    ModelChangeStatus Status,
    ModelRef?         From,
    ModelRef?         To,
    ThinkingLevel     EffectiveThinkingLevel,
    string?           RejectReason);

public sealed record GenerationParams
{
    // 注意：不含 Thinking——思考等级只走 SetThinkingLevel 一条路，避免两个来源改同一状态
    public int?                   MaxOutputTokens { get; init; }
    public float?                 Temperature     { get; init; }
    public float?                 TopP            { get; init; }
    public IReadOnlyList<string>? Stop            { get; init; }
}

[Flags] public enum ParamMask
{
    None = 0, MaxOutputTokens = 1, Temperature = 2, TopP = 4, Stop = 8, All = 15
}

public enum ModelPolicy
{
    Suggested,   // 默认：mod 只是建议，玩家可换 provider 与模型
    Required     // mod 定死：玩家能在同 provider 内换模型，但不能换家
}

public enum RestorePolicy
{
    Fallback,    // 默认：原模型不可用 → 用 settings 默认 + 插一条系统提示
    Strict       // 拒绝恢复（说书人这类要求文风连续的场景）
}
```

**四条合并规则**：

| 配置 | 合并链 |
|---|---|
| 模型 | 玩家 `settings.json` > mod `DefaultModel` > 框架默认（`Suggested` 下） |
| 请求参数 | 框架默认 → mod `Params` → 玩家覆盖（**仅限 `ParamsOpenToPlayer` 里的**） |
| baseUrl | 玩家 `models.json` > 框架内置目录 |
| 认证 | 玩家 `auth.json`（唯一来源，**框架不从别处找 key**） |

> **P5.9 口径——`SetModel(虚拟 ref)` 接受（D-340 的 P5.9 侧）**：P5.7 的 `Rejected` 是路由未接前（当时 `_models.Resolve` 对虚拟返回 null）的临时边界；P5.9 起 `ValidateSetModel` 在 `_models.Resolve(model)` 为 null 时再看 `IVirtualModelPort.FindVirtualModel(model)` 非 null → 合法**虚拟选择**。空闲 `AppliedNow` / 运行中 `Queued`（下一边界应用）；`ModelScope` 与 `ModelPolicy.Required` 对虚拟 ref 按 `ModelRef` / provider 同口径，越界仍 `Rejected`（原文案不变）；未注册且非物理仍 `Rejected`。虚拟选择的 `ModelChangedPayload { From, To = 虚拟 ref, EffectiveThinking = 按 def.ThinkingLevels clamp 后的选择档位 }`；写 `model_change{provider, modelId}` 仍是虚拟 ref。`Status.ModelName` / `ProviderName` = 选择（虚拟），`Status.ContextWindow` 初始 = `def.ContextWindow ?? 0`、路由成功后更新为路由物理窗口；`Status.ThinkingLevel` = 选择档位（按 `def.ThinkingLevels` clamp）；`IModelPort.Resolve(ModelRef?)` 对虚拟仍返回 `null`（物理 only，不变）。

### A.4c 压缩与分支：类型定义

```csharp
public enum CompactionMode
{
    AfterRun,    // 默认：排队到本轮结束再压（不打断正在生成的回复）
    Interrupt    // 照 pi：先 abort 整段，再压（干净，但打断）
}

public sealed record CompactionParameters(
    string? CustomInstructions = null,   // 给摘要模型的额外要求
    float?  TargetRatio        = null);  // 想压到窗口的百分之多少（默认 0.4）

// 压缩是"任务"，不是"配置变更"——所以不排队、不覆盖，直接返回结果
public enum CompactionStatus
{
    Completed,         // 压完了
    NothingToCompact,  // 太短，没什么可压（pi 抛异常，我们返回）
    AlreadyCompacted,  // 已是压缩后的状态（同上）
    Cancelled,         // 被 AbortCompactionAsync 取消
    Failed             // 模型调用失败 / 摘要超时
}

/// <summary>压缩完成后的"结果报告"——CompactAsync 的返回 + CompactionEnded 事件 payload。</summary>
/// <remarks>
/// **v5.33 拆名（D-234）**：策略返回的 4 字段类型原也叫 `CompactionResult`（`24` §8.2.3），
/// 与本类型**同名不同形**。已改名 `CompactionOutput`。**本类型只给框架用**——
/// `Status` / `Elapsed` / `ModelUsed` 三个值策略自己算不出来，不能让 mod 填。
/// **v5.33 字段名统一（D-235）**：第 2 个字段 `CompactionEntryId` → `SummaryEntryId`
/// （`21` §4.2 的 `CompactionEnded` 行用的就是后者，且语义更准：它是"摘要那条 entry 的 id"）。
/// **`FirstKeptEntryId`（切点）不参与这个统一**——它与"摘要 entry 的 id"是两个不同的 id。
/// </remarks>
public sealed record CompactionResult(
    CompactionStatus Status,
    string?          SummaryEntryId,      // v5.33 改名（原 CompactionEntryId）
    int              TokensBefore,
    int              TokensAfter,
    int              EntriesSummarized,
    int              EntriesKept,
    TimeSpan         Elapsed,
    string?          ModelUsed,
    string?          ErrorMessage);

public sealed record NavigateOptions(
    bool   Summarize          = true,     // 要不要为被放弃的分支写摘要
    string? CustomInstructions = null,
    string? Label              = null);

// 实现面 seam（默认实现照搬 pi 的 findCutPoint + 白名单）
public interface ICompactionStrategy
{
    CompactionPlan          Plan(CompactionInput input);                              // 纯函数，可单测
    Task<CompactionOutput>  SummarizeAsync(CompactionPlan plan, CancellationToken ct); // 调模型；v5.33：CompactionResult → CompactionOutput（D-234）
}
```

**`Plan` 与 `Summarize` 分开的理由**：前者是纯函数（算切点、算保留哪些），可以单测；后者要调模型，贵且不确定，可 mock。pi 把两步揉在 `prepareCompaction` + `compact()` 里，我们的压缩逻辑因此没法独立验证。

#### `Anchor`：为什么它不进内核（v5.21 撤回 `Kind`）

**曾经的方案**：给 `LabelEntry` 加 `Kind{Bookmark, Anchor}`，让 `GetAnchorsAsync` 能筛出“可回退的点”。

**撤回了。** pi 已有的三件就够：

| 需要什么 | pi 怎么给 |
|---|---|
| 给某个位置起名 | `LabelEntry{TargetId, Label}` |
| 回到那个位置（分叉） | `NavigateTreeAsync(targetId)` |
| 在人机界面里只看打过标签的 | `tree-selector` 的 `labeled-only` 过滤 |

**`Kind` 站不住的三条**：① 它唯一的消费者 `GetAnchorsAsync` 本身是自造；② 它省不了 mod 的语义存储（“第 3 章的存档点”只能落 `custom` entry）；③ 它预设了“可回退点必须用 label 表达”——把策略写进字段（A-6），而代价是改**落盘格式**。

**外置方案**：`samples/Checkpoints` 用 `AppendEntry("mymod.checkpoint", {label, note})` 存语义，UI 自己列，`NavigateTreeAsync` 回去。

> 详细举证与连带删除见 §B.6.9。

### A.4d 重试与命名：类型定义

```csharp
public sealed record RetryPolicy
{
    public bool   Enabled     { get; init; } = true;
    public int    MaxAttempts { get; init; } = 3;
    public int    BaseDelayMs { get; init; } = 1000;
    public float  Multiplier  { get; init; } = 2f;
    public int    MaxDelayMs  { get; init; } = 30_000;

    // 只有这四类可重试。AuthError(401/403) / BadRequest(400) / ModelNotFound(404)
    // 不在枚举里 —— 重试它们只会烧钱，不会成功。
    public IReadOnlyCollection<RetryableError> RetryOn { get; init; }
        = new HashSet<RetryableError> { RetryableError.RateLimit, RetryableError.ServerError,
                                        RetryableError.Timeout,   RetryableError.NetworkError };
}

public enum RetryableError { RateLimit, ServerError, Timeout, NetworkError }
```

**`RetryOn` 是相对 pi 的一处“增”**：pi 把重试条件硬编码在查 status code 的地方，而 43 家 provider 的错误码语义并不统一（有的把限流写成 400）。给集合是“场景真存在”，不是“以防万一”。

**为什么 `AuthError` 不在枚举里**：这是**机制不是策略**——重试一个 401 永远得到 401，只是多花一次钱。mod 想加也加不进去。

> **P5.8 记实（2026-12-16）**：
> - **`RetryOn` 防御性复制**：`init` 时把传入集合复制进新数组（`null` → 空集——谁都不重试，保守）；构造后外部改源集合 / 强转 `HashSet` 都改不到会话用的快照（`RetryPolicy.RetryOn` 背后是 `RetryableError[]`，构造后不再可变）。
> - **四类分类**（`RetryController.Classify`：有序正则、先命中先得、`IgnoreCase | CultureInvariant` + 1s `MatchTimeout`，超时按不命中走兜底）：`RateLimit`（`rate.?limit` / `too many requests` / `429`（前后非数字）/ `throttl` / `slow_down` / `rate increased` / `overloaded` / `server_busy` / `high demand` / `capacity` / `ResourceExhausted` / `admission ceiling`）→ `Timeout`（`timeout` / `timed out` / `ETIMEDOUT` / `cut short`）→ `NetworkError`（`ECONN` / `ENOTFOUND` / `EAI_AGAIN` / `connection` / `socket` / `network` / `fetch failed` / `websocket` / `http/?2` / `reset` / `closed` / `upstream`）→ 其余兜底 `ServerError`。**可重试性仍由 `Ai.Utils.Retry.IsRetryableAssistantError` 判定（不重写那套表）**；分类只决定 `RetryOn` 过滤与事件载荷。
> - **`SetAutoRetryEnabled(bool)`**：写**会话级开关**（初值 = `policy.Enabled`），更新 `Status.AutoRetryEnabled`，返回生效值；**会话开关是唯一判据**（`policy.Enabled == false` 时 `SetAutoRetryEnabled(true)` 仍真正启用并返回 `true`）；只影响下一次重试判定，不取消已在进行的退避 / 重试；disposed → ODE。
> - **`AbortRetryAsync()`**：无重试在跑 → 已完成 Task（no-op）；退避或重试请求在飞 → 取消（`_retryAbort` CTS）→ run 以 **`Failed`** 结束（不是 `Aborted`），发 `RetryEnded{Success=false, FinalError=<最近错误>}`，状态清零；不影响压缩 / 分支总结；disposed → ODE。
> - **判定顺序**（每次 Core 请求以 `StopReason.Error` 返回后）：`IsRetryableAssistantError` 放行 → 会话开关开 → `retryCount < max(0, MaxAttempts - 1)` → `Classify` ∈ `RetryOn`。**不重试**：`StopReason.Aborted` / `Length` / `ToolUse`、401/403/400/404、配额 / 计费 / 溢出（`IsRetryableAssistantError` 的 NonRetryable 表挡住）。
> - **退避与事件**：`delayMs = (int)min(MaxDelayMs, BaseDelayMs * Multiplier^(n-1))`（≤0 钳 0）；先状态后事件（`RetryScheduled` → 状态 `IsRetrying=true` / `RetryAttempt=n` / `NextRetryAtTicks`），分段 ≤1s 退避每段 `Beat()`，退避结束清 `NextRetryAtTicks` + `RetryStarted{Reason=null}`。**一次重试串只发一条 `RetryEnded`**（成功 `Success=true` / 终败 `Success=false, FinalError`）。失败尝试用 append-only 的 `ContextEditEntry{TargetId=失败 assistant entryId, Replacement=null}` 摘出投影并发 `EntryAppended(Kind=ContextEdit)`，原 message 仍在 entries 与 `State.Messages`；重试用 `Core.AgentLoop.RunContinueAsync` 在同一份 transcript（从 `State.Messages` 重建、引用相等移除末尾失败 assistant）上续发，**不重投影、不重跑工具**；不满足 `Continue` 的「末条为 user / toolResult」前提 → 不重试、按 `Failed` 收尾。`ConsecutiveFailures`：`Failed` +1、`Completed` 归 0、`Aborted` 不变。
> - `RetryScheduled` 载荷：`Kind=ModelRequest`、`Attempt=n`（从 1 起）、`MaxAttempts = max(0, MaxAttempts - 1)`（`MaxAttempts` 含首次）、`DelayMs`、`Cause = ErrorMessage ?? "Unknown error"`。

### A.4e2 缓存预热：类型与语义

```csharp
public enum CacheWarmingMode
{
    Off,        // 框架默认：不预热（不替 mod 花钱）
    Streaming,  // 只在一个 run 还没结束时续（间隔接近 TTL，收益确定）
    Idle        // 空闲时也续（赌玩家会回来，按概率算期望收益）
}

public sealed record CacheWarmingStatus(
    CacheWarmingState     State,             // Inactive / Scheduled / Refreshing
    string?               Reason,            // 为什么没在预热
    long?                 NextWarmAtTicks,
    CacheWarmingDecision? Decision,           // 上一次决策（含期望收益）
    bool                  ExtensionOverride); // 扩展改过 action（照搬 pi 的 extensionOverride）

public enum CacheWarmingAction { Warm, Stop }
public enum CacheWarmingPhase  { Streaming, Idle }

/// <summary>一次“续不续”的完整分析。给 Status 看全量，给扩展只给前四个（见 23 §六之二）。</summary>
public sealed record CacheWarmingDecision(
    CacheWarmingPhase  Phase,
    decimal            WarmCost,
    decimal            MissCost,
    float              ContinuationProbability,
    decimal            ExpectedSavings,
    bool               EconomicsAvailable,    // 价格或 prompt 大小未知时为 false
    CacheWarmingAction Action);
```

**为什么照搬而不是砍**（v5.19 修正）：曾有判断“我们请求间隔要么远小于 TTL、要么远大于 TTL，预热没有收益”——这个判断是把**三个 mod 的当前形态当成了全体**。实际上：

**框架默认 `Off`，mod 显式开启**。默认值本身就是一个决定，内核不该替 mod 先花一次钱。开启之后按服务类型选档：

| 服务类型 | 开启后该选 | 理由 |
|---|---|---|
| 药老（稀疏对话） | 保持 `Off` | 间隔远大于 TTL，续不上 |
| 江湖有灵（过月连续调用） | `Streaming` | run 内多轮，间隔接近 TTL |
| 说书人（长文生成） | `Streaming` | 同上，prompt 大，收益高 |

mod 在 `ModelOptions.CacheWarming` 给档位，玩家可在设置里改。**这是“给能力不给决定”的标准例子**——包括默认值在内：默认开等于替 mod 做了“你愿意为续缓存花钱”的决定。

> **P5.8 记实（2026-12-16）**：
> - **默认 `Off`**：`CacheWarming` 初值 = `options.Model?.CacheWarming ?? Off`；`Status.CacheWarming` 默认 `null`；`SetCacheWarmingMode(Off)` 后写 `Inactive` + reason `"cache warming disabled"`。未知枚举值 → `ArgumentOutOfRangeException`；disposed → `ODE`；返回生效值。
> - **`SetCacheWarmingMode` 按档重判（`OnModeChanged`，不是无条件清空）**：新档 `Off` → `Stop("cache warming disabled")`；`Streaming` 且已 settle（`Phase == Idle`）→ `Stop("agent run settled")`；未 settle → 保留 run；`Idle` 且已 settle → 保留（已是 Idle 档）。
> - **捕获**：`AgentLoop` 的 `StreamFn` 包装在每次**真实请求**拿到终态 assistant（非 `Error` / `Aborted`）后调 `CacheWarmer.OnRequestCompleted(model, transcript, options)`：`Off` → 不动；不可重放 → `"request cannot be replayed safely"`；TTL 不可得 / delay 不可得 → `"cache lifetime unavailable"`；否则记 run + `NextWarmAtTicks = now + delayMs` + 排定时器 → `Scheduled`（`Task.Delay` + `CancellationToken`；定时器寿命随 session，`DisposeAsync` 取消）。
> - **定时器到点（`FireAsync`）**：校验 run 有效 → 安全窗（streaming 1h / idle 30min）→ 刷新截止点 `NextWarmAt + (ttl - delay) / 2`（超过 → `"cache lifetime unavailable"`）→ `TokenEstimator.EstimateMessages(transcript)` → `Ai.Utils.CacheWarming.EvaluateCacheWarming` → 映射成 Runtime `CacheWarmingDecision`（`decimal` / `Action` 枚举 / `float`）→ **此刻才调** `ExtensionRegistry.EvaluateCacheWarmingDecision`（四字段事件；异常回退框架决定）→ `Warm` 走 `IModelPort.Stream(GetCacheWarmingRequestOptions(options))`（`MaxTokens=1` / `DisableContinuation=true` / `MaxRetries=0`，不经 `StreamFn`、不触发预热 / 重试），成功写 `UsageEntry{Kind="cache_warm"}`（不发事件）并重排下一次，失败 → `"warm request failed"`；`Stop` 结束预热直到下一次真实请求。
> - **run 收尾**：`Streaming` 档 → `Stop("agent run settled")`；`Idle` 档 → `Phase = Idle`，若 `nextWarmAt` 超过 `startedAt + 30min` 或已过期 → `"30-minute idle safety limit reached"`。`SetModel` / `NavigateTreeAsync` / 压缩 → `"conversation context changed"`。
> - **`Status.CacheWarming` 四样**：`State`（`Inactive` / `Scheduled` / `Refreshing`）、`Reason`（12 个字面量：`"cache warming disabled"` / `"waiting for first request"` / `"agent run settled"` / `"conversation context changed"` / `"request cannot be replayed safely"` / `"cache lifetime unavailable"` / `"one-hour safety limit reached"` / `"30-minute idle safety limit reached"` / `"expected savings below threshold"` / `"cache economics unavailable"` / `"stopped by extension"` / `"warm request failed"`）、`NextWarmAtTicks`（Stopwatch 刻度）、`Decision`（7 字段）、`ExtensionOverride`。**预热期间 `Status.Phase` 不变、`IsIdle` 不受影响**（预热不是 run）。

### A.4e3 虚拟模型：类型与路由

**照搬 pi 的 `virtual-models.ts`**（曾被 `ModelRuntime` 连带砍掉，v5.22 补回）。

```csharp
public enum ModelRouteReason
{
    User,          // 用户消息后的第一个请求
    Continuation,  // loop 内其余请求（工具结果之后）
    Retry,         // 失败重试（含压缩后因超窗重试）
    Direct         // loop 外的请求（压缩摘要、扩展调用）
}

public sealed record ModelRouteRequest
{
    public required ModelRef                    Selected      { get; init; }  // 选中的虚拟模型
    public required ThinkingLevel               ThinkingLevel { get; init; }
    public required ModelRouteReason            Reason        { get; init; }
    public          ModelRef?                   Previous      { get; init; }  // 上次成功的物理模型
    public          JsonNode?                   State         { get; init; }  // 上次路由状态（从 branch 读回）
    public required IReadOnlyList<AgentMessage> Messages      { get; init; }  // 本轮完整上下文（含 system）
    public          FailedRequestInfo?          Failed        { get; init; }  // 仅 Reason == Retry
}

public sealed record ModelRoute(
    ModelRef      Model,                       // 必须是已注册且有凭据的物理模型
    ThinkingLevel ThinkingLevel,
    JsonNode?     State = null);               // null = 保持上次状态

public sealed record FailedRequestInfo(
    ModelRef         Model,
    ThinkingLevel    ThinkingLevel,
    AssistantMessage Message);                 // 含 StopReason 与 ErrorMessage

public sealed record VirtualModelDefinition
{
    public required string                        Provider        { get; init; }  // 可挂在已有厂商下
    public required string                        Id              { get; init; }
    public required string                        Name            { get; init; }
    public          int?                          ContextWindow   { get; init; }
    public          int?                          MaxOutputTokens { get; init; }
    public          IReadOnlyList<ThinkingLevel>? ThinkingLevels { get; init; }
    public required Func<ModelRouteRequest, CancellationToken, Task<ModelRoute>> Route { get; init; }
}
```

**四个已定的语义**：

| # | 语义 | 理由 |
|---|---|---|
| 1 | `Messages` 给**全量**（含 system） | 路由要看内容——pi 的 `jev-router` 就是拿首条用户消息喂分类器判复杂度 |
| 2 | `State` 是 `JsonNode`，框架不解析 | 状态是扩展自己的形状（`{phase, model}` 之类），框架只管存取 |
| 3 | **路由失败 = 请求失败，不 fallback** | pi 的语义：失败的 message 记录虚拟模型。静默 fallback 会改变行为而没人知道 |
| 4 | 选中虚拟模型时，`Status.LastUsedModel` 给**物理**模型 | “实际跑了谁”是事实；虚拟模型是选择，不是事实 |

**为什么路由可以是 async**：路由本身可以调模型（分类器）。这是它不能做成纯函数的原因，也是它必须在内核里有挂载点的原因。

**为什么状态存 `custom` entry 而不是 `session_info`**：它要**跟 branch 走**——切分支后路由状态必须回到该分支上的值。`custom` entry 天然满足（pi 用 `customType = "pi.virtual-model-state"`）。

> **P5.9 实现记实（2026-12-16，虚拟模型路由落地；`VirtualModelRouter`）**：
> - **选择 vs 路由物理分离**：`_current` / `Status.ModelName` / `ProviderName` / `Status.ThinkingLevel`（按 `def.ThinkingLevels` clamp）= **选择**（虚拟或物理）；`Status.ContextWindow`（路由成功后）/ `TurnStartedPayload.Model` / `Status.LastUsedModel` / `PrepareRequest` 请求的模型 / R17 `model_context_snapshot.ModelName` = **路由后的物理模型**；绝不用虚拟 ref 构造 `Ai.Model`（`AgentRequestUpdate` / `config.Model` 恒物理）。路由本身不发 `ModelChanged` / `ThinkingChanged`，也不发 `EntryAppended`。
> - **四档 `Reason`**：首轮 `ClassifyReason`（通常 `User`，`InjectedTrigger` 空 prompt 可为 `Continuation`）；后续轮 `ClassifyReason(turn.Context.Messages)`（最后一条 assistant 之后有 `UserMessage` → `User`，否则 `Continuation`）；重试固定 `Retry`；压缩摘要 / 分支摘要固定 `Direct`。`Previous` = 最后一条 `StopReason` 非 `Error` / `Aborted` 的 assistant 的 `(Provider, Model)`（无 → null）；`Failed` 仅重试：`new FailedRequestInfo(失败 assistant 的 ref, 失败 assistant 的 ThinkingLevel 映射（`Off`/缺失 → 当前选择档位）, 整条失败 assistant)`。
> - **四类路由点**（首轮 / 后续轮 / 重试 / `Direct`）：① 首轮在 `RunStarted` + `Phase=Thinking` 之后、首次 `Core.AgentLoop.RunAsync` 之前——`routeMessages = published + prompts`，成功更新 `currentModel` / `Status.ContextWindow` / 本次请求 `Model` 与 `StreamOptions.Reasoning`（按物理 `ModelMapping.Clamp` 后的档位）；② 后续轮 `PrepareNextTurnAsync`（Core 在发 `TurnStart` 前调）——**每次虚拟选择都路由**（即使选择未变），返回 `AgentLoopTurnUpdate { Model = routed.Physical, ThinkingLevel, Context }`，`TurnStartedPayload.Model` 已是路由物理；③ 重试在 `RetryStarted` 之后、`RunContinueAsync` 之前，带 `Reason = Retry` 与 `Failed`；失败 → `EndRetry(false, …)` + `break`，`RunResult.Failed`（不记崩溃、不再排重试）；④ `Direct` 见下。`OnThinkingLevelSelect` 的扩展档位仍只覆盖该次请求的 `StreamOptions.Reasoning`，**不回灌** `Route` 的输入、同一次请求不调两次 router。
> - **`SetModel(虚拟)` 接受**：空闲 `AppliedNow` / 运行中 `Queued` / scope・policy 仍 `Rejected`；`ResolveStartupModel` 首选（分支 `model_change` / `options.Model.Default`）命中已注册虚拟 → 以虚拟为选择（不调 `IModelPort.Resolve`、不抛）；分支为未注册虚拟名 → 走既有 `RestorePolicy`（`Strict` 抛 / `Fallback` 取默认）；`IModelPort.Resolve` 仍物理 only。
> - **state = `custom`**：`customType = "virtual_model_state"`（框架保留、不带 `.`）；`data = { provider, modelId, state }` camelCase；只有 `Reason != Direct` 且 `route.State` 非 null 且非 `request.State` 同引用（`ReferenceEquals`）才写；写在请求发送前（请求随后失败 state 仍保留）；**不发 `EntryAppended`**；`ReadState` 按当前分支 `facts.Index.Path` 倒序找最后一条匹配 `(provider, modelId)` 的 `custom`，返回 `state` 深拷贝（缺失 → null、坏形状跳过、不抛）；`Direct` 不读不写 state；`cloned` 写保证 router 之后改 `route.State` 不影响已落盘。
> - **路由失败**：`VirtualModelRouteException`（`internal sealed`，非 `OperationCanceledException` 子类）——Router 抛 / 返回 null / 返回已注册虚拟 / 目标是未注册或无凭据物理 / 状态写入 IO 失败均归一成失败 → `RunResult.Failed`、`LastError` 含原因、无 `MessageEnded`、无 assistant `MessageEntry`、**不写 `CrashLog`**、不自动重试、不 fallback；`RunStarted` / `RunEnded` 仍成对；`ct` 已取消时 Router 抛的 OCE 原样按取消（`Aborted`）处理。`Direct` 路由失败：压缩 → `CompactionStatus.Failed`（不逃出 `RunAsync`）；分支摘要 → 按既有“模型失败 → null”语义（不改 leaf、不抛）。
> - **`Direct` 路由**：`DefaultCompactionStrategy` 与 `BranchSummarizer` 经 `ModelController.ResolveDirectModelAsync(messages, ct)`——虚拟选择走 `Route(Reason = Direct, State = null, Previous = null, Failed = null)`（不读不写 state）；物理选择走 `ResolveCurrentModel` 等价路径（不调 `Route`）；`CompactionResult.ModelUsed` 取最近一次成功解析 / 路由的物理模型 id（`ModelController.LastPhysicalModelId`，虚拟选择下不再 null）。
> - **`Projector` 折叠谓词**：`Project` / `ScanState` 末位加可选 `Func<ModelRef, bool>? isVirtualModel = null`（默认 null = 现行物理规则逐字等价）；最后一条 `model_change` 的目标 `isVirtualModel` 为真 → 分支 `Model` 保留该虚拟 ref、其后的 assistant 物理模型不覆盖；新的 `model_change`（物理或虚拟）一律覆盖并重算；调用方（`ModelController` / `AgentLoop` 投影 / `NavigateTreeAsync`）传 `r => VirtualModelRouter.IsRegisteredVirtual(models, r)`。
> - **恢复**：重开同一 store 时，`model_change{虚拟 ref}` 折叠回选择（`Status.ModelName` 虚拟），下一次 run 起点重新路由；`ResolveStartupModel` 对已注册虚拟不再 fail-closed。

### A.4e 消息注入：类型定义

```csharp
public sealed record InjectedMessage(
    string  Text,                              // 给模型看的内容
    string  CustomType,                        // 程序标识（落成 CustomMessageEntry.CustomType）
    string? Source              = null,        // 人类可读来源："玩家执行了命令" / "系统事件"
    bool    Display             = true,        // UI 里画不画
    bool    Summarizable        = true,        // 是否进摘要输入（v5.24 新增）
    bool    TriggerTurn         = false,       // 是否叫醒模型开一轮（v5.24 新增）
    bool    ExcludeFromContext  = false);      // 记 entry 但不进上下文（pi 的 excludeFromContext）
```

**三个开关是两个维度，不要混**：

| 开关 | 控制什么 | 典型用途 |
|---|---|---|
| `ExcludeFromContext` | **连模型都看不见**（只落盘） | 记一条“玩家点过这个按钮”，给审计用 |
| `Summarizable` | 进上下文，但**不进摘要输入** | 状态快照（`好感 40` 不能被摘要写成“关系不错”） |
| `TriggerTurn` | 是否**主动开一轮** | 后台任务完成、世界事件发生 |

**`ExcludeFromContext=true` 时 `Summarizable` 无意义**（都不进上下文了），实现时短路。

**四个入口的分工**（这是最容易选错的地方）：

| 入口 | 消息性质 | 会触发模型响应吗 |
|---|---|---|
| `EnqueueSteer` / `EnqueueFollowUp` | **玩家说的话** | ✅ 会（模型以为在跟它说话） |
| `ITool` 的返回值 | 工具结果 | 只在模型主动调用时产生 |
| `InjectMessageAsync`（`TriggerTurn=false`） | **系统注入** | ❌ 不会，只是让模型“下次看到” |
| `InjectMessageAsync`（`TriggerTurn=true`） | 系统注入 + 主动开路 | ✅ 会，但**消息来源仍是系统**（UI 显示方式不同） |

**`TriggerTurn` 的两种时机**：

| 当前状态 | 行为 |
|---|---|
| 空闲 | 立即开一轮（框架内部调 `RunAsync`） |
| 正在跑 | **不打断**。落盘后排队，本轮结束后开下一轮——不插进当前轮（`toolCall` 与 `toolResult` 之间不能插任何东西，插了序列就非法） |

**流式中的处理照抄 pi**：进 pending 队列，`agent_end` 时 flush。

**谁可以调**：`IAgentSessionControl.InjectMessageAsync`（会话级入口），以及**三个运行时 ctx**（`IToolContext` / `CommandContext` / 钩子参数）——语义完全一致，都是“写一条 `custom_message` entry，按开关决定进不进上下文”。`IExtensionApi`（注册期）也能调，消息排到 pending 队列，第一次 run 时进上下文。

**为什么扩展必须能调**：`26` §4.2 的 worldstate 全靠它——工具读到状态变化，扩展要把 delta 说给模型听。没有这个入口，“状态观测”这个能力就不存在（只存在于文档里）。

> **P5.7 落点注（2026-12-16）**：`IExtensionHost.InjectMessageAsync` 已落 P5.7，但**只支持普通路径**（`TriggerTurn == false && ExcludeFromContext == false`）：写一条 `custom_message` entry（`CustomType` / `Text` → `Content` / `Display` / `Summarizable`），随后发 `EntryAppended(Kind=CustomMessage)` + `MessageInjected`（payload 的 `TriggerTurn` 恒 `false`）；`Source` 与 `TriggerTurn` / `ExcludeFromContext` 不持久化。两个开关任一为 `true` → `NotSupportedException("P5.8: InjectMessageAsync 的 TriggerTurn / ExcludeFromContext 还未实现")`（fail-closed，不写语义错误的 entry）。**`AgentSession.InjectMessageAsync` 与 `IToolContext.InjectMessageAsync` 仍是 `throw new NotImplementedException("P5.8: …")`**——P5.8 接上同一静态助手 `AppendInjectedMessageAsync` 并补 `TriggerTurn` 开轮 / 流式排队 / `ExcludeFromContext`。R16 劝告走同一个静态助手（`customType = "tool_repeat_advisory"`）。
>
> **P5.8 记实（2026-12-16）——P5.7 的 `NotSupportedException` 边界已被取代**：**三个入口同一路径**（`AgentSession.InjectMessageAsync` → `AgentLoop.InjectMessageAsync`；`ToolContext.InjectMessageAsync` → `ToolRegistry.AttachInjector` 指回 loop，未接线 → `InvalidOperationException("注入通道未接线")`；`IExtensionHost.InjectMessageAsync` → 转发 loop）。**落盘**：`CustomMessageEntry{CustomType, Content, Display, Summarizable = ExcludeFromContext ? false : 原值, ExcludeFromContext = ExcludeFromContext ? true : null}`，发 `EntryAppended(Kind=CustomMessage)` + `MessageInjected`（**`TriggerTurn` 从此如实**）；`Source` 不持久化。**时机**：**空闲**（`_gate` 空闲且已 `MarkOpened`、未 closing）立即写，`TriggerTurn=true` 后台起一轮（`InjectedTrigger(msg.CustomType)`，不 await，异常捕获记诊断 / `SetError`）；**忙**（run / 压缩 / 导航 / 注册事务持门）进内存 `_pendingInjected` 队列（保序；`Status.PendingInjectedCount` = 队列长度，`Status.PendingMessageCount` = `Queue.Count + PendingInjectedCount`），**每个持门操作释放门后统一 flush**（`RunCoreAsync` / `CompactAsync` / `NavigateTreeAsync` / `RegisterAsync`），flush 后若 `TriggerTurn=true` 在门外后台起一轮；`ExcludeFromContext=true` 投影会跳过（不破坏 `toolCall` / `toolResult` 相邻）**忙时也立即可写**；装配期（`_opened == false`）立即写 entry、`TriggerTurn` 由 `MarkOpened()` 后门外起；closing → `InvalidOperationException("session is closing")`；`msg is null` → ANE、`ct` 取消 → OCE、disposed → ODE。**`ExcludeFromContext` 投影**：`Projector` 对 `ExcludeFromContext == true` 的 `CustomMessageEntry` 产出 `[]`（不进 `Messages`、不进摘要输入、不影响上下文体积）；`GetHistoryAsync` / `GetRecentEntries` 仍返回它；重开后仍被跳过（旗标在 entry 上）。

### A.4f 扩展读回自己的状态

`AppendEntry` 只写不读就是半个功能。扩展必须能读回自己的抽屉，否则“重启后恢复状态”“读上次基线做 diff”都做不了。

```csharp
public sealed record CustomEntrySnapshot(
    string    EntryId,
    long      TimestampUtcTicks,
    JsonNode? Data);

// 四个 ctx 都提供（和 AppendEntry 并列）
IReadOnlyList<CustomEntrySnapshot> GetCustomEntries(
    string customType,      // 必填：只给"你自己的抽屉"
    int    max = 50);       // 只给最近 N 条；取最后一条就是当前状态
```

**三条约束，每条都有理由**：

| 约束 | 理由 |
|---|---|
| `customType` **必填** | 能读别人的，就不叫“自己的抽屉”了 |
| 只返回**当前分支**（`getBranch` 语义） | 切分支后状态自动正确；别的分支与你无关 |
| 只返回 `custom` 类型 | 读不到 message / 系统 entry，也就拼不出会话内容 |

**为什么不给全量 `entries`**：`23` 附一那条“不给打开 entries 的入口”仍然有效——它防的是“遍历全树、读别的分支、读系统信息”。扩展需要的是“我的状态”，不是“整个会话”。

**`max` 为什么要有**：plan-mode 每次变化存一条完整快照，几十条足够。没有上限，高频扩展能让这个方法变慢。

**读法**：`GetCustomEntries("yaolao.state-baseline", 1)` 取最后一条 → 反序列化 → 就是上次的基线。**后来者覆盖前者**，不做增量（append-only 下没有“改”）。

## A.5 `IAgentSessionAdmin`（9 个成员）

```csharp
public interface IAgentSessionAdmin
{
    // IExtension 属 R2（不是 R3 的装配契约）——四个动作全落在 R2 能力内，见 18 §三之二·补二 / 27 §4
    Task RegisterExtensionAsync(IExtension ext, CancellationToken ct);   // 运行期追加，串行生效
    Task ReloadAsync(ReloadScope scope, CancellationToken ct);            // 只重读磁盘，不动扩展
    bool HasExtensionHandlers(AgentSessionEventKind kind);                 // 先问再构造（省构造成本）

    Task<string>       ExportJsonlAsync(string? outputPath, CancellationToken ct);  // 当前分支；要求空闲
    Task<Diagnostics>  BuildDiagnosticsAsync(CancellationToken ct);      // 本地排障，含脱敏，不上传

    // v5.30 新增：隔离裁决（23 §七）。补一条 tool_result + 解除"暂停后续 Accumulative 写"。
    // Retry 只能由人点——"再写一次"是框架唯一不敢自动做的事。建议要求空闲。
    Task ResolveQuarantineAsync(
        string inputId, QuarantineVerdict verdict, string? note, CancellationToken ct);

    ICredentialStore   Credentials { get; }                              // 写 key、查状态、测连通
    IModelCatalogAdmin ModelCatalogAdmin { get; }                        // 自定义 provider

    ValueTask DisposeAsync();                                            // 五步，见 23 附二
}
// NavigateTreeAsync 不在 Admin：它移动 leafId（改会话状态），而且玩家会直接用它 → 归 Control（v5.25）
```

> **P5.7 记实（2026-12-16）**：三个成员在 `AgentSession` 里都是一行转发到 `ExtensionRegistry`——
> - **`RegisterExtensionAsync(ext, ct)`**：`RegisterAsync` 用 `SemaphoreSlim(1,1)` **串行**（并发两次排队）；等 `AgentLoop` 的 run / 压缩门（`WaitRegistrationLeaseAsync`）：空闲时立即初始化并生效，run / 压缩在飞时**等门**，在 run 内（工具 / 拦截 / 订阅回调里）调 → `InvalidOperationException`（不死等），closing → IOE，`ct` 取消 → OCE；`null` → ANE，disposed → ODE。`InitializeAsync` 抛 → **原样上抛**，已注册项按 undo 逆序**回滚**，失败扩展的 `DisposeAsync` 被调**一次**（异常吞）。成功不发新事件；同实例重复注册不查重。
> - **`HasExtensionHandlers(kind)`**：`EventDispatcher.HasExtensionSubscriber`——**只认扩展的 `On` 订阅**（`isExtension: true`）；mod 直接 `session.Subscribe(...)` **不算**，6 个拦截 handler 也不算；退订或 5 连败自动退订后变 `false`；disposed → ODE。
> - **`ReloadAsync(scope, ct)`**：空闲检查（`RequireIdleLease`：忙 → `InvalidOperationException`，**不等待**；closing → IOE）+ 按位执行三档（实际效果见 A.5c）；**不发事件**（D-178）；未知位 → `ArgumentOutOfRangeException`；`scope == 0` → no-op；disposed → ODE。
>
> **P5.8 记实（2026-12-16）**：Admin 剩的三个成员在 `AgentSession` 里都是一行转发——
> - **`ResolveQuarantineAsync(inputId, verdict, note, ct)`**：`disposed` → ODE、`inputId == null` → ANE、`ct` 取消 → OCE、未知 `verdict` → `ArgumentOutOfRangeException`；**要求空闲**（`_gate.Wait(0)` 失败 → `InvalidOperationException("裁决隔离要求会话空闲")`）；当前分支 `tool_quarantine` 中按 `inputId` 找无对应 `tool_result` 的一条，找不到 → `InvalidOperationException("没有该 inputId 的未裁决隔离")`。三裁决：`Applied` → 补 `tool_result`（`IsError=false`，文本 `note` 非空取它，否则 `"已生效（人工裁决）"`）；`NotApplied` → 补 `tool_result`（`IsError=true`，文本 `note` 非空取它，否则 `"未生效（人工裁决，未重放）"`）；`Retry` → 写一条新 `tool_dispatched` → 用 `tool_pending.args` 原文 + **同一个 `inputId` / `toolCallId`** 调 `ITool.ExecuteAsync` → 落 `tool_result`（成功 `IsError=false` + 结果文本；抛 → `IsError=true` + 异常消息；工具缺失 → `IsError=true` `"工具 <name> 不存在，未重放"`）。落盘走 `facts.AppendAsync(..., None)` → 发 `EntryAppended(Kind=Message)`（不补 `MessageEnded` / `ToolStarted` / `ToolEnded`）→ 刷新计数 + `SignalIdle()`。**没有任何自动路径调 `Retry`**（「再写一次」只能由人点）。
> - **`BuildDiagnosticsAsync(ct)`**：`ct` 取消 → OCE、disposed → ODE、**不要求空闲**（只读快照）。返回 8 字段 `Diagnostics`（`Environment` / `ConfigSummary` / `Crashes` / `ResourceDiagnostics` / `PendingWriteCount` / `UnresolvedQuarantineCount` / `RecentContextSnapshots` / `LogTail`）；两个计数用 `Quarantine.Count(facts)` **现算**（不是读旧 `Status`）；`RecentContextSnapshots` = 最近 5 条（旧→新）；`LogTail` 本期恒空数组（无 trace 管线，归 P6）；`Environment` / `ConfigSummary` 是 `key=value; ...` 一行、脱敏三条（见 `23` 附六）。
> - **`GetSessionStatsAsync(ct)`**：`ct` 取消 → OCE、disposed → ODE、只读不持门；只算**当前分支**（`facts.Index.Path`）——`UserMessages` / `AssistantMessages` / `ToolCalls`（assistant 里 `ToolCall` 个数）/ `ToolResults` / `TotalMessages = User + Assistant + ToolResults`（system 与 `custom_message` 不计）/ `TokenUsage`（`Total = Input + Output + CacheRead + CacheWrite`）/ `Cost`（assistant usage + `UsageEntry`（如 `cache_warm`）的 `Cost.Total` 累加）/ `LastActiveAt`（分支最大 entry 时间戳 → `DateTimeOffset`；空分支 `null`）。

### A.5b 两个窄接口：凭据与目录管理

> **v5.34（A7 合一）**：本节原本是 `ICredentialStore` / `IModelCatalogAdmin` 的**第一份**定义，与 A.9 的第二份冲突（异步性 / 方法名 / `TestAsync` 的参数个数 / 返回类型全不同）。**已按 [`37-四个窄接口`](37-四个窄接口.md) §五 / §六 合一**（D-244 / D-245）——**A.9 那一份已删**。

```csharp
public interface ICredentialStore            // 管理面：能查状态、能写 key、能测连通。读不到明文。
{
    Task<CredentialStatus> GetStatusAsync(string providerId, CancellationToken ct);
    Task                   SetApiKeyAsync(string providerId, string apiKey, CancellationToken ct);
    Task                   ClearApiKeyAsync(string providerId, CancellationToken ct);
    Task<ProbeResult>      TestAsync(string providerId, string? modelId, CancellationToken ct);  // ⚠️ 真发一次小请求，会花钱
}

public interface IModelCatalogAdmin          // 管理面：自定义 provider / 模型 / 刷新
{
    void UpsertCustomProvider(CustomProvider provider);           // baseUrl + 认证方式（Bearer / ApiKeyHeader / None）
    void UpsertCustomModel(string providerId, ModelInfo model);   // 补能力元数据（context / thinking / 价格）
    bool RemoveCustom(string providerId, string? modelId);        // modelId = null → 删整个 provider
    Task RefreshModelsAsync(string? providerId, CancellationToken ct);  // 联网 GET {baseUrl}/models，失败不抛
}

public sealed record CredentialStatus(
    bool         Configured,
    AuthKind     Kind,            // None / ApiKey / OAuth
    ProbeResult? LastProbe);      // 上次 TestAsync 的结果，可为空

public sealed record ProbeResult(bool Ok, int? HttpStatus, string? Message);
```

**`CustomProvider` / `AuthScheme` / `AuthKind` 的形状见 `37` §五 / §六。** `AuthKind` 是 3 值（含 `None`），与 `Ai` 的 `AuthType`（2 值）**是两个独立类型，不做别名**——`Ai` 的"没配"是 `CheckAuthAsync` 返回 `null`，Runtime 要一个可序列化的值。

**三条边界**：

| # | 边界 | 理由 |
|---|---|---|
| 1 | key 的读写**只在 `Admin`** | `Read` 拿不到凭据，物理上不给你递刀 |
| 2 | `TestAsync` **会花钱**，不能轮询 | 它真的发一次最小请求；只能由玩家点“测试连接”触发 |
| 3 | `RefreshModelsAsync` **失败不抛** | 联网是增强不是前提；失败保留缓存 + 产一条 diagnostic |

### A.5c 重载范围：`ReloadScope`

```csharp
[Flags] public enum ReloadScope
{
    Settings  = 1,   // settings.json / auth.json / models.json
    Resources = 2,   // skill / prompt / 世界书文件（重新扫目录）
    Templates = 4,   // 系统提示词模板
    All       = Settings | Resources | Templates
}
```

**枚举里没有 `Extensions`，这是刻意的。**

| 重载什么 | 谁的东西 | reload 会动吗 |
|---|---|---|
| 磁盘配置 | 玩家 | ✅ 重读 |
| 资源文件 | mod 的文件 | ✅ 重扫 |
| **扩展注册（工具 / 命令 / 上下文分段）** | mod 的**代码** | ❌ **不动** |
| `Options.Tools` 里的静态工具 | mod 的代码 | ❌ 不动 |

**为什么不重载扩展**（与 pi 相反）：

1. 它不随磁盘变——mod 改了代码，本来就要重启游戏；
2. 让扩展重新注册就得要求 `Register` 幂等，这是凭空给作者加一条约束；
3. “改了 skill 文件”和“重新注册扩展”是两件不同的事，混在一起会让 reload 变成半个重建。

**三档操作，别混**：

| 想做什么 | 用哪个 |
|---|---|
| 改了磁盘上的配置 / 资源 | `ReloadAsync(scope)` |
| 运行期加一个扩展 | `RegisterExtensionAsync(ext)` |
| 重建整个会话 | `DisposeAsync()` + 新建 |

**前置条件**：要求空闲；有 run 在跑就抛 `InvalidOperationException`。不给 `waitForIdle` 参数——`WaitForIdleAsync` 已经有了，让调用方写两行，比框架多一种状态干净。

> **P5.7 记实（2026-12-16）**：`ReloadAsync` 落 `ExtensionRegistry.ReloadAsync`——① 离开 run 门（`RequireIdleLease`）才执行：忙 → `InvalidOperationException("会话不空闲：有 run 正在运行")`；closing → IOE；disposed → ODE；`scope` 含未知位 → `ArgumentOutOfRangeException`；`scope == 0` → no-op。② **三档实际效果**：`Resources` = `ContextAssembler.InvalidateCatalog()` + 重扫 + `Status.ResourceErrorCount = 目录诊断中非 Info 的条数`（`GetResourceCatalogAsync` 换新引用，旧引用不变）；`Settings` / `Templates` 本阶段没有磁盘来源（设置是构造入参、系统提示词模板概念不存在）→ **no-op + 各记一条诊断**（不含正文，不抛）；`All` = `Resources` 重扫 + 两条诊断。③ **不发事件**（D-178）。

## A.6 76 个方法的完整映射

| pi 组 | 数量 | 去处 |
|---|---|---|
| 读 · 27 getter | 27 | 9 → 快照 · 1 → `Messages` · 4 → 只读值 · 8 改形态 · **5 砍** |
| 读 · 11 `get*` | 11 | 11 → 查询（含 `GetCurrentPartialAsync`） |
| 听 · `subscribe` | 1 | `Subscribe`（Read） |
| 做 · 运行与打断 | 9 | Control：`RunAsync` / `EnqueueSteer` / `EnqueueFollowUp` / `Abort` / `WaitForIdle` / `ClearQueue` / `SetQueuePolicy`（`steer`+`followUp` 拆二，`Abort×2` 见压缩分支） |
| 做 · 模型推理 | 4 | Control：`SetModel` / `SetThinkingLevel` / `SetGenerationParams` / `SetModelScope`（`Cycle*` 已砍，v5.16） |
| 做 · 压缩分支 | 5 | Control 5（Compact / Abort×2 / AutoCompaction / **`NavigateTree`**）——v5.25 导航从 Admin 移入 |
| 做 · 重试与缓存 | 4 | Control：`AbortRetry` / `SetAutoRetry` / `SetSessionName` / `SetCacheWarmingMode` |
| 做 · Shell | 3 | **执行部分砍**（`ICommandRunner` 归 mod，实现面 seam）；`recordBashResult` → **`InjectMessageAsync`**；`onChunk` 流式砍；`isBashRunning` → `Status.IsCommandRunning`（改语义）；`hasPendingBashMessages` 砍 |
| 做 · 工具表 | 4 | `GetToolCatalog` 覆盖 3 个；`setActiveToolsByName` 砍（Face 重算） |
| 做 · 生命周期 | 2 | Admin：`DisposeAsync` / `ReloadAsync`（后者只管磁盘，不含扩展） |
| 做 · 扩展 | 2 | Admin：`RegisterExtension` / `HasExtensionHandlers` |
| 做 · 导出诊断 | 4 | Admin：`ExportJsonlAsync` / `BuildDiagnosticsAsync`；`SetModelScope` 挪 **Control**（同步）；**`exportToHtml` / `summarizeForBugReport` 砍** |
| 做 · 队列内容 | 2 | 砍（改 `PendingMessageCount` 进快照） |
| 做 · 其余 | 6 | `setCacheWarmingMode` / `getCallableToolNames` / `createReplacedSessionContext` 砍；`getUserMessagesForForking` → `GetForkPointsAsync`；`hasExtensionHandlers` → Admin（不计入本组，已在扩展组算过） |
| **新 · H 检查点** | **0** | **v5.21 撤回**：曾经的 `GetAnchorsAsync` / `GetAnchorAsync` / `CanAnchor` / `CheckpointId` 全部外置为示例扩展 `Checkpoints`——pi 的 `LabelEntry` + `NavigateTreeAsync` 已经够（§B.6.9） |
| **新 · I 健康** | **0** | Read：`GetHealthAsync` / `GetCrashesAsync`。**pi 无此面**——`crash-log` 可供借鉴（限额 / 过期 / `notified`），但“存活判定”无参照：pi 的终端不动就是死了，我们的画面在动 |

**合计**：Read 23 + Control 23 + Admin 9 = **55 个对外成员**（pi 派生 48 + 自造 10 − 覆盖 6 + 补 3 − 撤 1 + 补 1）。v5.26 新增 `GetRecentEntries`（UI 原料入口）；v5.30 新增 `ResolveQuarantineAsync`（隔离裁决，`23` §七）；**v5.36 新增 `RunToolAsync`（`hidden` 工具的程序调用入口，D-266）**。

**本表只记“这一组 pi 的方法去了哪个面”，不记成员清单**——成员以 A.3 / A.4 / A.5 三张表为准。上一版把成员名抄在这里，结果改了附录没回填，出现过 9 处矛盾（v5.6 的教训）。

**数字以 `24` 接口定稿为准**，这里给的是结构。

## A.7 三个消费者画像

**这是两个维度，不是一张表**：三个**面**是“同一个 session 对象的不同权限视图”；四个 **ctx** 是“不同时机下给扩展的窄视图”。混在一起数，就会漏东西（v5.25 教训）。

#### 三个面（按“改不改状态”划分）

| 接口 | 判据 | 谁持有 | 典型用法 |
|---|---|---|---|
| `IAgentSessionRead` | **不改任何状态** | UI 层 | `Status` / `Messages` / `Subscribe` |
| `IAgentSessionControl` | 改**这次运行 / 这个会话**的状态 | 业务层 | `RunAsync` / `SetModel` / `NavigateTree` |
| `IAgentSessionAdmin` | 改**生命周期 / 装配 / 凭据** | 设置 / 工坊 / 调试 | `ReloadAsync` / `RegisterExtensionAsync` |

#### 四个 ctx（按“什么时候给”划分）

| ctx | 何时拿到 | 有什么 | 不知道什么 |
|---|---|---|---|
| `ISessionHost` | `Awake` 里 | `GetOrCreateSessionAsync` / `DeleteAsync` / `CloseAllAsync` | 任何 session 内部 |
| `IPiUnityHost` | 由 Host 层构造，传给 `ISessionHost` | 四样环境能力（Files / Transport / MainThread / Snapshot） | 会话、投影、事件 |
| `IExtensionHost` | **只在 `InitializeAsync` 期间** | 注册类 + 订阅 + 拦截 + 存 + 说 + `Status`（`35` §七） | 谁调它、何时调 |
| `IToolContext` | 只在这次工具调用 | 存 + 说 + `Documents` + `RecentMessages` + **`ExecuteToolAsync`** | 会话文件、`RunAsync` |
| `CommandContext` | 只在这次命令执行 | 存 + 说 + `Reply` | `RunAsync`（防重入） |
| 拦截点参数 | 只在这次回调 | 存 + 说 + `Status` | — |

> **2026-12-04 更正**：原表把 `IPiUnityHost` 写成“`Awake` 里拿到、有 `GetOrCreateSessionAsync`”——**错了**。`IPiUnityHost` 是四样环境能力（`15` §二），**不管会话**；建/取/删会话的是 `ISessionHost`（`18` 补的定义）。两个接口分开，是因为前者由 Host 层实现、后者由 Runtime 实现，混成一个就是“R2 依赖 Host 实现细节”。

**两类都容易漏**：v5.25 之前，这张表只有第一组的前四行 + `IExtensionApi`，于是“扩展在运行期要读回自己的状态”这件事**从来没被看见**——`IToolContext` 给了 `AppendEntry` 却没给读入口。

**核对法**：每加一个面/ctx，先列全消费者；每加一个「写」，配一个「读」。

## A.8 mod 开发七阶段蓝图

| 阶段 | 做什么 | 用哪个接口 | 代码量 | 产出 |
|---|---|---|---|---|
| **0 搭项目** | 引 3 个 DLL；场景挂 `PiUnityHostBehaviour` | `ISessionHost` | 20 | 能编译、能启动 |
| **1 第一个 session** | 人设 md + 第一个工具 | `ISessionHost` + `ITool` | 80 | 能对话、能调工具 |
| **2 接 UI** | 气泡 + 输入框 + 状态栏 | `IAgentSessionRead` | 200–400 | 能看见回复 |
| **3 接游戏事件** | 过月 / 开界面 / NPC 对话 → Trigger | `IAgentSessionControl` | 60 | 能自动触发 |
| **4 加写操作** | 改状态的工具 + 写保护 | `ITool` + `IToolGuard` | 150 | 能安全改世界 |
| **5 加扩展** | 压缩策略 / 上下文分段 / 工具集切换 | `ICompactionStrategy` / `IResourceSource` / `SetActiveTools` | 100 | 行为贴合业务 |
| **6 长任务** | 段级 checkpoint、断点续跑 | `Control` + `Admin` | 80 | 10 分钟级任务 |

**合计约 700–1,000 行**，就是一个完整 mod 的框架接入成本。

## A.9 模型配置：框架与 mod 的分工

**pi 的事实**（读 `packages/ai/catalog` 核实）：

| 层 | 位置 | 何时产生 | 运行时联网 |
|---|---|---|---|
| 静态目录 | `providers/data/*.json` → `*.models.ts` → `models.generated.ts` | **构建时**（`npm run generate-models` 从 models.dev 拉） | ❌ |
| 动态刷新 | `refreshModels(context)` | 少数 OAuth 类 provider | ✅ 仅这些 |
| 用户自定义 | `models.json`（`ModelsStoreEntry`） | 用户填写 | ❌ |
| 凭据 | `auth.json`（`Record<providerId, Credential>`） | 用户填写 | ❌ |

**43 家 provider，每家带 `baseUrl` 与模型条目**（含 `contextWindow` / `maxTokens` / `reasoning` / `cost`），**全部是编译期常量**。

**分工**：

| 谁做 | 内容 |
|---|---|
| **框架** | 43 家静态目录；凭据存储（只给"配了没"，不给明文）；模型解析；连接测试；自定义 provider 注册 |
| **mod** | 设置面板 UI（厂商下拉、key 输入、模型下拉、测试按钮、保存）；多 key 切换策略；自定义 provider 表单 |

> **⚠️ v5.34（本节不再给四个窄接口的定义）**：本节原本有 `IModelCatalog`（3 成员）/ `ModelInfo` / `ProviderInfo` / `ICredentialStore` / `IModelCatalogAdmin` 五个定义，**且与 A.5b / B.6.5 的版本互相冲突**（A7 对账发现三个接口各有两份）。**已统一到 [`37-四个窄接口`](37-四个窄接口.md)**（D-242 / D-244 / D-245）。
>
> **本节保留的是推导过程**：pi 的四层目录（静态 / 动态刷新 / 用户自定义 / 凭据）、43 家 provider 的事实、框架与 mod 的分工、下面三条设计约束。**实现期只看 `37`**。
>
> **A7 顺手修掉一处格式 bug**：本节原本 L1232 起有一段**没有开围栏就闭合**的代码（`ICredentialStore` / `IModelCatalogAdmin`），已随重复定义一并删除。

**三条设计约束**（`37` §三 / §五 沿用）：

| 约束 | 理由 |
|---|---|
| **`ModelInfo` 不含凭据、不含 baseUrl 覆盖** | 凭据唯一来源是 `ICredentialStore`；baseUrl 覆盖在 `models.json`。混进来就等于给了后门 |
| **能力用**字段**，不用方法** | “支不支持思考”是静态事实，读一次就够。方法会让调用方以为它是可变的 |
| **`Pricing` 可空** | 用户自定义模型（LM Studio / Ollama）通常没有价格，强行必填会逼作者填假数据 |

**mod 侧的设置面板约 200 行**：厂商下拉 → 查状态 → 填 key → 拿模型列表 → 测试 → 切换。**零业务逻辑**。

**已知代价**：模型目录会过期（新模型发版才进 DLL）。对策三条——跟随 pi 发版重新生成（必做）、用户自定义覆盖（必做）、可选联网刷新（`37` §六 的 `RefreshModelsAsync`，接口已定，实现可第二期）。

### A.9b `AgentSession` 是什么形状（补定义）

三个接口不是三份实现，**是同一个对象的三个面**：

```csharp
public sealed class AgentSession : IAgentSessionRead, IAgentSessionControl, IAgentSessionAdmin
{
    // 55 个成员全部转发，自身不实现任何逻辑。
    // 内部只有三个协作者——这三个正好就是三层（24 §2.3）：
    private readonly Facts     _facts;      // R1：store / index / projector / export
    private readonly Session   _session;    // R2：state / queue / dispatch / runner /
                                            //     supervisor / model / compactor / retry / warm
    private readonly Assembler _assembly;   // R3：register / catalog / resources / tools / gateway

    // 例：
    public AgentStatus Status => _session.state.Status;                // 快照 · 换引用（R2）
    public Task<HistoryPage> GetHistoryAsync(HistoryQuery q, CancellationToken ct)
        => _facts.store.ReadPage(q, ct);                               // 纯转发（R1）
    public Task<RunResult> RunAsync(IAgentTrigger t, CancellationToken ct)
        => _session.runner.RunAsync(t, ct);                            // 组合 + 顺序（R2）
}
```

> **v0.1 修正（24）**：上一版把 `Status` 挂到 `_facts` 上，**这是错的**——`Status` 是运行态（`Phase` / `TurnIndex` / `RetryAttempt`），属 R2，不属 R1。同时把 `_events` 改名 `_session`：它的职责不止事件，还有状态、队列、runner。**每个成员的准确归属见 `24` §三–§五。**

**一条硬规矩防它长回 pi 的 4479 行**（`15` §四）：

> **`AgentSession` 里的方法不超过 5 行，只做三件事：转发、组合、保证顺序。任何“计算”必须下沉。**

判据：**如果一段代码需要读 entries 或算投影，它就不该在这里。**

**为什么不暴露成三个独立对象**：作者调 `RunAsync` 之后要立刻 `Subscribe`，两者必须是同一个会话的两个面；拆成三个对象会让“它们是不是同一个 session”变成一个要解释的问题。

## A.10 一张图

```
                    ┌──────────────────────────┐
   mod Bootstrap ──►│  ISessionHost            │  认识 1 个
                    └────────────┬─────────────┘
                                 │ GetOrCreateSessionAsync
                    ┌────────────▼─────────────┐
                    │  AgentSession            │
                    │  ├ IAgentSessionRead     │◄── UI 层注入这个
                    │  ├ IAgentSessionControl  │◄── 业务层注入这个
                    │  └ IAgentSessionAdmin    │◄── 设置/调试注入这个
                    └────────────┬─────────────┘
                                 │ InitializeAsync(host, ct)
                    ┌────────────▼─────────────┐
   mod 扩展实现 ────►│  IExtensionHost          │  只在初始化期间可见
                    └──────────────────────────┘

   mod 实现、框架调用：
   ITool  IResourceSource  IToolGuard  ICompactionStrategy  IExtension
```

---

# 附录 B · 能力面划分（9 面 → 4 模块 → 3 接口）

## B.1 为什么要有这一层

38 项读如果直接按“成员”讨论，会陷入“这一项要不要”的碎片判断。**先按“它回答什么问题”分成面，再按“数据形状”归成模块，最后按“谁能拿”定成接口**——三层不同，不能混。

| 层 | 单位 | 回答 | 例子 |
|---|---|---|---|
| **面** | 9 个 | 消费者问的是什么问题 | “我正在干什么” |
| **模块** | 4 个 | 数据以什么形状存在 | 不可变快照 |
| **接口** | 3 个 | 谁能拿到 | `IAgentSessionRead` |

**一个面一个接口 → 接口爆炸；一个接口装所有面 → 误用无法阻挡。**

## B.2 38 项按“回答什么问题”分成 7 个面

| 面 | 回答的问题 | 成员 | 数量 |
|---|---|---|---|
| **A 身份** | 我是谁、我存在哪 | `sessionId` `sessionFile` `sessionName` | 3 |
| **B 运行态** | 我正在干什么、还有什么在排队 | 8 谓词 + `retryAttempt` + `getSteeringMessages` `getFollowUpMessages` | 10 |
| **C 模型与配置** | 我怎么配的、实际在用什么、有哪些可选 | `model` `thinkingLevel` `routedModel` `cacheWarmingStatus` `autoCompactionEnabled` `autoRetryEnabled` `steeringMode` `followUpMode` `scopedModels` `getAvailableThinkingLevels` | 10 |
| **D 对话内容** | 我们聊了什么 | `messages` `state` `getLastAssistantText` `getUserMessagesForForking` | 4 |
| **E 上下文与成本** | 上下文多满、花了多少钱 | `systemPrompt` `getContextUsage` `getSessionStats` | 3 |
| **F 工具面** | 现在有哪些工具、长什么样 | `getActiveToolNames` `getCallableToolNames` `getAllTools` `getToolDefinition` | 4 |
| **G 资源与扩展** | 我能用什么模型、技能、扩展 | `modelRuntime` `resourceLoader` `extensionRunner` `promptTemplates` | 4 |

**3 + 10 + 10 + 4 + 3 + 4 + 4 = 38。**

## B.3 我们需要 9 个面：7 + 2

pi 的 7 个全要，另加两个它没有的——因为我们的场景多了“崩溃与重启”：

| 面 | pi | 我们 | 变化 |
|---|---|---|---|
| **A 身份** | 3 | **6** | 增 `SessionKey` / `WorldId`（存档隔离） |
| **B 运行态** | 10 | 进 `AgentStatus`（6 字段）+ `PendingMessageCount` | 合并成快照 |
| **C 模型与配置** | 10 | `AgentStatus` 3 字段 + `IModelCatalog` + `ICredentialStore` + `QueuePolicy` | 拆“快照 + 窄接口” |
| **D 对话内容** | 4 | `Messages`(COW) + `GetHistoryAsync` + `GetCurrentPartialAsync` + `GetForkPointsAsync` | 形态全换 |
| **E 上下文与成本** | 3 | `GetContextUsageAsync` + `GetSessionStatsAsync` + `BuildContextPreviewAsync` | 保留 |
| **F 工具面** | 4 | `GetToolCatalogAsync`（4 合 1） | 合并 |
| **G 资源与扩展** | 4 | `GetResourceCatalogAsync` + `IModelCatalog` + `HasExtensionHandlers` | 保留 |
| **H 检查点与恢复**（新） | 0 | `GetPendingOperationsAsync` + `GetCheckpointInfoAsync` | **新增** |
| **I 健康与监督**（新） | 0 | `LastHeartbeatTicks` / `ConsecutiveFailures`（在 `AgentStatus` 里，语义独立） | **新增** |

**为什么 H / I 必须单列**：

| 面 | 消费者 | 与 B 的区别 |
|---|---|---|
| B 运行态 | UI（每帧） | 回答“AI 在想什么” |
| H 检查点 | 启动流程（一次） | 回答“上次停在哪、有没有没对完的账” |
| I 健康 | 监督者（每秒） | 回答“它还活着吗” |

**混在一起的后果**：做健康检查时会顺手读 UI 字段，做 UI 时会顺手碰 checkpoint。三个消费者问的是三个问题，不该共用一条通道。

## B.4 9 个面收敛成 4 个模块

| 模块 | 承载的面 | 数据形状 | 更新频率 |
|---|---|---|---|
| **Status** | B 运行态 + C 的一部分 + I 健康 | 不可变 record，换引用 | 每个事件 |
| **Content** | A 身份 + D 对话内容 + E 上下文 | COW 列表 + 只读值 + 查询 | 定稿时 / 按需 |
| **Catalog** | C 模型 + F 工具 + G 资源 | 3 个窄接口 + 查询 | 装配后基本不变 |
| **Recovery** | H 检查点 | 2 个查询 | 启动 / 异常时 |

## B.5 逐面讨论的顺序

按“消费者场景的完整度”排，先让 UI 能跑起来：

| 序 | 面 | 为什么排这 | 状态 |
|---|---|---|---|
| 1 | **A 身份** | 最简单（3 → 6 项），把“面→模块→接口”跑通一遍 | ✅ 定稿（§B.6.1） |
| 2 | **D 对话内容** | UI 全靠它；`messages` / `state` / 分支三件事一起定 | ✅ 定稿（§B.6.2） |
| 3 | **E 上下文与成本** | 依赖 D（遍历 entries），但独立成查询 | ✅ 定稿（§B.6.3） |
| 4 | **B 运行态** | 状态栏 + 监督者，10 项合并成 7 字段 | ✅ 定稿（§B.6.4） |
| 5 | **C 模型与配置** | 设置面板，涉及 4 个窄接口 | ✅ 定稿（§B.6.5） |
| 6 | **F 工具面** | 4 合 1，顺带定 `ToolInfo` 形状 | ✅ 定稿（§B.6.6） |
| 7 | **G 资源与扩展** | 收尾三个大对象 | ✅ 定稿（§B.6.7） |
| 8 | **H 检查点** | ~~筛 `LabelEntry.Kind == Anchor`~~ **v5.21 整面外置**为示例扩展 | 已撤回 |
| 9 | **I 健康** | 全新面，要定心跳阈值 | 待讨论 |

**前 5 个面做完，一个 mod 的 UI 就能写出来。** 后 4 个是长任务与运维才需要。

## B.6 逐面定稿

### B.6.1 A 面 · 身份（pi 3 项 → 我们 6 项）

**pi 的 3 项，两个藏着设计的地方**：

| 项 | 实现 | 值得抄的设计 |
|---|---|---|
| `sessionId` | `SessionManager` 构造时生成，终生不变 | — |
| `sessionFile` | `string \| undefined` | **懒创建**：只有产生 user/assistant 消息才建文件；只改设置、只加载人设不落盘，**不留空文件** |
| `sessionName` | 反向遍历 `session_info` entry 取最新 | **改名 = 追加一条 entry**，不是改字段；**每帧读要绕开复制**（pi 直接读 `fileEntries`，因为 footer 每帧调） |

**我们为什么需要三层标识**：

```
WorldId（存档）          ← pi 没有：一个进程一个工作目录
  └ SessionKey（业务）    ← pi 没有：一个 mod 有 6 个场景
      └ SessionId（实例）  ← pi 有
```

| 只有 | 会出什么事 |
|---|---|
| 只有 `SessionId` | mod 没法"取回上次的会话"——随机 ID 不能当键 |
| 只有 `SessionKey` | **A 档的"和张三的对话"会串到 B 档** |
| 只有 `WorldId` | 6 个业务场景挤在一个会话里 |

**取舍：留 2 / 改 1 / 增 3**

| pi | 处置 | 说明 |
|---|---|---|
| `sessionId` | 留 | 语义不变 |
| `sessionName` | 留，**改存储形态** | 改成 **继承 `SessionEntry`，但 `Path`（leaf→root）与投影都按 `EntryKind.SessionInfo` 跳过它**（**D-268⑦** / **D-282**）。pi 的 `session_info` 带 `parentId`，会让"改名"变成一个树节点、污染 `navigateTree`——"不参与树"这条要留，做法是**在 `Path` 与投影里按 kind 跳过**；**不继承**会让它跌出"11 种 entry"（11 是契约数），而**把 `ParentId` 置 null** 会让它是末条时 `leafId` 落在它身上、`Path` 只剩自己，**改名后重开游戏历史全丢**。所以 `ParentId` **写当前 leaf**。**（v5.39 修正：v5.38 写的"恒 null"是转述过强——D-268⑦ 只说"可空"；见 `24-b` §4.1 末。）** |
| `sessionFile` | 改 | 路径结构变（按存档隔离 + 按 key 命名）；**保留懒创建** |
| — | 增 `SessionKey` | 业务键，`GetOrCreateSessionAsync` 的入参 |
| — | 增 `WorldId` | 存档隔离；**契约要求：同一存档每次启动返回同一值** |
| — | 增 `CreatedAt` | 会话列表排序（"最近聊过的"） |

**路径结构**：

```
pi:    ~/.pi/agent/sessions/<cwd-hash>/<timestamp>_<id>.jsonl
我们:  persistentDataPath/PiUnityAgent/World_<worldId>/<sanitized-key>.jsonl
例:    …/World_12345/chat_npc_123.jsonl
```

**文件名用 key 不用 id**：玩家打开目录能看懂"这是和张三的对话"。代价是 key 里非法字符要 sanitize，且 **key 一旦定下不许改**（改 key = 换文件）。

**接口**：

```csharp
public interface ISessionIdentity
{
    string  SessionId   { get; }   // 实例 ID，跨恢复不变；日志与导出的关联键
    string  SessionKey  { get; }   // 业务键，不可变
    string  WorldId     { get; }   // 存档标识，同一存档启动值相同
    string? SessionFile { get; }   // 懒创建：只有产生过消息才非空
    string? SessionName { get; }   // 运行时改的名；来自最后一条 session_info entry
    string? DisplayName { get; }   // mod 在 options 里给的默认名
    DateTimeOffset CreatedAt { get; }
}
```

**两个已定的约定**：

| 约定 | 理由 |
|---|---|
| `SessionFile` 可空 | 懒创建：只加载人设、只改设置不落盘，不留空文件 |
| **三级兜底**：`SessionName ?? DisplayName ?? Key 末段` | **v5.19 恢复**：`SessionName` 来自 `session_info` entry（照搬 pi）；`DisplayName` 是 options 的默认值；末段是兜底。v5.18 曾砍中间一级，理由“玩家不命名”推得太远——mod 会在剧情推进时改名（`ANTI-PATTERNS` A-8） |

> **`SessionName` 与 `DisplayName` 的区别**：前者是**运行时状态**（entry 里，可变），后者是**装配配置**（options 里，不变）。UI 显示优先用前者。

**A 面净结果**：3 → **7**（v5.19：`SessionName` + `DisplayName` 并存，前者运行时、后者装配时）。

**v5.18 → v5.19 记录**：v5.18 曾砍 `SessionName`（连同 `session_info` entry 与 `names.json`），v5.19 撤回——`session_info` 照搬 pi，`names.json` 仍不需要（名字的真相在 entry 里）。

### B.6.2 D 面 · 对话内容（pi 4 项 → 我们 5 项）

**pi 的 4 项**：

| 项 | 实现 | 值得注意的地方 |
|---|---|---|
| `messages` | `agent.state.messages` 活引用 | 含四类：user / assistant / toolResult / **custom**（压缩摘要、分支摘要） |
| `state` | 9 字段一次拿全 | **`streamingMessage` 是 partial 的唯一入口** |
| `getLastAssistantText()` | 内存反向找 | **跳过 `aborted` 且 content 为空的**，否则"复制上一条"会复制到空串 |
| `getUserMessagesForForking()` | 遍历**全部 entries** | ⚠️ pi 的疏漏：fork 只能从**祖先**分，取到别的分支的消息没有意义 |

**UI 的四个数据来源（`Messages` 只占一个）**：

| 场景 | 来源 | 为什么不用 `Messages` |
|---|---|---|
| 加载历史 | `GetRecentEntries` / `GetHistoryAsync`（`SessionEntry`） | 要分页；给**原料**，UI 自己投影（v5.26） |
| 流式输出 | `Subscribe` 的 delta | 高频、要保序 |
| 工具卡片 | `Subscribe` 的 `tool_execution_*` | 事件带状态机 |
| 状态栏 | `AgentStatus` | 每帧读 |

**结论：UI 渲染不该依赖 `Messages`**——它的定位从"UI 主通道"降为"**高级/调试通道**"（高级 mod 自己做 UI、调试看模型真实看到什么）。成本低（COW 只复制引用数组），按 D-076 留着。

**`state` 拆完，D 面只拿走两个**：

| 字段 | 归处 | 面 |
|---|---|---|
| `messages` | `Messages` | D |
| **`streamingMessage`** | **`GetCurrentPartialAsync`**（新补） | D |
| `systemPrompt` | `BuildContextPreviewAsync` | E |
| `model` / `thinkingLevel` | `AgentStatus` | C |
| `tools` | `GetToolCatalogAsync` | F |
| `isStreaming` / `pendingToolCalls` / `errorMessage` | `AgentStatus` | B |

**取舍：留 3 / 改 1 / 增 2**

| pi | 处置 | 形态 | 理由 |
|---|---|---|---|
| `messages` | 留，改 COW | `Messages` | 降为高级/调试通道 |
| `state` | 拆 | 9 字段各有归处 | 对象不给，字段全给 |
| `getLastAssistantText` | **砍** | `Messages` | v5.16：COW 列表反查即可，省一个方法 |
| `getUserMessagesForForking` | **改** | `GetForkPointsAsync` | 只取当前分支；结构补 `Timestamp` / `TurnIndex` / **`DiscardedCount`** |
| — | 增 | `GetCurrentPartialAsync` | `state.streamingMessage` 的唯一替代 |
| — | 增 | `GetHistoryAsync` | 分页 + 搜索 + 跳转 |

**`DiscardedCount` 为什么必须有**：分支/回退时 UI 要提示"从这里分叉将丢弃 12 条消息"。pi 没有这个数，但确认弹窗需要它；mod 自己算不出来（拿不到"当前分支之后有多少条"）。

**接口**：

```csharp
public interface IConversationRead
{
    IReadOnlyList<AgentMessage> Messages { get; }                        // 模型视图（COW），高级/调试用
    Task<AgentMessage?> GetCurrentPartialAsync(CancellationToken ct);    // 正在流式的那条
    Task<IReadOnlyList<ForkPoint>> GetForkPointsAsync(CancellationToken ct);
    Task<HistoryPage>   GetHistoryAsync(HistoryQuery q, CancellationToken ct);
    IReadOnlyList<SessionEntry> GetRecentEntries(int max = 50, IReadOnlyCollection<EntryKind>? kinds = null);
}

public sealed record ForkPoint(
    string EntryId, string Text, DateTimeOffset Timestamp, int TurnIndex,
    int DiscardedCount);                    // 从这一点分叉会丢掉多少条

**`GetRecentEntries` / `HistoryQuery.Kinds` 的语义（v5.32 收口，`20` §4.6.7）**：`kinds = null` = **除 `Custom` 以外的全部**；**`custom` entry 默认不返回**，显式传 `kinds` 含 `EntryKind.Custom` 才返回。

| 为什么默认不返回 | 为什么不是"完全不可读" |
|---|---|
| `custom` 是扩展的抽屉（`20` §八：模型 ❌ / 原料 ❌ / 只有它的扩展能读），默认暴露给所有人既吵又越界 | **R17 的 `model_context_snapshot` 需要一条读路径**——玩家报"NPC 说了句怪话"时，开发者要能查到当时模型看到了什么（`36` §4.5） |

**`Subscribe` 的 `kinds = null` 是全部**（事件不是抽屉，没有隐私问题）。

public sealed record HistoryQuery(
    string? Cursor = null,                  // entryId（append-only 的天然键）
    int Limit = 50,                         // ← 每页多少条，由调用方定
    HistoryDirection Direction = Backward,
    string? SearchText = null,
    IReadOnlyCollection<MessageRole>? Roles = null, // 只对 message 生效（v5.37：原写 ChatRole，与 MessageRole 同形不同名，已合一）
    IReadOnlyCollection<EntryKind>? Kinds = null); // ← 只取哪几类 entry（v5.33 改注：null = **除 Custom 以外的全部**；见上面 v5.32 收口）

public sealed record HistoryPage(
    IReadOnlyList<SessionEntry> Items,      // **原料**，不是投好的 UI 项（v5.26）
    string? NextCursor,
    bool HasMore);

/// <summary>entry 的 11 种（与 20 §4 一一对应）。用于过滤"我只要哪几类"。</summary>
public enum EntryKind
{
    Message, CustomMessage, BranchSummary, Compaction,
    ThinkingLevelChange, ModelChange, Usage, Label, SessionInfo, Custom, ContextEdit
}
```

**三个已定决策**：

| # | 决策 | 理由 |
|---|---|---|
| 1 | `Messages` 给 `AgentMessage`（模型视图）；UI 走 `GetRecentEntries` / `GetHistoryAsync` 拿**原料 entry** | v5.26：`ChatItem` 已外置到 `samples/UiProjector`——**框架不定义 UI 数据结构** |
| 2 | `HistoryQuery.Cursor` 用 **entryId** | append-only 的天然键；插入新消息不会错位 |
| 3 | `DiscardedCount` **本期做** | 确认弹窗必需，计算成本低（分支上数一下） |

**D 面净结果**：4 → **5**，无砍，1 改形态、2 新增——由"跨线程 + 分页 + 中途打开界面"三个真实场景逼出来。

### B.6.3 E 面 · 上下文与成本（pi 3 项 → 我们 4 项）

**pi 的 3 项，三个值得注意的地方**：

| 项 | 实现 | 值得注意 |
|---|---|---|
| `systemPrompt` | `buildSystemPrompt(...)` **每次读都重建** | 返回"下次请求会发什么"（含未发送的变更）；代价是每次拼 skills / tools / AGENTS.md |
| `getContextUsage()` | `{ tokens: number\|null, contextWindow, percent }` | **压缩后 `tokens` 为 `null`**——因为压缩前 usage 反映的是压缩前大小；"不知道就说不知道" |
| `getSessionStats()` | 遍历**全部 entries** 聚合 | ⚠️ 有分支时会把**被放弃的分支**也算进消息数 |

**估算方式**（`estimateContextTokens`）：最后一次 assistant 的实测 `usage` + 之后每条消息的 `estimateTokens()`。**混合估算**——能实测就实测，测不到才估。

**三个消费者，三种频率**：

| 消费者 | 要什么 | 频率 | 数据量 |
|---|---|---|---|
| 状态栏 | 上下文用了百分之几 | **每帧** | 1 个 int |
| 成本面板 | 输入/输出/缓存/总额/成本 | 打开面板时 | 十几个字段 |
| 调试 / 工坊 | 完整 system prompt + 分段 token | 偶发 | 几 KB |

**核心设计：高频的数进 Status，低频的明细做查询。**

| 数据 | 去哪 | 更新时机 |
|---|---|---|
| 上下文 tokens / 窗口 / 百分比 | `AgentStatus` 3 字段 | 每次 LLM 响应（`usage.inputTokens`）；压缩完成 → `null`；切模型 → 换窗口 |
| 分段明细 | `GetContextUsageAsync()` | 按需 |
| 消息数 / 工具调用 / token 四类 / 成本 | `GetSessionStatsAsync()` | 打开面板 |
| system prompt + 工具表 + 分段 token | `BuildContextPreviewAsync()` | 调试 |

**取舍：留 1 / 改 2**

| pi | 处置 | 形态 | 理由 |
|---|---|---|---|
| `systemPrompt` | 改 | 并入 `BuildContextPreviewAsync()` | 每次读都重建 → 双线程下是"每帧重建上下文"；改成显式、带取消、按需 |
| `getContextUsage` | 改 | `AgentStatus` 3 字段 + 明细查询 | 高频数进快照，分段按需 |
| `getSessionStats` | 留，改 async + **只算当前分支** | `GetSessionStatsAsync()` | 遍历几千条不能在主线程；pi 遍历全部 entries 会统计到被放弃的分支 |

> **⚠️ v5.33（本节不再给 `AgentStatus` 的 record 定义）**：本节原本有一个**片段**（只写 E 面 3 个字段）。A6 对账发现 `AgentStatus` 在本文有**四处**定义且互相冲突（§四 / B.6.3 / B.6.4 / B.6.5），**已统一到 §四**（D-236）。本节原来的片段**论证更硬的两项已被 §四 吸收**：`ContextTokens` 用 `int?`（本节"已定决策 1"）、字段名 `ContextWindow`（与下面的 `ContextUsage` 统一）；`ContextPercent` 也已补进 §四。
> **实现期只看 §四 那一份。** 本节保留的是**推导过程**（pi 的 3 项 → 我们的 4 项），不是形状来源。

**E 面在 `AgentStatus` 里的三个字段**（形状见 §四）：`int? ContextTokens`（null = 未知）/ `int ContextWindow` / `int? ContextPercent`（0–100）。

```csharp
public interface IContextRead
{
    Task<ContextUsage>  GetContextUsageAsync(CancellationToken ct);   // 带分段明细
    Task<SessionStats>  GetSessionStatsAsync(CancellationToken ct);   // 只算当前分支
    Task<ContextPreview> BuildContextPreviewAsync(CancellationToken ct);
}

public sealed record ContextUsage(
    int? Tokens, int ContextWindow, int? Percent,
    IReadOnlyList<SectionUsage> Sections);

public sealed record SectionUsage(string Name, int Tokens, bool IsEstimated);

public sealed record SessionStats(
    string SessionId,
    int UserMessages, int AssistantMessages,
    int ToolCalls, int ToolResults, int TotalMessages,
    TokenUsage Tokens, decimal Cost, DateTimeOffset? LastActiveAt);

public sealed record TokenUsage(int Input, int Output, int CacheRead, int CacheWrite, int Total);
```

**比 pi 多两样**：

| 新增 | 理由 |
|---|---|
| `ContextUsage.Sections` | 状态栏显示百分比，但"为什么这么满"要看分段——压缩决策的依据 |
| `SectionUsage.IsEstimated` | 区分实测与估算，UI 可显示 `~` |

**三个已定决策**：

| # | 决策 | 理由 |
|---|---|---|
| 1 | `ContextTokens` 用 **`int?`** | 语义清晰；C# 不是 C，不用魔法值 `-1` |
| 2 | **`usage` entry 必须存 `Cost`** | 否则 `SessionStats` 算不出钱。要同步到 `20` 的 entry 表 |
| 3 | 分段明细**本期做，但只三分类**（system / tools / messages） | pi 的八分类（`tokensByKind`）过度设计 |

> **P5.6 记实（2026-12-15，D-306 / spec §7.12）**：
> - **`ContextPreview` 4 字段**（`TODO` #39 关）：`public sealed record ContextPreview(string SystemPrompt, IReadOnlyList<Message> Messages, IReadOnlyList<ToolInfo> Tools, IReadOnlyList<SectionUsage> Sections);`。`SystemPrompt` = 生效的 system 文本（有 compaction 快照取快照、否则现拼四段）；`Messages` = 投影消息**不含 system**（`[SystemMessage(SystemPrompt), ..Messages]` 才是请求 messages，工具声明 `SystemMessage{ToolsAdded}` 除外）；`Tools` = active 工具目录项；`Sections` = 三分类分段（system / tools / messages）。
> - **`GetContextUsageAsync.Tokens` 与 `Status.ContextTokens` 口径差**：前者是「**现在投影**」的混合估算（最后一次 assistant 实测 usage + 之后每条消息估算，`int?`，空上下文 → null）；后者是「**上一轮实际 usage**」（`TurnEnd` 用 `assistant.Usage` 的 `CalculateContextTokens` 写，压缩 / 导航完成 → null）。两者**可能不一致**：高频的数进 Status，明细按需查 `GetContextUsageAsync`；`Status.ContextWindow` / `ContextPercent` 随模型与响应更新（`SetModel` 重算 Percent）。
> - **`GetResourceCatalogAsync` 的扫描记实**：按 `IResourceSource.Roots` 逐根扫描（`ResourceScanner` 直接 `System.IO` 读物理目录）；只认 `skills` / `lore` / `personas` 三前缀；`skills` 读 `SKILL.md` frontmatter（pi 格式），`lore` 的 `*.md` 正文进 system 的 `[lore]` 段，`personas` 只登记目录项；`Prompts` / `Commands` / `Extensions` 三栏 P5.6 留空，**P5.7 已由注册表贡献填入**（见 B.6.7）；缓存单一引用，`ReloadAsync(Resources)` 换引用（P5.7 已落）；`Settings` / `Templates` 两档 no-op + 各一条诊断。
>
> **P5.8 记实（2026-12-16）——`GetSessionStatsAsync` 的口径（`SessionStatsReader.Read`）**：
> - **只算当前分支**（`facts.Index.Path`，root → leaf；被放弃的分支不计）。遍历 `MessageEntry`：`UserMessage` → `UserMessages++`；`AssistantMessage` → `AssistantMessages++`、`ToolCalls += Content 里 ToolCall 的个数`、累加其 `Usage` 的 Input / Output / CacheRead / CacheWrite / `Cost.Total`；`ToolResultMessage` → `ToolResults++`。遍历 `UsageEntry`（如 `cache_warm`，**`UsageEntry` 唯一的新写者**）→ 累加四类 token 与 `Cost.Total`。
> - `TotalMessages = UserMessages + AssistantMessages + ToolResults`（**system / `custom_message` 不计入**：它们是框架 / 注入，不是对话发言）；`TokenUsage.Total = Input + Output + CacheRead + CacheWrite`；`Cost = Σ (decimal)usage.Cost.Total`；`SessionId = facts.SessionId`；`LastActiveAt` = 分支最大 `TimestampUtcTicks`（Unix 毫秒）→ `DateTimeOffset.FromUnixTimeMilliseconds`，空分支 → `null`。只读、不持门（读快照 `Index.Path` 返回的新列表）；`ct` 取消 → OCE、disposed → ODE。

**E 面净结果**：3 → **4**（Status 3 字段 + 3 查询，去重后），无砍；两个"改"一个为性能（每帧重建）、一个为正确性（统计被放弃分支）。

### B.6.4 B 面 · 运行态（pi 10 项 → 我们 7 字段 + 2 派生 + 1 查询）

**pi 的 10 项**：

| 项 | 实现 | 性质 |
|---|---|---|
| `isStreaming` | `_isAgentRunActive` | 一个 bool |
| `isIdle` | `!runActive && !isCompacting` | 复合 |
| `isCompacting` | **三个 AbortController 任一存在** | 算出来的 |
| `isRetrying` | `_retryAbortController !== undefined` | 算出来的 |
| `isBashRunning` | `_bashAbortControllers.size > 0` | 算出来的 |
| `hasPendingBashMessages` | `_pendingBashMessages.length > 0` | 算出来的 |
| `pendingMessageCount` | steering + followUp | 算出来的 |
| `retryAttempt` | `_retryAttempt` | 数字 |
| `getSteeringMessages()` | 排队文本 | 数组 |
| `getFollowUpMessages()` | 排队文本 | 数组 |

**三个发现**：

**① 核心设计：不存 bool，存"能推出 bool 的东西"**

```ts
get isCompacting(): boolean {
    return this._autoCompactionAbortController !== undefined
        || this._compactionAbortController !== undefined
        || this._branchSummaryAbortController !== undefined;
}
```

存 `_isCompacting = true` 的话，必须在**每一条 return 路径**上记得置回 false——异常、取消、超时，漏一条 UI 就永远显示"压缩中"。用 controller 是否存在判断，**资源一释放状态自动归零**。直接抄。

**② `isIdle` 的实现和注释不一致**（pi 的缺陷）

注释说查 5 项（run / compaction / branch summary / retry / queued continuation），实现只查 2 项：

```ts
return !this._isAgentRunActive && !this.isCompacting;
```

后果：重试等待中、队列非空时 `isIdle` 返回 **true** → UI 显示"空闲"，玩家再点发送撞上"其实还没完"。**我们不能照抄**。

**③ `isStreaming` 与 `isCompacting` 可同时为真** → **不能压成一个 Phase 枚举**（手动压缩在后台跑，同时 loop 还在流式）。

**我们的设计**：

```csharp
public enum AgentPhase
{
    Idle, Thinking, Streaming, ToolRunning,
    WaitingMainThread,   // 工具已编组到主线程等结果
}
```

> **⚠️ v5.33（本节不再给 `AgentStatus` 的 record 定义）**：本节原本有一个**片段**（只写 B 面 7 字段 + 2 派生）。A6 对账发现 `AgentStatus` 在本文有**四处**定义且互相冲突（§四 / B.6.3 / B.6.4 / B.6.5），**已统一到 §四**（D-236）。
> **本节片段与 §四 的三处冲突，已按"谁的论证更硬"裁决**：
> ① **`HasPendingCommandOutput` 补进 §四**（本节明确"替 `hasPendingBashMessages`"，§四 漏抄 → 补）；
> ② **`ActiveToolCalls` → `ActiveToolNames`**（本节这个名来自 pi 的 `state.pendingToolCalls`，是推导残留；§四 + B.6.6 的"已定决策"都写 `ActiveToolNames`）；
> ③ **`IsIdle` 的派生条件以 §四 为准**（多一项 `!HasUnresolvedQuarantine`——`23` §七 要求"有未裁决隔离时不算空闲"；本节是 v5.6 之前的版本）。
> **实现期只看 §四 那一份。** 本节保留的是**推导过程**（pi 的 10 项 → 我们的 7 字段），不是形状来源。

**7 字段 + 2 派生属性，覆盖 pi 的 10 项 + `state.pendingToolCalls`。** `IsIdle` 修正为查 5 项。

**取舍：留 6 / 改 2 / 降级 2**

| pi | 处置 | 形态 | 理由 |
|---|---|---|---|
| `isStreaming` | 留 | `Phase` 派生 | — |
| `isIdle` | **改** | 派生属性，查 5 项 | pi 注释与实现不一致 |
| `isCompacting` | 留 | 独立 bool | 可与 Phase 并存 |
| `isRetrying` | 留 | 独立 bool | 同上 |
| `retryAttempt` | 留 | int | — |
| `isBashRunning` | 改 | `IsCommandRunning` | 无 shell，但"命令在跑"能力保留 |
| `hasPendingBashMessages` | 改 | `HasPendingCommandOutput` | 同上 |
| `pendingMessageCount` | 留 | int | — |
| `getSteeringMessages` | **降级** | → `GetPendingMessagesAsync(kind)` | 数量高频进快照；**内容**低频、可能长，按需查 |
| `getFollowUpMessages` | 降级 | 同上（合并，带 `QueueKind`） | — |

```csharp
public interface IRuntimeStateRead
{
    AgentStatus Status { get; }
    Task<IReadOnlyList<PendingMessage>> GetPendingMessagesAsync(QueueKind kind, CancellationToken ct);
}

public sealed record PendingMessage(string Text, QueueKind Kind, DateTimeOffset EnqueuedAt);
```

**三个已定决策**：

| # | 决策 | 理由 |
|---|---|---|
| 1 | `WaitingMainThread` **单列** | "卡住"与"在等"是两种观感：前者想重启，后者愿意等 |
| 2 | `ActiveToolCalls` 放**工具名**（`IReadOnlyList<string>`） | 状态栏够用；要参数走 `tool_execution_start` 事件 |
| 3 | `PendingMessage` **带 `Kind`** | 插本轮 vs 等任务结束，语义与 UI 文案都不同 |

> **P5.9 生产者记实（2026-12-16）**：`AgentPhase.WaitingMainThread` 已有生产者——域 B 工具实现空标记接口 `IMainThreadTool` 且注入的 `IMainThread` 不在当前线程、工具经 `ToolRegistry`（`ExecuteFromCoreAsync` / `ExecuteRecoveredAsync` / `ReconcileRecoveredAsync`）编组到主线程时，**顶层运行期跨线程等待**期间 `State.SetPhase(WaitingMainThread)`，`finally` 还原 `ToolRunning`（成对 `PhaseChanged`）。已在主线程 / `RunToolAsync` / 嵌套 / `_mainThread == null` 不翻（不发明 `WaitingMainThread`）；`WaitingMainThread` 在 `Supervisor.Evaluate` 仍映射 `MainThreadBlocked`。

**B 面净结果**：10 → 7 字段 + 2 派生 + 1 查询，**无能力损失**（两个"取内容"从每帧可取降为按需查）。

### B.6.5 C 面 · 模型与配置（pi 10 项 → 我们 8 字段 + 1 查询）

**关键发现：`routedModel` 是"虚拟模型"的配套，不是通用能力**

```ts
get routedModel() {
    if (!this.model || !isVirtualModel(this.model)) return undefined;   // ← 第一行就返回
    const latest = findLatestResponse(this.agent.state.messages);
    ...
}
```

普通模型永远返回 `undefined`；只有配置成 `auto` 之类的虚拟模型，才从最后一条响应反查物理模型。**我们不做自动路由（D-044），所以它是死代码。**

**取舍：留 7 / 改 1 / 砍 2**

| pi | 处置 | 形态 | 理由 |
|---|---|---|---|
| `model` | 留，**改轻量** | `Status.ModelName` + `ProviderName` | 每帧读不能带完整 `Model` 对象；详情走 `IModelCatalog.Resolve` |
| `thinkingLevel` | 留 | `Status.ThinkingLevel` | — |
| `routedModel` | **砍** | — | 虚拟模型专用；留 `LastUsedModel` 替代"事实值"（见下） |
| `autoCompactionEnabled` | 留 | `Status` + `Set…` | — |
| `autoRetryEnabled` | 留 | `Status` + `Set…` | — |
| `steeringMode` | 留 | **合成 `QueuePolicy.Steering`** | — |
| `followUpMode` | 留 | **合成 `QueuePolicy.FollowUp`** | — |
| `scopedModels` | 留 | `Status.ModelScope`（限制 `SetModel` 合法输入） | 说书人"便宜模型写草稿、贵模型润色"——由 mod 自己算 index 轮换 |
| `getAvailableThinkingLevels` | 留 | **`GetAvailableThinkingLevels()`**（Read 面，无参） | 依赖静态元数据，同步查。**`TODO` #8 已判不带参数**——当前会话的模型已知；A7 把"任意模型支持哪些档位"收进 `ModelInfo.ThinkingLevels` 字段（D-242 / D-243） |

**`QueuePolicy` 必须保两个字段（D-075）**：

```csharp
public enum QueueMode { All, OneAtATime }

public sealed record QueuePolicy(
    QueueMode Steering = QueueMode.OneAtATime,    // pi 默认：一条一条
    QueueMode FollowUp = QueueMode.OneAtATime);

// All        → 排队的三句一次全给
// OneAtATime → 一次一句，模型看到反应后再给下一句
```

**接口**：

> **⚠️ v5.33（本节不再给 `AgentStatus` 的 record 定义）**：本节原本有一个**片段**（只写 C 面 8 字段）。A6 对账发现 `AgentStatus` 在本文有**四处**定义且互相冲突（§四 / B.6.3 / B.6.4 / B.6.5），**已统一到 §四**（D-236）。**本节片段与 §四 无冲突**（8 个字段逐一对得上），纯冗余——**实现期只看 §四 那一份**。本节保留的是**推导过程**（pi 的 10 项 → 我们的 8 字段 + 1 查询）。

**C 面在 `AgentStatus` 里的 8 个字段**（形状见 §四）：`ModelName` / `ProviderName` / `ThinkingLevel` / `QueuePolicy` / `AutoCompactionEnabled` / `AutoRetryEnabled` / `ModelScope` / `LastUsedModel`。

> **⚠️ v5.34（本节不再给 `IModelCatalog` 的定义）**：本节原本有一个 **4 成员**版本（多 `GetThinkingLevels(ModelRef)`），与 A.9 的 3 成员版冲突。**已统一到 [`37-四个窄接口`](37-四个窄接口.md) §三**（D-242）。
>
> **本轮自我推翻**：上一轮（讲 A7 前因后果时）我判"B.6.5 的 4 成员版是对的"——**错了**。三条理由：① **`TODO` #8 已判** `GetThinkingLevels(ModelRef)` 不成立，定为 `GetAvailableThinkingLevels()`（Read 面，**不需要参数**）；② **D-143**"能力用字段，不用方法——静态事实，读一次就够"——档位列表与 `SupportsThinking` 是同一种东西，该进 `ModelInfo.ThinkingLevels` 字段；③ **本节注释"档位不因模型而变"与 `Ai` 的实现矛盾** —— `ModelOperations.GetSupportedThinkingLevels(Model)` 明确读 `model.Reasoning` + `model.ThinkingLevelMap`，而 `ThinkingLevelMap` 是 per-model 的（`ModelCatalog.ParseChatModel` 从 JSON 的 `thinkingLevelMap` 解析）。
>
> **最终形状**：`IModelCatalog` **4 成员** = `Providers` / `GetModelsAsync(providerId)` / `GetAvailableAsync()` / `Resolve(ModelRef)`。**注意这 4 个不是 B.6.5 那 4 个** —— `GetAvailableAsync` 是 `ListAvailableModelsAsync` 的委托目标（`24` L190），`GetThinkingLevels` 已被 `ModelInfo.ThinkingLevels` 字段取代。

**三个已定决策**：

| # | 决策 | 理由 |
|---|---|---|
| 1 | `routedModel` 砍，但留 **`LastUsedModel`（`string?`，默认 null）** | 不只虚拟模型配套——"配置 A 实际跑 B"在调试时有用；成本一个引用 |
| 2 | `ModelScope` **默认空**，空 = 不限制 `SetModel` | 不配置就没有这个行为（最小惊讶）；`CycleModel` 已砍，`scope` 只作合法性校验 |
| 3 | 切模型导致档位不支持时，**自动降级到最近支持的档位**，且 `Status.ThinkingLevel` 反映实际值 | 平滑；UI 能显示"已降至 medium"，玩家知道发生了什么 |

**C 面净结果**：10 → **9 字段 + 1 同步查询**；唯一的"砍"是虚拟模型（`routedModel`）——它不是能力缺失，而是我们不做虚拟模型，事实值由 `LastUsedModel` 给。**缓存预热不砍**（v5.19 修正）。

### B.6.6 F 面 · 工具面（pi 4 项 → 1 字段 + 1 查询 + 1 执行）

**pi 的 4 项回答三个不同问题**：

```
all（注册表）            60 个 —— 江湖有灵的全部工具
  └ active（发给模型）    19 个 —— 这一轮按现场裁出来的
      └ callable（代码可调）  ? —— codemode 里能被脚本调用的
```

`active` 与 `callable` 是两个维度：工具可以"不发给模型"但"能被代码调用"（`exposure: hidden`）。

**`ToolInfo` 在 pi 里的字段**：`name` / `description` / `parameters` / `promptGuidelines` / `reachesTools` + `exposure` / `namespace` / `annotations` / `sourceInfo`。**`ToolDefinition` 里还有 `label`（UI 显示名）和 `promptSnippet`，没进 `ToolInfo`——这两个我们之前漏了。**

**取舍：留 2 / 合并 2 / 新增 1**

| pi | 处置 | 形态 | 理由 |
|---|---|---|---|
| `getActiveToolNames` | 留，**进快照** | `Status.ActiveToolNames` | 便宜（字符串列表），状态栏与工具面板每帧可能读 |
| `getCallableToolNames` | **砍** | — | 无 codemode；`hidden` 语义由 `Face` 表达 |
| `getAllTools` | 留，**合并** | `GetToolCatalogAsync()` | 4 合 1 |
| `getToolDefinition` | 合并进 catalog | — | 工具数不多（药老 10 / 江湖有灵 60），一次拉全表 |
| — | **增 `RunToolAsync`** | 直接执行工具，不过模型 | `hidden` 的**能力**替代（见下） |

**`RunToolAsync` 为什么必须有**：pi 的 `hidden` 工具"不发给模型，但能被程序调用"。我们没有 `exposure` 枚举，但"程序直接调用"这个能力没有替代。真实场景：UI 点"一键送礼"、过月先跑一个固定工具、调试手动触发。

**两条硬约束**：① **必须走 Guard**（不能绕过写保护）；② **不进对话历史**（只产生 `tool_execution_*` 事件，不产生 message）。

```csharp
public interface IToolCatalogRead
{
    Task<IReadOnlyList<ToolInfo>> GetToolCatalogAsync(CancellationToken ct);
    // ⚠️ `RunToolAsync` 曾在这里，v5.36 已移到 Control 面（D-266）——它执行工具、可能写世界，
    //    按面的判据（Read = 不改任何状态）它不能留在 Read。见 §A.4「工具集」。
}

public sealed record ToolInfo(
    string  Name,
    string  Label,                          // UI 显示名（pi 有，之前漏了）
    string  Description,                    // 给 LLM
    JsonNode ParameterSchema,
    ToolSource Source,                      // Builtin / Extension / Custom
    string? SourceName,
    bool    RunsOnMainThread,               // 域 B 标记（碰不碰 UnityEngine）
    ToolExecutionMode ExecutionMode,        // 默认 Sequential（与 pi 相反，见 17 §二之四）
    bool    IsActive,                       // 这一轮是否激活
    string? PromptSnippet,
    IReadOnlyList<string>? PromptGuidelines);
```

**砍掉的字段**：`exposure`（deferred 已放弃；hidden 用 Face）、`namespace`、`annotations`（MCP）、`reachesTools` / `outputSchema`（codemode）、`renderShell`（TUI）、`constrainedSampling`（provider 特性）。

**`ActiveToolNames` 的语义要写清**：它反映**最近一次组装时**的名单。现场变了但还没发下一条消息时，显示的是上一轮——这符合直觉（"当前这一轮"），不是 bug。

**三个已定决策**：

| # | 决策 | 理由 |
|---|---|---|
| 1 | `RunToolAsync` **本期做**，但必须走 Guard、不进对话历史 | 补 `hidden` 的能力缺口 |
| 2 | `ToolInfo` **带完整 `ParameterSchema`** | 60 个 × 约 2KB ≈ 120KB，一次拉全最简单；破百再拆 |
| 3 | `Label` **必填**（默认 = `Name`），`PromptSnippet` **可选** | UI 必须有好名字；提示词片段是增强 |

**F 面净结果**：4 → **1 状态字段 + 1 查询 + 1 执行**；唯一"砍"是 `callable`（无 codemode），但 `hidden` 的能力用 `RunToolAsync` 补上了。

> **P5.9 生产者记实（2026-12-16）**：`ToolInfo.RunsOnMainThread` 不再恒 `false`——`ToolRegistry.GetCatalogAsync` 如实填 `tool is IMainThreadTool`（P5.9 新增空标记接口 `Contracts/ITool.cs`，mod 写 `class X : ITool, IMainThreadTool`；`ITool` 8 成员与 `ToolInfo` 11 字段一字不动；mod 实现面 7 → 8）。工具实现 `IMainThreadTool` 时 `ExecuteAsync` / `ReconcileAsync` 经注入的 `IMainThread` 编组到主线程（预写仍在 loop 线程、派发之前；`WaitingMainThread` 生产者见 B.6.4 注）。

### B.6.7 G 面 · 资源与扩展（pi 4 项 / 88 方法 → 我们 16 个入口）

**这一面处理的是三个集装箱**：`modelRuntime`(44 方法 / 1,049 行) + `resourceLoader`(11 / 1,319) + `extensionRunner`(33 / 1,565)，加一个数据数组 `promptTemplates`。

**`resourceLoader` 的三个职责**（11 个方法的来源）：

```ts
// ① 读目录
getSkills()  → { skills, diagnostics }
getPrompts() → { prompts, diagnostics }
getThemes()  → { themes, diagnostics }
getAgentsFiles() → { agentsFiles: [{path, content}] }
getExtensions()  → LoadExtensionsResult
// ② 拼提示词
getSystemPrompt() / getSystemPromptSource() / getAppendSystemPrompt() / getAppendSystemPromptSources()
// ③ 改来源 / 重载
extendResources(paths) / reload(options)
```

**几个必须讲清的机制**：

| 机制 | pi 的做法 | 对我们的意义 |
|---|---|---|
| **技能两级披露** | `Skill{ name, description, filePath, disableModelInvocation }`；一级进提示词，二级按需加载全文 | 江湖有灵 60 个动作技能、说书人的手法文档，都靠这个 |
| **`extendResources`** | 不是"用户加目录"，是**扩展包声明自带资源路径**；只在启动 / reload 调 | 多包场景（核心 + 门派 + 商人）需要 |
| **`reload` 很贵** | 清扩展缓存 + 重新解析 package 依赖 + 重扫全部目录 | 只能在"换了资源文件"时调，不能每轮调 |
| **`diagnostics` 每个 get 都带** | 技能 frontmatter 缺字段、YAML 缩进错、编码不是 UTF-8 → 静默消失 | **编译期不报的错，只能在运行期报** |

**`extensionRunner` 的 33 个方法，只有 1 个是外部真要的**：

| 组 | 数量 | 对外 |
|---|---|---|
| 绑定（`bindCore` / `setUIContext` …） | 5 | ❌ 后三个 TUI 专用 |
| 注册表读取（工具 / 命令 / flags / shortcuts） | 10 | ⚠️ 工具与命令由 catalog 覆盖，flags/shortcuts 无场景 |
| 事件（`hasHandlers` / `emitError` / `shutdown` …） | 5 | ✅ **只有 `hasHandlers`** |
| 上下文工厂 | 3 | ❌ 框架内部 |
| 渲染器 | 4 | ❌ TUI |
| 其他 | 6 | ❌ 内部 |

**映射（88 → 16，逐个有去处）**：

| pi | 去处 | 说明 |
|---|---|---|
| `getSkills` / `getPrompts` / `getExtensions` | `ResourceCatalog` 三项 | 一级目录 + 模板 + 扩展摘要 |
| （pi 的 extension command 表） | `ResourceCatalog.Commands` | 新增一栏，不为它加成员；两档见 `18` §三之二·补 |
| `getThemes` | **砍** | TUI 配色 |
| `getAgentsFiles` | **换名** → `Personas` / `WorldBooks` | 同一位置的东西（开发者写的背景材料），换名字换来源 |
| `getSystemPrompt` / `Source` | → `BuildContextPreviewAsync` | 每次重建，不能给 getter |
| `getAppendSystemPrompt` | → `IContextSection`（装配时） | 用户加一段 → mod 加一段 |
| `extendResources` | **换** → `IResourceSource` 自聚合 | 来源归 mod，框架不管怎么组织 |
| `reload` | `ReloadAsync(scope)` | 更轻（无 package manager）；**不含 Extensions** |
| `extensionRunner` 33 | `HasExtensionHandlers` + `RegisterExtensionAsync` | 其余内部或 TUI |

**`extendResources` 的替代方案**（更简单）：

> **⚠️ 本定义已作废（D-269②，2026-12-13）**：`IResourceSource` 改按 [`29` §七](29-上下文装配与按需加载.md) 的 `Roots` 版（`IReadOnlyList<ResourceRoot> Roots`）。理由：本版把"资源分类"写进接口——**加一类资源就要改接口**；`29` 版是"框架不管来源怎么组织，只管读出来的是什么"。`ResourceBlob` 一并作废（分类由 `ResourceCatalog` 的七个列表承担）。下面留作推导记录。

```csharp
public interface IResourceSource
{
    IReadOnlyList<ResourceBlob> ReadPersonas();
    IReadOnlyList<ResourceBlob> ReadWorldBooks();
    IReadOnlyList<ResourceBlob> ReadSkills();
    IReadOnlyList<ResourceBlob> ReadPrompts();
}

public sealed record ResourceBlob(string Path, string Content);
```

多包场景由 mod 侧合成 `CompositeResourceSource`（约 10 行）。**框架不管来源怎么组织，只管"读出来的是什么"。**

**接口**：

```csharp
public interface IResourceCatalogRead
{
    Task<ResourceCatalog> GetResourceCatalogAsync(CancellationToken ct);
    IReadOnlyList<PromptTemplate> PromptTemplates { get; }   // 快路

    // 重载不在这里 —— 归 Admin.ReloadAsync(ReloadScope.Resources)。
    // 理由：重载是写操作（改内存状态），放读接口既不合职责，也会出现两个入口。
}

public sealed record ResourceCatalog(
    IReadOnlyList<ResourceItem> Skills,
    IReadOnlyList<ResourceItem> Personas,
    IReadOnlyList<ResourceItem> WorldBooks,
    IReadOnlyList<PromptTemplate> Prompts,
    IReadOnlyList<CommandInfo> Commands,
    IReadOnlyList<ExtensionInfo> Extensions,
    IReadOnlyList<ResourceDiagnostic> Diagnostics);

public sealed record CommandInfo(
    string Name, string? Description, string? ArgumentHint,
    bool IsExpand);   // true = 展开型（提示词）；false = 处理型（跑代码）

public sealed record ResourceItem(
    string Name, string? Description, string SourcePath, bool ModelVisible);

public sealed record ExtensionInfo(string Name, string? Version, int ToolCount);
public sealed record ResourceDiagnostic(string SourcePath, string Message, DiagnosticSeverity Severity);
public enum DiagnosticSeverity { Info, Warning, Error }
```

`ResourceItem.ModelVisible` 对应 pi 的 `disableModelInvocation`（取反）——决定是否进一级目录。

**三个已定决策**：

| # | 决策 | 场景 |
|---|---|---|
| 1 | `ResourceCatalog.Extensions` **要，只给摘要** | 工坊看"装了哪几个包、各注册几个工具"；否则只能从 `SourceName` 反推且拿不到版本 |
| 2 | `extendResources` 由 `IResourceSource` 自聚合替代，**并在 `IExtensionApi` 加 `RegisterResourceSource`** | 扩展（编译期传入）也能贡献资源 |
| 3 | `Status.ResourceErrorCount`（int）+ 详情走 catalog | 每帧带诊断列表太重；0 表示正常，点开再看 |

> **P5.7 记实（2026-12-16）**：三栏已由 `ContextAssembler` 合成（`AttachExtensionCatalog(Func<ExtensionCatalogContribution>)` 回调；扫描列 + 注册表贡献列；诊断按 `(SourcePath, Message)` Ordinal 合并排序）——`Prompts` = 注册的 `IPromptTemplate` → `ResourceItem(Name, Description, SourcePath = SourceId, ModelVisible: true)`（**仍 `ResourceItem`**，`TODO` #51 关账）；`Commands` = `CommandDefinition`（`IsExpand: false`）+ `IPromptTemplate`（`IsExpand: true`），按 `(Name, IsExpand)` 排序；`Extensions` = 已注册扩展（**注册序**）→ `ExtensionInfo(Name = 扩展类型名, Version = 程序集版本, ToolCount = 成功 RegisterTool 调用次数)`（列表不排序；同名类型不合并）。工具同名原位覆盖（`ToolInfo.SourceName` 填扩展名）；命令 / 模板同名先注册者胜 + 一条 `Warning` 诊断（不抛不覆盖）；虚拟模型与物理模型撞名 → 诊断 + 忽略。**`ResourceCatalog` 缓存同一引用**，换引用触发点 = 注册成功（`RegisterAsync` / `RegisterTool` / `RegisterPromptTemplate` / `RegisterCommand`，含冲突诊断路径）/ 注册表 `InvalidateCatalog` / `ReloadAsync(Resources)`；`GetCatalogAsync` 恒回同一引用直到失效。

**G 面净结果**：4 项 / 88 方法 → **16 个入口**；收敛最狠（88 → 16），但能力保留最完整——88 个里 70 多个本来就不是给外部用的。

### B.6.8 面间插曲 · 写保护已提前落盘（2026-11-29）

讨论 G 面时撞上一个不属于读面的问题：**`entry` 跟着 `message_end` 边写边落盘，那写工具的执行怎么办？** 这不是接口问题，是安全域的地基。

已单独落盘：**`23-运行期与安全.md`（v0 前瞻）**。结论摘要（不进本文档正文，以 `23` 为准）：

| 结论 | 一句话 |
|---|---|
| 三层 | 意图（`tool_pending`，含**最终参数原文**）+ **派发标记**（`tool_dispatched`，动手前落盘）+ 收口（`tool_result` / 查回执 / 隔离） |
| 判据 | 只有派发标记能把「没开始」与「可能写了」分开——**这是全部价值** |
| 默认值 | `SideEffect` 默认 `Idempotent`、`ReconcileAsync` 默认 `Unknown`：沉默的默认必须导向最保守 |
| 与 H 面 | 预写只在进程死掉时有意义；checkpoint 是"玩家想回到这里"。**两者不互相替代** |

> **v5.30 按 `23` v2.15 更新**：界标 `WriteAttempt` journal → 两条 `custom` entry；`SideEffect{None,Local,World}` → `SideEffectKind{None,Idempotent,Accumulative}`；`ReplayPolicy` 被吸收；`IWorldProbe` 不引入。**以 `23` 为准。**

→ 回到 **H 面 · 检查点**（pi 侧原料：`navigateTree`（同文件内换分支）、`fork`（新 session 文件）、compaction summary entry、entry 树；**pi 没有 checkpoint 概念**，H 面是 0 → 新）。

### B.6.9 H 面 · 检查点（v5.21 撤回：pi 0 项 → 我们也是 0 项）

**pi 侧为什么是 0 项**：

| pi 的东西 | 为什么不算检查点 |
|---|---|
| `sessionManager.getLeafId()` / `getEntry(id)` / `getEntries()` | 内部方法，`AgentSession` 未公开；且它们是**位置**，不是**段** |
| `navigateTree(targetId)` | 做面（换叶子），同一文件内移动，不声明“一段到此结束” |
| `fork` | 做面（新建文件），复制整棵历史，也不是段 |
| compaction 提示词里的 "context **checkpoint** summary" | **命名撞车**。它指的是压缩摘要，与恢复无关 |
| pi-durable 的 `task.state.checkpoint` | 真·恢复锚点，但粒度是**任务**；且假设工具可重放 |

**我们曾经加了 2 个读入口 + 1 个派生（v5.3），v5.21 全部撤回。** 按纲领第 1 条举证：

| 举证项 | 内容 |
|---|---|
| 我们加了什么 | `GetAnchorsAsync` / `GetAnchorAsync` / `AnchorInfo` / `Status.CanAnchor` / `RunResult.CheckpointId`，以及 `LabelEntry.Kind{Bookmark, Anchor}` |
| 为什么加 | “恢复点”是业务真需求，而 `navigateTree` 是换位置、不是断段 |
| **为什么不成立** | ① **pi 已有的三件就够**：起名用 `LabelEntry`、回去用 `NavigateTreeAsync`、只看标记点用 `tree-selector` 的 `labeled-only`；② `Kind` 只省一次筛选，**省不了 mod 的语义存储**（它要展示“第 3 章的存档点”，说明只能落 `custom` entry）；③ `Kind` **预设了“可回退点必须用 label 表达”**——A-6 那个毛病（把策略写进字段）；④ 代价是改**落盘格式**，而格式一旦发布就冻结 |
| **正确做法** | **外置成示例扩展 `samples/Checkpoints`**：`AppendEntry("mymod.checkpoint", {label, note})` 存语义，UI 自己列，`NavigateTreeAsync` 回去。框架里不留一行锚点代码 |

**一个必须澄清的误读**：`Anchor` **不是**“下次打开回到这里”。`leafId` 不落盘（pi 的 `_buildIndex` 把 `leafId` 逐条覆盖成文件最后一条），**重启后一定回到最后一条**。要做“恢复到最后位置”需要位置持久化，那是 pi 没有的另一种机制，我们没有做。

**净结果**：Read 面减 1（`GetAnchorsAsync`）、`AgentStatus` 减 1 个派生（`CanAnchor`）、`RunResult` 减 1 个字段（`CheckpointId`）、`LabelEntry` 恢复成 pi 原样。

> 撤回记在 `DECISIONS` D-153 与 `ANTI-PATTERNS` A-9：**为了一个便利接口去改会冻结的落盘格式，是偏移里最不划算的一种。**

### B.6.10 I 面 · 健康与监督（pi 0 项 → 我们 2 个读入口 + 1 个枚举 + 2 个 record）

**这一面是 `14` §4.2 / §六 的对外表达层。** `14` 已经定死了机制（主线程每帧查 `IsAlive` + `lastBeat` 新鲜度 → 异常读 checkpoint 起新线程）；I 面只定**这些事实怎么让外面知道**。

| | `14`（已定机制） | I 面（本文） |
|---|---|---|
| 回答 | 谁来发现、发现后怎么办 | 谁能看见、看见什么形状 |
| 消费者 | 框架自己（`Hosts.Unity.Update`） | mod UI / 玩家 / 自动化测试 |
| 产物 | 一段代码 | 两个方法 + 两个 record |

**先排除三个“看着像健康、其实不是”**：

| pi 的东西 | 实际归属 | 理由 |
|---|---|---|
| `SessionStats`（消息数 / tokens / cost / contextUsage） | **E 面**（`GetSessionStatsAsync`） | “花了多少”不是“健不健康” |
| `ResourceDiagnostic{type,message,path}` | **G 面**（`ResourceCatalog.Diagnostics`） | 资源加载错误，跟着资源走 |
| `bug-report.ts`（375 行：环境收集 + 脱敏 + 拼 issue） | **砍** | 不上传（D-089）。本地排障要“看得见”，不要“能提交” |

**参照什么：三处有参照，一处没有**：

| 要做的 | 参照 | 判 |
|---|---|---|
| 崩溃记录 | pi `crash-log.ts`（170 行）`CrashRecord{timestamp,version,kind,message,stack,sessionFile,cwd,notified}` | **改**：加 `ThreadDeath`（线程池异常 pi 抓不到）、上下文键 `cwd` → `SessionKey` |
| 限额与过期 | pi `MAX_CRASH_RECORDS = 5` / `MAX_AGE = 7 天` | **搬** |
| 只通知一次 | pi `notified` + `takeUnnotifiedCrash()`（取最近一条未通知，**并把所有未通知批量标记**） | **搬语义**：否则玩家被五个崩溃弹窗砸脸 |
| **存活判定** | **无参照**（OpenGameAgent 也没有 watchdog；它宿主是 Node 进程，死了宿主知道） | **自己定，且只能从失效模式反推** |

**为什么 pi 没有这一面，而我们必须有**：

| | pi | 我们 |
|---|---|---|
| 卡住的表现 | **终端不动了** → 人立刻知道 | **画面还在动** → 看起来一切正常 |
| 死了的表现 | shell 报错、进程退出 | loop 线程死了、主线程继续跑，**玩家毫无察觉** |
| “活着”的信号 | loop 自己提供（它在输出） | **渲染**提供（和 loop 无关） |

**在 pi 里“不动”就是“死了”的信号；在我们这里“画面在动”会掩盖“AI 已经死了”。** 所以存活感知不是加功能，是补一个 pi 天生具备的信号。

**净结果**：

```csharp
// IAgentSessionRead 再加两项（Read 22 → 24）
Task<HealthReport>               GetHealthAsync(CancellationToken ct);
Task<IReadOnlyList<CrashRecord>> GetCrashesAsync(CancellationToken ct);

public enum HealthVerdict { Healthy, Degraded, Stuck, Faulted }
public enum HealthIssue
{
    None, NoHeartbeat, MainThreadBlocked,
    RepeatedFailure, UnresolvedQuarantine, CrashDetected,
    EventBacklog          // v5.40 补（21 §7.3）：队列积压/丢事件——只能追加在末尾，插中间会改掉已有枚举值（D-285）
}

public sealed record HealthReport
{
    public required HealthVerdict Verdict             { get; init; }
    public required HealthIssue   Issue               { get; init; }
    public          int           SinceLastHeartbeatMs { get; init; }
    public          string?       Detail              { get; init; }   // 给玩家看的一句话
}

public enum CrashKind { UncaughtException, FatalError, ThreadDeath }   // 第三个是我们加的

public sealed record CrashRecord
{
    public required string    Id                { get; init; }
    public required long      TimestampUtcTicks { get; init; }
    public required CrashKind Kind              { get; init; }
    public required string    Message           { get; init; }
    public          string?   Stack             { get; init; }
    public          string?   SessionKey        { get; init; }   // pi 是 cwd
    public          bool      Notified          { get; init; }
}
```

**两个关键判断（都比接口本身重要）**：

| 判断 | 理由 |
|---|---|
| **判定必须由框架做，不能把原始值丢给消费者** | “等了 2 秒”在 `Idle` 和 `WaitingMainThread` 下含义相反，外部拿 `LastHeartbeatTicks` 判不出来。阈值作为 `HealthPolicy` 进 `18`，判定结果作为 `Verdict` 出来。这与 pi 相反（pi 把原始值给 TUI 自己判，因为它只有一个消费者） |
| **监督者必须在被监督者之外** | `GetHealthAsync` 的调用方只能是主线程侧 Host——loop 自己卡住了就判不了自己。推论：**心跳由 loop 写、判定由主线程读**，天然落在既有的“单写者 + 跨线程读”模式里，不需要新机制 |

**与 `AgentStatus` 的分工（不重复）**：`LastHeartbeatTicks` / `ConsecutiveFailures` 已经在 `AgentStatus` 里（原始值已暴露）。I 面补的是原始值给不了的三样：

| 补什么 | 为什么原始值不够 |
|---|---|
| **判定** `Verdict` | 同上，语义依赖上下文 |
| **崩溃历史** `CrashRecord` | 进程重启后内存全丢，只有盘上留得下 |
| **已放弃信号** `Faulted` | 重启次数超限是框架内部计数，不外露就永远不知道 |

`Faulted` 的含义要写清：**它不是“崩了”，是“框架不再自己救了”**——比崩溃更危险，因为它看起来正常。

**权责三分**：

```
监督权  ── 框架（Hosts.Unity.Update 每帧查）        ← 14 定的
知情权  ── mod / 玩家（HealthReport + CrashRecord）  ← I 面定的
裁决权  ── mod（等不等？降不降级？重不重启？）        ← 业务自己
```

`14` §八 遗留的「重启时玩家看到什么」由本面接住前半段：**框架说“我卡了 / 我在重启 / 我放弃了”，文案与状态机由 UI 定**（D-087）。

**崩溃通知走事件，不走方法**：`notified` 的“只通知一次”由框架内部维护，启动时发一次 `AgentSessionEventKind.CrashDetected`；`GetCrashesAsync` 保持**纯读**（不产生副作用）。这比 pi 的 `takeUnnotifiedCrash()`（读即标记）干净，代价是事件多一种（归 `21`）。

**I 面移交**：

| 移交项 | 归属 | 说明 |
|---|---|---|
| `HealthPolicy` 阈值（心跳超时 / 失败上限 / 重启上限） | `18` | 装配字段；取值要实测最长合法步骤 |
| `CrashDetected` 事件与 `notified` 的维护时机 | `22` | 启动时发一次 |
| 崩溃记录与存档的关系（`SessionKey` 变了怎么算） | `20` | 与隔离区、锚点同一个问题 |
| 重启流程本身（读 checkpoint → 起线程 → 上限） | `23` | 机制在 `14`，落码在 `23` |
| `ClearCrashesAsync` | `24` | 写操作 |

> **P5.8 记实（2026-12-16）——健康判定与崩溃记录落地**：
> - **`GetHealthAsync(ct)`**：`ct.ThrowIfCancellationRequested()`；disposed → ODE；读 `Status` + 当前分支未裁决隔离数（`Quarantine.Count(facts)` 现算）+ 会话级 `crashDetectedAtOpen` 标记 + `Stopwatch.GetTimestamp()` → `Supervisor.Evaluate`（纯函数）→ `（Verdict, Issue）` 与最近一次已发布不同才发 `HealthChanged(HealthReport)` 并刷新基线；**初始基线 `(Healthy, None)`**（第一次就是 Healthy 不发事件）。
> - **判定表（高 → 低优先级，`Supervisor.Evaluate`）**：① `ConsecutiveFailures >= HealthPolicy.MaxConsecutiveFailures` → `Faulted / RepeatedFailure`（Detail `"连续失败 N 次"`）；② `Phase != Idle && LastHeartbeatTicks != 0 && SinceLastHeartbeatMs > HeartbeatTimeout` → `Stuck`（`WaitingMainThread` → `MainThreadBlocked`，否则 `NoHeartbeat`；Detail `"已 Nms 未收到心跳（阈值 Mms，Phase=X）"`）；③ 未裁决隔离 > 0 → `Degraded / UnresolvedQuarantine`（`"N 条隔离未裁决"`）；④ `crashDetectedAtOpen` → `Degraded / CrashDetected`（`"上次运行留下了崩溃记录"`）；⑤ `DroppedEventCount > 0` → `Degraded / EventBacklog`（`"事件队列丢弃 N 条"`）；⑥ 否则 `Healthy / None`（`Detail = null`）。`SinceLastHeartbeatMs`：`LastHeartbeatTicks == 0` → 0；否则 `max(0, (now - last) * 1000 / Stopwatch.Frequency)`。
> - **`crashDetectedAtOpen` 是会话级标记**：只在工厂 `TakeUnnotifiedAsync` 拿到 `record.SessionKey == 本会话 key` 的记录时置位（并发 `CrashDetected`）、会话期内保持；**不是**「7 天内查库」——别的会话的崩溃不影响本会话（`SessionKey` 不同不置位）。
> - **心跳泵**：`AgentLoop` 在 `RunCoreAsync` / `CompactAsync` 期间跑泵，间隔 `min(1s, HeartbeatTimeout / 3)`（钳 ≥ 50ms）到点 `State.Beat()`；退避 sleep 每段 ≤ 1s 直接 `Beat()`。
> - **`GetCrashesAsync(ct)`**：`ct` 取消 → OCE、disposed → ODE；`await crashLog.ReadAsync(ct)`（旧 → 新；缺文件 / 坏 JSON / IO 失败 → 空列表，不抛）。`CrashLog`：`IFileStore` 相对路径 `crashes.json`（host 根，跨会话 / 跨存档共享），JSON 数组 camelCase（`id` / `timestampUtcTicks`（Unix 毫秒）/ `kind`（字符串枚举）/ `message` / `stack` / `sessionKey` / `notified`），最多 **5** 条、丢 > **7 天**；`TakeUnnotifiedAsync` 取最新一条 `!Notified` 且未过期 → 把**所有**未通知记录标 `Notified = true` 写回（写回失败无害）；写失败吞（`RecordAsync` 返 `null`）。写入点：`RunCoreAsync` 捕获到 Core 循环逃逸的异常（**不含模型 `StopReason.Error`**）→ `RecordAsync(CrashKind.UncaughtException, …)`；`FatalError` / `ThreadDeath` 的 API 就绪，写入点归 P5.9 监督者。
> - **生命周期事件**：`SessionStarted`（工厂末尾、`MarkOpened` 之前：`SessionKey` / `SessionId` / `Origin`（读盘恢复 → `Restored`，否则 `New`；`Rewoken` 本期不产）/ `EntryCount` = 恢复读回的 entry 条数，不含 header 与恢复补写）；`CrashDetected`（`SessionStarted` 后补发一次，二次开同一 host 不再发）；`SessionClosing`（`BeginClosing(reason)` 首次调用发一次，`DisposeAsync` 默认 `ModRequested`，容器路径 `WorldChanged` / `Shutdown` / `ModRequested`，保留首个原因）；`HealthChanged`。

**I 面一句话**：**它不说“agent 现在的样子”，只说“agent 还醒着吗、上一次是怎么倒的”。**

