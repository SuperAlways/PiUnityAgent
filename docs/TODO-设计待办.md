# TODO · 设计期待办（谁负责什么）

> **用途**：把“这次不讨论”的东西挂起来，并指明**归属文档**。没有归属的，写“待定”，不许沉默。
> **规则**：每完成一份文档，回来把对应行的状态改掉；新增待办必须同时填“归属”。
> **状态**：v2.4（2026-12-12 修 `#11` 状态矛盾）。**本次改动**：`#11` 从「🔴 带 bug」改为「✅ 已修 `5ce0ceb`」（核实：`AbortedCall` 在 `ToolExecution.cs` 出现 3 处，两个 `break` 已删）；同时修掉 `#11`/`#12` 挤在同一行的表格格式错误；§1.4 从「将来照此改」改为「已实施，留档」。v2.3（2026-12-05 关账 #18/#20）。

---

## 一、挂起（按依赖排序）

### 1.1 未完成（真账）

| # | 事项 | 归属 | 状态 |
|---|---|---|---|
| ~~**11**~~ | ~~**`Core` 的 abort 漏 `tool_result`**~~ | `23` §6.1 + `Core` 代码 | ✅ **已修 `5ce0ceb`**（2026-12-07 核实） |
| **12** | **参照版本落后**：本地 pi 停在 `v1.5.0`，上游已 `v1.8.0`（3581 提交）；Pi.NET 上游已对齐 v1.8.0，本地停在 11-05 | 本文 §1.3 | 🟠 已建本地分支 |
| **13** | **`agent-session.ts` 的 351 行改动未逐块审**（4479 → 4616 行，30 余处小改）。已确认**公开成员无增删、事件类型逐字相同**，但内部行为改动未逐条看 | `19` / `21` | 🟡 已核接口，未核行为 |
| **14** | **`24` §九-3 已判**：`ReloadAsync` 后**不发事件**（pi 没有 `resources_reloaded`；它做的是重发 `session_start`，而我们的 Reload 不动扩展，语义更窄）→ 让 UI 自己重拉 | `24` §九 | ✅ 已判（不发） |
| **15** | **`24-b` DTO 细节**：24 事件 payload + 11 种 entry 字段 + ~20 只读 DTO + ~14 入参 + 8 实现面接口 + 4 窄接口，约 80 个类型 | `24` | ⬜ 未写 |
| **16** | `18` **四项类型成员**：`ISessionStore` / `IToolGuard` / `IResourceSource` / `IExtension` 只给了名字。**进展**：`IResourceSource` 的形状已定（[`29` §七](29-上下文装配与按需加载.md)：只有 `IReadOnlyList<ResourceRoot> Roots`，`ResourceRoot(Prefix, Directory)`），待进 `24-b` 定稿；其余三项仍只有名字 | `24-b` | 🟡 1/4 有形状 |
| **17** | **`27` §4.4 失效条件**：`Runtime` 写完后回看 R2/R3 这条线有没拦住过真实改动；一次都没有就合并成两层 | `27` / 实现期 | ⬜ 实现期才验 |
| **19** | **`ErrorMessage` 无上界**（`AnthropicMessages.cs:266` 的 `$"{StatusCode}: {errorBody}"` 全文进消息，无截断）。**已核：目前没有任何 UI 消费方**——`AgentState.ErrorMessage`（`AgentState.cs:135`）被写入，但读它的只有测试；UI 还不存在（Runtime 0 个 `.cs`）。所以"截不截断"**现在没有依据可判**。Pi.NET 的做法：只在 Mistral 处截 4000（`MaxMistralErrorBodyChars`）、遥测截 500。**⚠️ 触发条件：`20` §7 的 UI 投影定稿时一起定**——那时才知道 UI 会不会渲染它、渲染成什么 | `Ai` / `20` §7 | ⬜ **等 UI 投影，不阻塞当前**
| **21** | **`PORTING.md` §3 有 3 条既有的假 🟡**（`AgentSession.cs` / `ExtensionLoader.cs` / `PackageManager.cs` 均不存在），不在 Task 3 处理的 18 条 ⬜ 内。同类问题：**状态列与「我们的文件」列都需按代码重核**，不只是 ⬜ 行 | `PORTING.md` | ⬜ 文档欠账 |
| **22** | **session 无轮转**：`08` §七之一 要求"超限轮转或拒绝"，但 `20` 没有轮转设计，单文件可无限增长（估算 15–58 MB/年，极端挂机会到几百 MB）。**2026-12-06 更新**：`docs/jianghu/14-L4-2` 给出了更好的方案——**热冷分离**：主文件只留近期（有上界），被摘要覆盖的原文移到 `*.archive.jsonl`（只追加、不可变），**先写归档并校验成功，才允许从主文件删除**；`GetHistoryAsync` 分页先读主文件、读完再读归档。比"按大小轮转"语义更干净（移走的都是"已有摘要替代"的）。**倾向改为这个方案**，但仍待 Runtime 阶段验证。**要做的**：`GetHealthAsync` 在单文件 > 64 MB 时报一条 warn | `20` / Runtime | ⬜ 待 Runtime |

### 1.2 已清（原 v2.0 的 10 条 + 关账的 #18/#20）

| # | 原事项 | 现在在哪 |
|---|---|---|
| ~~1–3b~~ | `InjectMessage` 不在 ctx / `InjectedMessage` 缺字段 / `IExtensionApi` 无定义 / `AppendEntry` 只写不读 | ✅ `18` v3.10–v3.11 · `19` A.4e/f · `23` v2.9–v2.10 |
| ~~4~~ | `20` §6 模型投影 | ✅ 定稿（v0.14）；**12-04 复核：四函数在上游 v1.8.0 里 0 行改动** |
| ~~5~~ | `20` §7 UI 投影 | ✅ 改为「给 UI 的原料与通知」定稿（`ChatItem` 外置到 `samples/UiProjector`） |
| ~~6~~ | `20` §8 两投影分界 | ✅ 改为「三种可见性」定稿（只有 `custom` 谁都读不到） |
| ~~7~~ | 删除入口 `DeleteSessionAsync` / `DeleteScopeAsync` | ✅ `ISessionHost.DeleteAsync`（`18` v3.14）——删除归 host，不归 session 自己 |
| ~~8~~ | `GetThinkingLevels(ModelRef)` 是否站得住 | ✅ 定为 **`GetAvailableThinkingLevels()`**（Read 面，只依赖模型静态配置，不需要参数） |
| ~~9~~ | `24` 接口定稿 | ✅ 已建 v0.2（24-a 骨架表 53 行） |
| ~~10~~ | `18` 四项类型待定 | 🟡 **拆成 #16**——名字已给，成员待 24-b |
| ~~18~~ | `Retry.Build` 无 `matchTimeout`（`Utils/Retry.cs:284`），35 条 alternation 在长错误消息上无刹车匹配 | ✅ 已修 `commit 7dfc59b`：`Retry.cs` 的 `MatchTimeout`(1s) + `IsRetryableAssistantError` 的 `catch (RegexMatchTimeoutException) => false`；测试 `Timeout_Returns_False_Not_Throw` |
| ~~20~~ | `PORTING.md` 的状态列已严重过期（`:41` 把 `openai-completions.ts` 标 ⬜，标称 3471 行） | ✅ 已核 `commit 6b6d706`：18 条 ⬜ 全部核实（6 ✅ / 12 ⬜），警告块已加在 `PORTING.md:8`，实测行数 **3520**（brief 的 3471 是 `90422e6` 旧值） |

### 1.3 参照版本（2026-12-04 对齐结果）

| 仓库 | 本地 | 远端 | 处置 |
|---|---|---|---|
| `pi`（TS） | `v1.5.0` `f9a2636`（11-02），detached HEAD | `origin/main` `153cf33`（12-04）= **v1.8.0** | 建本地分支 `upstream/v1.8.0` 指向 `origin/main`，**不动工作区**（仍停在 v1.5.0，因为 `Core` 是按它移植的） |
| `pi.net`（C#） | `2d6757b`（11-05） | `955aa84`（12-04，**对齐 v1.8.0**） | 直接快进 —— 它是我们 C# 移植源，越新越好 |

**逐块核对结论（v1.5.0 → v1.8.0）**：

| 我们依赖的 | 改动 | 结论 |
|---|---|---|
| 投影四函数（`session-manager.ts`） | **0 行** | ✅ `20` §6 全部有效 |
| 事件类型（37 个 `type:`） | **逐字相同** | ✅ `21` 的 24 种基础不变 |
| `event-bus.ts` | 没改 | ✅ 分发机制不变 |
| `AgentSession` 公开成员 | 名字集合**无增删**；新增 10 个全是私有 | ✅ `19` 的 53 个仍有依据 |
| `agent-loop.ts` | 31 行，**1 个行为修正** | ✅ **#11 已修 `5ce0ceb`** |
| `branch-summarization.ts` | 17 行（`targetId: string` → `newLeafId: string \| null`，支持导航到根） | 🟡 增强，未采纳 |
| `agent-session.ts` | +137 行，30 余处小改 | 🟡 **#13** |

**当前卡点：#15（`24-b` 的 DTO）与 Runtime 的需求界定。** #11 已随 v1.8 对齐修完（commit `5ce0ceb`）；#18 已修（commit `7dfc59b`），**不再阻塞 Runtime 接线**。

### 1.4 #11 的修复记录（**已实施，留档**）

> **2026-12-07 核实**：`5ce0ceb` 已落地；`ToolExecution.cs` 的 `AbortedCall` 出现在 3 处（`PrepareToolCall` 入口 + 并行模式的取消分支），两个 `break` 已删。
> 下面保留原计划，供回溯「当时是怎么判的」。

**位置**：`src/PiUnityAgent.Core/Agent/ToolExecution.cs`

| 改哪 | 现在 | 改成 |
|---|---|---|
| **第 130 行**（顺序模式） | `if (signal.IsCancellationRequested) break;`<br>注释「已取消则不再执行后续调用（TS 585-587）」 | **删掉** |
| **第 195 行**（并行模式） | `if (signal.IsCancellationRequested) break;`<br>注释「被跳过的调用整条丢弃（无消息产出）」 | **删掉** |
| **`PrepareToolCall` 最前面**（第 285 行 `var tool = ...` 之前） | 无中止探测 | 加：`if (signal.IsCancellationRequested) return AbortedCall(toolCall);` |

**已有的零件可以直接用**：`AbortedCall(toolCall)`（第 268 行）已经存在，产出 `AgentToolResult.FromError("Operation aborted")`。所以修复本身只有 3 行改动 + 删 2 行。

**Pi.NET 的对应实现**（可直接对照）：`pi.net/src/Pi.Agent/ToolExecution.cs:267`
```csharp
if (signal.IsCancellationRequested)
    return new PreparedCall.Blocked(toolCall, AgentToolResult.FromError("Operation aborted"), false);
```

**注意并行模式的一个副作用**：删掉第 195 行的 `break` 后，被中止的调用也会进 `slots`（走 `Ended` 分支），阶段三会为它们发 `ToolExecutionEnd`。**这正确**——事件与结果成对。

**要补的单测**：造一个 3 调用的批次，执行第 1 个时 abort，断言另外 2 个都有 `IsError = true` 的 result，且 `messages` 里 `toolCalls` 数与 `toolResult` 数相等。

---

## 二、明确不做（记账，不再讨论）

| 事项 | 理由 |
|---|---|
| `steer` 插进 token 流 | 暂停态场景够用；实时对话是另一个量级的问题 |
| HTML 导出 | 依赖 TUI 主题，玩家不看网页 |
| 动态加载扩展（`loader.ts`） | IL2CPP 是 AOT（D-067） |
| `CycleModel` / `CycleThinkingLevel` | 唯一调用者是 pi 的 TUI 快捷键；mod 用 `ListAvailableModelsAsync` + `SetModel` 三行即可（D-141） |
| ~~缓存预热~~ | **已撤回**（D-149）：玩家自己付 API 钱，与 coding 是同一需求；改成“内核给机制、默认 `Off`”（D-152） |
| ~~模型轮换 `scopedModels`~~ | **部分撤回**：`scopedModels` 保留为 `SetModelScope`（限制 `SetModel` 的合法输入）；只有 `CycleModel` 砍掉 |

**注意**：这张表里的“不做”必须是**永久**不发生。写成“我们现在不用”的，一律退回重判（`ANTI-PATTERNS` A-8）。

---

## 三、没有归属的（发现即登记）

| 事项 | 发现于 | 待定原因 |
|---|---|---|
| 暂无 | — | — |

---

## 四、历史：已落定的移交

v1 曾逐条追踪 20 多组“移出本次”的问题（做面 37 项、H 面、I 面、安全、并发、导出……）。它们现在都有答案了，散在各文档正文里：

| 曾经挂在这儿的 | 现在在哪 |
|---|---|
| 做面 37 项 → 7 组 | `19` §A.4（Control 21 个成员） |
| 读面 38 项 | `19` §A.3（Read 22 个成员） |
| H 检查点（2 读 + 1 派生） | **已撤回**（D-153），锚点外置为 `samples/Checkpoints` |
| I 健康（2 读 + 2 record） | `19` §B.6.10 |
| State / Event 的接口后置 | **已定**：外置为示例，`AppendEntry` + `InjectMessage` 两条原语（`26` §4.2） |
| 工具并发 / 共享文档 | `23` 附一 / 附一之二 |
| 生命周期与冷存 | `20` §12 / `17` §二之三 |
| 命令与消息注入 | `23` 附七 |
| 导出与诊断 | `23` 附六 |
| 重试与命名 | `23` 附五 |
| `CheckpointPolicy` / `Face` | **已删**（D-145 / D-146） |

**要查一件事现在归谁，先搜对应文档的正文，不要来这里翻。** 这份文件只记“还没落定的”。
