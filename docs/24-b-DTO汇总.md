# 24-b · DTO 汇总：被 55 行签名引用的全部类型（2026-12-13）

> **状态**：**v1.13（2026-12-19，模型协议透传与动态模型目录）**。**v1.13 改动**：§4.6 新增窄接口 DTO 形状（与 `src/PiUnityAgent.Runtime/Types/ModelPortDtos.cs` 逐字一致）——`ProviderInfo` 增 `SupportsModelListing`（`init`，默认 `false`）；`CustomProvider` 增 `Api`（`init`，默认 `openai-completions`）+ `CustomProviderApis`（三协议常量与 `IsSupported`）；`ModelRefreshStatus` / `ModelRefreshResult` / `ModelRefreshOutcome`（`IModelCatalogAdmin.RefreshModelsAsync` 返回 `Task<ModelRefreshResult>`，成员数仍 4；`Models` 只含本次拉取的 chat 模型）；§4.3 表后加指针；§七 计数说明（55 成员 / 24 事件 / 11 entry / mod 实现面 9 不变）。**v1.12（2026-12-17，P6 收口）**。**v1.12 改动**：§4.3 新增 **`CommandContext`**（`string SessionKey`）/ **`CommandRunResult`**（`string Output` / `bool IsError = false`）；§4.4 补 **`ICommandRunner`**（1 成员 `RunAsync`——**mod 实现面 8 → 9**）与 **两个宿主可选接口**（`IWorkspaceRootSource` 1 属性 `string? WorkspaceRoot` / `ISecretProtector` 2 成员 `Protect` / `Unprotect`；不是 mod 实现面、不挂 `IPiUnityHost`）；`AgentSessionOptions` **11 → 12**（+ `CommandRunner`，字段账写在 `18` §二）；§七 计数行同步（mod 实现面 9 / 宿主可选接口 5 / `AgentSessionOptions` 12）。**v1.11 改动**：§4.4 补 **`IMainThreadTool`**（空标记接口，0 成员——**mod 实现面 7 → 8**；`ITool` 8 成员 / `ToolInfo` 11 字段 / `IToolContext` 8 成员一字不动）+ **三个宿主可选接口注记**（`IFramePump` 1 成员 / `IFramePumpHost` 2 成员 / `IWorldGenerationSource` 1 属性——不是 mod 实现面、不挂在 `IPiUnityHost` 上，四子接口仍 8/1/3/1）；§4.3 `ToolInfo.RunsOnMainThread` 生产口径改 `tool is IMainThreadTool`；`VirtualModelDefinition.Route` 已由 `VirtualModelRouter.RouteAsync` 调用（P5.9 虚拟路由）；§五 / §七 计数行同步（不新增对外成员 / 事件 / entry 种类）。**v1.10 改动**：三处已批准的公共形状补字段 + 一处挂账关账——§3.4 `AgentStatus` 第 **33** 存值 `CacheWarmingStatus? CacheWarming`（`null` = Off / 未启用；形状锁 `A1` / `A2` 33 字段 + `A4` 可空性）；§4.1 `CustomMessageEntry` 第 6 字段 `bool? ExcludeFromContext`（`true` → 投影跳过；形状锁 `G1`）；§五 `Diagnostics` 从挂账改为 **8 字段**（`TODO` #36 关；形状锁 `D1` 改写）；§4.3 `RetryPolicy.RetryOn` 防御性复制（`init` 复制进数组、`null` → 空集，形状不变）。**不新增对外成员 / 事件 / entry 种类**。**v1.9（2026-12-16，P5.7 收口）**。**v1.9 改动**：**不 reshape**；§4.3 补 P5.7 口径旁注——`ExtensionInfo` 字段口径 = 类型名 / 程序集版本 / `RegisterTool` 调用次数（`19` B.6.7、`35` §7.10），`CommandInfo.IsExpand` 命令 `false` / 模板 `true`，`ResourceCatalog.Prompts` 仍 `ResourceItem`（`TODO` #51 关账）。**v1.8（2026-12-15，P5.6 收口）**。**v1.8 改动**：§二 地雷 4 与 §五 的 `ContextPreview` 从「挂账（`TODO` #39）」改为 **4 字段定义**（`TODO` #39 关，**D-306**）——`(string SystemPrompt, IReadOnlyList<Message> Messages, IReadOnlyList<ToolInfo> Tools, IReadOnlyList<SectionUsage> Sections)`；`Messages` 不含 system（`[SystemMessage(SystemPrompt), ..Messages]` 才是请求 messages，工具声明 `SystemMessage{ToolsAdded}` 除外）；形状锁 `ContractShapeDebtTests.D1_ContextPreview_has_exactly_four_fields_and_Diagnostics_stays_empty`。**v1.7（2026-12-14，P5.3 Task 1）**。**v1.7 改动**：补两个漏抄的可观测载体（**D-285**）——§3.4 的 `AgentStatus` 加第 **32** 个存值 `DroppedEventCount`（`int`，`21` §7.3）；§4.3 的 `HealthIssue` 加第 **7** 个值 `EventBacklog`（**追加在末尾**，不插中间——枚举值与本文书写顺序绑定）。`21` §7.3 早就要求「丢事件必须可观测」，P5.0 按本文冻结时漏了这两个载体。
> **v1.6（2026-12-14，P5.2 开工前）**。**v1.6 改动**：§4.1 的 `SessionInfoEntry` 把「`ParentId` 可空**恒 null**」改成「可空，**实现写当前 leaf**」，`Path` 与投影都按 `EntryKind.SessionInfo` 跳过（**D-282**）——恒 null 会让它是末条时 `leafId` 落在它身上、`Path` 只剩自己，**改名后重开游戏历史全丢**。另：§三 的 `TODO` #40 行同步。
> **v1.5（2026-12-13，P5.1 开工前）**。**v1.5 改动**：§4.4 的标题与正文按 **D-280** 拆开——"8 个实现面类型 = 6 接口 + 2 record"，"mod 实现面 = 7 个"。原写"这 8 个是 mod 实现的"把 record 也算成了实现面。**v1.4（2026-12-13，P5.0 收口）**。**v1.4 改动**：§4.1 的 `SessionInfoEntry` 裁决按 **D-268⑦** 回改——原写"state-only 不带 `ParentId`"（D-241），现为"继承 `SessionEntry` + `ParentId` 可空恒 null + 投影按 `EntryKind` 跳过"，`TODO` #40 关账；§三 的"净变化 27→29"补时代注（D-267① 后是 31）。原状态行：**v1.3（2026-12-13，A6 收口；v1.2 补 `ResourceErrorCount`=int 与 `ToolInfo`=11 字段；v1.3 改 `ITool`=8 成员并澄清"8 个实现面"）**。本文是 `24` 的第二次交付——`24-a`（骨架表：名字 / 签名 / 面 / 层 / 形态 / 委托目标）+ **本文 `24-b`**（被签名引用的类型的形状）。
> **性质**：**冻结**。P5 实现期照抄本文；本文写错的字段就是代码里写错的字段。
> **上游**：`19`（附录 A 的类型定义）、`20`（11 种 entry）、`21`（24 种事件）、`23`（运行期类型）、`24` §八（待补清单）、`35`（扩展形状）、`36`（R16–R18 的 5 个类型）、`29` §七（`IResourceSource`）。
> **本文不改 `Core`、不改 `Ai`、不改 55 个对外成员、不改 24 种事件、不改 11 种 entry 类型。** 它只做三件事：**抄**（形状已定的逐字抄）、**裁**（同名不同形的裁决）、**挂**（零形状的判"该不该现在定"）。

---

## 〇、为什么要有这一份

`24` §八 写"合计约 85 个类型"、`34` 的 A6 行写"实际缺口比交接文档乐观，`19` 已有约 25 个 DTO 草稿，**全仓无形状的只有 3 个**"。

**实测两个数都是错的**：

| 项 | 账上写的 | 实测 |
|---|---|---|
| 类型总量 | ~85 | **去重后 150 个名字**（`19` 单独 81 处定义：43 record / 21 enum / 18 interface） |
| 事件 payload | "`21` v1.5 已全部定义，只需汇总" | **24 个里 20 个零定义**——`21` §4.2 只有一张"关键字段"表，**没有一个 `record` 定义** |
| 零形状类型 | 3 个 | **8 个** |
| 重复定义 | 未提 | **19 个类型名在多处定义** |

**为什么差这么多**：`21` 的"已定义"指的是**表里列了关键字段名**（`TurnIndex` / `Usage` / `StopReason`），不是**有 C# 定义**。这是"菜单上写了菜名"与"厨房里真做了这道菜"的区别。`34` 那句"只需汇总"把前者当成了后者。

**本文的三条纪律**（贯穿全文，违反即停）：

| 纪律 | 内容 | 违反的后果 |
|---|---|---|
| **只抄不改** | 形状在别处定过的，**逐字抄**；发现冲突**记下来裁决**，不"顺手优化" | 设计期最容易被"顺手"带偏——`24` §八 的"约 85"就是这么来的 |
| **冲突必须留裁决记录** | 同名不同形 → 选一个 / 拆名 / 补字段，**写进 `DECISIONS`**，不静默选 | 静默选一个，另一个文档的读者不知道它废了 |
| **零形状的先判"该不该定"** | 8 个零形状里有的必须定（拦截点依赖的 4 个），有的可挂账（`Diagnostics` 的字段 `36` 只给了约束） | 一次做完是无底洞（`24` §八 自己就写了"建议分批"） |

---

## 一、先认三类"不是我们的类型"

150 个名字里，**只有一部分是 Runtime 的契约**。先把不属本文的剔掉，否则数量对不上。

### 1.1 `Core` / `Ai` 已有的（照抄引用，不重新定义）

**判据**：源码里已经存在、且**我们无权改**（D-012 的硬边界之下，`Core` 及以下不归设计期改）。

| 类型 | 在哪 | 备注 |
|---|---|---|
| `AgentMessage` / `UserMessage` / `AssistantMessage` / `SystemMessage` / `MessageContent` | `Ai.Types` | 消息模型 |
| `Usage` | `Ai.Types` | 用量 |
| `ThinkingLevel` / `ModelThinkingLevel` | `Ai.Types` | 思考档位 |
| `AgentToolResult`（6 字段） | `Core.Tools` | `24` §8.2.1 已写明"一个字段都不改" |
| `AgentToolCallOutcome` | `Core.Agent` | 嵌套工具的返回 |
| `BeforeToolCallResult` / `AfterToolCallResult` / `PrepareRequestContext` / `AgentRequestUpdate` / `AgentContext` | `Core.Agent` | 钩子契约 |
| `ToolCall` / `ToolResultMessage` / `NestedToolCalls` / `NestedToolCallRecord` | `Core` / `Ai.Types` | `23` §附一 已说明"不用新建类型" |

> **`AgentMessage` 在文档里零定义、源码里也没有这个名字**——它是 `Ai.Types.Message` 的文档别名。`19` 全文用它。本条记进 §十 待定第 1 条：**别名要不要在 `24-b` 里正式登记**，还是把文档统一改成 `Message`。

### 1.2 示例 / 样例代码里的（不进契约）

`MyExtension` / `JianghuExtension` / `ToolSearchExtension`（`18`）、`QueryEncyclopedia` / `RelationshipGuard`（`26`）、`UnityLlmTransportFetch`（`07`）、`AssembleInput` / `AssembleResult`（`18`）、`ProjectionInput` / `ProjectionResult` / `SessionProjection` / `ProjectedEntry` / `ProjectedSessionEntry`（`20`）、`DocumentRead`（`23`）。

**判据**：它们是**讲解用的示意代码**，不是 55 行签名引用的类型。**但 `Projection*` 四个要留意**——`20` §6 的投影是 R1 的核心机制，薄切片的 `Projection.cs` 也实现了它。**它们是不是契约，取决于"投影是不是对外能力"**：`19` 的 55 个成员里**没有任何一个返回投影结果**（`GetRecentEntries` / `GetHistoryAsync` 返回的是 `SessionEntry` **原料**），所以**投影是内部实现，不是契约**。本条记进 §十 待定第 2 条。

### 1.3 薄切片源码里的（参考，不作基线）

`PROGRESS` §95 写明 P4.5 薄切片"**已做，但降级为「探针」——结论可信，代码不作基线**"。`src/PiUnityAgent.Runtime/` 现有 25 个文件，其中 **`Entries/` 下 11 种 entry 全部有实现**。

**能当什么用**：**形状参考**——它证明 11 种 entry 的字段能落地、JSON 序列化走得通。

**不能当什么用**：**设计来源**。本条最硬的证据是 `CompactionEntry`：

| | `23` §1057 的文档 | 源码 `Entries/CompactionEntry.cs` |
|---|---|---|
| 字段数 | 7 | 7 |
| 第 4 个 | `SystemBase`（`SystemMessage?`） | `SystemMessage`（`SystemMessage?`） |
| 第 5 个 | `Source`（**`CompactionSource`**） | `FromHook`（**`bool?`**） |
| 第 6 个 | `Meta`（**`CompactionMeta?`**） | `Details`（**`JsonNode?`**） |
| `FirstKeptEntryId` | `required string` | `string?`（可空） |
| `TokensBefore` | `int` | `long` |

**两处都要改**：文档的 `CompactionSource` / `CompactionMeta` **两个类型全仓零定义**（源码注释说"按「冲突以 pi 为准」（`32` Q4）修正"——源码是对的，文档是自己造的）；但源码的 `FirstKeptEntryId` **可空**与 `20` §6.4 的"`FirstKeptEntryId` 必须是必填字段的原因：**没有它，投影不知道该从哪开始算**"**直接冲突**。

**A6 的裁决**：**字段名以源码 / pi 为准**（`SystemMessage` / `FromHook` / `Details`），**必填性以 `20` §6.4 的论证为准**（`FirstKeptEntryId` 必填）。见 §二 地雷 3。

---

## 二、四处地雷的裁决

A6 不是"抄写"，因为**有四处同名不同形**。逐个裁决，每条都留可逆记录。

### 地雷 1 · `CompactionResult` —— 两个不同的类型占同一个名字

| | `19` L738 | `24` L690 |
|---|---|---|
| 字段数 | **9** | **4** |
| 形状 | `Status` / `CompactionEntryId` / `TokensBefore` / `TokensAfter` / `EntriesSummarized` / `EntriesKept` / `Elapsed` / `ModelUsed` / `ErrorMessage` | `Summary` / `FirstKeptEntryId` / `Usage` / `Details` |
| 谁返回 | `CompactAsync`（**Control 面成员**）+ `CompactionEnded` 事件 payload | `ICompactionStrategy.SummarizeAsync`（**mod 实现的接口**） |
| 语义 | 压缩**完成后**的"结果报告"（给 UI / 事件） | 压缩**策略**返回的"摘要产物" |

**裁决：拆名**（D-234）。

- `ICompactionStrategy.SummarizeAsync` 返回 **`CompactionOutput`**（4 字段，逐字抄 `24` §8.2.3）
- `CompactAsync` 与 `CompactionEnded` 用 **`CompactionResult`**（9 字段，逐字抄 `19` §A.4c）

**为什么拆名而不是合并**：`ICompactionStrategy` 是 **mod 实现的接口**——它的返回类型不该被框架的"结果报告"污染。合并的话，`SummarizeAsync` 要返回 `Status` / `Elapsed` / `ModelUsed`，而**这三个值策略自己算不出来**（耗时是框架量的、模型是框架选的、状态是框架判的）。**让 mod 填它算不出的字段，是把契约做假。**

**字段名统一**（D-235）：`CompactionResult` 的第 2 个字段，`19` 叫 `CompactionEntryId`、`21` §4.2 的 `CompactionEnded` 行叫 **`SummaryEntryId`** → **统一为 `SummaryEntryId`**（`21` 是事件表唯一权威，且语义更准：它是"摘要那条 entry 的 id"）。

> **`FirstKeptEntryId` 不参与这个统一**：它是**切点**（保留区间第一条），与"摘要 entry 的 id"是两个不同的 id。`20` §6.4 / `23` 附四 / `24` §8.2.3 三处一致，**不动**。

### 地雷 2 · `AgentStatus` —— `19` 里有**四处**定义

| 位置 | 小节 | 性质 |
|---|---|---|
| L174 | §四「27 个存值 + 3 个派生」 | **完整定义**，自称"一次列全，以后只认这一份" |
| L1583 | B.6.3 E 面 · 上下文与成本 | 片段 |
| L1682 | B.6.4 B 面 · 运行态 | 片段 |
| L1783 | B.6.5 C 面 · 模型与配置 | 片段 |

**四处互相冲突**：

| 冲突项 | L174（完整版） | 附录 B 片段 | 谁的论证更硬 |
|---|---|---|---|
| `ContextTokens` | `int` | **`int?`**（L1583） | **片段**——B.6.3 的"已定决策 1"写"`ContextTokens` 用 `int?`：语义清晰；C# 不是 C，不用魔法值 `-1`"，且 pi 的 `getContextUsage()` **压缩后返回 `null`**（"不知道就说不知道"） |
| 窗口字段名 | `ContextBudget` | **`ContextWindow`**（L1583） | **片段**——`ContextUsage` record 用的就是 `ContextWindow`，**两个名字指同一个东西** |
| `ContextPercent` | **缺** | 有（L1583） | **片段**——状态栏每帧要的就是百分比 |
| 工具字段名 | `ActiveToolNames` | `ActiveToolCalls`（L1682） | **完整版**——B.6.6 的"已定决策"写"`ActiveToolNames` 进快照"，且 `ToolInfo` 那节也用 `ActiveToolNames`；L1682 的 `ActiveToolCalls` 来自 pi 的 `state.pendingToolCalls`，**是推导过程的残留** |
| `HasPendingCommandOutput` | **缺** | 有（L1682） | **片段**——B.6.4 明确"替 `hasPendingBashMessages`"，缺了就是能力缺失 |
| `IsIdle` 派生条件 | 含 `!HasUnresolvedQuarantine` | 不含（L1682） | **完整版**——`23` §七 隔离区要求"有未裁决隔离时不算空闲"；L1682 是 v5.6 之前的版本 |

**裁决（D-236）**：

1. **以 L174 为唯一权威**，附录 B 三处片段**删掉 `record` 定义、只留指针**（"字段见 §四"）——这是本轮**唯一"删东西"的动作**，理由是实现者读附录 B 会抄到片段。
2. **吸收片段里论证更硬的三项**：`ContextTokens` 改 **`int?`**、字段改名 **`ContextWindow`**、**补 `ContextPercent`**（L1583 的已定决策 1 + pi 的 `null` 语义）。
3. **补 `HasPendingCommandOutput`**（L1682 的能力，`19` §四 漏抄）。
4. **`ActiveToolNames` 保持**（L174 + B.6.6 一致）。
5. **`IsIdle` 以 L174 为准**（含 `!HasUnresolvedQuarantine`）。

**净变化**：`AgentStatus` 从"27 存值 + 3 派生"变成 **29 存值 + 3 派生**（`ContextPercent` / `HasPendingCommandOutput` 两个新字段，`ContextBudget` → `ContextWindow` 是改名不是新增）。**（v1.2 之后又到 31——`ResourceErrorCount` 算存值，D-267①；v1.7 再到一个 32——`DroppedEventCount`，D-285；以 §3.4 的 32 为准，本句是 A6 当时的净变化。）**

> **为什么 L174 会漏这两项**：`19` §四 的标题"27 个存值"是 v5.6 的数，v5.6 之后 B.6.3 / B.6.4 各自补了字段，**但没回头改 §四**。这和 §四 自己那句"这里一次列全，以后只认这一份"是矛盾的——**它没有真的"一次列全"**。

### 地雷 3 · `CompactionEntry` —— 文档与源码不一致

见 §1.3 的对照表。**裁决（D-237）**：

| 字段 | 文档 `23` §1057 | 源码 | **定稿** |
|---|---|---|---|
| `Summary` | `required string` | `required string` | `required string` |
| `FirstKeptEntryId` | `required string` | `string?` | **`required string`** ← `20` §6.4 的论证 |
| `TokensBefore` | `int` | `long` | **`long`** ← 与 `AgentStatus` 的 ticks 统一；`int` 会溢出 |
| `SystemMessage` | `SystemBase` | `SystemMessage` | **`SystemMessage`** ← pi 原名 `systemMessage` |
| `FromHook` | `Source`（`CompactionSource`，零定义） | `bool?` | **`bool? FromHook`** ← pi 原名；`CompactionSource` 是自造 |
| `Details` | `Meta`（`CompactionMeta?`，零定义） | `JsonNode?` | **`JsonNode? Details`** ← pi 原名 `details`；`CompactionMeta` 是自造 |
| `Usage` | `Usage?` | `Usage? UsageStats` | **`Usage? UsageStats`** ← C# 属性名避让类型名 |

**为什么 `FirstKeptEntryId` 判"必填"而源码是可空**：源码注释说"pi 必填，Pi.NET 因 v1 遗留做成可空"——**它是为了迁就 Pi.NET 的 v1 迁移**，而 `20` §2 明确"我们不做迁移"。**我们的场景没有 v1。**

**净效果**：`CompactionSource` / `CompactionMeta` 两个零定义类型**不必定**（它们是自造的），`CompactionEntry` 的 7 个字段全部有主。

### 地雷 4 · 8 个零形状类型 —— 判"该不该现在定"

| 类型 | 谁依赖 | 裁决 |
|---|---|---|
| `CompactProposal` | `OnBeforeCompact` 的签名 | **必须定**（§三） |
| `CompactDecision` | 同上 | **必须定**（§三） |
| `NavigateProposal` | `OnBeforeNavigate` 的签名 | **必须定**（§三） |
| `NavigateDecision` | 同上 | **必须定**（§三） |
| `ModelRef` | **`SetModel` / `SetModelScope` / `ModelChangeOutcome` / `ModelRoute` / `IModelCatalog.Resolve` / `VirtualModelDefinition` 等 12 处** | **必须定**（§三）——它是 Read + Control 两面都用的核心值类型 |
| `ContextPreview` | `BuildContextPreviewAsync` | ✅ **已定（P5.6，`TODO` #39 关，D-306）——4 字段**：`public sealed record ContextPreview(string SystemPrompt, IReadOnlyList<Message> Messages, IReadOnlyList<ToolInfo> Tools, IReadOnlyList<SectionUsage> Sections);`。`SystemPrompt` = 生效的 system 文本（有 compaction 快照取快照、否则现拼四段）；`Messages` = 投影消息**不含 system**（`[SystemMessage(SystemPrompt), ..Messages]` 才是请求 messages，工具声明 `SystemMessage{ToolsAdded}` 除外）；`Tools` = active 工具目录项；`Sections` = 三分类分段（system / tools / messages）。形状锁见 `ContractShapeDebtTests.D1_ContextPreview_has_exactly_four_fields_and_Diagnostics_has_exactly_eight_fields`（`Diagnostics` 8 字段，`TODO` #36 已关） |
| `Diagnostics` | `BuildDiagnosticsAsync` + `36` §4.5 的 `RecentContextSnapshots` | ✅ **已定（P5.8，`TODO` #36 关）——8 字段**：`public sealed record Diagnostics(string Environment, string ConfigSummary, IReadOnlyList<CrashRecord> Crashes, IReadOnlyList<ResourceDiagnostic> ResourceDiagnostics, int PendingWriteCount, int UnresolvedQuarantineCount, IReadOnlyList<ModelContextSnapshot> RecentContextSnapshots, IReadOnlyList<string> LogTail);`。`Environment` = `"framework=<版本>; os=<OS>; runtime=<运行时>"`；`ConfigSummary` = 脱敏的 `key=value; ...` 一行（model / sessionKey / sessionFile / thinking / autoCompaction / autoRetry，不含任何 key）；`Crashes` = `CrashLog.ReadAsync`；`ResourceDiagnostics` = catalog 诊断 + `facts.Diagnostics`；两计数**现算**（`Quarantine.Count`）；`RecentContextSnapshots` = 最近 **5** 条（旧→新，只五字段）；`LogTail` = **本期恒空数组**（无 trace 管线，归 P6）。形状锁 `ContractShapeDebtTests.D1_ContextPreview_has_exactly_four_fields_and_Diagnostics_has_exactly_eight_fields` |
| `SessionKey` | `ISessionHost.GetOrCreateSessionAsync(key, ...)` | ✅ **已收口（A9 / `38` §2.3）—— 是 `string`，不是类型。** `08` §7.1 那个 `readonly record struct SessionKey(WorldId, TaiwuId, NpcId)` **已更名 `StorageKey`**（D-255）：它是**存储路径生成手段**（构造时校验、不合规抛），与业务键是两个东西。`18` 的两处签名已改 `string`（D-257）。**另挖出一条缺口**：`WorldId` 没有生产端（`TODO` #49） |

---

## 三、第一批：裁决 + 冻结（55 行签名直接引用的）

### 3.1 `ModelRef`（新定，D-238）

**为什么必须是类型而不是 `string`**：`19` 的 12 处引用里，它既做 `SetModel` 的入参、又做 `ModelScope` 的元素、又做 `IModelCatalog.Resolve` 的键、还做 `ModelRoute.Model` 的值。**一个裸 `string` 分不清"provider/model"两段**，而 `VirtualModelDefinition` 的 `Provider` / `Id` 已经是分开的两段。

```csharp
/// <summary>一个可解析的模型引用（物理或虚拟）。12 处签名依赖它。</summary>
public readonly record struct ModelRef(string Provider, string ModelId)
{
    /// <summary>"provider/modelId"，日志与 UI 显示用。</summary>
    public string ToDisplayString() => $"{Provider}/{ModelId}";
}
```

**为什么是 `readonly record struct`**：它是**值**（不可变、无身份、比较靠内容），`AgentStatus.ModelScope` 存的是"引用不复制"的列表——`struct` 让它内联在列表里，60 个模型也不产生堆分配。**`string` 做不到"两段"，`record class` 要多一次分配。**

**它和 `ModelInfo` 的分工**：`ModelRef` 是**键**（"哪个"），`ModelInfo` 是**元数据**（"什么样"：context / thinking / 价格）。`IModelCatalog.Resolve(ModelRef)` 做键 → 元数据的解析。

> **`08` 里 `SessionKey` 也是 `readonly record struct`** —— 同一种手法。**A9 要判的是"`SessionKey` 到底是不是类型"，不是"`SessionKey` 该用什么手法"**；`ModelRef` 这条不预设 A9 的结论。
>
> **✅ A9 已收口（`38` §2.3）**：结论是 **`SessionKey` 不是类型，是 `string`**（D-256）。`08` 那个 struct **更名 `StorageKey`**（D-255）——它与业务键**不是同一个东西**：`08` 的是"构造时校验、不合规直接抛"的三字段存储 key，`20` §1.1 的业务键是"要 sanitize（`chat/npc_123` → `chat_npc_123.jsonl`）的带 `/` 字符串"。**一个抛、一个转，同一份数据不可能两种都成立。** 所以 `ModelRef` 用 `readonly record struct` 与 A9 的结论**不冲突**——两者是不同的东西。

### 3.2 四个拦截点类型（新定，D-239）

**判据**（`18` §拦截点表）：`OnBeforeCompact` **只否决这一次**（换算法走 `RegisterCompactionStrategy`）；`OnBeforeNavigate` **决定世界漂移说明怎么写**。

```csharp
/// <summary>框架即将压缩：把"要压什么"摆给扩展看。</summary>
public sealed record CompactProposal
{
    public required IReadOnlyList<SessionEntry> EntriesToCompact { get; init; }  // 完整内容（与 CompactionPlan 同源）
    public required string                      FirstKeptEntryId { get; init; } // 切点
    public required int                         TokensBefore     { get; init; }
    public required string?                     CurrentSummary   { get; init; }
    public required CompactionMode              Mode             { get; init; } // AfterRun / Interrupt
    public          string?                     CustomInstructions { get; init; }
}

/// <summary>扩展的答复：只否决这一次。</summary>
public sealed record CompactDecision
{
    /// <summary>true = 照常压缩；false = 否决这一次（不换算法）。</summary>
    public required bool   Allow  { get; init; }

    /// <summary>否决理由；回给 UI / 日志，不回给模型。</summary>
    public          string? Reason { get; init; }

    public static CompactDecision Approve()             => new() { Allow = true };
    public static CompactDecision Veto(string reason)   => new() { Allow = false, Reason = reason };
}

/// <summary>框架即将导航：把"从哪到哪、丢掉什么"摆给扩展看。</summary>
public sealed record NavigateProposal
{
    public required string FromLeafId      { get; init; }
    public required string TargetId        { get; init; }
    public required int    DiscardedCount  { get; init; }  // 与 ForkPoint.DiscardedCount 同源
    public required bool   WillSummarize   { get; init; }  // NavigateOptions.Summarize
    public          string? Label          { get; init; }  // NavigateOptions.Label
}

/// <summary>扩展的答复：决定世界漂移说明怎么写。</summary>
public sealed record NavigateDecision
{
    public required bool    Allow          { get; init; }

    /// <summary>写进 branch_summary entry 的"你换了分支"说明；null = 框架用默认文案。</summary>
    public          string? DriftNote      { get; init; }

    public static NavigateDecision Approve(string? driftNote = null)
        => new() { Allow = true, DriftNote = driftNote };
    public static NavigateDecision Veto(string reason)
        => new() { Allow = false, DriftNote = reason };
}
```

**三条设计约束，每条都有出处**：

| 约束 | 出处 | 为什么 |
|---|---|---|
| `CompactProposal.EntriesToCompact` 给**完整内容** | `24` §8.2.3 的 D-194 | 与 `CompactionPlan` 同源——扩展否决前要看清"要压掉的是什么"，给 id 列表它判不了 |
| `CompactDecision` **只有 `Allow` + `Reason`**，没有"改切点" | `18` §拦截点表 | "**只否决这一次**（换算法走 `RegisterCompactionStrategy`）"——能改切点就等于换算法，拦截点会吃掉注册面 |
| `NavigateDecision.DriftNote` **可空** | `21` §4.2 的 `NavigatedPayload.InjectedDriftNote`（bool） | 框架有默认文案；扩展只在自己有话说时才写 |

> **`Veto` 的 `Reason` 去哪**：`CompactDecision.Reason` 记进日志与 UI，**不进模型上下文**——压缩被否决时模型不需要知道"有个扩展不同意"。`NavigateDecision` 的 `Reason` 走 `DriftNote` 字段，因为 `Allow = false` 时那句话要回给玩家。

### 3.3 `CompactionOutput`（拆名，D-234）

```csharp
/// <summary>压缩策略的产物（ICompactionStrategy.SummarizeAsync 的返回）。</summary>
/// <remarks>与 CompactionResult（压缩完成后的结果报告）是两个类型——见 24-b §二 地雷 1。</remarks>
public sealed record CompactionOutput
{
    public required string    Summary          { get; init; }  // 模型生成，只含叙事
    public required string    FirstKeptEntryId { get; init; }  // 声明保留点（单点，不是删除集）
    public          Usage?    Usage            { get; init; }
    public          JsonNode? Details          { get; init; }  // 扩展自定义（如记忆条目）
}
```

**逐字抄 `24` §8.2.3 的 `CompactionResult`**（4 字段），**只改名**。

### 3.4 `AgentStatus`（裁决后的唯一版本，D-236）

```csharp
public enum AgentPhase
{
    Idle, Thinking, Streaming, ToolRunning,
    WaitingMainThread,   // 工具已编组到主线程等结果
}

public sealed record AgentStatus
{
    // —— 运行态（B 面）——
    public AgentPhase Phase                     { get; init; }
    public bool       IsCompacting              { get; init; }   // 旁路，可与任何 Phase 并存
    public bool       IsRetrying                { get; init; }   // 旁路
    public int        TurnIndex                 { get; init; }
    public string?    CurrentTool               { get; init; }
    public int        RetryAttempt              { get; init; }
    public string?    LastError                 { get; init; }
    public bool       IsCommandRunning          { get; init; }   // 斜杠命令 handler 正在跑（非 bash）
    public bool       HasPendingCommandOutput   { get; init; }   // v0.1 补（B.6.4 漏抄）

    // —— 身份（A 面）——
    public required string SessionKey           { get; init; }   // ✅ A9 已收口（D-256）：业务键是 string
    public long          WorldGeneration        { get; init; }

    // —— 模型与配置（C 面）——
    public string        ModelName              { get; init; }
    public string        ProviderName           { get; init; }
    public ThinkingLevel ThinkingLevel          { get; init; }
    public QueuePolicy   QueuePolicy            { get; init; }
    public IReadOnlyList<ModelRef> ModelScope   { get; init; }   // 引用不复制
    public string?       LastUsedModel          { get; init; }   // 事实值（替代 routedModel）
    public bool          AutoCompactionEnabled  { get; init; }
    public bool          AutoRetryEnabled       { get; init; }

    // —— 上下文与成本（E 面）——
    public int?  ContextTokens                  { get; init; }   // v0.1 改：int → int?（压缩后 / 首次响应前为 null）
    public int   ContextWindow                  { get; init; }   // v0.1 改名：ContextBudget → ContextWindow
    public int?  ContextPercent                 { get; init; }   // v0.1 补：0–100

    // —— 工具与命令（F 面）——
    public IReadOnlyList<string> ActiveToolNames { get; init; }  // 字符串副本，不含工具对象
    public int           ResourceErrorCount     { get; init; }   // v1.2 改 bool → int（B.6.7 已定决策 3 明确是 int）

    // —— 健康（I 面）——
    public long   LastHeartbeatTicks            { get; init; }
    public int    ConsecutiveFailures           { get; init; }
    public int    DroppedEventCount             { get; init; }   // v1.7 补：因队列满丢的事件数，单调只增（21 §7.3）
    public long?  NextRetryAtTicks              { get; init; }   // 非空 = 正在退避，UI 算倒计时
    public CacheWarmingStatus? CacheWarming     { get; init; }   // v1.10 补（P5.8）：第 33 存值；null = Off / 未启用（19 §四，D-156）

    // —— 三个计数（派生谓词的输入，也是 UI 直接要的数字）——
    public int PendingMessageCount              { get; init; }   // 三类之和：steer + followUp + 等待注入
    public int PendingInjectedCount             { get; init; }   // 其中"已注入、等下一轮进上下文"的那部分
    public int PendingWriteCount                { get; init; }   // 未决的 Accumulative 写
    public int UnresolvedQuarantineCount        { get; init; }   // 未裁决的隔离

    // —— 派生 · 不存字段 ——
    public bool IsStreaming => Phase == AgentPhase.Streaming;
    public bool IsIdle      => Phase == AgentPhase.Idle && !IsCompacting && !IsRetrying
                            && PendingMessageCount == 0 && !HasUnresolvedQuarantine;
    public bool HasUnresolvedQuarantine => UnresolvedQuarantineCount > 0;
}
```

**v0.1 相对 `19` §四 的四处改动**（每处都有裁决依据）：

| 改动 | 依据 |
|---|---|
| `ContextTokens`：`int` → **`int?`** | `19` B.6.3 已定决策 1 + pi 的 `getContextUsage()` 压缩后返回 `null` |
| `ContextBudget` → **`ContextWindow`** | 与 `ContextUsage` record 的字段名统一（两个名字指同一个东西） |
| 补 **`ContextPercent`** | `19` B.6.3 的"Status 3 字段"之一，§四 漏抄 |
| 补 **`HasPendingCommandOutput`** | `19` B.6.4 明确"替 `hasPendingBashMessages`"，§四 漏抄 |

> **✅ 已收口（v1.2，2026-12-13，D-267）**：`ResourceErrorCount` **算 `AgentStatus` 的存值字段，类型 `int`**。依据：`19` B.6.7 的"已定决策 3"明确写了 `Status.ResourceErrorCount`（`int`）、`24-b` 已把它写进冻结形状、`19` §四 已补上它。
>
> **存值合计 = 32**（v1.7 起；此前 31）。此前 `19` §四 标题写"27 → 29"、本文写"29 或 30"，**两处都比各自列出的少 1**——漏数是「三个计数」那组实际有 **4** 个字段（`PendingMessageCount` / `PendingInjectedCount` / `PendingWriteCount` / `UnresolvedQuarantineCount`）。**31 是代码块数出来的数，不是推算的。** v1.7 加的 `DroppedEventCount` 是第 32 个：`21` §7.3 明写"丢事件必须可观测：`Status.DroppedEventCount`"，P5.0 按本文冻结时漏了（**D-285**）。
>
> **存值合计 = 33**（v1.10 起，P5.8）：第 33 个是 `CacheWarming`（`CacheWarmingStatus?`）——`23` §6.2.5 / `D-156` 的 `Status.CacheWarming` 要求给 UI 四样（状态 / 下次预热时刻 / 上次决策 / `ExtensionOverride`），P5.0 冻结时漏了；`null` = Off / 未启用。`19` §四 代码块与本节同步 33 字段；形状锁 `ContractShapeDebtTests.A1`（33 字段名）/ `A2`（33 字段类型）/ `A4_AgentStatus_CacheWarming_is_nullable`（`Nullable.GetUnderlyingType` 为 `CacheWarmingStatus`）。`A3` 三个 `string?` 可空不动。

---

## 四、第二批：汇总已有的（逐字抄）

### 4.1 11 种 entry（`20` §4 + 源码形状参考）

`SessionEntryBase`（`20` §2）：`Id`（8 位 hex）/ `ParentId`（null = 根）/ `TimestampUtcTicks`（long）。**源码里基类名是 `SessionEntry`**（`20` 写 `SessionEntryBase`）——**裁决（D-240）：统一为 `SessionEntry`**（源码已落地，且 `19` 的 `GetRecentEntries` 返回 `IReadOnlyList<SessionEntry>` 用的是这个名字）。

| # | `EntryKind` | record | 字段（以源码 / pi 为准） |
|---|---|---|---|
| 1 | `Message` | `MessageEntry` | `required Message Message` |
| 2 | `CustomMessage` | `CustomMessageEntry` | `required string CustomType` / `MessageContent? Content` / `JsonNode? Details` / `bool? Display` / **`bool? Summarizable`**（我们加的，`20` §4） / **`bool? ExcludeFromContext`**（v1.10 补，P5.8：`true` → 投影跳过；`null` / `false` 正常投影；`Summarizable` 此时写 `false`。原 5 字段不变，形状锁 `ContractShapeDebtTests.G1_CustomMessageEntry_has_ExcludeFromContext_and_keeps_five_fields`） |
| 3 | `BranchSummary` | `BranchSummaryEntry` | `required string FromId` / `required string Summary` / `JsonNode? Details` / `Usage? UsageStats` / `bool? FromHook` |
| 4 | `Compaction` | `CompactionEntry` | 见 §二 地雷 3（7 字段，`FirstKeptEntryId` 必填） |
| 5 | `ThinkingLevelChange` | `ThinkingLevelChangeEntry` | `required string ThinkingLevel` |
| 6 | `ModelChange` | `ModelChangeEntry` | `required string Provider` / `required string ModelId` |
| 7 | `Usage` | `UsageEntry` | `required string Kind` / `required string Provider` / `required string Model` / `required Usage Usage` / `string? Note` |
| 8 | `Label` | `LabelEntry` | `required string TargetId` / `string? Label` |
| 9 | `SessionInfo` | `SessionInfoEntry` | `string? Name`（**v1.6 修正**：D-241 已被 **D-268⑦** 取代——`SessionInfoEntry : SessionEntry`；`ParentId` **可空、实现写当前 leaf**，`Path` 与投影**都按 `EntryKind.SessionInfo` 跳过**（**D-282**）。实际形状见 `EntryKinds.cs`） |
| 10 | `Custom` | `CustomEntry` | `required string CustomType` / `JsonNode? Data` |
| 11 | `ContextEdit` | `ContextEditEntry` | `required string TargetId` / `ContextEditReplacement? Replacement`（`{ required JsonNode Content }`） |

**`EntryKind` 枚举**（`19` L1526，11 个值）：`Message, CustomMessage, BranchSummary, Compaction, ThinkingLevelChange, ModelChange, Usage, Label, SessionInfo, Custom, ContextEdit`。**顺序与 `20` §4 的表不同**（`20` 按 pi 的顺序、`19` 按用途分组）——**以 `19` 的枚举顺序为准**（它是代码里实际会写的顺序），记进 §十 待定第 4 条。

> **`SessionInfoEntry` 的 `ParentId` 矛盾**：`19` B.6.1 说"改成 **state-only entry**（不带 `ParentId`）"，而源码里它 `: SessionEntry` **继承了必填的 `ParentId`**。**裁决（D-241）：以 `19` B.6.1 的论证为准**——"pi 的 `session_info` 带 `parentId`，会让'改名'变成一个树节点，污染 `navigateTree`"。实现期要么让它不继承 `SessionEntry`，要么给 `ParentId` 一个"不参与树"的标记。**这是 A6 发现的新矛盾，记进 `TODO` #40。**
>
> **🗄 这条裁决已被推翻（v1.4，D-268⑦）**：`SessionInfoEntry` **照常继承 `SessionEntry`**，`ParentId` 定为**可空**且恒为 null；"不参与树"由**投影按 `EntryKind.SessionInfo` 跳过**实现，不需要额外标记，也不必不继承。理由：不继承会让它跌出"11 种 entry"，而 11 是契约数；`ParentId` 可空是本层早已有的事实（根节点就是 null）。**`TODO` #40 关账，代码按本段落地。**

### 4.2 24 个事件 payload（`21` §4.2 → 补成真 record）

**`21` §4.2 只有"关键字段"表，24 个里 20 个零定义。** 本文按那张表补齐，**字段名逐字抄 `21`**，类型按 §一 的归属填（`Core`/`Ai` 的照抄引用）。

```csharp
public sealed record AgentSessionEvent(
    AgentSessionEventKind Kind,
    long                  Seq,          // 单调递增，用于保序与丢事件检测
    string                SessionKey,   // ✅ A9 已收口（D-256）
    object?               Payload);     // 按 Kind 对应的不可变 record
```

| Kind | Payload record | 字段 |
|---|---|---|
| `SessionStarted` | `SessionStartedPayload` | `required string SessionKey` / `required string SessionId` / `required SessionOrigin Origin`（`New`/`Restored`/`Rewoken`）/ `required int EntryCount` |
| `SessionClosing` | `SessionClosingPayload` | `required SessionCloseReason Reason`（`ModRequested`/`WorldChanged`/`Shutdown`/`Failed`） |
| `RunStarted` | `RunStartedPayload` | `required IAgentTrigger Trigger` / `required QueueSlot Slot`（`Direct`/`Steer`/`FollowUp`） |
| `RunEnded` | `RunResult` | 见 §4.3 |
| `TurnStarted` | `TurnStartedPayload` | `required int TurnIndex` / `required ModelRef Model` |
| `TurnEnded` | `TurnEndedPayload` | `required int TurnIndex` / `required Usage Usage` / `required string? StopReason` |
| `PhaseChanged` | `PhaseChangedPayload` | `required AgentPhase From` / `required AgentPhase To` |
| `MessageEnded` | `MessageEndedPayload` | `required string MessageId` / `required MessageRole Role` / `required bool HasToolCalls` |
| `EntryAppended` | `EntrySummary` | `required string EntryId` / `required EntryKind Kind` / `required long TimestampUtcTicks` |
| `ToolStarted` | `ToolStartedPayload` | `required string CallId` / `required string ToolName` / `required string ArgsSummary`（截断）/ `string? ParentCallId` |
| `ToolEnded` | `ToolEndedPayload` | `required string CallId` / `required string ToolName` / `required bool IsError` / `required long DurationMs` / `required string ResultSummary` / `string? ParentCallId` |
| `CompactionStarted` | `CompactionStartedPayload` | `required CompactionMode Reason`→**见下方勘误** / `required int EstimatedTokensBefore` |
| `CompactionEnded` | `CompactionResult` | 见 §二 地雷 1（9 字段） |
| `Navigated` | `NavigatedPayload` | `required string FromLeafId` / `required string ToLeafId` / `required bool InjectedDriftNote` |
| `RetryScheduled` | `RetryScheduledPayload` | `required RetryKind Kind`（`ModelRequest`/`Compaction`/`BranchSummary`）/ `required int Attempt` / `required int MaxAttempts` / `required int DelayMs` / `required string Cause` |
| `RetryStarted` | `RetryStartedPayload` | `required RetryKind Kind` / `CompactionTrigger? Reason`（仅 `Compaction` 带：`Manual`/`Threshold`/`Overflow`） |
| `RetryEnded` | `RetryEndedPayload` | `required RetryKind Kind` / `required bool Success` / `string? FinalError` |
| `ModelChanged` | `ModelChangedPayload` | `required ModelRef? From` / `required ModelRef To` / `required ThinkingLevel EffectiveThinking` |
| `ThinkingChanged` | `ThinkingChangedPayload` | `required ThinkingLevel Level`（clamp 后） |
| `CommandStarted` | `CommandStartedPayload` | `required string Name` / `required string Args`（原始字符串） |
| `CommandEnded` | `CommandEndedPayload` | `required string Name` / `required bool Ok` / `required long DurationMs` |
| `MessageInjected` | `MessageInjectedPayload` | `required string CustomType` / `required bool Display` / `required bool Summarizable` / `required bool TriggerTurn` |
| `CrashDetected` | `CrashRecord` | 见 §4.3 |
| `HealthChanged` | `HealthReport` | 见 §4.3 |

**三条 payload 纪律**（`21` §4.2，逐字保留）：① 带摘要不带正文；② 带事实不带状态；③ 带终态不带过程。

> **⚠️ 勘误**：`CompactionStartedPayload` 的第一个字段，`21` §4.2 写的是 **`Reason`**，但压缩的"原因"在这个语境下应是 `CompactionMode`（`AfterRun` / `Interrupt`）——**`21` 没给这个字段的类型**。**本文按 `CompactionMode` 定**，理由是 `CompactAsync` 的第一个参数就是它，且 `RetryStartedPayload` 的 `Reason` 是另一个枚举（`CompactionTrigger`），**同名不同义要避开**。记进 §十 待定第 5 条。

#### 4.2.1 五个只给了取值、没给类型的枚举

`21` §4.2 的表里写了这五个枚举的**取值**，但**全仓零 `enum` 声明**。本文补齐（取值逐字抄 `21`，一个不改）：

```csharp
/// <summary>会话怎么开始的（SessionStartedPayload.Origin）。</summary>
public enum SessionOrigin
{
    New,        // 新建
    Restored,   // 从 JSONL 恢复
    Rewoken,    // 框架重启后唤醒（14 §4.2 的 watchdog 路径）
}

/// <summary>会话为什么关闭（SessionClosingPayload.Reason）。</summary>
public enum SessionCloseReason
{
    ModRequested,   // mod 主动关
    WorldChanged,   // 存档切换
    Shutdown,       // 进程退出
    Failed,         // 失败后关闭
}

/// <summary>消息角色（MessageEndedPayload.Role）。</summary>
/// <remarks>取值对齐 Ai.Types 的四类消息；本枚举只用于事件 payload 的窄化表达。</remarks>
public enum MessageRole { User, Assistant, ToolResult, Custom }

/// <summary>压缩的触发原因（RetryStartedPayload.Reason，仅 Kind == Compaction 时带）。</summary>
public enum CompactionTrigger
{
    Manual,      // 玩家 / mod 显式调 CompactAsync
    Threshold,   // 上下文超阈值自动压
    Overflow,    // 请求因超窗失败后压
}

/// <summary>重试的是哪一类（RetryScheduled / RetryStarted / RetryEnded 三者共用）。</summary>
/// <remarks>与"为什么重试"（Cause 字段）**正交**——RetryKind 说"重试什么"，Cause 说"为什么失败"。</remarks>
public enum RetryKind { ModelRequest, Compaction, BranchSummary }
```

**`RetryKind` 与 `Cause` 正交**是 `21` v1.5 的定论（"`RetryScheduled` / `RetryEnded` 的糊字段 `Reason` 拆成 `Kind` + `Cause`"）——两个维度不能压成一个。

> **`MessageRole` 与 `Ai.Types` 的关系待确认**（§十 待定第 8 条）：`Ai.Types` 已有四类消息类型，本枚举是**为事件 payload 另立一套**，还是**复用 `Ai` 的判别方式**（`is AssistantMessage`）？**本文按另立一套定**（事件 payload 要可序列化、且 `MessageEnded` 只需要角色名），但这是实现期的选择，不影响契约。

### 4.3 已有 DTO（逐字抄，标注出处）

| 类型 | 字段 | 出处 |
|---|---|---|
| `RunResult` | `RunStatus Status` / `string? FinalText` / `Usage Usage` / `IReadOnlyList<QueuedTrigger> PendingAtEnd` | `23` L772 |
| `AbortResult` | 见 `23` L803 | `23` |
| `CrashRecord` | `required string Id` / `required long TimestampUtcTicks` / `required CrashKind Kind` / `required string Message` / `string? Stack` / `string? SessionKey` / `bool Notified` | `19` B.6.10 |
| `HealthReport` | `required HealthVerdict Verdict` / `required HealthIssue Issue` / `int SinceLastHeartbeatMs` / `string? Detail` | `19` B.6.10 |
| `HistoryQuery` | `string? Cursor` / `int Limit = 50` / `HistoryDirection Direction = Backward` / `string? SearchText` / `IReadOnlyCollection<MessageRole>? Roles` / `IReadOnlyCollection<EntryKind>? Kinds` | `19` L1512 |
| `HistoryPage` | `IReadOnlyList<SessionEntry> Items` / `string? NextCursor` / `bool HasMore` | `19` L1520 |
| `ForkPoint` | `string EntryId` / `string Text` / `DateTimeOffset Timestamp` / `int TurnIndex` / `int DiscardedCount` | `19` L1500 |
| `ContextUsage` | `int? Tokens` / `int ContextWindow` / `int? Percent` / `IReadOnlyList<SectionUsage> Sections` | `19` B.6.3 |
| `SectionUsage` | `string Name` / `int Tokens` / `bool IsEstimated` | `19` B.6.3 |
| `SessionStats` | `string SessionId` / `int UserMessages` / `int AssistantMessages` / `int ToolCalls` / `int ToolResults` / `int TotalMessages` / `TokenUsage Tokens` / `decimal Cost` / `DateTimeOffset? LastActiveAt` | `19` B.6.3 |
| `TokenUsage` | `int Input` / `int Output` / `int CacheRead` / `int CacheWrite` / `int Total` | `19` B.6.3 |
| `InjectedMessage` | `string Text` / `string CustomType` / `string? Source` / `bool Display = true` / `bool Summarizable = true` / `bool TriggerTurn = false` / `bool ExcludeFromContext = false` | `19` A.4e |
| `CustomEntrySnapshot` | `string EntryId` / `long TimestampUtcTicks` / `JsonNode? Data` | `19` A.4f |
| `NavigateOptions` | `bool Summarize = true` / `string? CustomInstructions` / `string? Label` | `19` A.4c |
| `CompactionParameters` | `string? CustomInstructions` / `float? TargetRatio` | `19` A.4c |
| `GenerationParams` | `int? MaxOutputTokens` / `float? Temperature` / `float? TopP` / `IReadOnlyList<string>? Stop` | `19` A.4b |
| `ModelChangeOutcome` | `ModelChangeStatus Status` / `ModelRef? From` / `ModelRef? To` / `ThinkingLevel EffectiveThinkingLevel` / `string? RejectReason` | `19` A.4b |
| `QueuePolicy` | `QueueMode Steering = OneAtATime` / `QueueMode FollowUp = OneAtATime` | `19` B.6.5 |
| `RetryPolicy` | `bool Enabled = true` / `int MaxAttempts = 3` / `int BaseDelayMs = 1000` / `float Multiplier = 2f` / `int MaxDelayMs = 30_000` / `IReadOnlyCollection<RetryableError> RetryOn`（**v1.10 旁注**：`RetryOn` 的 `init` 防御性复制进新数组、`null` → 空集；形状不变，P5.8） | `19` A.4d |
| `CacheWarmingStatus` | `CacheWarmingState State` / `string? Reason` / `long? NextWarmAtTicks` / `CacheWarmingDecision? Decision` / `bool ExtensionOverride` | `19` A.4e2 |
| `CacheWarmingDecision` | `CacheWarmingPhase Phase` / `decimal WarmCost` / `decimal MissCost` / `float ContinuationProbability` / `decimal ExpectedSavings` / `bool EconomicsAvailable` / `CacheWarmingAction Action` | `19` A.4e2 |
| `VirtualModelDefinition` | `required string Provider` / `required string Id` / `required string Name` / `int? ContextWindow` / `int? MaxOutputTokens` / `IReadOnlyList<ThinkingLevel>? ThinkingLevels` / `required Func<ModelRouteRequest, CancellationToken, Task<ModelRoute>> Route`（**v1.11 旁注**：`Route` 已由 `VirtualModelRouter.RouteAsync` 调用——首轮 / 后续轮 / 重试 / `Direct` 四类路由点；返回 `ModelRoute` 校验：非已注册虚拟、`IModelPort.Resolve` 非 null） | `19` A.4e3 |
| `ModelRouteRequest` | `required ModelRef Selected` / `required ThinkingLevel ThinkingLevel` / `required ModelRouteReason Reason` / `ModelRef? Previous` / `JsonNode? State` / `required IReadOnlyList<AgentMessage> Messages` / `FailedRequestInfo? Failed` | `19` A.4e3 |
| `ModelRoute` | `ModelRef Model` / `ThinkingLevel ThinkingLevel` / `JsonNode? State = null` | `19` A.4e3 |
| `FailedRequestInfo` | `ModelRef Model` / `ThinkingLevel ThinkingLevel` / `AssistantMessage Message` | `19` A.4e3 |
| `ToolInfo` | **11 字段**（`Name` / `Label` / `Description` / `ParameterSchema` / `Source` / `SourceName` / `RunsOnMainThread` / `ExecutionMode` / `IsActive` / `PromptSnippet` / `PromptGuidelines`）（**v1.11 旁注**：`RunsOnMainThread` 自 P5.9 起 = `tool is IMainThreadTool`，不再恒 `false`） | `19` B.6.6 |
| `ResourceCatalog` | 7 个列表（`Skills` / `Personas` / `WorldBooks` / `Prompts` / `Commands` / `Extensions` / `Diagnostics`） | `19` B.6.7 |
| `ResourceItem` | `string Name` / `string? Description` / `string SourcePath` / `bool ModelVisible` | `19` B.6.7 |
| `CommandInfo` | `string Name` / `string? Description` / `string? ArgumentHint` / `bool IsExpand` | `19` B.6.7 |
| `ExtensionInfo` | `string Name` / `string? Version` / `int ToolCount` | `19` B.6.7 |
| `ResourceDiagnostic` | `string SourcePath` / `string Message` / `DiagnosticSeverity Severity` | `19` B.6.7 |
| `CredentialStatus` | `bool Configured` / `AuthKind Kind` / `ProbeResult? LastProbe` | `19` A.5b |
| `ProbeResult` | `bool Ok` / `int? HttpStatus` / `string? Message` | `19` A.5b |
| `CommandContext` | `string SessionKey`（**v1.12 旁注**：`Types/CommandDtos.cs`；只带业务键 `SessionKey`，不给 `IToolContext`） | P6 spec §4.10 |
| `CommandRunResult` | `string Output` / `bool IsError = false`（**v1.12 旁注**：`Types/CommandDtos.cs`；无退出码 / 结构化字段） | P6 spec §4.10 |
| `ToolInvocation` | `ToolCallId` / **`InputId`**（框架稳定，幂等键）/ `Name` / `Arguments`（已净化已校验） | `24` §8.2.1 |
| `ToolGuardDecision` | `required string Reason` / `bool RequireUserConfirmation` | `24` §8.3.1 |
| `ToolReconcile` | `ReconcileVerdict Verdict` / `string? Evidence`（`readonly record struct`） | `23` §5.1 |
| `PendingMessage` | `string Text` / `QueueKind Kind` / `DateTimeOffset EnqueuedAt` | `19` B.6.4 |
| `QueuedTrigger` | `IAgentTrigger Trigger` / `QueueSlot Slot` / `long EnqueuedAtUtcTicks` | `23` L754 |
| `ContextEditReplacement` | `required JsonNode Content` | 源码 |

> **v1.13 指针（2026-12-19）**：窄接口 DTO（`ProviderInfo` / `CustomProvider` / `CustomProviderApis` / `ModelRefreshStatus` / `ModelRefreshResult` / `ModelRefreshOutcome`）的完整形状见 **§4.6**。

> **P5.7 口径旁注（2026-12-16，不 reshape）**：`ExtensionInfo` 字段口径 = `Name` = 扩展类型名 / `Version` = 程序集版本 / `ToolCount` = 成功 `RegisterTool` 调用次数（`19` B.6.7、`35` §7.10）；`CommandInfo.IsExpand`：`RegisterCommand` 的 `false`、`RegisterPromptTemplate` 的 `true`；`ResourceCatalog.Prompts` **仍 `ResourceItem`**（`SourcePath = IPromptTemplate.SourceId`、`ModelVisible = true`），不改成带正文的 `PromptTemplate`（`TODO` #51 以此关账）。

**`HealthIssue` 的七个值**（`19` B.6.10 的六个 + `21` §7.3 的第七个，**书写顺序即枚举值**）：`None` / `NoHeartbeat` / `MainThreadBlocked` / `RepeatedFailure` / `UnresolvedQuarantine` / `CrashDetected` / `EventBacklog`。**`EventBacklog` 只能追加在末尾**——插中间会改掉已有成员的枚举值（**D-285**，`ContractShapeTests.cs` 旁的 `EventDispatchTests.HealthIssue_has_EventBacklog_as_its_last_value` 钉住这一条）。

### 4.4 §八 的 8 个实现面类型（6 接口 + 2 record；`24` §8.2 / §8.3 已定稿，逐字抄）

`ITool`（**8 成员**）/ `IContextSection`（4）/ `ICompactionStrategy`（2，返回类型改 `CompactionOutput`）/ `IPromptTemplate`（5）/ `IToolGuard`（1）/ `CommandDefinition`（4）/ `VirtualModelDefinition`（**7，见下方注**）/ `IExtension`（2）——**这 8 个是 mod 接触的**：其中 **6 个要 mod 写 `class X : IY`**，`CommandDefinition` 与 `VirtualModelDefinition` 是 mod **构造**的 record（不实现）。**"实现面"这个词不要再当"8"用**，见下方 v1.5 注。

另外两个**不是实现面**，是框架提供 / 辅助：`IContextSectionContext`（3，`IContextSection.Build` 的入参）、`IExtensionHost`（19，框架给扩展的宿主）。

> **v1.3 两处更正（D-270，2026-12-13）**：
> ① **`ITool` 是 8 个成员**，不是"10"——`24` §8.2.1 的代码块数出来是 8（`Name` / `Description` / `Parameters` / `SideEffect` / `ExecutionMode` / `PrepareArguments` / `ExecuteAsync` / `ReconcileAsync`）。原写的"10"是笔误。
> ② **"8 个实现面接口"与列出的 10 个名字不矛盾**：实现面 = mod 实现的 8 个；`IContextSectionContext` 与 `IExtensionHost` 是**框架提供**的，列在这里只是为了"抄写时一次找齐"。
>
> **v1.5 更正（D-280，P5.1 开工前）**：**"实现面"拆成三类，不要再用"8 个实现面"指代 mod 要写实现的那一组**——① **mod 实现面 = 7 个**（`ITool` / `IToolGuard` / `IContextSection` / `ICompactionStrategy` / `IPromptTemplate` / `IExactToolRepeatPolicy`（R16）/ `IExtension`）；② **mod 构造参数 = 2 个**（`CommandDefinition` / `VirtualModelDefinition`）；③ **框架内建 = 2 个**（`IArtifactStore` / `IContextSectionContext`）。原因：本节标题的那个 8 是 R16 之前的清点，混了三种性质，导致 `39` §三之二 里同时存在三版。> **`VirtualModelDefinition` 按本节（7 字段 / `Task`）为准**，`24` §8.3.3 那版（4 字段 / `ValueTask` / `MaxTokens`）是 P4.1 的早期稿，已被 `19` A.4e3 取代——**这条不改文档，因为 `24` §8.3.3 的定位是"待定"，而 `24-b` 是"冻结"。**

**`ICompactionStrategy` 是唯一被 A6 改动的**：返回类型 `CompactionResult` → **`CompactionOutput`**（D-234）。

> **v1.11（P5.9 收口，2026-12-16）——`IMainThreadTool` 与三个宿主可选接口**：
> - **新增 mod 实现面 `IMainThreadTool`**（`Contracts/ITool.cs`，`public interface IMainThreadTool { }`，**空标记、0 成员**）：域 B 工具写 `class X : ITool, IMainThreadTool`；**mod 实现面 7 → 8**（`ITool` / `IToolGuard` / `IContextSection` / `ICompactionStrategy` / `IPromptTemplate` / `IExactToolRepeatPolicy` / `IExtension` / `IMainThreadTool`）。`ITool` 8 成员、`ToolInfo` 11 字段（`RunsOnMainThread` 已存在，P5.9 起生产为 `tool is IMainThreadTool`）、`IToolContext` 8 成员不改。`F2` 扫描集与 `F2_whitelist_...` 同步加它（白名单仍只 `DefaultCompactionStrategy`）。
> - **三个宿主可选接口（不是 mod 实现面、不进 55 成员、不挂在 `IPiUnityHost` 上）**：`IFramePump`（1 成员：`void OnFrame(long nowTicks)`，`Stopwatch.GetTimestamp()` 口径）/ `IFramePumpHost`（2 成员：`void RegisterFramePump(IFramePump pump)` / `void UnregisterFramePump(IFramePump pump)`）——`SessionHost : ISessionHost, IFramePump` 向实现 `IFramePumpHost` 的宿主注册；`HostCore` / `Net8Host` / `UnityHost` 实现 `IFramePumpHost` + `IWorldGenerationSource`（1 属性：`long WorldGeneration { get; }`）。`IPiUnityHost` 4 属性与四子接口 8/1/3/1 不变。`HostCore` / `Net8Host` / `UnityHost` / `RootedFileStore` 等宿主类实现的是宿主接口，**不计入 mod 实现面**。
> - **`VirtualModelDefinition.Route` 已调用**：`VirtualModelRouter.RouteAsync` 构造 `ModelRouteRequest`（`Selected` / `ThinkingLevel` / `Reason` / `Previous` / `State` / `Messages` / `Failed` 全 7 字段，形状不变）并校验 `ModelRoute` 结果（非虚拟、已注册且有凭据的物理）；`virtual_model_state` 的 `customType` 不新增 entry 类型也不改形状（`CustomEntry` 既有形状）。

> **v1.12（P6 收口，2026-12-17）——`ICommandRunner` 与两个宿主可选接口**：
> - **新增 mod 实现面 `ICommandRunner`**（`Contracts/ICommandRunner.cs`，`public interface ICommandRunner { Task<CommandRunResult> RunAsync(string command, CommandContext ctx, CancellationToken ct); }`，**1 成员**）：mod 实现、框架只用不实现——**mod 实现面 8 → 9**（`ITool` / `IToolGuard` / `IContextSection` / `ICompactionStrategy` / `IPromptTemplate` / `IExactToolRepeatPolicy` / `IExtension` / `IMainThreadTool` / `ICommandRunner`）。配套两个值类型（`Types/CommandDtos.cs`）：`CommandContext(string SessionKey)` / `CommandRunResult(string Output, bool IsError = false)`（§4.3 已列）。落点：`AgentSessionOptions.CommandRunner`（**11 → 12 字段**）→ 工厂第 ④ 步传给 `BuiltinTools.Create` → 仅 `CommandRunner != null` 时注册内置 `run_command`（`SideEffectKind.Accumulative`、`ExecutionMode.Sequential`）；结果映射 `AgentToolResult { Content = [Text(Output)], IsError }`；runner 抛 → 经 R2 适配器归一 `tool_execution_failed`。`F2` 两个扫描数组 / 注释 / 数字账同步（白名单仍只 `DefaultCompactionStrategy`）。
> - **两个宿主可选接口（不是 mod 实现面、不进 55 成员、不挂在 `IPiUnityHost` 上）**：`IWorkspaceRootSource`（`Runtime.Host`，1 属性：`string? WorkspaceRoot { get; }`——`HostCore` 实现 = `RootedFileStore.RootDirectory`；不实现 / 返 null / 空 → 会话不注册内置文件工具）；`ISecretProtector`（`Runtime.Host`，2 成员：`string? Protect(string plaintext)` / `string? Unprotect(string protectedText)`——`Net8Host` 用 DPAPI 实现；不实现 / `Protect` 返 null → 凭据只内存，绝不落明文）。宿主可选接口合计 **5 个**（P5.9 的 `IFramePump` 1 / `IFramePumpHost` 2 / `IWorldGenerationSource` 1 + P6 的 `IWorkspaceRootSource` 1 / `ISecretProtector` 2）。`IPiUnityHost` 4 属性与四子接口 8/1/3/1 不变。

### 4.5 R16–R18 的 5 个类型（`36` 已定，逐字抄）

`IExactToolRepeatPolicy`（3 成员）/ `ModelContextSnapshot`（5 字段）/ `IArtifactStore`（3 成员）/ `ArtifactMeta`（5 字段）/ `ToolFailureCode`（3 个取值）。

**形状都在 `36` 里**，本文只登记位置。

### 4.6 窄接口 DTO（`37` §三 / §六；2026-12-19 增补）

**出处**：`src/PiUnityAgent.Runtime/Types/ModelPortDtos.cs`。**v1.13 改动**：`ProviderInfo` 增 `SupportsModelListing`；`CustomProvider` 增 `Api` + `CustomProviderApis`；新增 `ModelRefreshStatus` / `ModelRefreshResult` / `ModelRefreshOutcome`。下面的代码摘录与源文件一致（为节省篇幅，略去 XML 文档注释 `<summary>` / `<remarks>`，且不含不在本节范围的 `LlmGatewayOptions`；完整定义见源文件）：

```csharp
/// <summary>目录里的一个厂商条目（37 §三，4 字段 + 能力位）。</summary>
public sealed record ProviderInfo(
    string Name,
    string DisplayName,
    string? DefaultBaseUrl,
    bool IsCustom)
{
    /// <summary>该厂商是否支持联网拉取模型列表（实现 <c>IRefreshableProvider</c>）。</summary>
    public bool SupportsModelListing { get; init; }
}

public sealed record CustomProvider(
    string Name,
    string DisplayName,
    string BaseUrl,
    AuthScheme Scheme,
    string? ApiKeyHeaderName)
{
    /// <summary>消息格式 / 协议；默认 openai-completions。取值见 <see cref="CustomProviderApis"/>。</summary>
    public string Api { get; init; } = CustomProviderApis.OpenAiCompletions;
}

/// <summary>自定义 provider 支持的消息格式 / 协议取值（<see cref="CustomProvider.Api"/>）。</summary>
public static class CustomProviderApis
{
    /// <summary>OpenAI Chat Completions 兼容（默认）。</summary>
    public const string OpenAiCompletions = "openai-completions";

    /// <summary>Anthropic Messages。</summary>
    public const string AnthropicMessages = "anthropic-messages";

    /// <summary>Google Generative AI（Gemini）。</summary>
    public const string GoogleGenerativeAi = "google-generative-ai";

    /// <summary><paramref name="api"/> 是否三种受支持协议之一。</summary>
    public static bool IsSupported(string? api)
        => api is OpenAiCompletions or AnthropicMessages or GoogleGenerativeAi;
}

/// <summary>单个厂商的模型列表刷新状态（IModelCatalogAdmin.RefreshModelsAsync 的 outcome）。</summary>
public enum ModelRefreshStatus
{
    Ok,
    NoCredential,   // 未配置凭据且不支持匿名刷新
    Unsupported,    // provider 不存在，或不支持模型列表
    Failed,         // 网络 / HTTP 非 2xx / 解析 / 鉴权等失败
}

public sealed record ModelRefreshResult(IReadOnlyList<ModelRefreshOutcome> Providers);

public sealed record ModelRefreshOutcome(
    string ProviderId,
    ModelRefreshStatus Status,
    IReadOnlyList<ModelInfo> Models,
    string? Error);
```

| 类型 | 字段 / 值 | 默认 / 备注 |
|---|---|---|
| `ProviderInfo` | `Name` / `DisplayName` / `DefaultBaseUrl` / `IsCustom` + `SupportsModelListing`（`init`） | `SupportsModelListing` 默认 `false`；14 家内置 provider 为 `true`（`provider is IRefreshableProvider`），自定义条目为 `false` |
| `CustomProvider` | `Name` / `DisplayName` / `BaseUrl` / `Scheme` / `ApiKeyHeaderName` + `Api`（`init`） | `Api` 默认 `CustomProviderApis.OpenAiCompletions`（`"openai-completions"`）；旧 5 参构造源码兼容 |
| `CustomProviderApis` | `OpenAiCompletions` / `AnthropicMessages` / `GoogleGenerativeAi` / `IsSupported(string? api)` | 取值：`openai-completions` / `anthropic-messages` / `google-generative-ai`；`ModelRuntime.UpsertCustomProvider` 对非法 `Api` 或「`google-generative-ai` + `Scheme != AuthScheme.Bearer`」抛 `ArgumentException` |
| `ModelRefreshStatus` | `Ok` / `NoCredential` / `Unsupported` / `Failed` | 枚举顺序即所列 |
| `ModelRefreshResult` | `IReadOnlyList<ModelRefreshOutcome> Providers` | `IModelCatalogAdmin.RefreshModelsAsync` 的返回类型（成员数仍 4） |
| `ModelRefreshOutcome` | `ProviderId` / `Status` / `Models` / `Error` | `Models` 只含本次拉取的 chat 模型（不含静态目录；非 `Ok` 时为空）；`Failed` 时 `Error` = 异常消息 |

**`RefreshModelsAsync` 口径**（`37` §六）：失败进 outcome（不抛）、取消抛 `OperationCanceledException`；未知 provider → `Unsupported` + `Unknown provider: <id>`；非 `IRefreshableProvider` → `Unsupported` + `Provider "<id>" does not support model listing.`；无凭据且不支持匿名刷新 → `NoCredential` + `No credential configured for provider "<id>".`。

---

## 五、第三批：挂账或转出（不在本文定）

| 类型 | 为什么不定 | 去处 |
|---|---|---|
| ~~`IModelCatalog` / `ILlmGateway` / `ICredentialStore` / `IModelCatalogAdmin`~~ | ✅ **已定**（A7 / [`37-四个窄接口`](37-四个窄接口.md)，2026-12-13）——原写"等 Pi.NET 对照"**是错账**：对照物就在 `src/PiUnityAgent.Ai/Providers/`，且 `19` 里已有 7 处互相冲突的定义。**四个接口 13 个成员、依赖 10 个类型**（D-242~D-246） | **A7 ✅** |
| ~~`ContextPreview`~~ | ✅ **已定（P5.6，`TODO` #39 关，D-306）**：4 字段 `(SystemPrompt, Messages, Tools, Sections)`——见 §二 地雷 4 行；`D1` 现已改写为 `D1_ContextPreview_has_exactly_four_fields_and_Diagnostics_has_exactly_eight_fields`（`ContextPreview` 4 字段 / `Diagnostics` 8 字段，`TODO` #36 已关） | **P5.6 ✅** |
| ~~`Diagnostics`~~ | ✅ **已定（P5.8，`TODO` #36 关）**：**8 字段** `(Environment, ConfigSummary, Crashes, ResourceDiagnostics, PendingWriteCount, UnresolvedQuarantineCount, RecentContextSnapshots, LogTail)`——见 §二 地雷 4 行 / §五；`D1` 改写为 `D1_ContextPreview_has_exactly_four_fields_and_Diagnostics_has_exactly_eight_fields` | **P5.8 ✅** |
| ~~`SessionKey`~~ | ✅ **已收口**（A9 / `38` §2.3，2026-12-13）——**是 `string`，不是类型**（D-256）。`08` §7.1 那个 struct **更名 `StorageKey`**（D-255），`18` 两处签名已改 `string`（D-257）。**另挖出 `WorldId` 没有生产端**（`TODO` #49） | **A9 ✅** |
| `ISessionStore` | `TODO` #16 只给了名字 | `TODO` #16 |
| `IResourceSource` | **`19` B.6.7（4 个 `Read*` 方法）与 `29` §七（只有 `Roots`）形状不同** —— 见 §六 | `TODO` #16 |

> **P6 注（2026-12-17）**：新增公共类型三类（§4.3 的 `CommandContext` / `CommandRunResult` + §4.4 的 `ICommandRunner` / `IWorkspaceRootSource` / `ISecretProtector`；`BuiltinTools/*` 全 `internal`，不在公共面）——均不属 55 成员、24 事件、11 entry。**mod 实现面 8 → 9**；`AgentSessionOptions` **11 → 12**（`CommandRunner`，`18` §二 回改）；`IPiUnityHost` 4 属性与四子接口 8/1/3/1 不变。

> **P5.9 注（2026-12-16）**：本阶段**不新增挂账类型**。新增公共类型三类（§4.4 的 `IMainThreadTool` 空标记 + 三个宿主可选接口 `IFramePump` / `IFramePumpHost` / `IWorldGenerationSource` + `PiUnityAgent.Hosts` 工程的宿主类 `RootedFileStore` / `QueueMainThread` / `DelegateSnapshotSource` / `FetchLlmTransport` / `TransportFetch`（迁入）/ `HostCore` / `UnityHost` / `Net8Host`）——均不属 55 成员、24 事件、11 entry、mod 实现面。`Navigation` / `CompactionResult` / `Diagnostics` 等既有条目状态不变（`TODO` #36 已关）。

---

## 六、A6 顺手发现的五处新漂移（不在 A6 范围，登记不私改）

按"只抄不改"的纪律，这五处**只登记**，不进 `24-b` 的定稿。

| # | 漂移 | 两处口径 | 建议 |
|---|---|---|---|
| 1 | **`IResourceSource` 形状** | `19` B.6.7：4 个 `Read*` 方法（`ReadPersonas` / `ReadWorldBooks` / `ReadSkills` / `ReadPrompts`）+ `ResourceBlob(Path, Content)`；`29` §七：**只有 `IReadOnlyList<ResourceRoot> Roots`** + `ResourceRoot(Prefix, Directory)` | **`29` §七 更符合"框架不管来源怎么组织，只管读出来的是什么"**——`19` B.6.7 那四个方法把"资源分类"写进了接口（加一类资源就要改接口）。**`TODO` #16 记的是"1/4 有形状"，实际是"两处形状冲突"** |
| 2 | ~~**账外成员 2 个**~~ ✅ **已收口（D-266）**：`RunToolAsync` 补进 Control（**54 → 55**）、`GetPendingMessagesAsync` 不补（`GetQueued()` 按 `Slot` 过滤即得）。原描述： `19` B.6.6 的 `RunToolAsync`（"**本期做**"，补 `hidden` 的能力缺口）、B.6.4 的 `GetPendingMessagesAsync`（`getSteeringMessages` / `getFollowUpMessages` 降级后的去处）——**两个都不在 A.3 的 23 个成员里，全仓无第二处引用** | **要判"补进 54（→ 56）"还是"已被覆盖"**。`GetQueued()` 可能已覆盖后者（"ClearQueue 的无损版"）；`RunToolAsync` **没有替代**（`IToolContext.ExecuteToolAsync` 是工具内嵌套，不是会话级入口）。**这会改 54 这个数，不在 A6 私判** |
| 3 | `HistoryQuery.Kinds` 注释 | L1518 的行内注释写 `null = 全部`；同节 L1504 的 v5.32 收口写 `null` = **除 `Custom` 以外的全部** | **以 v5.32 为准**，改行内注释（`TODO` #41） |
| 4 | `AgentStatus.ResourceErrorCount` | `19` B.6.7 已定决策 3 写 `Status.ResourceErrorCount`（**int**），§四 完整定义里**没有** | 判是不是第 30 个漏抄字段（§3.4 勘误） |
| 5 | ~~`ITool` 两处待统一~~ | ✅ **已收口**（A10 / `38` §三，2026-12-13）——**实际是三处**：`Parameters` 定 `JsonObject`（D-260）、**`PrepareArguments` 入参定 `JsonObject`（D-261，账上没登记）**、返回类型定 `Task<AgentToolResult>`（D-262）。三条都以 `Core.AgentTool` 实测为准。**账上"`26` 还在写 `ToolResult.Text(...)`"已过期**——`26` 早已返回 `AgentToolResult`。真正残留的是 `17` §8（`ValueTask` + `ToolResult` + 缺 `ct`）、`19` B.6.6、`23` §5.0、`PROGRESS` L160 四处，已一并清理（D-263） | **A10 ✅** |

---

## 七、计数影响

| 计数项 | 变化 |
|---|---|
| **55 个对外成员** | A6 时是 54、不变（§六-2 的两个账外成员不在 A6 私判）；**A10 之后由 D-266 收口 → 55** |
| **24 种事件** | **不变**（补齐 payload 的 `record` 定义，不改枚举） |
| **11 种 entry 类型** | **不变**（`CompactionEntry` 改字段名与必填性，不改类型数） |
| **8 个实现面接口** | **不变**（`ICompactionStrategy` 只改返回类型名）。**v1.11（P5.9）：mod 实现面 7 → 8**——加 `IMainThreadTool` 空标记接口（D-380）；**v1.12（P6）：mod 实现面 8 → 9**——加 `ICommandRunner`（1 成员，D-405）；`IPiUnityHost` 4 属性与四子接口仍 8/1/3/1；宿主可选接口 **5 个**（`IFramePump` 1 / `IFramePumpHost` 2 / `IWorldGenerationSource` 1 / `IWorkspaceRootSource` 1 / `ISecretProtector` 2）不是 mod 实现面；`AgentSessionOptions` **11 → 12**（+ `CommandRunner`，D-405） |
| **`Core` / `Ai`** | **不变** |
| **类型总数** | `24` §八 的"约 85" → **实测 150 个名字**（剔掉示例与 `Core`/`Ai` 后，**Runtime 自己的约 110 个**） |
| **零形状类型** | 3 → **8 个**，其中 **5 个本文定了**（`ModelRef` + 4 个拦截点），**3 个挂账/转出**；另补 **5 个只给取值没给类型的枚举**（§4.2.1）。（**v1.8 注**：`ContextPreview` 已由 P5.6 定稿 4 字段（D-306），`SessionKey` 已判为 `string`（D-256）；只剩 `Diagnostics` 仍挂 `TODO` #36）。（**v1.10 注**：`Diagnostics` 已由 P5.8 定稿 8 字段，**`TODO` #36 关**；零形状类型清零） |

**新增决策 D-234 ~ D-241**（8 条）；**新增 `TODO` #39 ~ #43**（5 条）。

> **v1.13 注（2026-12-19，模型协议透传与动态模型目录）**：§4.6 增补窄接口 DTO——`CustomProvider.Api` / `CustomProviderApis`、`ProviderInfo.SupportsModelListing`、`ModelRefreshResult` / `ModelRefreshOutcome` / `ModelRefreshStatus`（D-412 ~ D-415）。**55 个对外成员 / 24 种事件 / 11 种 entry / mod 实现面 9 / 四个窄接口 13 成员全部不变**。

---

## 八、待定

| # | 待定 | 影响 |
|---|---|---|
| 1 | `AgentMessage` 是 `Ai.Types.Message` 的文档别名——**正式登记别名，还是把文档统一改成 `Message`** | 全文一致性；实现期 `using` 不会错，但读者会找不到定义 |
| 2 | `Projection*` 四个类型（`20` §6）**是不是契约**——本文按"55 个成员无一返回投影结果"判为**内部实现**，但它是 R1 的核心机制 | 若判为契约，`20` 要补对外形状 |
| 3 | ~~`AgentStatus.ResourceErrorCount`（int）是不是第 30 个漏抄字段~~ ✅ **已收口（D-267）**：算，类型 `int`，**存值 31**（**v1.7 注**：P5.3 加 `DroppedEventCount` 后是 **32 存值**，见 D-285；本句是 D-267 关账时的口径。） | — |
| 4 | `EntryKind` 枚举顺序：`19`（按用途分组）vs `20` §4（按 pi 顺序） | 只影响可读性，不影响语义 |
| 5 | `CompactionStartedPayload` 的第一个字段：`21` 写 `Reason` 但没给类型，本文按 `CompactionMode` 定 | 若 `21` 本意是别的枚举，要改 |
| 6 | ~~`SessionInfoEntry` 的 `ParentId`~~ ✅ **已收口（D-268⑦ + D-282）**：继承 `SessionEntry` + `ParentId` **可空、实现写当前 leaf** + `Path`/投影按 `EntryKind` 跳过；`TODO` #40 关账 | — |
| 7 | ~~§六 的五处新漂移怎么收（尤其第 2 条会改 54）~~ ✅ **第 2 条已收口（D-266 → 55）**；其余四条已在 A10 / `38` 处理 | — |
| 8 | `MessageRole`（§4.2.1）与 `Ai.Types` 四类消息的关系——**另立一套**（本文）还是**复用 `Ai` 的判别方式** | 只影响实现选择，不影响契约 |

---

## 九、一句话

**A6 不是抄写，是"把六份文档的形状对账成一份"**——对账出四处同名不同形（`CompactionResult` 两个类型、`AgentStatus` 四份、`CompactionEntry` 文档与源码、`IResourceSource` 两份）、八个零形状（五个必须定）、两个账外成员（会改 54，不私判）。**本文只冻结形状，不改任何一个对外契约。**
