# ANTI-PATTERNS · 加戏清单

> **状态**：v1.6（2026-12-04 增至 A-13）
> **用途**：记**我们真的犯过的错**——不是“可能错的做法”，是“已经写进方案、后来又撤回的”。
> **用法**：想新增 entry 类型 / 字段 / 接口 / 钩子之前，先翻一遍。对上了，停一下。
> **上游**：`PRINCIPLES` §三 第 1 条（照搬优先）、§六 6.1（第 0 步三分支）。
> **与 `DECISIONS` 的分工**：`DECISIONS` 记**结论**（应该怎么做）；本文记**过程**（我们错在哪、为什么当时觉得对）。

---

## 为什么需要这份文件

`PRINCIPLES` 第 1 条已经写了“照搬优先，偏离举证”。但 2026-12-02 一天之内，同一类错误犯了三次：

> **把“我们能加”当成“我们应该加”。**

三次纠正用的都是同一招——**回去看 pi 有没有现成的**。规则写在纸上拦不住人，但“我上次就是这么错的”能让人停一下。

**每条的结构**：当时的理由 → 实际证据 → 正确做法。第一条最重要，因为它连着后面的。

---

## A-1 · 工具集变更独立成 entry

### 当时的理由

> “pi 的 entry 联合里只有 `message` 一种带 payload 的类型，所以我们落地必然要新增一种 entry。”
> 于是设计 `tools_change { added, removed }`，作为 `CompactionEntry` 之外的新 entry 类型。

### 实际证据

`pi/packages/coding-agent/src/core/session-manager.ts:183`：

```ts
export type SessionEntry =
  | SessionMessageEntry | ThinkingLevelChangeEntry | ModelChangeEntry
  | UsageEntry | CompactionEntry | BranchSummaryEntry | CustomEntry
  | CustomMessageEntry | ContextEditEntry | LabelEntry | SessionInfoEntry;
```

**11 种，`message` 只是其一。** 而且 `:69` / `:74` 就是两个配置变更 entry：

```ts
export interface ThinkingLevelChangeEntry { type: "thinking_level_change"; thinkingLevel: string; }
export interface ModelChangeEntry        { type: "model_change"; provider: string; modelId: string; }
```

**pi 有能力加 `tools_change`，它有现成模板，但它没加。**

更进一步：`src/PiUnityAgent.Ai/Types/SystemMessage.cs` 里 `Sections` / `ToolsAdded` / `ToolsRemoved` 三个字段**已经移植好了**，`AnthropicMessages.cs:190` / `GoogleGenerativeAi.cs:510` / `OpenAiCompletions.cs:2569` 也已经在走 `GetCurrentTools(context.Messages)`。

**承载机制一直存在，只是没找到。**

### 正确做法

工具集变更写在 `SystemMessage.ToolsAdded / ToolsRemoved` 上，照搬 pi 的 `declareToolChanges`：

- 变更源有七处（extension / CLI modifiers / MCP 注册 / hook 隐藏 / exposure / defaultTools / 恢复 pending），**谁都不要自己记账**
- 在**请求前**算一次 `diff(可执行集, 声明集)`，写成 system message 字段
- 折叠结果恒等于 `context.tools`，恢复时回放即可

**教训**：判断“pi 有没有能力”时，**去看类型定义，不要凭印象**。类型文件比记忆可靠。

---

## A-2 · State / Event 做成底层 entry

### 当时的理由

> “太吾需要世界状态快照和事件日志，这是业务刚需，所以要在 entry 层建两种类型。”

于是设计：

```csharp
StateEntry      { Fields: Dictionary<string,string>; WorldDate: long }
EventEntry      { Text: string; Kind: EventKind; SourceCallId: string?; Resolved: bool }
```

理由是“强类型更安全、读写更直接”。

### 实际证据

pi 早就有这两个动作的承载机制，而且分得很利落：

| | `CustomEntry` | `CustomMessageEntry` |
|---|---|---|
| 进 LLM 上下文 | **不进** | 进（转成 user） |
| 谁读它 | 扩展自己在 `session_start` 扫 | 模型 |
| 源码注释 | “Does NOT participate in LLM context” | “Unlike CustomEntry, this **DOES** participate” |

`examples/extensions/tic-tac-toe/index.ts` 把两者同时用上了：棋盘状态 `appendEntry` 存（重开存档复原），落子提示 `sendMessage` 注入（模型看见）。

**“存东西”和“说话”这两个动作，pi 早就分好了。** 我们不是“需要新机制”，是“没注意有现成的”。

### 正确做法

- State / Event 做成 **示例扩展**，不占底层 entry 类型
- 需要的新原语只有一条：`AppendEntry(customType, data)`（本清单 A-4 的起因）
- 附带代价：既然不是底层 entry，框架就**不认识**它们，所以压缩时无法特殊对待——需要 `CustomMessage.Summarizable` 这一个标记来兜（见 `20`）

**教训**：**“业务刚需”不等于“内核该有”。** 刚需也可以是扩展的责任，只要原语够。

---

## A-3 · 压缩 entry 带 `WorldState` 字段

### 当时的理由

> “压缩后模型要知道世界什么样，否则会瞎。所以 `CompactionEntry` 必须带一份精确的世界状态快照，不经过摘要模型。”

于是设计 `WorldState` + `WorldStateFrom` + `EventIndex` 三个字段。

理由是“压缩的可用性底线不能交给 mod”。

### 实际证据

**这条理由其实站得住**（框架确实该为“压缩完还能不能行动”负责），但它推错了落点：

1. 世界状态不是框架能算出来的东西——框架从来没有拥有过世界，它只有**观测记录**。`WorldState` 这个名字让人以为是真相，实际是“上次观测到的值”。
2. 一旦它进了 `CompactionEntry`，它就要跟 `SystemBase` 共处一室，而两者血统完全不同：`SystemBase` 可以重放重建，`WorldState` 丢了就永远丢了。
3. 更根本的：如果 State/Event 已经外置（A-2），框架就不认识“什么是一条状态”，也就无法在压缩时提取它。

### 正确做法

**整段砍掉。** `CompactionEntry` 回归 pi 的六字段：

```csharp
Summary / FirstKeptEntryId / TokensBefore / SystemBase / Source / Meta
```

世界状态由扩展在压缩前的钩子里自己塞进摘要（或自己维护），框架不管。

**代价要认**：框架不再保证压缩后的状态保真。这个能力降级为示例扩展的责任，且**必须配官方示例**（`PRINCIPLES` §6.1 纪律 1）。

**教训**：**“这是底线”要接着问“这个底线由谁的输入决定”。** 如果输入只有 mod 有，那底线也只能落在 mod 侧，框架能给的是机制（钩子 + 示例），不是数据。

---

## A-4 · 全文档没有 `CustomEntry`（漏项，非加戏）

### 怎么发现的

设计 A-2 的“外置方案”时，去查扩展怎么持久化状态——`18` / `19` / `20` / `23` 全搜一遍，**零命中**。

我们的六个注册面是：

```
RegisterTool / RegisterPromptTemplate / RegisterCommand
RegisterContextSection / RegisterCompactionStrategy / On
```

**没有一条能写 entry。**

### 后果

按当时的定稿，mod 作者在 session 里存不了任何自己的状态：

| 缺了它 | 后果 |
|---|---|
| state 观测扩展 | 状态无处持久化，每次读档从零观测 |
| event 日志扩展 | 事件跟着存档一起丢 |
| subagent 扩展 | 子 agent 结果无处留档 |
| 任何有状态扩展 | 退化成“内存态，重启即失” |

### 正确做法

补第 7 个入口（`18` v3.4）：`AppendEntry(customType, data)`，挂在四个 ctx 上，语义照搬 `pi.appendEntry`：

- 立刻追加 entry，写进 JSONL
- **永不进模型上下文**
- 由扩展在 `session_start` 扫 `GetEntries()` 自己重建
- `customType` 是全局命名空间，约定 `<modId>.<用途>`，重名产 `ResourceDiagnostic`

**教训**：**做减法时，要检查减掉的是“实现”还是“能力”。** 这条属于后者，而且它被埋得很深——不在任何注册面的讨论里，因为它根本不是“注册”。

---

## A-5 · `CycleModel` / `CycleThinkingLevel` 当内核能力

### 当时的理由

> “pi 有 `cycleModel()` / `cycleThinkingLevel()`，照搬就对了。”

它们确实在 pi 的 `AgentSession` 上，看着像标准能力。

### 实际证据

这两个方法的**唯一调用者是 TUI 的快捷键绑定**。pi 是命令行工具，玩家按 `Ctrl+P` 切下一个模型——这正是 §2.2 说的“pi 的使用者改造的是流程，产物是他自己用的工具”。

我们的使用者不一样：他要给玩家做按钮。而做按钮需要的是：

```csharp
var models = await session.ModelCatalog.ListAvailableModelsAsync(ct);
var idx    = models.ToList().FindIndex(m => m.Ref == current);
session.SetModel(models[(idx + 1) % models.Count].Ref);
```

**三行。** 内核给 `SetModel` + `ListAvailableModelsAsync` + `SetModelScope` 已经够了。

而且 `CycleModel` 唯一多出来的信息是“循环方向（Forward/Backward）”——**那是 UI 的事，不是会话的事**。把它放进内核，等于假设“所有 UI 都有‘上一个/下一个’这个交互”。

### 正确做法

两个都砍（`19` v5.16，`Control 21 → 19`）。`SetModelScope` 保留，但语义从“决定 CycleModel 在哪轮”改成“限制 `SetModel` 的合法输入”——它本来就是这个意思，只是之前被 `CycleModel` 带偏了。

**教训**：**“pi 有这个”不等于“这是内核能力”。** 先问一句：这个方法的调用者是谁？如果只有 pi 自己的 TUI，那它就是 UI 层的东西。

—— 这一条和第 1 条的区别：A-1 是“没找到现成的”，A-5 是“找到了但用错了层”。

---

## A-6 · 把「策略」写进 options（`Face` / `CheckpointPolicy` / `Anchor`）

### 当时的理由

三样东西各自都有听起来很硬的理由：

| 东西 | 当时的理由 |
|---|---|
| `Face`（`IToolFace.Resolve()`） | “太吾的工具面是每轮现算的——NPC 死了不能送礼。8 个布尔 = 256 种组合，预装配不可能。” |
| `CheckpointPolicy` | “检查点要能配粒度，`PerTurn` 是默认。” |
| `Anchor`（独立类型） | “`navigateTree` 是换位置不是断段，所以需要独立的锚点概念。” |

第一条尤其像“业务差异”，而且 `18` 里确实写了 D-071 的归档理由。

### 实际证据

**三条都站不住，因为它们混淆了“能力”和“策略”**：

① `Face` 预设了“工具面**必须**是一个每轮现算的函数”。但这是三种做法里的一种：
- 启动定一次（药老）
- 按事件改（江湖有灵）
- 根本不改（说书人过月）

pi 给的是 `setActiveTools`——**一个能力，三种都能表达**。`Face` 只认第一种，却占了 options 的一个位置，让每个 mod 都得理解它。

而且**事件驱动更省**：NPC 死亡时改一次，不用每轮重算 256 种组合。

② `CheckpointPolicy` 预设了“每轮打点”。而打点时机是产品决策：说书人可能想“每章打”，江湖有灵可能想“过月打”。**框架不该替作者决定这个。**

③ `Anchor` 预设了“锚点是独立概念”。实际上：
- 回到某处 → `NavigateTreeAsync(targetId)`，已有
- 标记“这里重要” → `LabelEntry{targetId, label}`，已有
- 缺的只有“种类” → **给 `LabelEntry` 加一个 `Kind` 字段**

三条合起来的共同形状：

> **options 字段和独立类型，都只许写“事实”，不许写“策略”。**

`SessionKey` / `SystemPrompt` / `Tools` 是事实（这个会话是什么）；`Face` / `CheckpointPolicy` 是策略（这个会话**应该**怎么跑）。

### 正确做法

| 删掉的 | 换成 | 效果 |
|---|---|---|
| `Face` 字段 | `SetActiveTools`（Control 面，从 pi 搬回） | 策略变成能力；options `12 → 10` |
| `CheckpointPolicy` 字段 | 示例扩展监听 `TurnEnded` 自己打 | 打点时机由作者定 |
| `Anchor` 独立类型 | ~~`LabelEntry.Kind`~~ **外置为 `samples/Checkpoints`**（v5.21 再修，见 A-9） | 连字段也不加 |
| `anchors.json`（数据的家） | 降为**索引**（可重建） | 事实仍在 entries |

**代价要认**：`Face` 的“每轮算”天然免疫“忘了更新”；事件驱动下扩展漏监听一个事件，工具集就是错的。所以必须有「世界变化 → 要重算什么」的清单（`18` §二 附了）。

**教训**：**问一句“这是事实还是策略”**。事实进 options，策略进示例。这条比“给能力不给决定”更好用，因为它可以直接对着字段表逐行问。

---

## A-7 · 把「实现便利」当成「该合并」的理由（`custom_message` 并入 `message`）

### 当时的理由

> “`UserMessage` 是 sealed，加一个 `CustomMessage` 要改 4 个 provider 的类型分派。所以把 custom message 并进 `message`，用 `CustomType != null` 区分。”

听起来像“生态限制”，其实是**我们自己的实现便利**。

### 实际证据

`convertToLlm` 本来就是“把各种内部消息转成 LLM 消息”的地方——加一个 case 是它的本职工作，不是额外负担。

而并入真正丢掉的：

| | 独立类型 | 并入后 |
|---|---|---|
| 类型系统能区分 | ✅ | 只能靠 `CustomType != null` |
| 字段一样吗 | 不一样（`Content` vs 整条 `Message`） | 硬塞进 `AgentMessage`，类型上允许是 Assistant |
| 投影时 | 独立 `case` | 一个 `if` 分支，容易漏 |

**最坏的后果**：它让“有几种 entry”失去意义——答“10 种，但第 1 种有两种形态”，比“11 种”难记。

### 正确做法

`custom_message` 保持**独立 entry 类型**，11 种全搬。

**教训**：**合并的唯一合法理由是“语义相同”，不能是“代码好写”。**
判据：把两个东西合起来之后，**调用方需要额外做什么判断才能区分它们**？需要 → 不该合。

---

## A-8 · 把「我们算过不划算」当成「场景不存在」

这一天犯了两次，形状一模一样。

### 第一次：砍 `session_info`

**当时说**：“玩家不给会话命名 → 场景不存在。”

**错在**：把“玩家不主动改名”推成“没有人改名”。实际上 **mod 会在剧情推进时改名**（“张三的往事” → “与张三决裂”）——这是 mod 的业务，不是玩家的动作。

### 第二次：砍缓存预热

**当时说**：“我们的请求间隔要么远小于 TTL、要么远大于 TTL，预热没有收益。”

**错在**：用**三个 mod 的当前形态**当成全体。实际上：

- 药老：稀疏对话 → 预热确实没用
- 江湖有灵过月：run 内多轮 → **间隔接近 TTL，正是预热的场景**
- 说书人长文：prompt 大，收益最高

而且玩家自己付 API 钱，和 coding 开发者是**同一个需求**。

### 两次的共同形状

> **把“我算过，当前不划算”写成了“这个场景不存在”。**

纲领第 2 条允许的“场景不存在”是**永远不会发生**，不是“我们现在用不上”。后者恰恰是纲领明令禁止的（“禁止用我们三个 mod 现在不用当证据”）。

### 正确做法

| 想说 | 该怎么说 |
|---|---|
| “这个功能没用” | **“在我们的某个具体场景里收益为负”** + 给出场景 |
| “没人会需要” | **“三个 mod 当前都不需要”** + 承认这不能推全体 |
| 真不需要 | 给出“永远不发生”的理由，而不是“现在不发生” |

**砍 `session_info` 和砍缓存预热都违反了这条。** 前者恢复成 entry，后者恢复成“内核给机制、mod 选默认、玩家可改”。

**教训**：**“不划算”是配置问题，“不存在”是设计问题。** 用前者当后者，就会把该做成配置的东西删掉。

---

## A-9 · 为一个自造的便利接口，去改会冻结的落盘格式（`label.Kind` / `Anchor`）

### 当时的理由

> “锚点是业务真需求——玩家要从某一章开头重来。而 `navigateTree` 是换位置、不是断段，所以需要独立的锚点概念。”

先降级成 `LabelEntry.Kind{Bookmark, Anchor}`，再配套 `GetAnchorsAsync` / `AnchorInfo` / `Status.CanAnchor` / `RunResult.CheckpointId`。

### 实际证据

**四行全是现成答案**：

| 需要什么 | 用什么 |
|---|---|
| 给某个位置起名 | `LabelEntry{TargetId, Label}` —— pi 已有 |
| 回到那个位置重来 | `NavigateTreeAsync(targetId)` —— pi 已有 |
| 存“这是什么点”的语义 | `AppendEntry("mymod.checkpoint", {label, note})` —— pi 已有 |
| 列出来给玩家看 | 扩展自己读 `custom` entry |

而 `Kind` 站不住的地方有三处：

- 它唯一的消费者 `GetAnchorsAsync` **本身是自造**；
- 它**省不了 mod 的语义存储**——“第 3 章的存档点”这句话只能落 `custom` entry，`Kind` 只帮它省一次筛选；
- 它**预设了“可回退点必须用 label 表达”**——A-6 那个毛病（把策略写进字段）。

**最贵的代价**：改**落盘格式**。`20` §2 说格式一旦发布就冻结，而这里换来的只是“省一次筛选”。

### 正确做法

撤回 `Kind` 与 H 面整面，锚点外置为 `samples/Checkpoints`。`20` 的 entry 表变成 **0 种 entry + 0 个字段，100% 等于 pi**。

**教训**：**问一句“这个字段是给数据用的，还是给一次查询用的”。**
给数据用的（`parentId` / `Summary` / `TokensBefore`）才配进落盘格式；给查询用的，外置成索引或示例。

---

## A-10 · 砍一个模块时，连带带走了不依赖它的机制（虚拟模型）

### 当时的理由

> `D-044`：`ModelRuntime` **砍**——属于 Ai 层；换 provider 只改 `Model`。

这个理由本身成立。**问题是它顺带削掉了 `virtual-models.ts`。**

### 实际证据

`virtual-models.ts` 在 **`coding-agent/core`** 下，不依赖 `ModelRuntime`。它只要两样：

1. catalog 能列“非物理条目”
2. 请求前有一个路由步骤

而且场景是我们自己写过的：`19` 里 `SetModelScope` 那行注释——说书人「便宜模型写草稿、贵模型润色」。手动 `SetModel` 表达不了“这是用户指令”与“这是工具结果后的续写”的区别，`route(reason)` 能。

**它不是“死代码”，是“被埋的机制”。** 而且没有任何一条决策单独记录过“砍虚拟模型”——它是**隐式**消失的。

### 正确做法

补回：`RegisterModelRouter` + `ModelInfo.IsVirtual` + 四档 `reason` + 状态存 branch 的 `custom` entry。

**教训**：**砍一个模块时，先清点“谁真的依赖它”。**
判据是依赖方向：`B` 只因为 `A` 走了而没人调用，和 `B import A`，是两件事。前者是“失去调用者”，后者才是“该一起走”。

---

## A-11 · 名字里有 “event”，就把它当成事件（`CacheWarmingDecided`）

### 当时的理由

> pi 那边叫 `cache_warming_decision`，`pi.on("cache_warming_decision", handler)` 也是订阅，所以加进我们的事件枚举 `AgentEvent`。

看起来完全合理——**连名字都一样**。

### 实际证据

pi 的签名是 `ExtensionHandler<CacheWarmingDecisionEvent, CacheWarmingDecisionEventResult>`——**有第二个泛型参数**，也就是有返回值：

```ts
on("cache_warming_decision",
   handler: ExtensionHandler<CacheWarmingDecisionEvent, CacheWarmingDecisionEventResult>)
```

而纯通知型是 `ExtensionHandler<SomeEvent>`（一个参数，没有返回值）。

**两条通道的区别不在名字，在方向**：

| | 事件（`AgentEvent`） | 决策钩子 |
|---|---|---|
| 方向 | 框架 → 你（单向下发） | 框架 → 你 → 框架（**要读返回值**） |
| 返回值 | 无 | 有 |
| 分发 | 随帧、可合并、有界队列 | 同步、就地、**不能丢** |
| 放哪 | `21` 的事件枚举 | `18` 的决策点表 |

把决策钩子塞进 `AgentEvent`，会顺带继承事件的三条投递语义（有界 1024 丢最旧、每帧 ≤64、异常不传染）——**而决策不能丢、不能延迟、不能吞异常**。这是实打实的行为错误，不只是分类问题。

### 正确做法

`CacheWarmingDecision` 归 `18` 的决策点表（第 5 个），并补一条判据：

> **决策点的判据是“要读返回值”，不是“在 loop 里”。**
> 第 5 个决策点就挂在**后台的预热定时器**上，不在 loop 里。

**教训**：**照搬名字之前，先看签名。** pi 自己把有返回值的东西命名成 `*_event`（`session_before_compact` 也是），跟着名字走就会把两类东西混进一个枚举。

---

## A-12 · 窄面没穷举消费者，写侧加了读侧没加（`GetCustomEntries`）

### 当时的理由

> “把 `sessionManager` 拆成 `Read` / `Control` / `Admin` 三个面，比 pi 的一个宽门面安全。”

这个方向是对的。问题出在**拆完之后没做核对**。

### 实际证据

三处决定各自都对，合起来出洞：

| 时间 | 决定 | 当时的问题 | 对不对 |
|---|---|---|---|
| `19` v5 | 读面按 **UI 需求**定，`GetHistoryAsync` 返回 `ChatItem` | UI 只要展示 | ✅ 对 UI 够 |
| `23` 附一 | `IToolContext` **不给**打开 entries 的入口 | 防工具越权遍历会话 | ✅ 对工具是对的 |
| `18` v3.4 | 补 `AppendEntry`，注释写“读要在 `SessionStarted` 扫 `GetEntries()`” | 补「存」 | ✅ 方向对，**但它引用了一个不存在的方法** |

**结果**：`AppendEntry` 写进去的东西**读不回来**。plan-mode 的 `persistState()`、worldstate 的基线，全都成了单程票。

更糟的是：pi 的 ctx 是**一个宽 `ExtensionContext`**（`sessionManager` 全量只读），扩展永远不会“缺一个方法”。我们把它窄化了，就**必须穷举消费者**——而「扩展在运行期要读回自己的状态」这一类，**从来没进过任何一个面的画像**（`19` A.7 当时把扩展整个归成“注册期对象”）。

### 正确做法

| 补什么 | 怎么补 |
|---|---|
| 读侧 | `GetCustomEntries(customType, max)`——只给“自己的抽屉”，不给全量 entries |
| 核对法 | 每加一个面/ctx，**先列全消费者**；每加一个「写」，**配一个「读」** |
| 画像表 | `19` A.7 从“一张表”拆成“三面 + 四 ctx”两组 |

**两条可操作的检验**：

> **① 窄接口的合法性 = 该类消费者能完成它的全部工作，一个不缺。** 缺一个就不是分层，是缺陷。
> **② 写读必须对称。** 加了 `AppendEntry` 就必须有对应的读回；不对称就是洞。

### 和 A-4 是同一个根因

| 次 | 形状 |
|---|---|
| A-4 | `CustomEntry` 在文档里被引用，**没有写入通道** |
| **A-12** | `GetEntries()` 在注释里被引用，**没有读入口** |

**共同形状：能力在文字里存在，在接口里不存在。** 写文档时引用了某个方法，没有人去接口表里核一下它在不在。

**教训**：**文档里每出现一个方法名，都要能在接口定义里找到它。** 找不到就是欠账，不是笔误。

---

## A-13 · 移植了旧快照，没跟上上游修正（`abort` 漏 `tool_result`）

### 怎么发生的

`Core` 是从 pi **v1.5.0** 逐文件移植的。上游在 **v1.8.0** 发了 #9986 的修正：

```ts
// v1.5.0：abort 后 break ── 该批次里"还没启动"的调用永远没有 result
for (const call of batch) { ...; if (signal?.aborted) break; }

// v1.8.0：不 break，让每个后续调用都产出一条错误结果
if (signal?.aborted) return { kind: "immediate", result: createErrorToolResult("Operation aborted"), isError: true };
```

我们的代码**两样都有，而且互相抵消**：

| 位置 | 现状 | 问题 |
|---|---|---|
| `ToolExecution.cs:130`（顺序） | `if (signal.IsCancellationRequested) break;` | v1.5.0 的行为 |
| `ToolExecution.cs:195`（并行） | `if (signal.IsCancellationRequested) break;` | 同上 |
| `PrepareToolCall` 里 | 有"钩子返回后 / 返回 ready 前各探测一次取消" | **看起来搬了新逻辑**，但外层 break 让它走不到下一个调用 |

**最容易骗过审阅的一点**：代码里确实有 `"Operation aborted"` 这个字符串，注释还写着"中止产出"。一眼扫过去会以为已经处理了——**实际只对"正在执行的那一个"生效，被 break 跳过的整批都没有。**

### 破坏的是哪条不变量

> **每一个 `tool_call` 都必须有对应的 `tool_result`。**

| 缺了会怎样 | 说明 |
|---|---|
| 下次加载直接 400 | 投影出的 messages 里 assistant 带 `toolCalls`，后面无 tool 消息 → 多数 provider 拒绝 |
| **而且已持久化** | 缺的 result 写进了 JSONL，重启不自愈 |
| 只在本批次出现 | 已启动的有结果，只有"abort 时排在后面"的没有。**低频，但一次就是坏档** |

### 正确做法

| 改哪 | 怎么改 |
|---|---|
| 第 130、195 行 | **删掉两处 `break`** |
| `PrepareToolCall` 入口 | 加 `if (signal.IsCancellationRequested) return AbortedCall(toolCall);`（零件已存在，第 268 行） |
| 单测 | 3 调用批次，执行第 1 个时 abort，断言另外 2 个都有 `IsError = true` 的 result |

### 判据

> **移植是快照，不是订阅。**

每份移植代码都要记**基线版本**，并在上游出新版时做一次**"只看我们依赖的部分"的 diff**——不是全量 review，是逐块问"这块变了吗"。

**这一次的成本收益**：2026-12-04 做了一次（v1.5.0 → v1.8.0，3581 个提交），只花了几条命令，结果：

| 块 | 结论 |
|---|---|
| 投影四函数 | 0 行改动 ✅ |
| 事件类型（37 个） | 逐字相同 ✅ |
| `event-bus.ts` | 没改 ✅ |
| `AgentSession` 公开成员 | 无增删 ✅ |
| **`agent-loop.ts`** | **31 行，1 个真 bug** 🔴 |

**3581 个提交里，对我们有实质影响的只有 31 行。** 所以"定期对齐"这件事成本极低，不做才贵。

---

## 速查表

| 编号 | 想加什么 | 其实在哪 | 判据树的哪一步 |
|---|---|---|---|
| A-1 | `tools_change` entry | `SystemMessage.ToolsAdded/Removed` | 6.1 第 0 步「有承载」 |
| A-2 | `StateEntry` / `EventEntry` | `CustomEntry` + `CustomMessageEntry` | 6.1 第 0 步「能拼」 |
| A-3 | `CompactionEntry.WorldState` | 无（该由扩展承担） | 6.1「拼不出来」但输入不在框架 |
| A-4 | ——（漏补） | `AppendEntry` | 减法漏了能力 |
| A-5 | `CycleModel` / `CycleThinkingLevel` | `SetModel` + `ListAvailableModelsAsync` 组合 | 6.1「有承载」但用错了层 |
| A-6 | `Face` / `CheckpointPolicy` | `SetActiveTools` + 示例扩展 | 6.1「有承载」但把**策略**当事实 |
| A-7 | `custom_message` 并入 `message` | 保持独立 entry 类型 | 合并理由必须是语义相同，不能是实现便利 |
| A-8 | 砍 `session_info` / 砍缓存预热 | 恢复 entry / 恢复配置项 | 把“当前不划算”当“场景不存在” |
| A-9 | `label.Kind` + 整面检点 | `LabelEntry` + `NavigateTreeAsync` + `AppendEntry` | 为一个自造查询改冻结格式 |
| A-10 | 砍 `ModelRuntime` 连带砍虚拟模型 | `RegisterModelRouter` | 砍模块没清点依赖方向 |
| A-11 | `CacheWarmingDecided` 进 `AgentEvent` | `18` 决策点表（现第 6 项） | 名字有 “event” ≠ 是事件，看签名 |
| A-12 | 窄面只加了写、没加读 | `GetCustomEntries` | 窄面必须穷举消费者，写读必须对称 |
| A-13 | `abort` 后 `break` 丢弃未启动调用 | 上游 v1.8.0 的 #9986 修正 | 移植是快照不是订阅，要定期对齐 |

> **A-9 与 A-10 是一对**：一个“加了不该加的”，一个“砍了不该砍的”，判据是同一条——**能不能用现有机制 + 示例扩展表达**。能表达却加进内核 = 加戏；不能表达却被砍掉 = 欠账。

**一句话**：**A-1~A-3 加错了，A-4/A-12 引用了一个不存在的东西，A-5 搬错了层，A-6 放错了格，A-7 合错了因，A-8/A-10 砍错了前提，A-9 改错了地方，A-11 认错了类别，A-13 搬了旧版本。十三条的共同形状只有一个——没先问“这东西原来在哪、在不在、该不该在那儿、现在的版本里还是不是这样”。**
