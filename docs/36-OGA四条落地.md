# 36 · OGA 四条落地：R16 / R17 / R18a / R18b（2026-12-13）

> **状态**：**v1.3（2026-12-16，P5.8 收口落点注）**。**v1.3 改动**：§4.4 注 R17 落盘条件已实现（`ContextSnapshotRecorder.RecordIfChangedAsync`：四字段比对、`MessageCount` 只记录不触发、写失败记诊断不阻断、不发事件）；§4.5 注读路径已实现（`Diagnostics.RecentContextSnapshots` 最近 5 条旧→新 / `GetRecentEntries(max, [Custom])` 可按 `customType` 过滤）；§八 注五个保留 `customType` 全有写者（R17 的 `model_context_snapshot` 在 P5.8 落地）。**v1.2（2026-12-16，P5.7 收口落点注）**。**v1.2 改动**：§3.3 注「默认值走 `RepeatGuard` 常量、不建实现类（F2 不动）」；§3.5 注「劝告在 `PrepareRequest` 写 `custom_message` entry + 当次请求 `AgentContext`；`EntryAppended` + `MessageInjected`」；§5.2 注「P5.7 完成：链 → 闸门」；§5.5 注「`tool_result_invalid` 已落 `ToolResultGate.Apply` 第一步（invalid 先于 16 KB）」。**v1.1（2026-12-15，P5.6 收口落点注）**。**v1.1 改动**：§5.2 / §5.5 记 R18a 落点——**P5.6 闸门（`ToolResultGate`）/ P5.7 扩展链 + `tool_result_invalid`**（D-309 / D-319）；§6.1 记 **`IArtifactStore` 实现归 P5.6**（`ArtifactStore`；`read(artifact://)` 分支归 P6.1）（D-320）。本文是 `oga/90` 判定表的**落点定档**——判定（要不要引入）早已做完，本文只答"落在哪、什么形状、怎么删"。
> **上游**：`oga/90-判定表.md`（15 条判定，已有 6 / 部分 2 / 缺 4 / 改造 1 / 不引入 2）、`oga/10-四个设计详解.md`（四条的设计）、`jianghu/90`（需求池 R16–R18）。
> **下游**：`35-扩展形状.md`（拦截顺序与注册面）、`24`（接口形状）、`20`（`customType` 登记）、`28`（配额与 `read`）、`29`（历史预算的洞）。
> **本文不改 `Core`、不改 `Ai`、不新增 entry 类型、不改 55 个成员。** 四条全部靠 `Core` 已有的钩子 + 已有的 `AppendEntry` / `InjectMessageAsync` / `Details` 承载。

---

## 〇、为什么要有这一份

**判定早已做完，A5 不是重新判"要不要引入"。** `oga/90` 的 15 条判定表逐条过了四个锚点，结论是**缺 4 条 → 引入**。`oga/10` §五 那句话是这四条的全部依据：

> **它用 pi 的钩子做到了这些，说明钩子够用——我们的 `Core` 有同样的钩子，所以同样做得到。**

**真正的工作是"落点"，而落点有三处已经被后续文档推翻**：

| 需求 | `oga/90` / `jianghu/90` 写的落点 | 为什么现在不成立 |
|---|---|---|
| **R16** | `24` §8.3.1「`IToolGuard` 扩成三档」 | `35` §四 已把 Guard 定成**机制 / 授权**（D-196 收窄），拒绝即**短路**。而"劝"**不能短路**、**不是授权**。塞进 Guard 会让"授权"这个词失去意义 |
| **R17** | `09`（补具体类型） | `09` 是**开发期** trace 契约，§三 明确「不进玩家构建」、§六 标准 5「玩家模式该代码路径关闭」。而 R17 的价值恰恰在**玩家侧**（`09` §一：「玩家报 NPC 说了句怪话，你连当时模型看到了什么都拿不到」）。**两份文档对"进不进玩家构建"给了相反答案** |
| **R18** | `24` §8.2.1「`ITool` 的结果约定」 | 写成"工具的约定"等于**让每个 mod 自己写**——那就没人写。截断只能落**框架内置的 `AfterToolCall`** |

**第四条是新的**（判定表没提）：R18b 的 artifacts 落 `<sessionRoot>/artifacts/`，会正面撞上 `28` 的**三档配额**（单文件 64KB / 总量 8MB / 条数 500）。一个 `grep` 结果约 32KB，几十次就爆总量。**artifacts 要不要独立配额，判定表没答。**

**还有一层**：这四个洞我们已经**各自设计过一半**，彼此不知道对方存在——所以 A5 不是"从零引入四个功能"，是**把四份半成品收成一份**：

| 洞 | 已经有的半成品 | 在哪 | 缺什么 |
|---|---|---|---|
| R17 | `request.sent` 事件已带 `contextDigest` / `toolsDigest` / `adapter`；`tool.result` 已带 `status`（三态）+ `code` | `09` §5.3 | `09` 是开发期 trace；**运行期 entry 的类型零形状** |
| R18a | `read` 2000 行/50KB 截断**且返回 `[truncated: 2000 of 12000 lines]`**（`28` 已记"否则模型以为读完了"这条教训）；`grep` 结果上限 100 条 | `28` §3.2 | 那是**工具自己截断**；框架级的"进上下文时有界"是零 |
| R18a | 失败码可以走 `Details.code`（零契约变更） | `oga/10` §3.4 | **本轮实测推翻了一半**——见 §2.1 |
| R17/R18 | `AppendEntry(customType, data)` + `custom` entry（**零新增 entry 类型**） | `20` §4.6 | `tool_pending` / `tool_dispatched` 已占两个 `customType`，新加的要登记（§八） |

---

## 一、四个洞在一次 run 流水线上的位置

**这四条不是四个独立功能，是同一条流水线上四个不同位置的洞。**

```
① 请求建立 ──► ② 工具执行前 ──► ③ 工具执行 ──► ④ 结果回来 ──► ⑤ 下一轮请求
     │              │                              │              │
   【R17】        【R16】                        【R18a】       【R18b】
  不知道模型      不知道模型                      不知道结果      截断之后
  看到了什么      在打转                          有多大          全文去哪
```

| 洞 | 位置 | 落点 | 用的 `Core` 钩子 |
|---|---|---|---|
| **R17** | ① 请求建立（装配完成、发请求前） | 框架内置的 `PrepareRequest` 层 | `PrepareRequest` |
| **R16** | ② 工具执行前（计数 / 终止）+ ⑤ 下一轮请求前（注入劝告） | 框架内置的 `BeforeToolCall` 层 + `PrepareRequest` 层 | **`BeforeToolCall` + `PrepareRequest` 两个协作** |
| **R18a** | ④ 结果回来 | 框架内置的 `AfterToolCall` 层（**在 mod 的 `OnAfterToolCall` 之后**） | `AfterToolCall` |
| **R18b** | ④ 结果回来（被 R18a 调） | `IArtifactStore`（框架内置实现，**不给注册面**） | 无（被 R18a 调） |

**四条都不改 `Core`**——`Core` 的 `AgentLoopConfig` 已经给了 `BeforeToolCall` / `AfterToolCall` / `PrepareRequest` 三个可注入成员。

---

## 二、先认三条代码硬约束（本轮实测，改变设计）

> **这一节是本文最重要的部分。** `oga/10` §3.4 判"失败码零契约变更"、我上一轮判"R16 插在 Guard 之后"——**两条都被 `Core` 的实际代码修正**。不先认这三条，后面每一条都会写错。

### 2.1 `Details.code` 只能覆盖"经过 `AfterToolCall`"的路径

`Core` 的 `ToolExecution.cs` 把一次工具调用分成**两个阶段**：

```
阶段一 · 预检（串行，foreach + await）
   取消探测 → 查工具 → PrepareArguments 垫片 → ValidateToolArguments 校验 → BeforeToolCall
        │
        ├─ 任一步失败 → PreparedCall.Blocked ──► 直接 emit ToolExecutionEnd，**不调 AfterToolCall**
        └─ 全过     → PreparedCall.Ready
                          │
阶段二 · 并发执行（Task.Run）  ──► ExecutePrepared ──► Finalize（**AfterToolCall 在这里**）
```

**`PreparedCall.Blocked` 的结果由 `Core` 构造**（`ToolExecution.cs:319-326`）：

```csharp
return new PreparedCall.Blocked(
    toolCall, AgentToolResult.FromError(reason) with { Terminate = terminate }, terminate);
```

而 `BeforeToolCallResult` 只有三个字段（`ToolCallHooks.cs:10`）：

```csharp
public sealed record BeforeToolCallResult(bool? Block = null, string? Reason = null, bool? Terminate = null);
```

**没有 `Details`。** `FromError(message, details: null)` → `Details = new JsonObject()`（空对象）。

**结论**：`tool_execution_denied` / `tool_not_found` / `tool_arguments_invalid` / `tool_run_inactive` 这四种失败，**R2 无权往 `Details` 里写任何东西**——`Core` 已经把结果造好了。

**能写 `Details.code` 的只有"经过 `AfterToolCall`"的三种**（`AfterToolCallResult` 有 `Details` 字段，`Finalize` 逐字段覆盖）：

| 失败码 | 怎么落 | 判定 |
|---|---|---|
| `tool_execution_failed` | **R2 的 `ITool → AgentTool` 适配器自己 catch**（不让异常冒到 `Core`），返回 `IsError=true` + `Details.code` | ✅ |
| `tool_result_invalid` | 框架闸门在 `AfterToolCall` 检查 `Content` 块类型（契约上只放 Text/Image） | ✅ |
| `tool_result_limit_exceeded` | 框架闸门截断时写 | ✅ |

**OGA 的 7 个失败码 → 我们能落 3 个。** 另外 4 个只有文本理由（已落盘在 `toolResult` entry 的 `Content` 里，可读、**不可统计**）。这是 `Core` 不改的代价，登记为待定 1。

> **为什么不走"落盘时补 `Details.code`"**：R2 是 entry 的写者，理论上可以在落 `toolResult` entry 时补一个 `details.code`。但那会让**落盘的 entry** 与 **`Core` 的 `ToolResultMessage`** 不一致（`ToolExecutionEnd` 事件里的 result 不带 code），为统计口径付这个代价不值。留作待定 1 的备选路径。

### 2.2 `Terminate` 是"全批一致才生效"

`ToolExecution.cs:472-473`：

```csharp
/// 批提前终止：所有终结结果均要求终止才生效。
private static bool ShouldTerminateBatch(IReadOnlyList<AgentToolCallOutcome> finalized)
    => finalized.Count > 0 && finalized.All(o => o.Result.Terminate);
```

**且 `finalized` 包含 Blocked 的 outcome**（阶段四 `finalized.Add(outcome)` 对所有槽位）。

**对 R16 的影响**：R16 在第 N 次返回 `Block + Terminate`，**只有当这一批所有调用都被 R16 终止时，本轮才终止**。一批 3 个调用、只有第 3 个被 R16 挡下 → `All()` 为 false → **本轮继续**。

**这不是缺陷，是更安全的语义**：不因为一条重复调用就把整轮（可能还有别的合法调用）砍掉。R16 的实际效果是"**这一条不执行 + 理由回给模型**"，模型看到 `Repeated identical call to gift_item 5 times.` 会改计划。

**必须认的账**：我们的 R16 终止**弱于** OGA 的 `terminated`（它真终止）。差距由"计数跨批累计 + 理由里的次数递增"补——下一批还是同一个 key，计数继续累加，理由变成 6 次、7 次。

### 2.3 `BeforeToolCall` 串行、`AfterToolCall` 并发

| 钩子 | 在哪 | 并发 |
|---|---|---|
| `BeforeToolCall` | 阶段一，`foreach` 里逐个 `await` | **串行** → R16 的计数器**不需要锁** |
| `AfterToolCall` | 阶段二，`Task.Run` 的 thunk 里 | **并发** → **`IArtifactStore` 必须线程安全**；`Details.code` 写各自的结果（无共享） |

**同一批的多个相同 `toolCall` 会逐个进 `BeforeToolCall`**（阶段一是 `foreach`）→ R16 的计数在同一批内能累加、终止能在同一批内生效。这条是"劝不到同一批"（§3.5）成立的前提。

---

## 三、R16 · 重复调用三档

### 3.1 病：合理重复 vs 模型循环

`oga/10` §1.1 的两个病**必须分开**：

| 病 | 表现 | 后果 |
|---|---|---|
| **A · 模型循环** | 它以为没成功，反复重试 | **玩家拿到 8 份当归**，或上下文被回执撑爆 |
| **B · 合理重复** | 它真的要给 3 份，但一次只给 1 份 | **不该拦** |

**"看到重复就拦"会误伤 B。** 所以是**先劝后停**：到 `advisoryThreshold` 注入一句"重新评估计划"，到 `terminationThreshold` 才终止。

### 3.2 落点：两个钩子协作（不是 Guard）

`oga/10` §1.4 已经指出"要两个钩子协作"：`beforeToolCall` 能阻断但**不能注入**，`transformContext` 能注入但**不知道工具调用发生了**。

我们的对应物：

| OGA | 我们 | 做什么 |
|---|---|---|
| `beforeToolCall` | **`Core.BeforeToolCall`（框架层）** | 计数 + 终止（`Block + Terminate`） |
| `transformContext` | **`Core.PrepareRequest`（框架层）** | 消费 `_advisoryPending` 标记，调 `InjectMessageAsync` 注入劝告 |

**为什么注入必须在 `PrepareRequest` 而不是 `BeforeToolCall` 里**：`custom_message` 投影成一条 `UserMessage`（`20` §6.4）。如果在 `BeforeToolCall` 里注入，entry 顺序会变成 `assistant(toolCalls) → user(advisory) → toolResult`——**user 夹在 assistant 的 `toolCalls` 与它的 `toolResult` 之间，破坏 provider 的消息序列约束**（tool_result 必须紧跟带 tool_use 的 assistant 消息）。

在 `PrepareRequest` 里注入，entry 顺序是 `assistant(toolCalls) → toolResults → custom_message(advisory)`，下一轮投影时序列合法。✅ **这正是 OGA 用 `transformContext` 的原因。**

### 3.3 策略接口（mod 声明，框架执行）

```csharp
public interface IExactToolRepeatPolicy
{
    int AdvisoryThreshold    { get; }   // 连续几次开始劝
    int TerminationThreshold { get; }   // 连续几次终止
    IReadOnlyCollection<string> ExemptToolNames { get; }   // 豁免名单
}
```

**三个成员，不多给**。特别是**不给 `AdvisoryText`**——文案是框架的（`29` §九「不为想象建抽象层」；没有第二个真实需求）。

**框架默认值**（mod 不注册策略时）：

| 项 | 默认 | 理由 |
|---|---|---|
| `AdvisoryThreshold` | **3** | 病 B（合理重复）通常 2–3 次；病 A（循环）5 次以上。3 开始劝能分开两者 |
| `TerminationThreshold` | **5** | 偏保守——宁可晚停，不要早停（早停会误伤 B） |
| `ExemptToolNames` | **`{ "read", "ls", "grep" }`** | 内置只读工具天然幂等，"再确认一下"是模型的正常行为，不该被劝 |

**注册面归属**：`RegisterExactToolRepeatPolicy(IExactToolRepeatPolicy policy)`——**进注册面，不进 options**（A-6「options 只放事实，策略放示例扩展」；阈值是策略不是事实）。

**至多一个**：注册两个抛 `InvalidOperationException`。理由：它只有一个消费者（框架的计数器），不像工具表可以多个；"两个策略谁生效"没有无需协商的答案。

> **P5.7 落点注（2026-12-16）**：默认值走 `RepeatGuard` 常量（`DefaultAdvisoryThreshold = 3` / `DefaultTerminationThreshold = 5` / `DefaultExemptToolNames = { read, ls, grep }`），**不建实现 `IExactToolRepeatPolicy` 的默认类** → `ContractShapeDebtTests.F2` 白名单不动（仍只 `DefaultCompactionStrategy`）。`RegisterExactToolRepeatPolicy` 落 `ExtensionRegistry`（第二个 → IOE）；`RepeatGuard` 构造可注入 `reportDiagnostic` / `canonicalize` 可选回调（依赖方向不认 `SessionFacts`）。

### 3.4 拦截顺序：R16 在 Guard **之前**（修正上一轮的说法）

> **修正记录**：上一轮（讲 A5 前因后果时）我说"R16 插在 Guard 之后、扩展之前"，理由是"策略不能绕过机制"。**这个顺序是错的**——R16 与 Guard **都是机制**，真正的分界线是"机制 vs 扩展拦截"；而 Guard 之后会让**被拒循环永远看不见**。

`35` §四 定的顺序改为：

```
Core.BeforeToolCall
   ├─ ① 框架内置：R16 重复调用检测（计数 + 终止）
   │      命中终止阈值 → Block + Terminate，理由回给模型；Guard 与扩展**都不被调用**
   ├─ ② 框架内置：IToolGuard 链（按注册顺序）
   │      任一返回非 null（拒绝）→ 短路，理由回给模型，扩展的 OnBeforeToolCall **不被调用**
   └─ ③ 扩展的 OnBeforeToolCall 链（按注册顺序）
          任一返回 Block → 短路
```

**为什么 R16 在 Guard 之前**（三条）：

| # | 理由 |
|---|---|
| 1 | **被拒循环会看不见**。Guard 拒绝 → `Core` 构造 `FromError(reason)` 落一条 `toolResult` entry → 模型可能用同样的参数重试 → Guard 再拒 → **每拒一次上下文多一条**。这正是病 A 的一种表现（"上下文被回执撑爆"），而 R16 在 Guard 之后**永远看不到它** |
| 2 | **两条都是机制**，顺序不违反 `PRINCIPLES` 的「机制保护 > 默认正确 > 意图声明」——那条原则约束的是"机制 vs 策略"，即 ①② vs ③ |
| 3 | **终止比"再拒绝一次"更符合语义**。已经循环 N 次了，"再拒绝一次"是无效动作；R16 先跑还省一次 Guard 调用 |

**成本**：一次规范化 + 一次字典查找，可忽略。

### 3.5 计数规则

| 项 | 规则 | 理由 |
|---|---|---|
| **key** | `(ToolName, CanonicalJson(args))` | "exact" 的含义：参数差一个字就不算重复。规范化规则见 §七 |
| **"连续"的判据** | **相邻两次 `toolCall` 的 key 相同**才累加；key 变化 → **全部清零** | 不是"某个 key 的历史总数"（那会误伤 B：隔了几轮再送一次礼不该被算成第 5 次） |
| **跨批** | **不重置**（清零只由 key 变化触发） | 循环常跨批（每批一次调用）；§2.2 已说明终止弱于 OGA，跨批累计是对冲 |
| **跨 run** | **每 run 开始时清零** | 循环检测的语义是"一次 run 内的打转"；一次 run = 多轮 turn，足够 |
| **被 Guard / 扩展拦下的** | 不计数（R16 在它们之前，拦下的调用 R16 已经计过了） | — |
| **持久化** | **零**（纯内存，`Dictionary<key, int>`） | 崩溃后重置是安全的（最坏多劝几次）；零落盘 = 删掉 R16 零残留（D-201） |

**advisory 的注入形态**（每轮最多一条）：

```csharp
await host.InjectMessageAsync(new InjectedMessage(
    Text:              "你在重复调用同一个工具（{tool}，参数完全相同，已连续 {n} 次）。请重新评估计划。",
    CustomType:        "tool_repeat_advisory",   // 框架保留（§八）
    Source:            "exact-tool-repeat",
    Display:           false,    // 模型看，玩家不看
    Summarizable:      false,    // 不能被摘要写成"它重复了"
    TriggerTurn:       false,    // 不叫醒模型——它本来就在跑
    ExcludeFromContext: false),  // 必须进上下文
    ct);
```

**七个字段全部有落点**（`19` v5.24 的 `InjectedMessage`）。

> **P5.7 落点注（2026-12-16）**：劝告在 `AgentLoop` 的 `PrepareRequest` 注入——`ExtensionRegistry.AppendInjectedMessageAsync` 写一条 `custom_message` entry（`customType = "tool_repeat_advisory"`、`Display=false`、`Summarizable=false`）并发 `EntryAppended(Kind=CustomMessage)` + `MessageInjected`，同时把同文本 `UserMessage` 追进**当次请求**的 `AgentContext`（不改 `State.Messages`）；每请求最多一条（`TryTakeAdvisory` 取走即清）。计数 3 与 4 都落在 `[advisory, termination)` → 各暂存一条：5 次同参调用产生**两条**劝告 entry（「已连续 3 次」与「已连续 4 次」各一条；spec §9.1 T27 已按此改口径）。豁免工具仍更新计数；`CanonicalJson.Serialize` 异常 → 不计数 + 诊断、不拦（fail-open）。

### 3.6 两条必须认的账

**① 劝不到同一批**。`_advisoryPending` 是 bool 标记，注入在 `PrepareRequest`（下一轮请求前）。模型在一个 assistant message 里带 3 个相同 `toolCall` 时，这一批会**全部执行完**（`BeforeToolCall` 逐个调，计数 1/2/3），劝在下一轮才进上下文。

**OGA 的 `transformContext` 也一样**——不是我们独有的缺陷。但**终止阈值必须能在同一批内生效**（`Block` 是 `BeforeToolCall` 立即返回，不依赖注入）——这正是"劝不能替代停"的原因。

**② 它和写保护防的不是同一件事**：

| | 写保护（`23` v2.15） | R16 |
|---|---|---|
| 防什么 | 崩溃后**恢复时**重放 | 模型**自己**在 run 内循环 |
| 触发时机 | 进程死掉后重开 | 运行中 |
| 判据 | entries 里的 `tool_pending` / `tool_dispatched` / `tool_result` | 内存计数器 |
| 动作 | 拒绝开始 / 隔离 / 裁决 | 劝 / 终止 |
| 落盘 | 两条 `custom` entry | **零** |

**后果相同（重复写世界），路径完全不同，两条机制不能互相替代。**

### 3.7 怎么删（D-201）

```
删 ExactToolRepeatGuard.cs
  + 去掉 AgentSession 里 BeforeToolCall / PrepareRequest 的两行注册
  + 去掉 RegisterExactToolRepeatPolicy（注册面 8 → 7）
  → 完全无影响（不产出 entry，不被任何东西依赖）
```

---

## 四、R17 · 上下文溯源

### 4.1 定位：不是"任何 agent 都需要"，是"上下文不可重建的场景需要"

`oga/10` §2.7 的定位修正必须带进来：

> **pi 的 session 是「对话记录」，不是「请求记录」。**
> **它能回答「发生了什么对话」，不能回答「模型当时看到了什么」。**

| | pi（coding） | 我们（游戏） |
|---|---|---|
| 上下文 | 文件内容 + 对话 | **游戏状态** + 对话 |
| 事后能重建吗 | ✅ **开发者能重读文件** | ❌ **状态已往前走，不可重建** |

**准确理由不是"所有 agent 都需要"，而是"我们的上下文不可重建"**——这也让"简化版"更有依据。

### 4.2 落点：框架内置的 `PrepareRequest` 层

`Core` 的 `PrepareRequestContext` 给了三样（`AgentLoopTypes.cs`）：

```csharp
public sealed record PrepareRequestContext(AgentContext Context, Model Model, ModelThinkingLevel ThinkingLevel);
public sealed record AgentContext { public required List<Message> Messages { get; init; }
                                   public IReadOnlyList<AgentTool>? Tools { get; init; } }
```

| 字段 | 从哪拿 |
|---|---|
| `ContextHash` | `Context.Messages` 里**全部 `role == system` 的消息**（`29` 的四段都在 system prompt 里） |
| `MessageCount` | `Context.Messages.Count` |
| `ToolsHash` | `Context.Tools`（名字 + 描述 + schema） |
| `ModelName` | `Model.Id`（物理模型） |
| `ParamsHash` | **R2 自己的 `GenerationParams` 状态**（`PrepareRequestContext` 不带 options，R2 自己持有） |

**顺序**：在扩展的 `OnThinkingLevelSelect` **之后**算（框架强制 `AgentRequestUpdate.Model` 与 `Context` 置 null，只放 `ThinkingLevel`，所以 update 不改 context——顺序其实无关，但写"之后"更安全）。

**为什么不用 `StreamFn`**：那是 OGA 的总装配点；我们的对应物是 `29` 的"每次请求前投影"，而投影之后、`Core` 发请求之前的唯一钩子就是 `PrepareRequest`。

### 4.3 五字段

```csharp
public sealed record ModelContextSnapshot
{
    public required string ContextHash  { get; init; }   // system prompt 规范化后的 SHA-256
    public required int    MessageCount { get; init; }   // 全部消息数（含历史）
    public required string ToolsHash    { get; init; }   // 工具集（名字 + 描述 + schema）的 SHA-256
    public required string ModelName    { get; init; }   // 物理模型 id
    public required string ParamsHash   { get; init; }   // 温度等请求参数的 SHA-256
}
```

**用哈希不存原文**——原文可能几十万 token，存不起；而哈希足够回答"两次是不是一样"。

**`ContextHash` 覆盖"整份 system prompt"而不是 `oga/10` 的"规范化后上下文"**——一处收窄，理由见 §4.4。

### 4.4 落盘条件与膨胀估算

**落盘条件**：与**上一条已落盘的** snapshot 相比，`ContextHash` / `ToolsHash` / `ModelName` / `ParamsHash` **四者任一变化** → 写一条；全相同 → 跳过。

**关键事实：锚点三（游戏状态暂停）→ 一次 run 内现场段不变 → `ContextHash` 在 run 内不变 → 每 run 约 1 条**（run 开始时现场变了 → 写；压缩后 system prompt 变 → 再写一条）。

**膨胀估算**（假设必须写清）：

| 项 | 值 |
|---|---|
| 单条大小 | **约 400 字节**（3 × 64 hex + 模型名 + entry 头部）——**与上下文大小无关** |
| 频率 | 每 run 1–2 条 |
| 假设 20 次 run/天（一个玩家和 NPC 的对话总量） | 20 × 365 × 400 B ≈ **2.9 MB/年** |
| 假设 600 次 run/天（60 个 session 各 10 次，高估） | 219,000 × 400 B ≈ **87 MB/年** ⚠️ |

**上界不在 R17 自己手里，在 run 数**。两条缓解：

1. **旧 snapshot 归入 `TODO #22` 热冷分离的归档候选**——它没有常驻消费者，只有排障时才查，是"可归档"类的典型。
2. **不进上下文**（`custom` entry 永不进上下文，零 token），所以它**只占磁盘，不占预算**。

> **不要为了压膨胀而把 `ContextHash` 收窄成"只覆盖稳定前缀（不含现场段）"**：现场段是"它为什么突然改口"最常见的原因，而 `oga/10` §2.1 的三个问题里第三个（"为什么两次回答不一样"）正需要它。收窄等于把 R17 的价值砍掉一半。

> **P5.8 落点记实（2026-12-16，`ContextSnapshotRecorder`）**：`RecordIfChangedAsync` 只在 `AgentLoop.PrepareRequestAsync`（R16 劝告 / `OnThinkingLevelSelect` 之后、构造 `AgentRequestUpdate` 之前，取 `finalContext = updatedContext ?? req.Context` 与 `req.Model`）每请求调一次；写 `custom("model_context_snapshot", { contextHash, messageCount, toolsHash, modelName, paramsHash })`，**不发 `EntryAppended`**。**落盘条件**：与内存里「上一条已落盘的 snapshot」比 `ContextHash` / `ToolsHash` / `ModelName` / `ParamsHash` 四字段（`Ordinal`），任一不同（或基线为空）才写；**`MessageCount` 只记录、不参与比较**。基线：构造后首次 `PrepareRequest` 从当前分支最后一条 `model_context_snapshot` 取（`Reseed`，解析失败当没有）；`NavigateTreeAsync` 后按新分支重取。哈希：`Hash(node) = 小写 hex(SHA-256(UTF8(CanonicalJson.Serialize(node))))`（手写 `"x2"` 循环，netstandard2.1 无 `Convert.ToHexString`）；`ContextHash` = `Messages` 里每条 `SystemMessage` 文本（`TextContent` 拼接）按顺序组成的数组；`ToolsHash` = 每条 `{ name, description, parameters }` 按 `Tools` 顺序（`parameters` null 显式写 null）；`ParamsHash` = `{ maxOutputTokens, temperature, topP, stop }` 四键恒显式（未设 null）取自 `ModelController.CurrentParams`。**写失败不阻断请求**：`AppendAsync` 抛 → 只记一条 `ReportDiagnostic("R17 上下文快照写入失败：<异常类型名>")`（不带正文），**不更新基线**（下次同四字段再试）。压缩 / 分支摘要的直连模型调用不走 `PrepareRequest`，不写 snapshot。

### 4.5 读路径（`custom` 默认不返回）

`20` §8 的表写 `custom` → **原料 ❌**「只有它的扩展能读」，但 `19` 的 `GetRecentEntries(max, kinds)` 默认 `kinds = null`（全部）——**两处口径不一致**。本文定死：

> **`custom` entry 在读面上默认不返回**（`kinds = null` 不含 `Custom`）；**显式传 `kinds` 含 `EntryKind.Custom` 时返回**。

理由：`custom` 是扩展的抽屉，默认暴露给所有人既吵又越界；而 R17 需要一条读路径。

| 谁要读 | 怎么读 |
|---|---|
| mod / 排障 | `GetRecentEntries(max, new[]{ EntryKind.Custom })` → 按 `customType == "model_context_snapshot"` 过滤 |
| 运维一条命令 | `BuildDiagnosticsAsync()` 的 `Diagnostics.RecentContextSnapshots`（**最多 5 条**，只有哈希 + 计数 + 模型名，不含原文） |
| 玩家 UI | **不读**（玩家不看哈希） |

> **P5.8 落点记实（2026-12-16）**：① `Diagnostics.RecentContextSnapshots` 由 `DiagnosticsBuilder.BuildAsync` 填 `ContextSnapshotRecorder.ReadRecent(facts, 5)`——取**当前分支**最近 5 条原始 `model_context_snapshot` custom entry（`GetCustomEntries(CustomType, 5)`，旧→新），只映射五字段（`ContextHash` / `MessageCount` / `ToolsHash` / `ModelName` / `ParamsHash`）——**不含上下文原文**；窗口里混着坏数据则解析跳过（条数少于 5，不向后补）。② `GetRecentEntries(max, new[]{ EntryKind.Custom })` 读路径照旧（`kinds` 显式含 `Custom` 才返回 custom；`custom` 不进默认列表）；`GetCustomEntries("model_context_snapshot", n)` 也能读（当前分支、旧→新、坏数据跳过）。③ `Diagnostics.LogTail` 本期恒空数组（trace 管线归 P6）。

### 4.6 与 `09` 的关系：同一套规范化，两种用途

| | `09` 的 trace | R17 的 snapshot |
|---|---|---|
| **进玩家构建** | ❌ 不进（`09` §三） | ✅ **进** |
| 内容 | 完整请求体哈希 + 增量 + 8 类 token 拆分 | 五字段（三个哈希 + 计数 + 模型名） |
| 频率 | 每请求一条 | 稳定前缀变化时一条 |
| 消费者 | 开发者工作台（重放 / 对照 / 反事实） | 诊断 / 排障 / mod 自查 |
| **规范化规则** | ✅ **同一套**（§七） | ✅ **同一套**（§七） |

**`09` §十二-2 把 `contextDigest` 的规范化规则标成"唯一阻塞项"**——R17 的三个哈希用的是同一套规则，所以本文 §七 把它**提前定了**（纯规范、不依赖实现）。

**注意两个哈希覆盖范围不同**：`09` 的 `contextDigest` 覆盖**完整请求体**（system + tools + messages，每轮都变）；R17 的 `ContextHash` 只覆盖 **system prompt**（run 内不变）。用途不同，不要混。

### 4.7 怎么删（D-201）

```
删 ContextProvenance.cs + 不调 AppendEntry("model_context_snapshot")
  → 完全无影响（custom entry 不进上下文，没有消费者）
  → 已落盘的旧 entry 留在文件里（append-only，不清理；它们本来就不进上下文）
```

---

## 五、R18a · 结果有界 + 失败码

### 5.1 病：一个 `grep` 就能吃掉一半预算

```
模型：grep("药材", "/work/")
  → 返回 100 条匹配，约 8000 token
  → 全文进上下文
  → 一次吃掉 57% 的预算（预算 14K）
```

**`29` 的洞**：它的四段配额（persona 15% / lore 30% / 技能目录 10% / 现场 20% / 历史 25%）**不覆盖历史里的 `toolResult`**——历史只拿"倒推剩下的"，**没有单项上界**。所以一条工具结果可以吃满整个历史预算。

### 5.2 落点：框架闸门在 mod 的 `OnAfterToolCall` **之后**

```
Core.AfterToolCall（R2 接线的单个 delegate）
   ├─ ① 扩展的 OnAfterToolCall 链（接力改写，按注册顺序）
   └─ ② 框架内置闸门：有界化 + 失败码
```

**为什么闸门在最后**：mod 的改写是"业务加工"，框架的截断是"预算闸门"。闸门必须在最后——否则 mod 把 `Content` 换成一个更大的东西，闸门就形同虚设。

> **P5.6 落点注（2026-12-15，D-319）**：**P5.6 = 闸门本体 `ToolResultGate`；P5.7 = 扩展链 + `tool_result_invalid`**。P5.6 在 `AgentLoopConfig.AfterToolCall` 先挂**单一 delegate**（`ToolResultGate.Apply`：16 KB = 16384 bytes，按 `TextContent` 块边界切、单块按 UTF-8 字符边界截、保留块 + 指路块 + `Details.code = tool_result_limit_exceeded` + 截断版落 entry）；P5.7 把同一 delegate 换成「扩展 `OnAfterToolCall` 链 → `ToolResultGate.Apply`」——**闸门代码不动**。只挂模型发起的顶层工具调用（`ToolRegistry.RunToolAsync` / 嵌套调用不进上下文、不挂闸门）。
>
> **P5.7 落地注（2026-12-16）**：**完成：链 → 闸门**——`AgentLoopConfig.AfterToolCall` 换成 `ResultGate.RunAsync(ctx, extensionRegistry, ct)`：先按注册序跑 `OnAfterToolCall` 快照链（改写型接力、Core `Finalize` 同款 patch 语义、异常跳过 + 诊断），再把结果交 `ToolResultGate.Apply`；未改任何东西回 `null`，改过则回完整终态 patch。闸门只加了 `tool_result_invalid` 第一步。

**为什么不是"工具自己截断"**：`28` 的 `read` / `grep` 已经在自己截断了，但那是**工具语义**（保护工具自己的内存 / IO / 渲染），不是**预算语义**。而且 `28` 的 `read` 截断线是 50KB ≈ 12.5K token，**本身就超预算**。

### 5.3 两个截断线不是同一个东西（最容易搞错的一处）

| | `28` 的工具自截断 | 框架闸门 |
|---|---|---|
| 回答 | "这个工具一次最多给多少" | "一条结果最多占多少**上下文**" |
| 保护 | 工具自己（内存 / IO / 渲染） | token 预算 |
| 数值 | `read` 2000 行 / 50KB；`grep` 100 条 | **单条 `Content` 文本 ≤ 16 KB** |
| 顺序 | 先 | 后 |

**不要把两个数对齐**——它们是同一件事的两个投影，职责不同。

**16 KB 的推导**（本轮定的默认值，**待实测**）：≈ 4000 token。典型总预算 14K–32K 时，一条结果最多占 12%–28%；保留 `read` 的实用价值（16KB ≈ 400 行中文，够读一个技能文件）。

**框架常量，不可调**（`29` §九「不给配额策略接口」；A-6「options 只放事实」）。mod 嫌小就自己分页（工具自己的事）。

**冲突登记**：`28` 的 `read` 50KB 结果会被框架再截到 16KB 并落 artifact + 指路。**这不是 bug**——`read` 支持 `offset` / `limit` 分段读，指路文案会告诉模型。

### 5.4 截断形态

**三条硬规则**：

| # | 规则 | 理由 |
|---|---|---|
| 1 | **只改 `Content`，不改 `Details` / `StructuredContent`** | `Content` 给模型（要省），`Details` 给 UI（要全），`StructuredContent` 给程序 |
| 2 | **截断必须带"指路"** | `28` 已经记过这条教训——否则模型以为"只有这 3 条" |
| 3 | **全文落 artifact** | 可追溯 + 模型需要时能再取（§六） |

**截断后的 `Content`** = 保留的前 16 KB（**按 `TextContent` 块边界切，不切半个块**）+ 一条指路：

```
[truncated: 48,312 bytes total; first 16,384 bytes shown.
 Full result stored as artifact art_9f2c1a3b…; read it with read(path="artifact://art_9f2c1a3b…")
 or narrow the query.]
```

**`IsError` 不变**（截断不是失败）；`Details.code = "tool_result_limit_exceeded"`（可统计、可判断"该换更窄的查询"）。

### 5.5 失败码：7 → 3（§2.1 的结论）

| 码 | 怎么落 | 能不能重试 |
|---|---|---|
| `tool_execution_failed` | **R2 的适配器自己 catch**（不让异常冒到 `Core`），返回 `IsError=true` + `Details.code` | 🟡 看异常 |
| `tool_result_invalid` | 框架闸门检查 `Content` 块类型（契约上只放 Text/Image） | ❌ |
| `tool_result_limit_exceeded` | 框架闸门截断时写 | ✅ 换窄查询 / 读 artifact |

**OGA 的另外 4 个（`tool_execution_denied` / `tool_not_found` / `tool_arguments_invalid` / `tool_run_inactive`）落不了**——`Core` 在预检阶段就构造好结果，R2 无权写 `Details`（§2.1）。它们只有文本理由（已落盘在 `toolResult` entry 的 `Content` 里，**可读、不可统计**）。

**`tool_policy_changed` 不需要**（没有 `policyRevision`，锚点三）。

> **P5.6 落点注（2026-12-15）**：`tool_result_limit_exceeded` 已随 `ToolResultGate` 在 P5.6 落地（`Details.code` 写 `ToolFailureCode.tool_result_limit_exceeded`，`IsError` 不变，原有 `Details` 字段深拷贝保留）；**`tool_result_invalid`（`Content` 块类型检查）归 P5.7**——与扩展链一起落，三码的第三个。
>
> **P5.7 落地注（2026-12-16）**：`tool_result_invalid` 已落 `ToolResultGate.Apply` 第一步——`Content` 块只许 `TextContent` / `ImageContent`（其余块含 `null` 元素 → invalid）→ 单一 `TextContent`（逐字 `"Tool result contains unsupported content blocks: only text and image are allowed."`）+ `IsError = true` + `Details` 深拷贝写 `code = tool_result_invalid`（原不是 `JsonObject` 则新建只带 `code`）；**invalid 先于 16 KB 截断**（不落 artifact）。合法块仍走原截断逻辑（一个字不改）。

**`Details.code` 的所有权归框架**：mod 要自定义分类用 `Details.modCode` 或自己的键。理由：`code` 是跨 mod 的统计口径，允许多人写就没有口径。

**`Details` 本身不进闸门**：`Details` 的消费者是 mod 自己的 UI，框架不知道它的形状。mod 自律保持小（UI 细节不是全文）。登记为待定 3。

### 5.6 entry 存截断版 + 指针

**岔口决定**：`toolResult` entry 里存**截断版 `Content` + artifact 指针**，不存全文。

| | 存截断版 + 指针 | 存全文、投影时截断 |
|---|---|---|
| session 体积 | ✅ 只多一个 id | ❌ 一个 `grep` 8000 token，几十次就几百 MB |
| `15` 的"权威是 entries" | ✅ 仍成立——**对话事实**的权威在 entries | ✅ |
| 恢复 / 重放 | ✅ 模型当时看到的就是截断版，重放一致 | ✅ |
| 全文可查 | ✅ 走 artifact | ✅ |

**判据**：`15` 的"权威是 entries"指的是**对话事实**的权威。工具结果的全文是**派生物**，它有独立权威（artifacts），不该挤进 entries。**两类真值各有各的主人，不是"两处真值"**——因为它们回答的是不同问题（"模型当时看到了什么" vs "这个工具当时返回了什么"）。

### 5.7 怎么删（D-201）

```
删 ToolResultBudget.cs + 去掉 AfterToolCall 的一行注册
  → AgentToolResult 恢复原样（一个字段都没改）
  → 但 artifacts/ 里已存的旧数据不会自动清（要单独清，见 §6.5）
```

---

## 六、R18b · artifacts

### 6.1 `IArtifactStore` 形状

```csharp
public interface IArtifactStore
{
    // 存：返回稳定 ID（= 内容 SHA-256 前 16 位 hex）
    string Store(IReadOnlyList<ContentBlock> content, string toolName);

    // 读：有界 + 流式（不整文件读进内存）
    IAsyncEnumerable<string> ReadAsync(string artifactId, int offset, int limit, CancellationToken ct);

    // 元数据
    ArtifactMeta? TryGetMeta(string artifactId);
}

public sealed record ArtifactMeta(
    string ArtifactId,
    long   Bytes,
    long   CreatedAtUtcTicks,
    long   LastReadAtUtcTicks,
    string ToolName);
```

**四条硬规则**：

| # | 规则 | 理由 |
|---|---|---|
| 1 | **内容哈希做 ID** | 同一内容存两次不重复（天然幂等）。元数据**以第一次为准**（第二次的 `ToolName` 不覆盖） |
| 2 | **只存文本**（`TextContent`） | `ImageContent` 已经是 base64 且有 5MB provider 限制（`28`）；图片不进 artifact |
| 3 | **有界流式读** | `oga/10` §4.1 的 "bounded stream-isolated reads"——读一个大文件不影响别的 |
| 4 | **线程安全** | `AfterToolCall` 在并发 thunk 里跑（§2.3） |

**不给注册面**（框架内置实现）：它是框架闸门的配套，mod 不需要替换（`29` §九「不为想象建抽象层」）。

> **P5.6 落点注（2026-12-15，D-320）**：**`IArtifactStore` 的 3 成员实现归 P5.6**——`Host/Assembly/ArtifactStore.cs`（内容 SHA-256 前 16 位小写 hex 做 id；只存文本；配额 1 MB / 32 MB / 200；淘汰按 `(LastReadAtUtcTicks, CreatedAtUtcTicks, 插入序号)` 升序删到 80% 水位并连盘上文件一起删；**meta 仅内存**——重启后 `TryGetMeta` 对旧 id 返 null，`ReadAsync` 仍可读）。目录 = `facts.Store?.Location` 去 `.jsonl` + `.artifacts/`（`Location == null` → 内存 store）。**`read(artifact://<id>)` 分支仍归 P6.1**（`39` §三之三 结转）。

### 6.2 目录

```
root/sessions/World_<worldId>/
    ├── chat_npc_123.jsonl
    └── chat_npc_123.artifacts/          ← 与 jsonl 同级，命名对应
        └── 9f2c1a3b7e4d0a52.txt
```

**为什么与 jsonl 同级而不是 `World_<id>/artifacts/`**：删 session 时一并删；命名对应关系一眼可见。

**`20` §13.5 的"目录里只有 jsonl"要补一句**：artifacts 是**派生物**不是元数据文件（`manifest` / `names` / `anchors` 那三个被砍是因为**没有消费者**，artifacts 有）。

**不进 `ExportJsonlAsync`**（Admin）：它导出的是**对话**；artifacts 是工具结果的全文派生物，导出对话时不该带上（否则导出的文件不可重放）。

### 6.3 独立配额 + 淘汰（岔口决定）

**独立配额**，不受 `28` 的三档（64KB / 8MB / 500）约束——一个 `grep` 结果约 32KB，几十次就爆 `28` 的 8MB 总量。

| 档 | 值 | 理由 |
|---|---|---|
| 单 artifact | **1 MB** | 一次 `grep` 全文的量级。超过说明工具本身有问题 → 截断到 1MB 并在指路里说明 |
| 单 session 总量 | **32 MB** | 约 32 个满额 artifact |
| 单 session 条数 | **200** | 防"一万个小 artifact" |

**淘汰策略**：超总量时按 `LastReadAtUtcTicks` **升序**（最久没读的先删），删到低于 80% 水位。

**判据**：artifact 的价值是"模型 / 玩家还会去读"，久没读的就是死数据。

**删 artifact 不影响 entries**：entry 里只有指针。指针会悬空 → `TryGetMeta` 返回 null → 读时报"artifact 已淘汰"。**可接受**——entry 里的截断版仍在，对话事实完整。

**检查时机**：写入前检查 + session 冷存（Cold）时检查一次。**不搞后台定时器**（无必要；与 `TODO #22` 的热冷分离同一类问题）。

### 6.4 模型怎么读：`read` 的 `artifact://` 分支

**这是判定表没提的一个真缺口**：指路文案说"read the artifact"，但模型没有入口。

三个选项：

| 选项 | 代价 |
|---|---|
| 新增内置工具 `read_artifact` | `28` 的 5 工具变 6（与 `16` 的"6 工具含 edit"、现在又变 6——容易混） |
| 把 artifacts 挂进虚拟根 | `28` 的三段根（`skills`/`lore`/`work`）变四段；且 mod 能写 artifact（它是框架产物） |
| **`read` 认 `artifact://<id>` 协议** | ✅ **零新增工具、不污染虚拟根、mod 无写权限**；`read` 多一条路径解析分支 |

**选第三个**。`28` §三 的 `read` 路径校验补一条：`path` 以 `artifact://` 开头 → 走 `IArtifactStore.ReadAsync`，`offset` / `limit` 照常，**只读**。

### 6.5 怎么删（D-201）

```
删 ArtifactsStore.cs
  + R18a 的截断改成"只截断不落盘"（指路文案去掉 artifact 那句）
  + 去掉 read 的 artifact:// 分支
  → artifacts/ 目录可以整个删掉
  → ⚠️ 已存的旧数据不会自动清（oga/10 §3.5 提醒过）——删功能时要单独清目录
```

---

## 七、规范化规则收成一条（canonical JSON）

**三个用途必须共用一套规则**，否则会出现"同一份参数算两次不同"：

| 用途 | 谁 | 现状 |
|---|---|---|
| R16 的 key（运行时判等） | §3.5 | 零 |
| R17 的三个哈希（`ContextHash` / `ToolsHash` / `ParamsHash`） | §4.3 | 零 |
| `09` 的 `contextDigest`（开发期自检） | `09` §5.4 | **标为"唯一阻塞项"**（`09` §十二-2） |

**规则八条**（纯规范，不依赖实现，现在就能定）：

| # | 规则 |
|---|---|
| 1 | **键名按 `StringComparer.Ordinal` 排序**（不按 culture） |
| 2 | **紧凑**：无空白、无缩进 |
| 3 | **UTF-8 无 BOM** |
| 4 | **数组顺序保留**（数组是有序的，**不排序**） |
| 5 | **数字**：整数原样；浮点用 `R`（最短往返，.NET Core 3.0+ 的默认行为）；`NaN` / `Infinity` 写成字符串 `"NaN"` / `"Infinity"`（JSON 不支持） |
| 6 | **`null` 与"键缺失"不同**：缺失的键不输出，`null` 输出 `null`。**R16 的 key 判等依赖这条**——`{a:1}` 与 `{a:1,b:null}` 不该算重复 |
| 7 | **字符串**：按 JSON 最小转义（`JsonWriterOptions{ Indented = false }` 默认），**不额外规范化 Unicode** |
| 8 | **哈希**：SHA-256，输出**小写 hex** |

**A1 删掉的 `ArgsHash` 不受影响**：那个哈希是"存起来恢复时比对"，A1 已判"存 `args` 原文更好"（恢复时能看到参数本身）。**R16 的规范化是"运行时判等"，用途不同——不能因为 A1 删了哈希就说 R16 不需要规范化。**

**`09` §十二-2 的阻塞项因此提前解除**（本文 §七 就是它的答案）。

---

## 八、`customType` 登记表（框架保留）

**零新增 entry 类型**（`20` §5：一种都不加）。但 `custom` / `custom_message` 的 `customType` 是**共享命名空间**，必须登记，否则 mod 会撞名。

| # | entry | `customType` | 谁写 | 干什么 | 出处 |
|---|---|---|---|---|---|
| 1 | `custom` | `tool_pending` | 框架（工具执行前自动） | 工具意图（最终参数原文 + `inputId`） | `20` §4.6 / A1 |
| 2 | `custom` | `tool_dispatched` | 框架（派发前自动） | "我发出去了"标记 | `20` §4.6 / A1 |
| 3 | `custom` | `tool_quarantine` | 框架（对账 `Unknown` 时） | 隔离区，等人裁决 | `23` §七 / A1 |
| 4 | `custom` | **`model_context_snapshot`** | 框架（`PrepareRequest`） | R17 上下文溯源 | 本文 §四 |
| 5 | `custom_message` | **`tool_repeat_advisory`** | 框架（`PrepareRequest`） | R16 的"劝" | 本文 §3.5 |

**命名空间约定（一条判据）**：

> **带 `.` 的是 mod 的（`<modid>.<name>`），不带 `.` 的是框架保留的。**

mod 要写自己的 `customType`，必须带点（如 `yaolao.state-delta`——`26` 的示例已经是这个形状）。

**六个都"不进上下文"或"只进上下文一次"**：`custom` 永不进上下文（零 token）；`tool_repeat_advisory` 进上下文但 `Summarizable = false`（不进摘要）。

> **P5.8 写者记实（2026-12-16）**：五个保留 `customType` **全部已有写者**——`tool_pending` / `tool_dispatched` / `tool_quarantine` → `Quarantine`（写保护链，P5.8）；`model_context_snapshot` → `ContextSnapshotRecorder`（R17，P5.8）；`tool_repeat_advisory` → `ExtensionRegistry.AppendInjectedMessageAsync`（R16，P5.7）。`todo` #36 关（`Diagnostics` 8 字段）。

---

## 九、落点对照表（判定表写错的三处 → 改后）

| 需求 | `oga/90` / `jianghu/90` 写的落点 | **改后** | 为什么改 |
|---|---|---|---|
| **R16** | `24` §8.3.1（`IToolGuard` 扩成三档）+ `21`（新增事件） | **`35` §四 拦截顺序**（R16 在 Guard 之前）+ `RegisterExactToolRepeatPolicy`（注册面）+ `PrepareRequest` 注入 | Guard 是**授权**（D-196 收窄），拒绝即短路；"劝"不能短路、不是授权。**不新增事件**（R16 不产出 entry，不需要通知） |
| **R17** | `09`（补具体类型）+ `20` §4.6 | **`36` §四**（`ModelContextSnapshot`）+ `custom` entry `model_context_snapshot` + `Diagnostics.RecentContextSnapshots` | `09` 是**开发期**、不进玩家构建；R17 的价值在**玩家侧**。两者只共用规范化规则（§七） |
| **R18** | `24` §8.2.1（`ITool` 的结果约定）+ `28`（截断补指路） | **框架内置 `AfterToolCall` 闸门**（在 mod 之后）+ R2 适配器 catch + `28` 的 `read` 补 `artifact://` | 写成"工具的约定"= 让每个 mod 自己写 = 没人写。**`AgentToolResult` 一个字段都不改** |
| **R18b** | `packages/artifacts`（照搬） | **`36` §六**：`IArtifactStore` + `<key>.artifacts/` + **独立配额**（1MB / 32MB / 200） | 判定表没答配额；照 `28` 的三档会几十次就爆 |

---

## 十、可拆性总表（D-201）

| 需求 | 依赖谁 | 被谁依赖 | 怎么删 | 残留 |
|---|---|---|---|---|
| **R16** | `Core.BeforeToolCall` + `Core.PrepareRequest`（已有，不改） | 无（纯旁路） | 删 `ExactToolRepeatGuard.cs` + 两行注册 + `RegisterExactToolRepeatPolicy` | **零**（不落盘） |
| **R17** | `Core.PrepareRequest` + `AppendEntry`（已有） | `Diagnostics`（可选字段） | 删 `ContextProvenance.cs` + 不调 `AppendEntry` | 旧 `custom` entry 留在文件里（不进上下文，无害） |
| **R18a** | `Core.AfterToolCall` + `AgentToolResult`（已有，**不改**） | R18b（可选：截断要有去处） | 删 `ToolResultBudget.cs` + 一行注册 | 已截断的旧 entry 保持截断（对话事实不变） |
| **R18b** | 被 R18a 调 | 无 | 删 `ArtifactsStore.cs` + R18a 改"只截断不落盘" + 去掉 `read` 的 `artifact://` | ⚠️ **`artifacts/` 目录要单独清**（`oga/10` §3.5） |

**四条都是"一个文件 + 一行注册"**，符合 D-201。

---

## 十一、计数影响

| 项 | 变化 | 说明 |
|---|---|---|
| **注册面** | 7 → **8** | +`RegisterExactToolRepeatPolicy` |
| **`IExtensionHost` 成员** | 18 → **19** | 8 注册 + 1 订阅 + 6 拦截 + 3 原语 + 1 只读 |
| **55 个对外成员** | **不变** | 注册面**不在** 55 里——`19` 的三面（Read 23 / Control 22 / Admin 9）没有 `Register*` |
| **事件** | **24 不变** | R16 不发事件（它不产出 entry）；R17 走 `AppendEntry` 不发 `EntryAppended`（`21` §九） |
| **entry 类型** | **11 不变** | 零新增；只新增两个 `customType` 登记（§八） |
| **`Core` / `Ai`** | **零改动** | 四条全在 R2 |

> **顺带修正 `35` §7.3 的一处口径**：它写"§六 的 7 个 `Register*` 仍是 `AgentSession` 的成员"——`19` 的三面里**没有** `Register*`，它们只在 `IExtensionHost` 上。已在 `35` 改正（否则加第 8 个注册面时会被误算进 54）。

---

## 十二、待定

| # | 事项 | 归属 | 说明 |
|---|---|---|---|
| 1 | **被 `Core` 预检拒绝的四种失败要不要机器码** | `36` / R2 | `tool_execution_denied` / `tool_not_found` / `tool_arguments_invalid` / `tool_run_inactive` 现在只有文本理由（§2.1）。备选：R2 落 `toolResult` entry 时补 `details.code`（一处改动，不改 `Core`）；或按 `Core` 的固定文案细分（耦合文案，脆弱）。**先不做**——等统计需求真实出现 |
| 2 | **16 KB 的单条上限要不要调** | `36` / 实测 | 本轮按"典型总预算 14K–32K"推的默认值。**要实测江湖有灵 61 个工具的典型结果大小** |
| 3 | **`Details` 要不要第二道闸** | `36` | `Details` 不进闸门（mod 自律）。若某个 mod 的 `Details` 很大，session 仍会涨 |
| 4 | **R16 的 3 / 5 阈值** | `36` / 实测 | 默认值按"病 B 通常 2–3 次、病 A 5+ 次"推的。**要实测** |
| 5 | **`ContextHash` 要不要含现场段** | `36` | 本文判"要"（§4.4）——它是"它为什么突然改口"最常见的原因。代价是每 run 写一条 |
| 6 | **artifacts 的 1MB / 32MB / 200** | `36` / 实测 | 独立配额的初值。淘汰策略（按最后读取时间）是定的，数值待实测 |
| 7 | **R17 的 snapshot 要不要进 `TODO #22` 的归档** | `TODO #22` | 旧 snapshot 无常驻消费者，是"可归档"类的典型（§4.4） |
| 8 | **`Diagnostics.RecentContextSnapshots` 的字段** | `24-b` | `Diagnostics` 本身零形状（`24` §八 第 3 类）。本文只规定"最多 5 条、只含哈希 + 计数 + 模型名" |

---

## 十三、一句话

> **这四条不是四个功能，是同一条流水线上的四个洞：请求建立时不知道模型看到了什么（R17）、工具执行前不知道模型在打转（R16）、结果回来时不知道它有多大（R18a）、截断之后不知道全文去哪（R18b）。**
>
> **它们能成立，靠的不是新机制，是 `Core` 早就给好的三个钩子——OGA 用同一套钩子做到了，所以钩子够用。**
>
> **但 `Core` 不改是有代价的：失败码 7 → 3（预检阶段的四种写不进 `Details`），终止弱于 OGA（全批一致才生效），劝告晚一轮（注入在下一轮请求前）。三条都认账，都写进文档。**
